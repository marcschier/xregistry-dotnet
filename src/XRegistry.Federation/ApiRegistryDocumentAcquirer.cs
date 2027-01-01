// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>Acquires one explicitly authorized external API document with its effective retrieval origin.</summary>
/// <remarks>The callback owns redirect authorization and bounded I/O; a locator does not authorize ambient retrieval.</remarks>
public delegate ValueTask<FederationDocument?> ApiExternalDocumentResolver(
    Uri documentUri, CancellationToken cancellationToken);

/// <summary>An exact API Version's format, independently owned bytes and captured source evidence.</summary>
public sealed class ApiAcquiredDocument
{
    internal ApiAcquiredDocument(string versionXid, string format, string digest,
        NativeRegistryContext context, FederationDocument document)
    {
        VersionXid = versionXid;
        Format = format;
        ContentDigest = digest;
        Context = context;
        Document = document;
    }

    /// <summary>Gets the exact selected Version XID, not a mutable Resource/default selector.</summary>
    public string VersionXid { get; }
    /// <summary>Gets the complete format identifier with its authored spelling.</summary>
    public string Format { get; }
    /// <summary>Gets the SHA-256 digest of acquired bytes, not an advisory metadata digest.</summary>
    public string ContentDigest { get; }
    /// <summary>Gets the source context without asserting live-read snapshot isolation.</summary>
    public NativeRegistryContext Context { get; }
    /// <summary>Gets owned bytes and separately captured media type, base and original location.</summary>
    public FederationDocument Document { get; }
}

/// <summary>Acquires exact or captured Core-default API Versions without dependency retrieval or invocation.</summary>
public static class ApiRegistryDocumentAcquirer
{
    /// <summary>Acquires the API entity addressed by decoded tokens in a captured Registry document view.</summary>
    /// <remarks>
    /// Pass the decoded Registry pointer tokens from <c>ApiOperationReference.RegistryEntityPointer</c>.
    /// The pointer must identify an included Resource or exact Version in the supplied immutable capture.
    /// Resource pointers select that capture's Core default. Missing associated Document bytes are not
    /// replaced by following navigation or Document URLs.
    /// </remarks>
    public static ValueTask<ApiAcquiredDocument> AcquireDocumentViewAsync(CapturedRegistryReadSource source,
        IReadOnlyList<string> registryEntityPointer, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(registryEntityPointer);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        var (xid, isResource) = source.ResolveApiEntityPointer(registryEntityPointer, budget, cancellationToken);
        return isResource
            ? AcquireDefaultAsync(source, xid, budget, cancellationToken: cancellationToken)
            : AcquireAsync(source, xid, budget, cancellationToken: cancellationToken);
    }

    /// <summary>Reads exact Version metadata and document bytes from one caller-authorized source.</summary>
    /// <remarks>
    /// The selected model must identify an API Group and document-bearing API Resource.
    /// Missing Versions and external descriptors never fall back to defaults or another source.
    /// The result does not claim format validity or frozen dependencies. Only retained retrieval evidence supplies a base.
    /// </remarks>
    public static async ValueTask<ApiAcquiredDocument> AcquireAsync(IFederationReadSource source,
        string versionXid, FederationReadBudget? budget = null, ApiExternalDocumentResolver? resolveExternal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(versionXid);
        cancellationToken.ThrowIfCancellationRequested();
        var request = new FederationReadRequest(FederationOperation.Entity, versionXid);
        if (request.Parts.Length != 6)
        {
            throw new ArgumentException("An exact API Version XID is required.", nameof(versionXid));
        }
        budget ??= new();
        var reads = new CapturedFederationReadScope(source, budget, cancellationToken);
        RequireApi(reads, request);
        var acquired = await AcquireVersionAsync(reads, request, budget, resolveExternal, cancellationToken).ConfigureAwait(false);
        return Admit(acquired, reads, budget, cancellationToken);
    }

