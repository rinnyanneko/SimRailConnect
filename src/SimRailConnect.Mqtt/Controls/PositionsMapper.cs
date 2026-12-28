// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Controls;

/// <summary>Maps a 0-1 level onto a discrete position handle.</summary>
internal static class PositionsMapper
{
    private const double TieEpsilon = 1e-9;

    /// <summary>
    /// Returns the handle value for <paramref name="level"/> (clamped to [0, 1]).
    /// AtLeast: the position with the smallest level that is &gt;= the requested level, else the highest.
    /// Nearest: the position with the closest level; ties go to the higher level.
    /// </summary>
    public static float Map(PositionsMapping m, double level)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (m.Positions.Count == 0) throw new ArgumentException("positions mapping has no positions", nameof(m));
        level = Math.Clamp(level, 0, 1);

        var highest = m.Positions[0];
        foreach (var p in m.Positions)
        {
            if (p.Level > highest.Level) highest = p;
        }

        if (m.Rounding == PositionRounding.AtLeast)
        {
            PositionLevel? best = null;
            foreach (var p in m.Positions)
            {
                if (p.Level >= level - TieEpsilon && (best is null || p.Level < best.Level)) best = p;
            }
            return (best ?? highest).Value;
        }

        var nearest = m.Positions[0];
        var nearestDist = Math.Abs(nearest.Level - level);
        foreach (var p in m.Positions)
        {
            var d = Math.Abs(p.Level - level);
            if (d < nearestDist - TieEpsilon || (Math.Abs(d - nearestDist) <= TieEpsilon && p.Level > nearest.Level))
            {
                nearest = p;
                nearestDist = d;
            }
        }
        return nearest.Value;
    }
}
