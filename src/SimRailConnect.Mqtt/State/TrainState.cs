// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt;

public enum ConnectionState { Disconnected, Connecting, Connected, Ready }

public enum DistanceSource { Odometer, IntegratedSpeed }

public enum TrainDirection { Forward, Neutral, Reverse }

public enum EmergencyBrakeState { Off, Active, Recovering, RecoveryFailed }

/// <summary>The next signal ahead. SpeedKmh is null when unlimited or unknown.</summary>
public sealed record SignalInfo(
    double DistanceMeters,
    double? SpeedKmh,
    bool IsStop,
    bool IsUnlimited,
    double? NextSpeedKmh,
    bool NextIsUnlimited,
    double? ShuntingSpeedKmh,
    DateTimeOffset ReceivedAt);

public sealed record DoorState(bool? LeftOpen, bool? RightOpen);

public sealed record SecurityState(
    bool? ShpDisabled,
    bool? CaDisabled,
    bool? SifaDisabled,
    bool? EtcsDisabled,
    bool? ShpLamp,
    bool? CaLamp);

public sealed record StopTargetState(double ArmedMeters, double RemainingMeters, DistanceSource Source);

/// <summary>
/// The on-board speed regulator. <see cref="TargetKmh"/>: the target set through the library, rounded down to the
/// profile's setpoint values, or null when none is set. <see cref="IsCoasting"/>: coast was requested.
/// <see cref="Active"/>: whether the regulator reports itself active (reading non-zero), null when unknown.
/// </summary>
public sealed record SpeedRegulatorState(double? TargetKmh, bool IsCoasting, Reading<bool>? Active);

/// <summary>Typed snapshot of the train. Null means unknown, never zero.</summary>
public sealed record TrainState
{
    public ConnectionState Connection { get; init; }
    public string? VehicleDesignation { get; init; }
    public string? ProfileId { get; init; }
    public bool IsProfileKnown { get; init; }
    public Reading<bool>? IsBotDriving { get; init; }
    public Reading<double>? SpeedKmh { get; init; }
    public string? SpeedSource { get; init; }
    public double? SpeedResolution { get; init; }
    public Reading<double>? DistanceMeters { get; init; }
    public DistanceSource? DistanceSource { get; init; }
    public SignalInfo? NextSignal { get; init; }
    public Reading<double>? NextDistantSignalDistanceMeters { get; init; }
    public Reading<double>? BrakingFactor { get; init; }
    public Reading<double>? MassKg { get; init; }
    public Reading<double>? LengthMeters { get; init; }
    public Reading<TimeOnly>? GameTime { get; init; }
    public Reading<TrainDirection>? Direction { get; init; }
    public DoorState? Doors { get; init; }
    public Reading<double>? BrakeCylinderBar { get; init; }
    public Reading<double>? BrakePipeBar { get; init; }

    /// <summary>Parking (spring) brake applied, or null when the profile has no reading or it is not published yet.</summary>
    public Reading<bool>? ParkingBrakeActive { get; init; }
    public SecurityState Security { get; init; } = new(null, null, null, null, null, null);
    public EmergencyBrakeState Emergency { get; init; }
    public bool HasEmergencyRecovery { get; init; }
    public StopTargetState? StopTarget { get; init; }
    public bool IsEngaged { get; init; }

    /// <summary>The speed regulator, or null when the active profile has none.</summary>
    public SpeedRegulatorState? SpeedRegulator { get; init; }

    /// <summary>Everything unknown, Connection = Disconnected.</summary>
    public static TrainState Disconnected { get; } = new() { Connection = ConnectionState.Disconnected };
}
