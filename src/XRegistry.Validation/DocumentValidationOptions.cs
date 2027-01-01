// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Validation;

/// <summary>
/// Resolves only explicitly supplied schema references. A null result means unavailable.
/// Returned memory remains unchanged until the validation operation completes.
/// The callback must honor cancellation and impose its own I/O deadlines.
/// </summary>
public delegate ValueTask<ReadOnlyMemory<byte>?> DocumentReferenceResolver(
    string reference, CancellationToken cancellationToken);

/// <summary>Resolves an authored Thrift include from its containing document using caller-owned search rules.</summary>
/// <remarks>The returned document must supply its absolute, fragment-free effective URI.
/// A null result means the include is unavailable. The library does not search local directories.</remarks>
public delegate ValueTask<ApiOperationDependencyDocument?> ThriftIncludeResolver(
    Uri containingDocument, string includePath, CancellationToken cancellationToken);

/// <summary>Names a supplied Protobuf source file and its caller-owned virtual import tree.</summary>
/// <param name="EntryPath">Exact, nonempty relative virtual filename of the supplied source.</param>
/// <param name="ResolveImport">Resolves exact, case-sensitive names relative to the virtual root.</param>
public sealed record ProtobufSourceTree(string EntryPath, DocumentReferenceResolver ResolveImport)
{
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(EntryPath);
        ArgumentNullException.ThrowIfNull(ResolveImport);
        if (!ProtobufSyntax.IsVirtualPath(EntryPath))
        {
            throw new ArgumentException("The entry path must be a nonempty relative virtual filename without dot segments.", nameof(EntryPath));
        }
    }
}

/// <summary>Finite, operation-wide parser budgets and explicit reference access.</summary>
public sealed record DocumentValidationOptions
{
    /// <summary>Gets the inclusive byte limit for each document (default 1 MiB).</summary>
    public int MaxDocumentBytes { get; init; } = 1_048_576;

    /// <summary>Gets the inclusive total byte limit, including history and references (default 4 MiB).</summary>
    public long MaxTotalBytes { get; init; } = 4_194_304;

    /// <summary>Gets the inclusive nesting limit, counting the root as one (1..128; default 64).</summary>
    public int MaxDepth { get; init; } = 64;

    /// <summary>Gets the inclusive count of parsed values/elements/tokens (default 100,000).</summary>
    public int MaxNodes { get; init; } = 100_000;

    /// <summary>Gets the inclusive budget for input bytes and semantic work (default 1,000,000).</summary>
    public long MaxWork { get; init; } = 1_000_000;

    /// <summary>Gets the inclusive external reference count (default 32; zero forbids resolution).</summary>
    public int MaxReferences { get; init; } = 32;

    /// <summary>Gets the inclusive supplied ancestor count (default 128).</summary>
    public int MaxHistory { get; init; } = 128;

    /// <summary>Gets the optional absolute base URI for explicitly resolved references.</summary>
    public Uri? DocumentUri { get; init; }

    /// <summary>Gets the optional reference callback. There is no default network resolver.</summary>
    public DocumentReferenceResolver? ResolveReference { get; init; }

    /// <summary>Gets the declared entry media type for supported API format validation.</summary>
    /// <remarks>Without a media type, WSDL uses XML encoding detection; GraphQL SDL, Avro IDL, Thrift, and gRPC
    /// source use UTF-8 text; gRPC descriptor sets use binary Protobuf; other supported representations default to UTF-8 JSON.</remarks>
    public string? DocumentContentType { get; init; }

    /// <summary>Optional authoritative UTF-8 SDL for checking the application inventory of a
    /// GraphQL September 2025 introspection export. Both inputs share the validation budgets.</summary>
    public ReadOnlyMemory<byte>? GraphQlInventorySdl { get; init; }

    /// <summary>Gets a content-aware resolver for OpenAPI, Swagger, OpenRPC, and WSDL validation.</summary>
    /// <remarks>When configured, it replaces the byte-only resolver for these formats and supplies
    /// each dependency's media type and optional effective URI.</remarks>
    public ApiOperationDocumentContentResolver? ResolveApiDocumentReference { get; init; }

    /// <summary>Gets the optional virtual import tree for this supplied Protobuf or gRPC source document.</summary>
    /// <remarks>Does not apply to descriptor sets or other formats. The entry path identifies
    /// the supplied source, not a document to fetch. URI-based options do not control these imports.</remarks>
    public ProtobufSourceTree? ProtobufSourceTree { get; init; }

    /// <summary>Gets an optional callback for gRPC descriptor dependencies, keyed by their exact virtual filenames.</summary>
    /// <remarks>The callback returns a serialized FileDescriptorSet containing the requested file.
    /// When supplied, descriptor imports do not use the document URI or the URI-based callback.</remarks>
    public DocumentReferenceResolver? ResolveProtobufDescriptorSet { get; init; }

    /// <summary>Gets the optional caller-owned search policy for Thrift includes.</summary>
    /// <remarks>When supplied, Thrift includes use this callback instead of URI-based lookup.</remarks>
    public ThriftIncludeResolver? ResolveThriftInclude { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxDocumentBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTotalBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxDepth, 128);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxNodes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxWork);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxReferences);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxHistory);
        ProtobufSourceTree?.Validate();
        if (DocumentUri is { IsAbsoluteUri: false })
        {
            throw new ArgumentException("The document URI must be absolute.", nameof(DocumentUri));
        }
    }
}
