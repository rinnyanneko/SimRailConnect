// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SimRailConnect.Mqtt.Profiles;

/// <summary>Checks the semantic rules of a parsed profile. Throws <see cref="ProfileValidationException"/> on the first error.</summary>
public static class ProfileValidator
{
    private const double Epsilon = 1e-9;

    /// <summary>Validates <paramref name="profile"/>; collections are expected to be non-null (as produced by <see cref="ProfileLoader"/>).</summary>
    public static void Validate(VehicleProfile profile, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(profile);
        new Context(sourceName).Run(profile);
    }

    private sealed class Context(string source)
    {
        private IReadOnlyDictionary<string, HandleDef> handles = new Dictionary<string, HandleDef>();

        public void Run(VehicleProfile p)
        {
            if (string.IsNullOrWhiteSpace(p.Id)) Fail("id", "id is required");
            for (var i = 0; i < p.Designations.Count; i++)
                if (string.IsNullOrWhiteSpace(p.Designations[i])) Fail($"designations[{i}]", "designation must not be empty");
            for (var i = 0; i < p.TopicPrefixes.Count; i++)
                if (string.IsNullOrEmpty(p.TopicPrefixes[i])) Fail($"topicPrefixes[{i}]", "prefix must not be empty");

            foreach (var (key, reading) in p.Readings)
            {
                if (!ReadingKeys.All.Contains(key)) Fail($"readings.{key}", $"unknown reading key '{key}'");
                if (reading is null) Fail($"readings.{key}", "reading must not be null");
                RequireTopic(reading.Topic, $"readings.{key}.topic");
                if (!ReadingKeys.Scalable.Contains(key) && !(Exact.Same(reading.Scale, 1) && Exact.Same(reading.Offset, 0)))
                    Fail($"readings.{key}.scale", "scale and offset are not supported for this reading");
                if (reading.Resolution is <= 0) Fail($"readings.{key}.resolution", "resolution must be > 0");
            }

            foreach (var (key, handle) in p.Handles)
            {
                if (handle is null) Fail($"handles.{key}", "handle must not be null");
                RequireTopic(handle.Topic, $"handles.{key}.topic");
            }
            handles = p.Handles;

            var c = p.Commands;
            ValidateSegments(c.Traction, "commands.traction");
            ValidateSegments(c.Brake, "commands.brake");
            if (c.Emergency is not null) RequireHandle(c.Emergency.Handle, "commands.emergency.handle");
            for (var i = 0; i < c.EmergencyRecovery.Count; i++)
                ValidateStep(c.EmergencyRecovery[i], $"commands.emergencyRecovery[{i}]");
            if (c.Direction is not null)
            {
                ValidatePress(c.Direction.Forward, "commands.direction.forward", required: true);
                ValidatePress(c.Direction.Neutral, "commands.direction.neutral", required: true);
                ValidatePress(c.Direction.Reverse, "commands.direction.reverse", required: true);
            }
            if (c.SpeedRegulator is not null)
            {
                ValidateRegulator(c.SpeedRegulator);
                // SetTraction is Unsupported with a regulator: a traction mapping would only ever be written by Release/EB.
                if (c.Traction.Count > 0) Fail("commands.traction", "a profile with speedRegulator must not map traction");
                RequireDistinctRegulatorTopics(c.SpeedRegulator, p.Handles);
            }
            if (c.TractionInterlock is not null)
            {
                const string ti = "commands.tractionInterlock";
                if (c.SpeedRegulator is not null) Fail(ti, "a profile with speedRegulator takes no manual traction to interlock");
                if (c.Traction.Count == 0) Fail(ti, "tractionInterlock needs traction segments");
                // The sequence writes raw release/unlock values and reads one handle's position: exactly one handle.
                if (c.Traction.Select(s => s.Handle).Distinct(StringComparer.Ordinal).Count() != 1)
                    Fail(ti, "tractionInterlock needs exactly one traction handle");
                foreach (var seg in c.Traction)
                {
                    // Holding at level 0 must mean the running position; on a stepped handle without its own neutral
                    // position ("released") it would mean "decrease".
                    if (seg.Mapping is SteppedMapping { Released: null }) Fail(ti, "tractionInterlock on a stepped traction segment needs \"released\"");
                }
                RequireTopic(c.TractionInterlock.Feedback, "commands.tractionInterlock.feedback");
                if (!double.IsFinite(c.TractionInterlock.ReleasedAtOrBelow) || c.TractionInterlock.ReleasedAtOrBelow < 0)
                    Fail("commands.tractionInterlock.releasedAtOrBelow", "must be a finite number >= 0");
                if (!float.IsFinite(c.TractionInterlock.ReleaseValue))
                    Fail("commands.tractionInterlock.releaseValue", "must be a finite number");
                if (!float.IsFinite(c.TractionInterlock.UnlockValue))
                    Fail("commands.tractionInterlock.unlockValue", "must be a finite number");
                if (c.TractionInterlock.UnlockMs < 0) Fail("commands.tractionInterlock.unlockMs", "must be 0 or more");
                if (c.TractionInterlock.ReapplyGraceMs < 0) Fail("commands.tractionInterlock.reapplyGraceMs", "must be 0 or more");
                if (c.TractionInterlock.BrakingWhile is { } braking) ValidateCondition(braking, "commands.tractionInterlock.brakingWhile");
                if (c.TractionInterlock.BrakingReleaseMs < 0) Fail("commands.tractionInterlock.brakingReleaseMs", "must be 0 or more");
            }
            if (c.Doors is not null)
            {
                ValidatePress(c.Doors.OpenLeft, "commands.doors.openLeft", required: false);
                ValidatePress(c.Doors.OpenRight, "commands.doors.openRight", required: false);
                ValidatePress(c.Doors.Close, "commands.doors.close", required: false);
            }
        }

