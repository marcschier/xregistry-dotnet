// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

internal static class CapturedCapabilityValidation
{
    internal static void Validate(JsonElement capabilities, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FederationJson.RequireObject(capabilities);
        var available = FederationJson.Required(capabilities, "available");
        FederationJson.RequireObject(available);
        var availableNames = new HashSet<string>(RegistryCaseFolding.CapabilityComparer);
        foreach (var entry in available.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork((long)entry.Name.Length + 1);
            if (!availableNames.Add(entry.Name))
            {
                throw FederationJson.Invalid("Captured available metadata types must be case-insensitively unique.");
            }
            if (FederationJson.Required(entry.Value, "mutable").ValueKind != JsonValueKind.False)
            {
                throw FederationJson.Invalid("Captured view capabilities must not advertise mutations.");
            }
        }
        if (!availableNames.Contains("capabilities") || !availableNames.Contains("entities") ||
            !availableNames.Contains("model"))
        {
            throw FederationJson.Invalid("Captured available metadata must include capabilities, entities and model.");
        }

        foreach (var capability in capabilities.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork((long)capability.Name.Length + 1);
            switch (capability.Name)
            {
                case "":
                    throw FederationJson.Invalid("Captured capability names must not be empty.");
                case "pagination":
                case "shortself":
                    if (capability.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw FederationJson.Invalid($"Captured capability '{capability.Name}' must be a Boolean.");
                    }
                    break;
                case "flags":
                case "formats":
                case "ignores":
                case "specversions":
                case "versionmodes":
                    var required = capability.Name switch
                    {
                        "specversions" => "1.0-rc4",
                        "versionmodes" => "manual",
                        _ => null
                    };
                    CheckStringList(capability.Value, capability.Name, required, true, budget, cancellationToken);
                    break;
                case "mutable":
                    CheckStringList(capability.Value, capability.Name, null, true, budget, cancellationToken);
                    if (capability.Value.GetArrayLength() != 0)
                    {
                        throw FederationJson.Invalid("Captured view capabilities must not advertise mutations.");
                    }
                    break;
                case "compatibilities":
                    FederationJson.RequireObject(capability.Value);
                    var hasEnabledFormats = capabilities.TryGetProperty("formats", out var enabledFormats) &&
                        enabledFormats.ValueKind == JsonValueKind.Array && enabledFormats.GetArrayLength() > 0;
                    var formats = new HashSet<string>(RegistryCaseFolding.CapabilityComparer);
                    foreach (var entry in capability.Value.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork((long)entry.Name.Length + 1);
                        if (!hasEnabledFormats)
                        {
                            throw FederationJson.Invalid("Captured compatibility formats require enabled formats.");
                        }
                        if (!formats.Add(entry.Name))
                        {
                            throw FederationJson.Invalid("Captured compatibility formats must be case-insensitively unique.");
                        }
                        CheckStringList(entry.Value, "compatibilities." + entry.Name, null, false, budget, cancellationToken);
                    }
                    break;
                default:
                    if (capability.Value.ValueKind == JsonValueKind.Array)
                    {
                        CheckExtensionWildcard(capability.Value, capability.Name, budget, cancellationToken);
                    }
                    break;
            }
        }
        if (capabilities.TryGetProperty("compatibilities", out var compatibility))
        {
            _ = capabilities.TryGetProperty("formats", out var enabledFormats);
            foreach (var entry in compatibility.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = false;
                foreach (var format in enabledFormats.EnumerateArray())
                {
                    if (RegistryFormatPattern.Matches(entry.Name, format.GetString()!, budget.ChargeWork,
                        cancellationToken))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    throw FederationJson.Invalid(
                        $"Captured compatibility format '{entry.Name}' does not match an enabled format.");
                }
            }
        }
        _ = FederationCapabilities.GetResolutionOwner(capabilities);
    }

    private static void CheckExtensionWildcard(JsonElement value, string name, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        var stringsOnly = true;
        var hasWildcard = false;
        foreach (var item in value.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString()!;
                budget.ChargeWork((long)text.Length + 1);
                hasWildcard |= text == "*";
            }
            else
            {
                budget.ChargeWork();
                stringsOnly = false;
            }
        }
        if (stringsOnly && hasWildcard)
        {
            throw FederationJson.Invalid($"Captured capability '{name}' must not contain the request wildcard.");
        }
    }

    private static void CheckStringList(JsonElement value, string name, string? required, bool rejectWildcard,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw FederationJson.Invalid($"Captured capability '{name}' must be an array of strings.");
        }
        var found = required is null;
        foreach (var item in value.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.ValueKind != JsonValueKind.String)
            {
                throw FederationJson.Invalid($"Captured capability '{name}' must contain only strings.");
            }
            var text = item.GetString()!;
            budget.ChargeWork((long)text.Length + 1);
            if (name == "formats" && text.Length == 0)
            {
                throw FederationJson.Invalid("Captured format values must not be empty.");
            }
            if (rejectWildcard && text == "*")
            {
                throw FederationJson.Invalid($"Captured capability '{name}' must not contain the request wildcard.");
            }
            found |= RegistryCaseFolding.CapabilityComparer.Equals(text, required);
        }
        if (!found)
        {
            throw FederationJson.Invalid($"Captured capability '{name}' must include '{required}'.");
        }
    }
}
