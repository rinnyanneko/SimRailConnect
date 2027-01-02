// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Threading;
using System.Threading.Tasks;

namespace SimRailConnect.Mqtt.Transport;

/// <summary>Minimal MQTT transport abstraction.</summary>
public interface IMqttTransport : IAsyncDisposable
{
    event Func<string, ReadOnlyMemory<byte>, Task>? MessageReceived;
    event Func<Task>? Disconnected;
    bool IsConnected { get; }

    /// <summary>Returns false when the broker cannot be reached; never throws for that.</summary>
    Task<bool> TryConnectAsync(string host, int port, string clientId, CancellationToken ct);
    Task SubscribeAsync(string filter, CancellationToken ct);
    Task PublishAsync(string topic, ReadOnlyMemory<byte> payload, CancellationToken ct);
    Task DisconnectAsync(CancellationToken ct);
}
