// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using SimRailConnect.Mqtt.Profiles;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Controls;

/// <summary>
/// Turns the unified traction/brake demands into handle values for one vehicle profile and latches the
/// emergency brake. Emergency braking always wins: while it is active nothing else is computed.
/// </summary>
internal sealed class ControlArbiter
{
    private readonly object gate = new();
    private readonly VehicleProfile profile;
    private readonly Func<string, float?> read;
    private readonly TimeProvider time;
    private readonly SpeedRegulatorController? regulator;

    private bool engaged;
    private EmergencyBrakeState emergency = EmergencyBrakeState.Off;
    private double? tractionDemand;
    private double? brakeDemand;
    private bool autoRelease;

    // Release-stall tracking per stepped handle (see SteppedValueLocked). Cleared when a demand value changes and by Release, EB and Reset.
    // Per mapping, not per handle: on a shared handle the traction must not clear what the brake has tracked.
    private readonly Dictionary<SteppedMapping, ReleaseTrack> releaseTracks = new(ReferenceEqualityComparer.Instance);
    // Since when a stepped mapping has been moved (released or increased) without knowing its feedback (UnknownFeedbackMs).
    private readonly Dictionary<SteppedMapping, (bool Releasing, DateTimeOffset Since)> unknownSince = new(ReferenceEqualityComparer.Instance);

    // Stepped brake handles whose last computed value was Decrease (still releasing, not stalled). While any is, the
    // speed regulator lever is held at stop (R15). Physical state: Engage does not clear it.
    private readonly HashSet<string> releasingBrakes = new(StringComparer.Ordinal);

    // Traction interlock departure sequence (profile commands.tractionInterlock). Idle while there is no traction to
    // apply; reset by Engage, Release, EB and Reset.
    private enum InterlockPhase
    {
        Idle,
        Releasing,
        Unlocking,
        Done,
    }

    private InterlockPhase interlockPhase;
    private DateTimeOffset unlockSince;
    // When tractionInterlock.brakingWhile last held; followed on every tick, so also while no traction is demanded.
    private DateTimeOffset? lastBraking;

    private sealed class ReleaseTrack(double target, double reference, DateTimeOffset since)
    {
        public double Target { get; } = target;
        public double Reference { get; set; } = reference;
        public DateTimeOffset Since { get; set; } = since;
        public bool Stalled { get; set; }
    }

    // Feedback arrives as float: 0.05f is slightly above the double 0.05 deadband.
    private const double FloatSlack = 1e-6;

    public ControlArbiter(VehicleProfile profile, Func<string, float?> read, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(read);
        this.profile = profile;
        this.read = read;
        this.time = time ?? TimeProvider.System;
        if (profile.Commands.SpeedRegulator is { } def) regulator = new SpeedRegulatorController(def);
    }

    public bool IsEngaged
    {
        get { lock (gate) return engaged; }
    }

    public EmergencyBrakeState Emergency
    {
        get { lock (gate) return emergency; }
    }

    public bool HasRecovery => profile.Commands.EmergencyRecovery.Count > 0;

    public bool HasSpeedRegulator => regulator is not null;

    /// <summary>The rounded regulator target, or null when there is none (no regulator, not set, cleared or stopped).</summary>
    public double? SpeedTargetKmh
    {
        get { lock (gate) return regulator?.TargetKmh; }
    }

    /// <summary>Target and coast read under one lock (Active left null for the state builder); null without a regulator.</summary>
    public SpeedRegulatorState? SpeedRegulatorSnapshot()
    {
        if (regulator is null) return null;
        lock (gate) return new SpeedRegulatorState(regulator.TargetKmh, regulator.IsCoasting, null);
    }

    public ControlResult Engage()
    {
        lock (gate)
        {
            engaged = true;
            // A running auto-release (after an EB release while not engaged) goes on until done or a brake demand is set:
            // the valve is physically still releasing, and the regulator must see that (R15). The same holds for a
            // release under an earlier engagement (Engage while engaged): the brake demand is cleared below, so the
            // release continues as an auto-release and still ends by the deadband or the stall stop.
            if (releasingBrakes.Count > 0) autoRelease = true;
            tractionDemand = null;
            brakeDemand = null;
            interlockPhase = InterlockPhase.Idle;
            regulator?.Clear();
            return ControlResult.Ok;
        }
    }

