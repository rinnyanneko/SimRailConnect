// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SimRailConnect.Mqtt.Transport;

namespace SimRailConnect.Mqtt.Tests.Fakes;

internal sealed class FakeTransport : IMqttTransport
{
    private readonly object _gate = new();
    private readonly List<(string Topic, byte[] Payload)> _published = new();
    private readonly List<string> _subscriptions = new();
    private volatile bool _isConnected;
    private volatile bool _connectable = true;
    private volatile bool _failPublish;

    public event Func<string, ReadOnlyMemory<byte>, Task>? MessageReceived;
    public event Func<Task>? Disconnected;

    public bool IsConnected => _isConnected;
    public bool Connectable { get => _connectable; set => _connectable = value; }
    public bool FailPublish { get => _failPublish; set => _failPublish = value; }

    /// <summary>Snapshot copy of everything published.</summary>
    public IReadOnlyList<(string Topic, byte[] Payload)> Published { get { lock (_gate) return _published.ToList(); } }
    /// <summary>Snapshot copy of subscribed filters.</summary>
    public IReadOnlyList<string> Subscriptions { get { lock (_gate) return _subscriptions.ToList(); } }

    /// <summary>Reply (topic, payload) to deliver after a publish, or null for none.</summary>
    public Func<string, ReadOnlyMemory<byte>, (string Topic, byte[] Payload)?>? AutoReply { get; set; }

    /// <summary>Called with the client id on every connection attempt; may throw.</summary>
    public Action<string>? Connecting { get; set; }

    /// <summary>Awaited before a connection attempt completes, e.g. to keep it open.</summary>
    public Func<Task>? ConnectStep { get; set; }

    /// <summary>Awaited before a subscription completes; may throw.</summary>
    public Func<CancellationToken, Task>? SubscribeStep { get; set; }

    /// <summary>Awaited with topic and payload before a publish is carried out, e.g. to delay it.</summary>
    public Func<string, ReadOnlyMemory<byte>, Task>? PublishStep { get; set; }

    public async Task<bool> TryConnectAsync(string host, int port, string clientId, CancellationToken ct)
    {
        Connecting?.Invoke(clientId);
        if (ConnectStep is { } step) await step();
        _isConnected = _connectable;
        return _connectable;
    }

    public async Task SubscribeAsync(string filter, CancellationToken ct)
    {
        if (!_isConnected) throw new InvalidOperationException("not connected");
        if (SubscribeStep is { } step) await step(ct);
        lock (_gate) _subscriptions.Add(filter);
    }

    public async Task PublishAsync(string topic, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (PublishStep is { } step) await step(topic, payload);
        if (!_isConnected) throw new InvalidOperationException("not connected");
        if (_failPublish) throw new InvalidOperationException("publish failed");
        lock (_gate) _published.Add((topic, payload.ToArray()));
        var reply = AutoReply?.Invoke(topic, payload);
        if (reply is { } r) await DeliverAsync(r.Topic, r.Payload);
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        var was = _isConnected;
        _isConnected = false;
        if (was) await RaiseDisconnectedAsync();
    }

    public async Task DeliverAsync(string topic, byte[] payload)
    {
        if (!_isConnected) return;
        bool match;
        lock (_gate) match = _subscriptions.Any(f => Matches(f, topic));
        if (!match) return;
        var h = MessageReceived;
        if (h is not null) await h(topic, payload);
    }

    public async Task DropAsync()
    {
        _isConnected = false;
        await RaiseDisconnectedAsync();
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync(CancellationToken.None);

    private async Task RaiseDisconnectedAsync()
    {
        var h = Disconnected;
        if (h is not null) await h();
    }

    private static bool Matches(string filter, string topic)
    {
        var f = filter.Split('/');
        var t = topic.Split('/');
        for (var i = 0; i < f.Length; i++)
        {
            if (f[i] == "#") return true;
            if (i >= t.Length) return false;
            if (f[i] != "+" && f[i] != t[i]) return false;
        }
        return f.Length == t.Length;
    }
}
