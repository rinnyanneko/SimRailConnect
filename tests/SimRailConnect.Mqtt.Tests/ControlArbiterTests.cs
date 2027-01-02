// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Time.Testing;
using SimRailConnect.Mqtt.Controls;
using SimRailConnect.Mqtt.Profiles;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Tests;

public class ControlArbiterTests
{
    private const string DriveHandle = "physics_input_test/drive_handle";
    private const string MainBrake = "physics_input_test/main_brake";
    private const string BrakeCyl = "physics_output_test/brakecyl_pressure";

    private readonly Dictionary<string, float?> values = new();

    private static VehicleProfile Load(string name) =>
        ProfileLoader.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestProfiles", name)), name);

    private ControlArbiter Create(string name) => Create(Load(name));

    private ControlArbiter Create(VehicleProfile p) => new(p, t => values.TryGetValue(t, out var v) ? v : null);

    private static float ValueOf(IReadOnlyList<PendingWrite> writes, string topic) =>
        Assert.Single(writes, w => w.Topic == topic).Value;

    [Fact]
    public void NotEngaged_RejectsAndWritesNothing()
    {
        var a = Create("stepped-shared.json");
        Assert.False(a.IsEngaged);
        Assert.Equal(ControlResult.NotEngaged, a.SetTraction(0.5));
        Assert.Equal(ControlResult.NotEngaged, a.SetBrake(0.5));
        Assert.Equal(ControlResult.NotEngaged, a.Direction(TrainDirection.Forward).Item1);
        Assert.Equal(ControlResult.NotEngaged, a.DoorPress(DoorSide.Left, true).Item1);
        var (r, writes) = a.Release();
        Assert.Equal(ControlResult.NotEngaged, r);
        Assert.Empty(writes);
        Assert.Empty(a.Compute());
    }