    public (ControlResult, IReadOnlyList<PendingWrite>) Release()
    {
        lock (gate)
        {
            if (!engaged) return (ControlResult.NotEngaged, []);
            // A shared handle is only returned to zero traction when we are driving it with traction right now;
            // when it is braking (or we never drove it) it stays where it is: release must not drop the brake.
            var drivingTraction = tractionDemand is not null && brakeDemand is not > 0;
            var lastBrakeDemand = brakeDemand;
            engaged = false;
            tractionDemand = null;
            brakeDemand = null;
            releaseTracks.Clear();
            unknownSince.Clear();
            autoRelease = false;
            interlockPhase = InterlockPhase.Idle;
            releasingBrakes.Clear(); // stepped brakes are written Hold below (or stay at EB)
            var writes = new List<PendingWrite>();
            if (emergency != EmergencyBrakeState.Off)
            {
                // The handles stay at EB, but a held regulator key must still be let go.
                AddRegulatorStopLocked(writes);
                return (ControlResult.Ok, writes);
            }

            var done = new HashSet<string>();
            foreach (var seg in profile.Commands.Traction)
            {
                var shared = FindSegment(profile.Commands.Brake, seg.Handle) is not null;
                // Left to the brake below, which holds a stepped handle that is braking: nothing else stops its movement.
                if (shared && !drivingTraction) continue;
                if (done.Add(seg.Handle)) writes.Add(Write(seg.Handle, MapLevel(seg.Mapping, 0)));
            }
            foreach (var seg in profile.Commands.Brake)
            {
                if (seg.Mapping is not SteppedMapping s) continue;
                if (lastBrakeDemand is null && FindSegment(profile.Commands.Traction, seg.Handle) is not null) continue;
                if (!done.Add(seg.Handle)) continue;
                // A handle we had fully released stays at its running position; Hold would lap the brake pipe.
                var releasedByUs = lastBrakeDemand is { } bd && SegmentLevel(seg, bd) <= 0;
                writes.Add(Write(seg.Handle, releasedByUs ? s.Released ?? s.Hold : s.Hold));
            }
            AddRegulatorStopLocked(writes);
            return (ControlResult.Ok, writes);
        }
    }

    public ControlResult SetTraction(double level)
    {
        RequireFinite(level);
        lock (gate)
        {
            if (!engaged) return ControlResult.NotEngaged;
            // A vehicle driven through its speed regulator takes no manual traction (spec 5.10).
            if (profile.Commands.Traction.Count == 0 || regulator is not null) return ControlResult.Unsupported;
            // While the EB is latched or recovering the demand is dropped, not stored: set demands after Off.
            if (emergency != EmergencyBrakeState.Off) return ControlResult.EmergencyActive;
            var traction = Math.Clamp(level, 0, 1);
            // Traction against an applied parking brake locks it in the vehicle: refuse, store nothing.
            // A power-reducing command (level 0) is never refused, so it still replaces an older demand.
            if (traction > 0 && ParkingBrakeAppliedLocked()) return ControlResult.ParkingBrakeApplied;
            // Only a changed demand restarts the stall timers: a caller re-sending the same demand every frame must
            // not keep a stalled release going forever.
            if (!Exact.Same(tractionDemand, traction)) releaseTracks.Clear();
            tractionDemand = traction;
            return ControlResult.Ok;
        }
    }

    public ControlResult SetBrake(double level)
    {
        RequireFinite(level);
        lock (gate)
        {
            if (!engaged) return ControlResult.NotEngaged;
            if (profile.Commands.Brake.Count == 0) return ControlResult.Unsupported;
            // While the EB is latched or recovering the demand is dropped, not stored: set demands after Off.
            if (emergency != EmergencyBrakeState.Off) return ControlResult.EmergencyActive;
            var brake = Math.Clamp(level, 0, 1);
            // Only a changed demand restarts the stall timers (see SetTraction).
            if (!Exact.Same(brakeDemand, brake)) releaseTracks.Clear();
            brakeDemand = brake;
            autoRelease = false; // the explicit demand takes over from an auto-release
            return ControlResult.Ok;
        }
    }