        private void ValidateRegulator(SpeedRegulatorDef r)
        {
            const string root = "commands.speedRegulator";
            if (r.Enable is not null) RequireTopic(r.Enable.Topic, $"{root}.enable.topic");

            if (r.Setpoint is null) Fail($"{root}.setpoint", "setpoint is required");
            var sp = $"{root}.setpoint";
            RequireTopic(r.Setpoint.Topic, $"{sp}.topic");
            var values = r.Setpoint.Values;
            if (values is null || values.Count == 0) Fail($"{sp}.values", "values must not be empty");
            for (var i = 0; i < values.Count; i++)
            {
                if (!float.IsFinite(values[i]) || values[i] < 0) Fail($"{sp}.values[{i}]", "must be a finite number >= 0");
                if (i > 0 && !(values[i] > values[i - 1])) Fail($"{sp}.values", "values must be strictly ascending");
            }
            if (!Exact.Same(values[0], r.Setpoint.ReleaseValue))
                Fail($"{sp}.values", "the first value must equal releaseValue (rounding down must never go up)");
            RequirePositive(r.Setpoint.PressMs, $"{sp}.pressMs");
            if (r.Setpoint.RepressIntervalMs <= r.Setpoint.PressMs)
                Fail($"{sp}.repressIntervalMs", "repressIntervalMs must be greater than pressMs");

            if (r.Mode is null) Fail($"{root}.mode", "mode is required");
            RequireTopic(r.Mode.Topic, $"{root}.mode.topic");
            if (!double.IsFinite(r.Mode.StartUntilKmh) || r.Mode.StartUntilKmh < 0)
                Fail($"{root}.mode.startUntilKmh", "must be a finite number >= 0");
            if (r.Mode.StartMs < 0) Fail($"{root}.mode.startMs", "startMs must be >= 0");
        }

        /// <summary>The regulator's enable, setpoint and mode topics and every handle topic must all differ.</summary>
        private void RequireDistinctRegulatorTopics(SpeedRegulatorDef r, IReadOnlyDictionary<string, HandleDef> handleDefs)
        {
            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            void Add(string topic, string owner)
            {
                if (owners.TryGetValue(topic, out var other))
                    Fail("commands.speedRegulator", $"{owner} and {other} use the same topic '{topic}'");
                owners.Add(topic, owner);
            }

            if (r.Enable is not null) Add(r.Enable.Topic, "enable");
            Add(r.Setpoint.Topic, "setpoint");
            Add(r.Mode.Topic, "mode");
            foreach (var (key, handle) in handleDefs) Add(handle.Topic, $"handles.{key}");
        }

