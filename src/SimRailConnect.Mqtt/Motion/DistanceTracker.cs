// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Motion;

/// <summary>
/// Tracks travelled distance. Uses the odometer when the vehicle has one, otherwise integrates
/// speed with a zero-order hold (the game only pushes speed when it changes).
/// </summary>
public sealed class DistanceTracker
{
    private readonly bool _hasOdometer;
    private double? _odometer;
    private double _accumulated;
    private double _lastSpeedMs;
    private DateTimeOffset? _lastAt;

    public DistanceTracker(bool hasOdometer)
    {
        _hasOdometer = hasOdometer;
    }

    public DistanceSource Source => _hasOdometer ? DistanceSource.Odometer : DistanceSource.IntegratedSpeed;

    public void OnOdometer(double meters, DateTimeOffset at)
    {
        if (_hasOdometer) _odometer = meters;
    }

    public void OnSpeed(double kmh, DateTimeOffset at)
    {
        if (_hasOdometer) return;
        if (_lastAt is { } last)
        {
            var dt = (at - last).TotalSeconds;
            if (dt > 0) _accumulated += _lastSpeedMs * dt;
            else at = last; // out-of-order timestamp: keep the later one
        }
        _lastSpeedMs = kmh / 3.6;
        _lastAt = at;
    }

    public Reading<double>? GetDistance(DateTimeOffset now)
    {
        if (_hasOdometer)
            return _odometer is { } o ? new Reading<double>(o, now) : null;
        if (_lastAt is not { } last) return null;
        var dt = Math.Max(0, (now - last).TotalSeconds);
        return new Reading<double>(_accumulated + _lastSpeedMs * dt, now);
    }

    public void Reset()
    {
        _odometer = null;
        _accumulated = 0;
        _lastSpeedMs = 0;
        _lastAt = null;
    }
}
