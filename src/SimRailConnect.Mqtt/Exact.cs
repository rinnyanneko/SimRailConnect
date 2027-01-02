// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System.Diagnostics.CodeAnalysis;

namespace SimRailConnect.Mqtt;

/// <summary>
/// Comparison of floating point values that are copied, not calculated: profile constants, sentinels of the game and
/// demands. A range would be wrong here, because it would treat neighbouring handle positions as the same.
/// </summary>
[SuppressMessage("Major Bug", "S1244:Floating point numbers should not be tested for equality",
    Justification = "The one place for values that are copied, not calculated.")]
internal static class Exact
{
    /// <summary>Null equals only null, NaN equals nothing, 0 equals -0.</summary>
    public static bool Same(float? a, float? b) => a == b;

    /// <inheritdoc cref="Same(float?, float?)"/>
    public static bool Same(double? a, double? b) => a == b;
}
