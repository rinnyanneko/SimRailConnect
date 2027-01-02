// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using SimRailConnect.Mqtt.Cli;
using SimRailConnect.Mqtt.Profiles;
using SimRailConnect.Mqtt.Protocol;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Tests;

public class StateFormatterTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 11, 20, 33, 5, TimeSpan.Zero);

    [Fact]
    public void Format_UnknownShowsDash()
    {
        var text = StateFormatter.Format(TrainState.Disconnected);

        var line = Assert.Single(text.Split('\n'), l => l.TrimStart().StartsWith("SpeedKmh:", StringComparison.Ordinal));
        Assert.Contains("—", line);
    }

    [Fact]
    public void Format_ShowsSourceTopic()
    {
        var state = TrainState.Disconnected with
        {
            SpeedKmh = new Reading<double>(72.5, At),
            SpeedSource = "trainset/velocity",
        };

        var text = StateFormatter.Format(state);

        var line = Assert.Single(text.Split('\n'), l => l.TrimStart().StartsWith("SpeedKmh:", StringComparison.Ordinal));
        Assert.Contains("72.5", line);
        Assert.Contains("trainset/velocity", line);
        Assert.Contains(At.ToString("HH:mm:ss.fff"), line);
    }

    [Fact]
    public void Format_SpeedRegulatorShownOnlyWithRegulator()
    {
        static string? LineOf(string text, string name) =>
            Array.Find(text.Split('\n'), l => l.StartsWith(name + ":", StringComparison.Ordinal));

        var none = StateFormatter.Format(TrainState.Disconnected);
        Assert.Null(LineOf(none, "SpeedRegulatorTargetKmh"));
        Assert.Null(LineOf(none, "SpeedRegulatorCoasting"));
        Assert.Null(LineOf(none, "SpeedRegulatorActive"));

        var idle = StateFormatter.Format(TrainState.Disconnected with { SpeedRegulator = new SpeedRegulatorState(null, false, null) });
        Assert.Equal("SpeedRegulatorTargetKmh: none", LineOf(idle, "SpeedRegulatorTargetKmh"));
        Assert.Equal("SpeedRegulatorCoasting: False", LineOf(idle, "SpeedRegulatorCoasting"));
        Assert.Equal("SpeedRegulatorActive: —", LineOf(idle, "SpeedRegulatorActive"));

        var text = StateFormatter.Format(TrainState.Disconnected with
        {
            SpeedRegulator = new SpeedRegulatorState(70, true, new Reading<bool>(true, At)),
        });
        Assert.Equal("SpeedRegulatorTargetKmh: 70", LineOf(text, "SpeedRegulatorTargetKmh"));
        Assert.Equal("SpeedRegulatorCoasting: True", LineOf(text, "SpeedRegulatorCoasting"));
        Assert.Contains("True", LineOf(text, "SpeedRegulatorActive"));
    }

    [Fact]
    public void Unmapped_ExcludesProfileTopics()
    {
        var profile = new VehicleProfile(
            "test",
            [],
            [],
            new Dictionary<string, ReadingMap> { ["speed"] = new("trainset/velocity") },
            new Dictionary<string, HandleDef> { ["brake"] = new("trainset/main_brake", 0f) },
            CommandMap.Empty);
        var raw = new Dictionary<string, RawReading>
        {
            ["trainset/velocity"] = new(new TopicValue(1f, null), At, RawSource.Pushed),
            ["trainset/main_brake"] = new(new TopicValue(0f, null), At, RawSource.Pushed),
            ["trainset/zeta"] = new(new TopicValue(2f, null), At, RawSource.Pushed),
            ["trainset/alpha"] = new(new TopicValue(3f, null), At, RawSource.Catalog),
        };

        var result = StateFormatter.Unmapped(raw, profile);

        Assert.Equal(["trainset/alpha", "trainset/zeta"], result);
    }

    [Fact]
    public void Unmapped_ExcludesTheInterlockTopics()
    {
        var profile = new ProfileResolver(ProfileLoader.LoadGeneral(), ProfileLoader.LoadVehicles(null))
            .ResolveByDesignation("E6ACT-005").Effective;
        var interlock = profile.Commands.TractionInterlock!;
        string[] topics = [interlock.Feedback, interlock.BrakingWhile!.Topic];
        var raw = new Dictionary<string, RawReading>();
        foreach (var t in topics) raw[t] = new(new TopicValue(1f, null), At, RawSource.Pushed);

        Assert.Empty(StateFormatter.Unmapped(raw, profile));
    }

    [Fact]
    public void Format_ShowsTheParkingBrake()
    {
        var text = StateFormatter.Format(TrainState.Disconnected with { ParkingBrakeActive = new Reading<bool>(true, At) });

        Assert.Contains("\nParkingBrakeActive: True", text);
    }

    [Theory]
    [InlineData("--help", true)]
    [InlineData("-h", true)]
    public void Args_Help(string arg, bool help)
    {
        Assert.Equal(help, CliArgs.Parse([arg]).Help);
    }

    [Fact]
    public void Args_ParsesOptions()
    {
        var a = CliArgs.Parse(["--host", "10.0.0.2", "--port", "1884", "--profiles", "p", "--unmapped"]);

        Assert.Null(a.Error);
        Assert.Equal("10.0.0.2", a.Host);
        Assert.Equal(1884, a.Port);
        Assert.Equal("p", a.ProfileDirectory);
        Assert.True(a.Unmapped);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--port")]
    [InlineData("--port", "abc")]
    [InlineData("--host", "")]
    [InlineData("--host", " ")]
    public void Args_RejectsBad(params string[] args)
    {
        Assert.NotNull(CliArgs.Parse(args).Error);
    }
}
