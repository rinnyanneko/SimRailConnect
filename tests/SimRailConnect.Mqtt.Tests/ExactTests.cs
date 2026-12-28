// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using Xunit;

namespace SimRailConnect.Mqtt.Tests;

public class ExactTests
{
    [Theory]
    [InlineData(-1.001f, -1.001f, true)]
    [InlineData(0f, -0f, true)]
    [InlineData(float.MaxValue, float.MaxValue, true)]
    [InlineData(float.NaN, float.NaN, false)]
    [InlineData(float.NaN, 0f, false)]
    [InlineData(null, null, true)]
    [InlineData(null, 0f, false)]
    [InlineData(0f, null, false)]
    public void Same_Float(float? a, float? b, bool expected) => Assert.Equal(expected, Exact.Same(a, b));

    [Fact]
    public void Same_NeighbouringValuesDiffer()
    {
        Assert.False(Exact.Same(0.8f, MathF.BitIncrement(0.8f)));
        Assert.False(Exact.Same(0.8, Math.BitIncrement(0.8)));
    }

    [Theory]
    [InlineData(0.5, 0.5, true)]
    [InlineData(0.0, -0.0, true)]
    [InlineData(double.NaN, double.NaN, false)]
    [InlineData(null, null, true)]
    [InlineData(null, 0.0, false)]
    public void Same_Double(double? a, double? b, bool expected) => Assert.Equal(expected, Exact.Same(a, b));
}