    /// <summary>
    /// Sets the regulator target (rounded down by the controller). Rejected while the emergency brake is not Off,
    /// and then not remembered: after an EB the user must set a new target.
    /// </summary>
    public ControlResult SetSpeedTarget(double kmh)
    {
        if (!double.IsFinite(kmh) || kmh < 0)
            throw new ArgumentOutOfRangeException(nameof(kmh), kmh, "speed target must be a finite number >= 0");
        lock (gate)
        {
            var r = RegulatorGateLocked();
            // Only a target that would drive is refused; a stop target (lever stop) is power-reducing and always accepted.
            if (r == ControlResult.Ok && !regulator!.IsStopTarget(kmh) && ParkingBrakeAppliedLocked())
                r = ControlResult.ParkingBrakeApplied;
            if (r == ControlResult.Ok) regulator!.SetTarget(kmh);
            return r;
        }
    }

    /// <summary>Puts the regulator lever to coast; the target is kept. Same rules as <see cref="SetSpeedTarget"/>.</summary>
    public ControlResult Coast()
    {
        lock (gate)
        {
            var r = RegulatorGateLocked();
            if (r == ControlResult.Ok) regulator!.Coast();
            return r;
        }
    }

    private ControlResult RegulatorGateLocked()
    {
        if (!engaged) return ControlResult.NotEngaged;
        if (regulator is null) return ControlResult.Unsupported;
        return emergency != EmergencyBrakeState.Off ? ControlResult.EmergencyActive : ControlResult.Ok;
    }

    /// <summary>Releases a held regulator key and puts the lever to stop; clears the target. No-op without a regulator.</summary>
    private void AddRegulatorStopLocked(List<PendingWrite> writes)
    {
        if (regulator is not null) writes.AddRange(regulator.Stop());
    }

    public (ControlResult, IReadOnlyList<PendingWrite>) EmergencyOn()
    {
        lock (gate)
        {
            if (!HasEmergency) return (ControlResult.Unsupported, []);
            emergency = EmergencyBrakeState.Active;
            autoRelease = false;
            interlockPhase = InterlockPhase.Idle;
            releaseTracks.Clear();
            unknownSince.Clear();
            releasingBrakes.Clear();
            return (ControlResult.Ok, EmergencyWritesLocked());
        }
    }

    /// <summary>
    /// The EB writes once more, for a latched brake the game no longer has (or never had). Changes no state, so a failed
    /// recovery stays visible. Empty while the emergency brake is Off or being released.
    /// </summary>
    public IReadOnlyList<PendingWrite> EmergencyWrites()
    {
        lock (gate)
        {
            return emergency is EmergencyBrakeState.Active or EmergencyBrakeState.RecoveryFailed ? EmergencyWritesLocked() : [];
        }
    }

    /// <summary>
    /// Takes over the emergency brake of the arbiter this one replaces (another profile for the same vehicle). A failed
    /// recovery stays failed, a running one ends with the brake applied. Returns whether the brake is latched here now.
    /// </summary>
    public bool CarryEmergency(EmergencyBrakeState previous)
    {
        lock (gate)
        {
            if (previous == EmergencyBrakeState.Off || !HasEmergency) return false;
            emergency = previous == EmergencyBrakeState.RecoveryFailed ? previous : EmergencyBrakeState.Active;
            return true;
        }
    }

    /// <summary>
    /// Starts an explicit release. Allowed from every state, including Off (after a reconnect or restart the in-game
    /// handle may still be at EB); while already Recovering it returns Ok and changes nothing (the running recovery
    /// continues). Unsupported when the profile has no emergency brake.
    /// </summary>
    public ControlResult BeginEmergencyRelease()
    {
        lock (gate)
        {
            if (!HasEmergency) return ControlResult.Unsupported;
            emergency = EmergencyBrakeState.Recovering;
            // The recovery moves the handles itself: a running interlock sequence must not resume afterwards.
            interlockPhase = InterlockPhase.Idle;
            return ControlResult.Ok;
        }
    }

