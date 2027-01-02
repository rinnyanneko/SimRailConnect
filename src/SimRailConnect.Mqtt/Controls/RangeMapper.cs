// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Controls;

/// <summary>Maps a 0-1 level onto a continuous handle through piecewise linear segments.</summary>
internal static class RangeMapper
{
    /// <summary>
    /// Returns the handle value for <paramref name="level"/> (clamped to [0, 1]).
    /// The first segment containing the level is interpolated; a level in a gap between segments
    /// takes the start of the next segment (towards more braking). Past the last segment, its end is used.
    /// </summary>
    public static float Map(RangeMapping m, double level)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (m.Segments.Count == 0) throw new ArgumentException("range mapping has no segments", nameof(m));
        level = Math.Clamp(level, 0, 1);

        foreach (var s in m.Segments)
        {
            if (level < s.InFrom || level > s.InTo) continue;
            var span = s.InTo - s.InFrom;
            if (span <= 0) return s.OutFrom;
            var t = (level - s.InFrom) / span;
            return (float)(s.OutFrom + (s.OutTo - s.OutFrom) * t);
        }

        RangeSegment? next = null;
        foreach (var s in m.Segments)
        {
            if (s.InFrom > level && (next is null || s.InFrom < next.InFrom)) next = s;
        }
        if (next is not null) return next.OutFrom;

        var last = m.Segments[0];
        foreach (var s in m.Segments)
        {
            if (s.InTo > last.InTo) last = s;
        }
        return last.OutTo;
    }
}
