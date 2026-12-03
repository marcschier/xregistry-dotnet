// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

internal static class CapturedVersionOrdering
{
    internal readonly record struct Version(string Id, string Ancestor, JsonElement Value);

    internal static bool? Sticky(JsonElement meta, RegistryResourceDefinition definition)
    {
        if (!meta.TryGetProperty("defaultversionsticky", out var value)) { return null; }
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw FederationJson.Invalid("A captured defaultversionsticky must be Boolean when present.");
        }
        var sticky = value.GetBoolean();
        if (definition.MaxVersions == 1 && sticky)
        {
            throw FederationJson.Invalid("A one-Version Resource cannot have a sticky default.");
        }
        return sticky;
    }

    internal static void Validate(IReadOnlyList<Version> versions, RegistryResourceDefinition definition,
        string defaultId, bool? sticky, FederationReadBudget budget, CancellationToken token)
    {
        var byId = new Dictionary<string, Version>(versions.Count, StringComparer.Ordinal);
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        var semantic = new Dictionary<string, SemanticVersion>(StringComparer.Ordinal);
        var timestamps = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var version in versions)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            byId.Add(version.Id, version);
            if (version.Ancestor != version.Id &&
                !ancestors.Add(version.Ancestor) && definition.VersionMode != "manual")
            {
                throw FederationJson.Invalid("The captured Version mode requires a single ancestry chain.");
            }

            if (definition.VersionMode == "semver")
            {
                budget.ChargeWork(version.Id.Length);
                if (!SemanticVersion.TryParse(version.Id, out var parsed))
                {
                    throw FederationJson.Invalid("A captured Version ID is not a Semantic Version 2.0.0 value.");
                }
                semantic.Add(version.Id, parsed);
            }
            else if (definition.VersionMode is "createdat" or "modifiedat")
            {
                timestamps.Add(version.Id, Timestamp(version.Value, definition.VersionMode, budget));
            }
        }

        if (definition.VersionMode != "manual")
        {
            foreach (var version in versions)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (version.Id == version.Ancestor) { continue; }
                var previous = byId[version.Ancestor];
                var order = definition.VersionMode == "semver"
                    ? semantic[previous.Id].CompareTo(semantic[version.Id])
                    : CompareTime(previous.Id, timestamps[previous.Id], version.Id, timestamps[version.Id]);
                if (order > 0)
                {
                    throw FederationJson.Invalid("Captured Version ancestry contradicts its model's versionmode.");
                }
            }
        }

        if (sticky != false) { return; }
        Version? newest = null;
        string? newestTime = null;
        foreach (var version in versions)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (ancestors.Contains(version.Id)) { continue; }
            if (newest is null)
            {
                newest = version;
                continue;
            }
            newestTime ??= Timestamp(newest.Value.Value, "createdat", budget);
            var candidateTime = Timestamp(version.Value, "createdat", budget);
            if (CompareTime(newest.Value.Id, newestTime, version.Id, candidateTime) < 0)
            {
                newest = version;
                newestTime = candidateTime;
            }
        }
        if (newest is null || newest.Value.Id != defaultId)
        {
            throw FederationJson.Invalid("A non-sticky captured default must identify the newest leaf Version.");
        }
    }

    private static string Timestamp(JsonElement version, string name, FederationReadBudget budget)
    {
        if (!version.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw FederationJson.Invalid($"A captured Version requires a valid {name} timestamp for ordering.");
        }
        var text = value.GetString()!;
        budget.ChargeWork(text.Length);
        if (!ScalarValues.TryTimestamp(text, out var normalized))
        {
            throw FederationJson.Invalid($"A captured Version requires a valid {name} timestamp for ordering.");
        }
        return normalized;
    }

    private static int CompareTime(string firstId, string firstTime, string secondId, string secondTime)
    {
        var order = ScalarValues.CompareTimestamps(firstTime, secondTime);
        return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(firstId, secondId);
    }
}
