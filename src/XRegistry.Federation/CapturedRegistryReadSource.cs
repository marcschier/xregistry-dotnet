// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>Reads a complete captured Core document-view graph and explicitly associated exact documents without live acquisition.</summary>
/// <remarks>
/// Direct constructor callers verify publication descriptors and supply the captured compiled model and authorized snapshot context.
/// This checks containment, model agreement and navigation, not domain closure or every Core metadata constraint.
/// Original bytes are retained independently; reads do not import, update or regenerate Registry state.
/// </remarks>
public sealed class CapturedRegistryReadSource : IFederationReadSource
{
    private sealed record Entity(string Xid, string[] Parts, string Pointer, JsonElement Value);
    private sealed record InlineDocument(JsonElement Value, RegistryDocumentFormat? Format, string? ContentType,
        RegistryDocumentTextEncoding? Encoding);
    private sealed record GroupContext(RegistryGroupDefinition Definition,
        RegistryGroupDefinition ObservableDefinition, RegistryJson EqualsMetadata);
    private sealed record MetadataShape(IReadOnlyDictionary<string, RegistryAttributeDefinition> Definitions,
        IReadOnlySet<string> Excluded);
    private static readonly UTF8Encoding s_utf8 = new(true, true);
    private readonly Dictionary<string, Entity> _entities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entity[]> _collections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GroupContext> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FederationDocument> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InlineDocument> _inlineDocuments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _encodedDocumentLengths = new(StringComparer.Ordinal);
    private readonly ReadOnlyMemory<byte> _registryBytes;
    private readonly FederationReadBudget _budget;
    internal Func<NativeRegistryContext, WotCompatibilityClaim, bool>? AcceptWotClaim => _budget.AcceptWotClaim;
    internal Func<NativeRegistryContext, string, bool>? HasWotClaim => _budget.HasWotClaim;
    private readonly VersionMatchingConstraints _matchingAttributes = new();
    private readonly Dictionary<IReadOnlyDictionary<string, RegistryAttributeDefinition>, MetadataShape>
        _metadataShapes = new(ReferenceEqualityComparer.Instance);
    private readonly JsonElement _root;
    private PublicationOpenedSnapshot? _publicationSnapshot;

