// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Threading;
using System.Threading.Tasks;
using SimRailConnect.Mqtt;
using SimRailConnect.Mqtt.Cli;
using SimRailConnect.Mqtt.Profiles;

var cli = CliArgs.Parse(args);
if (cli.Help)
{
    Console.WriteLine(CliArgs.Usage);
    return 0;
}
if (cli.Error is not null)
{
    await Console.Error.WriteLineAsync(cli.Error);
    await Console.Error.WriteLineAsync(CliArgs.Usage);
    return 2;
}

using var quit = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    quit.Cancel();
};

SimRailMqttClient client;
VehicleProfile general;
try
{
    general = ProfileLoader.LoadGeneral();
    client = new SimRailMqttClient(new SimRailMqttOptions
    {
        Host = cli.Host,
        Port = cli.Port,
        ClientId = "srmqtt-cli",
        ProfileDirectory = cli.ProfileDirectory,
    });
}
catch (Exception ex) when (ex is ProfileValidationException or System.IO.IOException)
{
    await Console.Error.WriteLineAsync($"cannot load profiles: {ex.Message}");
    return 1;
}

var exitCode = 0;
try
{
    await client.StartAsync(quit.Token);
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
    do
    {
        var state = client.Current;
        var text = StateFormatter.Format(state);
        if (cli.Unmapped)
        {
            var profile = client.ActiveProfile ?? general;
            text += "\n--- unmapped topics ---\n" + StateFormatter.FormatUnmapped(client.Raw.Snapshot(), profile);
        }
        // Cursor home, draw, then erase whatever is left below.
        Console.Write("\u001b[H" + $"srmqtt {cli.Host}:{cli.Port}  (Ctrl+C to quit)\n\n" + text + "\u001b[J");
    }
    while (await timer.WaitForNextTickAsync(quit.Token));
}
catch (OperationCanceledException)
{
    // Ctrl+C
}
catch (Exception ex)
{
    await Console.Error.WriteLineAsync($"srmqtt: {ex.Message}");
    exitCode = 1;
}
finally
{
    await client.DisposeAsync();
}
return exitCode;
