// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using SimRailConnect.Mqtt.Controls;
using SimRailConnect.Mqtt.Protocol;
using SimRailConnect.Mqtt.Tests.Fakes;
using SimRailConnect.Mqtt.Tests.Replay;

namespace SimRailConnect.Mqtt.Tests;

/// <summary>
/// Replays real recorded sessions through the client (with the bundled profiles only) and checks the resulting
/// <see cref="TrainState"/>.
/// </summary>
public class ReplayTests
{
    private const string ImpulsVelocity = "physics_output_impuls/velocity";
    private const string Cd163Speedometer = "physics_output_163/speedometer";

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTransport transport = new();

    private SimRailMqttClient NewClient() => new(new SimRailMqttOptions { TimeProvider = time }, transport);

    private static double? LastNumber(IReadOnlyList<(double T, string Topic, byte[] Payload)> msgs, string topic)
    {
        var last = msgs.LastOrDefault(m => m.Topic == topic);
        return last.Payload is null ? null : PayloadCodec.Decode(last.Payload)?.Number;
    }

    /// <summary>Number of published control writes (everything except catalog requests).</summary>
    private int ControlWrites() => transport.Published.Count(p => p.Topic != "request_topics");

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not met");
            await Task.Delay(5);
        }
    }

    /// <summary>
    /// The broker goes away (main menu) and comes back: drop the link, reconnect with no catalog reply installed
    /// (so the previous recording's catalog cannot leak in), then answer with the next recording's catalogs.
    /// </summary>
    private async Task<IReadOnlyList<(double T, string Topic, byte[] Payload)>> ReconnectWithAsync(SimRailMqttClient client, string fixture)
    {
        transport.AutoReply = null;
        transport.Connectable = false;
        await transport.DropAsync();
        Assert.Equal(ConnectionState.Disconnected, client.Current.Connection);
        Assert.Null(client.Current.ProfileId);
        Assert.Null(client.Current.SpeedKmh);

        transport.Connectable = true;
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntil(() => client.Current.Connection == ConnectionState.Connected);

        var msgs = JsonlReplay.Load(Fixtures.PathOf(fixture));
        JsonlReplay.InstallCatalogReply(transport, time, msgs);
        return msgs;
    }

    private async Task<(SimRailMqttClient Client, IReadOnlyList<(double T, string Topic, byte[] Payload)> Msgs)> StartAsync(string fixture)
    {
        var msgs = JsonlReplay.Load(Fixtures.PathOf(fixture));
        JsonlReplay.InstallCatalogReply(transport, time, msgs);
        var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        return (client, msgs);
    }

    [Fact]
    public async Task Cd163SessionStart_BecomesReadyWithFullState()
    {
        var (client, msgs) = await StartAsync("cd163-session-start.jsonl");
        await using var _ = client;
        await JsonlReplay.PlayAsync(transport, time, msgs);

        var s = client.Current;
        Assert.Equal("163", s.VehicleDesignation);
        Assert.True(s.IsProfileKnown);
        Assert.NotNull(s.SpeedKmh);
        Assert.Equal(119, s.SpeedKmh!.Value); // last recorded speedometer value (120 at t=10.93, 119 from t=14.60)
        Assert.NotNull(s.NextSignal);
        Assert.NotNull(s.Security.ShpDisabled);
        // The only catalog in this recording has no inputs, so the client stays Connected (not Ready).
        Assert.Equal(ConnectionState.Connected, s.Connection);
    }

    [Fact]
    public async Task Cd163SessionStart_SpeedIs120WhenDesignationArrives()
    {
        var (client, msgs) = await StartAsync("cd163-session-start.jsonl");
        await using var _ = client;
        await JsonlReplay.PlayAsync(transport, time, msgs.Where(m => m.T <= 11).ToList());

        Assert.Equal(120, client.Current.SpeedKmh!.Value);
        Assert.Equal("163", client.Current.VehicleDesignation);
    }

    [Fact]
    public async Task Cd163Midsession_ResolvesByPrefix()
    {
        var (client, msgs) = await StartAsync("cd163-midsession.jsonl");
        await using var _ = client;
        var first = msgs.Where(m => m.T <= 25).ToList();
        await JsonlReplay.PlayAsync(transport, time, first);

        var s = client.Current;
        Assert.Null(s.VehicleDesignation);
        Assert.Equal("163", s.ProfileId);
        Assert.Equal(ConnectionState.Ready, s.Connection);
        Assert.NotNull(s.BrakingFactor);
        Assert.Equal(100.9009, s.BrakingFactor!.Value, 3);

        client.StopTarget.Arm(500);
        var armedAt = first[^1].T;
        await JsonlReplay.PlayAsync(transport, time, msgs.Where(m => m.T > armedAt && m.T <= armedAt + 30).ToList(), armedAt);
        // Make sure the full 30 s elapsed even if the last message came earlier.
        var reached = msgs.Where(m => m.T <= armedAt + 30).Max(m => m.T);
        if (reached < armedAt + 30) time.Advance(TimeSpan.FromSeconds(armedAt + 30 - reached));
        await Task.Delay(50);

        var target = client.Current.StopTarget;
        Assert.NotNull(target);
        Assert.True(target!.RemainingMeters < 500, $"remaining {target.RemainingMeters}");
        Assert.Equal(DistanceSource.IntegratedSpeed, target.Source);
    }

    [Fact]
    public async Task ImpulsMidsession_ResolvesByPrefix()
    {
        var (client, msgs) = await StartAsync("impuls-midsession.jsonl");
        await using var _ = client;
        await JsonlReplay.PlayAsync(transport, time, msgs);

        var s = client.Current;
        Assert.True(s.IsProfileKnown);
        Assert.Equal("impuls", s.ProfileId);
        Assert.Equal(ConnectionState.Ready, s.Connection);
        Assert.Equal(LastNumber(msgs, ImpulsVelocity), s.SpeedKmh?.Value);
        Assert.Equal(DistanceSource.Odometer, s.DistanceSource);
        Assert.NotNull(s.NextSignal);
        Assert.NotNull(s.MassKg);
        Assert.Equal(110000, s.MassKg!.Value);
    }

    [Fact]
    public async Task ImpulsSessionStart_Ready()
    {
        var (client, msgs) = await StartAsync("impuls-session-start.jsonl");
        await using var _ = client;
        await JsonlReplay.PlayAsync(transport, time, msgs);

        var s = client.Current;
        Assert.Equal(ConnectionState.Ready, s.Connection);
        Assert.Equal("36wed", s.VehicleDesignation);
        Assert.True(s.IsProfileKnown);
        Assert.Equal("impuls", s.ProfileId);
        var expected = LastNumber(msgs, ImpulsVelocity);
        Assert.NotNull(expected);
        Assert.Equal(expected, s.SpeedKmh?.Value);
        Assert.NotNull(s.BrakeCylinderBar);
        Assert.NotNull(s.BrakePipeBar);
        Assert.Equal(EmergencyBrakeState.Off, s.Emergency);
        Assert.False(s.IsEngaged);
        Assert.Null(s.SpeedRegulator);
        // Reading only: nothing but catalog requests was published.
        Assert.All(transport.Published, p => Assert.Equal("request_topics", p.Topic));
    }

    [Fact]
    public async Task ElfSessionStart_UnknownVehicle_General()
    {
        var (client, msgs) = await StartAsync("elf-session-start.jsonl");
        await using var _ = client;
        await JsonlReplay.PlayAsync(transport, time, msgs);

        var s = client.Current;
        Assert.Equal(ConnectionState.Ready, s.Connection);
        Assert.Equal("EN76-022", s.VehicleDesignation);
        Assert.False(s.IsProfileKnown);
        Assert.Equal("general", s.ProfileId);
        Assert.Null(s.SpeedKmh); // unknown is null, never 0
        Assert.Null(s.BrakeCylinderBar);
        Assert.NotNull(s.NextSignal);
        Assert.Equal(ControlResult.Unsupported, await client.Controls.EmergencyBrakeAsync(true));
        Assert.All(transport.Published, p => Assert.Equal("request_topics", p.Topic));
    }

    [Fact]
    public async Task VehicleChange_Replay_SwitchesProfile()
    {
        var (client, part1) = await StartAsync("vehicle-change-1-impuls.jsonl");
        await using var _ = client;
        await JsonlReplay.PlayAsync(transport, time, part1);
        Assert.Equal("impuls", client.Current.ProfileId);
        Assert.True(client.Current.IsProfileKnown);
        Assert.NotNull(client.Current.SpeedKmh);

        var writesBefore = ControlWrites();
        var part2 = await ReconnectWithAsync(client, "vehicle-change-2-163.jsonl");
        await JsonlReplay.PlayAsync(transport, time, part2);

        var s = client.Current;
        Assert.Equal(ConnectionState.Ready, s.Connection);
        Assert.Equal("163", s.VehicleDesignation);
        Assert.Equal("163", s.ProfileId);
        Assert.True(s.IsProfileKnown);
        Assert.NotNull(s.SpeedRegulator);
        // No stale Impuls speed: the speed is the 163's own (or unknown if the recording never pushed it).
        Assert.Null(client.Raw.Get(ImpulsVelocity));
        var expected = LastNumber(part2, Cd163Speedometer);
        Assert.NotNull(expected);
        Assert.Equal(expected, s.SpeedKmh?.Value);
        Assert.Equal(Cd163Speedometer, s.SpeedSource);
        Assert.NotEqual(DistanceSource.Odometer, s.DistanceSource);
        Assert.Equal(writesBefore, ControlWrites());
    }

    [Fact]
    public async Task Reconnect_Replay_ReturnsToReady()
    {
        var (client, part1) = await StartAsync("reconnect-1-163.jsonl");
        await using var _ = client;
        await JsonlReplay.PlayAsync(transport, time, part1);
        Assert.Equal("163", client.Current.ProfileId);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);

        Assert.Equal(ControlResult.Ok, client.Controls.Engage());
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
        Assert.True(client.Current.IsEngaged);

        var writesBefore = ControlWrites();
        var part2 = await ReconnectWithAsync(client, "reconnect-2-163.jsonl");
        await JsonlReplay.PlayAsync(transport, time, part2);

        var s = client.Current;
        Assert.Equal(ConnectionState.Ready, s.Connection);
        Assert.Equal("163", s.VehicleDesignation);
        Assert.Equal("163", s.ProfileId);
        Assert.True(s.IsProfileKnown);
        // Neither the latched EB nor the engagement survives the reconnect, and nothing is written on its own.
        Assert.Equal(EmergencyBrakeState.Off, s.Emergency);
        Assert.False(s.IsEngaged);
        Assert.Equal(writesBefore, ControlWrites());
        var expected = LastNumber(part2, Cd163Speedometer);
        Assert.NotNull(expected);
        Assert.Equal(expected, s.SpeedKmh?.Value);
    }
}
