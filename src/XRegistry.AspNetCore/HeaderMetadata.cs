// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Microsoft.AspNetCore.Http;
using XRegistry.Http;
using XRegistry.Server;

namespace XRegistry.AspNetCore;

internal static class HeaderMetadata
{
    internal static IReadOnlyList<KeyValuePair<string, IReadOnlyList<string?>>> Fields(IHeaderDictionary headers, RegistryResourceDefinition resource)
    {
        var contentTypeDiscriminator = resource.Attributes.TryGetValue("contenttype", out var definition) && definition.IfValues.Count != 0;
        return headers.Where(header => header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase) ||
                contentTypeDiscriminator && header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            .Select(static header => new KeyValuePair<string, IReadOnlyList<string?>>(header.Key, header.Value.ToArray()))
            .ToArray();
    }

    internal static void Encode(RegistryResult result, Dictionary<string, string> headers, int maxBytes)
    {
        var metadata = RegistryHeaderMetadata.Encode(result.Metadata!, result.ResourceDefinition!,
            RegistryHeaderMetadataDirection.Response,
            new() { MaxHeaderBytes = maxBytes, MaxHeaderCount = maxBytes }, result.Path.EscapedPath);
        foreach (var header in metadata)
        {
            headers.Add(header.Key, header.Value);
        }
    }
}
