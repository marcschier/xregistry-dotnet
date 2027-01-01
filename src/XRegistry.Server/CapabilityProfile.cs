// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Server;

internal sealed class CapabilityProfile
{
    private static IEqualityComparer<string> TokenComparer => RegistryCaseFolding.CapabilityComparer;

    internal CapabilityProfile(RegistryJson metadata, string revision)
    {
        Metadata = metadata;
        Revision = revision;
        var root = metadata.RootElement;
        Available = root.GetProperty("available").EnumerateObject().ToFrozenDictionary(
            static property => property.Name, static property => property.Value.GetProperty("mutable").GetBoolean(),
            TokenComparer);
        Flags = Strings(root, "flags");
        Ignores = Strings(root, "ignores");
        Formats = Strings(root, "formats");
        VersionModes = Strings(root, "versionmodes");
        Pagination = root.GetProperty("pagination").GetBoolean();
        ShortSelf = root.GetProperty("shortself").GetBoolean();
        Compatibilities = root.GetProperty("compatibilities").EnumerateObject().ToFrozenDictionary(
            static property => property.Name,
            static property => (IReadOnlySet<string>)property.Value.EnumerateArray().Select(static value => value.GetString()!)
                .ToFrozenSet(TokenComparer),
            TokenComparer);
    }

    internal RegistryJson Metadata { get; }
    internal string Revision { get; }
    internal FrozenDictionary<string, bool> Available { get; }
    internal FrozenSet<string> Flags { get; }
    internal FrozenSet<string> Ignores { get; }
    internal FrozenSet<string> Formats { get; }
    internal FrozenSet<string> VersionModes { get; }
    internal FrozenDictionary<string, IReadOnlySet<string>> Compatibilities { get; }
    internal bool Pagination { get; }
    internal bool ShortSelf { get; }
    internal bool Mutable(string name) => Available.TryGetValue(name, out var mutable) && mutable;
    internal bool Has(string name) => Available.ContainsKey(name);
    internal bool Compatibility(string format, string mode, Action<long> spend, CancellationToken cancellationToken)
    {
        bool HasMode(IReadOnlySet<string> modes)
        {
            spend((long)mode.Length + 1);
            return modes.Contains(mode);
        }

        return Compatibilities.Any(entry =>
            RegistryFormatPattern.Matches(entry.Key, format, spend, cancellationToken) && HasMode(entry.Value));
    }

    internal static CapabilityProfile Update(CapabilityProfile previous, RegistryJson defaults, JsonObject? input,
        bool patch, bool shortSelfSupported, RegistryJsonLimits limits, int maxWork, CancellationToken cancellationToken)
    {
        var work = 0L;
        void Spend(long count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count > maxWork - work)
            {
                throw Error("operation_limit", "The capability-validation work budget is exhausted.");
            }

            work += count;
        }

        var baseValues = ServerJson.Object(defaults);
        var result = patch && input is not null ? ServerJson.Object(previous.Metadata) : (JsonObject)baseValues.DeepClone();
        if (!patch && input is not null)
        {
            result["available"] = new JsonObject
            {
                ["capabilities"] = new JsonObject { ["mutable"] = false },
                ["entities"] = new JsonObject { ["mutable"] = true },
                ["model"] = new JsonObject { ["mutable"] = false }
            };
            result["compatibilities"] = new JsonObject();
            result["flags"] = new JsonArray();
            result["formats"] = new JsonArray();
            result["ignores"] = new JsonArray();
        }
        if (input is not null)
        {
            foreach (var property in input)
            {
                Spend(1);
                if (!baseValues.ContainsKey(property.Key))
                {
                    throw Error("capability_unknown", "The capability is not offered.", ("field", property.Key));
                }

                result[property.Key] = (property.Value ?? baseValues[property.Key])?.DeepClone();
            }
        }

        var offered = defaults.RootElement;
        var flagChoices = offered.GetProperty("flags").EnumerateArray()
            .Select(static item => item.GetString()!).Append("limit").ToArray();
        foreach (var name in new[] { "flags", "formats", "ignores", "mutable", "specversions", "versionmodes" })
        {
            result[name] = name == "flags"
                ? NormalizeList(result[name], flagChoices, name, Spend)
                : NormalizeList(result[name], offered.GetProperty(name), name, Spend);
        }

        RequireMember(result["specversions"]!.AsArray(), "1.0-rc4", "specversions");
        RequireMember(result["versionmodes"]!.AsArray(), "manual", "versionmodes");
        if (result["events"] is not JsonObject { Count: 0 })
        {
            throw ValueError("events", result["events"], "{}", "The events capability requires an empty object.");
        }
        foreach (var name in new[] { "pagination", "shortself" })
        {
            if (result[name] is not JsonValue value || !value.TryGetValue<bool>(out var enabled))
            {
                throw ValueError(name, result[name], "false, true", "The capability requires a JSON boolean.");
            }

            if (name == "shortself" && enabled && !shortSelfSupported)
            {
                throw Error("capability_error", "The configured PublicRoot cannot support a dollar-free shortself URL.");
            }
        }

