// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using SimRailConnect.Mqtt.Controls;
using SimRailConnect.Mqtt.State;
using SimRailConnect.Mqtt.Tests.Fakes;

namespace SimRailConnect.Mqtt.Tests;

public class SimRailMqttClientTests
{
    private const string Designation = "trainset/vehicle_designation";
    private const string Traction = "physics_input_test/traction";
    private const string MainBrake = "physics_input_test/main_brake";
    private const string DriveHandle = "physics_input_test/drive_handle";
    private const string UnlockButton = "physics_input_test/unlock_brake_pipe";
    private const string LockedLamp = "physics_output_test/brakepipelocked";
    private const string PipePressure = "physics_output_test/pipe_pressure";
    private const string Speed = "physics_output_test/speed";

    private static readonly string[] TestInputs = [Traction, MainBrake, DriveHandle];
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTransport transport = new();

    private SimRailMqttClient NewClient() => new(
        new SimRailMqttOptions
        {
            ProfileDirectory = Path.Combine(AppContext.BaseDirectory, "TestProfiles", "valid"),
            TimeProvider = time,
        },
        transport);

    private static byte[] Str(string s) => [0x02, .. Encoding.UTF8.GetBytes(s)];

    private static byte[] Num(float f)
    {
        var b = new byte[5];
        b[0] = 0x01;
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(1), f);
        return b;
    }

    private static string CatalogJson(IEnumerable<string> inputs, string value = "0") => JsonSerializer.Serialize(new
    {
        Inputs = inputs.Select(t => new { Topic = t, Type = "float", CurrentValue = value }).ToArray(),
        Outputs = new[] { new { Topic = "trainset/mass", Type = "float", CurrentValue = "50000" } },
    });

    /// <summary>Replies to request_topics; the callback gets the 1-based request number.</summary>
    private void ReplyCatalog(Func<int, string[]> inputs)
    {
        var n = 0;
        transport.AutoReply = (topic, _) => topic == "request_topics"
            ? ("request_topics_response", Str(CatalogJson(inputs(Interlocked.Increment(ref n)))))
            : null;
    }

    private int Requests => transport.Published.Count(p => p.Topic == "request_topics");

    private List<float> ValuesOf(string topic) => transport.Published
        .Where(p => p.Topic == topic)
        .Select(p => BinaryPrimitives.ReadSingleLittleEndian(p.Payload))
        .ToList();

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not met");
            await Task.Delay(5);
        }
    }

    private async Task TickAsync(SimRailMqttClient client, int count = 1)
    {
        for (var i = 0; i < count; i++)
        {
            var before = client.ControlTicks;
            time.Advance(Interval);
            await WaitUntil(() => client.ControlTicks > before);
        }
    }

    private async Task<SimRailMqttClient> ReadyAsync(string designation)
    {
        ReplyCatalog(_ => TestInputs);
        var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync(Designation, Str(designation));
        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready && client.Current.VehicleDesignation == designation);
        return client;
    }

    [Fact]
    public async Task Connects_SubscribesAndRequestsCatalog()
    {
        ReplyCatalog(_ => []);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);

        Assert.Contains("#", transport.Subscriptions);
        Assert.Contains(transport.Published, p => p.Topic == "request_topics" && Encoding.UTF8.GetString(p.Payload) == "all");
        Assert.Equal(ConnectionState.Connected, client.Current.Connection);
    }

    [Fact]
    public async Task CatalogWithoutInputs_Retries()
    {
        ReplyCatalog(n => n <= 2 ? [] : TestInputs);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        Assert.Equal(1, Requests);

        time.Advance(TimeSpan.FromMilliseconds(1900));
        await Task.Delay(20);
        Assert.Equal(1, Requests);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await WaitUntil(() => Requests == 2);
        Assert.Equal(ConnectionState.Connected, client.Current.Connection);

        // The next retry is armed when the reply is processed, which may lag the recorded publish: step the clock.
        for (var i = 0; i < 40 && Requests < 3; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }
        await WaitUntil(() => Requests == 3);
        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);

        time.Advance(TimeSpan.FromSeconds(2));
        await Task.Delay(50);
        Assert.Equal(3, Requests);
    }

    // Restarting the mission with the same vehicle keeps the connection and pushes no designation (values are pushed
    // only when they change), so an empty catalog is the only sign that the vehicle is gone (measured 2026-12-28).
    [Fact]
    public async Task Ready_CatalogLosesItsInputs_ForgetsTheVehicleAndDropsControl()
    {
        var loaded = true;
        ReplyCatalog(_ => Volatile.Read(ref loaded) ? ["physics_input_impuls/drive_handle", "physics_input_impuls/main_brake"] : []);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync("trainset/vehicle_designation", Str("36wed"));
        await transport.DeliverAsync("trainset/speed", Num(12));
        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal(ControlResult.Ok, client.Controls.Engage());
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));

        Volatile.Write(ref loaded, false);
        for (var i = 0; i < 100 && client.Current.Connection == ConnectionState.Ready; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }
        var s = client.Current;
        Assert.Equal(ConnectionState.Connected, s.Connection);
        Assert.Null(s.ProfileId);
        Assert.Null(s.VehicleDesignation);
        Assert.False(s.IsEngaged);
        Assert.Equal(EmergencyBrakeState.Off, s.Emergency);
        Assert.Null(s.SpeedKmh);
        Assert.DoesNotContain(client.Raw.Snapshot().Keys, k => k.StartsWith("physics_", StringComparison.Ordinal));
        Assert.Equal(ControlResult.NotConnected, client.Controls.Engage());

        var writes = transport.Published.Count(p => p.Topic != "request_topics");
        Volatile.Write(ref loaded, true);
        for (var i = 0; i < 100 && client.Current.Connection != ConnectionState.Ready; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);
        Assert.Equal("impuls", client.Current.ProfileId); // by the topics it uses
        Assert.False(client.Current.IsEngaged);
        Assert.Equal(writes, transport.Published.Count(p => p.Topic != "request_topics"));
    }

    [Fact]
    public async Task Ready_PolledCatalogWithInputs_KeepsControl()
    {
        ReplyCatalog(_ => TestInputs);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync("trainset/vehicle_designation", Str("TEST-1"));
        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal(ControlResult.Ok, client.Controls.Engage());
        var before = Requests;
        for (var i = 0; i < 200 && Requests < before + 2; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }
        Assert.True(Requests >= before + 2);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);
        Assert.True(client.Current.IsEngaged);
        Assert.Equal("TEST-1", client.Current.VehicleDesignation);
    }

    [Fact]
    public async Task CatalogRequestLost_RetriesUntilReady()
    {
        // Item 10: the first request (or its response) is lost; the client must not stay Connected forever.
        var n = 0;
        transport.AutoReply = (topic, _) => topic == "request_topics" && Interlocked.Increment(ref n) > 1
            ? ("request_topics_response", Str(CatalogJson(TestInputs)))
            : null;
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        Assert.Equal(1, Requests);
        Assert.Equal(ConnectionState.Connected, client.Current.Connection);

        time.Advance(TimeSpan.FromSeconds(2));
        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal(2, Requests);

        time.Advance(TimeSpan.FromSeconds(4));
        await Task.Delay(50);
        Assert.Equal(2, Requests); // no retries once Ready
    }

    [Fact]
    public async Task EchoedInputPublish_DoesNotOverwriteWrittenValue()
    {
        // Item 9: with '#', the broker echoes our raw float writes; a first byte of 0x02 would decode as text.
        await using var client = await ReadyAsync("TESTC");
        client.Controls.Engage();
        await client.Controls.SetBrakeAsync(0.5);
        await TickAsync(client);
        Assert.Equal(0.5f, client.Raw.Get(MainBrake));

        await transport.DeliverAsync(MainBrake, [0x02, 0x41, 0x42, 0x43]);
        await transport.DeliverAsync(MainBrake, Num(3));

        Assert.Equal(0.5f, client.Raw.Get(MainBrake));
        Assert.Equal(RawSource.Written, client.Raw.GetReading(MainBrake)!.Source);
        await TickAsync(client, 2);
        Assert.Equal(new[] { 0.5f }, ValuesOf(MainBrake));
    }

    [Fact]
    public async Task Ready_AfterDesignationAndCatalog()
    {
        ReplyCatalog(n => n == 1 ? [] : TestInputs);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.Connected, client.Current.Connection);

        await transport.DeliverAsync(Designation, Str("TESTC"));

        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal(2, Requests);
        Assert.Equal("test-client", client.Current.ProfileId);
        Assert.True(client.Current.IsProfileKnown);
        Assert.Equal("TESTC", client.Current.VehicleDesignation);
        Assert.Equal(50000, client.Current.MassKg?.Value);
    }

    [Fact]
    public async Task Ready_ByCatalogPrefix_WithoutDesignation()
    {
        ReplyCatalog(_ => ["physics_input_testshared/main_brake"]);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);

        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        Assert.True(client.Current.IsProfileKnown);
        Assert.Null(client.Current.VehicleDesignation);
    }

    [Fact]
    public async Task UnknownDesignation_FallsBackToCatalogPrefix()
    {
        // The designation arrives before the first catalog with inputs and no profile lists it (e.g. a new variant).
        ReplyCatalog(n => n == 1 ? [] : ["physics_input_testshared/main_brake"]);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync("physics_output_test/speed", Num(10));
        await transport.DeliverAsync(Designation, Str("SOMETHING-NEW"));

        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        Assert.True(client.Current.IsProfileKnown);
        Assert.Equal("SOMETHING-NEW", client.Current.VehicleDesignation);
        Assert.Equal(36, client.Current.SpeedKmh!.Value, 3); // values pushed before the pick are kept
    }

    [Fact]
    public async Task UnknownDesignation_UnknownPrefix_StaysGeneral()
    {
        ReplyCatalog(n => n == 1 ? [] : ["physics_input_somethingelse/main_brake"]);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync(Designation, Str("SOMETHING-NEW"));

        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal("general", client.Current.ProfileId);
        Assert.False(client.Current.IsProfileKnown);
    }

    [Fact]
    public async Task ActiveProfile_ByCatalogPrefix_ReturnsSelectedProfile()
    {
        ReplyCatalog(_ => ["physics_input_testshared/main_brake"]);
        await using var client = NewClient();
        Assert.Null(client.ActiveProfile);
        await client.StartAsync(CancellationToken.None);

        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal("test-stepped-shared", client.ActiveProfile?.Id);
    }

    [Fact]
    public async Task Disconnect_ClearsToUnknown()
    {
        await using var client = await ReadyAsync("TESTC");
        var changes = new List<ConnectionState>();
        client.ConnectionChanged += (_, s) => { lock (changes) changes.Add(s); };
        await transport.DeliverAsync(Speed, Num(50));
        Assert.Equal(50, client.Current.SpeedKmh?.Value);

        transport.Connectable = false;
        await transport.DropAsync();

        Assert.Null(client.Current.SpeedKmh);
        Assert.Null(client.Current.MassKg);
        Assert.Null(client.Current.ProfileId);
        Assert.Equal(ConnectionState.Disconnected, client.Current.Connection);
        Assert.Null(client.Raw.Get(Speed));
        lock (changes) Assert.Equal(ConnectionState.Disconnected, changes.Last());
    }

    [Fact]
    public async Task Reconnects_AfterDrop()
    {
        await using var client = await ReadyAsync("TESTC");
        transport.Connectable = false;
        await transport.DropAsync();
        time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(20);
        Assert.Equal(ConnectionState.Disconnected, client.Current.Connection);

        transport.Connectable = true;
        await AdvanceUntil(() => client.Current.Connection == ConnectionState.Ready);
        Assert.Equal(2, transport.Subscriptions.Count(s => s == "#"));
    }

    [Fact]
    public async Task SubscribeFails_LinkIsDroppedAndRetried()
    {
        ReplyCatalog(_ => TestInputs);
        var failures = 0;
        transport.SubscribeStep = _ => Interlocked.Increment(ref failures) == 1
            ? throw new InvalidOperationException("no answer")
            : Task.CompletedTask;
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.Disconnected, client.Current.Connection);
        Assert.False(transport.IsConnected);

        await AdvanceUntil(() => client.Current.Connection == ConnectionState.Ready);
    }

    [Fact]
    public async Task SubscribeNeverAnswered_IsGivenUpAndRetried()
    {
        ReplyCatalog(_ => TestInputs);
        var calls = 0;
        transport.SubscribeStep = ct => Interlocked.Increment(ref calls) == 1
            ? Task.Delay(Timeout.InfiniteTimeSpan, ct)
            : Task.CompletedTask;
        await using var client = NewClient();
        var start = client.StartAsync(CancellationToken.None);

        await AdvanceUntil(() => start.IsCompleted);
        await start;
        await AdvanceUntil(() => client.Current.Connection == ConnectionState.Ready);
    }

    [Fact]
    public async Task StopAsync_WhileStarting_LeavesNothingConnected()
    {
        ReplyCatalog(_ => TestInputs);
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ConnectStep = () => connecting.Task;
        await using var client = NewClient();
        var start = client.StartAsync(CancellationToken.None);

        var stop = client.StopAsync();
        connecting.SetResult();
        await start;
        await stop;

        Assert.False(transport.IsConnected);
        Assert.Equal(ConnectionState.Disconnected, client.Current.Connection);

        // It can be started again, with a working control loop.
        transport.ConnectStep = null;
        await client.StartAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);
        await TickAsync(client);
    }

    [Fact]
    public async Task StopThenStart_CatalogIsStillRetried()
    {
        ReplyCatalog(_ => []);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        // The catalog loop is busy with a slow request while the client is stopped and started.
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        transport.PublishStep = (topic, _) =>
            topic == "request_topics" && Interlocked.Exchange(ref waiting, 1) == 0 ? slow.Task : Task.CompletedTask;
        await AdvanceUntil(() => Volatile.Read(ref waiting) == 1);

        await client.StopAsync();
        await client.StartAsync(CancellationToken.None);
        slow.SetResult();
        await Task.Delay(50);
        var before = Requests;

        await AdvanceUntil(() => Requests > before);
    }

    /// <summary>Steps the clock until the condition holds.</summary>
    private async Task AdvanceUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }
        Assert.True(condition(), "condition not met within 20 s on the fake clock");
    }

    [Fact]
    public async Task ControlLoop_PublishesOnlyChanges()
    {
        await using var client = await ReadyAsync("TESTC");
        Assert.Equal(ControlResult.Ok, client.Controls.Engage());
        Assert.Equal(ControlResult.Ok, await client.Controls.SetBrakeAsync(0.5));

        await TickAsync(client, 3);

        var writes = transport.Published.Where(p => p.Topic == MainBrake).ToList();
        Assert.Single(writes);
        Assert.Equal(4, writes[0].Payload.Length);
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(writes[0].Payload));
        Assert.Empty(ValuesOf(Traction));
        Assert.Equal(0.5f, client.Raw.Get(MainBrake));
    }

    [Fact]
    public async Task VehicleChange_DropsEngagementWithoutWrites()
    {
        await using var client = await ReadyAsync("TESTC");
        client.Controls.Engage();
        await client.Controls.SetTractionAsync(0.5);
        await TickAsync(client);
        Assert.Equal(new[] { 0.5f }, ValuesOf(Traction));
        Assert.True(client.Current.IsEngaged);
        await transport.DeliverAsync(Speed, Num(40));
        var before = transport.Published.Count(p => p.Topic.StartsWith("physics_", StringComparison.Ordinal));

        await transport.DeliverAsync(Designation, Str("TEST1"));

        Assert.False(client.Current.IsEngaged);
        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        Assert.Null(client.Raw.Get(Speed));
        await TickAsync(client, 3);
        Assert.Equal(before, transport.Published.Count(p => p.Topic.StartsWith("physics_", StringComparison.Ordinal)));
        Assert.Equal(ControlResult.NotEngaged, await client.Controls.SetTractionAsync(0.5));
    }

    [Theory]
    [InlineData(Designation, "TEST1")]
    [InlineData("trainset/name", "second")]
    public async Task VehicleChange_ForgetsTheTrainsetValues(string topic, string value)
    {
        await using var client = await ReadyAsync("TESTC");
        await transport.DeliverAsync("trainset/name", Str("first"));
        await transport.DeliverAsync("trainset/next_signal_distance", Num(321));
        Assert.Equal(321, client.Current.NextSignal?.DistanceMeters);

        await transport.DeliverAsync(topic, Str(value));

        Assert.Null(client.Raw.Get("trainset/next_signal_distance"));
        Assert.Null(client.Current.NextSignal);
        Assert.Equal(50000, client.Current.MassKg?.Value); // from the catalog requested after the change
    }

    [Fact]
    public async Task TrainsetNameChange_IsVehicleChange_ClearsDesignation()
    {
        // Item 5: the designation belongs to the previous vehicle; the re-requested catalog picks the new profile.
        await using var client = await ReadyAsync("TESTC");
        await transport.DeliverAsync("trainset/name", Str("first"));
        await transport.DeliverAsync(Speed, Num(30));
        client.Controls.Engage();
        Assert.True(client.Current.IsEngaged);
        var requests = Requests;

        await transport.DeliverAsync("trainset/name", Str("second"));

        Assert.False(client.Current.IsEngaged);
        Assert.Null(client.Raw.Get(Speed));
        Assert.Null(client.Current.VehicleDesignation);
        Assert.Null(client.Raw.Get(Designation));
        Assert.False(client.Current.IsProfileKnown); // TestInputs carry no known prefix → general
        Assert.Equal(requests + 1, Requests);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);
        Assert.Equal(ControlResult.Ok, client.Controls.Engage());
    }

    [Fact]
    public async Task TrainsetNameChange_NewVehiclePrefixes_GetPrefixPickedProfile_ThenDesignationApplies()
    {
        await using var client = await ReadyAsync("TESTC");
        await transport.DeliverAsync("trainset/name", Str("first"));
        Assert.Equal("test-client", client.Current.ProfileId);
        ReplyCatalog(_ => ["physics_input_testshared/main_brake", Traction, MainBrake]);

        await transport.DeliverAsync("trainset/name", Str("second"));

        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        Assert.Null(client.Current.VehicleDesignation);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);

        await transport.DeliverAsync(Designation, Str("TESTC"));
        Assert.Equal("test-client", client.Current.ProfileId);
        Assert.Equal("TESTC", client.Current.VehicleDesignation);
    }

    [Fact]
    public async Task PrefixPick_UnknownDesignation_KeepsProfileAndLatchedEmergency()
    {
        // Item 4: an unknown designation must not replace a known prefix pick with the general profile.
        ReplyCatalog(_ => ["physics_input_testshared/main_brake", Traction, MainBrake]);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));

        await transport.DeliverAsync(Designation, Str("SOMETHING-NEW"));

        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        Assert.True(client.Current.IsProfileKnown);
        Assert.Equal("SOMETHING-NEW", client.Current.VehicleDesignation);
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
        client.Controls.Engage();
        Assert.Equal(ControlResult.EmergencyActive, await client.Controls.SetBrakeAsync(0.2));
    }

    [Fact]
    public async Task PrefixPick_DesignationOfProfileWithoutEb_WhileLatched_KeepsProfile()
    {
        ReplyCatalog(_ => ["physics_input_testshared/main_brake", Traction, MainBrake]);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));

        await transport.DeliverAsync(Designation, Str("TESTNOEB"));

        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
        Assert.Equal("TESTNOEB", client.Current.VehicleDesignation);
    }

    [Fact]
    public async Task FirstDesignation_ContradictingPrefixPick_SwapsProfileKeepsStore()
    {
        ReplyCatalog(_ => ["physics_input_testshared/main_brake", Traction, MainBrake]);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        await transport.DeliverAsync(Speed, Num(30)); // physics_output_* is pushed once only
        client.Controls.Engage();
        await client.Controls.SetTractionAsync(0.5);
        var before = transport.Published.Count(p => p.Topic.StartsWith("physics_", StringComparison.Ordinal));

        await transport.DeliverAsync(Designation, Str("TESTC"));

        Assert.Equal("test-client", client.Current.ProfileId);
        Assert.Equal("TESTC", client.Current.VehicleDesignation);
        Assert.Equal(30f, client.Raw.Get(Speed));
        Assert.Equal(30, client.Current.SpeedKmh?.Value);
        Assert.False(client.Current.IsEngaged);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);
        await TickAsync(client, 2);
        Assert.Equal(before, transport.Published.Count(p => p.Topic.StartsWith("physics_", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ProfileSwap_CarriesLatchedEmergency()
    {
        // Catalog-prefix pick = test-stepped-shared (EB main_brake = 5); designation TESTC swaps to test-client (EB = 8).
        ReplyCatalog(_ => ["physics_input_testshared/main_brake", Traction, MainBrake]);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        Assert.Equal("test-stepped-shared", client.Current.ProfileId);
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));
        Assert.Equal(new[] { 5f }, ValuesOf(MainBrake));

        await transport.DeliverAsync(Designation, Str("TESTC"));

        Assert.Equal("test-client", client.Current.ProfileId);
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
        await WaitUntil(() => ValuesOf(MainBrake).Count == 2);
        Assert.Equal(new[] { 5f, 8f }, ValuesOf(MainBrake));
        Assert.Equal(0f, ValuesOf(Traction).Last()); // new profile's traction cut

        Assert.Equal(ControlResult.Ok, client.Controls.Engage());
        Assert.Equal(ControlResult.EmergencyActive, await client.Controls.SetBrakeAsync(0.3));
        await TickAsync(client, 3);
        Assert.Equal(new[] { 5f, 8f }, ValuesOf(MainBrake));
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
    }

    /// <summary>FakeTimeProvider whose GetUtcNow can be made to throw (timers keep working).</summary>
    private sealed class FaultyClock(FakeTimeProvider inner) : TimeProvider
    {
        public volatile bool Fail;
        public override DateTimeOffset GetUtcNow() => Fail ? throw new InvalidOperationException("clock fault") : inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime, period);
    }

    [Fact]
    public async Task ControlLoop_SurvivesExceptionEscapingTick()
    {
        var clock = new FaultyClock(time);
        ReplyCatalog(_ => TestInputs);
        await using var client = new SimRailMqttClient(
            new SimRailMqttOptions
            {
                ProfileDirectory = Path.Combine(AppContext.BaseDirectory, "TestProfiles", "valid"),
                TimeProvider = clock,
            },
            transport);
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync(Designation, Str("TESTC"));
        await transport.DeliverAsync(Speed, Num(36));
        client.StopTarget.Arm(100); // armed: every tick rebuilds the state, which reads the clock outside the publish try

        clock.Fail = true;
        await TickAsync(client, 3);
        clock.Fail = false;

        client.Controls.Engage();
        await client.Controls.SetBrakeAsync(0.5);
        await TickAsync(client);
        Assert.Equal(new[] { 0.5f }, ValuesOf(MainBrake));
    }

    [Fact]
    public async Task ControlLoop_SurvivesPublishFailures()
    {
        await using var client = await ReadyAsync("TESTC");
        client.Controls.Engage();
        await client.Controls.SetBrakeAsync(0.5);
        transport.FailPublish = true;

        await TickAsync(client, 3);
        Assert.Empty(ValuesOf(MainBrake));

        transport.FailPublish = false;
        await TickAsync(client);
        Assert.Equal(new[] { 0.5f }, ValuesOf(MainBrake));
    }

    private async Task<SimRailMqttClient> RecoveringAsync()
    {
        var client = await ReadyAsync("TEST1");
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));
        Assert.Equal(5f, ValuesOf(MainBrake).Last());
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
        await transport.DeliverAsync(PipePressure, Num(5));

        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(false));
        Assert.Equal(EmergencyBrakeState.Recovering, client.Current.Emergency);
        await WaitUntil(() => ValuesOf(UnlockButton).Count == 1);
        return client;
    }

    [Fact]
    public async Task Emergency_RunsRecovery()
    {
        await using var client = await RecoveringAsync();
        Assert.Equal(1f, ValuesOf(MainBrake).Last());

        await transport.DeliverAsync(LockedLamp, Num(0));
        for (var i = 0; i < 100 && client.Current.Emergency != EmergencyBrakeState.Off; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5);
        }

        Assert.Equal(EmergencyBrakeState.Off, client.Current.Emergency);
        Assert.Equal(new[] { 1f, 0f }, ValuesOf(UnlockButton));
    }

    [Fact]
    public async Task EmergencyRelease_Engaged_DropsPreEbDemands()
    {
        var client = await ReadyAsync("TEST1");
        await using var _ = client;
        client.Controls.Engage();
        Assert.Equal(ControlResult.Ok, await client.Controls.SetTractionAsync(0.8));
        Assert.Equal(ControlResult.Ok, await client.Controls.SetBrakeAsync(0.4));
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));
        Assert.Equal(ControlResult.EmergencyActive, await client.Controls.SetTractionAsync(0.6));
        await transport.DeliverAsync(PipePressure, Num(5));
        await transport.DeliverAsync("physics_output_test/brakecyl_pressure", Num(3));

        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(false));
        await WaitUntil(() => ValuesOf(UnlockButton).Count == 1);
        await transport.DeliverAsync(LockedLamp, Num(0));
        for (var i = 0; i < 100 && client.Current.Emergency != EmergencyBrakeState.Off; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5);
        }
        Assert.Equal(EmergencyBrakeState.Off, client.Current.Emergency);
        Assert.True(client.Current.IsEngaged);

        var driveBefore = ValuesOf(DriveHandle).Count;
        var brakeBefore = ValuesOf(MainBrake).Count;
        await TickAsync(client, 5);
        var drive = ValuesOf(DriveHandle).Skip(driveBefore).ToList();
        var brake = ValuesOf(MainBrake).Skip(brakeBefore).ToList();
        Assert.DoesNotContain(0.8f, drive);
        Assert.DoesNotContain(0.6f, drive);
        Assert.All(drive, v => Assert.Equal(0f, v));
        Assert.NotEmpty(brake);
        Assert.Equal(0f, brake[0]); // decrease: the stepped brake releases
        Assert.DoesNotContain(2f, brake); // never increase (the pre-EB brake demand is gone)
    }

    [Fact]
    public async Task Impuls_ParkingBrakeAndTractionInterlock()
    {
        const string drive = "physics_input_impuls/drive_handle";
        const string bc = "physics_output_impuls/brakecyl_pressure";
        const string spring = "physics_output_impuls/spring_brake_active";
        var client = await ReadyAsync("36wed");
        await using var _ = client;
        Assert.Equal("impuls", client.Current.ProfileId);
        Assert.Null(client.Current.ParkingBrakeActive);
        client.Controls.Engage();

        await transport.DeliverAsync(spring, Num(1));
        Assert.True(client.Current.ParkingBrakeActive!.Value);
        Assert.Equal(ControlResult.ParkingBrakeApplied, await client.Controls.SetTractionAsync(0.5));
        await TickAsync(client, 3);
        Assert.Empty(ValuesOf(drive));

        await transport.DeliverAsync(spring, Num(0));
        await transport.DeliverAsync(bc, Num(2.0f));
        Assert.Equal(ControlResult.Ok, await client.Controls.SetTractionAsync(0.5));
        await TickAsync(client, 3);
        Assert.Equal(new[] { 0.001f }, ValuesOf(drive)); // traction 0% releases the brakes (published once)

        await transport.DeliverAsync(bc, Num(0.05f));
        await TickAsync(client, 3);
        Assert.Equal(new[] { 0.001f, 0f }, ValuesOf(drive)); // released: back to neutral, which clears a traction lock
        await transport.DeliverAsync(bc, Num(2.3f));         // the holding brake again
        await TickAsync(client, 7);
        Assert.Equal(new[] { 0.001f, 0f, 0.5f }, ValuesOf(drive));
    }

    [Fact]
    public async Task Disconnect_DuringRecovery_ResetsEmergency()
    {
        await using var client = await RecoveringAsync();
        var unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, _) => Interlocked.Increment(ref unobserved);
        TaskScheduler.UnobservedTaskException += onUnobserved;
        try
        {
            transport.Connectable = false;
            await transport.DropAsync();
            Assert.Equal(EmergencyBrakeState.Off, client.Current.Emergency);
            Assert.Equal(ConnectionState.Disconnected, client.Current.Connection);
            var count = ValuesOf(UnlockButton).Count;

            for (var i = 0; i < 5; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(50));
                await Task.Delay(5);
            }
            transport.Connectable = true;
            time.Advance(TimeSpan.FromSeconds(1));
            await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
            for (var i = 0; i < 10; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(50));
                await Task.Delay(5);
            }

            Assert.Equal(count, ValuesOf(UnlockButton).Count);
            Assert.Equal(EmergencyBrakeState.Off, client.Current.Emergency);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.Equal(0, unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
    }

    [Fact]
    public async Task RecoveryTimeout_AfterSetStep_ReturnsEbHandleToEb()
    {
        // Item 2: the set step moved main_brake to 1, then holdUntil times out → main_brake back at EB (5).
        await using var client = await RecoveringAsync();
        Assert.Equal(1f, ValuesOf(MainBrake).Last());
        for (var i = 0; i < 200 && client.Current.Emergency != EmergencyBrakeState.RecoveryFailed; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5);
        }

        Assert.Equal(EmergencyBrakeState.RecoveryFailed, client.Current.Emergency);
        Assert.Equal(5f, ValuesOf(MainBrake).Last());
        Assert.Equal(0f, ValuesOf(UnlockButton).Last());
        Assert.Equal(0f, ValuesOf(DriveHandle).Last()); // traction cut again
    }

    [Fact]
    public async Task EmergencyRelease_WhileRecovering_ReturnsOkAndStartsNothing()
    {
        // Item 11.
        await using var client = await RecoveringAsync();
        var mainWrites = ValuesOf(MainBrake).Count;

        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(false));

        Assert.Equal(EmergencyBrakeState.Recovering, client.Current.Emergency);
        await Task.Delay(20);
        Assert.Single(ValuesOf(UnlockButton));
        Assert.Equal(mainWrites, ValuesOf(MainBrake).Count);
    }

    [Fact]
    public async Task EmergencyRelease_FromOff_NoRecovery_WritesRunning()
    {
        // Item 6: after a restart the state is Off but the in-game handle may still be at EB.
        await using var client = await ReadyAsync("TESTC");
        Assert.Equal(EmergencyBrakeState.Off, client.Current.Emergency);

        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(false));

        Assert.Equal(new[] { 0f }, ValuesOf(MainBrake));
        Assert.Equal(EmergencyBrakeState.Off, client.Current.Emergency);
    }

    [Fact]
    public async Task EmergencyRelease_FromOff_WithRecovery_RunsProcedure()
    {
        await using var client = await ReadyAsync("TEST1");

        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(false));

        Assert.Equal(EmergencyBrakeState.Recovering, client.Current.Emergency);
        await WaitUntil(() => ValuesOf(UnlockButton).Count == 1);
        Assert.Equal(new[] { 1f }, ValuesOf(MainBrake));
        await transport.DeliverAsync(LockedLamp, Num(0));
        await transport.DeliverAsync(PipePressure, Num(5));
        for (var i = 0; i < 100 && client.Current.Emergency != EmergencyBrakeState.Off; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5);
        }
        Assert.Equal(EmergencyBrakeState.Off, client.Current.Emergency);
    }

    [Fact]
    public async Task EmergencyRelease_FromOff_UnknownProfile_Unsupported()
    {
        await using var client = await ReadyAsync("UNKNOWN-VEHICLE");
        var before = transport.Published.Count;
        Assert.Equal(ControlResult.Unsupported, await client.Controls.EmergencyBrakeAsync(false));
        Assert.Equal(before, transport.Published.Count);
    }

    // The first recovery is still writing when it is cancelled and a second one starts.
    [Fact]
    public async Task CancelledRecovery_DoesNotFailTheNextOne()
    {
        await using var client = await RecoveringAsync();
        var failed = false;
        client.StateChanged += (_, s) => failed |= s.Emergency == EmergencyBrakeState.RecoveryFailed;
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        transport.PublishStep = (topic, payload) =>
            topic == UnlockButton && BinaryPrimitives.ReadSingleLittleEndian(payload.Span) == 0
                && Interlocked.Exchange(ref waiting, 1) == 0
                ? slow.Task
                : Task.CompletedTask;

        var on = client.Controls.EmergencyBrakeAsync(true);
        await WaitUntil(() => Volatile.Read(ref waiting) == 1);
        var off = client.Controls.EmergencyBrakeAsync(false);
        slow.SetResult();
        Assert.Equal(ControlResult.Ok, await on);
        Assert.Equal(ControlResult.Ok, await off);
        await WaitUntil(() => ValuesOf(UnlockButton).Count(v => v == 1) == 2); // pressed again by the second one
        await transport.DeliverAsync(LockedLamp, Num(0));

        await AdvanceUntil(() => client.Current.Emergency == EmergencyBrakeState.Off);
        Assert.False(failed);
    }

    [Fact]
    public async Task StopAsync_DuringRecovery_LetsGoOfTheButtonAndKeepsTheEmergencyBrake()
    {
        await using var client = await RecoveringAsync();
        transport.PublishStep = (_, _) => Task.Delay(30); // slower than the disconnect

        await client.StopAsync();

        Assert.Equal(0f, ValuesOf(UnlockButton).Last());
        Assert.Equal(5f, ValuesOf(MainBrake).Last());
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public async Task EmergencyOn_FromHandlerWhileRecoveryStarts_Wins()
    {
        await using var client = await ReadyAsync("TEST1");
        await client.Controls.EmergencyBrakeAsync(true);
        await transport.DeliverAsync(PipePressure, Num(5));
        Task<ControlResult>? eb = null;
        var fired = 0;
        client.StateChanged += (_, s) =>
        {
            if (s.Emergency == EmergencyBrakeState.Recovering && Interlocked.Exchange(ref fired, 1) == 0)
                eb = client.Controls.EmergencyBrakeAsync(true);
        };

        await client.Controls.EmergencyBrakeAsync(false);
        await WaitUntil(() => Volatile.Read(ref eb) is not null);
        Assert.Equal(ControlResult.Ok, await eb!);

        await transport.DeliverAsync(LockedLamp, Num(0)); // would let the recovery proceed
        for (var i = 0; i < 20; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5);
        }
        Assert.Equal(5f, ValuesOf(MainBrake).Last());
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
        Assert.Equal(0f, ValuesOf(UnlockButton).LastOrDefault()); // a pressed recovery button is still released
    }

    [Fact]
    public async Task EmergencyOn_FromHandlerDuringRelease_NoRecovery_Wins()
    {
        await using var client = await ReadyAsync("TESTC");
        await client.Controls.EmergencyBrakeAsync(true);
        Task<ControlResult>? eb = null;
        var armed = 0;
        client.StateChanged += (_, _) =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1) eb = client.Controls.EmergencyBrakeAsync(true);
        };

        Volatile.Write(ref armed, 1);
        await client.Controls.EmergencyBrakeAsync(false);
        await WaitUntil(() => Volatile.Read(ref eb) is not null);
        Assert.Equal(ControlResult.Ok, await eb!);

        await TickAsync(client, 2);
        Assert.Equal(8f, ValuesOf(MainBrake).Last());
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
    }

    [Fact]
    public async Task Emergency_WithoutRecovery_ReleasesImmediately()
    {
        await using var client = await ReadyAsync("TESTC");
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));
        Assert.Equal(8f, ValuesOf(MainBrake).Last());

        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(false));

        Assert.Equal(EmergencyBrakeState.Off, client.Current.Emergency);
        Assert.Equal(0f, ValuesOf(MainBrake).Last());
    }

    [Fact]
    public async Task EmergencyOn_RacingTick_EbIsLastWrite()
    {
        await using var client = await ReadyAsync("TESTC");
        client.Controls.Engage();
        await client.Controls.SetTractionAsync(0.3);
        await client.Controls.SetBrakeAsync(0.5);

        // Pause the tick inside its first publish (traction); the brake write of the same tick is still pending.
        using var entered = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var paused = 0;
        var catalog = transport.AutoReply;
        transport.AutoReply = (topic, payload) =>
        {
            if (topic == Traction && Interlocked.Exchange(ref paused, 1) == 0)
            {
                entered.Set();
                go.Wait(TimeSpan.FromSeconds(5));
            }
            return catalog!(topic, payload);
        };

        var advance = Task.Run(() => time.Advance(Interval));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var eb = Task.Run(() => client.Controls.EmergencyBrakeAsync(true));
        await Task.Delay(150);
        go.Set();
        await advance;
        Assert.Equal(ControlResult.Ok, await eb);
        await WaitUntil(() => ValuesOf(MainBrake).Count == 2);

        Assert.Equal(new[] { 0.5f, 8f }, ValuesOf(MainBrake));
        await TickAsync(client, 2);
        Assert.Equal(8f, ValuesOf(MainBrake).Last());
    }

    [Fact]
    public async Task Controls_WhenNotConnected_ReturnNotConnected()
    {
        transport.Connectable = false;
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);

        Assert.Equal(ConnectionState.Disconnected, client.Current.Connection);
        Assert.Equal(ControlResult.NotConnected, client.Controls.Engage());
        Assert.Equal(ControlResult.NotConnected, await client.Controls.SetBrakeAsync(0.5));
        Assert.Equal(ControlResult.NotConnected, await client.Controls.EmergencyBrakeAsync(true));
        Assert.Equal(ControlResult.NotConnected, await client.Controls.SetDirectionAsync(TrainDirection.Forward));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Controls.SetBrakeAsync(double.NaN));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Controls.SetTractionAsync(double.PositiveInfinity));
    }

    [Fact]
    public async Task SetDirection_PressesThenReleases()
    {
        await using var client = await ReadyAsync("TESTC");
        Assert.Equal(ControlResult.NotEngaged, await client.Controls.SetDirectionAsync(TrainDirection.Forward));
        client.Controls.Engage();

        var press = client.Controls.SetDirectionAsync(TrainDirection.Forward);
        await WaitUntil(() => ValuesOf("physics_input_test/dir_forward").Count == 1);
        Assert.False(press.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(200));

        Assert.Equal(ControlResult.Ok, await press);
        Assert.Equal(new[] { 1f, 0f }, ValuesOf("physics_input_test/dir_forward"));
        Assert.Equal(ControlResult.Unsupported, await client.Controls.SetDoorsAsync(DoorSide.Right, true));
    }

    [Fact]
    public async Task StopTarget_CountsDownWithIntegratedSpeed()
    {
        await using var client = await ReadyAsync("TESTC");
        Assert.Throws<InvalidOperationException>(() => client.StopTarget.Arm(100));

        await transport.DeliverAsync(Speed, Num(36)); // 10 m/s
        client.StopTarget.Arm(100);
        Assert.Equal(100, client.Current.StopTarget!.RemainingMeters, 3);
        Assert.Equal(DistanceSource.IntegratedSpeed, client.Current.StopTarget.Source);

        time.Advance(TimeSpan.FromSeconds(2));
        await transport.DeliverAsync(Speed, Num(36));
        Assert.Equal(80, client.Current.StopTarget!.RemainingMeters, 3);

        client.StopTarget.Cancel();
        Assert.Null(client.Current.StopTarget);
        Assert.Throws<ArgumentOutOfRangeException>(() => client.StopTarget.Arm(double.NaN));
    }

    [Fact]
    public async Task Raw_ExposesStore()
    {
        await using var client = await ReadyAsync("TESTC");
        await transport.DeliverAsync("physics_output_test/ed_pressure", Num(1.5f));

        Assert.Equal(1.5f, client.Raw.Get("physics_output_test/ed_pressure"));
        Assert.Equal(time.GetUtcNow(), client.Raw.GetReading("physics_output_test/ed_pressure")!.ReceivedAt);
        Assert.True(client.Raw.Snapshot().ContainsKey("physics_output_test/ed_pressure"));
        Assert.Null(client.Raw.Get("nope"));
    }

    [Fact]
    public async Task ThrowingHandlers_DoNotBreakClient()
    {
        ReplyCatalog(_ => TestInputs);
        await using var client = NewClient();
        client.StateChanged += (_, _) => throw new InvalidOperationException("boom");
        client.ConnectionChanged += (_, _) => throw new InvalidOperationException("boom");
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync(Designation, Str("TESTC"));
        await transport.DeliverAsync(Speed, Num(20));

        Assert.Equal(20, client.Current.SpeedKmh?.Value);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);
    }

    // The last event a handler sees has to be the latest state, also when two threads change it.
    [Fact]
    public async Task Events_ArriveInOrder_WhenAHandlerIsSlow()
    {
        await using var client = await ReadyAsync("TESTC");
        using var busy = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var seen = new List<double?>();
        client.StateChanged += (_, s) =>
        {
            if (s.SpeedKmh?.Value is not 10) return;
            busy.Set();
            go.Wait(5000);
        };
        client.StateChanged += (_, s) => { lock (seen) seen.Add(s.SpeedKmh?.Value); };

        var slow = Task.Run(() => transport.DeliverAsync(Speed, Num(10)));
        Assert.True(busy.Wait(5000));
        await transport.DeliverAsync(Speed, Num(20));
        go.Set();
        await slow;

        Assert.Equal(new double?[] { 10, 20 }, seen);
        Assert.Equal(20, client.Current.SpeedKmh?.Value);
    }

    [Fact]
    public async Task Dispose_ReleasesWhenEngaged()
    {
        var client = await ReadyAsync("TESTC");
        client.Controls.Engage();
        await client.Controls.SetTractionAsync(0.5);
        await TickAsync(client);
        Assert.Equal(0.5f, ValuesOf(Traction).Last());

        await client.DisposeAsync();

        Assert.Equal(0f, ValuesOf(Traction).Last());
        Assert.False(transport.IsConnected);
        Assert.Equal(ConnectionState.Disconnected, client.Current.Connection);
    }

    [Fact]
    public async Task Dispose_WhenNotEngaged_WritesNothing()
    {
        var client = await ReadyAsync("TESTC");
        var before = transport.Published.Count;
        await client.DisposeAsync();
        Assert.Equal(before, transport.Published.Count);
    }

    // ---- speed regulator (spec 5.10) ----

    private const string RegEnable = "physics_input_reg/control_mode";
    private const string RegSetpoint = "physics_input_reg/speed_ctrl_rq";
    private const string RegMode = "physics_input_reg/driving_mode";
    private const string RegSpeed = "physics_output_reg/speedometer";
    private static readonly string[] RegInputs = [RegEnable, RegSetpoint, RegMode, "physics_input_reg/main_brake"];

    private async Task<SimRailMqttClient> ReadyRegAsync()
    {
        ReplyCatalog(_ => RegInputs);
        var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync(Designation, Str("reg"));
        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready && client.Current.ProfileId == "test-regulator");
        return client;
    }

    /// <summary>Ready on "reg", engaged, speed 0, target 60 set and pressed by one tick.</summary>
    private async Task<SimRailMqttClient> RegulatorPressedAsync()
    {
        var client = await ReadyRegAsync();
        Assert.Equal(ControlResult.Ok, client.Controls.Engage());
        await transport.DeliverAsync(RegSpeed, Num(0));
        await WaitUntil(() => client.Current.SpeedKmh?.Value == 0);
        Assert.Equal(ControlResult.Ok, await client.Controls.SetSpeedTargetAsync(60));
        await TickAsync(client);
        return client;
    }

    [Fact]
    public async Task Regulator_EndToEnd_PressAndRelease()
    {
        await using var client = await RegulatorPressedAsync();
        Assert.Equal(new[] { 1f }, ValuesOf(RegEnable));
        Assert.Equal(new[] { 3f }, ValuesOf(RegMode));
        Assert.Equal(new[] { 60f }, ValuesOf(RegSetpoint));
        Assert.Equal(60, client.Current.SpeedRegulator?.TargetKmh);

        await TickAsync(client, 10); // 1 s after the press
        Assert.Equal(new[] { 60f, 0f }, ValuesOf(RegSetpoint));
        Assert.Equal(new[] { 1f }, ValuesOf(RegEnable));
        Assert.Equal(60, client.Current.SpeedRegulator?.TargetKmh);
    }

    [Fact]
    public async Task Regulator_SpeedAbove5_Runs()
    {
        await using var client = await RegulatorPressedAsync();
        await transport.DeliverAsync(RegSpeed, Num(10));
        await WaitUntil(() => client.Current.SpeedKmh?.Value == 10);
        await TickAsync(client);
        Assert.Equal(new[] { 3f, 2f }, ValuesOf(RegMode));
    }

    [Fact]
    public async Task Regulator_Repress_NotDeduped()
    {
        await using var client = await RegulatorPressedAsync();
        await TickAsync(client, 50); // 5 s after the first press
        Assert.Equal(new[] { 60f, 0f, 60f }, ValuesOf(RegSetpoint));
    }

    [Fact]
    public async Task Regulator_Release_WritesStop()
    {
        await using var client = await RegulatorPressedAsync();
        Assert.Equal(ControlResult.Ok, await client.Controls.ReleaseAsync());
        Assert.Equal(new[] { 60f, 0f }, ValuesOf(RegSetpoint));
        Assert.Equal(new[] { 3f, 0f }, ValuesOf(RegMode));
        Assert.Null(client.Current.SpeedRegulator?.TargetKmh);
    }

    [Fact]
    public async Task Regulator_EmergencyBrake_StopsRegulatorAndDoesNotResume()
    {
        await using var client = await RegulatorPressedAsync();
        Assert.Equal(new[] { 60f }, ValuesOf(RegSetpoint));
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));
        Assert.Equal(new[] { 60f, 0f }, ValuesOf(RegSetpoint));
        Assert.Equal(new[] { 3f, 0f }, ValuesOf(RegMode));
        Assert.Equal(new[] { 6f }, ValuesOf("physics_input_reg/main_brake"));
        Assert.Null(client.Current.SpeedRegulator?.TargetKmh);

        var regTopics = new[] { RegEnable, RegSetpoint, RegMode };
        var before = transport.Published.Count(p => regTopics.Contains(p.Topic));
        await TickAsync(client, 60); // past the press and repress intervals
        Assert.Equal(before, transport.Published.Count(p => regTopics.Contains(p.Topic)));
        Assert.Null(client.Current.SpeedRegulator?.TargetKmh);
    }

    [Fact]
    public async Task Regulator_Coast_WritesCoast()
    {
        await using var client = await RegulatorPressedAsync();
        Assert.Equal(ControlResult.Ok, await client.Controls.CoastAsync());
        Assert.Equal(new SpeedRegulatorState(60, true, null), client.Current.SpeedRegulator);
        await TickAsync(client);
        Assert.Equal(new[] { 3f, 1f }, ValuesOf(RegMode));
    }

    [Fact]
    public async Task Regulator_ActiveReading()
    {
        await using var client = await ReadyRegAsync();
        Assert.NotNull(client.Current.SpeedRegulator);
        Assert.Null(client.Current.SpeedRegulator.Active);
        Assert.Null(client.Current.SpeedRegulator.TargetKmh);
        Assert.False(client.Current.SpeedRegulator.IsCoasting);
        await transport.DeliverAsync("physics_output_general/speed_ctrl_status", Num(1));
        await WaitUntil(() => client.Current.SpeedRegulator?.Active is not null);
        Assert.True(client.Current.SpeedRegulator!.Active!.Value);
    }

    [Fact]
    public async Task HasSpeedRegulator_ReflectsProfile()
    {
        ReplyCatalog(_ => RegInputs);
        await using var offline = NewClient();
        Assert.False(offline.Controls.HasSpeedRegulator);
        Assert.Equal(ControlResult.NotConnected, await offline.Controls.SetSpeedTargetAsync(60));
        Assert.Equal(ControlResult.NotConnected, await offline.Controls.CoastAsync());

        await using var client = await ReadyRegAsync();
        Assert.True(client.Controls.HasSpeedRegulator);
    }

    [Fact]
    public async Task HasSpeedRegulator_FalseWithoutBlock()
    {
        await using var client = await ReadyAsync("TESTC");
        Assert.False(client.Controls.HasSpeedRegulator);
        Assert.Null(client.Current.SpeedRegulator);
        client.Controls.Engage();
        Assert.Equal(ControlResult.Unsupported, await client.Controls.SetSpeedTargetAsync(60));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(-1)]
    public async Task SetSpeedTargetAsync_RejectsBadValues(double kmh)
    {
        await using var client = NewClient();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.Controls.SetSpeedTargetAsync(kmh));
    }

    // ---- the game's AI driver (measured on INT6, 2026-12-28, rec-20261228-214853 and rec-20261228-224040) ----
    // The AI moves the handles itself. A write by any client while it drives is ignored and makes the game take no MQTT
    // input at all: every input in the catalog has an empty value. Switching the AI off does not change that; a new
    // client connection does, for all clients.

    private const string BotDriving = "trainset/is_bot_driving";

    private readonly List<FakeTransport> extraConnections = new();
    private readonly List<string> clientIds = new();
    private volatile bool inputsAttached = true;

    private int ExtraConnections
    {
        get { lock (extraConnections) return extraConnections.Count; }
    }

    private async Task<SimRailMqttClient> ReadyWithAiAsync(Action? onExtraConnection = null, string designation = "TESTC")
    {
        transport.AutoReply = (topic, _) => topic == "request_topics"
            ? ("request_topics_response", Str(CatalogJson(TestInputs, inputsAttached ? "0" : "")))
            : null;
        transport.Connecting = id => clientIds.Add(id);
        var client = new SimRailMqttClient(
            new SimRailMqttOptions
            {
                ProfileDirectory = Path.Combine(AppContext.BaseDirectory, "TestProfiles", "valid"),
                TimeProvider = time,
            },
            transport,
            () =>
            {
                var extra = new FakeTransport
                {
                    Connecting = id =>
                    {
                        lock (extraConnections) clientIds.Add(id);
                        if (onExtraConnection is null) inputsAttached = true;
                        else onExtraConnection();
                    },
                };
                lock (extraConnections) extraConnections.Add(extra);
                return extra;
            });
        await client.StartAsync(CancellationToken.None);
        await transport.DeliverAsync(Designation, Str(designation));
        await WaitUntil(() => client.Current.Connection == ConnectionState.Ready);
        return client;
    }

    /// <summary><paramref name="written"/>: some client writes an input while the AI drives.</summary>
    private Task AiDrivesAsync(bool on, bool written = true)
    {
        if (on && written) inputsAttached = false;
        return transport.DeliverAsync(BotDriving, Num(on ? 1 : 0));
    }

    private async Task AdvanceAsync(TimeSpan duration)
    {
        for (var t = TimeSpan.Zero; t < duration; t += TimeSpan.FromMilliseconds(100))
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }
    }

    private int InputWrites => transport.Published.Count(p => p.Topic.StartsWith("physics_input_", StringComparison.Ordinal));

    [Fact]
    public async Task AiDriverOff_GameTakesNoInput_MakesOneExtraConnectionWithoutWriting()
    {
        await using var client = await ReadyWithAiAsync();
        await AiDrivesAsync(true);

        await AiDrivesAsync(false);
        await AdvanceAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, ExtraConnections);
        Assert.Equal(2, clientIds.Distinct().Count()); // the broker drops a client whose id connects again
        Assert.Empty(extraConnections[0].Published);
        Assert.Empty(extraConnections[0].Subscriptions);
        Assert.False(extraConnections[0].IsConnected);
        Assert.Equal(0, InputWrites);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);
    }

    [Fact]
    public async Task AiDriving_MakesNoExtraConnection()
    {
        await using var client = await ReadyWithAiAsync();

        await AiDrivesAsync(true);
        await AdvanceAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(0, ExtraConnections);
    }

    [Fact]
    public async Task AiDriverOff_InputsStillTaken_MakesNoExtraConnection()
    {
        await using var client = await ReadyWithAiAsync();
        await AiDrivesAsync(true, written: false);

        await AiDrivesAsync(false);
        await AdvanceAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(0, ExtraConnections);
    }

    [Fact]
    public async Task ExtraConnectionWithoutEffect_IsRepeatedAtTheCatalogRetryInterval()
    {
        await using var client = await ReadyWithAiAsync(onExtraConnection: () => { });
        await AiDrivesAsync(true);

        await AiDrivesAsync(false);
        await AdvanceAsync(TimeSpan.FromSeconds(10));

        Assert.InRange(ExtraConnections, 3, 6); // every 2 s
    }

    [Fact]
    public async Task ExtraConnectionFails_IsRepeated()
    {
        var failures = 0;
        await using var client = await ReadyWithAiAsync(onExtraConnection: () =>
        {
            if (Interlocked.Increment(ref failures) < 3) throw new InvalidOperationException("no connection");
            inputsAttached = true;
        });
        await AiDrivesAsync(true);

        await AiDrivesAsync(false);
        await AdvanceAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(3, ExtraConnections);
        Assert.Equal(ConnectionState.Ready, client.Current.Connection);
    }

    [Fact]
    public async Task InputsBack_DemandTheGameIgnored_IsWrittenAgain()
    {
        await using var client = await ReadyWithAiAsync(onExtraConnection: () => { });
        client.Controls.Engage();
        await AiDrivesAsync(true);
        await AiDrivesAsync(false);
        await client.Controls.SetBrakeAsync(0.5);
        await TickAsync(client, 3);
        Assert.Equal(new[] { 0.5f }, ValuesOf(MainBrake)); // the game ignored this one

        inputsAttached = true;
        await AdvanceAsync(TimeSpan.FromSeconds(6));

        Assert.Equal(new[] { 0.5f, 0.5f }, ValuesOf(MainBrake));
    }

    [Fact]
    public async Task AiTakesOver_OldDemandsDoNotComeBack()
    {
        await using var client = await ReadyWithAiAsync();
        client.Controls.Engage();
        await client.Controls.SetTractionAsync(0.5);
        await TickAsync(client);
        var before = InputWrites;

        await AiDrivesAsync(true);
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await AiDrivesAsync(false);
        await AdvanceAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(before, InputWrites);
        Assert.True(client.Current.IsEngaged);
        Assert.Equal(ControlResult.Ok, await client.Controls.SetTractionAsync(0.3));
        await TickAsync(client);
        Assert.Equal(0.3f, ValuesOf(Traction).Last());
    }

    // The AI has moved the handle since: the same demand as before is not a repetition.
    [Fact]
    public async Task AiDriverOff_SameDemandAsBefore_IsWritten()
    {
        await using var client = await ReadyWithAiAsync();
        client.Controls.Engage();
        await client.Controls.SetBrakeAsync(0.5);
        await TickAsync(client);
        await AiDrivesAsync(true, written: false);
        await AiDrivesAsync(false);
        Assert.Equal(new[] { 0.5f }, ValuesOf(MainBrake));

        await client.Controls.SetBrakeAsync(0.5);
        await TickAsync(client);

        Assert.Equal(new[] { 0.5f, 0.5f }, ValuesOf(MainBrake));
    }

    [Fact]
    public async Task AiDriverOff_LatchedEmergencyBrake_IsWrittenAgain()
    {
        await using var client = await ReadyWithAiAsync();
        await client.Controls.EmergencyBrakeAsync(true);
        await AiDrivesAsync(true, written: false);
        Assert.Equal(new[] { 8f }, ValuesOf(MainBrake));

        await AiDrivesAsync(false);
        await WaitUntil(() => ValuesOf(MainBrake).Count > 1);

        Assert.Equal(new[] { 8f, 8f }, ValuesOf(MainBrake));
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
    }

    [Fact]
    public async Task InputsBack_LatchedEmergencyBrake_IsWrittenAgain()
    {
        await using var client = await ReadyWithAiAsync(onExtraConnection: () => { });
        await AiDrivesAsync(true);
        await AiDrivesAsync(false);
        Assert.Equal(ControlResult.Ok, await client.Controls.EmergencyBrakeAsync(true));
        var ignored = ValuesOf(MainBrake);
        Assert.Single(ignored);

        inputsAttached = true;
        await AdvanceAsync(TimeSpan.FromSeconds(6));

        Assert.Equal(new[] { ignored[0], ignored[0] }, ValuesOf(MainBrake));
        Assert.Equal(EmergencyBrakeState.Active, client.Current.Emergency);
    }

    [Fact]
    public async Task InputsBack_AfterAFailedRecovery_EmergencyBrakeIsWrittenAgain()
    {
        await using var client = await ReadyWithAiAsync(onExtraConnection: () => { }, designation: "TEST1");
        await AiDrivesAsync(true);
        await AiDrivesAsync(false);
        await client.Controls.EmergencyBrakeAsync(true);
        await transport.DeliverAsync(PipePressure, Num(5));
        await client.Controls.EmergencyBrakeAsync(false);
        for (var i = 0; i < 200 && client.Current.Emergency != EmergencyBrakeState.RecoveryFailed; i++)
            await AdvanceAsync(TimeSpan.FromMilliseconds(100));
        Assert.Equal(EmergencyBrakeState.RecoveryFailed, client.Current.Emergency);
        var before = ValuesOf(MainBrake).Count;

        inputsAttached = true;
        await AdvanceAsync(TimeSpan.FromSeconds(6));

        Assert.Equal(new[] { 5f }, ValuesOf(MainBrake).Skip(before));
        Assert.Equal(EmergencyBrakeState.RecoveryFailed, client.Current.Emergency); // still for the user to retry
    }

    [Fact]
    public async Task ProfileSwap_KeepsAFailedRecovery()
    {
        ReplyCatalog(_ => ["physics_input_testshared/main_brake", Traction, MainBrake]);
        await using var client = NewClient();
        await client.StartAsync(CancellationToken.None);
        await client.Controls.EmergencyBrakeAsync(true);
        await transport.DeliverAsync(PipePressure, Num(5));
        await client.Controls.EmergencyBrakeAsync(false);
        await AdvanceUntil(() => client.Current.Emergency == EmergencyBrakeState.RecoveryFailed);

        await transport.DeliverAsync(Designation, Str("TESTC"));

        Assert.Equal("test-client", client.Current.ProfileId);
        await WaitUntil(() => ValuesOf(MainBrake).Last() == 8f); // the new profile's EB
        await TickAsync(client);
        Assert.Equal(EmergencyBrakeState.RecoveryFailed, client.Current.Emergency);
    }

    // Any write while the AI drives makes the game take no input at all.
    [Fact]
    public async Task AiTakesOver_WhileAKeyIsHeld_ItIsLetGoAfterwards()
    {
        await using var client = await RegulatorPressedAsync();
        var before = InputWrites;

        await transport.DeliverAsync(BotDriving, Num(1));
        await TickAsync(client, 20);
        Assert.Equal(before, InputWrites);

        await transport.DeliverAsync(BotDriving, Num(0));
        await TickAsync(client, 2);
        Assert.Equal(0f, ValuesOf(RegSetpoint).Last());
        Assert.Equal(before + 1, InputWrites); // and nothing else: the target is gone
    }

    // The brake the AI applied must not come off because we were releasing one before.
    [Fact]
    public async Task AiTakesOver_WhileABrakeIsReleasing_ItIsNotReleasedFurther()
    {
        await using var client = await ReadyRegAsync();
        const string brake = "physics_input_reg/main_brake";
        var cylinder = client.ActiveProfile!.Commands.Brake[0].Mapping is Profiles.SteppedMapping s ? s.Feedback[0].Topic : "";
        await transport.DeliverAsync(cylinder, Num(3));
        client.Controls.Engage();
        await client.Controls.SetBrakeAsync(0);
        await TickAsync(client);
        Assert.Equal(3f, ValuesOf(brake).Last()); // releasing
        var before = InputWrites;

        await transport.DeliverAsync(BotDriving, Num(1));
        await TickAsync(client, 5);
        await transport.DeliverAsync(BotDriving, Num(0));
        await TickAsync(client, 5);

        Assert.Equal(before, InputWrites);
        Assert.True(client.Current.IsEngaged);
    }

    [Fact]
    public async Task AiDriving_DemandIsWrittenOnlyAfterwards()
    {
        await using var client = await ReadyWithAiAsync();
        client.Controls.Engage();
        await AiDrivesAsync(true, written: false);
        Assert.Equal(ControlResult.Ok, await client.Controls.SetBrakeAsync(0.5));
        await TickAsync(client, 3);
        Assert.Equal(0, InputWrites);

        await AiDrivesAsync(false);
        await TickAsync(client);

        Assert.Equal(new[] { 0.5f }, ValuesOf(MainBrake));
    }
}
