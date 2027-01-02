// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Protocol;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Tests;

public class SignalDecoderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static RawReading R(float v) => new(new TopicValue(v, null), T0, RawSource.Pushed);

    [Fact]
    public void SignalDecoder_NoTarget()
    {
        Assert.Null(SignalDecoder.Decode(R(3.402823E+38f), R(100), R(0), null));
        Assert.True(SignalDecoder.IsNoTarget(3.402823E+38f));
        Assert.False(SignalDecoder.IsNoTarget(797f));
    }

    [Fact]
    public void SignalDecoder_MissingDistance_IsNull()
    {
        Assert.Null(SignalDecoder.Decode(null, R(100), null, null));
    }

    [Fact]
    public void SignalDecoder_Unlimited()
    {
        var s = SignalDecoder.Decode(R(797), R(32767), R(0), null);
        Assert.NotNull(s);
        Assert.Equal(797, s!.DistanceMeters);
        Assert.True(s.IsUnlimited);
        Assert.False(s.IsStop);
        Assert.Null(s.SpeedKmh);
        Assert.Equal(0, s.NextSpeedKmh);
        Assert.False(s.NextIsUnlimited);
        Assert.Equal(T0, s.ReceivedAt);
    }

    [Fact]
    public void SignalDecoder_Stop()
    {
        var s = SignalDecoder.Decode(R(500), R(0), null, null);
        Assert.True(s!.IsStop);
        Assert.False(s.IsUnlimited);
        Assert.Equal(0, s.SpeedKmh);
    }

    [Fact]
    public void SignalDecoder_MissingSpeed()
    {
        var s = SignalDecoder.Decode(R(500), null, R(32767), R(40));
        Assert.Null(s!.SpeedKmh);
        Assert.False(s.IsStop);
        Assert.False(s.IsUnlimited);
        Assert.True(s.NextIsUnlimited);
        Assert.Null(s.NextSpeedKmh);
        Assert.Equal(40, s.ShuntingSpeedKmh);
    }
}
