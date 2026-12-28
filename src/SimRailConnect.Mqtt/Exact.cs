// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

namespace SimRailConnect.Mqtt;

/// <summary>
/// Comparison of floating point values that are copied, not calculated: profile constants, sentinels of the game and
/// demands. A range would be wrong here, because it would treat neighbouring handle positions as the same.
/// </summary>
internal static class Exact
{
    /// <summary>The same result as the == operator: null equals only null, NaN equals nothing, 0 equals -0.</summary>
    public static bool Same(float? a, float? b) => a is { } x && b is { } y ? !float.IsNaN(x) && x.Equals(y) : a is null && b is null;

    /// <inheritdoc cref="Same(float?, float?)"/>
    public static bool Same(double? a, double? b) => a is { } x && b is { } y ? !double.IsNaN(x) && x.Equals(y) : a is null && b is null;
}
