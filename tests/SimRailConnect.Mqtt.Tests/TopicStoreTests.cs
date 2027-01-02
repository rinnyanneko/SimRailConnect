// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Protocol;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt.Tests;

public class TopicStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static Catalog MakeCatalog(params (string Topic, string? Raw)[] entries)
    {
        var list = new System.Collections.Generic.List<CatalogEntry>();
        foreach (var (topic, raw) in entries)
        {
            float? v = float.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : null;
            list.Add(new CatalogEntry(topic, "float", v, raw));
        }
        return new Catalog(list, Array.Empty<CatalogEntry>());
    }

    [Fact]
    public void Pushed_ThenGet()
    {
        var store = new TopicStore();
        store.SetPushed("trainset/speed", new TopicValue(12.5f, null), T0);
        var r = store.Get("trainset/speed");
        Assert.NotNull(r);
        Assert.Equal(12.5f, r!.Value.Number);
        Assert.Equal(T0, r.ReceivedAt);
        Assert.Equal(RawSource.Pushed, r.Source);
        Assert.Equal(12.5f, store.GetNumber("trainset/speed"));
        Assert.Null(store.Get("nope"));
        Assert.Null(store.GetNumber("nope"));
    }

    [Fact]
    public void SetWritten_StoresWrittenSource()
    {
        var store = new TopicStore();
        store.SetWritten("physics_input_x", 1f, T0);
        Assert.Equal(RawSource.Written, store.Get("physics_input_x")!.Source);
        Assert.Equal(1f, store.GetNumber("physics_input_x"));
    }

    [Fact]
    public void MergeCatalog_SkipsEtcsAndNull()
    {
        var store = new TopicStore();
        store.MergeCatalog(MakeCatalog(
            ("etcs/level", "0"),
            ("trainset/mass", "110000"),
            ("trainset/next_crossing_signal_distance", "")), T0);
        Assert.Null(store.Get("etcs/level"));
        Assert.Null(store.Get("trainset/next_crossing_signal_distance"));
        var r = store.Get("trainset/mass");
        Assert.Equal(110000f, r!.Value.Number);
        Assert.Equal(RawSource.Catalog, r.Source);
        Assert.Single(store.Snapshot());
    }

    [Fact]
    public void MergeCatalog_DoesNotOverridePushed()
    {
        var store = new TopicStore();
        store.SetPushed("trainset/next_signal_distance", new TopicValue(5f, null), T0);
        store.MergeCatalog(MakeCatalog(("trainset/next_signal_distance", "9")), T0.AddSeconds(1));
        Assert.Equal(5f, store.GetNumber("trainset/next_signal_distance"));
    }

    [Fact]
    public void MergeCatalog_DoesNotOverrideWritten_ButOverridesOlderCatalog()
    {
        var store = new TopicStore();
        store.SetWritten("physics_input_a", 3f, T0);
        store.MergeCatalog(MakeCatalog(("physics_input_a", "9"), ("physics_input_b", "1")), T0);
        store.MergeCatalog(MakeCatalog(("physics_input_b", "2")), T0.AddSeconds(1));
        Assert.Equal(3f, store.GetNumber("physics_input_a"));
        Assert.Equal(2f, store.GetNumber("physics_input_b"));
    }

    [Fact]
    public void Clear_RemovesAll()
    {
        var store = new TopicStore();
        store.SetPushed("a", new TopicValue(1f, null), T0);
        store.Clear();
        Assert.Empty(store.Snapshot());
    }

    [Fact]
    public void RemovePrefix_RemovesOnlyMatchingTopics()
    {
        var store = new TopicStore();
        store.SetPushed("trainset/a", new TopicValue(1f, null), T0);
        store.SetPushed("trainset/b", new TopicValue(2f, null), T0);
        store.SetPushed("etcs/level", new TopicValue(3f, null), T0);
        store.RemovePrefix("trainset/");
        Assert.Null(store.Get("trainset/a"));
        Assert.Null(store.Get("trainset/b"));
        Assert.Equal(3f, store.GetNumber("etcs/level"));
    }

    [Fact]
    public void MergeCatalog_ReadsTrainsetFromOutputs()
    {
        var store = new TopicStore();
        var catalog = new Catalog(
            Array.Empty<CatalogEntry>(),
            new[] { new CatalogEntry("trainset/mass", "float", 110000f, "110000") });
        store.MergeCatalog(catalog, T0);
        var r = store.Get("trainset/mass");
        Assert.Equal(110000f, r!.Value.Number);
        Assert.Equal(RawSource.Catalog, r.Source);
    }

    [Fact]
    public void MergeCatalog_FromFixture_HasBrakingFactor()
    {
        string? json = null;
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "fixtures", "cd163-midsession.jsonl");
        foreach (var line in System.IO.File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("topic", out var t) && t.GetString() == "request_topics_response")
            {
                json = doc.RootElement.GetProperty("value").GetString();
                break;
            }
        }
        var catalog = CatalogParser.Parse(json!);
        Assert.NotNull(catalog);
        var store = new TopicStore();
        store.MergeCatalog(catalog!, T0);
        var r = store.Get("trainset/braking_factor");
        Assert.NotNull(r);
        Assert.NotNull(r!.Value.Number);
        Assert.Equal(RawSource.Catalog, r.Source);
    }
}
