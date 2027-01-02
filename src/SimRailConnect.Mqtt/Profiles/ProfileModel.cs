// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SimRailConnect.Mqtt.Profiles;

/// <summary>A vehicle profile: topic mapping for readings and controls of one vehicle type (or the general base).</summary>
public sealed record VehicleProfile(
    string Id,
    IReadOnlyList<string> Designations,
    IReadOnlyList<string> TopicPrefixes,
    IReadOnlyDictionary<string, ReadingMap> Readings,
    IReadOnlyDictionary<string, HandleDef> Handles,
    CommandMap Commands);

/// <summary>Maps a reading to a topic. Value = raw * Scale + Offset.</summary>
public sealed record ReadingMap(string Topic, double Scale = 1, double Offset = 0, double? Resolution = null);

/// <summary>A writable handle and the value it rests at when neither traction nor brake is requested.</summary>
public sealed record HandleDef(string Topic, float RunningValue);

/// <summary>How the unified commands map onto handles.</summary>
public sealed record CommandMap(
    IReadOnlyList<HandleSegment> Traction,
    IReadOnlyList<HandleSegment> Brake,
    EmergencyDef? Emergency,
    IReadOnlyList<RecoveryStep> EmergencyRecovery,
    DirectionMap? Direction,
    DoorsMap? Doors,
    SpeedRegulatorDef? SpeedRegulator = null,
    TractionInterlockDef? TractionInterlock = null)
{
    /// <summary>A command map with nothing mapped.</summary>
    public static CommandMap Empty { get; } = new([], [], null, [], null, null);
}

/// <summary>The part [From, To] of a 0-1 command driven by one handle.</summary>
public sealed record HandleSegment(string Handle, double From, double To, HandleMapping Mapping);

/// <summary>How a handle is driven. Discriminated by "kind" (must be the first property in JSON).</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RangeMapping), "range")]
[JsonDerivedType(typeof(PositionsMapping), "positions")]
[JsonDerivedType(typeof(SteppedMapping), "stepped")]
public abstract record HandleMapping;

/// <summary>Continuous position handle: piecewise linear segments.</summary>
public sealed record RangeMapping(IReadOnlyList<RangeSegment> Segments) : HandleMapping;

/// <summary>Maps input [InFrom, InTo] linearly onto output [OutFrom, OutTo].</summary>
public sealed record RangeSegment(double InFrom, double InTo, float OutFrom, float OutTo);

/// <summary>Discrete position handle.</summary>
public sealed record PositionsMapping(IReadOnlyList<PositionLevel> Positions, PositionRounding Rounding) : HandleMapping;

/// <summary>A handle position value and the 0-1 level it represents.</summary>
public sealed record PositionLevel(float Value, double Level);

/// <summary>How a requested level is rounded to a position.</summary>
public enum PositionRounding
{
    AtLeast,
    Nearest,
}

/// <summary>
/// Self-centering handle driven in closed loop against feedback topics. While releasing (writing
/// <see cref="Decrease"/>), if the feedback has not fallen by more than <see cref="Deadband"/> within
/// <see cref="ReleaseStallMs"/>, the controller writes <see cref="Hold"/> once and stops until the demand changes.
/// <see cref="Released"/> is for handles with a separate running (or neutral) position: demand 0 writes it directly,
/// without looking at the feedback. Without it, demand 0 writes Decrease until the feedback is near 0 and then Hold.
/// <see cref="UnknownFeedbackMs"/> is how long a demand below 1 writes <see cref="Increase"/> (or <see cref="Decrease"/>
/// for demand 0) while the feedback is unknown (0: never, it holds): the game does not repeat values that have not changed, so after connecting to a
/// running session the feedback of a standing train only becomes known once the handle has moved it.
/// <see cref="FeedbackOffset"/> is added to the weighted sum: 5 with a weight of -1 on the brake pipe measures how far
/// the pipe is below 5 bar.
/// </summary>
public sealed record SteppedMapping(
    float Decrease,
    float Hold,
    float Increase,
    IReadOnlyList<FeedbackTerm> Feedback,
    double FeedbackMax,
    double Deadband,
    int ReleaseStallMs = 3000,
    float? Released = null,
    int UnknownFeedbackMs = 0,
    double FeedbackOffset = 0) : HandleMapping;

/// <summary>One weighted term of a stepped handle's feedback.</summary>
public sealed record FeedbackTerm(string Topic, double Weight);

/// <summary>
/// Departure sequence for vehicles that lock traction when it is applied before the brakes are fully released
/// (Impuls): while <see cref="Feedback"/> is known and above <see cref="ReleasedAtOrBelow"/> the traction handles are
/// written <see cref="ReleaseValue"/> (releases the brakes); once at or below, <see cref="UnlockValue"/> is written
/// and held for <see cref="UnlockMs"/> (clears a lock; 0 skips this step), then the demand. Unknown feedback does not hold traction back.
/// Feedback above the threshold starts the sequence over, except for <see cref="ReapplyGraceMs"/> from the start of the
/// unlock on: on the Impuls the unlock value applies the holding brake again, which releases under power.
/// While <see cref="BrakingWhile"/> holds, and for <see cref="BrakingReleaseMs"/> after it, the brakes count as applied
/// whatever the feedback says (the electric brake, which leaves the cylinder empty); an unknown topic does not hold
/// traction back.
/// </summary>
public sealed record TractionInterlockDef(
    string Feedback,
    double ReleasedAtOrBelow,
    float ReleaseValue,
    float UnlockValue,
    int UnlockMs = 500,
    int ReapplyGraceMs = 0,
    Condition? BrakingWhile = null,
    int BrakingReleaseMs = 0);

