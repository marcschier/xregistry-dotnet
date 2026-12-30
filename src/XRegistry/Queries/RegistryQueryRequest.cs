// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Queries;

/// <summary>Transport-independent effective query parameters over one logical target.</summary>
public sealed record RegistryQueryRequest
{
    /// <summary>Creates a query relative to a trusted, credential-free HTTP root, optionally containing a mount path.</summary>
    public RegistryQueryRequest(RegistryPath path, Uri publicRoot)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(publicRoot);
        if (!publicRoot.IsAbsoluteUri || publicRoot.Scheme is not ("http" or "https") ||
            publicRoot.UserInfo.Length != 0 || publicRoot.Query.Length != 0 || publicRoot.Fragment.Length != 0)
        {
            throw new ArgumentException("A bounded trusted HTTP root without credentials, query or fragment is required.", nameof(publicRoot));
        }
        if (DocumentUriReference.HasIpv6Scope(publicRoot))
        {
            throw new ArgumentException("Scoped IPv6 Registry roots are not supported for query navigation.", nameof(publicRoot));
        }
        if (!DocumentUriReference.TrySerializeRegistryIdentity(publicRoot, 8192, out var rootIdentity))
        {
            throw new ArgumentException("A bounded trusted HTTP root without credentials, query or fragment is required.", nameof(publicRoot));
        }

        Path = path;
        PublicRoot = publicRoot;
        PublicRootIdentity = rootIdentity.TrimEnd('/');
    }

    /// <summary>Gets the entity or direct collection target; view indicators do not change logical query facts.</summary>
    public RegistryPath Path { get; }
    /// <summary>Gets the trusted root used only for generated navigation facts and collection links.</summary>
    public Uri PublicRoot { get; }
    internal string PublicRootIdentity { get; }
    /// <summary>Gets ordered filter parameter values: commas AND expressions; separate values OR branches.</summary>
    public IReadOnlyList<string> Filters { get; init; } = [];
    /// <summary>Gets OR branches of decoded AND expressions. Literal commas are data. Do not combine with Filters.</summary>
    public IReadOnlyList<IReadOnlyList<string>> FilterGroups { get; init; } = [];
    /// <summary>Gets the one scalar sort path with optional =asc or =desc, without URI encoding.</summary>
    public string? Sort { get; init; }
    /// <summary>Gets whether a collection without an explicit sort uses ID ascending, as required for paging.</summary>
    public bool DefaultSortById { get; init; }
}