    /// <summary>Captures owned metadata and document associations under one immutable snapshot identity.</summary>
    public CapturedRegistryReadSource(ReadOnlyMemory<byte> registryJson, RegistryModel model,
        NativeRegistryContext context, IReadOnlyDictionary<string, FederationDocument> documents,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
        : this(registryJson, model, context, documents, budget, true, cancellationToken)
    {
    }

    internal CapturedRegistryReadSource(ReadOnlyMemory<byte> registryJson, RegistryModel model,
        NativeRegistryContext context, IReadOnlyDictionary<string, FederationDocument> documents,
        FederationReadBudget? budget, bool chargeSource, CancellationToken cancellationToken,
        bool registryReadReserved = false)
        : this(registryJson, model, context, documents, budget, chargeSource, registryReadReserved, default,
            retainVerifiedBytes: false, cancellationToken)
    {
    }

    private CapturedRegistryReadSource(ReadOnlyMemory<byte> registryJson, RegistryModel model,
        NativeRegistryContext context, IReadOnlyDictionary<string, FederationDocument> documents,
        FederationReadBudget? budget, bool chargeSource, bool registryReadReserved, JsonElement validatedRoot,
        bool retainVerifiedBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(documents);
        cancellationToken.ThrowIfCancellationRequested();
        if (!context.IsImmutable)
        {
            throw new ArgumentException("A captured graph requires an immutable retained snapshot context.", nameof(context));
        }
        Model = model;
        _budget = budget ?? new();
        if (chargeSource) { _budget.ChargeSource(); }
        _budget.CheckObjectBytes(registryJson.Length);
        if (!registryReadReserved)
        {
            _budget.ChargeBytes(registryJson.Length);
            _budget.ChargeObject();
        }
        _registryBytes = retainVerifiedBytes ? registryJson : registryJson.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(_registryBytes.Span)).ToLowerInvariant();
        if (context.RootSha256 is not null && context.RootSha256 != digest)
        {
            throw new FederationException(FederationErrorCode.IntegrityError, "Captured Registry bytes disagree with the selected root commitment.");
        }
        _root = validatedRoot.ValueKind == JsonValueKind.Undefined
            ? FederationJson.Parse(_registryBytes, _budget, cancellationToken)
            : validatedRoot;
        Context = new(context.Binding, context.Source, context.Revision, true, digest)
        {
            RegistryUri = FederationSyntax.RegistryIdentity(_root),
            RootIdentityChecked = true,
            RootPath = context.RootPath,
            RequestedRevision = context.RequestedRevision,
            CatalogOrigin = context.CatalogOrigin,
            FileOrigin = context.FileOrigin
        };
        Context.CheckIdentity(context.RegistryUri);
        if (FederationJson.String(_root, "specversion") != "1.0-rc4")
        {
            throw new FederationException(FederationErrorCode.UnsupportedVersion, "Unsupported captured Core version.");
        }
        try { _ = RegistryId.Parse(FederationJson.String(_root, "registryid")); }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        var hasModel = _root.TryGetProperty("model", out var fullModel);
        var hasSource = _root.TryGetProperty("modelsource", out var modelSource);
        if (!hasModel && !hasSource ||
            hasModel && !Equal(fullModel, model.EffectiveModel.RootElement, cancellationToken) ||
            hasSource && !(hasModel && IsEmptyModelSource(modelSource)) &&
                !Equal(modelSource, model.Source.RootElement, cancellationToken))
        {
            throw FederationJson.Invalid("The captured Registry model material disagrees with the supplied compiled model.");
        }
        Capabilities = FederationJson.Required(_root, "capabilities");
        CapturedCapabilityValidation.Validate(Capabilities, _budget, cancellationToken);
        IndexEntity(_root, [], "", cancellationToken);
        ValidateCapturedAliasConstraints(cancellationToken);
        ValidateCapturedApiAliases(includeDomainMetadata: false, cancellationToken);
        foreach (var (xid, document) in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(document);
            var key = ReserveDocument(xid, document.Length, cancellationToken);
            CheckEncodedDocument(key, document.ExactBytes, cancellationToken);
            CheckInlineDocument(key, document.ExactBytes, cancellationToken);
            _documents.Add(key, document);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <inheritdoc />
    public NativeRegistryContext Context { get; }
    /// <inheritdoc />
    public RegistryModel Model { get; }
    /// <inheritdoc />
    public JsonElement Capabilities { get; }

    /// <summary>Retains the documents of an already verified Publication snapshot without reopening its channel.</summary>
    /// <remarks>
    /// All association identities, declared sizes, and retained Document media types are checked before document
    /// acquisition, including the use of Base64 for inlined empty Documents and agreement with declared sizes.
    /// An offline-complete manifest
    /// must associate every captured document-bearing Version. Base64 representations are then compared in bounded
    /// chunks against the acquired bytes. Later reads use retained bytes only.
    /// Publication provenance remains in the supplied snapshot; originRegistry is not interpreted as a document
    /// location. This does not establish domain closure or full graph conformance.
    /// Catalog Version metadata is checked when its Resource model declares the exact Catalog compatibility URI;
    /// that declaration itself is not verified.
    /// API Group and Version format metadata is checked, but API document language validity is not established.
    /// Explicitly compatible Message Groups receive selector checks. Compatible Message Versions receive
    /// context-free metadata and local base/Schema reference type checks, plus applicable owning-Group constraints.
    /// Explicitly compatible Endpoint Groups receive authored-metadata checks without their Resource collections.
    /// Message Schema URI identity, inherited definitions and external dependencies are not resolved here.
    /// An omitted model is compiled from retained modelsource (or the retained effective model when
    /// modelsource is explicitly empty), with local includes only and no external resolver.
    /// For an offline-complete snapshot, a supplied model must agree with the independently reconstructed source
    /// and effective model. Linked snapshots can use a caller-supplied model with externally captured provenance.
    /// </remarks>
    public static ValueTask<CapturedRegistryReadSource> FromPublicationAsync(
        PublicationOpenedSnapshot snapshot, RegistryModel? model = null, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        FromPublicationAsync(snapshot, model, budget, sourceAndRegistryReserved: false, cancellationToken);

    /// <summary>Opens a pinned Publication through its authorized bindings and checks the materialized graph.</summary>
    /// <remarks>Uses one budget for the manifest, Registry, required extensions and associated documents.
    /// The reader controls binding authorization, per-Version policy and atomic capture requirements.
    /// Publication failures retain their diagnostic as the inner exception of a Federation failure.</remarks>
    public static async ValueTask<CapturedRegistryReadSource> OpenPublicationAsync(
        PublicationReadClient reader, PublicationOpenRecord record, RegistryModel? model = null,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        try
        {
            var snapshot = await OpenPinnedRecordAsync(reader, record, budget, cancellationToken).ConfigureAwait(false);
            return await FromPublicationAsync(snapshot, model, budget, sourceAndRegistryReserved: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PublicationException exception)
        {
            throw FederationException.FromPublication(exception);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
    }

    internal static ValueTask<PublicationOpenedSnapshot> OpenPinnedRecordAsync(PublicationReadClient reader,
        PublicationOpenRecord record, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        if (record.Snapshot.Size > budget.Limits.MaxObjectBytes || record.Registry.Size > budget.Limits.MaxObjectBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The selected manifest or Registry Document exceeds the object limit.");
        }
        ReservePinnedReads((long)record.Snapshot.Size + (long)record.Registry.Size, 2);
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        return reader.WithAccessBudget(ReserveDestination).OpenRecordAsync(record, budget.Limits.MaxObjectBytes,
            ReservePinnedReads, cancellationToken);

        void ReserveDestination(PublicationRegistryAccess access)
        {
            var key = PublicationReferenceComparer.GetAccessIdentityKey(access);
            lock (destinations)
            {
                if (destinations.Contains(key)) { return; }
                budget.ChargeSource();
                destinations.Add(key);
            }
        }

        void ReservePinnedReads(long bytes, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ReserveReads(bytes, count, sourceCount: 0, workCount: bytes);
        }
    }

    internal static async ValueTask<CapturedRegistryReadSource> FromPublicationAsync(
        PublicationOpenedSnapshot snapshot, RegistryModel? model, FederationReadBudget? budget,
        bool sourceAndRegistryReserved, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        var source = FromPublicationMetadata(snapshot, model, budget, cancellationToken, sourceAndRegistryReserved);
        var associations = new Dictionary<string, (PublicationDocument Document, string? ContentType)>(StringComparer.Ordinal);
        foreach (var association in snapshot.Manifest.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (association.Content.Size > budget.Limits.MaxObjectBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "Captured document bytes exceed the object limit.");
            }
            var key = source.ReserveDocument(association.ViewVersion, (long)association.Content.Size, cancellationToken);
            var metadata = source.GetEntity(key).Value;
            string? contentType = null;
            if (metadata.TryGetProperty("contenttype", out var type) && type.ValueKind != JsonValueKind.Null)
            {
                contentType = FederationJson.String(metadata, "contenttype");
                budget.ChargeWork(1L + contentType.Length);
                if (!FederationJson.TryParseConcreteMediaType(contentType, out _))
                {
                    throw FederationJson.Invalid("A retained Publication Version has an invalid Document media type.");
                }
            }
            if (!associations.TryAdd(key, (association, contentType)))
            {
                throw FederationJson.Invalid("A Publication document association repeats a captured exact Version.");
            }
            budget.ChargeRequest();
        }
        if (string.Equals(snapshot.Manifest.Completeness, "offline-complete", StringComparison.Ordinal))
        {
            foreach (var member in source._entities.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (member.Parts.Length == 6 &&
                    DocumentTreeFormat.Resource(source.Model, member.Parts).HasDocument &&
                    !associations.ContainsKey(member.Xid))
                {
                    throw FederationJson.Invalid(
                        $"An offline-complete publication has no document association for '{member.Xid}'.");
                }
            }
        }
        CheckAssociationPolicies();
        foreach (var (key, (association, contentType)) in associations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try
            {
                bytes = await snapshot.ReadDocumentAsync(association.ViewVersion, cancellationToken).ConfigureAwait(false);
            }
            catch (PublicationException exception)
            {
                throw FederationException.FromPublication(exception);
            }
            cancellationToken.ThrowIfCancellationRequested();
            source.CheckEncodedDocument(key, bytes, cancellationToken);
            source.CheckInlineDocument(key, bytes, cancellationToken);
            source._documents.Add(key, FederationDocument.TakeOwnership(bytes, contentType, documentBase: association.Base,
                publicationOrigin: new(association.OriginRegistry, association.OriginVersion, association.Base)));
        }
        CheckAssociationPolicies();
        source.CheckRetainedContextPolicy(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return source;

        void CheckAssociationPolicies()
        {
            if (!snapshot.HasVersionPolicy) { return; }
            foreach (var key in associations.Keys)
            {
                budget.ChargeWork(1L + key.Length);
                source.CheckRetainedDocumentPolicy(key, cancellationToken);
            }
        }
    }

    internal bool HasRetainedPublicationPolicy => _publicationSnapshot is not null;

    internal bool SharesRetainedPublicationPolicy(CapturedRegistryReadSource? other) =>
        ReferenceEquals(_publicationSnapshot, other?._publicationSnapshot);

    internal void CheckRetainedDocumentPolicy(string version, CancellationToken token)
    {
        try { _publicationSnapshot?.CheckRetainedDocumentPolicy(version, token); }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The retained Publication Document Version is no longer authorized.", innerException: exception);
        }
    }

    internal void CheckRetainedContextPolicy(CancellationToken token)
    {
        try { _publicationSnapshot?.CheckRetainedContextPolicy(token); }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The retained Publication context is no longer authorized.", innerException: exception);
        }
    }

    private void ValidatePublicationDomainMetadata(CancellationToken cancellationToken)
    {
        foreach (var member in _entities.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            if (member.Parts.Length is not (2 or 6)) { continue; }
            var group = DocumentTreeFormat.Group(Model, member.Parts);
            try
            {
                if (member.Parts.Length == 2)
                {
                    if (group.Singular == "apigroup")
                    {
                        ChargePublicationDomainField(member.Value, "format", cancellationToken);
                        RegistryDomainRules.ValidateApiGroupMetadata(member.Value, cancellationToken);
                    }
                    if (string.Equals(group.Annotations.ModelCompatibleWith,
                        RegistryDomainRules.EndpointModelUri, StringComparison.Ordinal))
                    {
                        ChargePublicationDomainField(member.Value, "protocol", cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        var includeEmptyMessages = false;
                        if (MediaEndpointSemantics.IsDraftMediaEndpoint(member.Value))
                        {
                            foreach (var messageType in group.Resources.Values)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                _budget.ChargeWork(1L + member.Xid.Length + messageType.Plural.Length);
                                var collection = DocumentTreeFormat.XidPath([.. member.Parts, messageType.Plural]);
                                if (!_collections.TryGetValue(collection, out var messages))
                                {
                                    throw FederationJson.Invalid("A captured Endpoint is missing a modeled Resource collection.");
                                }
                                if (messageType.Plural == "messages" && messages.Length == 0)
                                {
                                    includeEmptyMessages = true;
                                }
                                if (messages.Length != 0 && (messageType.Plural == "messages" ||
                                    RegistryDomainRules.HasMessageGroupContract(group, messageType)))
                                {
                                    MediaEndpointSemantics.RejectMessageResources(messageType.Plural);
                                }
                            }
                        }
                        var metadata = CopyCapturedMetadata(member.Value, _metadataShapes[group.Attributes],
                            JsonLimits(), cancellationToken, includeEmptyMessages);
                        RegistryDomainRules.ValidateEndpointMetadata(metadata.RootElement, cancellationToken);
                    }
                    else if (string.Equals(group.Annotations.ModelCompatibleWith,
                        RegistryDomainRules.MessageModelUri, StringComparison.Ordinal))
                    {
                        ChargePublicationDomainField(member.Value, "envelope", cancellationToken);
                        ChargePublicationDomainField(member.Value, "protocol", cancellationToken);
                        RegistryDomainRules.ValidateMessageGroupMetadata(member.Value, cancellationToken);
                    }
                    continue;
                }

                var resource = DocumentTreeFormat.Resource(Model, member.Parts);
                if (RegistryMetadataValidator.IsApiResource(group, resource))
                {
                    var groupValue = GetEntity(DocumentTreeFormat.XidPath(member.Parts[..2])).Value;
                    ChargePublicationDomainField(member.Value, "format", cancellationToken);
                    ChargePublicationDomainField(groupValue, "format", cancellationToken);
                    RegistryDomainRules.ValidateApiVersionMetadata(member.Value, groupValue, cancellationToken);
                }

                if (string.Equals(resource.Annotations.ModelCompatibleWith,
                    RegistryDomainRules.CatalogModelUri, StringComparison.Ordinal))
                {
                    foreach (var name in new[]
                        { "xregurl", "weburl", "authority", "registrytypes", "labels", "federationprofiles", "relationships" })
                    {
                        ChargePublicationDomainField(member.Value, name, cancellationToken);
                    }
                    RegistryDomainRules.ValidateCatalogMetadata(member.Value, cancellationToken);
                }
                if (string.Equals(resource.Annotations.ModelCompatibleWith,
                    RegistryDomainRules.MessageModelUri, StringComparison.Ordinal))
                {
                    foreach (var name in new[]
                        { "basemessage", "protocol", "protocoloptions", "envelope", "envelopeoptions",
                            "envelopemetadata", "datacontenttype", "dataschemaformat", "dataschemauri", "dataschemaxid" })
                    {
                        ChargePublicationDomainField(member.Value, name, cancellationToken);
                    }
                    RegistryDomainRules.ValidateMessageMetadata(member.Value, cancellationToken);
                    RegistryDomainRules.ValidateMessageBaseReference(member.Value, Model, cancellationToken);
                    RegistryDomainRules.ValidateMessageSchemaReferenceType(member.Value, Model, cancellationToken);
                    if (RegistryDomainRules.HasMessageGroupContract(group, resource))
                    {
                        var groupValue = GetEntity(DocumentTreeFormat.XidPath(member.Parts[..2])).Value;
                        ChargePublicationDomainField(groupValue, "envelope", cancellationToken);
                        ChargePublicationDomainField(groupValue, "protocol", cancellationToken);
                        RegistryDomainRules.ValidateMessageGroupConstraints(
                            member.Value, group, resource, groupValue, cancellationToken);
                    }
                }
            }
            catch (RegistryException exception)
            {
                throw FederationJson.FromCore(exception);
            }
        }
        ValidateCapturedApiAliases(includeDomainMetadata: true, cancellationToken);
    }

    private void ValidateCapturedAliasConstraints(CancellationToken cancellationToken)
    {
        foreach (var alias in _entities.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            if (alias.Parts.Length != 4) { continue; }
            var meta = GetEntity(alias.Xid + "/meta").Value;
            if (!meta.TryGetProperty("xref", out var xref)) { continue; }
            var group = _groups[DocumentTreeFormat.XidPath(alias.Parts[..2])];
            var definition = DocumentTreeFormat.Resource(Model, alias.Parts);
            var resource = group.ObservableDefinition.Resources.TryGetValue(definition.Plural, out var member)
                ? member
                : definition;
            var constrained = false;
            foreach (var constraint in group.ObservableDefinition.Constraints.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                if (constraint.ResourceType == resource.Plural &&
                    (constraint.EnumValues.Count != 0 || constraint.EqualsAttribute is not null))
                {
                    constrained = true;
                    break;
                }
            }
            if (!constrained) { continue; }
            var target = DocumentTreeFormat.XidPath(FederationSyntax.Xid(xref.GetString()!));
            if (!_entities.TryGetValue(target + "/meta", out var targetMeta) ||
                targetMeta.Value.TryGetProperty("xref", out _))
            {
                continue;
            }

            // Referring-Group defaults are never applied to the target's Versions.
            try
            {
                foreach (var version in _collections[target + "/versions"])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _budget.ChargeWork();
                    var projected = Copy(version.Value);
                    projected[resource.Singular + "id"] = alias.Parts[3];
                    projected["xid"] = alias.Xid + "/versions/" + Uri.EscapeDataString(version.Parts[5]);
                    var limits = JsonLimits();
                    RegistryMetadataValidator.ValidateGroupConstraints(
                        RegistryJson.Create(writer => projected.WriteTo(writer), limits), group.ObservableDefinition,
                        resource, group.EqualsMetadata.RootElement, limits, _budget.ChargeWork,
                        cancellationToken);
                }
            }
            catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        }
    }

    private void ValidateCapturedApiAliases(bool includeDomainMetadata, CancellationToken cancellationToken)
    {
        var hasApiResources = false;
        foreach (var group in Model.Groups.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            if (group.Singular != "apigroup") { continue; }
            foreach (var resource in group.Resources.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                if (RegistryMetadataValidator.IsApiResource(group, resource))
                {
                    hasApiResources = true;
                    break;
                }
            }
            if (hasApiResources) { break; }
        }
        if (!hasApiResources) { return; }

        foreach (var alias in _entities.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            if (alias.Parts.Length != 4) { continue; }
            var group = DocumentTreeFormat.Group(Model, alias.Parts);
            var resource = DocumentTreeFormat.Resource(Model, alias.Parts);
            if (!RegistryMetadataValidator.IsApiResource(group, resource)) { continue; }
            var meta = GetEntity(alias.Xid + "/meta").Value;
            if (!meta.TryGetProperty("xref", out var xref)) { continue; }
            var target = DocumentTreeFormat.XidPath(FederationSyntax.Xid(xref.GetString()!));
            if (!_entities.TryGetValue(target + "/meta", out var targetMeta) ||
                targetMeta.Value.TryGetProperty("xref", out _))
            {
                continue;
            }

            var versions = _collections[target + "/versions"];
            var ordered = includeDomainMetadata ? null : new List<CapturedVersionOrdering.Version>(versions.Length);
            var groupKey = DocumentTreeFormat.XidPath(alias.Parts[..2]);
            var groupValue = GetEntity(groupKey).Value;
            foreach (var version in versions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                ordered?.Add(new(version.Parts[5], FederationJson.String(version.Value, "ancestorid"), version.Value));
                if (includeDomainMetadata)
                {
                    try
                    {
                        ChargePublicationDomainField(version.Value, "format", cancellationToken);
                        ChargePublicationDomainField(groupValue, "format", cancellationToken);
                        RegistryDomainRules.ValidateApiVersionMetadata(version.Value, groupValue, cancellationToken);
                    }
                    catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
                }
            }
            if (ordered is not null)
            {
                // Target matching is already checked in its own Group; alias Group defaults do not apply.
                VersionMatchingConstraints.ValidateCapturedApiAlias(resource, ordered, _budget, cancellationToken);
            }
        }
    }

    private void ChargePublicationDomainField(JsonElement metadata, string name, CancellationToken cancellationToken)
        => FederationJson.ChargeDomainField(metadata, name, _budget, cancellationToken);

    /// <summary>Returns the original captured Registry representation, not a serialization of a read result.</summary>
    public byte[] GetExactRegistryBytes()
    {
        CheckRetainedContextPolicy(CancellationToken.None);
        var copy = _registryBytes.ToArray();
        CheckRetainedContextPolicy(CancellationToken.None);
        return copy;
    }

    internal bool MatchesRegistryBytes(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        CheckRetainedContextPolicy(token);
        return _registryBytes.Span.SequenceEqual(bytes);
    }

    internal IEnumerable<(string Xid, string Kind, JsonElement Version)> ResourceMetadata(
        FederationReadBudget budget, CancellationToken token)
    {
        foreach (var member in _entities.Values)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (member.Parts.Length != 4) { continue; }
            var resource = DocumentTreeFormat.Resource(Model, member.Parts);
            if (resource.HasDocument && SelectionMetadata(member) is { } version)
            {
                yield return (member.Xid, resource.Singular, version);
            }
        }
    }

    internal IEnumerable<string> DocumentVersionXids(FederationReadBudget budget, CancellationToken token)
    {
        foreach (var member in _entities.Values)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (member.Parts.Length == 6 && DocumentTreeFormat.Resource(Model, member.Parts).HasDocument)
            {
                yield return member.Xid;
            }
        }
    }

