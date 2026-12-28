// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Linq;
using SimRailConnect.Mqtt.Protocol;

namespace SimRailConnect.Mqtt.Profiles;

/// <summary>Picks the vehicle profile for a designation or catalog and merges it over the general profile.</summary>
public sealed class ProfileResolver(VehicleProfile general, IReadOnlyList<VehicleProfile> vehicles)
{
    private readonly VehicleProfile general = general ?? throw new ArgumentNullException(nameof(general));
    private readonly IReadOnlyList<VehicleProfile> vehicles = vehicles ?? throw new ArgumentNullException(nameof(vehicles));

    /// <summary>Resolves by the value of trainset/vehicle_designation. Unknown designations yield the general profile.</summary>
    public ResolvedProfile ResolveByDesignation(string designation)
    {
        ArgumentNullException.ThrowIfNull(designation);
        var key = designation.Trim();
        foreach (var vehicle in vehicles)
        {
            if (vehicle.Designations.Any(d => string.Equals(d, key, StringComparison.OrdinalIgnoreCase)))
                return new ResolvedProfile(Merge(general, vehicle), true);
        }
        return new ResolvedProfile(general, false);
    }

    /// <summary>
    /// Resolves by topic prefixes seen in the catalog (Inputs and Outputs).
    /// Returns null when the catalog has no inputs (no vehicle loaded yet).
    /// </summary>
    public ResolvedProfile? ResolveByCatalog(Catalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!catalog.HasInputs) return null;
        foreach (var vehicle in vehicles)
        {
            if (vehicle.TopicPrefixes.Count == 0) continue;
            var matches = catalog.Inputs.Concat(catalog.Outputs).Any(e =>
                vehicle.TopicPrefixes.Any(p => e.Topic.StartsWith(p, StringComparison.Ordinal)));
            if (matches) return new ResolvedProfile(Merge(general, vehicle), true);
        }
        return new ResolvedProfile(general, false);
    }

    /// <summary>Overlays <paramref name="vehicle"/> on <paramref name="baseProfile"/>.</summary>
    internal static VehicleProfile Merge(VehicleProfile baseProfile, VehicleProfile vehicle)
    {
        var b = baseProfile.Commands;
        var v = vehicle.Commands;
        return new VehicleProfile(
            vehicle.Id,
            vehicle.Designations,
            vehicle.TopicPrefixes,
            Overlay(baseProfile.Readings, vehicle.Readings),
            Overlay(baseProfile.Handles, vehicle.Handles),
            new CommandMap(
                v.Traction.Count > 0 ? v.Traction : b.Traction,
                v.Brake.Count > 0 ? v.Brake : b.Brake,
                v.Emergency ?? b.Emergency,
                v.EmergencyRecovery.Count > 0 ? v.EmergencyRecovery : b.EmergencyRecovery,
                v.Direction ?? b.Direction,
                v.Doors ?? b.Doors,
                v.SpeedRegulator ?? b.SpeedRegulator,
                v.TractionInterlock ?? b.TractionInterlock));
    }

    private static IReadOnlyDictionary<string, T> Overlay<T>(IReadOnlyDictionary<string, T> under, IReadOnlyDictionary<string, T> over)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var (key, value) in under) result[key] = value;
        foreach (var (key, value) in over) result[key] = value;
        return result;
    }
}
