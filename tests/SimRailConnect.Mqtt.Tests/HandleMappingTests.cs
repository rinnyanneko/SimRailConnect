// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System.Collections.Generic;
using SimRailConnect.Mqtt.Controls;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Tests;

public class HandleMappingTests
{
    private static readonly RangeMapping Et22 = new([
        new RangeSegment(0, 0, 2f, 2f),
        new RangeSegment(0.01, 1, 3.5f, 5.5f),
    ]);

    private static readonly PositionLevel[] Positions = [
        new PositionLevel(1f, 0),
        new PositionLevel(2f, 0.5),
        new PositionLevel(3f, 1),
    ];

    private static SteppedMapping Stepped(params FeedbackTerm[] feedback) =>
        new(Decrease: 3f, Hold: 4f, Increase: 5f, Feedback: feedback, FeedbackMax: 4, Deadband: 0.1);

    [Fact]
    public void Range_ET22Style()
    {
        Assert.Equal(2f, RangeMapper.Map(Et22, 0), 4);
        Assert.Equal(5.5f, RangeMapper.Map(Et22, 1), 4);
        Assert.Equal(4.5f, RangeMapper.Map(Et22, 0.505), 4);
        Assert.Equal(3.5f, RangeMapper.Map(Et22, 0.005), 4);
    }

    [Fact]
    public void Range_SharedNegative()
    {
        var m = new RangeMapping([new RangeSegment(0, 1, 0f, -1.001f)]);
        Assert.Equal(-1.001f, RangeMapper.Map(m, 1), 4);
    }

    [Fact]
    public void Range_ClampsInput()
    {
        Assert.Equal(RangeMapper.Map(Et22, 1), RangeMapper.Map(Et22, 1.7));
        Assert.Equal(RangeMapper.Map(Et22, 0), RangeMapper.Map(Et22, -0.2));
    }

    [Fact]
    public void Positions_AtLeast()
    {
        var m = new PositionsMapping(Positions, PositionRounding.AtLeast);
        Assert.Equal(2f, PositionsMapper.Map(m, 0.3));
        Assert.Equal(2f, PositionsMapper.Map(m, 0.5));
        Assert.Equal(3f, PositionsMapper.Map(m, 0.51));
    }

    [Fact]
    public void Positions_AtLeast_HairAboveNotchKeepsNotch()
    {
        var m = new PositionsMapping(Positions, PositionRounding.AtLeast);
        Assert.Equal(2f, PositionsMapper.Map(m, 0.5 + 1e-12));
        Assert.Equal(1f, PositionsMapper.Map(m, 1e-12));
    }

    [Fact]
    public void Positions_Nearest()
    {
        var m = new PositionsMapping(Positions, PositionRounding.Nearest);
        Assert.Equal(2f, PositionsMapper.Map(m, 0.3));
        Assert.Equal(2f, PositionsMapper.Map(m, 0.25));
    }

    [Fact]
    public void Stepped_Directions()
    {
        var m = Stepped(new FeedbackTerm("a", 1));
        Assert.Equal(5f, SteppedController.Next(m, 0.5, 1.0));
        Assert.Equal(4f, SteppedController.Next(m, 0.5, 2.05));
        Assert.Equal(3f, SteppedController.Next(m, 0.5, 3.0));
        Assert.Equal(4f, SteppedController.Next(m, 0.5, null));
    }

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(1.0, 2.05)]
    [InlineData(1.0, 3.0)]
    [InlineData(1.0, 9.0)]
    [InlineData(1.0, null)]
    [InlineData(1.5, 9.0)]
    public void Stepped_FullLevel_AlwaysIncrease(double level, double? feedback)
    {
        // Full brake (level >= 1) is not regulated: the handle stays at increase whatever the feedback says.
        Assert.Equal(5f, SteppedController.Next(Stepped(new FeedbackTerm("a", 1)), level, feedback));
    }

    [Theory]
    [InlineData(0.0, 3.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(0.0, null)]
    [InlineData(-0.5, 3.0)]
    public void Stepped_ZeroLevel_WritesReleased(double level, double? feedback)
    {
        // A handle with a running position goes there at demand 0, whatever the feedback says.
        var m = Stepped(new FeedbackTerm("a", 1)) with { Released = 1 };
        Assert.Equal(1f, SteppedController.Next(m, level, feedback));
        Assert.Equal(3f, SteppedController.Next(m, 0.5, 3.0)); // partial release still uses Decrease
        Assert.Equal(5f, SteppedController.Next(m, 1, 3.0));
    }

    [Fact]
    public void Stepped_FeedbackWeighted()
    {
        var m = Stepped(new FeedbackTerm("a", 1), new FeedbackTerm("b", 0.5));
        var values = new Dictionary<string, float?> { ["a"] = 2f, ["b"] = 2f };
        var fb = SteppedController.Feedback(m, t => values[t]);
        Assert.NotNull(fb);
        Assert.Equal(3.0, fb!.Value, 6);

        values["b"] = null;
        Assert.Null(SteppedController.Feedback(m, t => values[t]));
    }

    // Dragon 2, 2026-12-28: at speed the electric brake replaces the air brake and the cylinder stays empty, so the
    // braking demand is read from the brake pipe: 5.0 bar minus the pipe pressure.
    [Fact]
    public void Stepped_FeedbackOffset_MeasuresTheDropBelowARestingValue()
    {
        var m = new SteppedMapping(1, 2, 3, [new FeedbackTerm("pipe", -1)], 1.5, 0.05) { FeedbackOffset = 5 };
        Assert.Equal(0, SteppedController.Feedback(m, _ => 5f)!.Value, 5);
        Assert.Equal(0.5, SteppedController.Feedback(m, _ => 4.5f)!.Value, 5);
        Assert.Null(SteppedController.Feedback(m, _ => null));
        Assert.Equal(3f, SteppedController.Next(m, 0.5, SteppedController.Feedback(m, _ => 4.5f))); // target 4.25: more
        Assert.Equal(2f, SteppedController.Next(m, 0.5, SteppedController.Feedback(m, _ => 4.25f)));
        Assert.Equal(1f, SteppedController.Next(m, 0.5, SteppedController.Feedback(m, _ => 4f)));
    }
}
