// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System.Globalization;

namespace SimRailConnect.Mqtt.Cli;

/// <summary>Hand-rolled argument parsing for srmqtt (no extra packages).</summary>
internal sealed record CliArgs
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 1883;
    public string? ProfileDirectory { get; init; }
    public bool Unmapped { get; init; }
    public bool Help { get; init; }
    public string? Error { get; init; }

    public const string Usage =
        "Usage: srmqtt [--host <host>] [--port <port>] [--profiles <dir>] [--unmapped]\n" +
        "\n" +
        "  --host <host>      MQTT broker host (default 127.0.0.1)\n" +
        "  --port <port>      MQTT broker port (default 1883)\n" +
        "  --profiles <dir>   extra directory of vehicle profile JSON files\n" +
        "  --unmapped         also list received topics the vehicle profile does not use\n" +
        "  -h, --help         show this help\n" +
        "\n" +
        "Read-only live view; this tool never writes controls. Press Ctrl+C to quit.";

    public static CliArgs Parse(string[] args)
    {
        var result = new CliArgs();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h":
                case "--help":
                    return result with { Help = true };
                case "--unmapped":
                    result = result with { Unmapped = true };
                    break;
                case "--host":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1])) return result with { Error = "--host needs a value" };
                    result = result with { Host = args[++i] };
                    break;
                case "--profiles":
                    if (i + 1 >= args.Length) return result with { Error = "--profiles needs a value" };
                    result = result with { ProfileDirectory = args[++i] };
                    break;
                case "--port":
                    if (i + 1 >= args.Length) return result with { Error = "--port needs a value" };
                    if (!int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                        return result with { Error = "--port must be 1-65535" };
                    result = result with { Port = port };
                    break;
                default:
                    return result with { Error = $"unknown argument: {args[i]}" };
            }
        }
        return result;
    }
}
