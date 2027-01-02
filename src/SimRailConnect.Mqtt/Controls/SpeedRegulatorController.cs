// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Diagnostics;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Controls;

/// <summary>
/// Pure logic of a cruise-control style speed regulator: keeps a discrete setpoint pressed in
/// and drives the mode selector. Not thread-safe; callers serialise access. Time is passed in.
/// </summary>
internal sealed class SpeedRegulatorController(SpeedRegulatorDef def)
{
    private bool _coasting;
    private bool _pressing;
    private DateTimeOffset _pressStart;
    private float? _lastPressedValue;

    // Whether the lever has been in start long enough (StartMs) since it was last at stop or its position was unknown.
    private bool _started;
    private DateTimeOffset? _startSince;

    /// <summary>The rounded target speed, or null when there is no target.</summary>
    public double? TargetKmh { get; private set; }

    public bool IsCoasting => _coasting;

    /// <summary>No target, no coasting and no key held: the lever is not ours.</summary>
    public bool IsIdle => TargetKmh is null && !_coasting && !_pressing;

    /// <summary>
    /// Sets the target, rounded down to the nearest setpoint value; clears coast. The validator guarantees the
    /// smallest value is the release value, so a target below every other value becomes "stop" (never rounds up).
    /// </summary>
    public void SetTarget(double kmh)
    {
        Debug.Assert(double.IsFinite(kmh) && kmh >= 0);
        TargetKmh = RoundDown(kmh);
        _coasting = false;
    }

    /// <summary>The setpoint value <paramref name="kmh"/> rounds down to (the first value when below all others).</summary>
    public double RoundDown(double kmh)
    {
        var values = def.Setpoint.Values;
        double chosen = values[0];
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] <= kmh)
            {
                chosen = values[i];
            }
            else
            {
                break;
            }
        }
        return chosen;
    }

    /// <summary>True when <paramref name="kmh"/> rounds down to the stop (release) value.</summary>
    public bool IsStopTarget(double kmh) => Exact.Same(RoundDown(kmh), def.Setpoint.Values[0]);

    /// <summary>Requests coasting; the target is unchanged.</summary>
    public void Coast() => _coasting = true;

    /// <summary>
    /// Drops the target and coast; a key already pressed is still released on the next compute. Forgets the last
    /// pressed value, so the next target is pressed as soon as no key is held (no wait for the repress interval).
    /// </summary>
    public void Clear()
    {
        TargetKmh = null;
        _coasting = false;
        _lastPressedValue = null;
        _started = false; // the driver may move the lever now
        _startSince = null;
    }

    /// <summary>
    /// Computes the key and lever writes. <paramref name="brakeBusy"/> (brake demand &gt; 0 or a stepped brake still
    /// releasing) holds the lever at stop, even when coasting is requested (R15): on CD163 in automatic mode a target
    /// set while the brake is releasing locks traction until the lever passes through stop again.
    /// </summary>
    public IReadOnlyList<PendingWrite> Compute(DateTimeOffset now, double? speedKmh, bool brakeBusy)
    {
        var writes = new List<PendingWrite>(3);
        var sp = def.Setpoint;

        var justReleased = false;
        if (_pressing && now >= _pressStart + TimeSpan.FromMilliseconds(sp.PressMs))
        {
            writes.Add(new PendingWrite(sp.Topic, sp.ReleaseValue));
            _pressing = false;
            justReleased = true;
        }

        if (TargetKmh is null && !_coasting)
        {
            return writes;
        }

        if (def.Enable is { } enable)
        {
            writes.Add(new PendingWrite(enable.Topic, enable.On));
        }

        var mode = def.Mode;
        float lever;
        if (brakeBusy)
        {
            lever = mode.Stop;
        }
        else if (_coasting)
        {
            lever = mode.Coast;
        }
        else if (IsStopTarget(TargetKmh))
        {
            lever = mode.Stop;
        }
        else if (speedKmh is null || speedKmh < mode.StartUntilKmh || NeedsStart(now))
        {
            lever = mode.Start;
        }
        else
        {
            lever = mode.Run;
        }

        TrackStart(now, lever);
        writes.Add(new PendingWrite(mode.Topic, lever));

        if (TargetKmh is { } target && !_pressing && !justReleased)
        {
            var value = (float)target;
            if (!IsStopTarget(target)
                && (!Exact.Same(_lastPressedValue, value)
                    || now - _pressStart >= TimeSpan.FromMilliseconds(sp.RepressIntervalMs)))
            {
                writes.Add(new PendingWrite(sp.Topic, value));
                _pressing = true;
                _pressStart = now;
                _lastPressedValue = value;
            }
        }

        return writes;
    }

    /// <summary>After stop the lever has to stay in start for StartMs: going straight to run gives no power on CD163.</summary>
    private bool NeedsStart(DateTimeOffset now)
        => !_started && now - (_startSince ?? now) < TimeSpan.FromMilliseconds(def.Mode.StartMs);

    private void TrackStart(DateTimeOffset now, float lever)
    {
        var mode = def.Mode;
        if (Exact.Same(lever, mode.Start))
        {
            _startSince ??= now;
            return;
        }

        if (Exact.Same(lever, mode.Run))
        {
            _started = true;
        }
        else if (Exact.Same(lever, mode.Stop))
        {
            _started = false;
        }

        _startSince = null;
    }

    /// <summary>A target equal to the release value means "stop": lever at stop and no key press.</summary>
    private bool IsStopTarget(double? target) => target is { } t && Exact.Same((float)t, def.Setpoint.ReleaseValue);

    /// <summary>Releases a pressed key, writes the stop mode and clears the target (see <see cref="Clear"/>). Writes no enable.</summary>
    public IReadOnlyList<PendingWrite> Stop()
    {
        var writes = new List<PendingWrite>(2);
        if (_pressing)
        {
            writes.Add(new PendingWrite(def.Setpoint.Topic, def.Setpoint.ReleaseValue));
            _pressing = false;
        }

        writes.Add(new PendingWrite(def.Mode.Topic, def.Mode.Stop));
        Clear();
        return writes;
    }
}
