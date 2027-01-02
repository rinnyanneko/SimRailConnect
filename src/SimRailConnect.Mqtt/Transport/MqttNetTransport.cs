// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;

namespace SimRailConnect.Mqtt.Transport;

/// <summary>MQTTnet v4 implementation (MQTT 3.1.1, persistent session).</summary>
public sealed class MqttNetTransport : IMqttTransport
{
    private readonly IMqttClient _client;
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    public MqttNetTransport()
    {
        _client = new MqttFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += async e =>
        {
            var handler = MessageReceived;
            if (handler is null) return;
            var payload = e.ApplicationMessage.PayloadSegment.ToArray();
            var topic = e.ApplicationMessage.Topic;
            foreach (var d in handler.GetInvocationList())
            {
                try { await ((Func<string, ReadOnlyMemory<byte>, Task>)d)(topic, payload).ConfigureAwait(false); }
                catch (Exception) { /* a faulty subscriber must not break MQTTnet's ack flow */ }
            }
        };
        _client.DisconnectedAsync += async _ =>
        {
            var handler = Disconnected;
            if (handler is null) return;
            foreach (var d in handler.GetInvocationList())
            {
                try { await ((Func<Task>)d)().ConfigureAwait(false); }
                catch (Exception) { }
            }
        };
    }

    public event Func<string, ReadOnlyMemory<byte>, Task>? MessageReceived;
    public event Func<Task>? Disconnected;

    public bool IsConnected => _client.IsConnected;

    internal static MqttClientOptions BuildOptions(string host, int port, string clientId) =>
        new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId(clientId)
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V311)
            .WithCleanSession(false)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(5))
            .WithTimeout(TimeSpan.FromSeconds(2))
            .Build();

    public async Task<bool> TryConnectAsync(string host, int port, string clientId, CancellationToken ct)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client.IsConnected) return true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await _client.ConnectAsync(BuildOptions(host, port, clientId), timeout.Token).ConfigureAwait(false);
            return _client.IsConnected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task SubscribeAsync(string filter, CancellationToken ct)
    {
        var options = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(filter, MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        await _client.SubscribeAsync(options, ct).ConfigureAwait(false);
    }

    public async Task PublishAsync(string topic, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var msg = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload.ToArray())
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .Build();
        await _client.PublishAsync(msg, ct).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        if (_client.IsConnected)
            await _client.DisconnectAsync(new MqttClientDisconnectOptions(), ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
