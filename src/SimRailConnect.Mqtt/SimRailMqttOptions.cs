// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;

namespace SimRailConnect.Mqtt;

/// <summary>Connection and behaviour options for <see cref="SimRailMqttClient"/>.</summary>
public sealed class SimRailMqttOptions
{
    /// <summary>Broker host (SimRail's built-in broker).</summary>
    public string Host { get; init; } = "127.0.0.1";

    /// <summary>Broker port.</summary>
    public int Port { get; init; } = 1883;

    /// <summary>MQTT client id; a stable id lets the broker replay state on reconnect.</summary>
    public string ClientId { get; init; } = "simrailconnect-mqtt";

    /// <summary>Delay between connection attempts while the broker is unreachable.</summary>
    public TimeSpan ReconnectInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Delay before re-requesting a catalog that had no inputs (vehicle not loaded yet).</summary>
    public TimeSpan CatalogRetryInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Period of the traction/brake control loop.</summary>
    public TimeSpan ControlInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Extra directory of vehicle profile JSON files; null for the built-in profiles only.</summary>
    public string? ProfileDirectory { get; init; }

    /// <summary>Clock used for timestamps, timers and delays.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
