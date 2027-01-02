// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System.Threading;
using System.Threading.Tasks;
using SimRailConnect.Mqtt.Controls;
using SimRailConnect.Mqtt.Tests.Fakes;

namespace SimRailConnect.Mqtt.Tests;

/// <summary>
/// Keeps the README usage sample compiling and running. The README creates the client with the public constructor;
/// here the same calls run against the internal constructor with a FakeTransport (no broker, no vehicle).
/// </summary>
public class ReadmeSampleTests
{
    [Fact]
    public async Task Sample_Compiles()
    {
        var transport = new FakeTransport();
        await using var client = new SimRailMqttClient(
            new SimRailMqttOptions { Host = "127.0.0.1", Port = 1883, ClientId = "sr-ats" },
            transport);

        var results = await Sample(client, CancellationToken.None);

        // No vehicle has been identified, so every command reports NotConnected (retry later); nothing throws.
        Assert.All(results, r => Assert.Equal(ControlResult.NotConnected, r));
        Assert.Null(client.Raw.Get("physics_output_163/ed_pressure"));
    }

    // Same calls as the README sample, after the client is constructed.
    private static async Task<ControlResult[]> Sample(SimRailMqttClient client, CancellationToken ct)
    {
        var results = new System.Collections.Generic.List<ControlResult>();

        client.StateChanged += (_, state) => { /* runs on a background thread */ };
        client.ConnectionChanged += (_, connection) => { /* runs on a background thread */ };
        await client.StartAsync(ct);

        TrainState state = client.Current;
        double? kmh = state.SpeedKmh?.Value;   // null = unknown, never 0
        if (state.Connection == ConnectionState.Ready && kmh is null)
        {
            // speed unknown: stay in the fault state
        }

        results.Add(client.Controls.Engage() == ControlResult.Ok
            ? await client.Controls.SetTractionAsync(0.4)
            : ControlResult.NotConnected);
        results.Add(await client.Controls.SetBrakeAsync(0.6));
        results.Add(await client.Controls.EmergencyBrakeAsync(true));
        results.Add(await client.Controls.SetDirectionAsync(TrainDirection.Forward));
        results.Add(await client.Controls.SetDoorsAsync(DoorSide.Right, open: true));

        if (client.Current.DistanceMeters is not null)
        {
            client.StopTarget.Arm(distanceMeters: 350);
            double? remaining = client.Current.StopTarget?.RemainingMeters;
            client.StopTarget.Cancel();
        }

        float? raw = client.Raw.Get("physics_output_163/ed_pressure");

        // README "車上調速器" snippet.
        if (client.Controls.HasSpeedRegulator && client.Controls.Engage() == ControlResult.Ok)
        {
            results.Add(await client.Controls.SetSpeedTargetAsync(80));
            results.Add(await client.Controls.CoastAsync());
            double? target = client.Current.SpeedRegulator?.TargetKmh;
        }
        results.Add(await client.Controls.SetSpeedTargetAsync(80));
        results.Add(await client.Controls.CoastAsync());
        return results.ToArray();
    }
}
