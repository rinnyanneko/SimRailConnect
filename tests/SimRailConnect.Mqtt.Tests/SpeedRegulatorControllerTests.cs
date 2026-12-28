// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Linq;
using SimRailConnect.Mqtt.Controls;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Tests;

public sealed class SpeedRegulatorControllerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static SpeedRegulatorDef Def(bool enable = true) => new(
        enable ? new RegulatorEnableDef("ctrl", 1f) : null,
        new RegulatorSetpointDef("sp", Enumerable.Range(0, 13).Select(i => i * 10f).ToArray(), 0f, 1000, 5000),
        new RegulatorModeDef("mode", 0f, 1f, 2f, 3f, 5.0));

    private static SpeedRegulatorController New(bool enable = true) => new(Def(enable));

    private static PendingWrite[] Run(SpeedRegulatorController c, DateTimeOffset now, double? speed = 0, bool braking = false)
        => c.Compute(now, speed, braking).ToArray();

    private static bool HasSp(PendingWrite[] w, float value) => w.Contains(new PendingWrite("sp", value));
    private static bool HasAnySp(PendingWrite[] w) => w.Any(x => x.Topic == "sp");

    [Theory]
    [InlineData(75, 70)]
    [InlineData(5, 0)]
    [InlineData(120, 120)]
    [InlineData(130, 120)]
    [InlineData(0, 0)]
    [InlineData(9.99, 0)]
    public void SetTarget_RoundsDown(double kmh, double expected)
    {
        var c = New();
        c.SetTarget(kmh);
        Assert.Equal(expected, c.TargetKmh);
    }

    [Fact]
    public void Compute_NoTarget_WritesNothing()
    {
        Assert.Empty(New().Compute(T0, 0, false));
    }

    [Fact]
    public void Compute_FirstTarget_EnableStartAndPress()
    {
        var c = New();
        c.SetTarget(60);
        Assert.Equal(
            [new PendingWrite("ctrl", 1f), new PendingWrite("mode", 3f), new PendingWrite("sp", 60f)],
            c.Compute(T0, 0, false));
    }

    [Fact]
    public void Compute_ReleasesAfterPressMs()
    {
        var c = New();
        c.SetTarget(60);
        Run(c, T0);
        Assert.False(HasAnySp(Run(c, T0.AddMilliseconds(999))));
        Assert.True(HasSp(Run(c, T0.AddMilliseconds(1000)), 0f));
    }

    [Fact]
    public void Compute_ModeTable()
    {
        double? ModeAt(Action<SpeedRegulatorController> setup, double? speed, bool braking)
        {
            var c = New();
            c.SetTarget(60);
            setup(c);
            return c.Compute(T0, speed, braking).Single(w => w.Topic == "mode").Value;
        }

        Assert.Equal(3.0, ModeAt(_ => { }, null, false));
        Assert.Equal(3.0, ModeAt(_ => { }, 4.9, false));
        Assert.Equal(2.0, ModeAt(_ => { }, 5, false));
        Assert.Equal(0.0, ModeAt(_ => { }, 50, true)); // brake busy: stop (R15), not coast
        Assert.Equal(0.0, ModeAt(_ => { }, 0, true));
        Assert.Equal(0.0, ModeAt(c => c.Coast(), 50, true)); // coast requested while the brake is busy: stop too
        Assert.Equal(1.0, ModeAt(c => c.Coast(), 50, false));
        Assert.Equal(0.0, ModeAt(c => c.SetTarget(0), 50, false));
    }

    private static float Mode(SpeedRegulatorController c, int ms, double? speed, bool braking = false)
        => Run(c, T0.AddMilliseconds(ms), speed, braking).Single(w => w.Topic == "mode").Value;

    private static SpeedRegulatorController NewWithStartMs()
    {
        var c = new SpeedRegulatorController(Def() with { Mode = new RegulatorModeDef("mode", 0f, 1f, 2f, 3f, 5.0, 4000) });
        c.SetTarget(60);
        return c;
    }

    // Measured 2026-12-28 (163_021-9): from stop straight to run gave no power for 25 s; after about 3 s in start it came.
    [Fact]
    public void Compute_AfterStopWhileRolling_StartsForStartMsBeforeRun()
    {
        var c = NewWithStartMs();
        Assert.Equal(0f, Mode(c, 0, 40, braking: true));
        Assert.Equal(3f, Mode(c, 100, 40));
        Assert.Equal(3f, Mode(c, 4000, 40));
        Assert.Equal(2f, Mode(c, 4100, 40));
        Assert.Equal(2f, Mode(c, 4200, 40));
        Assert.Equal(0f, Mode(c, 5000, 40, braking: true)); // stop again: the start has to be repeated
        Assert.Equal(3f, Mode(c, 5100, 40));
    }

    [Fact]
    public void Compute_CoastAfterRun_NeedsNoStart()
    {
        var c = NewWithStartMs();
        Mode(c, 0, 40);
        Assert.Equal(2f, Mode(c, 4000, 40));
        c.Coast();
        Assert.Equal(1f, Mode(c, 5000, 40));
        c.SetTarget(60);
        Assert.Equal(2f, Mode(c, 6000, 40));
    }

    [Fact]
    public void Compute_InterruptedStart_BeginsAgain()
    {
        var c = NewWithStartMs();
        Assert.Equal(3f, Mode(c, 0, 40));
        c.Coast();
        Assert.Equal(1f, Mode(c, 2000, 40));
        c.SetTarget(60);
        Assert.Equal(3f, Mode(c, 5000, 40));
        Assert.Equal(3f, Mode(c, 8900, 40));
        Assert.Equal(2f, Mode(c, 9000, 40));
    }

    [Fact]
    public void StopAndClear_StartIsNeededAgain()
    {
        foreach (var end in new Action<SpeedRegulatorController>[] { c => c.Stop(), c => c.Clear() })
        {
            var c = NewWithStartMs();
            Mode(c, 0, 40);
            Assert.Equal(2f, Mode(c, 4000, 40));
            end(c);
            c.SetTarget(60);
            Assert.Equal(3f, Mode(c, 5000, 40));
        }
    }

    [Fact]
    public void Compute_TargetAtNonZeroReleaseValue_StopAndNoPress()
    {
        var c = new SpeedRegulatorController(new SpeedRegulatorDef(
            null,
            new RegulatorSetpointDef("sp", [5f, 10f, 20f], 5f, 1000, 5000),
            new RegulatorModeDef("mode", 0f, 1f, 2f, 3f, 5.0)));
        c.SetTarget(7);
        Assert.Equal(5, c.TargetKmh);
        foreach (var ms in new[] { 0, 1000, 6000 })
        {
            var w = Run(c, T0.AddMilliseconds(ms), 50);
            Assert.False(HasAnySp(w));
            Assert.Contains(new PendingWrite("mode", 0f), w);
        }
    }

    [Fact]
    public void Compute_TargetZero_NoPress()
    {
        var c = New();
        c.SetTarget(0);
        foreach (var ms in new[] { 0, 500, 1000, 6000, 20000 })
        {
            var w = Run(c, T0.AddMilliseconds(ms), 50);
            Assert.False(HasAnySp(w));
            Assert.Contains(new PendingWrite("mode", 0f), w);
        }
    }

    [Fact]
    public void Compute_RepressAfterInterval()
    {
        var c = New();
        c.SetTarget(60);
        Run(c, T0);
        Run(c, T0.AddMilliseconds(1000));
        Assert.False(HasSp(Run(c, T0.AddMilliseconds(4999)), 60f));
        Assert.True(HasSp(Run(c, T0.AddMilliseconds(5000)), 60f));
    }

    [Fact]
    public void Compute_TargetChange_PressesAfterCurrentRelease()
    {
        var c = New();
        c.SetTarget(60);
        Run(c, T0);
        c.SetTarget(80);
        Assert.False(HasSp(Run(c, T0.AddMilliseconds(500)), 80f));
        Assert.True(HasSp(Run(c, T0.AddMilliseconds(1000)), 0f));
        Assert.True(HasSp(Run(c, T0.AddMilliseconds(1100)), 80f));
    }

    [Fact]
    public void Stop_WhilePressing_ReleasesThenStop()
    {
        var c = New();
        c.SetTarget(60);
        Run(c, T0);
        Assert.Equal(
            [new PendingWrite("sp", 0f), new PendingWrite("mode", 0f)],
            c.Stop());
        Assert.Null(c.TargetKmh);
        Assert.Empty(c.Compute(T0.AddMilliseconds(300), 10, false));
    }

    [Fact]
    public void Clear_WhilePressing_StillReleases()
    {
        var c = New();
        c.SetTarget(60);
        Run(c, T0);
        c.Clear();
        Assert.Equal([new PendingWrite("sp", 0f)], c.Compute(T0.AddMilliseconds(1000), 10, false));
    }

    [Fact]
    public void NoEnable_NoEnableWrite()
    {
        var c = New(enable: false);
        c.SetTarget(60);
        Assert.DoesNotContain(Run(c, T0), w => w.Topic == "ctrl");
    }

    [Fact]
    public void SetTargetZeroThenSixty_PressesAtOnce()
    {
        var c = New();
        c.SetTarget(0);
        Run(c, T0);
        c.SetTarget(60);
        Assert.True(HasSp(Run(c, T0.AddMilliseconds(100)), 60f));
    }

    [Fact]
    public void AfterStop_SameTarget_PressesAtOnce()
    {
        var c = New();
        c.SetTarget(60);
        Run(c, T0);
        c.Stop();
        c.SetTarget(60);
        Assert.True(HasSp(Run(c, T0.AddMilliseconds(300)), 60f));
    }

    [Fact]
    public void AfterClear_SameTarget_PressesAfterRelease()
    {
        var c = New();
        c.SetTarget(60);
        Run(c, T0);
        Run(c, T0.AddMilliseconds(1000));
        c.Clear();
        c.SetTarget(60);
        Assert.True(HasSp(Run(c, T0.AddMilliseconds(1100)), 60f));
    }

    [Fact]
    public void Coast_NoTarget_EnableAndCoastOnly()
    {
        var c = New();
        c.Coast();
        Assert.Equal([new PendingWrite("ctrl", 1f), new PendingWrite("mode", 1f)], c.Compute(T0, 30, false));
    }

    [Fact]
    public void LateCompute_ReleasesOnly_ThenPressesAgain()
    {
        var c = New();
        c.SetTarget(60);
        Run(c, T0);
        var late = Run(c, T0.AddMilliseconds(6000));
        Assert.Equal([new PendingWrite("sp", 0f)], late.Where(w => w.Topic == "sp"));
        Assert.True(HasSp(Run(c, T0.AddMilliseconds(6100)), 60f));
    }
}
