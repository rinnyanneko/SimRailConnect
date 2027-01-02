// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Profiles;
using SimRailConnect.Mqtt.Protocol;

namespace SimRailConnect.Mqtt.State;

/// <summary>Builds a <see cref="TrainState"/> from the raw topic store and the resolved profile.</summary>
public static class TrainStateBuilder
{
    /// <summary>Builds the state; <paramref name="carry"/> supplies fields not derived from topics (distance fallback, stop target, emergency, engaged, speed target).</summary>
    public static TrainState Build(
        TopicStore store,
        ResolvedProfile? profile,
        string? designation,
        ConnectionState connection,
        TrainState carry)
    {
        var readings = profile?.Effective.Readings;

        RawReading? Raw(string key) =>
            readings is not null && readings.TryGetValue(key, out var map) ? store.Get(map.Topic) : null;

        Reading<double>? Num(string key)
        {
            if (readings is null || !readings.TryGetValue(key, out var map)) return null;
            return Scaled(store.Get(map.Topic), map);
        }

        Reading<bool>? Bool(string key)
        {
            var r = Raw(key);
            return r?.Value.Number is float v ? new Reading<bool>(v >= 0.5f, r.ReceivedAt) : null;
        }

        string? speedSource = null;
        double? speedResolution = null;
        Reading<double>? speed = null;
        if (readings is not null && readings.TryGetValue(ReadingKeys.Speed, out var speedMap))
        {
            speed = Scaled(store.Get(speedMap.Topic), speedMap);
            speedSource = speedMap.Topic;
            speedResolution = speedMap.Resolution;
        }

        var odometer = Num(ReadingKeys.Odometer);
        var distance = odometer ?? carry.DistanceMeters;
        DistanceSource? distanceSource = odometer is not null ? DistanceSource.Odometer : carry.DistanceSource;

        var regulatorRaw = Raw(ReadingKeys.SpeedRegulatorActive);
        Reading<bool>? regulatorActive = regulatorRaw?.Value.Number is float ra
            ? new Reading<bool>(ra != 0, regulatorRaw.ReceivedAt)
            : null;

        var left = Bool(ReadingKeys.DoorLeftOpen);
        var right = Bool(ReadingKeys.DoorRightOpen);

        return new TrainState
        {
            Connection = connection,
            VehicleDesignation = designation,
            ProfileId = profile?.Effective.Id,
            IsProfileKnown = profile?.IsKnown ?? false,
            IsBotDriving = Bool(ReadingKeys.IsBotDriving),
            SpeedKmh = speed,
            SpeedSource = speedSource,
            SpeedResolution = speedResolution,
            DistanceMeters = distance,
            DistanceSource = distanceSource,
            NextSignal = SignalDecoder.Decode(
                Raw(ReadingKeys.NextSignalDistance),
                Raw(ReadingKeys.NextSignalSpeed),
                Raw(ReadingKeys.NextSignalNextSpeed),
                Raw(ReadingKeys.NextSignalShuntingSpeed)),
            NextDistantSignalDistanceMeters = NoTargetToNull(Num(ReadingKeys.NextDistantSignalDistance)),
            BrakingFactor = Num(ReadingKeys.BrakingFactor),
            MassKg = Num(ReadingKeys.Mass),
            LengthMeters = Num(ReadingKeys.Length),
            GameTime = BuildGameTime(Raw(ReadingKeys.TimeHours), Raw(ReadingKeys.TimeMinutes), Raw(ReadingKeys.TimeSeconds)),
            Direction = BuildDirection(Raw(ReadingKeys.DirectionForward), Raw(ReadingKeys.DirectionNeutral), Raw(ReadingKeys.DirectionReverse)),
            Doors = left is null && right is null ? null : new DoorState(left?.Value, right?.Value),
            BrakeCylinderBar = Num(ReadingKeys.BrakeCylinder),
            BrakePipeBar = Num(ReadingKeys.BrakePipe),
            ParkingBrakeActive = Bool(ReadingKeys.ParkingBrakeActive),
            Security = new SecurityState(
                Bool(ReadingKeys.ShpDisabled)?.Value,
                Bool(ReadingKeys.CaDisabled)?.Value,
                Bool(ReadingKeys.SifaDisabled)?.Value,
                Bool(ReadingKeys.EtcsDisabled)?.Value,
                Bool(ReadingKeys.ShpLamp)?.Value,
                Bool(ReadingKeys.CaLamp)?.Value),
            Emergency = carry.Emergency,
            HasEmergencyRecovery = profile?.Effective.Commands.EmergencyRecovery.Count > 0,
            StopTarget = carry.StopTarget,
            IsEngaged = carry.IsEngaged,
            SpeedRegulator = profile?.Effective.Commands.SpeedRegulator is null
                ? null
                : new SpeedRegulatorState(carry.SpeedRegulator?.TargetKmh, carry.SpeedRegulator?.IsCoasting ?? false, regulatorActive),
        };
    }

    private static Reading<double>? Scaled(RawReading? raw, ReadingMap map) =>
        raw?.Value.Number is float v ? new Reading<double>(v * map.Scale + map.Offset, raw.ReceivedAt) : null;

    private static Reading<double>? NoTargetToNull(Reading<double>? r) =>
        r is not null && r.Value >= 3.0e38 ? null : r;

    private static Reading<TimeOnly>? BuildGameTime(RawReading? h, RawReading? m, RawReading? s)
    {
        if (h?.Value.Number is not float hv || m?.Value.Number is not float mv || s?.Value.Number is not float sv) return null;
        var hi = (int)hv; var mi = (int)mv; var si = (int)sv;
        if (hi is < 0 or > 23 || mi is < 0 or > 59 || si is < 0 or > 59) return null;
        var at = h.ReceivedAt;
        if (m.ReceivedAt > at) at = m.ReceivedAt;
        if (s.ReceivedAt > at) at = s.ReceivedAt;
        return new Reading<TimeOnly>(new TimeOnly(hi, mi, si), at);
    }

    private static Reading<TrainDirection>? BuildDirection(RawReading? fwd, RawReading? neutral, RawReading? rev)
    {
        if (IsOne(fwd)) return new Reading<TrainDirection>(TrainDirection.Forward, fwd!.ReceivedAt);
        if (IsOne(neutral)) return new Reading<TrainDirection>(TrainDirection.Neutral, neutral!.ReceivedAt);
        if (IsOne(rev)) return new Reading<TrainDirection>(TrainDirection.Reverse, rev!.ReceivedAt);
        return null;
    }

    private static bool IsOne(RawReading? r) => r?.Value.Number is float v && v >= 0.5f;
}