    /// <summary>
    /// Ends a release. Failure: RecoveryFailed and the EB writes again (a recovery step may already have moved the EB
    /// handle; the spec keeps it at EB). Success: Off and the writes that really release the brake.
    /// </summary>
    public IReadOnlyList<PendingWrite> CompleteEmergencyRelease(bool recovered)
    {
        lock (gate)
        {
            // Only an in-flight recovery may complete; a stale completion must not lift or downgrade a re-latched EB.
            // Profiles without a recovery procedure complete directly from Active.
            var valid = emergency == EmergencyBrakeState.Recovering
                || (emergency == EmergencyBrakeState.Active && !HasRecovery);
            if (!valid) return [];
            if (!recovered)
            {
                emergency = EmergencyBrakeState.RecoveryFailed;
                autoRelease = false;
                releasingBrakes.Clear();
                return EmergencyWritesLocked();
            }

            emergency = EmergencyBrakeState.Off;
            releaseTracks.Clear();
            unknownSince.Clear();
            // User decision (acceptance 2026-12-12): a completed EB release zeroes every demand. Engagement stays;
            // the pre-EB demands are never handed back (a stale full brake or traction must not come back on its own).
            tractionDemand = engaged ? 0 : null;
            brakeDemand = engaged ? 0 : null;
            var writes = new List<PendingWrite>();
            // The same for the speed target. EmergencyOn has dropped it, but a release does not need an EB before it.
            if (regulator is { IsIdle: false }) AddRegulatorStopLocked(writes);
            var eb = profile.Commands.Emergency!;
            var ebNeedsRelease = EbNeedsReleaseLocked(eb);
            if (engaged)
            {
                // The control loop releases from here (brake 0, traction 0). The EB handle must leave EB now.
                if (!ebNeedsRelease) return writes;
                var computed = new List<PendingWrite>();
                ComputeHandle(eb.Handle, computed);
                if (computed.Count == 0) computed.Add(Write(eb.Handle, profile.Handles[eb.Handle].RunningValue));
                writes.AddRange(computed);
                return writes;
            }

            var done = new HashSet<string>();
            foreach (var seg in profile.Commands.Brake)
            {
                if (!done.Add(seg.Handle)) continue;
                if (seg.Mapping is SteppedMapping) autoRelease = true;
                else writes.Add(Write(seg.Handle, profile.Handles[seg.Handle].RunningValue));
            }
            if (ebNeedsRelease && done.Add(eb.Handle)) writes.Add(Write(eb.Handle, profile.Handles[eb.Handle].RunningValue));
            return writes;
        }
    }

    private bool HasEmergency =>
        profile.Commands.Emergency is { } eb && profile.Handles.ContainsKey(eb.Handle);

    /// <summary>EB value on the EB handle, plus traction cut on every other traction handle.</summary>
    private List<PendingWrite> EmergencyWritesLocked()
    {
        var eb = profile.Commands.Emergency!;
        var writes = new List<PendingWrite> { Write(eb.Handle, eb.Value) };
        var done = new HashSet<string> { eb.Handle };
        // Cut traction on every traction handle except the EB handle (writing it would overwrite the EB value).
        foreach (var seg in profile.Commands.Traction)
        {
            if (!done.Add(seg.Handle)) continue;
            writes.Add(Write(seg.Handle, profile.Handles[seg.Handle].RunningValue));
        }
        AddRegulatorStopLocked(writes);
        return writes;
    }

    /// <summary>
    /// Whether completing a release must still move the EB handle off EB. Without a recovery procedure the release is
    /// the EB handle write itself, so always. With one, only when the handle's last known value is still the EB value
    /// (or unknown): the procedure normally moves it.
    /// </summary>
    private bool EbNeedsReleaseLocked(EmergencyDef eb)
    {
        if (!HasRecovery) return true;
        return read(profile.Handles[eb.Handle].Topic) is not { } v || Exact.Same(v, eb.Value);
    }

