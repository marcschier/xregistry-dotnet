// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

/// <summary>Filesystem-specific origin information for a selected File source.</summary>
public sealed record NativeFileOrigin
{
    /// <summary>Records the selected File layout, filesystem snapshot guarantee and original root commitment.</summary>
    /// <param name="layout">The selected layout, or null before a layout is selected.</param>
    /// <param name="hasImmutableFileSystemSnapshot">Whether the source guarantees an immutable filesystem snapshot.</param>
    /// <param name="rootSha256">The selected File root's SHA-256, or null before it is known.</param>
    public NativeFileOrigin(string? layout, bool hasImmutableFileSystemSnapshot, string? rootSha256 = null)
    {
        if (layout is not (null or "document-tree" or "oci-layout"))
        {
            throw new ArgumentOutOfRangeException(nameof(layout));
        }
        NativeRegistryContext.ValidateRootSha256(rootSha256, nameof(rootSha256));
        Layout = layout;
        HasImmutableFileSystemSnapshot = hasImmutableFileSystemSnapshot;
        RootSha256 = rootSha256;
    }

    /// <summary>The selected File layout, or null before selection.</summary>
    public string? Layout { get; }
    /// <summary>Whether the source guarantees an immutable filesystem snapshot, independent of a content digest.</summary>
    public bool HasImmutableFileSystemSnapshot { get; }
    /// <summary>The original selected File root's SHA-256, independent of a later captured graph root.</summary>
    public string? RootSha256 { get; }
}

/// <summary>
/// Immutable, credential-free selected binding context. Revision and root-byte evidence are not entity IDs.
/// A root hash alone does not imply snapshot isolation or publisher authenticity.
/// </summary>
public sealed record NativeRegistryContext
{
    /// <summary>Creates exact source context. An immutable view requires an actual resolved revision pin.</summary>
    public NativeRegistryContext(string binding, string source, string? revision = null,
        bool isImmutable = false, string? rootSha256 = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(binding);
        ArgumentException.ThrowIfNullOrEmpty(source);
        FederationJson.AbsoluteUri(source);
        if (revision is { Length: 0 } || (isImmutable && revision is null))
        {
            throw new ArgumentException("An immutable view requires a nonempty resolved revision.", nameof(revision));
        }
        ValidateRootSha256(rootSha256, nameof(rootSha256));
        Binding = binding;
        Source = source;
        Revision = revision;
        IsImmutable = isImmutable;
        RootSha256 = rootSha256;
    }

    /// <summary>The exact binding discriminator.</summary>
    public string Binding { get; }
    /// <summary>The exact selected source locator; credentials belong to the supplied reader, not here.</summary>
    public string Source { get; }
    /// <summary>The supplying Registry's disclosed logical identity, independent of its endpoint or snapshot.</summary>
    public string? RegistryUri { get; init; }
    internal bool RootIdentityChecked { get; init; }

    internal void CheckIdentity(string? expected)
    {
        if (expected is not null && FederationSyntax.RegistryIdentity(RegistryUri) != expected)
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The selected Registry root did not report the expected identity.");
        }
    }
    /// <summary>Binding-specific resolved revision evidence, or no pin.</summary>
    public string? Revision { get; }
    /// <summary>Whether the binding guarantees immutable revision reads.</summary>
    public bool IsImmutable { get; }
    /// <summary>SHA-256 of the selected root bytes, when available.</summary>
    public string? RootSha256 { get; }
    /// <summary>The selected binding-relative storage root, when distinct from the repository locator.</summary>
    public string? RootPath { get; init; }
    /// <summary>The original mutable revision selector, retained separately from the resolved immutable revision.</summary>
    public string? RequestedRevision { get; init; }
    /// <summary>The selected catalog-description Version and advertisement, when acquisition was explicitly catalog-directed.</summary>
    public FederationCatalogOrigin? CatalogOrigin { get; init; }
    /// <summary>The original File layout, root commitment and filesystem snapshot guarantee, if applicable.</summary>
    public NativeFileOrigin? FileOrigin { get; init; }

    internal static void ValidateRootSha256(string? rootSha256, string parameterName)
    {
        if (rootSha256 is not null && (rootSha256.Length != 64 ||
            !rootSha256.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')))
        {
            throw new ArgumentException("A root SHA-256 must have 64 lowercase hexadecimal digits.", parameterName);
        }
    }

    internal NativeFileOrigin? FileOriginFor(string layout, string? rootSha256 = null)
    {
        if (Binding != "file") { return FileOrigin; }
        if (FileOrigin?.Layout is { } selected && selected != layout)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The selected File layout differs from the requested layout.");
        }
        var originalRoot = FileOrigin?.RootSha256;
        if (originalRoot is not null && RootSha256 is not null && originalRoot != RootSha256 ||
            rootSha256 is not null && (originalRoot is not null && originalRoot != rootSha256 ||
                RootSha256 is not null && RootSha256 != rootSha256))
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The selected File root differs from its root commitment.");
        }
        return new(layout, FileOrigin?.HasImmutableFileSystemSnapshot ?? false, rootSha256 ?? originalRoot);
    }
}
