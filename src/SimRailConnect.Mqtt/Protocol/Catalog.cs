// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System.Collections.Generic;

namespace SimRailConnect.Mqtt.Protocol;

/// <summary>One topic advertised by the request_topics response.</summary>
public sealed record CatalogEntry(string Topic, string Type, float? CurrentValue, string? RawValue);

/// <summary>The parsed request_topics catalog.</summary>
public sealed record Catalog(IReadOnlyList<CatalogEntry> Inputs, IReadOnlyList<CatalogEntry> Outputs)
{
    public bool HasInputs => Inputs.Count > 0;
}