    internal void RequireDocumentIdentityTarget(string xid, bool version)
    {
        if (!_entities.TryGetValue(xid, out var entity) || entity.Parts.Length != (version ? 6 : 4) ||
            !DocumentTreeFormat.Resource(Model, entity.Parts).HasDocument)
        {
            throw FederationJson.Invalid("The document identity target is absent or has the wrong scope in the captured Registry.");
        }
    }

    internal JsonElement GetCapturedVersionMetadata(string versionXid)
    {
        if (!_entities.TryGetValue(versionXid, out var entity) || entity.Parts.Length != 6)
        {
            throw FederationJson.Invalid("The retained Registry has no metadata for the exact Version.");
        }
        return entity.Value;
    }

    internal bool IsCapturedDocumentOwner(string resourceXid, string ownerXid, FederationReadBudget budget,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + resourceXid.Length + ownerXid.Length);
        var key = DocumentTreeFormat.XidPath(FederationSyntax.Xid(resourceXid));
        if (!_entities.TryGetValue(key + "/meta", out var resource)) { return false; }
        if (!resource.Value.TryGetProperty("xref", out _))
        {
            return StringComparer.Ordinal.Equals(key, ownerXid);
        }

        var target = FederationJson.String(resource.Value, "xref");
        budget.ChargeWork(1L + target.Length);
        var targetKey = DocumentTreeFormat.XidPath(FederationSyntax.Xid(target));
        return StringComparer.Ordinal.Equals(targetKey, ownerXid) &&
            _entities.TryGetValue(targetKey + "/meta", out var owner) &&
            !owner.Value.TryGetProperty("xref", out _);
    }

    internal static CapturedRegistryReadSource FromPublicationMetadata(PublicationOpenedSnapshot snapshot,
        RegistryModel? model, FederationReadBudget budget, CancellationToken cancellationToken,
        bool sourceAndRegistryReserved = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.Manifest.Registry.Size > budget.Limits.MaxObjectBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "Captured Registry bytes exceed the object limit.");
        }
        var context = new NativeRegistryContext("publication", snapshot.Manifest.Scope,
            snapshot.Manifest.SnapshotId, true, snapshot.Manifest.Registry.Digest["sha256:".Length..]);
        try
        {
            var registryBytes = snapshot.ReadRetainedRegistryBytes(cancellationToken);
            JsonElement root = default;
            if (model is null || string.Equals(snapshot.Manifest.Completeness, "offline-complete", StringComparison.Ordinal))
            {
                root = FederationJson.Parse(registryBytes, budget, cancellationToken);
                var retainedModel = CompileCapturedModel(root, budget, cancellationToken, out var fromEffectiveModel);
                if (model is not null &&
                    (!fromEffectiveModel &&
                        !FederationJson.EqualBounded(model.Source.RootElement, retainedModel.Source.RootElement, budget, cancellationToken) ||
                     !FederationJson.EqualBounded(model.EffectiveModel.RootElement, retainedModel.EffectiveModel.RootElement, budget, cancellationToken)))
                {
                    throw FederationJson.Invalid("The supplied model disagrees with the independently reconstructed captured model.");
                }
                model = retainedModel;
            }
            snapshot.CheckRetainedContextPolicy(cancellationToken);
            var source = new CapturedRegistryReadSource(registryBytes, model, context,
                new Dictionary<string, FederationDocument>(StringComparer.Ordinal), budget, chargeSource: !sourceAndRegistryReserved,
                registryReadReserved: sourceAndRegistryReserved, root, retainVerifiedBytes: true, cancellationToken)
            {
                _publicationSnapshot = snapshot.HasVersionPolicy ? snapshot : null
            };
            source.ValidatePublicationDomainMetadata(cancellationToken);
            source.CheckRetainedContextPolicy(cancellationToken);
            return source;
        }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The retained Publication context is no longer authorized.", innerException: exception);
        }
    }

    internal void ValidateSelectedPublicationDocument(string xid, byte[] bytes, CancellationToken cancellationToken)
    {
        var key = ReserveDocument(xid, bytes.Length, cancellationToken);
        CheckEncodedDocument(key, bytes, cancellationToken);
        CheckInlineDocument(key, bytes, cancellationToken);
    }

    internal IEnumerable<KeyValuePair<string, FederationDocument>> DocumentAssociations => _documents;

    internal string? GetRetainedDocumentBase(string versionXid) =>
        _documents.TryGetValue(versionXid, out var document) ? document.Base : null;

    /// <inheritdoc />
    public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        Context.CheckIdentity(request.ExpectedRegistryUri);
        _budget.ChargeWork();
        if (request.Representation != FederationRepresentation.DocumentView)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "A captured document view does not supply a binding API view.");
        }
        CheckRetainedContextPolicy(cancellationToken);
        var key = DocumentTreeFormat.XidPath(request.Parts);
        if (request.Parts.Length >= 5 && request.Parts[4] == "versions" &&
            GetEntity(DocumentTreeFormat.XidPath(request.Parts[..4]) + "/meta").Value.TryGetProperty("xref", out _))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "Alias-Version document view is not defined.");
        }
        if (request.Operation == FederationOperation.Document)
        {
            return ValueTask.FromResult(ReadDocument(key, request.Parts, cancellationToken));
        }
        if (request.Operation == FederationOperation.Capabilities)
        {
            return ValueTask.FromResult(Metadata(key, Capabilities.WriteTo, cancellationToken));
        }
        if (request.Operation == FederationOperation.Model)
        {
            var interpreted = _root.TryGetProperty("model", out var fullModel)
                ? fullModel : Model.EffectiveModel.RootElement;
            return ValueTask.FromResult(Metadata(key, writer =>
            {
                writer.WriteStartObject();
                WriteModel("model", interpreted, writer);
                if (_root.TryGetProperty("modelsource", out var modelSource))
                {
                    WriteModel("modelsource", modelSource, writer);
                }
                writer.WriteEndObject();
            }, cancellationToken));
        }
        if (request.Operation == FederationOperation.Collection)
        {
            if (!_collections.TryGetValue(key, out var members)) { throw NotFound(); }
            if (request.Selector is { } selector)
            {
                Entity? match = null;
                var ambiguous = false;
                foreach (var member in members)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _budget.ChargeWork();
                    var value = SelectionMetadata(member);
                    if (value is { } metadata && selector.Matches(
                        metadata.TryGetProperty("labels", out var labels) ? labels : default, _budget, cancellationToken))
                    {
                        ambiguous |= match is not null;
                        match = member;
                    }
                }
                if (match is null || ambiguous)
                {
                    throw new FederationException(ambiguous ? FederationErrorCode.Ambiguous : FederationErrorCode.NotFound,
                        "The captured collection does not have exactly one literal-label match.");
                }
                return ValueTask.FromResult(EntityResult(match, cancellationToken));
            }
            return ValueTask.FromResult(Metadata(key, writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", "collection");
                writer.WriteString("xid", key);
                writer.WriteBoolean("complete", true);
                writer.WriteStartObject("entities");
                writer.Flush();
                _budget.CheckResultBytes(writer.BytesCommitted + 2);
                foreach (var member in members)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _budget.ChargeWork();
                    var name = member.Parts[^1];
                    writer.WritePropertyName(name);
                    writer.Flush();
                    _budget.CheckResultBytes(writer.BytesCommitted + 4); // Empty member object and both closing braces.
                    Materialize(member, "/entities/" + DocumentViewNavigation.PointerToken(name), cancellationToken)
                        .WriteTo(writer);
                    writer.Flush();
                    _budget.CheckResultBytes(writer.BytesCommitted + 2);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, cancellationToken));
        }
        return ValueTask.FromResult(EntityResult(GetEntity(key), cancellationToken));

        void WriteModel(string name, JsonElement value, Utf8JsonWriter writer)
        {
            FederationJson.CountWork(value, _budget, cancellationToken);
            writer.WritePropertyName(name);
            value.WriteTo(writer);
            writer.Flush();
            _budget.CheckResultBytes(writer.BytesCommitted + 1);
        }
    }

    private void IndexEntity(JsonElement value, string[] parts, string pointer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _budget.ChargeWork();
        _budget.CheckDepth(parts.Length);
        FederationJson.RequireObject(value);
        var xid = DocumentTreeFormat.XidPath(parts);
        if (!FederationSyntax.SameXid(FederationJson.String(value, "xid"), xid) || value.TryGetProperty("shortself", out _))
        {
            throw FederationJson.Invalid("Captured entity identity disagrees with its containment or contains API-only shortself.");
        }
        CheckNavigation(value, "self", pointer, token);
        if (parts.Length is 0 or 2 or 6 ||
            parts.Length == 5 && !value.TryGetProperty("xref", out _))
        {
            CheckCommonMetadata(value, token);
        }
        if (parts.Length is 4 or 6 && value.TryGetProperty("documenturl", out _))
        {
            throw FederationJson.Invalid("A captured document view must omit documenturl.");
        }
        if (parts.Length == 6)
        {
            foreach (var name in DocumentViewVersionFields.Validation)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                if (value.TryGetProperty(name, out _))
                {
                    throw FederationJson.Invalid($"A captured Version must omit {name} in document view.");
                }
            }
        }
        var item = new Entity(xid, parts, pointer, value);
        if (!_entities.TryAdd(xid, item)) { throw FederationJson.Invalid("Duplicate captured entity identity."); }
        var idName = parts.Length switch
        {
            2 => Model.Groups[parts[0]].Singular + "id",
            >= 4 => DocumentTreeFormat.Resource(Model, parts).Singular + "id",
            _ => "registryid"
        };
        if (parts.Length > 0 &&
                FederationJson.String(value, idName) != parts[parts.Length == 2 ? 1 : 3] ||
            parts.Length == 6 && FederationJson.String(value, "versionid") != parts[5])
        {
            throw FederationJson.Invalid("Captured entity ID attributes disagree with its containment.");
        }
        if (parts.Length is 0 or 2 or 6 ||
            parts.Length == 5 && !value.TryGetProperty("xref", out _))
        {
            CheckModeledMetadata(value, parts, token);
        }
        if (parts.Length == 6)
        {
            var resource = DocumentTreeFormat.Resource(Model, parts);
            if (resource.HasDocument) { CheckDocumentRepresentation(value, xid, resource, token); }
        }
        if (parts.Length == 2)
        {
            _groups.Add(xid, CreateGroupContext(Model.Groups[parts[0]], value, token));
        }
        if (parts.Length == 4)
        {
            var allowed = DocumentTreeFormat.Resource(Model, parts).ResourceAttributes;
            foreach (var property in value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork(1L + property.Name.Length);
                if (!allowed.ContainsKey(property.Name))
                {
                    throw FederationJson.Invalid($"Captured Resource attribute '{property.Name}' is outside its document-view projection.");
                }
            }
            var meta = FederationJson.Required(value, "meta");
            IndexEntity(meta, [.. parts, "meta"], pointer + "/meta", token);
            CheckNavigation(value, "metaurl", pointer + "/meta", token);
            if (meta.TryGetProperty("xref", out _))
            {
                FederationJson.Fields(meta, idName, "self", "xid", "xref");
                var target = FederationSyntax.Xid(FederationJson.String(meta, "xref"));
                if (target.Length != 4 || !Model.Groups.TryGetValue(target[0], out var targetGroup) ||
                    !targetGroup.Resources.TryGetValue(target[2], out var targetResource) ||
                    !ReferenceEquals(DocumentTreeFormat.Resource(Model, parts), targetResource))
                {
                    throw FederationJson.Invalid("A captured alias must identify a Resource of the same model type.");
                }
                if (value.TryGetProperty("versions", out var aliases))
                {
                    FederationJson.RequireObject(aliases);
                    if (aliases.EnumerateObject().Any())
                    {
                        throw FederationJson.Invalid("A captured alias must not supply its own Versions.");
                    }
                }
                return;
            }
        }
        IEnumerable<string> names = parts.Length switch
        {
            0 => Model.Groups.Keys,
            2 => Model.Groups[parts[0]].Resources.Keys,
            4 => ["versions"],
            _ => []
        };
        foreach (var name in names)
        {
            token.ThrowIfCancellationRequested();
            var map = FederationJson.Required(value, name);
            FederationJson.RequireObject(map);
            var members = map.EnumerateObject().ToArray();
            if (value.TryGetProperty(name + "count", out var countValue) &&
                !CountMatches(countValue, members.Length, token))
            {
                throw FederationJson.Invalid("A captured collection is incomplete or disagrees with its count.");
            }
            var collectionPointer = pointer + "/" + DocumentViewNavigation.PointerToken(name);
            if (value.TryGetProperty(name + "url", out _)) { CheckNavigation(value, name + "url", collectionPointer, token); }
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indexed = new List<Entity>();
            foreach (var member in members)
            {
                if (!FederationSyntax.Id(member.Name) || !ids.Add(member.Name))
                {
                    throw FederationJson.Invalid("Captured collection IDs are invalid or collide under Core uniqueness rules.");
                }
                string[] childParts = [.. parts, name, member.Name];
                IndexEntity(member.Value, childParts,
                    collectionPointer + "/" + DocumentViewNavigation.PointerToken(member.Name), token);
                indexed.Add(GetEntity(DocumentTreeFormat.XidPath(childParts)));
            }
            _collections.Add(DocumentTreeFormat.XidPath([.. parts, name]), indexed.ToArray());
        }
        if (parts.Length == 4)
        {
            var meta = GetEntity(xid + "/meta").Value;
            var defaultId = FederationJson.String(meta, "defaultversionid");
            if (!_entities.ContainsKey(xid + "/versions/" + Uri.EscapeDataString(defaultId)))
            {
                throw FederationJson.Invalid("Captured default-Version metadata is absent from the complete Version set.");
            }
            CheckNavigation(meta, "defaultversionurl", pointer + "/versions/" + DocumentViewNavigation.PointerToken(defaultId), token);
            var definition = DocumentTreeFormat.Resource(Model, parts);
            var versions = _collections[xid + "/versions"];
            if (definition.MaxVersions > 0 && versions.Length > definition.MaxVersions)
            {
                throw FederationJson.Invalid("The complete Version set exceeds the captured model's retention limit.");
            }
            var sticky = CapturedVersionOrdering.Sticky(meta, definition);
            var ancestors = new Dictionary<string, string>(versions.Length, StringComparer.Ordinal);
            var ordered = new List<CapturedVersionOrdering.Version>(versions.Length);
            foreach (var version in versions)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                if (!version.Value.TryGetProperty("isdefault", out var isDefault) ||
                    isDefault.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                    isDefault.GetBoolean() != string.Equals(version.Parts[5], defaultId, StringComparison.Ordinal))
                {
                    throw FederationJson.Invalid("A captured Version's isdefault must be Boolean and agree with Resource Meta.");
                }
                var ancestor = FederationJson.String(version.Value, "ancestorid");
                ancestors.Add(version.Parts[5], ancestor);
                ordered.Add(new(version.Parts[5], ancestor, version.Value));
            }
            VersionAncestry.Validate(ancestors, definition.SingleVersionRoot, _budget, token);
            CapturedVersionOrdering.Validate(ordered, definition, defaultId, sticky, _budget, token);
            var group = _groups[DocumentTreeFormat.XidPath(parts[..2])];
            _matchingAttributes.ValidateCaptured(definition, group.Definition, ordered, _budget, token);
            var checkConstraints = false;
            foreach (var constraint in group.ObservableDefinition.Constraints.Values)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                if (constraint.ResourceType == definition.Plural &&
                    (constraint.DefaultValue.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
                     constraint.EnumValues.Count != 0 || constraint.EqualsAttribute is not null))
                {
                    checkConstraints = true;
                    break;
                }
            }
            if (checkConstraints)
            {
                try
                {
                    foreach (var version in versions)
                    {
                        token.ThrowIfCancellationRequested();
                        CheckStoredConstraintDefaults(version.Value, group.ObservableDefinition, definition, token);
                        RegistryMetadataValidator.ValidateGroupConstraints(
                            RegistryJson.FromElement(version.Value, JsonLimits()), group.ObservableDefinition, definition,
                            group.EqualsMetadata.RootElement, JsonLimits(), _budget.ChargeWork, token);
                    }
                }
                catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
            }
        }
    }

    private void CheckStoredConstraintDefaults(JsonElement value, RegistryGroupDefinition group,
        RegistryResourceDefinition resource, CancellationToken token)
    {
        foreach (var constraint in group.Constraints.Values)
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            if (constraint.ResourceType != resource.Plural ||
                constraint.DefaultValue.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                continue;
            }

            var owner = value;
            var hasOwner = true;
            for (var index = 0; index + 1 < constraint.AttributePath.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork(1L + constraint.AttributePath[index].Length);
                if (!owner.TryGetProperty(constraint.AttributePath[index], out var child) ||
                    child.ValueKind == JsonValueKind.Null)
                {
                    hasOwner = false;
                    break;
                }
                if (child.ValueKind != JsonValueKind.Object)
                {
                    throw FederationJson.Invalid("A captured Group default has a non-object parent.");
                }
                owner = child;
            }
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork(1L + constraint.AttributePath[^1].Length);
            if (hasOwner && (!owner.TryGetProperty(constraint.AttributePath[^1], out var actual) ||
                actual.ValueKind == JsonValueKind.Null))
            {
                throw FederationJson.Invalid("A captured Version is missing a stored Group-defaulted value.");
            }
        }
    }

    private void CheckModeledMetadata(JsonElement value, string[] parts, CancellationToken token)
    {
        var group = parts.Length >= 2 ? DocumentTreeFormat.Group(Model, parts) : null;
        var resource = parts.Length >= 4 ? DocumentTreeFormat.Resource(Model, parts) : null;
        var declared = parts.Length switch
        {
            0 => Model.Attributes,
            2 => group!.Attributes,
            5 => resource!.MetaAttributes,
            6 => resource!.Attributes,
            _ => throw FederationJson.Invalid("Unsupported captured metadata kind.")
        };
        if (!_metadataShapes.TryGetValue(declared, out var shape))
        {
            var omitted = new HashSet<string>(StringComparer.Ordinal) { "shortself" };
            if (parts.Length == 0)
            {
                omitted.UnionWith(["model", "modelsource", "capabilities"]);
            }
            if (parts.Length == 6)
            {
                omitted.Add("documenturl");
                omitted.UnionWith(DocumentViewVersionFields.Validation);
            }
            var optional = new HashSet<string>(StringComparer.Ordinal);
            if (parts.Length == 5) { optional.Add("defaultversionsticky"); }
            var collections = parts.Length switch
            {
                0 => Model.Groups.Keys,
                2 => group!.Resources.Keys,
                _ => []
            };
            foreach (var name in collections)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork(1L + name.Length);
                optional.Add(name + "url");
                optional.Add(name + "count");
            }
            var definitions = new Dictionary<string, RegistryAttributeDefinition>(StringComparer.Ordinal);
            foreach (var (name, definition) in declared)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork(1L + name.Length);
                if (definition.IsCollection) { omitted.Add(name); }
                if (omitted.Contains(name)) { continue; }
                definitions.Add(name, optional.Contains(name) || definition.IsDocument
                    ? definition with { Required = false } : definition);
            }
            shape = new(definitions, omitted);
            _metadataShapes.Add(declared, shape);
        }

        try
        {
            var limits = JsonLimits();
            var metadata = CopyCapturedMetadata(value, shape, limits, token);
            var result = RegistryMetadataValidator.Validate(metadata, shape.Definitions, new()
            {
                Model = Model,
                Limits = JsonLimits(),
                ChargeWork = _budget.ChargeWork,
                PreserveStoredValues = true
            }, token);
            foreach (var obligation in result.Obligations)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                // Target types were checked against this authorized captured model; dangling XIDs are legal.
                if (obligation.Kind is not ("matchversions" or "target"))
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "A captured metadata constraint requires additional validation.");
                }
            }
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
    }

    private RegistryJson CopyCapturedMetadata(JsonElement value, MetadataShape shape, RegistryJsonLimits limits,
        CancellationToken cancellationToken, bool includeEmptyMessages = false) => RegistryJson.Create(writer =>
    {
        writer.WriteStartObject();
        foreach (var property in value.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork(1L + property.Name.Length);
            if (shape.Excluded.Contains(property.Name) && !(includeEmptyMessages && property.NameEquals("messages"))) { continue; }
            _budget.ChargeWork(property.Value.GetRawText().Length);
            cancellationToken.ThrowIfCancellationRequested();
            property.WriteTo(writer);
        }
        writer.WriteEndObject();
    }, limits);

    private void CheckDocumentRepresentation(JsonElement value, string xid, RegistryResourceDefinition resource,
        CancellationToken token)
    {
        var singular = resource.Singular;
        var representations = 0;
        foreach (var name in new[] { singular, singular + "base64", singular + "url" })
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork(1L + name.Length);
            if (value.TryGetProperty(name, out var attribute) &&
                (name == singular || attribute.ValueKind != JsonValueKind.Null) &&
                ++representations > 1)
            {
                throw FederationJson.Invalid("A captured Version cannot have multiple Document representations.");
            }
        }

        if (value.TryGetProperty(singular + "base64", out var encoded) && encoded.ValueKind != JsonValueKind.Null)
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork(1L + encoded.GetRawText().Length);
            if (encoded.ValueKind != JsonValueKind.String || !CheckBase64(encoded.GetString()!, token, out var length))
            {
                throw FederationJson.Invalid("A captured Version contains an invalid base64 Document.");
            }
            _encodedDocumentLengths.Add(xid, length);
            token.ThrowIfCancellationRequested();
        }

        if (value.TryGetProperty(singular, out var inline))
        {
            if (inline.ValueKind == JsonValueKind.Null)
            {
                throw FederationJson.Invalid("An empty Document or a JSON null Document must use its base64 representation.");
            }
            var contentType = value.TryGetProperty("contenttype", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString() : null;
            RegistryDocumentFormat? format = null;
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                _budget.ChargeWork(1L + (long)(resource.TypeMap.Count + 1) * (contentType.Length + 1L));
                token.ThrowIfCancellationRequested();
                if (resource.TryResolveDocumentFormat(contentType, out var resolved)) { format = resolved; }
            }
            if (format == RegistryDocumentFormat.Binary ||
                format == RegistryDocumentFormat.String && inline.ValueKind != JsonValueKind.String)
            {
                throw FederationJson.Invalid("A captured inline Document does not match its modeled content type.");
            }

            RegistryDocumentTextEncoding? encoding = format == RegistryDocumentFormat.String
                ? TextEncoding(contentType) : null;
            _inlineDocuments.Add(xid, new(inline, format, contentType, encoding));
            token.ThrowIfCancellationRequested();
        }
    }

    private void CheckEncodedDocument(string xid, ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        var entity = GetEntity(xid);
        var name = DocumentTreeFormat.Resource(Model, entity.Parts).Singular + "base64";
        token.ThrowIfCancellationRequested();
        if (!entity.Value.TryGetProperty(name, out var encoded) || encoded.ValueKind == JsonValueKind.Null) { return; }
        if (encoded.ValueKind != JsonValueKind.String || !CheckBase64(encoded.GetString()!, token, out _, bytes, compare: true))
        {
            throw FederationJson.Invalid("A captured base64 Document disagrees with its associated exact bytes.");
        }
        token.ThrowIfCancellationRequested();
    }

    private static bool CheckBase64(string text, CancellationToken token, out int decodedLength, ReadOnlySpan<byte> bytes = default,
        bool compare = false)
    {
        decodedLength = 0;
        const int chunkChars = 1024;
        Span<char> input = stackalloc char[chunkChars];
        Span<byte> decoded = stackalloc byte[chunkChars / 4 * 3];
        var count = 0;
        var padded = false;
        for (var index = 0; index < text.Length; index++)
        {
            if (index % chunkChars == 0) { token.ThrowIfCancellationRequested(); }
            var character = text[index];
            if (character is ' ' or '\t' or '\r' or '\n') { continue; }
            if (padded) { return false; }
            input[count++] = character;
            if (count != chunkChars) { continue; }
            if (!Convert.TryFromBase64Chars(input, decoded, out var written))
            {
                return false;
            }
            if (compare)
            {
                if (!bytes.StartsWith(decoded[..written])) { return false; }
                bytes = bytes[written..];
            }
            decodedLength += written;
            // A full input chunk can decode short only if its final quartet contains padding.
            padded = written != decoded.Length;
            count = 0;
        }
        token.ThrowIfCancellationRequested();
        if (!Convert.TryFromBase64Chars(input[..count], decoded, out var last)) { return false; }
        decodedLength += last;
        return !compare || bytes.SequenceEqual(decoded[..last]);
    }

    private void CheckInlineDocument(string xid, ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_inlineDocuments.TryGetValue(xid, out var inline)) { return; }
        var matches = inline.Format switch
        {
            RegistryDocumentFormat.Json => InlineJsonMatches(inline.Value, bytes, token),
            RegistryDocumentFormat.String => InlineStringMatches(inline, bytes, token),
            null => InlineJsonMatches(inline.Value, bytes, token) || InlineStringMatches(inline, bytes, token),
            _ => false
        };
        token.ThrowIfCancellationRequested();
        if (!matches)
        {
            throw FederationJson.Invalid("A captured inline Document disagrees with its associated content.");
        }
    }

    private bool InlineJsonMatches(JsonElement inline, ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.StartsWith(s_utf8.Preamble)) { bytes = bytes[s_utf8.Preamble.Length..]; }
        try
        {
            using var document = RegistryJson.ParseDocument(bytes, new RegistryJsonLimits
            {
                MaxBytes = _budget.Limits.MaxObjectBytes,
                MaxDepth = _budget.Limits.MaxJsonDepth,
                MaxNodes = Math.Max(1, bytes.Length)
            });
            token.ThrowIfCancellationRequested();
            return EqualInlineJson(inline, document.RootElement, token);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code is
            "invalid_json" or "invalid_utf8" or "invalid_unicode" or "duplicate_member")
        {
            return false;
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
    }

    private static bool EqualInlineJson(JsonElement left, JsonElement right, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (left.ValueKind != right.ValueKind) { return false; }
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in right.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    properties.Add(property.Name, property.Value);
                }
                var count = 0;
                foreach (var property in left.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    if (!properties.TryGetValue(property.Name, out var value) ||
                        !EqualInlineJson(property.Value, value, token))
                    {
                        return false;
                    }
                    count++;
                }
                return count == properties.Count;
            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength()) { return false; }
                var other = right.EnumerateArray();
                foreach (var item in left.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    _ = other.MoveNext();
                    if (!EqualInlineJson(item, other.Current, token)) { return false; }
                }
                return true;
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return RegistryNumber.FromElement(left).Equals(RegistryNumber.FromElement(right));
            default:
                return true;
        }
    }

    private static bool InlineStringMatches(InlineDocument inline, ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (inline.Value.ValueKind != JsonValueKind.String) { return false; }
        var encoding = inline.Encoding ?? TextEncoding(inline.ContentType);
        if (!encoding.TryDecode(bytes, out var text, out var error))
        {
            if (error == RegistryDocumentTextDecodingError.UnsupportedEncoding)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The captured text Document's character encoding is unsupported.");
            }
            return false;
        }
        var expected = inline.Value.GetString();
        return string.Equals(expected, text, StringComparison.Ordinal);
    }

    private static RegistryDocumentTextEncoding TextEncoding(string? contentType)
    {
        if (RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out var error))
        {
            return encoding;
        }
        var message = error switch
        {
            RegistryDocumentTextEncodingError.InvalidContentType =>
                "The captured text Document's content type cannot identify its character encoding.",
            RegistryDocumentTextEncodingError.AmbiguousCharset =>
                "The captured text Document declares more than one character encoding.",
            _ => "The captured text Document's character encoding is unsupported."
        };
        throw new FederationException(FederationErrorCode.UnsupportedOperation, message);
    }

    private bool CountMatches(JsonElement value, int members, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _budget.ChargeWork();
        if (value.ValueKind != JsonValueKind.Number) { return false; }

        var expected = members.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _budget.ChargeWork((long)value.GetRawText().Length + expected.Length);
        token.ThrowIfCancellationRequested();
        try
        {
            var actual = RegistryNumber.FromElement(value);
            token.ThrowIfCancellationRequested();
            return actual.IsInteger && actual.Significand.Sign >= 0 &&
                actual.Equals(RegistryNumber.Parse(expected));
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
    }

    private void CheckCommonMetadata(JsonElement value, CancellationToken token)
    {
        Check("epoch", RegistryValueType.UInteger);
        Check("createdat", RegistryValueType.Timestamp);
        Check("modifiedat", RegistryValueType.Timestamp);

        void Check(string name, RegistryValueType type)
        {
            token.ThrowIfCancellationRequested();
            var attribute = FederationJson.Required(value, name);
            _budget.ChargeWork(1L + attribute.GetRawText().Length);
            token.ThrowIfCancellationRequested();
            try
            {
                if (!ScalarValues.Matches(type, attribute, out _))
                {
                    throw FederationJson.Invalid($"Captured {name} has an invalid {type} value.");
                }
            }
            catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
            token.ThrowIfCancellationRequested();
        }
    }

    private GroupContext CreateGroupContext(RegistryGroupDefinition definition, JsonElement value, CancellationToken token)
    {
        var limits = JsonLimits();
        try
        {
            var constraints = value.TryGetProperty("constraints", out var instance) ? instance : default;
            var effective = RegistryMetadataValidator.ApplyGroupInstanceConstraints(
                definition, constraints, limits, _budget.ChargeWork, token);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var observableConstraints = new Dictionary<string, RegistryConstraint>(StringComparer.Ordinal);
            foreach (var (key, constraint) in effective.Constraints)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork(1L + key.Length);
                if (constraint.AttributePath.Count == 1 &&
                    DocumentViewVersionFields.Validation.Contains(constraint.AttributePath[0]))
                {
                    continue;
                }
                observableConstraints.Add(key, constraint);
                if (constraint.EqualsPath.Count != 0) { names.Add(constraint.EqualsPath[0]); }
            }
            var observable = observableConstraints.Count == effective.Constraints.Count
                ? effective : effective with
                {
                    Constraints = new System.Collections.ObjectModel.ReadOnlyDictionary<string, RegistryConstraint>(
                        observableConstraints)
                };
            var metadata = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var name in names)
                {
                    token.ThrowIfCancellationRequested();
                    _budget.ChargeWork(1L + name.Length);
                    if (value.TryGetProperty(name, out var item))
                    {
                        FederationJson.CountWork(item, _budget, token);
                        writer.WritePropertyName(name);
                        item.WriteTo(writer);
                    }
                    else if (name.EndsWith("count", StringComparison.Ordinal) &&
                        effective.Resources.ContainsKey(name[..^"count".Length]))
                    {
                        var collection = FederationJson.Required(value, name[..^"count".Length]);
                        FederationJson.RequireObject(collection);
                        var count = 0;
                        foreach (var _ in collection.EnumerateObject())
                        {
                            token.ThrowIfCancellationRequested();
                            _budget.ChargeWork();
                            count++;
                        }
                        writer.WriteNumber(name, count);
                    }
                }
                writer.WriteEndObject();
            }, limits);
            return new(effective, observable, metadata);
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
    }

    private RegistryJsonLimits JsonLimits() => new()
    {
        MaxBytes = _budget.Limits.MaxObjectBytes,
        MaxDepth = _budget.Limits.MaxJsonDepth,
        MaxNodes = (int)Math.Min(int.MaxValue, Math.Max(1, _budget.Limits.MaxWork - _budget.Work))
    };

    private FederationReadResult ReadDocument(string key, string[] parts, CancellationToken token)
    {
        if (!DocumentTreeFormat.Resource(Model, parts).HasDocument)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "This captured Resource type has no document.");
        }
        if (parts.Length is 4 or 6)
        {
            var owner = DocumentTreeFormat.XidPath(parts.Take(4));
            var meta = GetEntity(owner + "/meta").Value;
            if (meta.TryGetProperty("xref", out var xref))
            {
                var target = FederationSyntax.Xid(xref.GetString()!);
                if (target.Length != 4) { throw FederationJson.Invalid("A captured alias must identify a Resource."); }
                owner = DocumentTreeFormat.XidPath(target);
                meta = GetEntity(owner + "/meta").Value;
                if (meta.TryGetProperty("xref", out _))
                {
                    throw NotFound();
                }
            }
            key = owner + "/versions/" + Uri.EscapeDataString(parts.Length == 6
                ? parts[5] : FederationJson.String(meta, "defaultversionid"));
        }
        _ = GetEntity(key);
        if (!_documents.TryGetValue(key, out var document)) { throw NotFound(); }
        _budget.CheckResultBytes(document.Length);
        CheckRetainedDocumentPolicy(key, token);
        CheckRetainedContextPolicy(token);
        token.ThrowIfCancellationRequested();
        return FederationReadResult.FromDocument(key, Context, document);
    }

    private JsonElement? SelectionMetadata(Entity member)
    {
        if (member.Parts.Length != 4) { return member.Value; }
        var owner = member.Xid;
        var meta = GetEntity(owner + "/meta").Value;
        if (meta.TryGetProperty("xref", out var xref))
        {
            owner = DocumentTreeFormat.XidPath(FederationSyntax.Xid(xref.GetString()!));
            if (!_entities.TryGetValue(owner + "/meta", out var target) ||
                target.Value.TryGetProperty("xref", out _))
            {
                return null;
            }
            meta = target.Value;
        }
        return GetEntity(owner + "/versions/" + Uri.EscapeDataString(FederationJson.String(meta, "defaultversionid"))).Value;
    }

    private FederationReadResult EntityResult(Entity member, CancellationToken token)
    {
        var entity = Copy(member.Value);
        JsonObject? related = null;
        if (member.Parts.Length == 5 && entity.ContainsKey("defaultversionurl"))
        {
            var owner = DocumentTreeFormat.XidPath(member.Parts[..4]);
            var version = GetEntity(owner + "/versions/" + Uri.EscapeDataString(FederationJson.String(member.Value, "defaultversionid")));
            related = new() { ["defaultversion"] = Materialize(version, "/related/defaultversion", token) };
            entity.Remove("defaultversionurl");
        }
        DocumentViewNavigation.Rebase(entity, member.Parts, Model, "/entity", member.Pointer, fragmentBudget: _budget,
            cancellationToken: token);
        if (related is not null) { entity["defaultversionurl"] = "#/related/defaultversion"; }
        var envelope = new JsonObject { ["kind"] = Kind(member.Parts.Length), ["entity"] = entity };
        if (related is not null) { envelope["related"] = related; }
        return Metadata(member.Xid, envelope, token);
    }

    private JsonObject Materialize(Entity member, string pointer, CancellationToken token)
    {
        var copy = Copy(member.Value);
        DocumentViewNavigation.Rebase(copy, member.Parts, Model, pointer, member.Pointer, fragmentBudget: _budget,
            cancellationToken: token);
        return copy;
    }

    private FederationReadResult Metadata(string xid, JsonObject envelope, CancellationToken token) =>
        Metadata(xid, writer => envelope.WriteTo(writer), token);

    private FederationReadResult Metadata(string xid, Action<Utf8JsonWriter> write, CancellationToken token)
    {
        JsonElement data;
        try
        {
            data = RegistryJson.Create(write, new RegistryJsonLimits
            {
                MaxBytes = _budget.Limits.MaxResultBytes,
                MaxDepth = _budget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Min(int.MaxValue, _budget.Limits.MaxWork)
            }).RootElement;
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        FederationJson.CountWork(data, _budget, token);
        CheckRetainedContextPolicy(token);
        token.ThrowIfCancellationRequested();
        return FederationReadResult.FromMetadata(xid, Context, data);
    }

    internal (string Xid, bool IsResource) ResolveApiEntityPointer(IReadOnlyList<string> pointer, FederationReadBudget budget,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        token.ThrowIfCancellationRequested();
        var count = pointer.Count;
        if (count is not (4 or 6))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The document-view pointer does not identify an API Resource or Version.");
        }
        budget.CheckDepth(count);
        var parts = new string[count];
        for (var index = 0; index < parts.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var part = pointer[index];
            if (!RegistryId.IsValid(part))
            {
                throw FederationJson.Invalid("A document-view entity pointer contains an invalid Core identifier.");
            }
            budget.ChargeWork(1L + part.Length);
            parts[index] = part;
        }
        if (parts.Length == 6 && parts[4] != "versions")
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The document-view pointer does not identify an API Version.");
        }
        var xid = DocumentTreeFormat.XidPath(parts);
        _ = FederationSyntax.Xid(xid);
        var entity = GetEntity(xid);
        var expectedPointer = "/" + string.Join("/", parts.Select(DocumentViewNavigation.PointerToken));
        if (!string.Equals(entity.Pointer, expectedPointer, StringComparison.Ordinal))
        {
            throw NotFound();
        }
        return (entity.Xid, parts.Length == 4);
    }

    private Entity GetEntity(string xid) => _entities.TryGetValue(xid, out var value) ? value : throw NotFound();
    internal static RegistryModel CompileCapturedModel(ReadOnlyMemory<byte> bytes,
        FederationReadBudget budget, CancellationToken token) =>
        CompileCapturedModel(FederationJson.Parse(bytes, budget, token), budget, token, out _);

    private static RegistryModel CompileCapturedModel(JsonElement root,
        FederationReadBudget budget, CancellationToken token, out bool fromEffectiveModel)
    {
        var source = FederationJson.Required(root, "modelsource");
        fromEffectiveModel = false;
        if (IsEmptyModelSource(source) && root.TryGetProperty("model", out var effective))
        {
            fromEffectiveModel = true;
            source = effective;
        }
        return CompileRetainedModel(source, budget, token);
    }

    private static bool IsEmptyModelSource(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().MoveNext();

    internal static RegistryModel CompileRetainedModel(JsonElement source, FederationReadBudget budget,
        CancellationToken token, Uri? sourceUri = null, IRegistryModelResolver? resolver = null)
    {
        FederationJson.RequireObject(source);
        budget.ChargeWork();
        var limits = new RegistryJsonLimits
        {
            MaxBytes = budget.Limits.MaxObjectBytes,
            MaxDepth = budget.Limits.MaxJsonDepth,
            MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork)
        };
        try
        {
            var model = RegistryModel.CompileWithCancellation(RegistryJson.FromElement(source, limits), new()
            {
                SourceUri = sourceUri,
                Resolver = resolver,
                JsonLimits = limits,
                MaxExpandedNodes = (int)Math.Min(100_000, Math.Max(1, budget.Limits.MaxWork - budget.Work)),
                MaxIncludeDepth = Math.Min(128, budget.Limits.MaxDepth),
                MaxResourceImportDepth = Math.Min(128, budget.Limits.MaxDepth),
                ChargeWork = count =>
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(count);
                }
            }, token);
            token.ThrowIfCancellationRequested();
            FederationJson.CountWork(model.EffectiveModel.RootElement, budget, token);
            return model;
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
    }

    private string ReserveDocument(string xid, long length, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _budget.ChargeWork();
        var parts = FederationSyntax.Xid(xid);
        var key = DocumentTreeFormat.XidPath(parts);
        if (parts.Length != 6 || !_entities.TryGetValue(key, out var entity) ||
            !DocumentTreeFormat.Resource(Model, parts).HasDocument || _documents.ContainsKey(key))
        {
            throw FederationJson.Invalid("A document association must uniquely identify a captured document-bearing exact Version.");
        }
        _budget.CheckObjectBytes(length);
        if (_encodedDocumentLengths.TryGetValue(key, out var encodedLength) && encodedLength != length)
        {
            throw FederationJson.Invalid("A captured base64 Document length disagrees with its associated exact bytes.");
        }
        var name = DocumentTreeFormat.Resource(Model, parts).Singular + "base64";
        _budget.ChargeWork(1L + name.Length);
        if (entity.Value.TryGetProperty(name, out var encoded) && encoded.ValueKind != JsonValueKind.Null)
        {
            _budget.ChargeWork(1L + encoded.GetRawText().Length + length);
        }
        if (_inlineDocuments.TryGetValue(key, out var inline))
        {
            if (length == 0)
            {
                throw FederationJson.Invalid("An empty captured Document must use its base64 representation.");
            }
            _budget.ChargeWork(1L + 3L * inline.Value.GetRawText().Length + 4L * length);
        }
        token.ThrowIfCancellationRequested();
        _budget.ChargeBytes(length);
        _budget.ChargeObject();
        return key;
    }
    private static FederationException NotFound() => new(FederationErrorCode.NotFound, "The captured view has no selected metadata or associated document.");
    private static JsonObject Copy(JsonElement value) => JsonObject.Create(value)!;
    private bool Equal(JsonElement left, JsonElement right, CancellationToken cancellationToken) =>
        left.ValueKind == JsonValueKind.Object && right.ValueKind == JsonValueKind.Object &&
        FederationJson.EqualBounded(left, right, _budget, cancellationToken);
    private void CheckNavigation(JsonElement value, string name, string pointer, CancellationToken token)
    {
        if (DocumentViewNavigation.DecodeFragment(FederationJson.String(value, name), _budget, token) != pointer)
        {
            throw FederationJson.Invalid("Captured navigation must identify its included target without retrieval.");
        }
    }
    private static string Kind(int length) => length switch { 0 => "registry", 2 => "group", 4 => "resource", 5 => "meta", _ => "version" };
}
