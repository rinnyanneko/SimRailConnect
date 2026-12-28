// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Motion;

namespace SimRailConnect.Mqtt.Tests;

public class MotionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Integrate_ZeroOrderHold()
    {
        var tracker = new DistanceTracker(hasOdometer: false);
        tracker.OnSpeed(36, T0);
        Assert.Equal(100, tracker.GetDistance(T0.AddSeconds(10))!.Value, 1e-6);
        tracker.OnSpeed(0, T0.AddSeconds(10));
        Assert.Equal(100, tracker.GetDistance(T0.AddSeconds(20))!.Value, 1e-6);
        Assert.Equal(DistanceSource.IntegratedSpeed, tracker.Source);
    }

    [Fact]
    public void Integrate_NullBeforeFirstSpeed()
    {
        var tracker = new DistanceTracker(hasOdometer: false);
        Assert.Null(tracker.GetDistance(T0));
    }

    [Fact]
    public void Odometer_UsesLatest()
    {
        var tracker = new DistanceTracker(hasOdometer: true);
        tracker.OnOdometer(5, T0);
        tracker.OnOdometer(12, T0.AddSeconds(1));
        Assert.Equal(12, tracker.GetDistance(T0.AddSeconds(2))!.Value);
        Assert.Equal(DistanceSource.Odometer, tracker.Source);
    }

    [Fact]
    public void StopTarget_CountsDown()
    {
        var target = new StopTargetTracker();
        target.Arm(350, 1000);
        Assert.Equal(250, target.Get(1100, DistanceSource.Odometer)!.RemainingMeters, 1e-9);
        var over = target.Get(1400, DistanceSource.Odometer)!;
        Assert.Equal(-50, over.RemainingMeters, 1e-9);
        Assert.Equal(350, over.ArmedMeters);
        Assert.Null(target.Get(null, DistanceSource.Odometer));
    }

    [Fact]
    public void StopTarget_CancelClears()
    {
        var target = new StopTargetTracker();
        Assert.Null(target.Get(10, DistanceSource.Odometer));
        target.Arm(350, 1000);
        target.Cancel();
        Assert.Null(target.Get(1100, DistanceSource.Odometer));
    }
}
