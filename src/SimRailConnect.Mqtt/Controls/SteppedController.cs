// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Controls;

/// <summary>Closed-loop control of a self-centering (stepped) handle against feedback topics.</summary>
internal static class SteppedController
{
    /// <summary>
    /// Returns FeedbackOffset plus the weighted sum of the feedback terms, or null when any term has no value.
    /// </summary>
    /// <param name="m">The stepped mapping whose feedback terms are summed.</param>
    /// <param name="read">Latest value of a topic, or null when unknown.</param>
    public static double? Feedback(SteppedMapping m, Func<string, float?> read)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(read);
        var sum = m.FeedbackOffset;
        foreach (var term in m.Feedback)
        {
            var v = read(term.Topic);
            if (v is null) return null;
            sum += term.Weight * v.Value;
        }
        return sum;
    }

    /// <summary>
    /// Returns the handle value to write: Increase whenever level &gt;= 1 (full level is not regulated: the real maximum
    /// may lie above FeedbackMax, and regulating around it hunts); Released (when the handle has one) whenever
    /// level &lt;= 0; otherwise Hold when feedback is unknown (null or NaN)
    /// or within the deadband of level * FeedbackMax (level clamped to [0, 1]); Increase when below the target, but never
    /// at level &lt;= 0 (Hold: the feedback of a shared handle is negative under power); otherwise Decrease.
    /// </summary>
    public static float Next(SteppedMapping m, double level, double? feedback)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (level >= 1) return m.Increase;
        if (level <= 0 && m.Released is { } released) return released;
        if (feedback is null || double.IsNaN(feedback.Value)) return m.Hold;
        var target = Math.Clamp(level, 0, 1) * m.FeedbackMax;
        var fb = feedback.Value;
        if (Math.Abs(target - fb) <= m.Deadband) return m.Hold;
        if (fb < target) return level <= 0 ? m.Hold : m.Increase;
        return m.Decrease;
    }
}
