// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.IO;
using System.Text.Json;
using SimRailConnect.Mqtt.Protocol;

namespace SimRailConnect.Mqtt.Tests;

/// <summary>Shared helpers for reading recorded fixtures.</summary>
internal static class Fixtures
{
    public static string PathOf(string fileName) => Path.Combine(AppContext.BaseDirectory, "fixtures", fileName);

    /// <summary>Returns the value string of the first request_topics_response line.</summary>
    public static string LoadCatalogJson(string fileName)
    {
        foreach (var line in File.ReadLines(PathOf(fileName)))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("topic", out var t) && t.GetString() == "request_topics_response")
                return doc.RootElement.GetProperty("value").GetString()!;
        }
        throw new InvalidOperationException("catalog line not found");
    }

    public static Catalog LoadCatalog(string fileName) =>
        CatalogParser.Parse(LoadCatalogJson(fileName)) ?? throw new InvalidOperationException("catalog did not parse");
}
