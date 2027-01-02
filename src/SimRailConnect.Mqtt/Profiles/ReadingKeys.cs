// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;

namespace SimRailConnect.Mqtt.Profiles;

/// <summary>Keys of <see cref="VehicleProfile.Readings"/> and fixed topics.</summary>
public static class ReadingKeys
{
    public const string Speed = "speed";
    public const string Odometer = "odometer";
    public const string BrakeCylinder = "brakeCylinder";
    public const string BrakePipe = "brakePipe";
    public const string NextSignalDistance = "nextSignalDistance";
    public const string NextSignalSpeed = "nextSignalSpeed";
    public const string NextSignalNextSpeed = "nextSignalNextSpeed";
    public const string NextSignalShuntingSpeed = "nextSignalShuntingSpeed";
    public const string NextDistantSignalDistance = "nextDistantSignalDistance";
    public const string BrakingFactor = "brakingFactor";
    public const string Mass = "mass";
    public const string Length = "length";
    public const string TimeHours = "timeHours";
    public const string TimeMinutes = "timeMinutes";
    public const string TimeSeconds = "timeSeconds";
    public const string IsBotDriving = "isBotDriving";
    public const string DirectionForward = "directionForward";
    public const string DirectionNeutral = "directionNeutral";
    public const string DirectionReverse = "directionReverse";
    public const string DoorLeftOpen = "doorLeftOpen";
    public const string DoorRightOpen = "doorRightOpen";
    public const string ShpDisabled = "shpDisabled";
    public const string CaDisabled = "caDisabled";
    public const string SifaDisabled = "sifaDisabled";
    public const string EtcsDisabled = "etcsDisabled";
    public const string ShpLamp = "shpLamp";
    public const string CaLamp = "caLamp";
    public const string SpeedRegulatorActive = "speedRegulatorActive";

    /// <summary>Parking (spring) brake applied. When mapped and true, traction and speed target commands are refused.</summary>
    public const string ParkingBrakeActive = "parkingBrakeActive";

    /// <summary>Every valid key of <see cref="VehicleProfile.Readings"/> (the topic constants below are not reading keys).</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Speed, Odometer, BrakeCylinder, BrakePipe,
        NextSignalDistance, NextSignalSpeed, NextSignalNextSpeed, NextSignalShuntingSpeed,
        NextDistantSignalDistance, BrakingFactor, Mass, Length,
        TimeHours, TimeMinutes, TimeSeconds, IsBotDriving,
        DirectionForward, DirectionNeutral, DirectionReverse,
        DoorLeftOpen, DoorRightOpen,
        ShpDisabled, CaDisabled, SifaDisabled, EtcsDisabled, ShpLamp, CaLamp, SpeedRegulatorActive,
        ParkingBrakeActive,
    };

    /// <summary>The keys of measured values, where <see cref="ReadingMap.Scale"/> and <see cref="ReadingMap.Offset"/> apply.</summary>
    internal static IReadOnlySet<string> Scalable { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Speed, Odometer, BrakeCylinder, BrakePipe, NextDistantSignalDistance, BrakingFactor, Mass, Length,
    };

    /// <summary>Topic carrying the vehicle designation string used to pick a profile.</summary>
    public const string VehicleDesignationTopic = "trainset/vehicle_designation";

    /// <summary>Topic carrying the trainset name.</summary>
    public const string TrainsetNameTopic = "trainset/name";
}
