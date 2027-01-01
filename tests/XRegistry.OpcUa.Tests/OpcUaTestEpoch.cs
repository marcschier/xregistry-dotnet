// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using XRegistry.Server;

namespace XRegistry.OpcUa.Tests;

internal static class OpcUaTestEpoch
{
    internal static async Task SetAsync(InMemoryRegistryPersistence store, string key, uint value)
    {
        using var snapshot = await store.ReadSnapshotAsync();
        var record = JsonNode.Parse(snapshot.Find(key)!.Metadata.RootElement.GetRawText())!;
        record["attributes"]!["epoch"] = value;
        using var commit = await store.PrepareAsync(snapshot.Generation,
            [RegistryMutation.Put(key, RegistryJson.Parse(record.ToJsonString()))]);
        await commit.CommitAsync();
    }
}
