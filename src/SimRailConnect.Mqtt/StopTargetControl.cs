// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;

namespace SimRailConnect.Mqtt;

/// <summary>Stop-point countdown for TASC; the remaining distance appears in <see cref="TrainState.StopTarget"/>.</summary>
public sealed class StopTargetControl
{
    private readonly SimRailMqttClient client;

    internal StopTargetControl(SimRailMqttClient client) => this.client = client;

    /// <summary>Arms a stop point <paramref name="distanceMeters"/> ahead of the current position.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The distance is negative, NaN or infinite.</exception>
    /// <exception cref="InvalidOperationException">The travelled distance is not known yet (no speed/odometer received).</exception>
    public void Arm(double distanceMeters) => client.ArmStopTarget(distanceMeters);

    /// <summary>Clears the stop point.</summary>
    public void Cancel() => client.CancelStopTarget();
}
