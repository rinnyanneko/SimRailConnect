// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace SimRailConnect.Mqtt.Protocol;

/// <summary>Parses the JSON string carried by request_topics_response.</summary>
public static class CatalogParser
{
    /// <summary>Returns null when the JSON is malformed or not an object.</summary>
    public static Catalog? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return new Catalog(ReadSection(doc.RootElement, "Inputs"), ReadSection(doc.RootElement, "Outputs"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<CatalogEntry> ReadSection(JsonElement root, string name)
    {
        var list = new List<CatalogEntry>();
        if (!root.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var topic = GetString(item, "Topic");
            if (topic is null) continue;
            var type = GetString(item, "Type") ?? "";
            var raw = GetString(item, "CurrentValue");
            float? value = null;
            // "NaN", "Infinity" and overflowing numbers parse but are not usable values: unknown, never a number.
            if (raw is not null &&
                float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) &&
                float.IsFinite(f))
                value = f;
            list.Add(new CatalogEntry(topic, type, value, raw));
        }
        return list;
    }

    private static string? GetString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.GetRawText(),
            _ => null,
        };
    }
}
