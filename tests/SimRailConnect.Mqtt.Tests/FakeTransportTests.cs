// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SimRailConnect.Mqtt.Tests.Fakes;

namespace SimRailConnect.Mqtt.Tests;

public class FakeTransportTests
{
    private static async Task<FakeTransport> ConnectedAsync(params string[] filters)
    {
        var t = new FakeTransport();
        await t.TryConnectAsync("h", 1, "c", CancellationToken.None);
        foreach (var f in filters) await t.SubscribeAsync(f, CancellationToken.None);
        return t;
    }

    private static List<(string Topic, byte[] Payload)> Collect(FakeTransport t)
    {
        var got = new List<(string, byte[])>();
        t.MessageReceived += (topic, payload) => { got.Add((topic, payload.ToArray())); return Task.CompletedTask; };
        return got;
    }

    [Fact]
    public async Task Fake_DeliverRaisesEvent()
    {
        var t = await ConnectedAsync("a/b");
        var got = Collect(t);
        await t.DeliverAsync("a/b", new byte[] { 1, 2 });
        Assert.Single(got);
        Assert.Equal("a/b", got[0].Topic);
        Assert.Equal(new byte[] { 1, 2 }, got[0].Payload);
    }

    [Fact]
    public async Task Fake_DeliverIgnoresNonSubscribedTopic()
    {
        var t = await ConnectedAsync("a/b");
        var got = Collect(t);
        await t.DeliverAsync("a/c", new byte[] { 1 });
        Assert.Empty(got);
    }

    [Fact]
    public async Task Fake_DeliverIgnoredWhenDisconnected()
    {
        var t = await ConnectedAsync("a/b");
        var got = Collect(t);
        await t.DropAsync();
        await t.DeliverAsync("a/b", new byte[] { 1 });
        Assert.Empty(got);
    }

    [Fact]
    public async Task Fake_WildcardDelivery()
    {
        var t = await ConnectedAsync("x/#", "y/+/z");
        var got = Collect(t);
        await t.DeliverAsync("x/1/2", new byte[] { 1 });
        await t.DeliverAsync("y/q/z", new byte[] { 2 });
        await t.DeliverAsync("y/q/r/z", new byte[] { 3 });
        await t.DeliverAsync("w/1", new byte[] { 4 });
        Assert.Equal(2, got.Count);
    }

    [Fact]
    public async Task Fake_AutoReplyOnPublish()
    {
        var t = await ConnectedAsync("request_topics_response");
        var got = Collect(t);
        t.AutoReply = (topic, payload) => topic == "request_topics"
            ? ("request_topics_response", Encoding.UTF8.GetBytes("catalog"))
            : null;
        await t.PublishAsync("request_topics", Encoding.UTF8.GetBytes("all"), CancellationToken.None);
        await t.PublishAsync("other", new byte[] { 9 }, CancellationToken.None);
        Assert.Equal(2, t.Published.Count);
        Assert.Equal("request_topics", t.Published[0].Topic);
        Assert.Single(got);
        Assert.Equal("request_topics_response", got[0].Topic);
        Assert.Equal("catalog", Encoding.UTF8.GetString(got[0].Payload));
    }

    [Fact]
    public async Task Fake_DropRaisesDisconnected()
    {
        var t = await ConnectedAsync();
        Assert.True(t.IsConnected);
        var raised = 0;
        t.Disconnected += () => { raised++; return Task.CompletedTask; };
        await t.DropAsync();
        Assert.Equal(1, raised);
        Assert.False(t.IsConnected);
    }

    [Fact]
    public async Task Fake_DisconnectRaisesDisconnected()
    {
        var t = await ConnectedAsync();
        var raised = 0;
        t.Disconnected += () => { raised++; return Task.CompletedTask; };
        await t.DisconnectAsync(CancellationToken.None);
        Assert.Equal(1, raised);
        Assert.False(t.IsConnected);
    }

    [Fact]
    public async Task Fake_PublishAndSubscribeWhileDisconnected_Throw()
    {
        var t = new FakeTransport();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            t.PublishAsync("x", new byte[] { 1 }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            t.SubscribeAsync("x", CancellationToken.None));
    }

    [Fact]
    public async Task Fake_ConnectableFalse_FailsConnect()
    {
        var t = new FakeTransport { Connectable = false };
        Assert.False(await t.TryConnectAsync("h", 1, "c", CancellationToken.None));
        Assert.False(t.IsConnected);
    }

    [Fact]
    public async Task Fake_FailPublish_Throws()
    {
        var t = await ConnectedAsync();
        t.FailPublish = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            t.PublishAsync("x", new byte[] { 1 }, CancellationToken.None));
        Assert.Empty(t.Published);
    }
}
