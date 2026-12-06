// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Server;

internal sealed record RegistryDeploymentOwner(string Registry, string Grant);

internal sealed record RegistryDeploymentOwnership(RegistryDeploymentOwner Owner, string Incarnation)
{
    internal static RegistryDeploymentOwnership? Read(JsonElement envelope)
    {
        if (!envelope.TryGetProperty("deployment", out var entry)) { return null; }
        return new(new(Required("registry"), Required("grant")), Required("incarnation"));

        string Required(string name) => entry.GetProperty(name).GetString() ??
            throw new InvalidDataException("A persisted deployment owner field is missing.");
    }

    internal JsonObject ToJson() => new()
    {
        ["registry"] = Owner.Registry,
        ["grant"] = Owner.Grant,
        ["incarnation"] = Incarnation
    };
}

// Created by the trusted deployment binding after evaluating grant, ownership and precondition evidence.
internal sealed record RegistryDeploymentCommit(long Generation, string StageId, RegistryPath Target,
    bool Create, bool HasDocument, RegistryDeploymentOwner Owner, DateTimeOffset Expires, TimeProvider Clock)
{
    internal const string StageCollection = "$deploy-stages";
    internal string StageKey => StageCollection + "/" + StageId;
    internal DateTimeOffset? PreconditionExpires { get; init; }

    internal void CheckExpiry()
    {
        var now = Clock.GetUtcNow();
        if (now >= Expires)
        {
            throw ServerErrors.Create("stage_not_found", Target.EscapedPath, "The deployment stage is no longer live.");
        }
        if (PreconditionExpires is { } expires && now >= expires)
        {
            throw ServerErrors.Create("stale_precondition", Target.EscapedPath, "The deployment token expired before publication.");
        }
    }
}
