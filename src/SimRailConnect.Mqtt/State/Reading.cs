// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using SimRailConnect.Mqtt.Protocol;

namespace SimRailConnect.Mqtt.State;

/// <summary>A typed value together with the time it was received.</summary>
public sealed record Reading<T>(T Value, DateTimeOffset ReceivedAt);

/// <summary>Where a raw topic value came from.</summary>
public enum RawSource
{
    Pushed,
    Catalog,
    Written,
}

/// <summary>A raw topic value, its receive time and origin.</summary>
public sealed record RawReading(TopicValue Value, DateTimeOffset ReceivedAt, RawSource Source);
