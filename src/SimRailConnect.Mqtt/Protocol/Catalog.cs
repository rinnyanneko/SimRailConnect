// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System.Collections.Generic;
using System.Linq;

namespace SimRailConnect.Mqtt.Protocol;

/// <summary>One topic advertised by the request_topics response.</summary>
public sealed record CatalogEntry(string Topic, string Type, float? CurrentValue, string? RawValue);

/// <summary>The parsed request_topics catalog.</summary>
public sealed record Catalog(IReadOnlyList<CatalogEntry> Inputs, IReadOnlyList<CatalogEntry> Outputs)
{
    public bool HasInputs => Inputs.Count > 0;

    /// <summary>
    /// The inputs are listed but none has a value: the game takes no MQTT input, whatever is written. This is so after
    /// a client wrote while the game's AI driver was driving, until a new client connects (measured 2026-12-28, INT6).
    /// </summary>
    public bool InputsDetached => HasInputs && Inputs.All(i => string.IsNullOrEmpty(i.RawValue));
}
