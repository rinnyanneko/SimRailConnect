// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using SimRailConnect.Mqtt.Tests.Fakes;

namespace SimRailConnect.Mqtt.Tests.Replay;

/// <summary>Replays recorded JSONL sessions (one broker message per line) into a <see cref="FakeTransport"/>.</summary>
internal static class JsonlReplay
{
    private const string CatalogTopic = "request_topics_response";

    /// <summary>Loads the recording, skipping the probe's own outgoing lines (kind "text"); payload bytes come from "hex".</summary>
    public static IReadOnlyList<(double T, string Topic, byte[] Payload)> Load(string path)
    {
        var result = new List<(double, string, byte[])>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.GetProperty("kind").GetString() == "text") continue;
            result.Add((
                root.GetProperty("t").GetDouble(),
                root.GetProperty("topic").GetString()!,
                Convert.FromHexString(root.GetProperty("hex").GetString()!)));
        }
        return result;
    }

    /// <summary>
    /// Delivers the messages in order, advancing the fake clock by the gap between consecutive timestamps first.
    /// <paramref name="fromT"/> is the replay time already reached (0 for a fresh replay).
    /// </summary>
    public static async Task PlayAsync(
        FakeTransport t, FakeTimeProvider time, IReadOnlyList<(double T, string Topic, byte[] Payload)> msgs, double fromT = 0)
    {
        var prev = fromT;
        foreach (var m in msgs)
        {
            var gap = m.T - prev;
            if (gap > 0) time.Advance(TimeSpan.FromSeconds(gap));
            prev = Math.Max(prev, m.T);
            await t.DeliverAsync(m.Topic, m.Payload);
        }
    }

    /// <summary>
    /// Makes request_topics answer with the last recorded catalog at or before the current replay time
    /// (measured on <paramref name="time"/> from now), or nothing when none was recorded yet.
    /// </summary>
    public static void InstallCatalogReply(
        FakeTransport t, FakeTimeProvider time, IReadOnlyList<(double T, string Topic, byte[] Payload)> msgs)
    {
        var start = time.GetUtcNow();
        t.AutoReply = (topic, _) =>
        {
            if (topic != "request_topics") return null;
            var now = (time.GetUtcNow() - start).TotalSeconds;
            var last = msgs.LastOrDefault(m => m.Topic == CatalogTopic && m.T <= now);
            return last.Payload is null ? null : (CatalogTopic, last.Payload);
        };
    }
}
