// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>Verified, independently owned document bytes. Every opened stream has an independent position and lifetime.</summary>
public sealed class FederationDocument
{
    private readonly byte[] bytes;

    /// <summary>Copies exact bytes without text conversion. Media type and document base remain separate.</summary>
    public FederationDocument(ReadOnlySpan<byte> bytes, string? contentType = null, string? documentBase = null,
        string? documentOrigin = null)
        : this(bytes.ToArray(), contentType, documentBase, documentOrigin)
    {
    }

    private FederationDocument(byte[] ownedBytes, string? contentType, string? documentBase, string? documentOrigin)
    {
        bytes = ownedBytes;
        ContentType = contentType;
        Base = documentBase;
        Origin = documentOrigin;
    }

    private FederationDocument(FederationDocument source, string documentBase)
    {
        bytes = source.bytes;
        ContentType = source.ContentType;
        Base = documentBase;
        Origin = source.Origin;
        PublicationOrigin = source.PublicationOrigin;
    }

    /// <summary>The exact byte count, including zero for present empty content.</summary>
    public long Length => bytes.LongLength;
    /// <summary>The Version's media type, if present.</summary>
    public string? ContentType { get; }
    /// <summary>The explicitly declared document base, never inferred from storage.</summary>
    public string? Base { get; }
    /// <summary>The explicitly declared original document location, if captured.</summary>
    public string? Origin { get; }
    /// <summary>Original Registry, exact Version and base from a checked Publication association, not a retrieval locator.</summary>
    public ProducerDocumentOrigin? PublicationOrigin { get; private init; }
    /// <summary>Opens a new caller-owned non-writable stream that does not expose the backing array.</summary>
    public Stream OpenRead() => new MemoryStream(bytes, 0, bytes.Length, false, false);

    internal FederationDocument WithBase(string documentBase) => Base is null ? new(this, documentBase) : this;
    // The caller must not retain writable access to the transferred buffer.
    internal static FederationDocument TakeOwnership(byte[] bytes, string? contentType, string? documentOrigin = null,
        string? documentBase = null, ProducerDocumentOrigin? publicationOrigin = null) =>
        new(bytes, contentType, documentBase, documentOrigin) { PublicationOrigin = publicationOrigin };
    internal ReadOnlySpan<byte> ExactBytes => bytes;
    internal byte[] CopyBytes() => (byte[])bytes.Clone();
}

/// <summary>One producer-selected member's source-local identity and authorized Registry context.</summary>
public sealed record FederationMemberOrigin(string SelectedXid, NativeRegistryContext Context);

/// <summary>A detached read result. Origin context never becomes a Core entity attribute.</summary>
public sealed class FederationReadResult
{
    private FederationReadResult(string selectedXid, NativeRegistryContext context, JsonElement metadata,
        FederationDocument? document, JsonElement externalDocument)
    {
        ArgumentNullException.ThrowIfNull(context);
        SelectedXid = selectedXid;
        Context = context;
        Metadata = metadata.ValueKind == JsonValueKind.Undefined ? default : metadata.Clone();
        Document = document;
        ExternalDocument = externalDocument.ValueKind == JsonValueKind.Undefined ? default : externalDocument.Clone();
    }

    /// <summary>The exact selected entity, collection, or Version (including the selected default Version).</summary>
    public string SelectedXid { get; }
    /// <summary>The original supplying Version XID for a Publication document, otherwise the selected XID.</summary>
    public string OriginXid => Document?.PublicationOrigin?.VersionXid ?? SelectedXid;
    /// <summary>The retained source, revision, and root-byte evidence.</summary>
    public NativeRegistryContext Context { get; }
    /// <summary>Explicit supplier evidence keyed by the exposed collection member ID. Null uses the view context.</summary>
    public IReadOnlyDictionary<string, FederationMemberOrigin>? MemberOrigins { get; private init; }
    /// <summary>A detached metadata envelope, or Undefined for a document result.</summary>
    public JsonElement Metadata { get; }
    /// <summary>Present verified bytes, or null for metadata or an external descriptor.</summary>
    public FederationDocument? Document { get; }
    /// <summary>An explicit external descriptor, or Undefined. It is never fetched by this package.</summary>
    public JsonElement ExternalDocument { get; }

    /// <summary>Creates metadata output. Adapters must honor the requested envelope and completeness contract.</summary>
    public static FederationReadResult FromMetadata(string selectedXid, NativeRegistryContext context, JsonElement metadata)
    {
        FederationJson.RequireObject(metadata);
        return new(selectedXid, context, metadata, null, default);
    }

    /// <summary>Creates a producer collection with one source-local origin for each exposed member.
    /// The collection itself retains the independently selected view context.</summary>
    public static FederationReadResult FromCollection(string selectedXid, NativeRegistryContext context,
        JsonElement metadata, IReadOnlyDictionary<string, FederationMemberOrigin> memberOrigins)
    {
        ArgumentNullException.ThrowIfNull(memberOrigins);
        FederationJson.RequireObject(metadata);
        var entities = FederationJson.Required(metadata, "entities");
        FederationJson.RequireObject(entities);
        var collection = FederationSyntax.Xid(selectedXid, collection: true);
        var origins = new Dictionary<string, FederationMemberOrigin>(memberOrigins, StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in entities.EnumerateObject())
        {
            if (!RegistryId.IsValid(member.Name) || !ids.Add(member.Name) ||
                !origins.TryGetValue(member.Name, out var origin) || origin?.Context is null ||
                string.IsNullOrEmpty(origin.SelectedXid) ||
                FederationSyntax.Xid(origin.SelectedXid).Length != collection.Length + 1)
            {
                throw FederationJson.Invalid("A collection member requires a source-local origin of the same entity kind.");
            }
        }
        if (ids.Count != origins.Count) { throw FederationJson.Invalid("Unexpected collection member origin."); }
        return new(selectedXid, context, metadata, null, default)
        {
            MemberOrigins = new System.Collections.ObjectModel.ReadOnlyDictionary<string, FederationMemberOrigin>(origins)
        };
    }

    /// <summary>Creates a document result, retaining the exact selected Version separately from the request.</summary>
    public static FederationReadResult FromDocument(string selectedVersionXid, NativeRegistryContext context,
        FederationDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new(selectedVersionXid, context, default, document, default);
    }

    /// <summary>Returns an unfetched external descriptor. A locator is not a successful byte retrieval.</summary>
    public static FederationReadResult FromExternalDocument(string selectedVersionXid, NativeRegistryContext context,
        JsonElement descriptor)
    {
        FederationJson.RequireObject(descriptor);
        return new(selectedVersionXid, context, default, null, descriptor);
    }
}
