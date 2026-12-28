// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Threading.Tasks;

namespace SimRailConnect.Mqtt.Controls;

/// <summary>
/// Train control commands. Traction and brake are levels in [0, 1] applied by the client's control loop;
/// they require <see cref="Engage"/>. Emergency braking does not.
/// </summary>
/// <remarks>
/// <see cref="ControlResult.NotConnected"/> means either that there is no broker connection or that the vehicle has not
/// been identified yet (no profile selected after connecting or after a vehicle change); retry later.
/// Buttons are written as press, hold, release. If the link drops (or the vehicle changes) while a button is held,
/// the release is not written; the button may stay pressed in the game.
/// </remarks>
public sealed class TrainControls
{
    private readonly SimRailMqttClient client;

    internal TrainControls(SimRailMqttClient client) => this.client = client;

    /// <summary>Takes control. Clears any previous traction/brake demand; do not call it as a keepalive.</summary>
    public ControlResult Engage() => client.Engage();

    /// <summary>
    /// Gives up control: traction to zero, brake kept where it is (stepped handles to hold). A handle shared by traction
    /// and brake is returned to zero traction only while it is being driven with traction; when braking it is not moved.
    /// </summary>
    public Task<ControlResult> ReleaseAsync() => client.ReleaseAsync();

    /// <summary>
    /// Requests traction level 0-1 (clamped). While the emergency brake is not Off it returns EmergencyActive and the
    /// demand is dropped; a completed EB release sets every demand to 0, so set demands after Emergency is Off.
    /// Returns ParkingBrakeApplied (nothing stored or written) for a level above 0 when the profile reads the parking
    /// brake and it is applied; level 0 is always accepted, and an unknown reading does not block. A parking brake
    /// applied later does not cut running traction: no write is made on its own. With a traction interlock in the
    /// profile (Impuls), a departure runs a sequence first: the profile's release value (traction 0%) while the brake
    /// cylinder is above the threshold, then the unlock value (neutral) for the unlock time, then the demand; it
    /// restarts if the brake cylinder rises again. An unknown brake cylinder does not hold traction back. A held demand
    /// still returns Ok: check BrakeCylinderBar to see why traction is not applied yet.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is NaN or infinite.</exception>
    public Task<ControlResult> SetTractionAsync(double level)
    {
        RequireFinite(level);
        return Task.FromResult(client.SetDemand(traction: true, level));
    }

    /// <summary>
    /// Requests brake level 0-1 (clamped). Level 1 on a stepped handle holds "increase" (full brake, not regulated).
    /// While the emergency brake is not Off it returns EmergencyActive and the demand is dropped; a completed EB release
    /// sets every demand to 0, so set demands after Emergency is Off.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is NaN or infinite.</exception>
    public Task<ControlResult> SetBrakeAsync(double level)
    {
        RequireFinite(level);
        return Task.FromResult(client.SetDemand(traction: false, level));
    }

    /// <summary>
    /// Whether the current vehicle profile maps an on-board speed regulator. When true, drive with
    /// <see cref="SetSpeedTargetAsync"/> / <see cref="CoastAsync"/> (<see cref="SetTractionAsync"/> returns Unsupported).
    /// False when not connected or no vehicle profile is selected yet.
    /// </summary>
    public bool HasSpeedRegulator => client.HasSpeedRegulator;

    /// <summary>
    /// Sets the speed regulator's target speed in km/h, rounded down to the nearest available setpoint (e.g. 75 to 70).
    /// A target of 0 only puts the lever to stop. Requires Engage; Unsupported without a regulator; EmergencyActive (and
    /// not remembered) while the emergency brake is not Off: after an EB the target must be set again. The writes are
    /// made by the control loop. While braking (brake demand &gt; 0) or while a stepped brake is still releasing, the
    /// lever is held at stop (also when coasting); start/run/coast follow once the release has finished.
    /// ParkingBrakeApplied (target not stored) when the profile reads the parking brake applied and the target rounds
    /// to a driving setpoint; a target that rounds to stop is always accepted.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kmh"/> is NaN, infinite or negative.</exception>
    public Task<ControlResult> SetSpeedTargetAsync(double kmh)
    {
        if (!double.IsFinite(kmh) || kmh < 0)
            throw new ArgumentOutOfRangeException(nameof(kmh), kmh, "speed target must be a finite number >= 0");
        return Task.FromResult(client.SetSpeedTarget(kmh));
    }

    /// <summary>
    /// Puts the speed regulator lever to coast; the target is kept. Same results as <see cref="SetSpeedTargetAsync"/>,
    /// except that it never returns ParkingBrakeApplied (coasting reduces power).
    /// </summary>
    public Task<ControlResult> CoastAsync() => Task.FromResult(client.Coast());

    /// <summary>
    /// Applies (true) or releases (false) the emergency brake. Both are explicit commands and always write, whatever the
    /// current <see cref="TrainState.Emergency"/> (after a reconnect or restart the in-game handle may still be at EB even
    /// though the state is Off). Applying does not require Engage and always wins over a release in progress. Releasing
    /// may run the profile's recovery procedure in the background (<see cref="TrainState.Emergency"/> = Recovering;
    /// calling it again meanwhile returns Ok and starts nothing); if the procedure fails the state is RecoveryFailed and
    /// the EB handle is written back to EB. A completed release sets the traction and brake demands to 0 (engagement is
    /// kept; the pre-EB demands are not handed back). A recovery button held when the link drops is not released.
    /// Returns Unsupported when the profile maps no emergency brake.
    /// </summary>
    public Task<ControlResult> EmergencyBrakeAsync(bool active) =>
        active ? client.EmergencyOnAsync() : client.EmergencyReleaseAsync();

    /// <summary>
    /// Presses the direction button for <paramref name="direction"/>; completes after the button is released.
    /// If the link drops while the button is held, the release is not written.
    /// </summary>
    public Task<ControlResult> SetDirectionAsync(TrainDirection direction) => client.DirectionAsync(direction);

    /// <summary>
    /// Presses the door button; completes after the button is released.
    /// If the link drops while the button is held, the release is not written.
    /// </summary>
    public Task<ControlResult> SetDoorsAsync(DoorSide side, bool open) => client.DoorsAsync(side, open);

    private static void RequireFinite(double level)
    {
        if (!double.IsFinite(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "command level must be a finite number");
    }
}
