// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Federation;

internal sealed record MqttCapabilityProjection(bool HasPager, bool HasUnpagedCollectionReads,
    bool HasModelSourceMutation, bool HasCapabilityMutations, bool HasCollectionMutations)
{
    internal RegistryJson Project(RegistryJson core, bool offered, RegistryJsonLimits limits)
    {
        var profile = JsonNode.Parse(core.RootElement.GetRawText())!.AsObject();
        if (offered)
        {
            FilterFlags(profile["flags"]?["enum"] as JsonArray, HasPager, HasPager || HasCollectionMutations);
            if (!HasPager) { SetOfferedValues(profile, "pagination", JsonValue.Create(false)); }
            SetOfferedValues(profile, "shortself", JsonValue.Create(false));
            SetOfferedValues(profile, "mutable");
            if (profile["available"]?["attributes"] is JsonObject available)
            {
                foreach (var service in available.Where(entry => !CanMutate(entry.Key)))
                {
                    if (service.Value?["attributes"]?["mutable"] is JsonObject mutability)
                    {
                        mutability["enum"] = new JsonArray(JsonValue.Create(false));
                    }
                }
            }
        }
        else
        {
            var pagination = HasPager && profile["pagination"] is JsonValue active && active.TryGetValue<bool>(out var enabled) && enabled;
            FilterFlags(profile["flags"] as JsonArray, pagination,
                pagination || HasCollectionMutations || (HasPager && HasUnpagedCollectionReads));
            profile["pagination"] = pagination;
            profile["shortself"] = false;
            profile["mutable"] = new JsonArray();
            if (profile["available"] is JsonObject available)
            {
                foreach (var service in available.Where(entry => !CanMutate(entry.Key)))
                {
                    if (service.Value is JsonObject metadata) { metadata["mutable"] = false; }
                }
            }
        }
        return RegistryJson.Parse(profile.ToJsonString(), limits);
    }

    private static readonly string[] s_nativeFlags =
        ["binary", "collections", "doc", "epoch", "filter", "ignore", "inline", "limit", "setdefaultversionid", "sort", "specversion"];

    internal RegistryJson PrepareMutation(JsonElement body, RegistryJsonLimits limits)
    {
        if (body.TryGetProperty("shortself", out var shortSelf) && shortSelf.ValueKind == JsonValueKind.True)
        {
            throw Unsupported("shortself");
        }
        if (!HasPager && body.TryGetProperty("pagination", out var page) && page.ValueKind == JsonValueKind.True)
        {
            throw Unsupported("pagination");
        }
        if (body.TryGetProperty("mutable", out var mutableFields) && mutableFields.ValueKind == JsonValueKind.Array &&
            mutableFields.GetArrayLength() > 0)
        {
            throw Unsupported("mutable");
        }
        var wildcard = false;
        var documentIndex = -1;
        if (body.TryGetProperty("flags", out var flags) && flags.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<string>(RegistryCaseFolding.CapabilityComparer);
            var duplicate = false;
            var index = -1;
            foreach (var flag in flags.EnumerateArray())
            {
                index++;
                if (flag.ValueKind != JsonValueKind.String) { continue; }
                var name = flag.GetString()!;
                if (name == "*")
                {
                    if (flags.GetArrayLength() != 1)
                    {
                        throw new RegistryException(new("capability_wildcard", "/capabilities/flags",
                            "A capability wildcard cannot be combined with other values."));
                    }
                    wildcard = true;
                }
                else if (!IsSupportedFlag(name.ToLowerInvariant(), HasPager, HasPager || HasCollectionMutations))
                {
                    throw Unsupported("flags");
                }
                else if (!seen.Add(name))
                {
                    duplicate = true;
                }
                else if (seen.Comparer.Equals(name, "doc"))
                {
                    documentIndex = index;
                }
            }
            if (duplicate)
            {
                throw new RegistryException(new("capability_value", "/capabilities/flags",
                    "Capability values must be case-insensitively unique."));
            }
        }
        if (body.TryGetProperty("available", out var available) && available.ValueKind == JsonValueKind.Object)
        {
            foreach (var service in available.EnumerateObject())
            {
                if (!CanMutate(service.Name.ToLowerInvariant()) && service.Value.ValueKind == JsonValueKind.Object &&
                    service.Value.TryGetProperty("mutable", out var mutable) && mutable.ValueKind == JsonValueKind.True)
                {
                    throw Unsupported("available." + service.Name);
                }
            }
        }
        if (!wildcard && documentIndex < 0)
        {
            return RegistryJson.FromElement(body, limits);
        }
        var input = JsonNode.Parse(body.GetRawText())!.AsObject();
        if (wildcard)
        {
            input["flags"] = new JsonArray(s_nativeFlags.Where(flag => flag != "doc" &&
                IsSupportedFlag(flag, HasPager, HasPager || HasCollectionMutations))
                .Select(static flag => (JsonNode?)JsonValue.Create(flag)).ToArray());
        }
        else
        {
            input["flags"]!.AsArray().RemoveAt(documentIndex);
        }
        return RegistryJson.Parse(input.ToJsonString(), limits);
    }

    private bool CanMutate(string name) => name == "entities" || name == "modelsource" && HasModelSourceMutation ||
        name == "capabilities" && HasCapabilityMutations;

    private static RegistryException Unsupported(string field) => new(new("capability_error", "/capabilities",
        "The requested capability is not offered by this MQTT binding: " + field));

    private static bool IsSupportedFlag(string flag, bool pagination, bool queryReads) =>
        flag is "doc" or "binary" or "collections" or "epoch" or "filter" or "ignore" or "inline" or "setdefaultversionid" or "specversion" ||
        queryReads && flag == "sort" || pagination && flag == "limit";

    private static void FilterFlags(JsonArray? flags, bool pagination, bool queryReads)
    {
        if (flags is null) { return; }
        for (var index = flags.Count - 1; index >= 0; index--)
        {
            if (flags[index] is not JsonValue value || !value.TryGetValue<string>(out var name))
            {
                throw FederationJson.Invalid("A Core capability flag must be a string.");
            }
            if (!IsSupportedFlag(name.ToLowerInvariant(), pagination, queryReads))
            {
                flags.RemoveAt(index);
            }
        }
        if (!flags.Any(static flag => flag!.GetValue<string>() == "doc")) { flags.Add((JsonNode)JsonValue.Create("doc")!); }
    }

    private static void SetOfferedValues(JsonObject profile, string key, params JsonNode?[] values)
    {
        if (profile[key] is JsonObject attribute) { attribute["enum"] = new JsonArray(values); }
    }
}
