// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SimRailConnect.Mqtt.Profiles;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Cli;

/// <summary>Renders a <see cref="TrainState"/> as one line per field: "Name: value (source, received time)".</summary>
internal static class StateFormatter
{
    private const string Unknown = "—";

    public static string Format(TrainState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var sb = new StringBuilder();
        Line(sb, "Connection", s.Connection.ToString());
        Line(sb, "VehicleDesignation", s.VehicleDesignation ?? Unknown);
        Line(sb, "ProfileId", s.ProfileId is null ? Unknown : $"{s.ProfileId}{(s.IsProfileKnown ? "" : " (generic)")}");
        Line(sb, "IsEngaged", s.IsEngaged.ToString());
        Line(sb, "Emergency", s.Emergency + (s.HasEmergencyRecovery ? "" : " (no recovery procedure)"));
        Reading(sb, "IsBotDriving", s.IsBotDriving, v => v.ToString(), null);
        Reading(sb, "SpeedKmh", s.SpeedKmh, Num, s.SpeedSource);
        Line(sb, "SpeedResolution", s.SpeedResolution is { } r ? Num(r) : Unknown);
        Reading(sb, "DistanceMeters", s.DistanceMeters, Num, s.DistanceSource?.ToString());
        if (s.NextSignal is { } sig)
        {
            var speed = sig.IsStop ? "stop" : sig.IsUnlimited ? "unlimited" : sig.SpeedKmh is { } k ? Num(k) + " km/h" : Unknown;
            var next = sig.NextIsUnlimited ? "unlimited" : sig.NextSpeedKmh is { } n ? Num(n) + " km/h" : Unknown;
            var shunt = sig.ShuntingSpeedKmh is { } sh ? Num(sh) + " km/h" : Unknown;
            Line(sb, "NextSignal", $"{Num(sig.DistanceMeters)} m, speed {speed}, next {next}, shunting {shunt} ({Time(sig.ReceivedAt)})");
        }
        else Line(sb, "NextSignal", Unknown);
        Reading(sb, "NextDistantSignalDistanceMeters", s.NextDistantSignalDistanceMeters, Num, null);
        Reading(sb, "BrakingFactor", s.BrakingFactor, Num, null);
        Reading(sb, "MassKg", s.MassKg, Num, null);
        Reading(sb, "LengthMeters", s.LengthMeters, Num, null);
        Reading(sb, "GameTime", s.GameTime, t => t.ToString("HH:mm:ss", CultureInfo.InvariantCulture), null);
        Reading(sb, "Direction", s.Direction, d => d.ToString(), null);
        Line(sb, "DoorLeftOpen", Bool(s.Doors?.LeftOpen));
        Line(sb, "DoorRightOpen", Bool(s.Doors?.RightOpen));
        Reading(sb, "BrakeCylinderBar", s.BrakeCylinderBar, Num, null);
        Reading(sb, "BrakePipeBar", s.BrakePipeBar, Num, null);
        Reading(sb, "ParkingBrakeActive", s.ParkingBrakeActive, v => Bool(v), null);
        Line(sb, "ShpDisabled", Bool(s.Security.ShpDisabled));
        Line(sb, "CaDisabled", Bool(s.Security.CaDisabled));
        Line(sb, "SifaDisabled", Bool(s.Security.SifaDisabled));
        Line(sb, "EtcsDisabled", Bool(s.Security.EtcsDisabled));
        Line(sb, "ShpLamp", Bool(s.Security.ShpLamp));
        Line(sb, "CaLamp", Bool(s.Security.CaLamp));
        if (s.SpeedRegulator is { } reg)
        {
            Line(sb, "SpeedRegulatorTargetKmh", reg.TargetKmh is { } target ? Num(target) : "none");
            Line(sb, "SpeedRegulatorCoasting", Bool(reg.IsCoasting));
            Reading(sb, "SpeedRegulatorActive", reg.Active, v => Bool(v), null);
        }
        Line(sb, "StopTarget", s.StopTarget is { } t
            ? $"{Num(t.RemainingMeters)} m remaining of {Num(t.ArmedMeters)} m ({t.Source})"
            : Unknown);
        return sb.ToString();
    }

    /// <summary>Raw topics that were received but are not used by the profile, sorted ordinally.</summary>
    public static IReadOnlyList<string> Unmapped(IReadOnlyDictionary<string, RawReading> raw, VehicleProfile profile)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(profile);
        var used = UsedTopics(profile);
        return raw.Keys.Where(k => !used.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    /// <summary>Formats the unmapped topics with their latest values.</summary>
    public static string FormatUnmapped(IReadOnlyDictionary<string, RawReading> raw, VehicleProfile profile)
    {
        var sb = new StringBuilder();
        foreach (var topic in Unmapped(raw, profile))
        {
            var r = raw[topic];
            var v = r.Value.Number is { } n ? n.ToString("G9", CultureInfo.InvariantCulture) : r.Value.Text ?? Unknown;
            sb.Append(topic).Append(" = ").Append(v).Append(" (").Append(Time(r.ReceivedAt)).Append(")\n");
        }
        return sb.ToString();
    }

    private static HashSet<string> UsedTopics(VehicleProfile p)
    {
        var used = new HashSet<string>(StringComparer.Ordinal)
        {
            ReadingKeys.VehicleDesignationTopic,
            ReadingKeys.TrainsetNameTopic,
        };
        foreach (var r in p.Readings.Values) used.Add(r.Topic);
        foreach (var h in p.Handles.Values) used.Add(h.Topic);
        foreach (var seg in p.Commands.Traction.Concat(p.Commands.Brake))
            if (seg.Mapping is SteppedMapping stepped)
                foreach (var f in stepped.Feedback) used.Add(f.Topic);
        foreach (var step in p.Commands.EmergencyRecovery)
        {
            switch (step)
            {
                case PressStep ps: used.Add(ps.Topic); break;
                case HoldUntilStep hu: used.Add(hu.Topic); used.Add(hu.Until.Topic); break;
                case WaitUntilStep wu: used.Add(wu.Until.Topic); break;
            }
        }
        if (p.Commands.TractionInterlock is { } interlock)
        {
            used.Add(interlock.Feedback);
            if (interlock.BrakingWhile is { } braking) used.Add(braking.Topic);
        }
        if (p.Commands.Direction is { } d)
            foreach (var x in new[] { d.Forward, d.Neutral, d.Reverse }) used.Add(x.Topic);
        if (p.Commands.SpeedRegulator is { } reg)
        {
            if (reg.Enable is { } en) used.Add(en.Topic);
            used.Add(reg.Setpoint.Topic);
            used.Add(reg.Mode.Topic);
        }
        if (p.Commands.Doors is { } doors)
            foreach (var x in new[] { doors.OpenLeft, doors.OpenRight, doors.Close })
                if (x is not null) used.Add(x.Topic);
        return used;
    }

    private static void Reading<T>(StringBuilder sb, string name, Reading<T>? r, Func<T, string> fmt, string? source)
    {
        if (r is null) { Line(sb, name, Unknown); return; }
        var src = string.IsNullOrEmpty(source) ? "" : source + ", ";
        Line(sb, name, $"{fmt(r.Value)} ({src}{Time(r.ReceivedAt)})");
    }

    private static void Line(StringBuilder sb, string name, string value) => sb.Append(name).Append(": ").Append(value).Append('\n');

    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Bool(bool? v) => v is { } b ? (b ? "True" : "False") : Unknown;

    private static string Time(DateTimeOffset t) => t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
}
