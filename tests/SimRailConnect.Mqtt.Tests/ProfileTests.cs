// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.IO;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Tests;

public class ProfileTests
{
    private static string ReadTestProfile(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestProfiles", name));

    private static VehicleProfile LoadTestProfile(string name) => ProfileLoader.Parse(ReadTestProfile(name), name);

    [Fact]
    public void LoadGeneral_HasSignalReadings()
    {
        var general = ProfileLoader.LoadGeneral();
        Assert.Equal("trainset/next_signal_distance", general.Readings[ReadingKeys.NextSignalDistance].Topic);
        Assert.Equal("trainset/next_signal_distance", general.Readings["nextSignalDistance"].Topic);
        Assert.Equal("physics_output_general/time_hours", general.Readings[ReadingKeys.TimeHours].Topic);
        Assert.Equal("physics_output_general/security_system_etcs_disabled", general.Readings[ReadingKeys.EtcsDisabled].Topic);
        Assert.All(general.Readings.Values, r => Assert.Equal(1, r.Scale));
        Assert.Empty(general.Handles);
        Assert.Empty(general.Commands.Traction);
        Assert.Empty(general.Commands.Brake);
        Assert.Null(general.Commands.Emergency);
    }

    [Fact]
    public void LoadVehicles_WithoutExtraDirectoryDoesNotIncludeGeneral()
    {
        var vehicles = ProfileLoader.LoadVehicles(null);
        Assert.DoesNotContain(vehicles, v => v.Id == "general");
    }

    [Fact]
    public void LoadVehicles_ReadsExtraDirectory()
    {
        var vehicles = ProfileLoader.LoadVehicles(Path.Combine(AppContext.BaseDirectory, "TestProfiles", "valid"));
        Assert.Contains(vehicles, v => v.Id == "test-stepped-shared");
    }

    [Fact]
    public void Parse_ValidTestProfile()
    {
        var profile = LoadTestProfile("stepped-shared.json");
        Assert.Equal("test-stepped-shared", profile.Id);
        var stepped = Assert.IsType<SteppedMapping>(profile.Commands.Brake[0].Mapping);
        Assert.Equal(3.8, stepped.FeedbackMax);
        Assert.Single(stepped.Feedback);
        Assert.IsType<RangeMapping>(profile.Commands.Brake[1].Mapping);
        Assert.Equal("drive_handle", profile.Commands.Brake[1].Handle);
        Assert.Equal("drive_handle", profile.Commands.Traction[0].Handle);
        Assert.Equal(new EmergencyDef("main_brake", 5f), profile.Commands.Emergency);
        Assert.IsType<SetStep>(profile.Commands.EmergencyRecovery[0]);
        var hold = Assert.IsType<HoldUntilStep>(profile.Commands.EmergencyRecovery[1]);
        Assert.Equal(ConditionOp.Eq, hold.Until.Op);
        var wait = Assert.IsType<WaitUntilStep>(profile.Commands.EmergencyRecovery[2]);
        Assert.Equal(ConditionOp.Gte, wait.Until.Op);
        Assert.Equal(0, profile.Readings[ReadingKeys.Speed].Offset);
        Assert.Equal(3.6, profile.Readings[ReadingKeys.Speed].Scale);
        Assert.Null(profile.Readings[ReadingKeys.Speed].Resolution);
    }

    // These readings are compared, not calculated with: a scale would be ignored without a word.
    [Theory]
    [InlineData(ReadingKeys.ParkingBrakeActive, "\"scale\": -1, \"offset\": 1")]
    [InlineData(ReadingKeys.DirectionForward, "\"offset\": 1")]
    [InlineData(ReadingKeys.TimeHours, "\"scale\": 24")]
    [InlineData(ReadingKeys.NextSignalSpeed, "\"scale\": 3.6")]
    public void Parse_ScaleOnAReadingThatTakesNone_Throws(string key, string scaling)
    {
        var json = $$"""{ "id": "x", "readings": { "{{key}}": { "topic": "physics_output_x/a", {{scaling}} } } }""";
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "x"));
        Assert.Equal($"readings.{key}.scale", ex.Path);
    }

    [Fact]
    public void Parse_ScaleOnAMeasuredReading_IsAccepted()
    {
        const string json = """{ "id": "x", "readings": { "brakePipe": { "topic": "physics_output_x/a", "scale": 0.01, "offset": 1 } } }""";
        Assert.Equal(0.01, ProfileLoader.Parse(json, "x").Readings[ReadingKeys.BrakePipe].Scale);
    }

    [Fact]
    public void Parse_UnknownHandleRef_Throws()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => LoadTestProfile("unknown-handle.json"));
        Assert.Contains("commands.brake[0].handle", ex.Message);
        Assert.Equal("commands.brake[0].handle", ex.Path);
    }

    [Fact]
    public void Parse_SegmentGap_Throws()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => LoadTestProfile("segment-gap.json"));
        Assert.StartsWith("commands.brake[1]", ex.Path);
    }

    [Fact]
    public void Parse_RangeNotEndingAtOne_ReportsSegmentsPath()
    {
        var json = ReadTestProfile("stepped-shared.json")
            .Replace("\"inTo\": 1, \"outFrom\": 0, \"outTo\": -1.001", "\"inTo\": 0.9, \"outFrom\": 0, \"outTo\": -1.001");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.brake[1].mapping.segments", ex.Path);
    }

    [Fact]
    public void Parse_NonPositiveTimeout_Throws()
    {
        var json = ReadTestProfile("stepped-shared.json").Replace("\"timeoutMs\": 5000", "\"timeoutMs\": 0");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.emergencyRecovery[1].timeoutMs", ex.Path);
    }

    [Fact]
    public void Parse_UnknownReadingKey_Throws()
    {
        var json = ReadTestProfile("stepped-shared.json").Replace("\"speed\": {", "\"sped\": {");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("readings.sped", ex.Path);
    }

    [Fact]
    public void Parse_DuplicateTopLevelKey_ThrowsValidationException()
    {
        var json = ReadTestProfile("stepped-shared.json").Replace("\"id\": \"test-stepped-shared\",", "\"id\": \"a\", \"id\": \"b\",");
        Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
    }

    [Fact]
    public void Parse_DuplicateNestedKey_ThrowsValidationException()
    {
        var json = ReadTestProfile("stepped-shared.json")
            .Replace("\"runningValue\": 1 }", "\"runningValue\": 1, \"runningValue\": 2 }");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("handles.main_brake.runningValue", ex.Path);
    }

    [Fact]
    public void Parse_SameHandleTwiceInOneCommand_Throws()
    {
        var json = ReadTestProfile("stepped-shared.json")
            .Replace("\"handle\": \"drive_handle\", \"from\": 0.5", "\"handle\": \"main_brake\", \"from\": 0.5");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.brake[1].handle", ex.Path);
    }

    [Fact]
    public void Parse_MalformedJson_Throws()
    {
        Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse("{ \"id\": ", "broken"));
    }

    [Fact]
    public void Parse_MissingKind_Throws()
    {
        var json = ReadTestProfile("stepped-shared.json").Replace("\"kind\": \"set\", ", "");
        Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
    }

    [Fact]
    public void Parse_UnknownProperty_Throws()
    {
        var json = ReadTestProfile("stepped-shared.json").Replace("\"runningValue\": 0", "\"runingValue\": 0");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Contains("handles", ex.Path);
    }

    [Fact]
    public void Parse_EmergencyWithoutValue_Throws()
    {
        var json = ReadTestProfile("stepped-shared.json")
            .Replace("\"emergency\": { \"handle\": \"main_brake\", \"value\": 5 }", "\"emergency\": { \"handle\": \"main_brake\" }");
        Assert.DoesNotContain("\"value\": 5 }", json);
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Contains("commands.emergency", ex.Path);
        Assert.Contains("value", ex.Message);
    }

    [Fact]
    public void Parse_RangeSegmentWithoutOutTo_Throws()
    {
        var json = ReadTestProfile("stepped-shared.json")
            .Replace("\"outFrom\": 0, \"outTo\": -1.001", "\"outFrom\": 0");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Contains("commands.brake[1].mapping.segments[0]", ex.Path);
        Assert.Contains("outTo", ex.Message);
    }

    [Fact]
    public void Parse_HandleWithoutRunningValue_Throws()
    {
        var json = ReadTestProfile("stepped-shared.json").Replace(", \"runningValue\": 1", "");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Contains("handles.main_brake", ex.Path);
    }

    [Fact]
    public void Parse_OptionalMembersMayBeOmitted()
    {
        const string json = """
            {
              "id": "minimal",
              "handles": { "h": { "topic": "t/h", "runningValue": 0 } },
              "readings": { "speed": { "topic": "t/speed" } },
              "commands": {
                "brake": [
                  { "handle": "h", "from": 0, "to": 1,
                    "mapping": { "kind": "positions", "positions": [ { "value": 1, "level": 1 } ] } }
                ]
              }
            }
            """;
        var profile = ProfileLoader.Parse(json, "minimal");
        Assert.Equal(1, profile.Readings[ReadingKeys.Speed].Scale);
        Assert.Equal(PositionRounding.AtLeast, ((PositionsMapping)profile.Commands.Brake[0].Mapping).Rounding);
        Assert.Empty(profile.Designations);
        Assert.Empty(profile.Commands.Traction);
        Assert.Null(profile.Commands.Emergency);
    }

    [Fact]
    public void Merge_VehicleOverridesGeneral()
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), [LoadTestProfile("stepped-shared.json")]);
        var resolved = resolver.ResolveByDesignation("TEST1");
        Assert.True(resolved.IsKnown);
        Assert.Equal("physics_output_test/speed", resolved.Effective.Readings[ReadingKeys.Speed].Topic);
        Assert.Equal("trainset/next_signal_distance", resolved.Effective.Readings[ReadingKeys.NextSignalDistance].Topic);
        Assert.Equal(2, resolved.Effective.Handles.Count);
        Assert.Equal(2, resolved.Effective.Commands.Brake.Count);
    }

    [Fact]
    public void ResolveByDesignation_UnknownIsGeneral()
    {
        var general = ProfileLoader.LoadGeneral();
        var resolver = new ProfileResolver(general, [LoadTestProfile("stepped-shared.json")]);
        var resolved = resolver.ResolveByDesignation("xyz");
        Assert.False(resolved.IsKnown);
        Assert.Same(general, resolved.Effective);
    }

    private static VehicleProfile Vehicle(string id, params string[] designations) =>
        new(id, designations, [], new Dictionary<string, ReadingMap>(), new Dictionary<string, HandleDef>(), CommandMap.Empty);

    [Theory]
    [InlineData("EN76-022")] // pushed by the game for an Elf (recorded 2026-12-12)
    [InlineData("en76-022")]
    [InlineData("EN76_022")]
    [InlineData("EN76 Variant")]
    [InlineData("EN76")]
    public void ResolveByDesignation_AcceptsVehicleNumber(string designation)
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), [Vehicle("other", "EN7"), Vehicle("elf", "EN76")]);
        Assert.Equal("elf", resolver.ResolveByDesignation(designation).Effective.Id);
    }

    [Theory]
    [InlineData("EN760")]
    [InlineData("EN76A-001")]
    [InlineData("xEN76-022")]
    [InlineData("-022")]
    public void ResolveByDesignation_OtherTypeIsNotAVehicleNumber(string designation)
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), [Vehicle("elf", "EN76")]);
        Assert.False(resolver.ResolveByDesignation(designation).IsKnown);
    }

    [Fact]
    public void ResolveByDesignation_ExactMatchWinsOverVehicleNumber()
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), [Vehicle("type", "X1"), Vehicle("single", "X1-007")]);
        Assert.Equal("single", resolver.ResolveByDesignation("X1-007").Effective.Id);
        Assert.Equal("type", resolver.ResolveByDesignation("X1-008").Effective.Id);
    }

    [Fact]
    public void ResolveByCatalog_UsesPrefixes()
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), [LoadTestProfile("stepped-shared.json")]);
        var resolved = resolver.ResolveByCatalog(Fixtures.LoadCatalog("cd163-midsession.jsonl"));
        Assert.NotNull(resolved);
        Assert.True(resolved.IsKnown);
        Assert.Equal("test-stepped-shared", resolved.Effective.Id);
    }

    [Fact]
    public void ResolveByCatalog_UnmatchedIsGeneral()
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), [LoadTestProfile("stepped-shared.json")]);
        var resolved = resolver.ResolveByCatalog(Fixtures.LoadCatalog("impuls-midsession.jsonl"));
        Assert.NotNull(resolved);
        Assert.False(resolved.IsKnown);
    }

    [Fact]
    public void ResolveByCatalog_NoInputsReturnsNull()
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), [LoadTestProfile("stepped-shared.json")]);
        Assert.Null(resolver.ResolveByCatalog(Fixtures.LoadCatalog("cd163-session-start.jsonl")));
    }

    [Fact]
    public void Stepped_Released_Loads()
    {
        var mapping = Assert.IsType<SteppedMapping>(LoadTestProfile("stepped-released.json").Commands.Brake[0].Mapping);
        Assert.Equal(1f, mapping.Released);
        Assert.Null(Assert.IsType<SteppedMapping>(LoadTestProfile("valid/stepped-shared.json").Commands.Brake[0].Mapping).Released);
    }

    private const string RegulatorFile = "valid/regulator.json";

    [Fact]
    public void Regulator_Loads()
    {
        var profile = LoadTestProfile(RegulatorFile);
        var r = profile.Commands.SpeedRegulator;
        Assert.NotNull(r);
        Assert.Equal(13, r.Setpoint.Values.Count);
        Assert.Equal(0, r.Setpoint.Values[0]);
        Assert.Equal(120, r.Setpoint.Values[^1]);
        Assert.Equal(3, r.Mode.Start);
        Assert.Equal(5, r.Mode.StartUntilKmh);
        Assert.Equal(1, r.Enable!.On);
        Assert.Equal(1000, r.Setpoint.PressMs);
        Assert.Empty(profile.Commands.Traction);
    }

    [Fact]
    public void Regulator_ValuesNotAscending_Rejected()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => LoadTestProfile("regulator-bad-values.json"));
        Assert.Equal("commands.speedRegulator.setpoint.values", ex.Path);
    }

    [Fact]
    public void Regulator_RepressNotLongerThanPress_Rejected()
    {
        var json = ReadTestProfile(RegulatorFile).Replace("\"repressIntervalMs\": 5000", "\"repressIntervalMs\": 1000");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.speedRegulator.setpoint.repressIntervalMs", ex.Path);
    }

    [Fact]
    public void Regulator_FirstValueNotReleaseValue_Rejected()
    {
        var json = ReadTestProfile(RegulatorFile).Replace("\"values\": [0,10,", "\"values\": [5,10,");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.speedRegulator.setpoint.values", ex.Path);
    }

    [Fact]
    public void Regulator_MissingModeStart_Rejected()
    {
        var json = ReadTestProfile(RegulatorFile).Replace("\"start\": 3, ", "");
        Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
    }

    [Fact]
    public void Regulator_StartMs_DefaultsToZeroAndRejectsNegative()
    {
        var json = ReadTestProfile(RegulatorFile);
        Assert.Equal(0, ProfileLoader.Parse(json, "edited").Commands.SpeedRegulator!.Mode.StartMs);
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(
            json.Replace("\"startUntilKmh\": 5", "\"startUntilKmh\": 5, \"startMs\": -1"), "edited"));
        Assert.Equal("commands.speedRegulator.mode.startMs", ex.Path);
    }

    [Fact]
    public void Regulator_EnableOptional()
    {
        var json = ReadTestProfile(RegulatorFile)
            .Replace("\"enable\": { \"topic\": \"physics_input_reg/control_mode\", \"on\": 1 },", "");
        var profile = ProfileLoader.Parse(json, "edited");
        Assert.NotNull(profile.Commands.SpeedRegulator);
        Assert.Null(profile.Commands.SpeedRegulator.Enable);
    }

    [Fact]
    public void Regulator_SpeedRegulatorActiveReadingKey_Accepted()
    {
        Assert.Contains(ReadingKeys.SpeedRegulatorActive, ReadingKeys.All);
        var profile = LoadTestProfile(RegulatorFile);
        Assert.True(profile.Readings.ContainsKey("speedRegulatorActive"));
    }

    [Fact]
    public void Regulator_WithTractionMapping_Rejected()
    {
        // SetTraction is Unsupported with a regulator, so a traction mapping would only ever be written by Release/EB.
        var json = ReadTestProfile(RegulatorFile).Replace("\"commands\": {", """
            "commands": {
                "traction": [ { "handle": "main_brake", "from": 0, "to": 1,
                  "mapping": { "kind": "range", "segments": [ { "inFrom": 0, "inTo": 1, "outFrom": 0, "outTo": 1 } ] } } ],
            """);
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.traction", ex.Path);
    }

    [Theory]
    [InlineData("physics_input_reg/control_mode", "physics_input_reg/speed_ctrl_rq")]
    [InlineData("physics_input_reg/speed_ctrl_rq", "physics_input_reg/driving_mode")]
    [InlineData("physics_input_reg/control_mode", "physics_input_reg/driving_mode")]
    [InlineData("physics_input_reg/driving_mode", "physics_input_reg/main_brake")]
    [InlineData("physics_input_reg/control_mode", "physics_input_reg/main_brake")]
    public void Regulator_TopicCollision_Rejected(string topic, string replacement)
    {
        var json = ReadTestProfile(RegulatorFile).Replace($"\"topic\": \"{topic}\"", $"\"topic\": \"{replacement}\"");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.speedRegulator", ex.Path);
    }

    [Fact]
    public void Regulator_TwoHandlesSameTopic_Rejected()
    {
        var json = ReadTestProfile(RegulatorFile).Replace(
            "\"main_brake\": { \"topic\": \"physics_input_reg/main_brake\", \"runningValue\": 4 }",
            "\"main_brake\": { \"topic\": \"physics_input_reg/main_brake\", \"runningValue\": 4 }, \"other\": { \"topic\": \"physics_input_reg/main_brake\", \"runningValue\": 0 }");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.speedRegulator", ex.Path);
    }

    [Fact]
    public void Regulator_DistinctTopics_Accepted()
    {
        var json = ReadTestProfile(RegulatorFile).Replace(
            "\"main_brake\": { \"topic\": \"physics_input_reg/main_brake\", \"runningValue\": 4 }",
            "\"main_brake\": { \"topic\": \"physics_input_reg/main_brake\", \"runningValue\": 4 }, \"other\": { \"topic\": \"physics_input_reg/other\", \"runningValue\": 0 }");
        Assert.NotNull(ProfileLoader.Parse(json, "edited").Commands.SpeedRegulator);
    }

    [Fact]
    public void Parse_CommentKeysAreIgnored()
    {
        var json = """
            {
              "$schema": "../profile.schema.json",
              "$comment": "top level",
              "id": "commented",
              "designations": ["C"],
              "readings": { "speed": { "topic": "physics_output_c/speed", "$comment": "measured" } },
              "handles": { "main_brake": { "$comment": "before", "topic": "physics_input_c/main_brake", "runningValue": 1 } },
              "commands": {
                "$comment": "commands",
                "brake": [ { "$comment": "segment", "handle": "main_brake", "from": 0, "to": 1,
                  "mapping": { "kind": "range", "$comment": "after kind", "segments": [ { "inFrom": 0, "inTo": 1, "outFrom": 1, "outTo": 4, "$comment": "seg" } ] } } ],
                "emergency": { "handle": "main_brake", "value": 5, "$comment": "eb" },
                "emergencyRecovery": [ { "kind": "waitUntil", "$comment": "step",
                  "until": { "topic": "physics_output_c/pipe", "op": "gte", "value": 4.8, "$comment": "cond" }, "timeoutMs": 1000 } ]
              }
            }
            """;
        var p = ProfileLoader.Parse(json, "commented");
        Assert.Equal("commented", p.Id);
        Assert.Single(p.Readings);
        Assert.Equal("physics_input_c/main_brake", p.Handles["main_brake"].Topic);
        Assert.Single(p.Commands.Brake);
        Assert.Single(p.Commands.EmergencyRecovery);
    }

    [Fact]
    public void Parse_NonStringComment_Rejected()
    {
        var json = """{ "id": "x", "readings": { "speed": { "topic": "t", "$comment": 5 } } }""";
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "bad"));
        Assert.Contains("$comment", ex.Path);
        Assert.Equal("readings.speed.$comment", ex.Path);
    }

    [Fact]
    public void Stepped_ReleaseStallMs_DefaultsTo3000()
    {
        var stepped = Assert.IsType<SteppedMapping>(LoadTestProfile("stepped-shared.json").Commands.Brake[0].Mapping);
        Assert.Equal(3000, stepped.ReleaseStallMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Stepped_ReleaseStallMs_MustBePositive(int ms)
    {
        var json = ReadTestProfile("stepped-shared.json").Replace("\"deadband\": 0.05", $"\"deadband\": 0.05, \"releaseStallMs\": {ms}");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.brake[0].mapping.releaseStallMs", ex.Path);
    }

    [Fact]
    public void TractionInterlock_Loads()
    {
        var json = ReadTestProfile("single-lever.json").Replace("\"commands\": {",
            "\"commands\": { \"tractionInterlock\": { \"feedback\": \"physics_output_x/bc\", \"releasedAtOrBelow\": 0.1, \"releaseValue\": 0.001, \"unlockValue\": 0 },");
        var ti = ProfileLoader.Parse(json, "edited").Commands.TractionInterlock;
        Assert.Equal(new TractionInterlockDef("physics_output_x/bc", 0.1, 0.001f, 0f, 500), ti);
    }

    [Theory]
    [InlineData("\"\"", "0.1", "commands.tractionInterlock.feedback")]
    [InlineData("\"physics_output_x/bc\"", "-0.1", "commands.tractionInterlock.releasedAtOrBelow")]
    [InlineData("\"physics_output_x/bc\"", "0.1, \"unlockMs\": -5", "commands.tractionInterlock.unlockMs")]
    [InlineData("\"physics_output_x/bc\"", "0.1, \"brakingWhile\": { \"topic\": \"\", \"op\": \"lte\", \"value\": 0 }", "commands.tractionInterlock.brakingWhile.topic")]
    [InlineData("\"physics_output_x/bc\"", "0.1, \"brakingReleaseMs\": -1", "commands.tractionInterlock.brakingReleaseMs")]
    public void TractionInterlock_Invalid_Rejected(string feedback, string value, string path)
    {
        var json = ReadTestProfile("single-lever.json").Replace("\"commands\": {",
            $"\"commands\": {{ \"tractionInterlock\": {{ \"feedback\": {feedback}, \"releaseValue\": 0.001, \"unlockValue\": 0, \"releasedAtOrBelow\": {value} }},");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal(path, ex.Path);
    }

    [Theory]
    [InlineData("ReleaseValue", "commands.tractionInterlock.releaseValue")]
    [InlineData("UnlockValue", "commands.tractionInterlock.unlockValue")]
    public void TractionInterlock_NonFiniteValue_Rejected(string field, string path)
    {
        var p = LoadTestProfile("single-lever.json");
        var ti = new TractionInterlockDef("physics_output_x/bc", 0.1, 0.001f, 0f);
        ti = field == "ReleaseValue" ? ti with { ReleaseValue = float.NaN } : ti with { UnlockValue = float.PositiveInfinity };
        p = p with { Commands = p.Commands with { TractionInterlock = ti } };
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileValidator.Validate(p, "edited"));
        Assert.Equal(path, ex.Path);
    }

    [Fact]
    public void TractionInterlock_MissingReleaseValue_Rejected()
    {
        var json = ReadTestProfile("single-lever.json").Replace("\"commands\": {",
            "\"commands\": { \"tractionInterlock\": { \"feedback\": \"physics_output_x/bc\", \"releasedAtOrBelow\": 0.1, \"unlockValue\": 0 },");
        Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
    }

    [Fact]
    public void TractionInterlock_TwoTractionHandles_Rejected()
    {
        var p = LoadTestProfile("multi-range.json");
        var seg = p.Commands.Traction[0];
        p = p with
        {
            Commands = p.Commands with
            {
                Traction = [seg with { To = 0.5 }, seg with { Handle = "ed", From = 0.5 }],
                TractionInterlock = new TractionInterlockDef("physics_output_x/bc", 0.1, 0.001f, 0f),
            },
        };
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileValidator.Validate(p, "edited"));
        Assert.Equal("commands.tractionInterlock", ex.Path);
    }

    [Fact]
    public void TractionInterlock_WithoutTraction_Rejected()
    {
        var p = LoadTestProfile("single-lever.json");
        p = p with { Commands = p.Commands with { Traction = [], TractionInterlock = new TractionInterlockDef("physics_output_x/bc", 0.1, 0.001f, 0f) } };
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileValidator.Validate(p, "edited"));
        Assert.Equal("commands.tractionInterlock", ex.Path);
    }

    [Fact]
    public void TractionInterlock_WithSpeedRegulator_Rejected()
    {
        var json = ReadTestProfile("valid/regulator.json").Replace("\"commands\": {",
            "\"commands\": { \"tractionInterlock\": { \"feedback\": \"physics_output_x/bc\", \"releasedAtOrBelow\": 0.1, \"releaseValue\": 0.001, \"unlockValue\": 0 },");
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.tractionInterlock", ex.Path);
    }

    // A stepped handle with its own neutral position can wait there; without one, level 0 means "decrease".
    [Fact]
    public void TractionInterlock_WithSteppedTractionThatHasReleased_IsAccepted()
    {
        var p = LoadTestProfile("single-lever.json");
        var stepped = new SteppedMapping(4, 5, 6, [new FeedbackTerm("physics_output_x/power", 1)], 1, 0.04);
        var seg = p.Commands.Traction[0];
        TractionInterlockDef ti = new("physics_output_x/bc", 0.1, 3f, 3f, 0);
        ProfileValidator.Validate(p with { Commands = p.Commands with { Traction = [seg with { Mapping = stepped with { Released = 3 } }], TractionInterlock = ti } }, "edited");
        Assert.Throws<ProfileValidationException>(() => ProfileValidator.Validate(
            p with { Commands = p.Commands with { Traction = [seg with { Mapping = stepped }], TractionInterlock = ti } }, "edited"));
    }

    [Fact]
    public void TractionInterlock_WithSteppedTraction_Rejected()
    {
        var json = ReadTestProfile("stepped-traction.json").Replace("\"commands\": {",
            "\"commands\": { \"tractionInterlock\": { \"feedback\": \"physics_output_x/bc\", \"releasedAtOrBelow\": 0.1, \"releaseValue\": 0.001, \"unlockValue\": 0 },");
        Assert.NotNull(LoadTestProfile("stepped-traction.json")); // the base profile itself is valid
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Parse(json, "edited"));
        Assert.Equal("commands.tractionInterlock", ex.Path);
    }

    [Fact]
    public void ParkingBrakeActive_IsAReadingKey()
    {
        Assert.Contains(ReadingKeys.ParkingBrakeActive, ReadingKeys.All);
        Assert.Equal("parkingBrakeActive", ReadingKeys.ParkingBrakeActive);
    }

    [Fact]
    public void Merge_SpeedRegulatorComesFromVehicle()
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), [LoadTestProfile(RegulatorFile)]);
        Assert.NotNull(resolver.ResolveByDesignation("reg").Effective.Commands.SpeedRegulator);
    }
}
