// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using SimRailConnect.Mqtt;
using SimRailConnect.Mqtt.Controls;

namespace SimRailConnect.Mqtt.Sample;

/// <summary>
/// In-game acceptance program: connects to the game's broker on 127.0.0.1:1883, prints a one-line state when it
/// changes (at most once per second) and runs the control commands typed on stdin. Every command prints its <see cref="ControlResult"/>.
/// </summary>
internal static class Program
{
    private const string Help =
        "commands: engage | release | t <0-1> (traction) | b <0-1> (brake) | s <km/h> (speed target) | c (coast) | d <f|n|r> (direction) | eb | eboff | q";

    private static async Task<int> Main()
    {
        SimRailMqttClient created;
        try
        {
            created = new SimRailMqttClient(new SimRailMqttOptions
            {
                Host = "127.0.0.1",
                Port = 1883,
                ClientId = "simrailconnect-sample",
            });
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"cannot create the client: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        await using var client = created;
        using var quit = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            try { quit.Cancel(); }
            catch (ObjectDisposedException) { /* Ctrl+C while shutting down */ }
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await RunAsync(client, quit);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static async Task<int> RunAsync(SimRailMqttClient client, CancellationTokenSource quit)
    {
        Console.WriteLine(Help);
        try
        {
            await client.StartAsync(quit.Token);
        }
        catch (OperationCanceledException)
        {
            return 130; // Ctrl+C during start-up
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"cannot start the client: {ex.GetType().Name}: {ex.Message}".AsMemory(), CancellationToken.None);
            return 1;
        }

        Task? printer = null;
        try
        {
            printer = PrintStateAsync(client, quit.Token);
            var cancelled = Task.Delay(Timeout.Infinite, quit.Token);
            while (true)
            {
                // A console read blocks and ignores cancellation, so read on the thread pool and race it against Ctrl+C.
                var read = Task.Run(Console.In.ReadLine, quit.Token);
                await Task.WhenAny(read, cancelled);
                quit.Token.ThrowIfCancellationRequested();
                var line = await read;
                if (line is null) break; // stdin closed
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length == 0) continue;
                if (parts[0] == "q") break;
                await RunCommandSafeAsync(client, parts);
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C
        }

        await quit.CancelAsync();
        if (printer is not null)
        {
            try { await printer; }
            catch (OperationCanceledException) { }
        }
        // Disposing releases control if engaged; it never releases a latched emergency brake.
        return 0;
    }

    private static async Task RunCommandAsync(SimRailMqttClient client, string[] parts)
    {
        var controls = client.Controls;
        ControlResult result;
        switch (parts[0])
        {
            case "engage" when parts.Length == 1:
                result = controls.Engage();
                break;
            case "release" when parts.Length == 1:
                result = await controls.ReleaseAsync();
                break;
            case "t" when TryLevel(parts, out var level):
                result = await controls.SetTractionAsync(level);
                break;
            case "b" when TryLevel(parts, out var level):
                result = await controls.SetBrakeAsync(level);
                break;
            case "s" when parts.Length == 2 && TryNumber(parts[1], out var kmh) && kmh >= 0:
                result = await controls.SetSpeedTargetAsync(kmh);
                break;
            case "c" when parts.Length == 1:
                result = await controls.CoastAsync();
                break;
            case "d" when parts.Length == 2 && parts[1] is "f" or "n" or "r":
                result = await controls.SetDirectionAsync(parts[1] switch
                {
                    "f" => TrainDirection.Forward,
                    "n" => TrainDirection.Neutral,
                    _ => TrainDirection.Reverse,
                });
                break;
            case "eb" when parts.Length == 1:
                result = await controls.EmergencyBrakeAsync(true);
                break;
            case "eboff" when parts.Length == 1:
                result = await controls.EmergencyBrakeAsync(false);
                break;
            default:
                Console.WriteLine($"? {string.Join(' ', parts)}");
                Console.WriteLine(Help);
                return;
        }
        Console.WriteLine($"> {string.Join(' ', parts)}: {result}");
    }

    private static async Task RunCommandSafeAsync(SimRailMqttClient client, string[] parts)
    {
        try
        {
            await RunCommandAsync(client, parts);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"> {string.Join(' ', parts)}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool TryLevel(string[] parts, out double level)
    {
        level = 0;
        return parts.Length == 2 && TryNumber(parts[1], out level) && level is >= 0 and <= 1;
    }

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static async Task PrintStateAsync(SimRailMqttClient client, CancellationToken ct)
    {
        // At most one line per second, and only when it changed, so typing a command is not interrupted needlessly.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        string? last = null;
        while (await timer.WaitForNextTickAsync(ct))
        {
            var line = FormatState(client.Current);
            if (line == last) continue;
            last = line;
            Console.WriteLine(line);
        }
    }

    private static string FormatState(TrainState s)
    {
        var profile = s.ProfileId is null ? "-" : s.IsProfileKnown ? s.ProfileId : $"{s.ProfileId} (unknown vehicle)";
        var regulator = s.SpeedRegulator is null
            ? "n/a"
            : $"{Num(s.SpeedRegulator.TargetKmh)}{(s.SpeedRegulator.IsCoasting ? " coast" : "")}";
        return string.Create(CultureInfo.InvariantCulture,
            $"{s.Connection} profile={profile} speed={Num(s.SpeedKmh?.Value)} km/h bc={Num(s.BrakeCylinderBar?.Value)} bar " +
            $"eb={s.Emergency} engaged={s.IsEngaged} target={regulator}");
    }

    private static string Num(double? value) =>
        value is { } v ? v.ToString("0.##", CultureInfo.InvariantCulture) : "?";
}