        var flags = result["flags"]!.AsArray();
        if (result["pagination"]!.GetValue<bool>())
        {
            if (!flags.Any(static flag => TokenComparer.Equals(flag!.GetValue<string>(), "limit")))
            {
                flags.Add((JsonNode?)JsonValue.Create("limit"));
            }
        }
        else
        {
            for (var index = flags.Count - 1; index >= 0; index--)
            {
                if (TokenComparer.Equals(flags[index]!.GetValue<string>(), "limit"))
                {
                    flags.RemoveAt(index);
                }
            }
        }

        var available = result["available"] as JsonObject ?? throw ValueError("available", result["available"], "object", "available must be an object.");
        var normalized = new JsonObject();
        foreach (var entry in available)
        {
            Spend(baseValues["available"]!.AsObject().Count + 1);
            var name = baseValues["available"]!.AsObject().Select(static pair => pair.Key)
                .FirstOrDefault(name => TokenComparer.Equals(name, entry.Key));
            if (name is null || normalized.ContainsKey(name))
            {
                throw ValueError("available", JsonValue.Create(entry.Key), string.Join(", ", baseValues["available"]!.AsObject().Select(static item => item.Key)),
                    "An available metadata type is unknown or duplicated.");
            }

            if (entry.Value is not JsonObject fields || fields.Count != 1 ||
                fields["mutable"] is not JsonValue mutableValue || !mutableValue.TryGetValue<bool>(out var mutable))
            {
                throw ValueError("available." + entry.Key, entry.Value, "{\"mutable\":false}, {\"mutable\":true}",
                    "Each available entry must contain exactly a mutable boolean.");
            }

            var upper = baseValues["available"]![name]!["mutable"]!.GetValue<bool>();
            if (mutable && !upper)
            {
                throw Error("capability_error", "The requested metadata mutability is not offered: " + name);
            }

            normalized[name] = new JsonObject { ["mutable"] = mutable };
        }

        foreach (var required in new[] { "capabilities", "entities", "model" })
        {
            if (!normalized.ContainsKey(required))
            {
                throw Error("capability_missing_value", "available must retain its mandatory metadata types.", ("name", "available"), ("value", required));
            }
        }

        result["available"] = normalized;
        var formatNames = result["formats"]!.AsArray().Select(static value => value!.GetValue<string>()).ToArray();
        var enabledFormats = new Dictionary<string, string>(TokenComparer);
        foreach (var format in formatNames)
        {
            Spend(1L + format.Length);
            enabledFormats.TryAdd(format, format);
        }
        var combinations = result["compatibilities"] as JsonObject ??
            throw ValueError("compatibilities", result["compatibilities"], "object", "compatibilities must be an object.");
        var compatibility = new JsonObject();
        var offeredCompatibility = offered.GetProperty("compatibilities");
        Dictionary<string, List<JsonElement>>? exactOffers = new(TokenComparer);
        foreach (var entry in offeredCompatibility.EnumerateObject())
        {
            Spend(1L + entry.Name.Length);
            if (entry.Name.Contains('*', StringComparison.Ordinal))
            {
                exactOffers = null;
                break;
            }
            if (!exactOffers.TryGetValue(entry.Name, out var matches))
            {
                exactOffers.Add(entry.Name, matches = []);
            }
            matches.Add(entry.Value);
        }
        var offeredModes = new Dictionary<string, string[]>(TokenComparer);
        var selectedModes = new Dictionary<string, (JsonArray Values, HashSet<string> Seen)>(TokenComparer);
        string[] OfferedModes(string format)
        {
            if (offeredModes.TryGetValue(format, out var cached))
            {
                return cached;
            }

            var matches = false;
            var modes = new List<string>();
            var seen = new HashSet<string>(TokenComparer);
            if (exactOffers is { } indexed)
            {
                Spend(1L + format.Length);
                if (indexed.TryGetValue(format, out var matchingOffers))
                {
                    matches = true;
                    foreach (var offer in matchingOffers) { AddModes(offer); }
                }
            }
            else
            {
                foreach (var offeredEntry in offeredCompatibility.EnumerateObject())
                {
                    if (RegistryFormatPattern.Matches(offeredEntry.Name, format, Spend, cancellationToken))
                    {
                        matches = true;
                        AddModes(offeredEntry.Value);
                    }
                }
            }

            if (!matches)
            {
                throw Error("capability_error", "No compatibility policy is offered for " + format + ".");
            }

            cached = modes.ToArray();
            offeredModes.Add(format, cached);
            return cached;

            void AddModes(JsonElement offer)
            {
                foreach (var item in offer.EnumerateArray())
                {
                    Spend(1);
                    var mode = item.GetString()!;
                    if (seen.Add(mode)) { modes.Add(mode); }
                }
            }
        }