    /// <summary>
    /// Computes the handle writes for the current demands; <paramref name="speedKmh"/> (null = unknown) feeds the
    /// speed regulator, which runs only while engaged and the emergency brake is Off. Nothing is computed while the game's
    /// AI drives (<paramref name="aiDrives"/>): it ignores our writes, and one makes the game take no input afterwards.
    /// </summary>
    public IReadOnlyList<PendingWrite> Compute(double? speedKmh = null, bool aiDrives = false)
    {
        lock (gate)
        {
            TrackBrakingLocked(time.GetUtcNow());
            if (aiDrives || emergency != EmergencyBrakeState.Off) return [];
            if (!engaged) return autoRelease ? ComputeAutoRelease() : [];

            UpdateInterlockLocked(time.GetUtcNow());
            var writes = new List<PendingWrite>();
            var done = new HashSet<string>();
            // Engaged during an auto-release and no brake demand yet: the stepped brakes keep auto-releasing.
            var autoReleasing = autoRelease && brakeDemand is null;
            foreach (var seg in profile.Commands.Traction)
            {
                if (done.Add(seg.Handle)) ComputeHandle(seg.Handle, writes);
            }
            foreach (var seg in profile.Commands.Brake)
            {
                if (autoReleasing && seg.Mapping is SteppedMapping) continue;
                if (done.Add(seg.Handle)) ComputeHandle(seg.Handle, writes);
            }
            if (autoReleasing) writes.AddRange(ComputeAutoRelease(done));
            // R15: the lever stays at stop while braking or while a stepped brake is still releasing; setting a target
            // then (CD163, automatic mode) would lock traction until the lever passes through stop again.
            var brakeBusy = brakeDemand > 0 || releasingBrakes.Count > 0;
            if (regulator is not null) writes.AddRange(regulator.Compute(time.GetUtcNow(), speedKmh, brakeBusy));
            return writes;
        }
    }

    public (ControlResult, IReadOnlyList<PendingWrite>) Direction(TrainDirection d)
    {
        lock (gate)
        {
            if (!engaged) return (ControlResult.NotEngaged, []);
            var map = profile.Commands.Direction;
            if (map is null) return (ControlResult.Unsupported, []);
            var press = d switch
            {
                TrainDirection.Forward => map.Forward,
                TrainDirection.Neutral => map.Neutral,
                _ => map.Reverse,
            };
            return (ControlResult.Ok, [new PendingWrite(press.Topic, press.Pressed)]);
        }
    }

    public (ControlResult, PressDef?) DoorPress(DoorSide side, bool open)
    {
        lock (gate)
        {
            if (!engaged) return (ControlResult.NotEngaged, null);
            var doors = profile.Commands.Doors;
            var press = doors is null ? null : open ? (side == DoorSide.Left ? doors.OpenLeft : doors.OpenRight) : doors.Close;
            return press is null ? (ControlResult.Unsupported, null) : (ControlResult.Ok, press);
        }
    }

    /// <summary>
    /// The game's AI driver took over and moves the handles itself: everything that was demanded or still being released
    /// is dropped and must not come back once it is switched off. Writes nothing; engagement and a latched emergency
    /// brake stay. A regulator key that is held is let go by the first <see cref="Compute"/> after the AI.
    /// </summary>
    public void AiTookOver()
    {
        lock (gate)
        {
            tractionDemand = null;
            brakeDemand = null;
            autoRelease = false;
            interlockPhase = InterlockPhase.Idle;
            releaseTracks.Clear();
            unknownSince.Clear();
            releasingBrakes.Clear();
            regulator?.Clear();
        }
    }

    /// <summary>
    /// The game takes our input again after its AI driver moved the handles or our writes were ignored: the demands still
    /// hold, but whatever was started with them (departure sequence, release tracking) starts over.
    /// </summary>
    public void InputsReturned()
    {
        lock (gate)
        {
            interlockPhase = InterlockPhase.Idle;
            releaseTracks.Clear();
            unknownSince.Clear();
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            engaged = false;
            emergency = EmergencyBrakeState.Off;
            tractionDemand = null;
            brakeDemand = null;
            autoRelease = false;
            interlockPhase = InterlockPhase.Idle;
            releaseTracks.Clear();
            unknownSince.Clear();
            releasingBrakes.Clear();
            regulator?.Clear();
        }
    }

    /// <summary>True only when the profile maps the parking brake and it reads applied; unknown never blocks.</summary>
    private bool ParkingBrakeAppliedLocked() =>
        profile.Readings.TryGetValue(ReadingKeys.ParkingBrakeActive, out var map) && read(map.Topic) is >= 0.5f;

    private void TrackBrakingLocked(DateTimeOffset now)
    {
        if (profile.Commands.TractionInterlock?.BrakingWhile is { } b && b.IsMet(read(b.Topic))) lastBraking = now;
    }