    /// <summary>Captures a Resource's Core default and acquires that exact Version from the same source.</summary>
    /// <remarks>One local same-type alias is allowed. Observed alias/default changes fail without retry or fallback.</remarks>
    public static async ValueTask<ApiAcquiredDocument> AcquireDefaultAsync(IFederationReadSource source,
        string resourceXid, FederationReadBudget? budget = null, ApiExternalDocumentResolver? resolveExternal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(resourceXid);
        cancellationToken.ThrowIfCancellationRequested();
        var resource = new FederationReadRequest(FederationOperation.Entity, resourceXid);
        if (resource.Parts.Length != 4)
        {
            throw new ArgumentException("An API Resource XID is required.", nameof(resourceXid));
        }
        budget ??= new();
        var reads = new CapturedFederationReadScope(source, budget, cancellationToken);
        RequireApi(reads, resource);
        var metaRequest = new FederationReadRequest(FederationOperation.Entity, resourceXid + "/meta");
        var before = await reads.MetadataAsync(metaRequest).ConfigureAwait(false);
        var originalMeta = metaRequest;
        var originalId = resource.Parts[3];
        var alias = Alias(before, originalMeta.Target, originalId);
        if (alias is not null)
        {
            var target = new FederationReadRequest(FederationOperation.Entity, alias);
            if (target.Parts.Length != 4 ||
                !ReferenceEquals(DocumentTreeFormat.Resource(reads.Model, resource.Parts),
                    DocumentTreeFormat.Resource(reads.Model, target.Parts)))
            {
                throw FederationJson.Invalid("The API alias does not identify the same local Resource model type.");
            }
            budget.CheckHops(1);
            resource = target;
            metaRequest = new(FederationOperation.Entity, alias + "/meta");
            before = await reads.MetadataAsync(metaRequest).ConfigureAwait(false);
        }
        var defaultId = DefaultVersion(before, metaRequest.Target, resource.Parts[3]);
        var version = new FederationReadRequest(FederationOperation.Entity,
            resource.Target + "/versions/" + Uri.EscapeDataString(defaultId));
        var acquired = await AcquireVersionAsync(reads, version, budget, resolveExternal, cancellationToken).ConfigureAwait(false);
        var after = MetaEntity(await RecheckMetadataAsync(reads, metaRequest, cancellationToken).ConfigureAwait(false),
            metaRequest.Target, resource.Parts[3]);
        if (after.TryGetProperty("xref", out _) ||
            !after.TryGetProperty("defaultversionid", out var currentDefault) ||
            currentDefault.ValueKind != JsonValueKind.String || !currentDefault.ValueEquals(defaultId))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The API Resource default changed during acquisition.");
        }
        if (alias is not null)
        {
            var rechecked = await RecheckMetadataAsync(reads, originalMeta, cancellationToken).ConfigureAwait(false);
            var currentAlias = Alias(rechecked, originalMeta.Target, originalId);
            if (currentAlias is null || !FederationSyntax.SameXid(currentAlias, alias))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The API alias target changed during acquisition.");
            }
        }
        return Admit(acquired, reads, budget, cancellationToken);
    }

    private static ApiAcquiredDocument Admit(ApiAcquiredDocument acquired, CapturedFederationReadScope reads,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        reads.Check();
        if (budget.AcceptApiDocument is { } accept)
        {
            var accepted = accept(acquired, cancellationToken);
            reads.Check();
            if (!accepted)
            {
                throw new FederationException(FederationErrorCode.PolicyDenied,
                    "The consumer did not approve the acquired API description.");
            }
        }
        return acquired;
    }

    private static async ValueTask<JsonElement> RecheckMetadataAsync(CapturedFederationReadScope reads,
        FederationReadRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await reads.MetadataAsync(request).ConfigureAwait(false);
        }
        catch (FederationException exception) when (exception.Code is FederationErrorCode.NotFound or FederationErrorCode.Unavailable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "Previously observed API metadata could not be rechecked after Document acquisition.",
                exception.Diagnostic, exception);
        }
    }

    private static JsonElement MetaEntity(JsonElement metadata, string metaXid, string apiId)
    {
        var entity = metadata.TryGetProperty("entity", out var nested) ? nested : metadata;
        if (!FederationSyntax.SameXid(FederationJson.String(entity, "xid"), metaXid) ||
            FederationJson.String(entity, "apiid") != apiId)
        {
            throw FederationJson.Invalid("API Resource Meta identifies a different entity.");
        }
        return entity;
    }

    private static string? Alias(JsonElement metadata, string metaXid, string apiId)
    {
        var entity = MetaEntity(metadata, metaXid, apiId);
        return entity.TryGetProperty("xref", out _) ? FederationJson.String(entity, "xref") : null;
    }

    private static string DefaultVersion(JsonElement metadata, string metaXid, string apiId)
    {
        var entity = MetaEntity(metadata, metaXid, apiId);
        if (entity.TryGetProperty("xref", out _))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "API alias chains are not supported during default acquisition.");
        }
        if (!entity.TryGetProperty("defaultversionid", out var value) ||
            value.ValueKind != JsonValueKind.String || !RegistryId.IsValid(value.GetString()))
        {
            throw FederationJson.Invalid("API Resource Meta has no valid default Version ID.");
        }
        return value.GetString()!;
    }

    private static void RequireApi(CapturedFederationReadScope reads, FederationReadRequest request)
    {
        if (!reads.Model.Groups.TryGetValue(request.Parts[0], out var group) ||
            !group.Resources.TryGetValue(request.Parts[2], out var resource) ||
            !RegistryMetadataValidator.IsApiResource(group, resource) || !resource.HasDocument)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected Version is not a document-bearing API Resource in the captured model.");
        }
    }

    private static async ValueTask<ApiAcquiredDocument> AcquireVersionAsync(CapturedFederationReadScope reads,
        FederationReadRequest request, FederationReadBudget budget, ApiExternalDocumentResolver? resolveExternal,
        CancellationToken cancellationToken)
    {
        var versionXid = request.Target;
        var metadata = await reads.MetadataAsync(request).ConfigureAwait(false);
        var entity = metadata.TryGetProperty("entity", out var nested) ? nested : metadata;
        if (!FederationSyntax.SameXid(FederationJson.String(entity, "xid"), versionXid) ||
            FederationJson.String(entity, "versionid") != request.Parts[5] ||
            FederationJson.String(entity, "apiid") != request.Parts[3])
        {
            throw FederationJson.Invalid("API Version metadata identifies a different entity.");
        }
        var format = FederationJson.String(entity, "format");
        try
        {
            RegistryDomainRules.ValidateApiVersionMetadata(entity, RegistryJson.Parse("{}").RootElement,
                cancellationToken);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
        var declaredMediaType = entity.TryGetProperty("contenttype", out _) ? FederationJson.String(entity, "contenttype") : null;
        if (declaredMediaType is not null)
        {
            budget.ChargeWork(1L + declaredMediaType.Length);
            if (!FederationJson.TryParseConcreteMediaType(declaredMediaType, out _))
            {
                throw new FederationException(FederationErrorCode.IntegrityError,
                    "The selected API Version declares an invalid Document media type.");
            }
        }
        reads.Check();
        budget.CheckRemainingObjects(1);
        var result = await reads.ReadAsync(new(FederationOperation.Document, versionXid)).ConfigureAwait(false);
        var document = result.Document;
        if (document is not null && entity.TryGetProperty("apiurl", out _))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The API source returned local bytes for a Version that declares an external document URL.");
        }
        (long Size, string Sha256)? externalIntegrity = null;
        if (document is null)
        {
            if (result.ExternalDocument.ValueKind == JsonValueKind.Undefined)
            {
                throw new FederationException(FederationErrorCode.Unavailable,
                    "The selected API Version has no acquired bytes; no external resolver is authorized.");
            }
            var descriptor = reads.Metadata(result.ExternalDocument);
            var uri = ExternalUri(descriptor, entity, budget, cancellationToken);
            externalIntegrity = DocumentTreeFormat.ExternalIntegrity(descriptor);
            if (resolveExternal is null)
            {
                throw new FederationException(FederationErrorCode.Unavailable,
                    "The selected API Version declares an external Document but no resolver is authorized.");
            }
            if (externalIntegrity is { } expected)
            {
                budget.CheckObjectBytes(expected.Size);
                budget.CheckResultBytes(expected.Size);
                budget.CheckRemainingBytes(expected.Size);
            }
            budget.CheckRemainingObjects(1);
            reads.Check();
            budget.ChargeRequest();
            try
            {
                var acquisition = resolveExternal(uri, cancellationToken);
                document = acquisition.IsCompletedSuccessfully ? acquisition.Result :
                    await acquisition.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new FederationException(FederationErrorCode.PolicyDenied,
                    "Caller policy denied external API document acquisition.", innerException: exception);
            }
            reads.Check();
            if (document is null)
            {
                throw new FederationException(FederationErrorCode.Unavailable,
                    "The authorized external resolver did not acquire the selected API document.");
            }
            ChargeDocument(document);
            if (externalIntegrity is { } declared && document.Length != declared.Size)
            {
                throw new FederationException(FederationErrorCode.IntegrityError,
                    "The acquired API document differs from its captured size.");
            }
            if (document.Origin is not { } origin)
            {
                throw FederationJson.Invalid("An external API document must retain its effective absolute retrieval origin.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + 6L * origin.Length);
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var effective) || effective.Fragment.Length != 0)
            {
                throw FederationJson.Invalid("An external API document must retain its effective absolute retrieval origin.");
            }
            FederationJson.AbsoluteUri(origin);
            if (DocumentUriReference.ReinterpretsIpv4Host(origin, effective))
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The external API origin cannot be represented without changing its host.");
            }
            if (document.Base is { } documentBase)
            {
                FederationJson.DocumentAbsoluteReference(documentBase, budget, cancellationToken);
            }
            document = document.WithBase(origin);
            cancellationToken.ThrowIfCancellationRequested();
        }
        else
        {
            ChargeDocument(document);
            if (document.Base is { } retainedBase)
            {
                FederationJson.DocumentAbsoluteReference(retainedBase, budget, cancellationToken);
            }
            if (document.Origin is { } retainedOrigin)
            {
                FederationJson.DocumentAbsoluteReference(retainedOrigin, budget, cancellationToken);
                document = document.WithBase(retainedOrigin);
            }
        }
        if (declaredMediaType is not null)
        {
            if (!FederationJson.SameDocumentMediaType(declaredMediaType, document.ContentType, budget))
            {
                throw new FederationException(FederationErrorCode.IntegrityError,
                    "The acquired API document media type differs from its selected metadata.");
            }
        }
        else if (document.ContentType is { } contentType)
        {
            budget.ChargeWork(1L + contentType.Length);
            if (!FederationJson.TryParseConcreteMediaType(contentType, out _))
            {
                throw new FederationException(FederationErrorCode.IntegrityError,
                    "The acquired API document has an invalid media type.");
            }
        }
        budget.ChargeWork(document.Length);
        using var stream = document.OpenRead();
        var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        reads.Check();
        var sha256 = Convert.ToHexString(digest).ToLowerInvariant();
        if (externalIntegrity is { } integrity && !string.Equals(sha256, integrity.Sha256, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The acquired API document differs from its captured SHA-256 digest.");
        }
        if (!reads.Context.IsImmutable)
        {
            var observed = await RecheckMetadataAsync(reads, request, cancellationToken).ConfigureAwait(false);
            var observedEntity = observed.TryGetProperty("entity", out var current) ? current : observed;
            if (!FederationJson.EqualBounded(entity, observedEntity, budget, cancellationToken))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The API Version metadata changed during Document acquisition.");
            }
        }
        return new(versionXid, format, "sha256:" + sha256, reads.Context, document);

        void ChargeDocument(FederationDocument acquired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.CheckObjectBytes(acquired.Length);
            budget.CheckResultBytes(acquired.Length);
            budget.ReserveObject(acquired.Length);
        }
    }

    private static Uri ExternalUri(JsonElement descriptor, JsonElement metadata, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        if (FederationJson.String(descriptor, "kind") != "external")
        {
            throw FederationJson.Invalid("An API external descriptor must declare kind external.");
        }
        var reference = FederationJson.String(descriptor, "uri");
        var metadataReference = FederationJson.String(metadata, "apiurl");
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + reference.Length + metadataReference.Length);
        if (!string.Equals(metadataReference, reference, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The external API descriptor differs from its selected Version URL.");
        }
        var isAbsolute = FederationJson.DocumentUrlReference(reference, budget, cancellationToken);
        string? declaredBase = null;
        if (descriptor.TryGetProperty("base", out _))
        {
            declaredBase = FederationJson.String(descriptor, "base");
            FederationJson.DocumentAbsoluteReference(declaredBase, budget, cancellationToken);
        }
        Uri uri;
        if (isAbsolute)
        {
            uri = RepresentAbsolute(reference, budget, cancellationToken);
        }
        else
        {
            if (declaredBase is null)
            {
                throw FederationJson.Invalid("A relative external API URL requires an explicit base.");
            }
            if (reference.StartsWith("//", StringComparison.Ordinal))
            {
                var separator = declaredBase.IndexOf(':');
                budget.ChargeWork(1L + separator + reference.Length);
                uri = RepresentAbsolute(declaredBase[..separator] + ":" + reference, budget, cancellationToken);
            }
            else
            {
                var baseUri = RepresentAbsolute(declaredBase, budget, cancellationToken);
                budget.ChargeWork(1L + declaredBase.Length + reference.Length);
                if (!DocumentUriReference.TryResolve(baseUri, reference, out var resolved) ||
                    !string.Equals(baseUri.Scheme, resolved.Scheme, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(baseUri.IdnHost, resolved.IdnHost,
                        DocumentUriReference.HasIpv6Scope(baseUri) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) ||
                    baseUri.Port != resolved.Port)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The relative external API URL cannot be resolved without changing its captured authority.");
                }
                uri = resolved;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (uri.Fragment.Length != 0)
        {
            throw FederationJson.Invalid("An external API retrieval URL cannot contain a fragment.");
        }
        var serialized = DocumentUriReference.Serialize(uri);
        budget.ChargeWork(1L + 3L * serialized.Length);
        var result = FederationJson.AbsoluteUri(serialized);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static Uri RepresentAbsolute(string value, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + 4L * value.Length);
        var separator = value.IndexOf(':');
        if (separator <= 0 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !Uri.IsWellFormedUriString(value, UriKind.Absolute) ||
            !value.AsSpan(0, separator).Equals(uri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            DocumentUriReference.ReinterpretsIpv4Host(value, uri))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The external API URL cannot be represented for acquisition.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return uri;
    }
}
