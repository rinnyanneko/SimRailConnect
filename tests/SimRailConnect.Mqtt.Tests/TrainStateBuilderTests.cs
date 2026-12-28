// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using SimRailConnect.Mqtt.Profiles;
using SimRailConnect.Mqtt.Protocol;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Tests;

public class TrainStateBuilderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static ResolvedProfile Profile(bool known, params (string Key, ReadingMap Map)[] readings)
    {
        var dict = new Dictionary<string, ReadingMap>();
        foreach (var (k, m) in readings) dict[k] = m;
        var p = new VehicleProfile("fake", [], [], dict, new Dictionary<string, HandleDef>(), CommandMap.Empty);
        return new ResolvedProfile(p, known);
    }

    private static TrainState Build(TopicStore store, ResolvedProfile? p) =>
        TrainStateBuilder.Build(store, p, "EN57", ConnectionState.Ready, TrainState.Disconnected);

    [Fact]
    public void Build_AppliesScale()
    {
        var store = new TopicStore();
        store.SetPushed("fake/velocity", new TopicValue(10f, null), T0);
        var s = Build(store, Profile(true, (ReadingKeys.Speed, new ReadingMap("fake/velocity", 3.6, 0, 0.5))));
        Assert.Equal(36, s.SpeedKmh!.Value, 6);
        Assert.Equal("fake/velocity", s.SpeedSource);
        Assert.Equal(0.5, s.SpeedResolution);
        Assert.Equal(T0, s.SpeedKmh.ReceivedAt);
        Assert.Equal(ConnectionState.Ready, s.Connection);
        Assert.Equal("EN57", s.VehicleDesignation);
        Assert.Equal("fake", s.ProfileId);
        Assert.True(s.IsProfileKnown);
    }

    [Fact]
    public void Build_UnknownProfile_SpeedIsNull()
    {
        var store = new TopicStore();
        store.SetPushed("physics_output_impuls/velocity", new TopicValue(10f, null), T0);
        var s = Build(store, Profile(false));
        Assert.Null(s.SpeedKmh);
        Assert.Null(s.SpeedSource);
        Assert.False(s.IsProfileKnown);
    }

    [Fact]
    public void Build_NullProfile_AllUnknown()
    {
        var s = Build(new TopicStore(), null);
        Assert.Null(s.ProfileId);
        Assert.Null(s.SpeedKmh);
        Assert.False(s.IsProfileKnown);
    }

    [Fact]
    public void Build_GameTimeNeedsAllThree()
    {
        var store = new TopicStore();
        store.SetPushed("t/h", new TopicValue(12f, null), T0);
        store.SetPushed("t/m", new TopicValue(30f, null), T0.AddSeconds(1));
        var p = Profile(true,
            (ReadingKeys.TimeHours, new ReadingMap("t/h")),
            (ReadingKeys.TimeMinutes, new ReadingMap("t/m")),
            (ReadingKeys.TimeSeconds, new ReadingMap("t/s")));
        Assert.Null(Build(store, p).GameTime);

        store.SetPushed("t/s", new TopicValue(5f, null), T0.AddSeconds(2));
        var s = Build(store, p);
        Assert.Equal(new TimeOnly(12, 30, 5), s.GameTime!.Value);
        Assert.Equal(T0.AddSeconds(2), s.GameTime.ReceivedAt);
    }

    [Fact]
    public void Build_TimestampIsReceivedAt()
    {
        var store = new TopicStore();
        var at = T0.AddMinutes(7);
        store.SetPushed("trainset/braking_factor", new TopicValue(0.8f, null), at);
        var s = Build(store, Profile(true, (ReadingKeys.BrakingFactor, new ReadingMap("trainset/braking_factor"))));
        Assert.Equal(at, s.BrakingFactor!.ReceivedAt);
        Assert.Equal(0.8, s.BrakingFactor.Value, 5);
    }

    [Fact]
    public void Build_BoolsDirectionAndSignal()
    {
        var store = new TopicStore();
        store.SetPushed("b", new TopicValue(1f, null), T0);
        store.SetPushed("dn", new TopicValue(0f, null), T0);
        store.SetPushed("df", new TopicValue(0f, null), T0);
        store.SetPushed("dr", new TopicValue(1f, null), T0);
        store.SetPushed("sd", new TopicValue(300f, null), T0);
        store.SetPushed("ss", new TopicValue(32767f, null), T0);
        var p = Profile(true,
            (ReadingKeys.IsBotDriving, new ReadingMap("b")),
            (ReadingKeys.DirectionForward, new ReadingMap("df")),
            (ReadingKeys.DirectionNeutral, new ReadingMap("dn")),
            (ReadingKeys.DirectionReverse, new ReadingMap("dr")),
            (ReadingKeys.ShpLamp, new ReadingMap("missing")),
            (ReadingKeys.NextSignalDistance, new ReadingMap("sd")),
            (ReadingKeys.NextSignalSpeed, new ReadingMap("ss")));
        var s = Build(store, p);
        Assert.True(s.IsBotDriving!.Value);
        Assert.Equal(TrainDirection.Reverse, s.Direction!.Value);
        Assert.Null(s.Security.ShpLamp);
        Assert.Null(s.Doors);
        Assert.True(s.NextSignal!.IsUnlimited);
        Assert.Equal(300, s.NextSignal.DistanceMeters);
    }

    [Fact]
    public void Build_CarriesNonTopicFields()
    {
        var carry = TrainState.Disconnected with
        {
            Emergency = EmergencyBrakeState.Active,
            IsEngaged = true,
            StopTarget = new StopTargetState(100, 40, DistanceSource.IntegratedSpeed),
            DistanceMeters = new Reading<double>(55, T0),
            DistanceSource = SimRailConnect.Mqtt.DistanceSource.IntegratedSpeed,
        };
        var s = TrainStateBuilder.Build(new TopicStore(), Profile(true), "x", ConnectionState.Connected, carry);
        Assert.Equal(EmergencyBrakeState.Active, s.Emergency);
        Assert.True(s.IsEngaged);
        Assert.Equal(40, s.StopTarget!.RemainingMeters);
        Assert.Equal(55, s.DistanceMeters!.Value);
    }

    [Fact]
    public void Disconnected_IsAllUnknown()
    {
        var d = TrainState.Disconnected;
        Assert.Equal(ConnectionState.Disconnected, d.Connection);
        Assert.Null(d.SpeedKmh);
        Assert.Equal(EmergencyBrakeState.Off, d.Emergency);
        Assert.False(d.IsEngaged);
    }

    [Fact]
    public void ParkingBrakeActive_FromReading_NullWhenUnknown()
    {
        var profile = new ResolvedProfile(
            new SimRailConnect.Mqtt.Profiles.VehicleProfile("x", [], [],
                new Dictionary<string, SimRailConnect.Mqtt.Profiles.ReadingMap>
                {
                    [SimRailConnect.Mqtt.Profiles.ReadingKeys.ParkingBrakeActive] = new("physics_output_x/spring"),
                },
                new Dictionary<string, SimRailConnect.Mqtt.Profiles.HandleDef>(),
                SimRailConnect.Mqtt.Profiles.CommandMap.Empty),
            true);
        var store = new TopicStore();
        Assert.Null(Build(store, profile).ParkingBrakeActive);
        store.SetPushed("physics_output_x/spring", new TopicValue(1f, null), T0);
        Assert.True(Build(store, profile).ParkingBrakeActive!.Value);
        store.SetPushed("physics_output_x/spring", new TopicValue(0f, null), T0);
        Assert.False(Build(store, profile).ParkingBrakeActive!.Value);
    }
}
