// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

internal static class DeploymentVersionFields
{
    internal static bool IsWritable(RegistryResourceDefinition definition, string name, DeploymentMode mode) =>
        definition.Attributes.TryGetValue(name, out var attribute) && !attribute.ReadOnly && !attribute.IsIdentifier &&
        !attribute.IsDocument && (mode == DeploymentMode.Create || !attribute.Immutable) &&
        name is not ("contenttype" or "createdat" or "modifiedat" or "ancestorid" or "versionorigin" or "wotid" or
            "xref" or "proxyurl" or "publicationid" or "publicationurl" or "publication" or "channelid" or "channelurl");

    internal static void RequireWritable(JsonElement metadata, DeploymentGrant grant, RegistryResourceDefinition definition,
        DeploymentMode mode)
    {
        if (metadata.ValueKind != JsonValueKind.Object)
        {
            throw new RegistryException(new("validation_error", "/metadata", "Deployment metadata must be an object."));
        }
        foreach (var member in metadata.EnumerateObject())
        {
            if (!grant.Scope.WritableFields.Contains(member.Name) || !IsWritable(definition, member.Name, mode))
            {
                throw new RegistryException(new("validation_error", "/metadata",
                    "Deployment metadata contains an unlisted or server-controlled Version field."));
            }
        }
    }
}
