// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Motion;

/// <summary>Counts down a caller-supplied distance to a stop point. Remaining may go negative (overshoot).</summary>
public sealed class StopTargetTracker
{
    private double? _armedMeters;
    private double _startDistance;

    public void Arm(double meters, double distanceNow)
    {
        _armedMeters = meters;
        _startDistance = distanceNow;
    }

    public void Cancel() => _armedMeters = null;

    public StopTargetState? Get(double? distanceNow, DistanceSource source)
    {
        if (_armedMeters is not { } armed || distanceNow is not { } now) return null;
        return new StopTargetState(armed, armed - (now - _startDistance), source);
    }
}
