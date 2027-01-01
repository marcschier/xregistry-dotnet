// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>One authorized exact Version from a captured OpenUSD Asset Container.</summary>
public sealed record OpenUsdArtifactVersion(string AssetIdentifier, string VersionXid, string AssetKind,
    IReadOnlyList<string> DependsOn)
{
    /// <summary>Gets the optional declared Document format, independently of its composition role.</summary>
    public string? Format { get; init; }
    /// <summary>Gets the optional lowercase hexadecimal digest of the exact document bytes.</summary>
    public string? Digest { get; init; }
    /// <summary>Gets the optional digest algorithm; a present digest without an algorithm uses Sha256.</summary>
    public string? DigestAlgorithm { get; init; }
    /// <summary>Whether dependson was supplied, including an explicitly empty array.</summary>
    public bool DependsOnDeclared { get; init; } = true;

    internal bool IsUsdz => OpenUsdIdentifiers.IsUsdzPackage(Format, AssetKind);
}

/// <summary>Acquires the bytes of a caller-authorized, exact artifact Version.</summary>
/// <remarks>The reader must retain capture identity, enforce authorization and honor cancellation.
/// A null result means the artifact is unavailable.</remarks>
public delegate ValueTask<FederationDocument?> OpenUsdArtifactVersionReader(string exactVersionXid,
    CancellationToken cancellationToken);

/// <summary>Acquires a delegated artifact from its captured URL reference and optional explicit base.</summary>
/// <remarks>The reader must independently authorize the destination and redirects, impose I/O bounds,
/// and return the effective retrieval origin. Returning null reports an unavailable artifact.</remarks>
public delegate ValueTask<FederationDocument?> OpenUsdExternalArtifactReader(string reference, string? documentBase,
    CancellationToken cancellationToken);

/// <summary>The selected Version and its owned bytes, checked against any declared digest.</summary>
public sealed record OpenUsdAcquiredArtifact(OpenUsdArtifactVersion Version, FederationDocument Document);

/// <summary>A checked codeless plugin pair. Registration remains the native host's responsibility.</summary>
public sealed record OpenUsdSchemaPlugin(OpenUsdAcquiredArtifact Manifest, OpenUsdAcquiredArtifact GeneratedSchema);

/// <summary>Bytes resolved from an acquired closure, and the Version from which they came.</summary>
/// <param name="AssetIdentifier">The normalized identifier the caller requested.</param>
/// <param name="Source">The exact artifact supplying the bytes, which may be the containing package.</param>
/// <param name="Document">The requested asset bytes; for a package member, use the source's package context.</param>
public sealed record OpenUsdResolvedClosureAsset(string AssetIdentifier, OpenUsdAcquiredArtifact Source,
    FederationDocument Document);

/// <summary>Plans retrieval for the dependencies declared by a captured Asset Container.</summary>
public static partial class OpenUsdDeclaredClosure
{
    private const string OpenUsdModelUri = OpenUsdIdentifiers.ModelUri;

    /// <summary>Admits the complete default pair from a single authorized Schema Plugin Group for registration.</summary>
    /// <remarks>The caller supplies the captured default Versions and a native format validator.
    /// No plugin code is loaded and no include is followed.</remarks>
    public static OpenUsdSchemaPlugin PrepareSchemaPlugin(OpenUsdGroupResolution group,
        IReadOnlyList<OpenUsdAcquiredArtifact> defaults, Func<OpenUsdAcquiredArtifact, bool> validateFormat,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(validateFormat);
        cancellationToken.ThrowIfCancellationRequested();
        if (group.Kind != OpenUsdGroupKind.SchemaPlugin || defaults.Count != 2)
        {
            throw FederationJson.Invalid("Registration requires one manifest and one generated schema.");
        }
        budget ??= new();
        var manifest = defaults[0];
        var schema = defaults[1];
        if (schema.Version.AssetKind == "SchemaPlugin") { (manifest, schema) = (schema, manifest); }
        var manifestId = Check(manifest, "SchemaPlugin", "plugInfo.json");
        var schemaId = Check(schema, "GeneratedSchema", "generatedSchema.usda");
        if (string.Equals(manifestId, schemaId, StringComparison.OrdinalIgnoreCase))
        {
            throw FederationJson.Invalid("Schema plugin documents require distinct Resources.");
        }
        budget.CheckResultBytes(manifest.Document.Length + schema.Document.Length);
        var json = FederationJson.ParseSpan(manifest.Document.ExactBytes, budget, cancellationToken);
        if (OpenUsdIdentifiers.CodelessPluginName(json) != group.Name)
        {
            throw FederationJson.Invalid("The codeless manifest must declare the selected plugin name.");
        }
        foreach (var artifact in new[] { manifest, schema })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var valid = validateFormat(artifact);
            cancellationToken.ThrowIfCancellationRequested();
            if (!valid) { throw FederationJson.Invalid("A schema plugin document failed native validation."); }
        }
        return new(manifest, schema);