    [Fact]
    public void UnknownProfile_CommandsUnsupported()
    {
        var a = Create(ProfileLoader.LoadGeneral());
        Assert.Equal(ControlResult.Ok, a.Engage());
        Assert.Equal(ControlResult.Unsupported, a.SetTraction(0.5));
        Assert.Equal(ControlResult.Unsupported, a.SetBrake(0.5));
        var (r, writes) = a.EmergencyOn();
        Assert.Equal(ControlResult.Unsupported, r);
        Assert.Empty(writes);
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);
        Assert.Equal(ControlResult.Unsupported, a.Direction(TrainDirection.Forward).Item1);
        Assert.Equal(ControlResult.Unsupported, a.DoorPress(DoorSide.Right, true).Item1);
        Assert.Empty(a.Compute());
    }

    [Fact]
    public void SharedHandle_BrakeWins()
    {
        var p = Load("stepped-shared.json");
        var a = Create(p);
        var tractionMap = (RangeMapping)p.Commands.Traction[0].Mapping;
        var brakeMap = (RangeMapping)p.Commands.Brake[1].Mapping; // drive_handle part, command [0.5, 1]
        a.Engage();
        a.SetTraction(0.8);
        a.SetBrake(0.2);
        // Any brake demand wins: drive_handle takes the brake mapping (its segment level is 0 at command 0.2).
        var v = ValueOf(a.Compute(), DriveHandle);
        Assert.Equal(RangeMapper.Map(brakeMap, 0), v, 4);
        Assert.NotEqual(RangeMapper.Map(tractionMap, 0.8), v);

        a.SetBrake(0.75);
        Assert.Equal(RangeMapper.Map(brakeMap, 0.5), ValueOf(a.Compute(), DriveHandle), 4);

        a.SetBrake(0);
        Assert.Equal(RangeMapper.Map(tractionMap, 0.8), ValueOf(a.Compute(), DriveHandle), 4);
    }

    [Fact]
    public void SharedHandle_BrakeWins_SingleLever()
    {
        var p = Load("single-lever.json");
        var a = Create(p);
        var tractionMap = (RangeMapping)p.Commands.Traction[0].Mapping;
        var brakeMap = (RangeMapping)p.Commands.Brake[0].Mapping;
        a.Engage();
        a.SetTraction(0.8);
        a.SetBrake(0.2);
        var writes = a.Compute();
        Assert.Single(writes);
        Assert.Equal(RangeMapper.Map(brakeMap, 0.2), ValueOf(writes, DriveHandle), 4);
        a.SetBrake(0);
        Assert.Equal(RangeMapper.Map(tractionMap, 0.8), ValueOf(a.Compute(), DriveHandle), 4);
    }

    [Fact]
    public void MultiSegment_Sequential()
    {
        var a = Create("multi-range.json");
        a.Engage();
        a.SetBrake(0.15);
        var w = a.Compute();
        Assert.Equal(0.5f, ValueOf(w, "physics_input_test/ed_brake"), 4);
        Assert.Equal(0f, ValueOf(w, "physics_input_test/main_brake"), 4);

        a.SetBrake(0.65);
        w = a.Compute();
        Assert.Equal(1f, ValueOf(w, "physics_input_test/ed_brake"), 4);
        Assert.Equal(0.5f, ValueOf(w, "physics_input_test/main_brake"), 4);
    }

    [Fact]
    public void Emergency_LocksHandle()
    {
        var a = Create("stepped-shared.json");
        a.Engage();
        a.SetBrake(0.3);
        var (r, writes) = a.EmergencyOn();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Equal(5f, ValueOf(writes, MainBrake));
        Assert.Equal(EmergencyBrakeState.Active, a.Emergency);
        Assert.Empty(a.Compute());
        Assert.Equal(ControlResult.EmergencyActive, a.SetBrake(0.1));
        Assert.Equal(ControlResult.EmergencyActive, a.SetTraction(0.1));
        Assert.Empty(a.Compute());

        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        Assert.Equal(EmergencyBrakeState.Recovering, a.Emergency);
        Assert.Empty(a.Compute());
    }

    [Fact]
    public void Emergency_WorksWithoutEngage()
    {
        var a = Create("stepped-shared.json");
        var (r, writes) = a.EmergencyOn();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Equal(5f, ValueOf(writes, MainBrake));
        Assert.True(a.HasRecovery);
        Assert.False(Create("multi-range.json").HasRecovery);
    }

    [Fact]
    public void Emergency_CutsTraction_SharedHandle()
    {
        var p = Load("stepped-shared.json");
        var a = Create(p);
        a.Engage();
        a.SetTraction(0.8);
        Assert.Equal(0.8f, ValueOf(a.Compute(), DriveHandle), 4);
        var (_, writes) = a.EmergencyOn();
        Assert.Equal(5f, ValueOf(writes, MainBrake));
        Assert.Equal(p.Handles["drive_handle"].RunningValue, ValueOf(writes, DriveHandle));
        Assert.Equal(2, writes.Count);
    }

    [Fact]
    public void Emergency_DoesNotOverwriteEbHandle()
    {
        var a = Create("single-lever.json");
        a.Engage();
        a.SetTraction(0.8);
        var (_, writes) = a.EmergencyOn();
        var w = Assert.Single(writes);
        Assert.Equal(DriveHandle, w.Topic);
        Assert.Equal(0f, w.Value);
    }

    [Fact]
    public void Emergency_SteppedTraction_WritesNeutral()
    {
        var p = Load("stepped-traction.json");
        var a = Create(p);
        a.Engage();
        a.SetTraction(0.8);
        var (_, writes) = a.EmergencyOn();
        Assert.Equal(5f, ValueOf(writes, MainBrake));
        var neutral = ValueOf(writes, DriveHandle);
        Assert.Equal(p.Handles["drive_handle"].RunningValue, neutral);
        Assert.NotEqual(((SteppedMapping)p.Commands.Traction[0].Mapping).Decrease, neutral);
    }

    [Fact]
    public void Emergency_ReleaseEngaged_ZeroesAllDemands()
    {
        var a = Create("multi-range.json");
        a.Engage();
        a.SetTraction(0.5);
        a.SetBrake(0.15);
        a.EmergencyOn();
        // Demands set while the EB is latched are dropped too.
        Assert.Equal(ControlResult.EmergencyActive, a.SetBrake(0.65));
        Assert.Equal(ControlResult.EmergencyActive, a.SetTraction(0.9));
        a.BeginEmergencyRelease();
        // No recovery procedure: the completion itself moves the EB handle, to brake 0 (running).
        var done = Assert.Single(a.CompleteEmergencyRelease(true));
        Assert.Equal(new PendingWrite("physics_input_test/main_brake", 0f), done);
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);
        Assert.True(a.IsEngaged);
        var w = a.Compute();
        Assert.Equal(0f, ValueOf(w, "physics_input_test/ed_brake"), 4);
        Assert.Equal(0f, ValueOf(w, "physics_input_test/main_brake"), 4);
        Assert.Equal(0f, ValueOf(w, "physics_input_test/traction"), 4);

        // New demands after Off apply normally.
        Assert.Equal(ControlResult.Ok, a.SetTraction(0.4));
        Assert.Equal(0.4f, ValueOf(a.Compute(), "physics_input_test/traction"), 4);
    }

    [Fact]
    public void Emergency_ReleaseEngaged_SteppedBrakeReleases_SharedHandleNoTraction()
    {
        var a = Create("stepped-shared.json");
        a.Engage();
        a.SetTraction(0.8);
        a.SetBrake(0.4);
        a.EmergencyOn();
        a.BeginEmergencyRelease();
        values[BrakeCyl] = 3f;
        a.CompleteEmergencyRelease(true);
        Assert.True(a.IsEngaged);

        for (var i = 0; i < 5; i++)
        {
            var w = a.Compute();
            Assert.Equal(0f, ValueOf(w, MainBrake)); // decrease: brake demand 0 releases
            Assert.Equal(0f, ValueOf(w, DriveHandle)); // traction 0, not the pre-EB 0.8
        }
    }

    [Fact]
    public void Emergency_ReleaseNotEngaged_RangeBrakeToRunning()
    {
        var a = Create("multi-range.json");
        a.EmergencyOn();
        var w = a.CompleteEmergencyRelease(true);
        Assert.Equal(0f, ValueOf(w, "physics_input_test/ed_brake"));
        Assert.Equal(0f, ValueOf(w, "physics_input_test/main_brake"));
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);
        Assert.Empty(a.Compute());
    }

    [Fact]
    public void Emergency_ReleaseNotEngaged_SteppedAutoRelease()
    {
        var a = Create("stepped-shared.json");
        a.EmergencyOn();
        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        var w = a.CompleteEmergencyRelease(true);
        Assert.Equal(0f, ValueOf(w, DriveHandle)); // range brake part goes to running
        Assert.DoesNotContain(w, x => x.Topic == MainBrake);
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);

        values[BrakeCyl] = 2.0f;
        var c = Assert.Single(a.Compute());
        Assert.Equal(new PendingWrite(MainBrake, 0f), c); // Decrease

        values[BrakeCyl] = 0.05f;
        c = Assert.Single(a.Compute());
        Assert.Equal(new PendingWrite(MainBrake, 1f), c); // Hold

        Assert.Empty(a.Compute());
    }

    [Fact]
    public void Emergency_RecoveryFailed()
    {
        var a = Create("stepped-shared.json");
        a.Engage();
        a.EmergencyOn();
        a.BeginEmergencyRelease();
        Assert.Equal(5f, ValueOf(a.CompleteEmergencyRelease(false), MainBrake)); // handle stays at EB
        Assert.Equal(EmergencyBrakeState.RecoveryFailed, a.Emergency);
        Assert.Empty(a.Compute());
        Assert.Equal(ControlResult.EmergencyActive, a.SetBrake(0.2));
    }

    [Fact]
    public void Release_HoldsBrake()
    {
        var a = Create("stepped-shared.json");
        a.Engage();
        a.SetTraction(0.8);
        a.SetBrake(0);
        var (r, w) = a.Release();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Equal(1f, ValueOf(w, MainBrake)); // stepped brake → Hold
        Assert.Equal(0f, ValueOf(w, DriveHandle)); // traction level 0
        Assert.False(a.IsEngaged);
        Assert.Empty(a.Compute());

        var b = Create("multi-range.json");
        b.Engage();
        b.SetTraction(0);
        b.SetBrake(0.65);
        (r, w) = b.Release();
        Assert.Equal(ControlResult.Ok, r);
        var only = Assert.Single(w); // range brakes are not written
        Assert.Equal(new PendingWrite("physics_input_test/traction", 0f), only);
    }

    [Fact]
    public void Release_DuringEmergency_WritesNothing()
    {
        var a = Create("stepped-shared.json");
        a.Engage();
        a.EmergencyOn();
        var (_, w) = a.Release();
        Assert.Empty(w);
        Assert.False(a.IsEngaged);
        Assert.Equal(EmergencyBrakeState.Active, a.Emergency);
    }

    [Fact]
    public void SetBrake_NaN_Throws()
    {
        var a = Create("stepped-shared.json");
        a.Engage();
        Assert.Throws<ArgumentOutOfRangeException>(() => a.SetBrake(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => a.SetBrake(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => a.SetTraction(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => a.SetTraction(double.NegativeInfinity));
        Assert.Empty(a.Compute());
    }

    [Fact]
    public void Reset_ClearsEverythingWithoutWrites()
    {
        var a = Create("stepped-shared.json");
        a.Engage();
        a.SetTraction(0.5);
        a.EmergencyOn();
        a.Reset();
        Assert.False(a.IsEngaged);
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);
        Assert.Empty(a.Compute());
        a.Engage();
        Assert.Empty(a.Compute()); // no demand carried over
    }

    [Fact]
    public void Compute_SkipsCommandsNotYetSet()
    {
        var a = Create("multi-range.json");
        a.Engage();
        Assert.Empty(a.Compute());
        a.SetTraction(0.4);
        var only = Assert.Single(a.Compute());
        Assert.Equal("physics_input_test/traction", only.Topic);
    }

    [Fact]
    public void Brake_CutsTractionOnSeparateHandle()
    {
        var a = Create("multi-range.json");
        a.Engage();
        a.SetTraction(0.8);
        a.SetBrake(0.1);
        Assert.Equal(0f, ValueOf(a.Compute(), "physics_input_test/traction"), 4);
    }

    [Fact]
    public void DirectionAndDoors_ReturnPress()
    {
        var p = Load("multi-range.json");
        var fwd = new PressDef("in/fwd", 1, 0, 200);
        var openL = new PressDef("in/open_left", 1, 0, 300);
        var close = new PressDef("in/close", 1, 0, 300);
        var a = Create(p with
        {
            Commands = p.Commands with
            {
                Direction = new DirectionMap(fwd, new PressDef("in/n", 1, 0, 200), new PressDef("in/r", 1, 0, 200)),
                Doors = new DoorsMap(openL, null, close),
            },
        });
        a.Engage();
        var (r, w) = a.Direction(TrainDirection.Forward);
        Assert.Equal(ControlResult.Ok, r);
        Assert.Equal(new PendingWrite("in/fwd", 1f), Assert.Single(w));
        Assert.Equal((ControlResult.Ok, openL), a.DoorPress(DoorSide.Left, true));
        Assert.Equal((ControlResult.Unsupported, (PressDef?)null), a.DoorPress(DoorSide.Right, true));
        Assert.Equal((ControlResult.Ok, close), a.DoorPress(DoorSide.Right, false));
    }

    [Fact]
    public void Positions_RescaledHairAboveNotch_KeepsNotch()
    {
        var p = Load("multi-range.json");
        var notched = p with
        {
            Commands = p.Commands with
            {
                Brake = [
                    new HandleSegment("ed", 0, 0.3, new PositionsMapping(
                        [new PositionLevel(0f, 0), new PositionLevel(1f, 1.0 / 3), new PositionLevel(2f, 2.0 / 3), new PositionLevel(3f, 1)],
                        PositionRounding.AtLeast)),
                    p.Commands.Brake[1],
                ],
            },
        };
        var a = Create(notched);
        a.Engage();
        a.SetBrake(0.2); // (0.2 - 0) / 0.3 lands a hair off 2/3
        Assert.Equal(2f, ValueOf(a.Compute(), "physics_input_test/ed_brake"));
    }

    [Fact]
    public void StaleRecoveryCompletion_DoesNotLiftRelatchedEmergency()
    {
        var a = Create("stepped-shared.json");
        a.Engage();
        a.SetTraction(0.8);
        a.EmergencyOn();
        a.BeginEmergencyRelease();
        a.EmergencyOn();
        Assert.Empty(a.CompleteEmergencyRelease(true));
        Assert.Equal(EmergencyBrakeState.Active, a.Emergency);
        Assert.Empty(a.Compute());

        Assert.Empty(a.CompleteEmergencyRelease(false));
        Assert.Equal(EmergencyBrakeState.Active, a.Emergency);
        Assert.Empty(a.Compute());
    }

    [Fact]
    public void Release_SharedHandleBraking_DoesNotWriteSharedHandle()
    {
        // Item 1: drive_handle carries traction and a range brake segment; braking with it must survive Release.
        var a = Create("stepped-shared.json");
        a.Engage();
        a.SetTraction(0.5);
        a.SetBrake(0.8);
        Assert.Contains(a.Compute(), w => w.Topic == DriveHandle);
        var (r, w) = a.Release();
        Assert.Equal(ControlResult.Ok, r);
        Assert.DoesNotContain(w, x => x.Topic == DriveHandle);
        Assert.Equal(1f, ValueOf(w, MainBrake)); // stepped brake → Hold

        var b = Create("single-lever.json");
        b.Engage();
        b.SetBrake(0.8);
        (r, w) = b.Release();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Empty(w);
    }

    [Fact]
    public void Release_SharedHandleNotDriven_DoesNotWriteSharedHandle()
    {
        // Engage clears demands: a shared handle the arbiter never drove (e.g. braked by the player) is left alone.
        var a = Create("single-lever.json");
        a.Engage();
        var (_, w) = a.Release();
        Assert.Empty(w);
    }

    [Fact]
    public void RecoveryFailed_ReturnsEmergencyWrites()
    {
        // Item 2: a recovery step may already have moved the EB handle; on failure it goes back to EB.
        var p = Load("stepped-shared.json");
        var a = Create(p);
        a.Engage();
        a.SetTraction(0.5);
        a.EmergencyOn();
        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        var w = a.CompleteEmergencyRelease(false);
        Assert.Equal(EmergencyBrakeState.RecoveryFailed, a.Emergency);
        Assert.Equal(5f, ValueOf(w, MainBrake));
        Assert.Equal(p.Handles["drive_handle"].RunningValue, ValueOf(w, DriveHandle));
        Assert.Empty(a.Compute());
    }

    private VehicleProfile SteppedSharedWaitOnlyRecovery()
    {
        var p = Load("stepped-shared.json");
        return p with { Commands = p.Commands with { EmergencyRecovery = [new WaitStep(10)] } };
    }

    [Fact]
    public void RecoveryEngaged_NoBrakeDemand_EbHandleStillAtEb_Releases()
    {
        // Item 3: engaged without a brake demand, the recovery left main_brake at EB → treat the brake demand as 0.
        var a = Create(SteppedSharedWaitOnlyRecovery());
        a.Engage();
        a.EmergencyOn();
        values[MainBrake] = 5f; // last written value: EB
        values[BrakeCyl] = 2.0f;
        a.BeginEmergencyRelease();
        var w = a.CompleteEmergencyRelease(true);
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);
        Assert.Equal(0f, ValueOf(w, MainBrake)); // stepped: Decrease

        var c = a.Compute();
        Assert.Equal(0f, ValueOf(c, MainBrake)); // keeps decreasing
        values[BrakeCyl] = 0.02f;
        Assert.Equal(1f, ValueOf(a.Compute(), MainBrake)); // released: Hold
    }

    [Fact]
    public void RecoveryEngaged_EbHandleMoved_BrakeZeroReleasesInTheLoop()
    {
        var a = Create(SteppedSharedWaitOnlyRecovery());
        a.Engage();
        a.EmergencyOn();
        values[MainBrake] = 1f; // the recovery moved it off EB: the completion itself writes nothing
        a.BeginEmergencyRelease();
        Assert.Empty(a.CompleteEmergencyRelease(true));
        // All demands are 0 after the release: the control loop releases the stepped brake and keeps traction at 0.
        var c = a.Compute();
        Assert.Equal(1f, ValueOf(c, MainBrake)); // feedback unknown: Hold
        Assert.Equal(0f, ValueOf(c, DriveHandle));
        values[BrakeCyl] = 2.0f;
        Assert.Equal(0f, ValueOf(a.Compute(), MainBrake)); // Decrease
    }

    [Fact]
    public void RecoveryEngaged_RangeEbHandle_NoBrakeDemand_WritesRunning()
    {
        var p = Load("multi-range.json");
        var a = Create(p with { Commands = p.Commands with { EmergencyRecovery = [new WaitStep(10)] } });
        a.Engage();
        a.EmergencyOn();
        values["physics_input_test/main_brake"] = 8f;
        a.BeginEmergencyRelease();
        var w = Assert.Single(a.CompleteEmergencyRelease(true));
        Assert.Equal(new PendingWrite("physics_input_test/main_brake", 0f), w);
    }

    [Fact]
    public void BeginRelease_FromOff_StartsRelease()
    {
        // Item 6: an explicit release from Off still runs (the in-game handle may be at EB after a restart).
        var a = Create("multi-range.json");
        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        Assert.Equal(EmergencyBrakeState.Recovering, a.Emergency);
        var w = a.CompleteEmergencyRelease(true);
        Assert.Equal(0f, ValueOf(w, "physics_input_test/main_brake"));
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);

        var general = Create(ProfileLoader.LoadGeneral());
        Assert.Equal(ControlResult.Unsupported, general.BeginEmergencyRelease());
        Assert.Equal(EmergencyBrakeState.Off, general.Emergency);
    }

    [Fact]
    public void BeginRelease_WhileRecovering_ReturnsOk()
    {
        // Item 11.
        var a = Create("stepped-shared.json");
        a.EmergencyOn();
        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        Assert.Equal(EmergencyBrakeState.Recovering, a.Emergency);
    }

    [Fact]
    public void Release_ThenEngage_DoesNotReapplyOldDemand()
    {
        var a = Create("multi-range.json");
        a.Engage();
        a.SetTraction(0.8);
        a.Release();
        a.Engage();
        Assert.Empty(a.Compute());
    }

    // ---- speed regulator (spec 5.10) ----

    private const string RegMode = "physics_input_reg/driving_mode";
    private const string RegSetpoint = "physics_input_reg/speed_ctrl_rq";
    private const string RegEnable = "physics_input_reg/control_mode";
    private const string RegBrake = "physics_input_reg/main_brake";

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));

    private ControlArbiter CreateTimed(string name) =>
        new(Load(name), t => values.TryGetValue(t, out var v) ? v : null, clock);

    [Fact]
    public void Regulator_SetTarget_RequiresEngage()
    {
        var a = CreateTimed("valid/regulator.json");
        Assert.True(a.HasSpeedRegulator);
        Assert.Equal(ControlResult.NotEngaged, a.SetSpeedTarget(60));
        Assert.Equal(ControlResult.NotEngaged, a.Coast());
        Assert.Null(a.SpeedTargetKmh);
    }

    [Fact]
    public void Regulator_Unsupported_WithoutBlock()
    {
        var a = CreateTimed("valid/client-range.json");
        a.Engage();
        Assert.False(a.HasSpeedRegulator);
        Assert.Null(a.SpeedRegulatorSnapshot());
        Assert.Equal(ControlResult.Unsupported, a.SetSpeedTarget(60));
        Assert.Equal(ControlResult.Unsupported, a.Coast());
    }

    [Fact]
    public void Regulator_SetTraction_Unsupported()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        Assert.Equal(ControlResult.Unsupported, a.SetTraction(0.5));
    }

    [Fact]
    public void Regulator_Compute_WritesThroughController()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        Assert.Equal(ControlResult.Ok, a.SetSpeedTarget(60));
        Assert.Equal(60, a.SpeedTargetKmh);
        var w = a.Compute(0);
        Assert.Contains(new PendingWrite(RegEnable, 1f), w);
        Assert.Contains(new PendingWrite(RegMode, 3f), w);
        Assert.Contains(new PendingWrite(RegSetpoint, 60f), w);
    }

    [Fact]
    public void Regulator_BrakeDemand_LeverStop()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.SetBrake(0.3);
        Assert.Equal(0f, ValueOf(a.Compute(30), RegMode)); // R15: stop while braking, not coast
        a.Coast();
        Assert.Equal(0f, ValueOf(a.Compute(30), RegMode)); // coast requested while braking: still stop
    }

    [Fact]
    public void Regulator_Coast_WritesCoast()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        Assert.Equal(ControlResult.Ok, a.Coast());
        Assert.Equal(1f, ValueOf(a.Compute(30), RegMode));
        Assert.Equal(60, a.SpeedTargetKmh);
        Assert.Equal(new SpeedRegulatorState(60, true, null), a.SpeedRegulatorSnapshot());
    }

    [Fact]
    public void Regulator_EmergencyOn_StopsAndReleasesKey()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.Compute(0);
        var (r, w) = a.EmergencyOn();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Contains(new PendingWrite(RegBrake, 6f), w);
        Assert.Contains(new PendingWrite(RegSetpoint, 0f), w);
        Assert.Contains(new PendingWrite(RegMode, 0f), w);
        Assert.Null(a.SpeedTargetKmh);
    }

    [Fact]
    public void Regulator_DuringEmergency_TargetRejected()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.EmergencyOn();
        Assert.Equal(ControlResult.EmergencyActive, a.SetSpeedTarget(60));
        Assert.Equal(ControlResult.EmergencyActive, a.Coast());
        Assert.Null(a.SpeedTargetKmh);
        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        a.CompleteEmergencyRelease(recovered: true);
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);
        var w = a.Compute(10);
        Assert.DoesNotContain(w, x => x.Topic == RegSetpoint);
        Assert.DoesNotContain(w, x => x.Topic == RegMode);
    }

    [Fact]
    public void Regulator_AfterEmergencyRelease_DoesNotResumeOldTarget()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        Assert.Equal(ControlResult.Ok, a.SetSpeedTarget(60));
        Assert.Contains(new PendingWrite(RegSetpoint, 60f), a.Compute(0));
        Assert.Equal(ControlResult.Ok, a.EmergencyOn().Item1);
        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        a.CompleteEmergencyRelease(recovered: true);
        Assert.Equal(EmergencyBrakeState.Off, a.Emergency);
        var w = a.Compute(10);
        Assert.DoesNotContain(w, x => x.Topic == RegSetpoint);
        Assert.DoesNotContain(w, x => x.Topic == RegMode);
        Assert.Null(a.SpeedTargetKmh);
    }

    // An explicit release is allowed without an EB before it (e.g. after a reconnect).
    [Fact]
    public void Regulator_EmergencyReleaseFromOff_StopsAndDropsTheTarget()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        Assert.Contains(new PendingWrite(RegSetpoint, 60f), a.Compute(0));

        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease());
        var w = a.CompleteEmergencyRelease(recovered: true);

        Assert.Contains(new PendingWrite(RegSetpoint, 0f), w); // the key is still held
        Assert.Contains(new PendingWrite(RegMode, 0f), w);
        Assert.Null(a.SpeedTargetKmh);
        Assert.DoesNotContain(a.Compute(10), x => x.Topic is RegSetpoint or RegMode);
    }

    [Fact]
    public void Regulator_EmergencyReleaseFromOff_Unused_LeavesTheLeverAlone()
    {
        var a = CreateTimed("valid/regulator.json");
        a.BeginEmergencyRelease();
        Assert.DoesNotContain(a.CompleteEmergencyRelease(recovered: true), x => x.Topic is RegSetpoint or RegMode);
    }

    [Fact]
    public void Regulator_RecoveryFailed_WritesStop()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.EmergencyOn();
        a.BeginEmergencyRelease();
        var w = a.CompleteEmergencyRelease(recovered: false);
        Assert.Contains(new PendingWrite(RegBrake, 6f), w);
        Assert.Contains(new PendingWrite(RegMode, 0f), w);
    }

    [Fact]
    public void Regulator_Release_WritesStop()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.Compute(0);
        var (r, w) = a.Release();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Contains(new PendingWrite(RegMode, 0f), w);
        Assert.Contains(new PendingWrite(RegSetpoint, 0f), w);
        Assert.Null(a.SpeedTargetKmh);
    }

    [Fact]
    public void Regulator_ReleaseDuringEmergency_StillReleasesKey()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.Compute(0);
        // EB stops the controller; a second Stop from Release still writes the stop mode.
        a.EmergencyOn();
        var (r, w) = a.Release();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Contains(new PendingWrite(RegMode, 0f), w);
        Assert.DoesNotContain(w, x => x.Topic == RegBrake);
    }

    [Fact]
    public void Regulator_Engage_ClearsTarget()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.Engage();
        Assert.Null(a.SpeedTargetKmh);
    }

    [Fact]
    public void Regulator_NotEngaged_ControllerNotComputed()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.Release();
        Assert.Empty(a.Compute(0));
    }

    [Fact]
    public void Regulator_PressReleasedAfterPressMs()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.Compute(0);
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        Assert.Contains(new PendingWrite(RegSetpoint, 0f), a.Compute(0));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-1)]
    public void Regulator_NonFiniteOrNegative_Throws(double kmh)
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        Assert.Throws<ArgumentOutOfRangeException>(() => a.SetSpeedTarget(kmh));
    }

    // ---- stepped release stall stop (releaseStallMs, default 3000) ----

    private List<float> MainBrakeWrites(ControlArbiter a) =>
        a.Compute().Where(w => w.Topic == MainBrake).Select(w => w.Value).ToList();

    /// <summary>Runs <paramref name="ticks"/> control ticks of <paramref name="stepMs"/> each and collects main_brake writes.</summary>
    private List<float> RunTicks(ControlArbiter a, int ticks, int stepMs = 100, Action<int>? beforeTick = null)
    {
        var all = new List<float>();
        for (var i = 0; i < ticks; i++)
        {
            beforeTick?.Invoke(i);
            all.AddRange(MainBrakeWrites(a));
            clock.Advance(TimeSpan.FromMilliseconds(stepMs));
        }
        return all;
    }

    [Fact]
    public void SteppedRelease_StuckFeedback_HoldsOnceThenSilent()
    {
        var a = CreateTimed("stepped-shared.json");
        a.Engage();
        a.SetBrake(0);
        values[BrakeCyl] = 1.9f; // e.g. CD163 holding brake in automatic mode: never falls below 1.9 bar

        // 0.0 .. 2.9 s: still trying to release.
        Assert.All(RunTicks(a, 30), v => Assert.Equal(0f, v));
        // At 3.0 s: exactly one hold, then silence for a long time.
        var after = RunTicks(a, 200);
        Assert.Equal([1f], after);
    }

    [Fact]
    public void SteppedRelease_FallingFeedback_NoEarlyHold()
    {
        var a = CreateTimed("stepped-shared.json");
        a.Engage();
        a.SetBrake(0);
        // Falls 0.1 bar per second (more than the 0.05 deadband per stall window): keeps releasing well past 3 s.
        var writes = RunTicks(a, 300, 100, i => values[BrakeCyl] = 3.5f - 0.01f * i);
        Assert.All(writes, v => Assert.Equal(0f, v));
        Assert.Equal(300, writes.Count);
    }

    [Fact]
    public void SteppedRelease_SlowFallWithinDeadband_Stalls()
    {
        var a = CreateTimed("stepped-shared.json");
        a.Engage();
        a.SetBrake(0);
        // 0.01 bar per second: less than the deadband within 3 s, so it counts as stalled.
        var writes = RunTicks(a, 60, 100, i => values[BrakeCyl] = 2.0f - 0.001f * i);
        Assert.Equal(1f, writes[^1]);
        Assert.Equal(1, writes.Count(v => v == 1f));
    }

    [Fact]
    public void SteppedRelease_NewDemandAfterStall_Resumes()
    {
        var a = CreateTimed("stepped-shared.json");
        a.Engage();
        a.SetBrake(0);
        values[BrakeCyl] = 1.9f;
        RunTicks(a, 40);
        Assert.Empty(MainBrakeWrites(a));

        a.SetBrake(0.4); // main_brake segment 0-0.5: level 0.8 * 3.8 = 3.04 bar > 1.9
        Assert.Equal([2f], MainBrakeWrites(a)); // Increase

        a.SetBrake(0); // an explicit new demand: releasing is tried again
        Assert.Equal([0f], MainBrakeWrites(a));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal([1f], MainBrakeWrites(a));
        Assert.Empty(MainBrakeWrites(a));
    }

    [Fact]
    public void SteppedAutoRelease_StuckFeedback_HoldsOnceThenEnds()
    {
        var a = CreateTimed("stepped-shared.json");
        a.EmergencyOn();
        a.BeginEmergencyRelease();
        a.CompleteEmergencyRelease(true);
        values[BrakeCyl] = 1.9f;

        Assert.All(RunTicks(a, 30), v => Assert.Equal(0f, v));
        Assert.Equal([1f], RunTicks(a, 1));
        // The auto-release is over: no writes at all, even if the feedback moves again.
        values[BrakeCyl] = 3f;
        for (var i = 0; i < 50; i++)
        {
            Assert.Empty(a.Compute());
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
    }

    [Fact]
    public void SteppedRelease_StallTimeFromProfile()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestProfiles", "stepped-shared.json"))
            .Replace("\"deadband\": 0.05", "\"deadband\": 0.05, \"releaseStallMs\": 1000");
        var a = new ControlArbiter(ProfileLoader.Parse(json, "edited"), t => values.TryGetValue(t, out var v) ? v : null, clock);
        a.Engage();
        a.SetBrake(0);
        values[BrakeCyl] = 1.9f;
        Assert.All(RunTicks(a, 10), v => Assert.Equal(0f, v));
        Assert.Equal([1f], RunTicks(a, 50));
    }

    [Fact]
    public void SteppedFullBrake_KeepsIncrease_NoRegulationNoStall()
    {
        var a = CreateTimed("stepped-shared.json");
        a.Engage();
        a.SetBrake(0.5); // main_brake segment 0-0.5 at level 1
        values[BrakeCyl] = 4.5f; // above feedbackMax 3.8
        var writes = RunTicks(a, 100, 200);
        Assert.Equal(100, writes.Count);
        Assert.All(writes, v => Assert.Equal(2f, v)); // increase, never hold or decrease
    }

    // ---- R15: regulator lever held at stop while the brake is busy (demand > 0 or a stepped brake still releasing) ----

    private const string RegBrakeCyl = "physics_output_reg/brakecyl_pressure";

    [Fact]
    public void Regulator_AfterEbRelease_LeverStopUntilBrakeReleased_ThenStart()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.EmergencyOn();
        a.BeginEmergencyRelease();
        values[RegBrakeCyl] = 3f;
        a.CompleteEmergencyRelease(true); // engaged: brake demand 0, the stepped valve releases
        Assert.Equal(ControlResult.Ok, a.SetSpeedTarget(60));

        var fb = 3f;
        var sawRelease = false;
        for (var i = 0; i < 40; i++)
        {
            values[RegBrakeCyl] = fb;
            var w = a.Compute(0);
            var brake = ValueOf(w, RegBrake);
            var lever = ValueOf(w, RegMode);
            if (brake == 3f)
            {
                sawRelease = true;
                Assert.Equal(0f, lever); // still releasing: stop, never start or run
            }
            else
            {
                Assert.Equal(4f, brake); // released: hold
                Assert.Equal(3f, lever); // then start (speed 0 < 5)
                Assert.True(sawRelease);
                Assert.Equal(3f, ValueOf(a.Compute(0), RegMode));
                Assert.Equal(2f, ValueOf(a.Compute(20), RegMode)); // run above startUntilKmh
                return;
            }
            fb = Math.Max(0f, fb - 0.2f);
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
        Assert.Fail("the brake never finished releasing");
    }

    [Fact]
    public void Regulator_HoldingBrakeStall_EndsStop_NoDeadlock()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.SetBrake(0.5);
        values[RegBrakeCyl] = 1.9f;
        a.Compute(0);
        a.SetBrake(0);
        values[RegBrakeCyl] = 1.9f; // automatic mode at standstill keeps a ~1.9 bar holding brake

        for (var i = 0; i < 30; i++) // 0 .. 2.9 s: releasing, lever stop
        {
            var w = a.Compute(0);
            Assert.Equal(3f, ValueOf(w, RegBrake));
            Assert.Equal(0f, ValueOf(w, RegMode));
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
        var stall = a.Compute(0);
        Assert.Equal(4f, ValueOf(stall, RegBrake)); // stall stop: hold once
        Assert.Equal(3f, ValueOf(stall, RegMode)); // and the lever may go to start
        var after = a.Compute(0);
        Assert.DoesNotContain(after, x => x.Topic == RegBrake);
        Assert.Equal(3f, ValueOf(after, RegMode));
    }

    [Fact]
    public void Regulator_EngageDuringAutoRelease_ReleaseContinues_LeverStop()
    {
        var a = CreateTimed("valid/regulator.json");
        a.EmergencyOn();
        a.BeginEmergencyRelease();
        a.CompleteEmergencyRelease(true); // not engaged: auto-release
        values[RegBrakeCyl] = 3f;
        Assert.Equal(3f, ValueOf(a.Compute(0), RegBrake));

        a.Engage();
        Assert.Equal(ControlResult.Ok, a.SetSpeedTarget(60));
        var w = a.Compute(0);
        Assert.Equal(3f, ValueOf(w, RegBrake)); // the release goes on after Engage
        Assert.Equal(0f, ValueOf(w, RegMode));

        values[RegBrakeCyl] = 0f;
        w = a.Compute(0);
        Assert.Equal(4f, ValueOf(w, RegBrake));
        Assert.Equal(3f, ValueOf(w, RegMode));
        w = a.Compute(0);
        Assert.DoesNotContain(w, x => x.Topic == RegBrake); // auto-release over, no brake demand: no brake writes
        Assert.Equal(3f, ValueOf(w, RegMode));
    }

    [Fact]
    public void Regulator_CoastAfterBrakeReleased_Coasts()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.SetBrake(0.3);
        a.Coast();
        values[RegBrakeCyl] = 1f;
        Assert.Equal(0f, ValueOf(a.Compute(40), RegMode));
        a.SetBrake(0);
        values[RegBrakeCyl] = 0f;
        var w = a.Compute(40);
        Assert.Equal(4f, ValueOf(w, RegBrake));
        Assert.Equal(1f, ValueOf(w, RegMode));
    }

    [Fact]
    public void Regulator_EmergencyOn_StillStopsImmediately()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.SetBrake(0);
        values[RegBrakeCyl] = 3f;
        a.Compute(0); // releasing
        var (r, w) = a.EmergencyOn();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Contains(new PendingWrite(RegBrake, 6f), w);
        Assert.Contains(new PendingWrite(RegMode, 0f), w);
        Assert.Empty(a.Compute(0)); // latched: nothing else
    }

    // ---- R15 liveness (fix 3b) ----

    /// <summary>Ticks every 100 ms until the lever is Start (3); returns the elapsed ms, or -1 if it never got there.</summary>
    private int MsUntilStart(ControlArbiter a, int maxTicks, Action<int>? beforeTick = null)
    {
        for (var i = 0; i < maxTicks; i++)
        {
            beforeTick?.Invoke(i);
            if (ValueOf(a.Compute(0), RegMode) == 3f) return i * 100;
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
        return -1;
    }

    [Fact]
    public void Regulator_ReEngageWhileReleasing_StuckFeedback_StartsAfterStall()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetBrake(0);
        values[RegBrakeCyl] = 1.9f;
        Assert.Equal(3f, ValueOf(a.Compute(0), RegBrake)); // releasing
        clock.Advance(TimeSpan.FromMilliseconds(100));

        a.Engage(); // again, while engaged: demands cleared, the release must still be tracked
        Assert.Equal(ControlResult.Ok, a.SetSpeedTarget(60));
        var ms = MsUntilStart(a, 100);
        Assert.InRange(ms, 2500, 3100); // ends by the stall stop, not stuck at stop
    }

    [Fact]
    public void Regulator_ReEngageWhileReleasing_FallingFeedback_StartsAtDeadband()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetBrake(0);
        values[RegBrakeCyl] = 2f;
        Assert.Equal(3f, ValueOf(a.Compute(0), RegBrake));

        a.Engage();
        a.SetSpeedTarget(60);
        var fb = 2f;
        var ms = MsUntilStart(a, 100, _ => { values[RegBrakeCyl] = fb; fb = Math.Max(0f, fb - 0.5f); });
        Assert.InRange(ms, 0, 500); // 2.0, 1.5, 1.0, 0.5, 0.0: released at the 5th tick
    }

    [Fact]
    public void Regulator_SetBrakeZeroResentEveryFrame_StillStalls_ThenStart()
    {
        var a = CreateTimed("valid/regulator.json");
        a.Engage();
        a.SetSpeedTarget(60);
        a.SetBrake(0);
        values[RegBrakeCyl] = 1.9f; // CD163 automatic-mode holding brake
        var ms = MsUntilStart(a, 100, _ => a.SetBrake(0)); // a caller re-sending the same demand every frame
        Assert.InRange(ms, 2900, 3100);
    }

    [Fact]
    public void Stepped_SetTractionResentEveryFrame_NoEarlyReset_Stalls()
    {
        var a = CreateTimed("stepped-traction.json");
        var p = Load("stepped-traction.json");
        var seg = p.Commands.Traction[0];
        var m = (SteppedMapping)seg.Mapping;
        var topic = p.Handles[seg.Handle].Topic;
        var fbTopic = m.Feedback[0].Topic;
        a.Engage();
        a.SetTraction(0);
        values[fbTopic] = (float)(m.FeedbackMax / 2);
        var writes = new List<float>();
        for (var i = 0; i < 60; i++)
        {
            a.SetTraction(0);
            writes.AddRange(a.Compute().Where(w => w.Topic == topic).Select(w => w.Value));
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
        Assert.Equal(m.Hold, writes[^1]);
        Assert.Equal(1, writes.Count(v => v == m.Hold)); // stalled once, then silent
        Assert.Equal(30, writes.Count(v => v == m.Decrease));
    }

    [Fact]
    public void SetBrake_ChangedValue_StillResetsStall()
    {
        var a = CreateTimed("stepped-shared.json");
        a.Engage();
        a.SetBrake(0);
        values[BrakeCyl] = 1.9f;
        RunTicks(a, 40); // stalled
        Assert.Empty(MainBrakeWrites(a));
        a.SetBrake(0.1);
        a.SetBrake(0);
        Assert.Equal([0f], MainBrakeWrites(a)); // a changed demand: releasing is tried again
    }

    // ---- Impuls traction interlock and parking brake (fix 4) ----

    private const string ImpulsDrive = "physics_input_impuls/drive_handle";
    private const string ImpulsBrakeCyl = "physics_output_impuls/brakecyl_pressure";
    private const string ImpulsSpring = "physics_output_impuls/spring_brake_active";

    private static VehicleProfile BundledImpuls() =>
        new ProfileResolver(ProfileLoader.LoadGeneral(), ProfileLoader.LoadVehicles(null)).ResolveByDesignation("36wed").Effective;

    /// <summary>The Impuls without its grace period after the unlock, to test the general rules of the sequence.</summary>
    private ControlArbiter CreateImpuls()
    {
        var p = BundledImpuls();
        p = p with { Commands = p.Commands with { TractionInterlock = p.Commands.TractionInterlock! with { ReapplyGraceMs = 0 } } };
        return new(p, t => values.TryGetValue(t, out var v) ? v : null, clock);
    }

    private void Ms(int ms) => clock.Advance(TimeSpan.FromMilliseconds(ms));

    [Fact]
    public void Interlock_UnknownFeedback_DoesNotBlock()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void Interlock_BrakeDemandUnchanged()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        a.SetBrake(0.5);
        values[ImpulsBrakeCyl] = 2.0f;
        Assert.Equal(-0.5f, ValueOf(a.Compute(), ImpulsDrive), 4); // brake wins and is never held back
        var (_, eb) = a.EmergencyOn();
        Assert.Contains(new PendingWrite(ImpulsDrive, -1.001f), eb);
    }

    [Fact]
    public void ParkingBrake_On_TractionRejected_NoDemandStored()
    {
        var a = CreateImpuls();
        a.Engage();
        values[ImpulsSpring] = 1f;
        Assert.Equal(ControlResult.ParkingBrakeApplied, a.SetTraction(0.5));
        Assert.Empty(a.Compute());
        values[ImpulsSpring] = 0f; // released later: the rejected demand must not come back
        Assert.Empty(a.Compute());
        Assert.Equal(ControlResult.Ok, a.SetTraction(0.5));
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void ParkingBrake_Unknown_DoesNotBlock()
    {
        var a = CreateImpuls();
        a.Engage();
        Assert.Equal(ControlResult.Ok, a.SetTraction(0.5));
    }

    [Fact]
    public void ParkingBrake_SpeedTargetRejected()
    {
        var p = Load("valid/regulator.json");
        var readings = new Dictionary<string, ReadingMap>(p.Readings)
        {
            [ReadingKeys.ParkingBrakeActive] = new ReadingMap("physics_output_reg/spring_brake_active"),
        };
        var a = new ControlArbiter(p with { Readings = readings }, t => values.TryGetValue(t, out var v) ? v : null, clock);
        a.Engage();
        values["physics_output_reg/spring_brake_active"] = 1f;
        Assert.Equal(ControlResult.ParkingBrakeApplied, a.SetSpeedTarget(60));
        Assert.Null(a.SpeedTargetKmh);
        values["physics_output_reg/spring_brake_active"] = 0f;
        Assert.Equal(ControlResult.Ok, a.SetSpeedTarget(60));
        Assert.Equal(60, a.SpeedTargetKmh);
    }

    // ---- fix 4b: power-reducing commands never refused; interlock edge cases ----

    private ControlArbiter CreateRegulatorWithParkingBrake()
    {
        var p = Load("valid/regulator.json");
        var readings = new Dictionary<string, ReadingMap>(p.Readings)
        {
            [ReadingKeys.ParkingBrakeActive] = new ReadingMap("physics_output_reg/spring_brake_active"),
        };
        return new ControlArbiter(p with { Readings = readings }, t => values.TryGetValue(t, out var v) ? v : null, clock);
    }

    [Fact]
    public void ParkingBrake_TractionZero_Accepted_ReplacesDemand()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
        values[ImpulsSpring] = 1f;
        Assert.Equal(ControlResult.ParkingBrakeApplied, a.SetTraction(0.3));
        Assert.Equal(ControlResult.Ok, a.SetTraction(0));
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Assert.Equal(ControlResult.Ok, a.SetTraction(-1)); // clamps to 0: still power-reducing
    }

    [Fact]
    public void ParkingBrake_SpeedTargetStop_Accepted()
    {
        var a = CreateRegulatorWithParkingBrake();
        a.Engage();
        Assert.Equal(ControlResult.Ok, a.SetSpeedTarget(60));
        values["physics_output_reg/spring_brake_active"] = 1f;
        Assert.Equal(ControlResult.ParkingBrakeApplied, a.SetSpeedTarget(10));
        Assert.Equal(60, a.SpeedTargetKmh);
        Assert.Equal(ControlResult.Ok, a.SetSpeedTarget(5)); // rounds down to the stop value
        Assert.Equal(0, a.SpeedTargetKmh);
        Assert.Equal(0f, ValueOf(a.Compute(30), RegMode));
        Assert.Equal(ControlResult.Ok, a.Coast()); // coasting never refused
    }

    [Fact]
    public void Interlock_NaNFeedback_TreatedAsUnknown()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = float.NaN;
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    // ---- fix 4c: Impuls interlock sequence (traction 0% to release, neutral to unlock, then the demand) ----

    [Fact]
    public void Interlock_FullSequence()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2.0f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));   // Releasing: traction 0% releases the brakes
        Ms(1000);
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = 0.05f;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));       // Unlocking: neutral clears the lock
        Ms(499);
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(1);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);  // Done: the demand
        Ms(1000);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    // Measured on the 36WEd and the EN98A, 2026-12-28. Leaving neutral while the air brake still has pressure locks
    // traction until the handle is back at neutral, but at standstill neutral applies the holding brake (2.3 bar) again
    // within half a second. The holding brake does not lock traction and releases under power.
    [Theory]
    [InlineData(0.0)] // holding brake only
    [InlineData(0.9)] // 14 s after an emergency brake: the locked departure of the EN98A
    [InlineData(3.7)]
    public void Interlock_BundledImpuls_DepartsFromStandstill(double airBrake)
    {
        var a = new ControlArbiter(BundledImpuls(), t => values.TryGetValue(t, out var v) ? v : null, clock);
        double air = airBrake, holding = 2.3;
        var locked = false;
        values[ImpulsDrive] = 0f;
        values[ImpulsBrakeCyl] = (float)Math.Max(air, holding);
        a.Engage();
        a.SetTraction(0.5);
        for (var i = 0; i < 400; i++)
        {
            var before = values[ImpulsDrive]!.Value;
            var written = ValueOf(a.Compute(), ImpulsDrive);
            if (before == 0f && written > 0f && air > 0.2) locked = true;
            if (written == 0f) locked = false;
            values[ImpulsDrive] = written;
            air = Math.Max(0, air - 0.02);
            holding = written == 0f ? Math.Min(2.3, holding + 0.5) : Math.Max(0, holding - 0.12);
            values[ImpulsBrakeCyl] = (float)Math.Max(air, holding);
            Ms(100);
        }
        Assert.Equal(0.5f, values[ImpulsDrive]!.Value, 4);
        Assert.Equal(0f, values[ImpulsBrakeCyl]);
        Assert.False(locked, "traction is locked");
    }

    // Brakes that stay applied after the departure (a driver on the brake valve) do start the sequence again.
    [Fact]
    public void Interlock_BundledImpuls_BrakesStillAppliedAfterTheGrace_Restarts()
    {
        var a = new ControlArbiter(BundledImpuls(), t => values.TryGetValue(t, out var v) ? v : null, clock);
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2.3f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = 0.05f;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = 2.3f; // neutral applied the holding brake
        Ms(500);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
        Ms(4400);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
        Ms(100);
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
    }

    [Fact]
    public void Interlock_ThresholdIsReleased()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 0.3f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = 0.1f; // exactly at the threshold counts as released
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
    }

    // The game ignored the sequence (its AI driver was on): nothing was released or unlocked, so it starts over.
    [Fact]
    public void Interlock_InputsReturned_StartsOver()
    {
        var a = new ControlArbiter(BundledImpuls(), t => values.TryGetValue(t, out var v) ? v : null, clock);
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 0f;
        a.Compute();
        Ms(500);
        values[ImpulsBrakeCyl] = 2.0f; // within the grace time: taken for the holding brake
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);

        a.InputsReturned();

        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
    }

    [Fact]
    public void Interlock_AlreadyReleased_HandleAtNeutral_DemandDirectly()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsDrive] = 0f; // the store knows the handle is at neutral: no lock to clear
        values[ImpulsBrakeCyl] = 0f;
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void Interlock_DemandChange_InEachPhase()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        a.SetTraction(0.8); // Releasing: keeps releasing
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = 0f;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(200);
        a.SetTraction(0.6); // Unlocking: the hold is not restarted
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(300);
        Assert.Equal(0.6f, ValueOf(a.Compute(), ImpulsDrive), 4);
        a.SetTraction(0.9); // Done: the new demand directly
        Assert.Equal(0.9f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void Interlock_DemandToZero_RunningThenSequenceAgain()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        a.SetTraction(0);
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive)); // neutral: keeps the brakes applied at standstill
        a.SetTraction(0.5);
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
    }

    [Fact]
    public void Interlock_FeedbackRisesAgain_Restarts()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsDrive] = 0f;
        values[ImpulsBrakeCyl] = 0f;
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
        values[ImpulsBrakeCyl] = 1.5f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = 0f;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(500);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void Interlock_FeedbackRisesDuringUnlock_Restarts()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        a.Compute();
        values[ImpulsBrakeCyl] = 0f;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = 0.5f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(600);
        values[ImpulsBrakeCyl] = 0f;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive)); // a fresh unlock hold
        Ms(499);
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
    }

    [Fact]
    public void Interlock_BrakeDemandWins_ThenSequenceRestarts()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        a.SetBrake(0.5);
        Assert.Equal(-0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
        values[ImpulsBrakeCyl] = 0f;
        Assert.Equal(-0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
        a.SetBrake(0);
        values[ImpulsBrakeCyl] = 1f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
    }

    [Fact]
    public void Interlock_EbDuringSequence_EbValue_ThenDemandsZero()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        var (_, eb) = a.EmergencyOn();
        Assert.Contains(new PendingWrite(ImpulsDrive, -1.001f), eb);
        Assert.Empty(a.Compute()); // the sequence writes nothing while EB is not Off
        a.BeginEmergencyRelease();
        Assert.Empty(a.Compute());
        a.CompleteEmergencyRelease(true);
        values[ImpulsBrakeCyl] = 3f;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive)); // demands zeroed: neutral
        a.SetTraction(0.5);
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = 0.05f;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(500);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void Interlock_ReleaseDuringSequence_WritesNeutral_ThenNothing()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        var (r, writes) = a.Release();
        Assert.Equal(ControlResult.Ok, r);
        Assert.Contains(new PendingWrite(ImpulsDrive, 0f), writes);
        values[ImpulsBrakeCyl] = 0f;
        Assert.Empty(a.Compute());
        values[ImpulsDrive] = 0f; // the store records the neutral written by Release
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4); // released already: no stale unlock phase
    }

    [Fact]
    public void Interlock_TractionOnlyHandle()
    {
        var p = Load("multi-range.json");
        p = p with { Commands = p.Commands with { TractionInterlock = new TractionInterlockDef("physics_output_test/bc", 0.1, 0.001f, 0f, 500) } };
        var a = new ControlArbiter(p, t => values.TryGetValue(t, out var v) ? v : null, clock);
        a.Engage();
        a.SetTraction(0.5);
        values["physics_output_test/bc"] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), "physics_input_test/traction"));
        values["physics_output_test/bc"] = 0f;
        Assert.Equal(0f, ValueOf(a.Compute(), "physics_input_test/traction"));
        Ms(500);
        Assert.Equal(0.5f, ValueOf(a.Compute(), "physics_input_test/traction"), 4);
    }

    // ---- fix 4d: the handle's real position decides whether a lock may be latched ----

    [Fact]
    public void Interlock_EngageMidReleasing_UnlocksBeforeDemand()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsDrive] = 0.001f; // written, so in the store
        a.Engage();                   // phase Idle, the handle still at 0.001
        values[ImpulsBrakeCyl] = 0f;
        a.SetTraction(0.5);
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(499);
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(1);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void Interlock_FreshArbiter_HandleAtReleaseValue_UnlocksFirst()
    {
        values[ImpulsDrive] = 0.001f;
        values[ImpulsBrakeCyl] = 0f;
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(500);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void Interlock_HandleUnknown_BrakesReleased_UnlocksFirst()
    {
        values[ImpulsBrakeCyl] = 0f;
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(500);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    [Fact]
    public void Interlock_ExplicitEbReleaseFromOff_ResetsSequence()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        Assert.Equal(ControlResult.Ok, a.BeginEmergencyRelease()); // from Off (handle may still be at EB in game)
        a.CompleteEmergencyRelease(true);
        values[ImpulsDrive] = 0f; // the recovery set the handle to neutral
        values[ImpulsBrakeCyl] = 0f;
        a.SetTraction(0.5);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4); // no stale Releasing -> Unlocking
    }

    [Fact]
    public void Interlock_NaNFeedbackMidReleasing_Unlocks()
    {
        var a = CreateImpuls();
        a.Engage();
        a.SetTraction(0.5);
        values[ImpulsBrakeCyl] = 2f;
        Assert.Equal(0.001f, ValueOf(a.Compute(), ImpulsDrive));
        values[ImpulsBrakeCyl] = float.NaN;
        Assert.Equal(0f, ValueOf(a.Compute(), ImpulsDrive));
        Ms(500);
        Assert.Equal(0.5f, ValueOf(a.Compute(), ImpulsDrive), 4);
    }

    // ---- stepped handles with a running position ("released") ----

    [Fact]
    public void Released_BrakeZero_WritesRunningPositionUntilNextDemand()
    {
        var a = Create("stepped-released.json");
        values[BrakeCyl] = 2f;
        a.Engage();
        a.SetBrake(0.2);
        Assert.Equal(2f, ValueOf(a.Compute(), MainBrake)); // decrease
        a.SetBrake(0);
        Assert.Equal(1f, ValueOf(a.Compute(), MainBrake));
        values[BrakeCyl] = 0f;
        Assert.Equal(1f, ValueOf(a.Compute(), MainBrake)); // stays at running, never laps at hold
    }

    [Fact]
    public void Released_Release_KeepsAnAppliedBrakeAtHold()
    {
        var a = Create("stepped-released.json");
        values[BrakeCyl] = 2f;
        a.Engage();
        a.SetBrake(0.5);
        Assert.Equal(3f, ValueOf(a.Release().Item2, MainBrake));
        a.Engage();
        a.SetBrake(0);
        Assert.Equal(1f, ValueOf(a.Release().Item2, MainBrake));
        a.Engage(); // no brake demand of ours: do not drop a brake the driver applied
        Assert.Equal(3f, ValueOf(a.Release().Item2, MainBrake));
    }

    [Fact]
    public void Released_AutoReleaseAfterEmergency_WritesRunningPositionOnce()
    {
        var a = Create("stepped-released.json");
        values[BrakeCyl] = 3f;
        a.EmergencyOn();
        a.BeginEmergencyRelease();
        a.CompleteEmergencyRelease(true);
        Assert.Equal(1f, ValueOf(a.Compute(), MainBrake));
        Assert.Empty(a.Compute());
    }

    [Fact]
    public void Released_TractionZeroOrBraking_WritesNeutral()
    {
        var a = Create("stepped-released.json");
        values["physics_output_test/tractive_force"] = 100f;
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(6f, ValueOf(a.Compute(), DriveHandle)); // increase
        a.SetTraction(0);
        Assert.Equal(3f, ValueOf(a.Compute(), DriveHandle));
        a.SetTraction(0.5);
        a.SetBrake(0.5);
        Assert.Equal(3f, ValueOf(a.Compute(), DriveHandle)); // braking cuts traction at once
        Assert.Equal(3f, ValueOf(a.EmergencyOn().Item2, DriveHandle));
    }

    // The game never repeats a value that has not changed, so after connecting mid-session the feedback of a standing
    // train stays unknown until the handle moves it (measured on the E186, 2026-12-28: motor power 0 was never pushed).
    [Theory]
    [InlineData(null)]
    [InlineData(float.NaN)]
    public void UnknownFeedback_IncreasesForLimitedTimeThenHolds(float? feedback)
    {
        var a = CreateTimed("stepped-released.json");
        values["physics_output_test/tractive_force"] = feedback;
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(6f, ValueOf(a.Compute(), DriveHandle)); // increase, to make the game push a value
        clock.Advance(TimeSpan.FromMilliseconds(1900));
        a.SetTraction(0.6); // a changed demand does not restart the time
        Assert.Equal(6f, ValueOf(a.Compute(), DriveHandle));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(5f, ValueOf(a.Compute(), DriveHandle)); // no feedback after 2 s: hold, never run away
        clock.Advance(TimeSpan.FromSeconds(60));
        a.SetTraction(0.7);
        Assert.Equal(5f, ValueOf(a.Compute(), DriveHandle));
    }

    [Fact]
    public void UnknownFeedback_BecomesKnown_RegulatesAndRearms()
    {
        var a = CreateTimed("stepped-released.json");
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(6f, ValueOf(a.Compute(), DriveHandle));
        values["physics_output_test/tractive_force"] = 150f;
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(5f, ValueOf(a.Compute(), DriveHandle)); // at the target
        values["physics_output_test/tractive_force"] = 200f;
        Assert.Equal(4f, ValueOf(a.Compute(), DriveHandle));
        values.Remove("physics_output_test/tractive_force");
        Assert.Equal(6f, ValueOf(a.Compute(), DriveHandle)); // unknown again: a new limited attempt
    }

    [Fact]
    public void UnknownFeedback_BrakeIncreasesToo_ZeroDemandDoesNot()
    {
        var a = CreateTimed("stepped-released.json");
        a.Engage();
        a.SetBrake(0.3);
        Assert.Equal(4f, ValueOf(a.Compute(), MainBrake));
        a.SetBrake(0);
        Assert.Equal(1f, ValueOf(a.Compute(), MainBrake));
    }

    [Fact]
    public void UnknownFeedback_WithoutTheOption_Holds()
    {
        var a = CreateTimed("stepped-shared.json");
        a.Engage();
        a.SetBrake(0.25); // half of the stepped segment
        Assert.Equal(1f, ValueOf(a.Compute(), MainBrake));
    }

    // CD163, 2026-12-28: connected with the brake applied and steady; "brake 0" held the brake for ever.
    [Fact]
    public void UnknownFeedback_ZeroDemandWithoutRunningPosition_ReleasesForLimitedTime()
    {
        var a = CreateSharedWithUnknownFeedbackMs();
        a.Engage();
        a.SetBrake(0);
        Assert.Equal(0f, ValueOf(a.Compute(), MainBrake)); // decrease
        clock.Advance(TimeSpan.FromMilliseconds(1900));
        Assert.Equal(0f, ValueOf(a.Compute(), MainBrake));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(1f, ValueOf(a.Compute(), MainBrake)); // no push: the pressure is not changing
    }

    [Fact]
    public void UnknownFeedback_ZeroDemand_BecomesKnown_ReleasesFully()
    {
        var a = CreateSharedWithUnknownFeedbackMs();
        a.Engage();
        a.SetBrake(0);
        a.Compute();
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        values[BrakeCyl] = 2f;
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(0f, ValueOf(a.Compute(), MainBrake));
            clock.Advance(TimeSpan.FromMilliseconds(500));
            values[BrakeCyl] = 2f - 0.09f * i;
        }
        values[BrakeCyl] = 0f;
        Assert.Equal(1f, ValueOf(a.Compute(), MainBrake));
    }

    [Fact]
    public void Bundled_SteppedHandles_HandleUnknownFeedback()
    {
        foreach (var v in ProfileLoader.LoadVehicles(null))
        {
            foreach (var m in v.Commands.Traction.Concat(v.Commands.Brake).Select(s => s.Mapping).OfType<SteppedMapping>())
                Assert.True(m.UnknownFeedbackMs > 0, $"{v.Id}: a stepped handle would never move after a mid-session connect");
        }
    }

    private ControlArbiter CreateSharedWithUnknownFeedbackMs()
    {
        var p = Load("stepped-shared.json");
        var brake = p.Commands.Brake.Select(s => s.Mapping is SteppedMapping m ? s with { Mapping = m with { UnknownFeedbackMs = 2000 } } : s).ToList();
        return new(p with { Commands = p.Commands with { Brake = brake } }, t => values.TryGetValue(t, out var v) ? v : null, clock);
    }

    private const string TraxxBrakeCyl = "physics_output_traxx_e186/brake_cylinder1_pressure";
    private const string TraxxHandle = "physics_input_general/drive_handle";

    // Measured 2026-12-28: power demanded while the cylinder holds more than about 0.2 bar stays locked until the handle
    // has been back in neutral (3); releasing the brakes alone does not bring the power back.
    [Fact]
    public void BundledTraxx_SteppedTraction_WaitsInNeutralForTheBrakes()
    {
        var a = CreateBundled("E186-134");
        a.Engage();
        values[TraxxBrakeCyl] = 1.5f;
        a.SetTraction(0.2);
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(3f, ValueOf(a.Compute(), TraxxHandle));
            Ms(100);
        }
        values[TraxxBrakeCyl] = 0.05f;
        Assert.Equal(6f, ValueOf(a.Compute(), TraxxHandle)); // more power
        Ms(1900);
        Assert.Equal(6f, ValueOf(a.Compute(), TraxxHandle)); // the time for unknown power starts after the wait
        Ms(200);
        Assert.Equal(5f, ValueOf(a.Compute(), TraxxHandle));
    }

    private const string TraxxPower = "physics_output_traxx_e186/motor1_actual_power_pct";

    // Measured 2026-12-28 (BR285-121, EU43-002): after braking at speed the motors go on braking for up to 17 s with an
    // empty cylinder, and the vehicle holds its brakes for about 8 s more. Power demanded before that has ended stays off
    // until the handle has been back in neutral (3).
    [Fact]
    public void BundledTraxx_WaitsInNeutralUntilTheElectricBrakeIsReleased()
    {
        var a = CreateBundled("E186-134");
        a.Engage();
        values[TraxxBrakeCyl] = 0f;
        values[TraxxHandle] = 3f;
        a.SetTraction(0.3);
        for (var power = -0.21f; power < -0.002f; power += 0.0104f)
        {
            values[TraxxPower] = power;
            Assert.Equal(3f, ValueOf(a.Compute(), TraxxHandle));
            Ms(1000);
        }
        values[TraxxPower] = 0f;
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(3f, ValueOf(a.Compute(), TraxxHandle));
            Ms(1000);
        }
        Assert.Equal(6f, ValueOf(a.Compute(), TraxxHandle));
        values[TraxxPower] = 0.15f;
        Assert.Equal(6f, ValueOf(a.Compute(), TraxxHandle));
    }

    [Fact]
    public void BundledTraxx_ElectricBrakeReleasedWhileCoasting_PowerAtOnce()
    {
        var a = CreateBundled("E186-134");
        a.Engage();
        values[TraxxBrakeCyl] = 0f;
        values[TraxxHandle] = 3f;
        values[TraxxPower] = -0.1f;
        a.Compute();
        values[TraxxPower] = 0f;
        for (var i = 0; i < 10; i++)
        {
            Ms(1000);
            a.Compute();
        }
        a.SetTraction(0.3); // the wait counts from the end of the braking, not from the demand
        Assert.Equal(6f, ValueOf(a.Compute(), TraxxHandle));
    }

    [Fact]
    public void BundledTraxx_MotorsBrakeUnderPower_GoesBackToNeutralFirst()
    {
        var a = CreateBundled("E186-134");
        a.Engage();
        values[TraxxBrakeCyl] = 0f;
        values[TraxxHandle] = 5f;
        values[TraxxPower] = 0.3f;
        a.SetTraction(0.3);
        Assert.Equal(5f, ValueOf(a.Compute(), TraxxHandle));
        values[TraxxPower] = -0.1f; // the train protection brakes
        Assert.Equal(3f, ValueOf(a.Compute(), TraxxHandle));
        values[TraxxPower] = 0f;
        Ms(5000);
        Assert.Equal(3f, ValueOf(a.Compute(), TraxxHandle));
        Ms(5000);
        Assert.Equal(6f, ValueOf(a.Compute(), TraxxHandle));
    }

    // Measured 2026-12-28 (ET25-002): the same lock, but it ends together with the electric brake: 0.4 s at 0 were enough.
    [Fact]
    public void BundledDragon2_WaitsAtZeroUntilTheElectricBrakeIsReleased()
    {
        const string handle = "physics_input_general/drive_handle";
        const string power = "physics_output_e6act/motor1_actual_power_pct";
        var a = CreateBundled("ET25-002");
        a.Engage();
        values["physics_output_e6act/brake_cylinder1_pressure"] = 0f;
        values[handle] = 0f;
        a.SetTraction(0.3);
        for (var p = -0.25f; p < -0.002f; p += 0.003f)
        {
            values[power] = p;
            Assert.Equal(0f, ValueOf(a.Compute(), handle));
            Ms(100);
        }
        values[power] = 0f; // the second counts from the last sign of braking, 0.1 s ago
        Assert.Equal(0f, ValueOf(a.Compute(), handle));
        Ms(800);
        Assert.Equal(0f, ValueOf(a.Compute(), handle));
        Ms(100);
        Assert.Equal(0.3f, ValueOf(a.Compute(), handle));
        values[power] = 0.3f;
        Assert.Equal(0.3f, ValueOf(a.Compute(), handle));
    }

    [Fact]
    public void BundledTraxx_ConnectedWithSteadyBrakes_RecoversOnceThePressureIsKnown()
    {
        var a = CreateBundled("E186-134");
        a.Engage();
        a.SetTraction(0.2);
        Assert.Equal(6f, ValueOf(a.Compute(), TraxxHandle)); // nothing known yet: never blocks
        Ms(3000);
        Assert.Equal(5f, ValueOf(a.Compute(), TraxxHandle));
        a.SetBrake(0);
        a.Compute();
        values[TraxxBrakeCyl] = 1.4f; // pushed once the brakes begin to release
        Assert.Equal(3f, ValueOf(a.Compute(), TraxxHandle));
        Ms(5000);
        values[TraxxBrakeCyl] = 0f;
        Assert.Equal(6f, ValueOf(a.Compute(), TraxxHandle));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(null)]
    public void BundledEu07_PassesTheFirstNotchBeforeTheDemand(float? cylinder)
    {
        const string handle = "physics_input_general/drive_handle";
        values[handle] = 0f; // from the catalog
        if (cylinder is { } c) values["physics_output_eu07/brake_cylinder1_pressure"] = c;
        var a = CreateBundled("EU07-096");
        a.Engage();
        a.SetTraction(0.3);
        // A jump from 0 past notch 1 leaves the line contactors open: no power until the handle has been at 0 again.
        Assert.Equal(1f, ValueOf(a.Compute(), handle));
        values[handle] = 1f;
        Ms(900);
        Assert.Equal(1f, ValueOf(a.Compute(), handle));
        Ms(200);
        Assert.Equal(13f, ValueOf(a.Compute(), handle));
        values[handle] = 13f;
        a.SetTraction(0.6); // already under power: straight to the new notch
        Assert.Equal(26f, ValueOf(a.Compute(), handle));
    }

    [Fact]
    public void BundledEu07_AfterBraking_WaitsForTheBrakesAndPassesTheFirstNotch()
    {
        const string handle = "physics_input_general/drive_handle";
        const string cylinder = "physics_output_eu07/brake_cylinder1_pressure";
        values[handle] = 0f;
        values[cylinder] = 2f;
        var a = CreateBundled("EU07-096");
        a.Engage();
        a.SetTraction(0.3);
        a.SetBrake(0);
        Assert.Equal(0f, ValueOf(a.Compute(), handle));
        Ms(5000);
        Assert.Equal(0f, ValueOf(a.Compute(), handle));
        values[cylinder] = 0.1f;
        Assert.Equal(1f, ValueOf(a.Compute(), handle));
        Ms(1100);
        Assert.Equal(13f, ValueOf(a.Compute(), handle));
    }

    [Fact]
    public void BundledElf_CountsTheElectricBrakeAsBraking()
    {
        const string handle = "physics_input_general/drive_handle";
        const string power = "physics_output_elf_34we/motor1_actual_power_pct";
        const string cylinder = "physics_output_elf_34we/brake_cylinder1_pressure";
        values[power] = 0f;
        values[cylinder] = 0f;
        var a = CreateBundled("EN96-001");
        a.Engage();
        a.SetBrake(0.4);
        Assert.Equal(2f, ValueOf(a.Compute(), handle)); // more brake
        values[power] = -0.4f; // at speed the motors brake and the cylinder stays empty
        Assert.Equal(3f, ValueOf(a.Compute(), handle)); // hold
        values[power] = -0.9f;
        Assert.Equal(4f, ValueOf(a.Compute(), handle)); // less brake
        values[power] = 0f; // almost stopped: the air brake takes over
        values[cylinder] = 1.37f;
        Assert.Equal(3f, ValueOf(a.Compute(), handle));
    }

    [Fact]
    public void BundledTy2_HasNoServiceBrake_ButTractionAndEmergency()
    {
        var a = CreateBundled("Ty2-70");
        a.Engage();
        Assert.Equal(ControlResult.Unsupported, a.SetBrake(0.3));
        Assert.Equal(ControlResult.Ok, a.SetTraction(0.3));
        var writes = a.Compute();
        Assert.Equal(0.3f, ValueOf(writes, "physics_input_general/drive_handle"));
        Assert.DoesNotContain(writes, w => w.Topic == "physics_input_general/main_brake");
        var (result, emergency) = a.EmergencyOn();
        Assert.Equal(ControlResult.Ok, result);
        Assert.Equal(5f, ValueOf(emergency, "physics_input_general/main_brake"));
    }

    private const string ElfHandle = "physics_input_general/drive_handle";
    private const string ElfPower = "physics_output_elf_34we/motor1_actual_power_pct";
    private const string ElfCylinder = "physics_output_elf_34we/brake_cylinder1_pressure";

    [Fact]
    public void SharedSteppedHandle_BothDemandsZero_ReleasesTheBrakeFirst()
    {
        values[ElfPower] = -0.4f; // braking at speed
        values[ElfCylinder] = 0f;
        var a = CreateBundled("EN76-006");
        a.Engage();
        a.SetTraction(0);
        a.SetBrake(0.4);
        Assert.Equal(3f, ValueOf(a.Compute(), ElfHandle));
        a.SetBrake(0);
        Assert.Equal(4f, ValueOf(a.Compute(), ElfHandle)); // 3 would keep the brake as it is
        values[ElfPower] = -0.04f;
        Assert.Equal(4f, ValueOf(a.Compute(), ElfHandle)); // nor may the last few percent stay on
        values[ElfPower] = 0f;
        Assert.Equal(3f, ValueOf(a.Compute(), ElfHandle)); // released: back to neutral
    }

    [Fact]
    public void SharedSteppedHandle_TractionCut_GoesStraightToNeutral()
    {
        values[ElfPower] = 0.6f;
        values[ElfCylinder] = 0f;
        var a = CreateBundled("EN76-006");
        a.Engage();
        a.SetBrake(0);
        a.SetTraction(0);
        Assert.Equal(3f, ValueOf(a.Compute(), ElfHandle)); // 4 would hold the power
    }

    [Fact]
    public void SharedSteppedHandle_HoldingBrake_StallsAndReturnsToNeutral()
    {
        values[ElfPower] = 0f;
        values[ElfCylinder] = 2.3f; // kept at standstill until traction is applied
        var a = CreateBundled("EN76-006");
        a.Engage();
        a.SetTraction(0);
        a.SetBrake(0);
        Assert.Equal(4f, ValueOf(a.Compute(), ElfHandle));
        Ms(3100);
        Assert.Equal(3f, ValueOf(a.Compute(), ElfHandle));
        Ms(5000);
        Assert.Equal(3f, ValueOf(a.Compute(), ElfHandle));
    }

    [Fact]
    public void SharedSteppedHandle_BrakeZeroUnderPower_NeverApplies()
    {
        values[ElfPower] = 0.6f; // the driver's own traction: the brake feedback is negative
        values[ElfCylinder] = 0f;
        var a = CreateBundled("EN76-006");
        a.Engage();
        a.SetBrake(0);
        Assert.Equal(3f, ValueOf(a.Compute(), ElfHandle));
    }

    [Fact]
    public void SharedSteppedHandle_ReleaseUnderPower_TakesThePowerOff()
    {
        values[ElfPower] = 0.2f;
        values[ElfCylinder] = 0f;
        var a = CreateBundled("EN76-006");
        a.Engage();
        a.SetTraction(0.5);
        Assert.Equal(5f, ValueOf(a.Compute(), ElfHandle)); // more power

        var (r, w) = a.Release();

        Assert.Equal(ControlResult.Ok, r);
        Assert.Equal(3f, ValueOf(w, ElfHandle)); // 5 would go on raising it
        Assert.Empty(a.Compute());
    }

    [Fact]
    public void SharedSteppedHandle_ReleaseWhileBraking_HoldsTheBrake()
    {
        values[ElfPower] = 0f;
        values[ElfCylinder] = 0f;
        var a = CreateBundled("EN76-006");
        a.Engage();
        a.SetTraction(0);
        a.SetBrake(0.4);
        Assert.Equal(2f, ValueOf(a.Compute(), ElfHandle)); // more brake

        Assert.Equal(3f, ValueOf(a.Release().Item2, ElfHandle)); // 2 would go on to full braking
    }

    [Fact]
    public void SharedSteppedHandle_ReleaseWithoutDemands_LeavesTheHandleAlone()
    {
        var a = CreateBundled("EN76-006");
        a.Engage();
        Assert.Empty(a.Release().Item2);
    }

    [Fact]
    public void SharedSteppedHandle_OnlyTractionZero_LeavesTheBrakeAlone()
    {
        values[ElfPower] = -0.35f;
        values[ElfCylinder] = 0f;
        var a = CreateBundled("EN76-006");
        a.Engage();
        a.SetTraction(0); // no brake command given: the driver's brake is not released
        Assert.Equal(3f, ValueOf(a.Compute(), ElfHandle));
    }

    private ControlArbiter CreateBundled(string designation)
    {
        var p = new ProfileResolver(ProfileLoader.LoadGeneral(), ProfileLoader.LoadVehicles(null)).ResolveByDesignation(designation).Effective;
        return new(p, t => values.TryGetValue(t, out var v) ? v : null, clock);
    }
}
