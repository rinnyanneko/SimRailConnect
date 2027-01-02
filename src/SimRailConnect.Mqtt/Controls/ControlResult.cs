// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

namespace SimRailConnect.Mqtt.Controls;

/// <summary>Outcome of a control command.</summary>
public enum ControlResult
{
    Ok,
    NotEngaged,
    Unsupported,
    EmergencyActive,
    NotConnected,

    /// <summary>The profile reads the parking brake and it is applied; applying traction now would lock it in the vehicle.</summary>
    ParkingBrakeApplied,
}

/// <summary>Side of the train for door commands.</summary>
public enum DoorSide
{
    Left,
    Right,
}