        string Check(OpenUsdAcquiredArtifact artifact, string kind, string identifier)
        {
            budget.ChargeObject();
            budget.ChargeWork(artifact.Version.VersionXid.Length + 1L);
            var path = RegistryPath.Parse(artifact.Version.VersionXid);
            if (path.Kind != RegistryPathKind.Version || path.HasView || path.GroupType != "usdschemaplugingroups" ||
                path.GroupId!.Value != group.GroupId || path.ResourceType != "usdassets" ||
                artifact.Version.AssetKind != kind || artifact.Version.AssetIdentifier != identifier)
            {
                throw FederationJson.Invalid("A schema plugin artifact has the wrong Group, identifier or role.");
            }
            ChargeAndVerifySuppliedArtifact(artifact, budget, cancellationToken);
            return path.ResourceId!.Value;
        }
    }

    /// <summary>Resolves an identifier from acquired bytes without re-reading any Version or URL.</summary>
    /// <remarks>The outer package takes precedence. Only its absence permits an individually published
    /// member. An invalid package, failed integrity check or missing member ends resolution.</remarks>
    public static async ValueTask<OpenUsdResolvedClosureAsset> ResolveAssetAsync(string assetIdentifier,
        IReadOnlyList<OpenUsdAcquiredArtifact> closure, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetIdentifier);
        ArgumentNullException.ThrowIfNull(closure);
        budget ??= new();
        var identifier = NormalizeIdentifier(assetIdentifier, budget, cancellationToken);
        var bracket = identifier.IndexOf('[', StringComparison.Ordinal);
        var packageId = bracket > 0 && identifier.EndsWith(']') ? identifier[..bracket] : null;
        OpenUsdAcquiredArtifact? direct = null;
        OpenUsdAcquiredArtifact? package = null;
        foreach (var artifact in closure)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(artifact);
            budget.ChargeWork(artifact.Version.AssetIdentifier.Length + 1L);
            if (artifact.Version.AssetIdentifier == identifier)
            {
                if (direct is not null) { throw FederationJson.Invalid("The OpenUSD closure repeats the requested artifact."); }
                direct = artifact;
            }
            if (packageId is not null && artifact.Version.AssetIdentifier == packageId)
            {
                if (package is not null) { throw FederationJson.Invalid("The OpenUSD closure repeats the requested package."); }
                package = artifact;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (package is not null)
        {
            var member = await OpenUsdPackageMembers.ReadAsync(package, identifier, budget, cancellationToken).ConfigureAwait(false);
            return new(identifier, package, member);
        }
        if (direct is not null)
        {
            budget.CheckResultBytes(direct.Document.Length);
            ChargeAndVerifySuppliedArtifact(direct, budget, cancellationToken);
            return new(identifier, direct, direct.Document);
        }
        throw new FederationException(FederationErrorCode.Unavailable, "The requested OpenUSD asset is not in the acquired closure.");
    }

    /// <summary>Reads exact artifact metadata and documents from one retained source context.</summary>
    /// <remarks>Supply the selected exact Version XIDs for the Asset Container. Delegated documents
    /// require an explicit authorized reader, and their reference must agree with the captured Version.
    /// A declared size must fit the remaining read and result budgets before the reader is called.
    /// Digest verification counts the bytes hashed against the shared work budget.
    /// Version media type declarations are validated before any Document reads.
    /// A media type supplied by the source must be valid even when Version metadata does not declare one.
    /// Pass a null root identifier when the Group has no rootlayer declaration.</remarks>
    public static ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> AcquireFromSourceAsync(
        IFederationReadSource source, string? rootIdentifier, IReadOnlyList<string> versionXids,
        FederationReadBudget? budget = null, OpenUsdExternalArtifactReader? resolveExternal = null,
        CancellationToken cancellationToken = default) =>
        AcquireSourceAsync(source, rootIdentifier, versionXids, allowResources: false, budget, resolveExternal,
            cancellationToken);

    /// <summary>Acquires a closure from exact Version XIDs or Resource XIDs that select the captured default Version.</summary>
    /// <remarks>Default selection and subsequent exact Version reads use the same authorized source context.</remarks>
    public static ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> AcquireFromSelectionsAsync(
        IFederationReadSource source, string? rootIdentifier, IReadOnlyList<string> selections,
        FederationReadBudget? budget = null, OpenUsdExternalArtifactReader? resolveExternal = null,
        CancellationToken cancellationToken = default) =>
        AcquireSourceAsync(source, rootIdentifier, selections, allowResources: true, budget, resolveExternal, cancellationToken);

    private static async ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> AcquireSourceAsync(
        IFederationReadSource source, string? rootIdentifier, IReadOnlyList<string> selections, bool allowResources,
        FederationReadBudget? budget, OpenUsdExternalArtifactReader? resolveExternal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selections);
        budget ??= new();
        var reads = new CapturedFederationReadScope(source, budget, cancellationToken);
        var paths = new List<(RegistryPath Path, string Xid, string UrlAttribute)>();
        var resources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        RegistryPath? previous = null;
        foreach (var xid in selections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(xid);
            budget.ChargeWork(xid.Length + 1L);
            if (paths.Count >= budget.Limits.MaxObjects)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The OpenUSD Version inventory exceeds the object budget.");
            }
            var path = RegistryPath.Parse(xid);
            var resourceId = ReadResourceId(path, previous, allowResources);
            previous = path;
            if (!resources.Add(resourceId) ||
                !reads.Model.Groups.TryGetValue(path.GroupType!, out var group) ||
                !group.Resources.TryGetValue(path.ResourceType!, out var resource) ||
                group.Annotations.ModelCompatibleWith != OpenUsdModelUri ||
                resource.Annotations.ModelCompatibleWith != OpenUsdModelUri || !resource.HasDocument)
            {
                throw FederationJson.Invalid("Select one exact Version per document-bearing OpenUSD artifact Resource.");
            }
            paths.Add((path, xid, resource.Singular + "url"));
        }
        var inventory = new List<OpenUsdArtifactVersion>(paths.Count);
        var defaults = new List<(FederationReadRequest Meta, string VersionId)>();
        var metadataByVersion = new Dictionary<string, (JsonElement Entity, string? Url, string? ContentType)>(StringComparer.Ordinal);
        foreach (var (path, selectionXid, urlAttribute) in paths)
        {
            var xid = selectionXid;
            if (path.Kind == RegistryPathKind.Resource)
            {
                var resourceXid = path.ToXid();
                var metaRequest = new FederationReadRequest(FederationOperation.Entity, resourceXid + "/meta");
                var defaultId = GetDefaultId(await ReadEntityAsync(metaRequest).ConfigureAwait(false));
                if (defaultId is null)
                {
                    throw FederationJson.Invalid("The OpenUSD Resource has no valid captured default Version ID.");
                }
                if (!reads.Context.IsImmutable) { defaults.Add((metaRequest, defaultId)); }
                xid = resourceXid + "/versions/" + Uri.EscapeDataString(defaultId);
            }
            var request = new FederationReadRequest(FederationOperation.Entity, xid);
            var entity = await ReadEntityAsync(request).ConfigureAwait(false);
            if (FederationJson.String(entity, "versionid") != request.Parts[5])
            {
                throw FederationJson.Invalid("OpenUSD artifact metadata identifies a different Version.");
            }
            var dependencies = new List<string>();
            if (entity.TryGetProperty("dependson", out var list))
            {
                if (list.ValueKind != JsonValueKind.Array) { throw FederationJson.Invalid("OpenUSD dependson must be an array."); }
                foreach (var item in list.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (item.ValueKind != JsonValueKind.String) { throw FederationJson.Invalid("An OpenUSD dependency must be an identifier."); }
                    dependencies.Add(item.GetString()!);
                }
            }
            var identifier = FederationJson.String(entity, "assetidentifier");
            if (OpenUsdIdentifiers.IsModeledVersionReference(identifier, reads.Model))
            {
                throw FederationJson.Invalid("A specific Registry Version XID cannot be an OpenUSD asset identifier.");
            }
            var contentType = entity.TryGetProperty("contenttype", out _) ? FederationJson.String(entity, "contenttype") : null;
            if (contentType is not null)
            {
                budget.ChargeWork(1L + contentType.Length);
                if (!FederationJson.TryParseConcreteMediaType(contentType, out _))
                {
                    throw FederationJson.Invalid("A captured OpenUSD Version declares an invalid Document media type.");
                }
            }
            inventory.Add(new(identifier, request.Target,
                FederationJson.String(entity, "assetkind"), dependencies.AsReadOnly())
            {
                DependsOnDeclared = entity.TryGetProperty("dependson", out _),
                Format = entity.TryGetProperty("format", out _) ? FederationJson.String(entity, "format") : null,
                Digest = entity.TryGetProperty("digest", out _) ? FederationJson.String(entity, "digest") : null,
                DigestAlgorithm = entity.TryGetProperty("digestalg", out _) ? FederationJson.String(entity, "digestalg") : null
            });
            metadataByVersion.Add(request.Target, (entity,
                entity.TryGetProperty(urlAttribute, out _) ? FederationJson.String(entity, urlAttribute) : null,
                contentType));
        }
        var closure = await AcquireCoreAsync(rootIdentifier, inventory, ReadArtifactAsync, budget, reads.Model, cancellationToken)
            .ConfigureAwait(false);
        if (!reads.Context.IsImmutable)
        {
            foreach (var artifact in closure)
            {
                var xid = artifact.Version.VersionXid;
                var observed = await RecheckEntityAsync(new(FederationOperation.Entity, xid)).ConfigureAwait(false);
                if (!FederationJson.EqualBounded(metadataByVersion[xid].Entity, observed, budget, cancellationToken))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The OpenUSD Version metadata changed during closure acquisition.");
                }
            }
        }
        foreach (var (metaRequest, defaultId) in defaults)
        {
            var observed = GetDefaultId(await RecheckEntityAsync(metaRequest).ConfigureAwait(false));
            if (observed != defaultId)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The OpenUSD Resource default changed during closure acquisition.");
            }
        }
        reads.Check();
        RecheckRetainedArtifactPolicies(source, closure, budget, cancellationToken);
        return closure;

        static string? GetDefaultId(JsonElement meta) =>
            meta.TryGetProperty("defaultversionid", out var id) && id.ValueKind == JsonValueKind.String &&
            RegistryId.IsValid(id.GetString()) ? id.GetString() : null;

        async ValueTask<JsonElement> ReadEntityAsync(FederationReadRequest request)
        {
            var metadata = await reads.MetadataAsync(request).ConfigureAwait(false);
            var entity = metadata.TryGetProperty("entity", out var nested) ? nested : metadata;
            FederationJson.RequireObject(entity);
            if (!FederationSyntax.SameXid(FederationJson.String(entity, "xid"), request.Target))
            {
                throw FederationJson.Invalid("OpenUSD metadata identifies a different entity.");
            }
            return entity;
        }

        async ValueTask<JsonElement> RecheckEntityAsync(FederationReadRequest request)
        {
            try
            {
                return await ReadEntityAsync(request).ConfigureAwait(false);
            }
            catch (FederationException exception) when (exception.Code is FederationErrorCode.NotFound or FederationErrorCode.Unavailable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "Previously observed OpenUSD metadata could not be rechecked after reading the Documents.",
                    exception.Diagnostic, exception)
                {
                    HttpStatusCode = exception.HttpStatusCode,
                    HttpTransactionId = exception.HttpTransactionId,
                    HasInvalidHttpTransactionId = exception.HasInvalidHttpTransactionId,
                    HttpProblemDetails = exception.HttpProblemDetails
                };
            }
        }

        async ValueTask<FederationDocument?> ReadArtifactAsync(string xid, long remainingResultBytes, CancellationToken token)
        {
            var result = await reads.ReadAsync(new(FederationOperation.Document, xid)).ConfigureAwait(false);
            var document = result.Document;
            var (_, url, contentType) = metadataByVersion[xid];
            if (document is not null && url is not null)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The OpenUSD source returned local bytes for a Version that declares an external document URL.");
            }
            if (document is not null)
            {
                CheckAssetSize(document.Length);
            }
            else if (result.ExternalDocument.ValueKind != JsonValueKind.Undefined)
            {
                var descriptor = reads.Metadata(result.ExternalDocument);
                var reference = FederationJson.String(descriptor, "uri");
                if (FederationJson.String(descriptor, "kind") != "external" || reference != url)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The OpenUSD external document descriptor does not match the selected Version URL.");
                }
                var isAbsolute = FederationJson.DocumentUrlReference(reference, budget, token);
                var documentBase = descriptor.TryGetProperty("base", out _) ? FederationJson.String(descriptor, "base") : null;
                if (documentBase is not null) { FederationJson.DocumentAbsoluteReference(documentBase, budget, token); }
                else if (!isAbsolute) { throw FederationJson.Invalid("A relative OpenUSD asset URL requires a captured base."); }
                var integrity = DocumentTreeFormat.ExternalIntegrity(descriptor);
                if (resolveExternal is null) { return null; }
                if (integrity is { } expected)
                {
                    CheckAssetSize(expected.Size);
                }
                reads.Check();
                budget.ChargeRequest();
                try
                {
                    var pending = resolveExternal(reference, documentBase, token);
                    document = pending.IsCompletedSuccessfully ? pending.Result :
                        await pending.AsTask().WaitAsync(token).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException exception)
                {
                    throw new FederationException(FederationErrorCode.PolicyDenied,
                        "Caller policy denied delegated OpenUSD asset retrieval.", innerException: exception);
                }
                reads.Check();
                if (document is null) { return null; }
                CheckAssetSize(document.Length);
                if (integrity is { } pinned && document.Length != pinned.Size)
                {
                    throw new FederationException(FederationErrorCode.IntegrityError,
                        "The delegated OpenUSD asset does not match its captured size.");
                }
                if (document.Origin is not { } origin || origin.Contains('#', StringComparison.Ordinal))
                {
                    throw FederationJson.Invalid("A delegated OpenUSD asset must retain its effective retrieval origin without a fragment.");
                }
                document = document.WithBase(origin);
                if (integrity is { } captured)
                {
                    budget.ChargeWork(document.Length);
                    if (!string.Equals(Convert.ToHexString(SHA256.HashData(document.ExactBytes)), captured.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        throw new FederationException(FederationErrorCode.IntegrityError,
                            "The delegated OpenUSD asset does not match its captured SHA-256 digest.");
                    }
                }
            }
            if (document is null) { return null; }
            if (contentType is not null)
            {
                if (!FederationJson.SameDocumentMediaType(contentType, document.ContentType, budget))
                {
                    throw new FederationException(FederationErrorCode.IntegrityError,
                        "The OpenUSD artifact media type differs from the selected Version metadata.");
                }
            }
            else if (document.ContentType is { } sourceType)
            {
                budget.ChargeWork(1L + sourceType.Length);
                if (!FederationJson.TryParseConcreteMediaType(sourceType, out _))
                {
                    throw new FederationException(FederationErrorCode.IntegrityError,
                        "The OpenUSD artifact has an invalid source media type.");
                }
            }
            return document;

            void CheckAssetSize(long length)
            {
                budget.CheckObjectBytes(length);
                CheckClosureResultSize(length, remainingResultBytes);
                budget.CheckRemainingBytes(length);
            }
        }
    }

    internal static void RecheckRetainedArtifactPolicies(IFederationReadSource source,
        IReadOnlyList<OpenUsdAcquiredArtifact> closure, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source is not CapturedRegistryReadSource retained) { return; }
        retained.CheckRetainedContextPolicy(token);
        foreach (var artifact in closure)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + artifact.Version.VersionXid.Length);
            retained.CheckRetainedDocumentPolicy(artifact.Version.VersionXid, token);
        }
    }

    /// <summary>Acquires and verifies each reachable artifact before returning any of the closure to the caller.</summary>
    /// <remarks>No alternate Versions are tried. A missing digest does not establish integrity.
    /// This checks package storage and declared members, but does not compose a native stage.</remarks>
    public static ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> AcquireAsync(string? rootIdentifier,
        IReadOnlyList<OpenUsdArtifactVersion> inventory, OpenUsdArtifactVersionReader reader,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        budget ??= new();
        return AcquireCoreAsync(rootIdentifier, inventory, (xid, _, token) =>
        {
            budget.ChargeRequest();
            return reader(xid, token);
        }, budget, null, cancellationToken);
    }

    private static async ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> AcquireCoreAsync(string? rootIdentifier,
        IReadOnlyList<OpenUsdArtifactVersion> inventory, Func<string, long, CancellationToken, ValueTask<FederationDocument?>> reader,
        FederationReadBudget budget, RegistryModel? model, CancellationToken cancellationToken)
    {
        var packageMembers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var plan = BuildPlan(rootIdentifier, inventory, budget, (package, member) =>
        {
            if (!packageMembers.TryGetValue(package, out var members))
            {
                members = new(StringComparer.Ordinal);
                packageMembers.Add(package, members);
            }
            members.Add(member);
        }, model, cancellationToken);
        var checkedPlan = new List<(OpenUsdArtifactVersion Version, byte[]? Digest)>(plan.Count);
        foreach (var version in plan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            checkedPlan.Add((version, ReadDigest(version)));
        }
        var result = new List<OpenUsdAcquiredArtifact>(plan.Count);
        long resultBytes = 0;
        foreach (var (version, digest) in checkedPlan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingResultBytes = budget.Limits.MaxResultBytes - resultBytes;
            var pending = reader(version.VersionXid, remainingResultBytes, cancellationToken);
            var document = pending.IsCompletedSuccessfully ? pending.Result :
                await pending.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (document is null)
            {
                throw new FederationException(FederationErrorCode.Unavailable, "A selected OpenUSD artifact Version is unavailable.");
            }
            budget.CheckObjectBytes(document.Length);
            CheckClosureResultSize(document.Length, remainingResultBytes);
            budget.ChargeBytes(document.Length);
            ValidateDocumentReferences(document, budget, cancellationToken);
            resultBytes += document.Length;
            if (digest is not null) { VerifyDigest(version, document, digest, budget, cancellationToken); }
            cancellationToken.ThrowIfCancellationRequested();
            var artifact = new OpenUsdAcquiredArtifact(version, document);
            if (packageMembers.TryGetValue(version.AssetIdentifier, out var members))
            {
                await OpenUsdPackageMembers.VerifyMembersAsync(artifact, members, budget, cancellationToken).ConfigureAwait(false);
            }
            else if (version.IsUsdz)
            {
                OpenUsdPackageMembers.ValidatePackageStorage(document, budget, cancellationToken);
            }
            result.Add(artifact);
        }
        return result.AsReadOnly();
    }

    private static void CheckClosureResultSize(long artifactSize, long remainingResultBytes)
    {
        if (artifactSize > remainingResultBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The acquired OpenUSD closure exceeds its cumulative result byte limit.");
        }
    }

    internal static void ChargeAndVerifySuppliedArtifact(OpenUsdAcquiredArtifact artifact, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateAssetKind(artifact.Version);
        budget.CheckObjectBytes(artifact.Document.Length);
        budget.ChargeBytes(artifact.Document.Length);
        ValidateDocumentReferences(artifact.Document, budget, cancellationToken);
        if (ReadDigest(artifact.Version) is { } digest)
        {
            VerifyDigest(artifact.Version, artifact.Document, digest, budget, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void ValidateDocumentReferences(FederationDocument document, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        if (document.Base is { } documentBase)
        {
            FederationJson.DocumentAbsoluteReference(documentBase, budget, cancellationToken);
        }
        if (document.Origin is { } origin && origin != document.Base)
        {
            FederationJson.DocumentAbsoluteReference(origin, budget, cancellationToken);
        }
    }

    private static void VerifyDigest(OpenUsdArtifactVersion version, FederationDocument document, byte[] digest,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(document.Length);
        var actual = version.DigestAlgorithm switch
        {
            "Sha384" => SHA384.HashData(document.ExactBytes),
            "Sha512" => SHA512.HashData(document.ExactBytes),
            _ => SHA256.HashData(document.ExactBytes)
        };
        cancellationToken.ThrowIfCancellationRequested();
        if (!CryptographicOperations.FixedTimeEquals(actual, digest))
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "A selected OpenUSD artifact does not match its declared digest.");
        }
    }

    private static byte[]? ReadDigest(OpenUsdArtifactVersion version)
    {
        var (_, size) = OpenUsdDigestSyntax.Describe(version.DigestAlgorithm);
        if (size == 0)
        {
            throw FederationJson.Invalid("A selected OpenUSD artifact declares an unsupported digest algorithm.");
        }
        if (version.Digest is not { } digest) { return null; }
        if (!OpenUsdDigestSyntax.IsCanonical(digest, size))
        {
            throw FederationJson.Invalid("A selected OpenUSD artifact has an invalid lowercase hexadecimal digest.");
        }
        return Convert.FromHexString(digest);
    }

    /// <summary>Returns the root followed by reachable exact Versions, each selected once.</summary>
    /// <remarks>The supplied inventory must contain one selected Version per artifact, from the same
    /// authorized capture. A package satisfies references to its members. This plans declared
    /// dependencies only; the native composer still resolves every authored reference.
    /// The sole captured RootLayer must match a supplied root identifier; null selects it directly.</remarks>
    public static IReadOnlyList<OpenUsdArtifactVersion> Plan(string? rootIdentifier,
        IReadOnlyList<OpenUsdArtifactVersion> inventory, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        BuildPlan(rootIdentifier, inventory, budget ?? new(), null, null, cancellationToken);

    private static ReadOnlyCollection<OpenUsdArtifactVersion> BuildPlan(string? rootIdentifier,
        IReadOnlyList<OpenUsdArtifactVersion> inventory, FederationReadBudget budget,
        Action<string, string>? onPackageMember, RegistryModel? model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        var assets = new Dictionary<string, OpenUsdArtifactVersion>(StringComparer.Ordinal);
        var resources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        RegistryPath? containerMember = null;
        OpenUsdArtifactVersion? root = null;
        foreach (var item in inventory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeObject();
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(item.DependsOn);
            ArgumentNullException.ThrowIfNull(item.VersionXid);
            ValidateAssetKind(item);
            var identifier = NormalizeIdentifier(item.AssetIdentifier, budget, cancellationToken);
            if (identifier != item.AssetIdentifier)
            {
                throw FederationJson.Invalid("A captured OpenUSD artifact must use its canonical assetidentifier.");
            }
            budget.ChargeWork(item.VersionXid.Length + 1L);
            var path = RegistryPath.Parse(item.VersionXid);
            var resource = ReadResourceId(path, containerMember);
            if (IsContainerVersionReference(identifier, path))
            {
                throw FederationJson.Invalid("A specific Registry Version XID cannot be an OpenUSD asset identifier.");
            }
            containerMember ??= path;
            if (!assets.TryAdd(identifier, item) || !resources.Add(resource))
            {
                throw FederationJson.Invalid("OpenUSD inventory repeats an assetidentifier or Resource.");
            }
            if (item.AssetKind == "RootLayer")
            {
                if (root is not null)
                {
                    throw FederationJson.Invalid("The captured OpenUSD Asset Container contains more than one RootLayer.");
                }
                root = item;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (root is null)
        {
            throw FederationJson.Invalid("The captured OpenUSD Asset Container has no RootLayer.");
        }
        if (rootIdentifier is not null && (NormalizeIdentifier(rootIdentifier, budget, cancellationToken) != rootIdentifier ||
            rootIdentifier != root.AssetIdentifier))
        {
            throw FederationJson.Invalid("The selected OpenUSD rootlayer does not identify a captured RootLayer.");
        }
        var pending = new Queue<(OpenUsdArtifactVersion Asset, int Depth)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<OpenUsdArtifactVersion>();
        Add(root, 0);
        while (pending.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (asset, depth) = current;
            var dependencies = new List<string>();
            foreach (var dependency in asset.DependsOn)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = NormalizeIdentifier(dependency, budget, cancellationToken);
                if (name != dependency)
                {
                    throw FederationJson.Invalid("An OpenUSD dependency must use the supplying Resource's exact assetidentifier.");
                }
                if (model is null ? IsContainerVersionReference(name, containerMember!) :
                    OpenUsdIdentifiers.IsModeledVersionReference(name, model))
                {
                    throw FederationJson.Invalid("A specific Registry Version XID cannot be an OpenUSD dependency identifier.");
                }
                var bracket = name.IndexOf('[', StringComparison.Ordinal);
                if (bracket > 0 && name.EndsWith(']') && assets.TryGetValue(name[..bracket], out var package))
                {
                    if (!package.IsUsdz) { throw FederationJson.Invalid("The selected outer artifact is not a USDZ package."); }
                    OpenUsdPackageMembers.ValidateMemberSelector(name.AsSpan(bracket + 1), budget, cancellationToken);
                    onPackageMember?.Invoke(package.AssetIdentifier, name);
                    Add(package, depth + 1);
                }
                else if (assets.TryGetValue(name, out var direct))
                {
                    Add(direct, depth + 1);
                }
                else
                {
                    throw new FederationException(FederationErrorCode.Unavailable,
                        "A declared OpenUSD dependency has no artifact or canonical package in the captured Asset Container.");
                }
                dependencies.Add(dependency);
            }
            result.Add(asset with { DependsOn = dependencies.AsReadOnly() });
        }
        return result.AsReadOnly();

        void Add(OpenUsdArtifactVersion asset, int depth)
        {
            if (seen.Add(asset.AssetIdentifier))
            {
                budget.CheckDepth(depth);
                pending.Enqueue((asset, depth));
            }
        }
    }

    private static bool IsContainerVersionReference(string identifier, RegistryPath containerMember) =>
        OpenUsdIdentifiers.ParseVersionReference(identifier) is { } reference &&
        reference.GroupType == containerMember.GroupType && reference.ResourceType == containerMember.ResourceType;

    internal static string NormalizeIdentifier(string identifier, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(identifier.Length + 1L);
        try
        {
            return OpenUsdIdentifiers.NormalizeAssetIdentifier(identifier, budget.Limits.MaxObjectBytes, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "An OpenUSD closure identifier is invalid after normalization.", innerException: exception);
        }
        catch (InvalidDataException exception)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "An OpenUSD closure identifier exceeds the source byte limit.", innerException: exception);
        }
    }

    private static void ValidateAssetKind(OpenUsdArtifactVersion version)
    {
        if (version.AssetKind is not ("RootLayer" or "SubLayer" or "Reference" or "Payload" or "Texture" or
            "Package" or "MaterialX" or "Volume" or "SchemaPlugin" or "GeneratedSchema" or "Manifest"))
        {
            throw FederationJson.Invalid("A captured OpenUSD artifact must declare a recognized assetkind.");
        }
        if (OpenUsdIdentifiers.RequiredPluginArtifactFormat(version.AssetKind) is { } requiredFormat &&
            !string.Equals(version.Format, requiredFormat, StringComparison.OrdinalIgnoreCase))
        {
            throw FederationJson.Invalid($"A captured {version.AssetKind} artifact must use the {requiredFormat} format.");
        }
    }

    private static string ReadResourceId(RegistryPath path, RegistryPath? containerMember, bool allowResources = false)
    {
        if (path.Kind != RegistryPathKind.Version && !(allowResources && path.Kind == RegistryPathKind.Resource) ||
            path.HasView ||
            containerMember is not null && (path.GroupType != containerMember.GroupType ||
                !Equals(path.GroupId, containerMember.GroupId) || path.ResourceType != containerMember.ResourceType))
        {
            throw FederationJson.Invalid("OpenUSD inventory entries must be exact Versions in one Asset Container.");
        }
        return path.ResourceId!.Value;
    }
}