        private void ValidateSegments(IReadOnlyList<HandleSegment> segments, string path)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < segments.Count; i++)
            {
                var s = segments[i];
                var p = $"{path}[{i}]";
                if (s is null) Fail(p, "segment must not be null");
                RequireHandle(s.Handle, $"{p}.handle");
                if (!seen.Add(s.Handle)) Fail($"{p}.handle", $"handle '{s.Handle}' appears more than once in this command");
                RequireUnit(s.From, $"{p}.from");
                RequireUnit(s.To, $"{p}.to");
                if (s.To <= s.From) Fail($"{p}.to", "to must be greater than from");
                if (i == 0)
                {
                    if (Math.Abs(s.From) > Epsilon) Fail($"{p}.from", "first segment must start at 0");
                }
                else if (Math.Abs(s.From - segments[i - 1].To) > Epsilon)
                {
                    Fail($"{p}.from", $"must equal the previous segment's to ({Num(segments[i - 1].To)}); segments must be in order without gaps or overlaps");
                }
                ValidateMapping(s.Mapping, $"{p}.mapping");
            }
            if (segments.Count > 0 && Math.Abs(segments[^1].To - 1) > Epsilon)
                Fail($"{path}[{segments.Count - 1}].to", "last segment must end at 1");
        }

        private void ValidateMapping(HandleMapping? mapping, string p)
        {
            switch (mapping)
            {
                case null:
                    Fail(p, "mapping is required");
                    break;
                case RangeMapping r:
                    ValidateRange(r, p);
                    break;
                case PositionsMapping pos:
                    if (pos.Positions is null || pos.Positions.Count == 0) Fail($"{p}.positions", "positions must not be empty");
                    for (var i = 0; i < pos.Positions.Count; i++)
                        if (pos.Positions[i] is null) Fail($"{p}.positions[{i}]", "position must not be null");
                    if (!Enum.IsDefined(pos.Rounding)) Fail($"{p}.rounding", "unknown rounding");
                    break;
                case SteppedMapping st:
                    if (st.Feedback is null || st.Feedback.Count == 0) Fail($"{p}.feedback", "feedback must have at least one term");
                    for (var i = 0; i < st.Feedback.Count; i++)
                    {
                        if (st.Feedback[i] is null) Fail($"{p}.feedback[{i}]", "feedback term must not be null");
                        RequireTopic(st.Feedback[i].Topic, $"{p}.feedback[{i}].topic");
                    }
                    if (!(st.FeedbackMax > 0)) Fail($"{p}.feedbackMax", "feedbackMax must be > 0");
                    if (!double.IsFinite(st.FeedbackOffset)) Fail($"{p}.feedbackOffset", "must be a finite number");
                    if (!(st.Deadband >= 0)) Fail($"{p}.deadband", "deadband must be >= 0");
                    RequirePositive(st.ReleaseStallMs, $"{p}.releaseStallMs");
                    if (st.UnknownFeedbackMs < 0) Fail($"{p}.unknownFeedbackMs", "must be 0 or more");
                    if (st.Released is { } released && !float.IsFinite(released)) Fail($"{p}.released", "must be a finite number");
                    break;
                default:
                    Fail(p, $"unsupported mapping type {mapping.GetType().Name}");
                    break;
            }
        }

        private void ValidateRange(RangeMapping r, string p)
        {
            var path = $"{p}.segments";
            if (r.Segments is null || r.Segments.Count == 0) Fail(path, "segments must not be empty");
            for (var i = 0; i < r.Segments.Count; i++)
            {
                var s = r.Segments[i];
                if (s is null) Fail($"{path}[{i}]", "segment must not be null");
                RequireUnit(s.InFrom, $"{path}[{i}].inFrom");
                RequireUnit(s.InTo, $"{path}[{i}].inTo");
                if (s.InTo < s.InFrom) Fail($"{path}[{i}].inTo", "inTo must be >= inFrom");
                if (i > 0 && s.InFrom < r.Segments[i - 1].InTo - Epsilon)
                    Fail(path, "segments must be in order and must not overlap");
            }
            if (Math.Abs(r.Segments[0].InFrom) > Epsilon) Fail(path, "first segment must start at inFrom 0");
            if (Math.Abs(r.Segments[^1].InTo - 1) > Epsilon) Fail(path, "last segment must end at inTo 1");
        }

        private void ValidateStep(RecoveryStep? step, string p)
        {
            switch (step)
            {
                case null:
                    Fail(p, "step must not be null");
                    break;
                case SetStep s:
                    RequireHandle(s.Handle, $"{p}.handle");
                    break;
                case PressStep s:
                    RequireTopic(s.Topic, $"{p}.topic");
                    RequirePositive(s.HoldMs, $"{p}.holdMs");
                    break;
                case HoldUntilStep s:
                    RequireTopic(s.Topic, $"{p}.topic");
                    ValidateCondition(s.Until, $"{p}.until");
                    RequirePositive(s.TimeoutMs, $"{p}.timeoutMs");
                    break;
                case WaitStep s:
                    if (s.Ms < 0) Fail($"{p}.ms", "ms must be >= 0");
                    break;
                case WaitUntilStep s:
                    ValidateCondition(s.Until, $"{p}.until");
                    RequirePositive(s.TimeoutMs, $"{p}.timeoutMs");
                    break;
                default:
                    Fail(p, $"unsupported step type {step.GetType().Name}");
                    break;
            }
        }

        private void ValidateCondition(Condition? condition, string p)
        {
            if (condition is null) Fail(p, "condition is required");
            RequireTopic(condition.Topic, $"{p}.topic");
            if (!Enum.IsDefined(condition.Op)) Fail($"{p}.op", "unknown operator");
        }

        private void ValidatePress(PressDef? press, string p, bool required)
        {
            if (press is null)
            {
                if (required) Fail(p, "button is required");
                return;
            }
            RequireTopic(press.Topic, $"{p}.topic");
            RequirePositive(press.HoldMs, $"{p}.holdMs");
        }

        private void RequireHandle(string? handle, string p)
        {
            if (string.IsNullOrEmpty(handle)) Fail(p, "handle is required");
            if (!handles.ContainsKey(handle)) Fail(p, $"unknown handle '{handle}'; it must be declared in handles");
        }

        private void RequireTopic(string? topic, string p)
        {
            if (string.IsNullOrWhiteSpace(topic)) Fail(p, "topic is required");
        }

        private void RequireUnit(double value, string p)
        {
            if (!(value >= 0 && value <= 1)) Fail(p, "must be between 0 and 1");
        }

        private void RequirePositive(int value, string p)
        {
            if (value <= 0) Fail(p, "must be > 0");
        }

        private static string Num(double value) => value.ToString(CultureInfo.InvariantCulture);

        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private void Fail(string path, string message) => throw new ProfileValidationException(source, path, message);
    }
}
