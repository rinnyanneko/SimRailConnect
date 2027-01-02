// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt;

/// <summary>Decodes the next-signal topics into a <see cref="SignalInfo"/>.</summary>
public static class SignalDecoder
{
    private const float UnlimitedSpeed = 32767f;

    /// <summary>True when the value means "no target".</summary>
    public static bool IsNoTarget(float v) => v >= 3.0e38f;

    public static SignalInfo? Decode(RawReading? distance, RawReading? speed, RawReading? nextSpeed, RawReading? shunting)
    {
        if (distance?.Value.Number is not float d || IsNoTarget(d)) return null;

        var (speedKmh, isStop, isUnlimited) = DecodeSpeed(speed);
        var (nextKmh, _, nextUnlimited) = DecodeSpeed(nextSpeed);
        double? shuntingKmh = shunting?.Value.Number is float sh ? sh : null;

        var receivedAt = distance.ReceivedAt;
        foreach (var r in new[] { speed, nextSpeed, shunting })
            if (r is not null && r.ReceivedAt > receivedAt) receivedAt = r.ReceivedAt;

        return new SignalInfo(d, speedKmh, isStop, isUnlimited, nextKmh, nextUnlimited, shuntingKmh, receivedAt);
    }

    private static (double? Kmh, bool IsStop, bool IsUnlimited) DecodeSpeed(RawReading? r)
    {
        if (r?.Value.Number is not float v) return (null, false, false);
        if (Exact.Same(v, UnlimitedSpeed)) return (null, false, true);
        return (v, v == 0f, false);
    }
}
