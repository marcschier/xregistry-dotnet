// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text.Json;

namespace XRegistry.Client;

public sealed partial class XRegistryHttpClient
{
    /// <summary>Reads one explicitly selected discovery endpoint without following its advertised Registry URLs.</summary>
    /// <remarks>
    /// Registry and host discovery are separate requests. An unavailable endpoint is an error, not an empty result
    /// or permission to retry another location. Host discovery invokes the credential provider for the host-wide
    /// discovery URI; the provider can decline or reject credentials for that path.
    /// </remarks>
    public async ValueTask<RegistryDiscovery> DiscoverAsync(
        RegistryDiscoveryLocation location = RegistryDiscoveryLocation.Registry,
        int maxRegistries = 1024,
        CancellationToken cancellationToken = default) =>
        (await ReadDiscoveryAsync(location, maxRegistries, allowMissing: false, cancellationToken).ConfigureAwait(false))!;

    /// <summary>Probes both discovery locations without following any advertised Registry URL.</summary>
    /// <remarks>
    /// Probes Registry discovery first, then host discovery. HTTP 404 yields a null result for that
    /// location, distinct from a successful empty advertisement. Other errors stop discovery and
    /// propagate. The entry limit applies separately to each location, and the credential provider
    /// can reject either request.
    /// </remarks>
    public async ValueTask<(RegistryDiscovery? Registry, RegistryDiscovery? Host)> DiscoverBothAsync(
        int maxRegistries = 1024, CancellationToken cancellationToken = default)
    {
        var registry = await ReadDiscoveryAsync(RegistryDiscoveryLocation.Registry, maxRegistries,
            allowMissing: true, cancellationToken).ConfigureAwait(false);
        var host = await ReadDiscoveryAsync(RegistryDiscoveryLocation.Host, maxRegistries,
            allowMissing: true, cancellationToken).ConfigureAwait(false);
        return (registry, host);
    }

    private async ValueTask<RegistryDiscovery?> ReadDiscoveryAsync(RegistryDiscoveryLocation location,
        int maxRegistries, bool allowMissing, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRegistries);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRegistries, 65536);
        var uri = location switch
        {
            RegistryDiscoveryLocation.Registry => BuildUri(".xregistry", null),
            RegistryDiscoveryLocation.Host => new Uri(_root, "/.well-known/xregistry"),
            _ => throw new ArgumentOutOfRangeException(nameof(location))
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
        if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) { return null; }
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException("The discovery endpoint did not return HTTP 200.", null, response.StatusCode);
        }

        if (!response.TryReadContentType(out var contentType) || contentType is null ||
            !string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            contentType.CharSet is { } charset &&
                !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Discovery requires a single application/json Content-Type with UTF-8 encoding.");
        }

        using var metadata = await response.ReadMetadataAsync(cancellationToken).ConfigureAwait(false);
        if (metadata.RootElement.ValueKind != JsonValueKind.Object ||
            !metadata.RootElement.TryGetProperty("registries", out var entries) ||
            entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > maxRegistries)
        {
            throw new InvalidDataException("Discovery requires a bounded registries array.");
        }

        var result = new Uri[entries.GetArrayLength()];
        var index = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(entry.GetString(), UriKind.Absolute, out var registry) ||
                !registry.IsWellFormedOriginalString() ||
                DocumentUriReference.HasAuthoredUserInfo(registry.OriginalString))
            {
                throw new InvalidDataException("Each discovery advertisement must be an absolute Registry URL without user information.");
            }

            result[index++] = registry;
        }

        return new RegistryDiscovery(uri, result);
    }
}