    /// <summary>
    /// Advances the traction interlock sequence (Impuls departure): Releasing (write ReleaseValue) while the feedback is
    /// above the threshold or BrakingWhile holds (or held within BrakingReleaseMs), then Unlocking (write UnlockValue for UnlockMs, skipped when that is 0), then Done (write the demand). Only runs
    /// while engaged, EB Off, traction demand &gt; 0 and no brake demand; otherwise Idle. Unknown (or NaN) feedback never
    /// blocks: Done, after the unlock when the handle is known to be at ReleaseValue. Feedback rising above the threshold
    /// again restarts at Releasing, but not within ReapplyGraceMs from the start of the unlock: the unlock value may apply
    /// a holding brake that releases under power (Impuls).
    /// </summary>
    private void UpdateInterlockLocked(DateTimeOffset now)
    {
        if (profile.Commands.TractionInterlock is not { } ti) return;
        if (tractionDemand is not > 0 || brakeDemand is > 0)
        {
            interlockPhase = InterlockPhase.Idle;
            return;
        }
        var fb = read(ti.Feedback);
        var known = fb is { } f && !float.IsNaN(f);
        // The electric brake: traction locks although the brake cylinder is empty, and for a while after it has faded.
        var braking = lastBraking is { } last && (last == now || now - last < TimeSpan.FromMilliseconds(ti.BrakingReleaseMs));
        var handle = read(profile.Handles[profile.Commands.Traction[0].Handle].Topic);
        // Unknown feedback never blocks. It counts as released: a handle known to be at the release value (always so
        // mid-sequence) still goes through the unlock before the demand, any other one takes the demand at once.
        var atRelease = handle is { } at && Math.Abs(at - ti.ReleaseValue) <= FloatSlack;
        if (!known && !braking && (interlockPhase == InterlockPhase.Done || (interlockPhase == InterlockPhase.Idle && !atRelease)))
        {
            interlockPhase = InterlockPhase.Done;
            return;
        }
        // Compared in the topic's float precision, so a feedback of exactly the threshold counts as released.
        var inGrace = interlockPhase is InterlockPhase.Unlocking or InterlockPhase.Done && ti.ReapplyGraceMs > 0
            && now - unlockSince < TimeSpan.FromMilliseconds(ti.ReapplyGraceMs);
        if ((braking || (known && fb > (float)ti.ReleasedAtOrBelow)) && !inGrace)
        {
            interlockPhase = InterlockPhase.Releasing;
            return;
        }
        switch (interlockPhase)
        {
            case InterlockPhase.Releasing or InterlockPhase.Idle when ti.UnlockMs == 0:
                interlockPhase = InterlockPhase.Done;
                break;
            case InterlockPhase.Releasing:
                interlockPhase = InterlockPhase.Unlocking;
                unlockSince = now;
                break;
            case InterlockPhase.Unlocking when now - unlockSince >= TimeSpan.FromMilliseconds(ti.UnlockMs):
                interlockPhase = InterlockPhase.Done;
                break;
            case InterlockPhase.Idle:
                // Released when traction is requested. Only a handle known to be elsewhere than the release value cannot
                // hold a latched lock (store values include our own writes); an unknown handle, or one left at the
                // release value (Engage mid-sequence, profile swap, link loss), goes through the unlock first.
                if (handle is { } h && !float.IsNaN(h) && !atRelease)
                {
                    interlockPhase = InterlockPhase.Done;
                }
                else
                {
                    interlockPhase = InterlockPhase.Unlocking;
                    unlockSince = now;
                }
                break;
        }
    }

    /// <summary>The raw value the interlock sequence writes instead of the traction demand, or null to write the demand.</summary>
    private float? InterlockValueLocked() => interlockPhase switch
    {
        InterlockPhase.Releasing => profile.Commands.TractionInterlock!.ReleaseValue,
        InterlockPhase.Unlocking => profile.Commands.TractionInterlock!.UnlockValue,
        _ => null,
    };