/// <summary>The handle and value used for emergency braking.</summary>
public sealed record EmergencyDef(string Handle, float Value);

/// <summary>A step of the emergency brake recovery procedure. Discriminated by "kind" (must be first in JSON).</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SetStep), "set")]
[JsonDerivedType(typeof(PressStep), "press")]
[JsonDerivedType(typeof(HoldUntilStep), "holdUntil")]
[JsonDerivedType(typeof(WaitStep), "wait")]
[JsonDerivedType(typeof(WaitUntilStep), "waitUntil")]
public abstract record RecoveryStep;

/// <summary>Write a handle to a value.</summary>
public sealed record SetStep(string Handle, float Value) : RecoveryStep;

/// <summary>Press a button for a fixed time, then release it.</summary>
public sealed record PressStep(string Topic, float Pressed, float Released, int HoldMs) : RecoveryStep;

/// <summary>Hold a button until a condition holds or the timeout elapses, then release it.</summary>
public sealed record HoldUntilStep(string Topic, float Pressed, float Released, Condition Until, int TimeoutMs) : RecoveryStep;

/// <summary>Wait a fixed time.</summary>
public sealed record WaitStep(int Ms) : RecoveryStep;

/// <summary>Wait until a condition holds or the timeout elapses.</summary>
public sealed record WaitUntilStep(Condition Until, int TimeoutMs) : RecoveryStep;

/// <summary>A comparison of a topic's latest value against a constant.</summary>
public sealed record Condition(string Topic, ConditionOp Op, float Value)
{
    /// <summary>Whether the topic's latest value meets the condition. Unknown (null) or NaN never does.</summary>
    internal bool IsMet(float? latest) => latest is { } v && Op switch
    {
        ConditionOp.Eq => Exact.Same(v, Value),
        ConditionOp.Gte => v >= Value,
        ConditionOp.Lte => v <= Value,
        _ => false,
    };
}

/// <summary>Comparison operator for <see cref="Condition"/>.</summary>
public enum ConditionOp
{
    Eq,
    Gte,
    Lte,
}

/// <summary>A momentary button: write Pressed, wait HoldMs, write Released.</summary>
public sealed record PressDef(string Topic, float Pressed, float Released, int HoldMs);

/// <summary>Direction buttons.</summary>
public sealed record DirectionMap(PressDef Forward, PressDef Neutral, PressDef Reverse);

/// <summary>Door buttons; any may be absent.</summary>
public sealed record DoorsMap(PressDef? OpenLeft, PressDef? OpenRight, PressDef? Close);

/// <summary>On-board speed regulator: the driver sets a target speed and the vehicle controls traction itself.</summary>
public sealed record SpeedRegulatorDef(RegulatorEnableDef? Enable, RegulatorSetpointDef Setpoint, RegulatorModeDef Mode);

/// <summary>Switch that turns the regulator on (written once with <see cref="On"/>).</summary>
public sealed record RegulatorEnableDef(string Topic, float On);

/// <summary>Target speed entry: write one of <see cref="Values"/> for <see cref="PressMs"/>, then <see cref="ReleaseValue"/>; repeat every <see cref="RepressIntervalMs"/>.</summary>
public sealed record RegulatorSetpointDef(string Topic, IReadOnlyList<float> Values, float ReleaseValue, int PressMs, int RepressIntervalMs);

/// <summary>
/// Driving mode selector values; <see cref="Start"/> is used until <see cref="StartUntilKmh"/> is reached and, after
/// <see cref="Stop"/>, for at least <see cref="StartMs"/> at any speed.
/// </summary>
public sealed record RegulatorModeDef(string Topic, float Stop, float Coast, float Run, float Start, double StartUntilKmh, int StartMs = 0);

/// <summary>The profile in effect (general merged with the vehicle) and whether the vehicle was recognised.</summary>
public sealed record ResolvedProfile(VehicleProfile Effective, bool IsKnown);

/// <summary>Thrown when a profile JSON is malformed or fails validation.</summary>
public sealed class ProfileValidationException(string source, string path, string message)
    : Exception($"{source}: {(path.Length == 0 ? "$" : path)}: {message}")
{
    /// <summary>Name of the profile file or resource.</summary>
    public string ProfileSource { get; } = source;

    /// <summary>JSON path of the offending element, e.g. commands.brake[1].mapping.segments.</summary>
    public string Path { get; } = path;

    /// <summary>The validation message without source and path.</summary>
    public string Reason { get; } = message;
}
