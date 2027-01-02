// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System.Collections.Generic;
using SimRailConnect.Mqtt.State;

namespace SimRailConnect.Mqtt;

/// <summary>Read access to the latest raw value of any topic (escape hatch for topics no profile maps).</summary>
public sealed class RawAccess
{
    private readonly TopicStore store;

    internal RawAccess(TopicStore store) => this.store = store;

    /// <summary>Latest numeric value, or null when unknown or not numeric.</summary>
    public float? Get(string topic) => store.GetNumber(topic);

    /// <summary>Latest value with receive time and origin, or null when unknown.</summary>
    public RawReading? GetReading(string topic) => store.Get(topic);

    /// <summary>Copy of every stored topic.</summary>
    public IReadOnlyDictionary<string, RawReading> Snapshot() => store.Snapshot();
}
