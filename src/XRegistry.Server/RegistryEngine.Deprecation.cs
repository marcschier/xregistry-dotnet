// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private sealed partial class Request
    {
        private void CheckRemovalPromise(Entity entity)
        {
            if (entity.Attributes["deprecated"] is JsonObject deprecated &&
                ServerJson.Text(deprecated, "removal") is { } removal &&
                ServerJson.CompareTimestamps(_now, removal) < 0)
            {
                throw ServerErrors.Create(_operation.OpcUaDeleteEpoch is null ? "bad_request" : "invalid_state", entity.Key,
                    "The entity cannot be deleted before its declared deprecation removal time.");
            }
        }
    }
}