    private static void RequireFinite(double level)
    {
        if (!double.IsFinite(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "command level must be a finite number");
    }

    private static HandleSegment? FindSegment(IReadOnlyList<HandleSegment> segments, string handle)
    {
        foreach (var s in segments)
        {
            if (s.Handle == handle) return s;
        }
        return null;
    }

    private PendingWrite Write(string handle, float value) => new(profile.Handles[handle].Topic, value);

    private static double SegmentLevel(HandleSegment seg, double demand)
    {
        var span = seg.To - seg.From;
        if (span <= 0) return demand >= seg.To ? 1 : 0;
        return Math.Clamp((demand - seg.From) / span, 0, 1);
    }

    private float MapLevel(HandleMapping mapping, double level) => mapping switch
    {
        RangeMapping r => RangeMapper.Map(r, level),
        PositionsMapping p => PositionsMapper.Map(p, level),
        SteppedMapping s => SteppedController.Next(s, level, SteppedController.Feedback(s, read)),
        _ => throw new InvalidOperationException("unknown handle mapping"),
    };

    private void ComputeHandle(string handle, List<PendingWrite> writes)
    {
        var t = FindSegment(profile.Commands.Traction, handle);
        var b = FindSegment(profile.Commands.Brake, handle);
        var braking = brakeDemand is > 0;

        if (t is not null && b is not null)
        {
            // Shared handle: any brake demand wins over traction.
            if (braking) Add(b, SegmentLevel(b, brakeDemand!.Value));
            else if (tractionDemand is <= 0 && brakeDemand is not null && SharedReleaseLocked(handle, b) is { } release)
                writes.Add(Write(handle, release));
            else if (tractionDemand is { } td) AddTraction(t, td);
            else if (brakeDemand is { } bd) Add(b, SegmentLevel(b, bd));
        }
        else if (b is not null)
        {
            if (brakeDemand is { } bd) Add(b, SegmentLevel(b, bd));
        }
        else if (t is not null && tractionDemand is { } td)
        {
            // Braking cuts traction.
            if (braking) Add(t, 0);
            else AddTraction(t, td);
        }

        void AddTraction(HandleSegment seg, double demand)
        {
            // The interlock phase is Idle whenever traction is not the active command, so an override here is always
            // a traction write (never over a brake demand or the EB, which returns before Compute gets here).
            if (InterlockValueLocked() is { } raw)
            {
                // The vehicle ignored whatever was demanded before the wait: a stepped handle starts afresh after it.
                if (seg.Mapping is SteppedMapping s) unknownSince.Remove(s);
                writes.Add(Write(handle, raw));
            }
            else
            {
                Add(seg, SegmentLevel(seg, demand));
            }
        }

        void Add(HandleSegment seg, double level)
        {
            if (seg.Mapping is SteppedMapping s)
            {
                var v = SteppedValueLocked(s, level, out _);
                if (ReferenceEquals(seg, b)) TrackReleasingLocked(handle, s, v);
                if (v is { } value) writes.Add(Write(handle, value));
            }
            else
            {
                writes.Add(Write(handle, MapLevel(seg.Mapping, level)));
            }
        }
    }

    /// <summary>
    /// Both demands of a shared handle are 0: Decrease while its stepped brake is still applied, or null once it is
    /// released (or stalled at a holding pressure) and the handle can go to the neutral position of the traction, which
    /// on some vehicles keeps the brake as it is (Elf).
    /// </summary>
    private float? SharedReleaseLocked(string handle, HandleSegment brake)
    {
        if (brake.Mapping is not SteppedMapping { Released: null } s) return null;
        var v = SteppedValueLocked(s, 0, out var stalled);
        // Inside the deadband the regulation would hold; here the rest has to come off too.
        var applied = Exact.Same(v, s.Decrease) || (v is not null && SteppedController.Feedback(s, read) > FloatSlack);
        float? release = applied && !stalled ? s.Decrease : null;
        TrackReleasingLocked(handle, s, release);
        return release;
    }

    /// <summary>
    /// The closed-loop value for a stepped handle, with the release stall stop: while it writes Decrease and the
    /// feedback has not fallen by more than the deadband within ReleaseStallMs, it writes Hold once and then nothing
    /// (null) until a changed demand or another command clears the tracking, or the target changes. <paramref name="stalled"/> is true from the
    /// stall on. Some vehicles never release below a holding pressure (CD163 in automatic mode keeps ~1.9 bar).
    /// </summary>
    private float? SteppedValueLocked(SteppedMapping s, double level, out bool stalled)
    {
        stalled = false;
        var fb = SteppedController.Feedback(s, read);
        var next = SteppedController.Next(s, level, fb);
        var releasing = level <= 0;
        if (releasing && s.Released is not null || fb is { } known && !double.IsNaN(known))
        {
            unknownSince.Remove(s);
        }
        else if (s.UnknownFeedbackMs > 0 && level < 1)
        {
            // A changed demand does not restart the time (a caller that ramps its demand must not run away); going from
            // applying to releasing or back does.
            var now0 = time.GetUtcNow();
            if (!unknownSince.TryGetValue(s, out var attempt) || attempt.Releasing != releasing)
                unknownSince[s] = attempt = (releasing, now0);
            if ((now0 - attempt.Since).TotalMilliseconds < s.UnknownFeedbackMs) return releasing ? s.Decrease : s.Increase;
            stalled = releasing; // still no value: the feedback is not changing, so there is nothing left to release
        }
        if (level <= 0 && s.Released is not null)
        {
            // The running position is stable: nothing to regulate and nothing to stall.
            releaseTracks.Remove(s);
            return next;
        }
        var target = Math.Clamp(level, 0, 1) * s.FeedbackMax;
        releaseTracks.TryGetValue(s, out var track);
        if (track is not null && !Exact.Same(track.Target, target))
        {
            releaseTracks.Remove(s);
            track = null;
        }
        if (track is { Stalled: true })
        {
            stalled = true;
            return null;
        }
        if (!Exact.Same(next, s.Decrease) || fb is not { } f)
        {
            releaseTracks.Remove(s);
            return next;
        }

        var now = time.GetUtcNow();
        if (track is null)
        {
            releaseTracks[s] = new ReleaseTrack(target, f, now);
            return next;
        }
        if (track.Reference - f > s.Deadband)
        {
            track.Reference = f;
            track.Since = now;
            return next;
        }
        if ((now - track.Since).TotalMilliseconds >= s.ReleaseStallMs)
        {
            track.Stalled = true;
            stalled = true;
            return s.Hold;
        }
        return next;
    }

    /// <summary>
    /// Records whether a stepped brake handle is still releasing: its computed value is Decrease, or its running
    /// position while the feedback is not near 0 yet.
    /// </summary>
    private void TrackReleasingLocked(string handle, SteppedMapping s, float? value)
    {
        var releasing = s.Released is not null && Exact.Same(value, s.Released)
            ? !(SteppedController.Feedback(s, read) <= s.Deadband + FloatSlack)
            : Exact.Same(value, s.Decrease);
        if (releasing) releasingBrakes.Add(handle);
        else releasingBrakes.Remove(handle);
    }

    /// <summary>Auto-release of the stepped brakes; handles in <paramref name="skip"/> were already computed this tick.</summary>
    private List<PendingWrite> ComputeAutoRelease(IReadOnlySet<string>? skip = null)
    {
        var writes = new List<PendingWrite>();
        var allDone = true;
        var done = new HashSet<string>();
        foreach (var seg in profile.Commands.Brake)
        {
            if (seg.Mapping is not SteppedMapping s || !done.Add(seg.Handle)) continue;
            if (skip is not null && skip.Contains(seg.Handle)) continue;
            if (s.Released is { } released)
            {
                // One write to the running position releases the brake; there is nothing to stop afterwards.
                TrackReleasingLocked(seg.Handle, s, released);
                writes.Add(Write(seg.Handle, released));
                continue;
            }
            var fb = SteppedController.Feedback(s, read);
            if (fb is { } f && f <= s.Deadband + FloatSlack)
            {
                releasingBrakes.Remove(seg.Handle);
                writes.Add(Write(seg.Handle, s.Hold));
                continue;
            }
            // A stalled release writes Hold once and counts as done: the auto-release ends.
            var v = SteppedValueLocked(s, 0, out var stalled);
            TrackReleasingLocked(seg.Handle, s, v);
            if (v is { } value) writes.Add(Write(seg.Handle, value));
            if (!stalled) allDone = false;
        }
        if (allDone) autoRelease = false;
        return writes;
    }
}
