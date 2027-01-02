// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using SimRailConnect.Mqtt.Protocol;

namespace SimRailConnect.Mqtt.State;

/// <summary>Thread-safe store of the latest raw value per topic.</summary>
public sealed class TopicStore
{
    private readonly ConcurrentDictionary<string, RawReading> _values = new(StringComparer.Ordinal);

    public void SetPushed(string topic, TopicValue value, DateTimeOffset at) =>
        _values[topic] = new RawReading(value, at, RawSource.Pushed);

    public void SetWritten(string topic, float value, DateTimeOffset at) =>
        _values[topic] = new RawReading(new TopicValue(value, null), at, RawSource.Written);

    /// <summary>
    /// Adopts trainset/* (found in Outputs) and physics_input_* catalog values from Inputs and Outputs. Null values are skipped and
    /// topics already holding a Pushed or Written value are not overwritten.
    /// </summary>
    public void MergeCatalog(Catalog catalog, DateTimeOffset at)
    {
        foreach (var entry in Concat(catalog))
        {
            if (entry.CurrentValue is not float number) continue;
            var topic = entry.Topic;
            if (!topic.StartsWith("trainset/", StringComparison.Ordinal) &&
                !topic.StartsWith("physics_input_", StringComparison.Ordinal)) continue;
            var reading = new RawReading(new TopicValue(number, null), at, RawSource.Catalog);
            _values.AddOrUpdate(
                topic,
                reading,
                (_, existing) => existing.Source == RawSource.Catalog ? reading : existing);
        }
    }

    /// <summary>Forgets everything we wrote, so that the next catalog supplies the values the game really has.</summary>
    public void ForgetWritten()
    {
        foreach (var pair in _values)
            if (pair.Value.Source == RawSource.Written)
                _values.TryRemove(pair);
    }

    private static IEnumerable<CatalogEntry> Concat(Catalog catalog)
    {
        foreach (var e in catalog.Inputs) yield return e;
        foreach (var e in catalog.Outputs) yield return e;
    }

    public RawReading? Get(string topic) => _values.TryGetValue(topic, out var r) ? r : null;

    public float? GetNumber(string topic) => Get(topic)?.Value.Number;

    public IReadOnlyDictionary<string, RawReading> Snapshot() =>
        new Dictionary<string, RawReading>(_values, StringComparer.Ordinal);

    public void Clear() => _values.Clear();

    /// <summary>Removes every stored topic starting with <paramref name="prefix"/> (ordinal).</summary>
    public void RemovePrefix(string prefix)
    {
        foreach (var key in _values.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal))
                _values.TryRemove(key, out _);
    }
}