        foreach (var entry in combinations)
        {
            Spend(1L + entry.Key.Length);
            if (entry.Key.Length == 0)
            {
                throw ValueError("compatibilities", JsonValue.Create(entry.Key), string.Join(", ", formatNames), "A compatibility format key is invalid.");
            }

            string[] matches;
            if (entry.Key.Contains('*', StringComparison.Ordinal))
            {
                Spend(formatNames.Length);
                matches = formatNames.Where(format =>
                    RegistryFormatPattern.Matches(entry.Key, format, Spend, cancellationToken)).ToArray();
            }
            else
            {
                matches = enabledFormats.TryGetValue(entry.Key, out var enabled) ? [enabled] : [];
            }
            if (matches.Length == 0)
            {
                throw Error("capability_error", "A compatibility format is not enabled: " + entry.Key);
            }

            foreach (var format in matches)
            {
                var modes = NormalizeList(entry.Value, OfferedModes(format), "compatibilities", Spend, format);
                if (!selectedModes.TryGetValue(format, out var selected))
                {
                    selected = (new JsonArray(), new HashSet<string>(TokenComparer));
                    selectedModes.Add(format, selected);
                    compatibility[format] = selected.Values;
                }

                foreach (var item in modes)
                {
                    Spend(1);
                    var mode = item!.GetValue<string>();
                    if (selected.Seen.Add(mode))
                    {
                        selected.Values.Add((JsonNode?)JsonValue.Create(mode));
                    }
                }
            }
        }

        result["compatibilities"] = compatibility;
        return new(ServerJson.Own(result, limits), Guid.NewGuid().ToString("N"));
    }

    private static JsonArray NormalizeList(JsonNode? value, JsonElement offered, string name, Action<long> spend)
    {
        return NormalizeList(value, offered.EnumerateArray().Select(static item => item.GetString()!).ToArray(), name, spend);
    }

    private static JsonArray NormalizeList(JsonNode? value, string[] offered, string name, Action<long> spend,
        string? compatibilityFormat = null)
    {
        spend((value as JsonArray)?.Count ?? 1);
        if (value is not JsonArray array || array.Any(static item => item is not JsonValue scalar || !scalar.TryGetValue<string>(out _)))
        {
            throw ValueError(name, value, string.Join(", ", offered),
                "The capability must be an array of strings.");
        }

        var supplied = array.Select(static item => item!.GetValue<string>()).ToArray();
        if (supplied.Contains("*", StringComparer.Ordinal))
        {
            spend(offered.Length);
            if (supplied.Length != 1)
            {
                throw Error("capability_wildcard", "A capability wildcard cannot be combined with other values.", ("field", name));
            }

            return new JsonArray(offered.Select(static item => (JsonNode?)JsonValue.Create(item)).ToArray());
        }

        var seen = new HashSet<string>(TokenComparer);
        var result = new JsonArray();
        foreach (var item in supplied)
        {
            spend(offered.Length + 1);
            var canonical = offered.FirstOrDefault(choice => TokenComparer.Equals(choice, item));
            if (canonical is null)
            {
                if (compatibilityFormat is not null)
                {
                    throw Error("capability_error", "The compatibility rule " + item + " is not offered for " + compatibilityFormat + ".");
                }
                if (name == "formats")
                {
                    throw Error("capability_error", "The requested format is not offered: " + item);
                }

                throw ValueError(name, JsonValue.Create(item), string.Join(", ", offered),
                    "The capability value is not offered.");
            }

            if (!seen.Add(canonical))
            {
                throw ValueError(name, JsonValue.Create(item), string.Join(", ", offered),
                    "Capability values must be case-insensitively unique.");
            }

            result.Add((JsonNode?)JsonValue.Create(canonical));
        }

        return result;
    }

    private static void RequireMember(JsonArray values, string required, string name)
    {
        if (!values.Any(value => TokenComparer.Equals(value!.GetValue<string>(), required)))
        {
            throw Error("capability_missing_value", "The capability is missing a mandatory value.", ("name", name), ("value", required));
        }
    }

    private static FrozenSet<string> Strings(JsonElement root, string name) =>
        root.GetProperty(name).EnumerateArray().Select(static value => value.GetString()!).ToFrozenSet(TokenComparer);
    private static RegistryException Error(string code, string message, params (string Name, string Value)[] arguments) =>
        ServerErrors.With(code, "/capabilities", message, arguments);
    private static RegistryException ValueError(string name, JsonNode? value, string choices, string message) =>
        Error("capability_value", message, ("field", name),
            ("value", value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value?.ToJsonString() ?? "null"),
            ("list", choices));
}
