// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SimRailConnect.Mqtt.Profiles;

namespace SimRailConnect.Mqtt.Tests;

/// <summary>Checks the embedded (built-in) vehicle profiles measured in the game.</summary>
public class BundledProfileTests
{
    private const string ResourcePrefix = "SimRailConnect.Mqtt.Profiles.";

    private static VehicleProfile Effective(string designation)
    {
        var resolved = new ProfileResolver(ProfileLoader.LoadGeneral(), ProfileLoader.LoadVehicles(null))
            .ResolveByDesignation(designation);
        Assert.True(resolved.IsKnown);
        return resolved.Effective;
    }

    private static IEnumerable<string> EmbeddedProfileNames() =>
        typeof(ProfileLoader).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal));

    private static string ReadEmbedded(string name)
    {
        using var stream = typeof(ProfileLoader).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void BundledProfiles_AllValidate()
    {
        var vehicles = ProfileLoader.LoadVehicles(null);
        Assert.Contains(vehicles, v => v.Id == "163");
        Assert.Contains(vehicles, v => v.Id == "impuls");
        // Every embedded file (general included) parses and validates on its own.
        foreach (var name in EmbeddedProfileNames())
            ProfileLoader.Parse(ReadEmbedded(name), name);
    }

    [Fact]
    public void BundledProfiles_EveryValueNamesItsSource()
    {
        foreach (var name in EmbeddedProfileNames().Where(n => !n.EndsWith("general.json", StringComparison.Ordinal)))
        {
            using var doc = JsonDocument.Parse(ReadEmbedded(name));
            AssertCommented(doc.RootElement, name, "$");
        }
    }

    // Every object that carries a value (a string or number other than "kind") must have a "$comment".
    private static void AssertCommented(JsonElement element, string file, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var props = element.EnumerateObject().ToList();
                var hasValue = props.Any(p => p.Name is not "$comment" and not "$schema" and not "kind"
                    && p.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String);
                if (hasValue)
                {
                    Assert.True(props.Any(p => p.Name == "$comment" && p.Value.ValueKind == JsonValueKind.String
                        && p.Value.GetString()!.Length > 0), $"{file}: {path} has no $comment");
                }
                foreach (var p in props)
                {
                    // The notches of a "positions" mapping share the $comment of the mapping.
                    if (p.Name == "positions") Assert.True(props.Any(c => c.Name == "$comment"), $"{file}: {path} has no $comment");
                    else AssertCommented(p.Value, file, $"{path}.{p.Name}");
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray()) AssertCommented(item, file, $"{path}[{i++}]");
                break;
        }
    }

    [Fact]
    public void Schema_AllowsCommentInEveryClosedObject()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "profile.schema.json")));
        var closed = 0;
        Walk(doc.RootElement, "$");
        Assert.True(closed > 10, $"only {closed} closed objects found");

        void Walk(JsonElement e, string path)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                if (e.TryGetProperty("additionalProperties", out var ap) && ap.ValueKind == JsonValueKind.False)
                {
                    closed++;
                    Assert.True(e.TryGetProperty("properties", out var props) && props.TryGetProperty("$comment", out _),
                        $"{path} does not allow $comment");
                }
                foreach (var p in e.EnumerateObject()) Walk(p.Value, $"{path}.{p.Name}");
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                var i = 0;
                foreach (var item in e.EnumerateArray()) Walk(item, $"{path}[{i++}]");
            }
        }
    }

    [Fact]
    public void Bundled163_HasMinimumCommands()
    {
        var p = Effective("163");
        Assert.Equal("163", p.Id);
        // Not the integer cab gauge: it is only pushed when it changes, and integrating it was up to 5.6 m off in 90 m.
        Assert.Equal("trainset/speed", p.Readings[ReadingKeys.Speed].Topic);
        Assert.Equal("physics_output_163/brakecyl_pressure", p.Readings[ReadingKeys.BrakeCylinder].Topic);
        Assert.Equal("physics_output_163/pipe_pressure", p.Readings[ReadingKeys.BrakePipe].Topic);
        Assert.Equal("physics_output_general/speed_ctrl_status", p.Readings[ReadingKeys.SpeedRegulatorActive].Topic);
        Assert.Equal("trainset/next_signal_distance", p.Readings[ReadingKeys.NextSignalDistance].Topic); // merged from general
        Assert.False(p.Readings.ContainsKey(ReadingKeys.Odometer));

        Assert.Equal(new HandleDef("physics_input_163/main_brake", 4), p.Handles["main_brake"]);
        var brake = Assert.Single(p.Commands.Brake);
        Assert.Equal("main_brake", brake.Handle);
        var stepped = Assert.IsType<SteppedMapping>(brake.Mapping);
        Assert.Equal((3f, 4f, 5f), (stepped.Decrease, stepped.Hold, stepped.Increase));
        Assert.Equal(new FeedbackTerm("physics_output_163/brakecyl_pressure", 1), Assert.Single(stepped.Feedback));
        Assert.Equal(6.75, stepped.FeedbackMax);
        Assert.Equal(0.3, stepped.Deadband);

        Assert.Empty(p.Commands.Traction);
        Assert.Equal(new EmergencyDef("main_brake", 6), p.Commands.Emergency);

        Assert.Equal(3, p.Commands.EmergencyRecovery.Count);
        Assert.Equal(new SetStep("main_brake", 3), p.Commands.EmergencyRecovery[0]);
        var wait = Assert.IsType<WaitUntilStep>(p.Commands.EmergencyRecovery[1]);
        Assert.Equal(new Condition("physics_output_163/pipe_pressure", ConditionOp.Gte, 4.8f), wait.Until);
        Assert.Equal(30000, wait.TimeoutMs);
        Assert.Equal(new SetStep("main_brake", 4), p.Commands.EmergencyRecovery[2]);

        var r = p.Commands.SpeedRegulator;
        Assert.NotNull(r);
        Assert.Equal(new RegulatorEnableDef("physics_input_163/control_mode", 1), r.Enable);
        Assert.Equal("physics_input_163/speed_ctrl_rq", r.Setpoint.Topic);
        Assert.Equal(Enumerable.Range(0, 13).Select(i => i * 10f), r.Setpoint.Values);
        Assert.Equal((0f, 1000, 5000), (r.Setpoint.ReleaseValue, r.Setpoint.PressMs, r.Setpoint.RepressIntervalMs));
        Assert.Equal(new RegulatorModeDef("physics_input_163/driving_mode", 0, 1, 2, 3, 5, 6000), r.Mode);
    }

    [Fact]
    public void BundledImpuls_HasMinimumCommands()
    {
        var p = Effective("36WEd");
        Assert.Equal("impuls", p.Id);
        Assert.Equal("trainset/speed", p.Readings[ReadingKeys.Speed].Topic);
        Assert.Equal(1, p.Readings[ReadingKeys.Speed].Scale);
        Assert.Equal("physics_output_impuls/odometer", p.Readings[ReadingKeys.Odometer].Topic);
        Assert.Equal("physics_output_impuls/brakecyl_pressure", p.Readings[ReadingKeys.BrakeCylinder].Topic);
        Assert.Equal("physics_output_impuls/pipe_pressure", p.Readings[ReadingKeys.BrakePipe].Topic);
        Assert.All(p.Handles.Values, h => Assert.StartsWith("physics_input_impuls/", h.Topic));
        Assert.Equal(new HandleDef("physics_input_impuls/drive_handle", 0), p.Handles["drive_handle"]);
        Assert.Equal(new HandleDef("physics_input_impuls/main_brake", 1), p.Handles["main_brake"]);

        var traction = Assert.Single(p.Commands.Traction);
        Assert.Equal("drive_handle", traction.Handle);
        Assert.Equal(new RangeSegment(0, 1, 0, 1), Assert.Single(Assert.IsType<RangeMapping>(traction.Mapping).Segments));

        var brake = Assert.Single(p.Commands.Brake);
        Assert.Equal("drive_handle", brake.Handle);
        Assert.Equal(new RangeSegment(0, 1, 0, -1), Assert.Single(Assert.IsType<RangeMapping>(brake.Mapping).Segments));

        Assert.Equal(new EmergencyDef("drive_handle", -1.001f), p.Commands.Emergency);
        Assert.Equal("physics_output_impuls/spring_brake_active", p.Readings[ReadingKeys.ParkingBrakeActive].Topic);
        Assert.Equal(new TractionInterlockDef("physics_output_impuls/brakecyl_pressure", 0.1, 0.001f, 0f, 500, 5000), p.Commands.TractionInterlock);
        Assert.Null(p.Commands.SpeedRegulator);

        Assert.Equal(3, p.Commands.EmergencyRecovery.Count);
        Assert.Equal(new SetStep("drive_handle", 0), p.Commands.EmergencyRecovery[0]);
        var hold = Assert.IsType<HoldUntilStep>(p.Commands.EmergencyRecovery[1]);
        Assert.Equal("physics_input_impuls/unlock_brake_pipe", hold.Topic);
        Assert.Equal((1f, 0f, 15000), (hold.Pressed, hold.Released, hold.TimeoutMs));
        Assert.Equal(new Condition("physics_output_impuls/brakepipelocked", ConditionOp.Eq, 0), hold.Until);
        var wait = Assert.IsType<WaitUntilStep>(p.Commands.EmergencyRecovery[2]);
        Assert.Equal(new Condition("physics_output_impuls/pipe_pressure", ConditionOp.Gte, 4.7f), wait.Until);
        Assert.Equal(30000, wait.TimeoutMs);
    }

    // Measured 2026-12-28 (36wed-001): each press lights its own lamp and puts the other two out.
    [Fact]
    public void BundledImpuls_HasDirectionButtonsAndLamps()
    {
        const string button = "physics_input_impuls/direction_rq";
        var p = Effective("36wed");
        Assert.Equal(new DirectionMap(new PressDef(button, 1, 0, 500), new PressDef(button, 2, 0, 500), new PressDef(button, -1, 0, 500)), p.Commands.Direction);
        Assert.Equal("physics_output_impuls/direction_forward", p.Readings[ReadingKeys.DirectionForward].Topic);
        Assert.Equal("physics_output_impuls/direction_neutral", p.Readings[ReadingKeys.DirectionNeutral].Topic);
        Assert.Equal("physics_output_impuls/direction_backward", p.Readings[ReadingKeys.DirectionReverse].Topic);
        Assert.Null(p.Commands.Doors); // the lamps react, but whether the doors open was not seen
    }

    // Measured 2026-12-28: physics_output_*/velocity has the same value, but no current value in the catalog (unknown after
    // connecting to a standing train) and it is negative while the train rolls back. trainset/speed is the same for every vehicle.
    [Fact]
    public void Bundled_EveryVehicleReadsTheSpeedFromTrainset()
    {
        foreach (var v in ProfileLoader.LoadVehicles(null))
            Assert.True(Effective(v.Designations[0]).Readings[ReadingKeys.Speed].Topic == "trainset/speed", v.Id);
    }

    // Measured 2026-12-28 (163): a lever, so the "released" value is the pressed one and it stays where it is put.
    [Fact]
    public void Bundled163_HasADirectionLever()
    {
        const string lever = "physics_input_163/direction_controller";
        var p = Effective("163");
        Assert.Equal(new DirectionMap(new PressDef(lever, 1, 1, 100), new PressDef(lever, 0, 0, 100), new PressDef(lever, -1, -1, 100)), p.Commands.Direction);
        Assert.DoesNotContain(ReadingKeys.DirectionForward, p.Readings.Keys); // the game publishes no output for it
    }

    // Designation as the game pushes it (measured) or as the server train list names the vehicle.
    [Theory]
    [InlineData("163", "163")]
    [InlineData("163_040-9", "163")]
    [InlineData("36wed", "impuls")]
    [InlineData("36wed-001", "impuls")]
    [InlineData("EN98A-006", "impuls")]
    [InlineData("37WEa-001", "impuls")]
    [InlineData("ED250-018", "ed250")]
    [InlineData("EU07-092", "eu07")]
    [InlineData("EP07-174", "eu07")]
    [InlineData("EP08-013", "eu07")]
    [InlineData("ET22-1163", "et22")]
    [InlineData("EN57-1316", "en57")]
    [InlineData("EN71-015", "en57")]
    [InlineData("E6ACTa-016", "e6act")]
    [InlineData("E6ACTadb-027", "e6act")]
    [InlineData("ET25-002", "e6act")]
    [InlineData("E186-134", "traxx")]
    [InlineData("EU43-002", "traxx")]
    [InlineData("BR285-121", "traxx")]
    [InlineData("Ty2-70", "ty2")]
    [InlineData("EN76-006", "elf")]
    [InlineData("EN96-001", "elf")]
    public void Bundled_DesignationResolves(string designation, string id) => Assert.Equal(id, Effective(designation).Id);

    [Fact]
    public void General_ReadsTheTrainSpeed_ForVehiclesWithoutAProfile() =>
        Assert.Equal("trainset/speed", ProfileLoader.LoadGeneral().Readings[ReadingKeys.Speed].Topic);

    // Measured 2026-12-28 on the EP08: holding the release button from the emergency brake until the cylinder is empty
    // leaves the locomotive without any service brake. A short press unlocks the pipe; the button may only be held
    // again, to refill the control reservoir, once the cylinder is empty.
    [Theory]
    [InlineData("EU07-096")]
    [InlineData("EP08-001")]
    public void BundledEu07_Recovery_ReleasesTheButtonBeforeRefilling(string designation)
    {
        const string button = "physics_input_eu07/unlock_and_release_rq";
        var steps = Effective(designation).Commands.EmergencyRecovery;
        Assert.Equal(4, steps.Count);
        Assert.Equal(2f, Assert.IsType<SetStep>(steps[0]).Value);
        var unlock = Assert.IsType<HoldUntilStep>(steps[1]);
        Assert.Equal((button, 1f, -1f), (unlock.Topic, unlock.Pressed, unlock.Released));
        Assert.Equal(new Condition("physics_output_eu07/pipe_pressure", ConditionOp.Gte, 4.9f), unlock.Until);
        var empty = Assert.IsType<WaitUntilStep>(steps[2]);
        Assert.Equal(new Condition("physics_output_eu07/brake_cylinder1_pressure", ConditionOp.Lte, 0.1f), empty.Until);
        var refill = Assert.IsType<PressStep>(steps[3]);
        Assert.Equal((button, 1f, -1f, 30000), (refill.Topic, refill.Pressed, refill.Released, refill.HoldMs));
    }

    // Measured 2026-12-28: the cylinder stays empty while the electric brake works, and traction applied with the
    // cylinder above about 0.2 bar stays locked until the handle is back at 0.
    [Fact]
    public void BundledDragon2_RegulatesOnTheBrakePipe_AndWaitsForTheBrakesBeforeTraction()
    {
        var p = Effective("E6ACTa-014");
        var brake = Assert.IsType<SteppedMapping>(Assert.Single(p.Commands.Brake).Mapping);
        Assert.Equal(new FeedbackTerm("physics_output_e6act/pipe_pressure", -1), Assert.Single(brake.Feedback));
        Assert.Equal(5, brake.FeedbackOffset);
        var ti = p.Commands.TractionInterlock;
        Assert.NotNull(ti);
        Assert.Equal("physics_output_e6act/brake_cylinder1_pressure", ti!.Feedback);
        Assert.Equal(0, ti.ReleaseValue);
    }

    // Measured 2026-12-28: at 85 km/h the cylinder stayed near 0 while the motors braked; the pipe followed the handle.
    [Fact]
    public void BundledTraxx_RegulatesOnTheBrakePipe()
    {
        var brake = Assert.IsType<SteppedMapping>(Assert.Single(Effective("E186-134").Commands.Brake).Mapping);
        Assert.Equal(new FeedbackTerm("physics_output_traxx_e186/pipe_pressure", -1), Assert.Single(brake.Feedback));
        Assert.Equal(5, brake.FeedbackOffset);
    }

    [Fact]
    public void Bundled_EveryVehicleHasSpeedTractionBrakeAndEmergency()
    {
        foreach (var v in ProfileLoader.LoadVehicles(null))
        {
            Assert.True(Effective(v.Designations[0]).Readings.ContainsKey(ReadingKeys.Speed), $"{v.Id}: no speed");
            Assert.True(v.Commands.Traction.Count > 0 || v.Commands.SpeedRegulator is not null, $"{v.Id}: no traction");
            // The game publishes no pressure for the Ty2 and its valve only has "empty the pipe" and "hold", so a
            // proportional brake cannot be regulated: the profile says so instead of guessing.
            if (v.Id == "ty2") Assert.Empty(v.Commands.Brake);
            else Assert.True(v.Commands.Brake.Count > 0, $"{v.Id}: no brake");
            Assert.True(v.Commands.Emergency is not null, $"{v.Id}: no emergency brake");
            Assert.True(v.Commands.EmergencyRecovery.Count > 0, $"{v.Id}: no emergency recovery");
        }
    }

    [Fact]
    public void Bundled_EveryTopicIsDeclaredByTheGame()
    {
        var declared = new HashSet<string>(File.ReadLines(Path.Combine(AppContext.BaseDirectory, "DeclaredTopics.txt"))
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l.Split(": ", 2))
            .SelectMany(p => p[1].Split(' ').Select(name => $"{p[0]}/{name}")));
        foreach (var name in EmbeddedProfileNames().Where(n => !n.EndsWith("general.json", StringComparison.Ordinal)))
        {
            using var doc = JsonDocument.Parse(ReadEmbedded(name));
            Walk(doc.RootElement, name);
        }

        void Walk(JsonElement e, string path)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Name is "topic" or "feedback" && p.Value.ValueKind == JsonValueKind.String)
                        Assert.True(declared.Contains(p.Value.GetString()!), $"{path}.{p.Name}: {p.Value.GetString()} is not declared by the game");
                    else Walk(p.Value, $"{path}.{p.Name}");
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray()) Walk(item, path);
            }
        }
    }

    [Fact]
    public void ExternalProfileWithSameId_ReplacesBundled_InPrefixResolution()
    {
        var vehicles = ProfileLoader.LoadVehicles(Path.Combine(AppContext.BaseDirectory, "TestProfiles", "override"));
        Assert.Single(vehicles, v => v.Id == "163");
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), vehicles);
        var byPrefix = resolver.ResolveByCatalog(Fixtures.LoadCatalog("cd163-midsession.jsonl"))!;
        Assert.Equal("163", byPrefix.Effective.Id);
        Assert.Equal("physics_output_163/override_speed", byPrefix.Effective.Readings[ReadingKeys.Speed].Topic);
        Assert.Null(byPrefix.Effective.Commands.SpeedRegulator); // nothing of the bundled 163 is left
        Assert.Equal("physics_output_163/override_speed",
            resolver.ResolveByDesignation("163").Effective.Readings[ReadingKeys.Speed].Topic);
    }

    [Fact]
    public void BundledProfiles_ResolveByCatalogPrefix()
    {
        var resolver = new ProfileResolver(ProfileLoader.LoadGeneral(), ProfileLoader.LoadVehicles(null));
        Assert.Equal("163", resolver.ResolveByCatalog(Fixtures.LoadCatalog("cd163-midsession.jsonl"))!.Effective.Id);
        Assert.Equal("impuls", resolver.ResolveByCatalog(Fixtures.LoadCatalog("impuls-midsession.jsonl"))!.Effective.Id);
    }
}
