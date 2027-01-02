// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 rinnyanneko

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SimRailConnect.Mqtt.Profiles;

/// <summary>Loads built-in (embedded) and external vehicle profiles.</summary>
public static class ProfileLoader
{
    private const string ResourcePrefix = "SimRailConnect.Mqtt.Profiles.";
    private const string GeneralResource = ResourcePrefix + "general.json";
    private const string CommentKey = "$comment";

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RequireConstructorParameters } },
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>Loads the embedded general.json.</summary>
    public static VehicleProfile LoadGeneral() => Parse(ReadResource(GeneralResource), "general.json");

    /// <summary>
    /// Loads the embedded vehicle profiles plus every *.json in <paramref name="extraDirectory"/>.
    /// An external profile replaces a built-in one with the same id.
    /// </summary>
    /// <exception cref="ProfileValidationException">A profile is malformed or invalid.</exception>
    /// <exception cref="DirectoryNotFoundException"><paramref name="extraDirectory"/> does not exist.</exception>
    public static IReadOnlyList<VehicleProfile> LoadVehicles(string? extraDirectory)
    {
        var result = new List<VehicleProfile>();
        var names = typeof(ProfileLoader).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && n != GeneralResource)
            .OrderBy(n => n, StringComparer.Ordinal);
        foreach (var name in names)
            AddOrReplace(result, Parse(ReadResource(name), name.Substring(ResourcePrefix.Length)));

        if (extraDirectory is not null)
        {
            if (!Directory.Exists(extraDirectory))
                throw new DirectoryNotFoundException($"Profile directory not found: {extraDirectory}");
            foreach (var file in Directory.GetFiles(extraDirectory, "*.json").OrderBy(f => f, StringComparer.Ordinal))
                AddOrReplace(result, Parse(File.ReadAllText(file), file));
        }

        return result;
    }

    /// <summary>Parses and validates one profile.</summary>
    /// <exception cref="ProfileValidationException">The JSON is malformed or fails validation.</exception>
    public static VehicleProfile Parse(string json, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(sourceName);

        JsonNode? node;
        try
        {
            // The deserializer would silently keep the last of two equal keys; a profile with one is a mistake.
            using (var doc = JsonDocument.Parse(json, DocumentOptions))
                RejectDuplicateKeys(doc.RootElement, "", sourceName);
            node = JsonNode.Parse(json, documentOptions: DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new ProfileValidationException(sourceName, "", ex.Message);
        }

        if (node is not JsonObject root)
            throw new ProfileValidationException(sourceName, "", "profile must be a JSON object");

        VehicleProfile? profile;
        try
        {
            // JsonObject builds its dictionary lazily: a duplicate key surfaces here (or while deserializing) as ArgumentException.
            root.Remove("$schema");
            RemoveComments(root, "", sourceName);
            profile = root.Deserialize<VehicleProfile>(SerializerOptions);
        }
        catch (ArgumentException ex)
        {
            throw new ProfileValidationException(sourceName, "", $"duplicate or invalid property: {ex.Message}");
        }
        catch (JsonException ex)
        {
            throw new ProfileValidationException(sourceName, TrimPath(ex.Path), ex.Message);
        }
        catch (NotSupportedException ex)
        {
            // Missing or misplaced "kind" discriminator on an abstract type ends up here.
            throw new ProfileValidationException(sourceName, "", ex.Message);
        }

        if (profile is null)
            throw new ProfileValidationException(sourceName, "", "profile must be a JSON object");

        profile = Normalize(profile);
        ProfileValidator.Validate(profile, sourceName);
        return profile;
    }

    // Collections are optional in JSON; absent means empty. System.Text.Json on net8.0 leaves them null.
    private static VehicleProfile Normalize(VehicleProfile p)
    {
        var c = p.Commands ?? CommandMap.Empty;
        return p with
        {
            Designations = p.Designations ?? [],
            TopicPrefixes = p.TopicPrefixes ?? [],
            Readings = p.Readings ?? new Dictionary<string, ReadingMap>(),
            Handles = p.Handles ?? new Dictionary<string, HandleDef>(),
            Commands = c with
            {
                Traction = c.Traction ?? [],
                Brake = c.Brake ?? [],
                EmergencyRecovery = c.EmergencyRecovery ?? [],
            },
        };
    }

    // net8.0 System.Text.Json fills a missing constructor argument with default(T), so a missing
    // number would silently load as 0. Mark every non-nullable, non-collection constructor parameter
    // without a default value as required. Optional by design: collections (absent = empty),
    // nullable members, parameters with defaults (scale, offset, resolution), commands and rounding.
    private static void RequireConstructorParameters(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object || typeInfo.Type.Namespace != typeof(VehicleProfile).Namespace)
            return;
        var ctor = typeInfo.Type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        if (ctor is null) return;
        var nullability = new NullabilityInfoContext();
        foreach (var parameter in ctor.GetParameters())
        {
            if (parameter.HasDefaultValue || IsOptionalType(parameter.ParameterType)) continue;
            if (nullability.Create(parameter).WriteState != NullabilityState.NotNull) continue;
            var property = typeInfo.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (property is not null) property.IsRequired = true;
        }
    }

    private static bool IsOptionalType(Type type) =>
        type == typeof(CommandMap)
        || type == typeof(PositionRounding)
        || (type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type));

    private static void AddOrReplace(List<VehicleProfile> list, VehicleProfile profile)
    {
        var index = list.FindIndex(v => string.Equals(v.Id, profile.Id, StringComparison.Ordinal));
        if (index >= 0) list[index] = profile;
        else list.Add(profile);
    }

    private static void RejectDuplicateKeys(JsonElement element, string path, string sourceName)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    var childPath = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
                    if (!seen.Add(property.Name))
                        throw new ProfileValidationException(sourceName, childPath, $"duplicate property '{property.Name}'");
                    RejectDuplicateKeys(property.Value, childPath, sourceName);
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                    RejectDuplicateKeys(item, $"{path}[{i++}]", sourceName);
                break;
        }
    }

    /// <summary>
    /// Strips "$comment" (a free-text note, e.g. where a value was measured) from every object, at any depth.
    /// The value must be a string; anything else is a mistake and is rejected.
    /// </summary>
    private static void RemoveComments(JsonNode? node, string path, string sourceName)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj.TryGetPropertyValue(CommentKey, out var comment))
                {
                    if (comment is not JsonValue v || v.GetValueKind() != JsonValueKind.String)
                    {
                        var commentPath = path.Length == 0 ? CommentKey : $"{path}.{CommentKey}";
                        throw new ProfileValidationException(sourceName, commentPath, "$comment must be a string");
                    }
                    obj.Remove(CommentKey);
                }
                foreach (var (key, child) in obj)
                    RemoveComments(child, path.Length == 0 ? key : $"{path}.{key}", sourceName);
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    RemoveComments(array[i], $"{path}[{i}]", sourceName);
                break;
        }
    }

    private static string TrimPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path == "$") return "";
        return path.StartsWith("$.", StringComparison.Ordinal) ? path.Substring(2) : path;
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(ProfileLoader).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded profile resource not found: {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
