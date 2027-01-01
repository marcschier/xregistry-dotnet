// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Server;

/// <summary>The exact retained Thing Description Version selected or published by the producer.</summary>
/// <param name="Version">The exact Version route.</param>
/// <param name="Published">Whether this operation created a new Version.</param>
public sealed record WotDescriptionPublicationResult(RegistryPath Version, bool Published);

/// <summary>An observation of the exact stored TD bytes at a credential-free final HTTP(S) URL.</summary>
/// <remarks>The observer assigns stable opaque source keys within its own deployment. They are not Thing identifiers.</remarks>
public sealed record WotDiscoveryObservation(string Url, string ObservedAt, string? ObserverId = null, string? SourceKey = null)
{
    /// <summary>Compares opaque keys within an independently established deployment and observer scope.
    /// A match is not evidence that the Thing or its Version is the same.</summary>
    public bool HasSameSource(string deployment, WotDiscoveryObservation other, string otherDeployment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deployment);
        ArgumentNullException.ThrowIfNull(other);
        ArgumentException.ThrowIfNullOrWhiteSpace(otherDeployment);
        return deployment == otherDeployment && !string.IsNullOrEmpty(ObserverId) && ObserverId == other.ObserverId &&
            !string.IsNullOrEmpty(SourceKey) && SourceKey == other.SourceKey;
    }
}

/// <summary>Maximum discovery detail authorized for a reader of a Thing Description.</summary>
public enum WotDiscoveryVisibility
{
    /// <summary>Omit the entire observation.</summary>
    None,
    /// <summary>Expose the observed URL and time only.</summary>
    Observation,
    /// <summary>Also expose the deployment's observer identifier, when known.</summary>
    Observer,
    /// <summary>Also expose the observer-scoped source key, when both identifiers are known.</summary>
    Source
}

internal sealed record WotPublicationPrecondition(string? VersionId);

public sealed partial class RegistryEngine
{
    private const string WotPublicationHeadPrefix = "$publication-wot-head";
    private sealed record WotPublicationHead(string VersionId, string DocumentDigest);

    /// <summary>Publishes already resolved WoT Thing Description bytes as a new Version.</summary>
    /// <remarks>
    /// The caller supplies wotid in metadata and a fresh version.instance in the resolved view, retaining authored sources separately. This operation uses
    /// the configured WoT profile to assign the Version and refuses to replace an existing Version.
    /// The new Version's Document, WoT identity, and format are retained in the same commit, so later
    /// operations cannot overwrite or remove that view. An optional captured closure fingerprint is
    /// retained with the Version, not added to the authored bytes. Ordinary Versions remain mutable.
    /// </remarks>
    public ValueTask<RegistryResult> PublishResolvedWotDescriptionAsync(RegistryPath resource, Stream document,
        RegistryOperationContext context, RegistryJson? metadata = null, string? closureFingerprint = null,
        CancellationToken cancellationToken = default)
        => PublishResolvedWotDescriptionCoreAsync(resource, document, context, metadata, closureFingerprint, null, null, cancellationToken);

    private ValueTask<RegistryResult> PublishResolvedWotDescriptionCoreAsync(RegistryPath resource, Stream document,
        RegistryOperationContext context, RegistryJson? metadata, string? closureFingerprint,
        WotPublicationPrecondition? precondition, string? expectedModelRevision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(context);
        if (resource.Kind != RegistryPathKind.Resource || resource.HasView)
        {
            throw new ArgumentException("A Thing Description publication requires a Resource Document route.", nameof(resource));
        }
        if (closureFingerprint is not null && !RegistryDeploymentProtection.IsWotClosureFingerprint(closureFingerprint))
        {
            throw new ArgumentException("The closure fingerprint must be a lowercase SHA-256 digest.", nameof(closureFingerprint));
        }

        return ExecuteAsync(new(RegistryAction.Post, resource)
        {
            Document = document,
            ContentType = "application/td+json",
            Metadata = metadata,
            CreateResolvedWotDescriptionVersion = true,
            WotClosureFingerprint = closureFingerprint,
            WotPublicationPrecondition = precondition,
            ExpectedModelRevision = expectedModelRevision,
        }, context, cancellationToken);
    }

    /// <summary>Publishes a new resolved Thing Description Version only when the view or its captured closure changes.</summary>
    /// <remarks>
    /// Compares the exact document and the supplied closure fingerprint against the last producer publication
    /// at this Resource, not the current Core default. Changed inputs require a fresh, profile-valid version.instance.
    /// A concurrent publisher can cause a generation conflict; retry with a fresh Document stream.
    /// </remarks>
    public ValueTask<WotDescriptionPublicationResult> PublishResolvedWotDescriptionIfChangedAsync(
        RegistryPath resource, Stream document, string closureFingerprint, RegistryOperationContext context,
        CancellationToken cancellationToken = default)
        => PublishResolvedWotDescriptionIfChangedAsync(resource, document, closureFingerprint, context,
            null, cancellationToken);

    internal async ValueTask<WotDescriptionPublicationResult> PublishResolvedWotDescriptionIfChangedAsync(
        RegistryPath resource, Stream document, string closureFingerprint, RegistryOperationContext context,
        string? expectedModelRevision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(closureFingerprint);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (resource.Kind != RegistryPathKind.Resource || resource.HasView)
        {
            throw new ArgumentException("A Thing Description publication requires a Resource Document route.", nameof(resource));
        }
        if (!RegistryDeploymentProtection.IsWotClosureFingerprint(closureFingerprint))
        {
            throw new ArgumentException("The closure fingerprint must be a lowercase SHA-256 digest.", nameof(closureFingerprint));
        }
        await AuthorizeRequestAsync(RegistryAction.Post, resource, context, cancellationToken).ConfigureAwait(false);
        var bytes = await BoundedContent.ReadAsync(document, Limits.MaxDocumentBytes, cancellationToken, requestBody: true)
            .ConfigureAwait(false);
        var digest = WotPublicationDigest(bytes);
        var resourceKey = ServerJson.Key(resource);
        string? previousVersion;
        using (var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false))
        {
            if (expectedModelRevision is not null && expectedModelRevision != StateRevision(snapshot))
            {
                throw new RegistryConcurrencyException();
            }
            var head = ReadWotPublicationHead(snapshot, resourceKey);
            previousVersion = head?.VersionId;
            if (head is not null && head.DocumentDigest == digest)
            {
                var previous = RegistryPath.Parse(resourceKey + "/versions/" + Uri.EscapeDataString(head.VersionId));
                await AuthorizeRequestAsync(RegistryAction.Read, previous, context, cancellationToken).ConfigureAwait(false);
                var previousKey = ServerJson.Key(previous);
                if (RegistryDeploymentProtection.ReadRetainedWotClosureFingerprint(snapshot, previousKey) == closureFingerprint)
                {
                    using var retained = snapshot.OpenDocument(previousKey, cancellationToken);
                    await VerifyRetainedWotPublicationBytesAsync(retained, bytes, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    return new(previous, false);
                }
            }
        }

        // This producer has the resolved TD, not a separate identity supplied by a publisher.
        RegistryJson metadata;
        try
        {
            using var resolved = RegistryJson.ParseDocument(bytes, Limits.Json);
            if (resolved.RootElement.ValueKind != JsonValueKind.Object ||
                !resolved.RootElement.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
            {
                throw ServerErrors.With("invalid_attribute", resourceKey,
                    "Conditional publication requires the resolved Thing Description's id.", ("name", "wotid"));
            }
            metadata = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("wotid", id.GetString());
                writer.WriteEndObject();
            }, Limits.Json);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code != "invalid_attribute")
        {
            throw ServerErrors.Wrap(exception, "invalid_attribute", resourceKey, ("name", "thingdescription"));
        }
        using var buffered = new MemoryStream(bytes, writable: false);
        var published = await PublishResolvedWotDescriptionCoreAsync(resource, buffered, context, metadata, closureFingerprint,
            new(previousVersion), expectedModelRevision, cancellationToken).ConfigureAwait(false);
        return new(published.Path, true);
    }

    private static async ValueTask VerifyRetainedWotPublicationBytesAsync(Stream retained, ReadOnlyMemory<byte> expected,
        CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            var offset = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var remaining = expected.Length - offset;
                var length = remaining >= 4096 ? 4096 : remaining + 1;
                var count = await retained.ReadAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
                if (count == 0 && remaining == 0) { return; }
                if (count == 0 || count > remaining || !buffer.AsSpan(0, count).SequenceEqual(expected.Span.Slice(offset, count)))
                {
                    throw new InvalidDataException("The retained WoT publication Document differs from its recorded bytes.");
                }
                offset += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static WotPublicationHead? ReadWotPublicationHead(IRegistrySnapshot snapshot, string resourceKey)
    {
        if (snapshot.Find(WotPublicationHeadPrefix + resourceKey) is not { } marker) { return null; }
        var metadata = marker.Metadata.RootElement;
        if (marker.HasDocument || metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("versionid", out var version) || version.ValueKind != JsonValueKind.String ||
            !metadata.TryGetProperty("document", out var document) || document.ValueKind != JsonValueKind.String ||
            !RegistryDeploymentProtection.IsWotClosureFingerprint(document.GetString()!))
        {
            throw new InvalidDataException("The retained WoT publication head is invalid.");
        }
        return new(version.GetString()!, document.GetString()!);
    }

    private static string WotPublicationDigest(ReadOnlySpan<byte> bytes) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Reads the captured closure fingerprint retained for one exact published Thing Description Version.</summary>
    /// <remarks>Returns null when the Version has no recorded fingerprint. Does not select a default,
    /// reread source Documents, or resolve the captured graph.</remarks>
    public async ValueTask<string?> ReadResolvedWotDescriptionFingerprintAsync(RegistryPath version,
        RegistryOperationContext context, CancellationToken cancellationToken = default)
    {
        await AuthorizeResolvedViewReadAsync(version, context, cancellationToken).ConfigureAwait(false);
        using var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return RegistryDeploymentProtection.ReadRetainedWotClosureFingerprint(snapshot, ServerJson.Key(version));
    }

    private async ValueTask AuthorizeResolvedViewReadAsync(RegistryPath version, RegistryOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (version.Kind != RegistryPathKind.Version || version.HasView)
        {
            throw new ArgumentException("An exact Thing Description Version Document route is required.", nameof(version));
        }
        var group = RegistryPath.ForGroup(version.GroupType!, version.GroupId!);
        var resource = RegistryPath.ForResource(version.GroupType!, version.GroupId!, version.ResourceType!, version.ResourceId!);
        await AuthorizeRequestAsync(RegistryAction.Read, group, context, cancellationToken).ConfigureAwait(false);
        await AuthorizeRequestAsync(RegistryAction.Read, resource, context, cancellationToken).ConfigureAwait(false);
        await AuthorizeRequestAsync(RegistryAction.Read, version, context, cancellationToken).ConfigureAwait(false);
    }

    private sealed partial class Request
    {
        private const string WotAllocationsKey = "$wotalloc";
        private const string WotProfilePublishedKey = "$wotprofilepublished";
        private bool _publishingWotVersion;
        private readonly Dictionary<string, string> _wotAllocations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _wotRevisionDocuments = new(StringComparer.Ordinal);
        private WotVersionAssignment? _activeWotAssignment;
        private Entity? _resolvedWotPublicationVersion;
        private sealed record WotVersionAssignment(string VersionId, string Origin, string WotId, byte[] Bytes);
        private Dictionary<JsonObject, JsonElement>? _wotInputs;

        private static bool IsWotResource(RegistryResourceDefinition definition) =>
            definition.Annotations.ModelCompatibleWith == RegistryDomainRules.WotModelUri &&
            definition.Singular is "thingmodel" or "thingdescription";

        private static string WotMediaType(RegistryResourceDefinition definition) =>
            definition.Singular == "thingdescription" ? "application/td+json" : "application/tm+json";

        private async ValueTask ObserveWotDescriptionAsync(Entity entity)
        {
            if (_engine._options.ObserveWotDescription is not { } observe || entity.Document is not { } bytes) { return; }
            var path = RegistryPath.Parse(entity.Key);
            if (path.Kind != RegistryPathKind.Version || ResourceDefinition(path) is not { Singular: "thingdescription" } definition ||
                !IsWotResource(definition)) { return; }

            var observation = await _engine.ExternalCallAsync(ct => observe(path, new RegistryDocument(bytes), ct),
                entity.Key, _ct).ConfigureAwait(false);
            if (observation is null) { return; }
            if (!SafeObservationUrl(observation.Url) || !ScalarValues.TryTimestamp(observation.ObservedAt, out var timestamp) ||
                observation.ObserverId is "" || observation.SourceKey is "" ||
                observation.SourceKey is not null && observation.ObserverId is null)
            {
                throw ServerErrors.With("invalid_attribute", entity.Key, "Invalid Thing Description observation.", ("name", "discovery"));
            }
            var discovery = new JsonObject { ["url"] = observation.Url, ["observedat"] = timestamp };
            if (observation.ObserverId is not null) { discovery["observerid"] = observation.ObserverId; }
            if (observation.SourceKey is not null) { discovery["sourcekey"] = observation.SourceKey; }
            entity.Attributes["discovery"] = discovery;
        }

        private bool SafeObservationUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !UriSyntax.IsReference(url, out var absolute) || !absolute ||
                !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https") ||
                parsed.Host.Length == 0 || parsed.Fragment.Length != 0 || DocumentUriReference.HasAuthoredUserInfo(url) ||
                DocumentUriReference.ReinterpretsIpv4Host(url, parsed)) { return false; }
            try
            {
                EndpointDefinitionSemantics.CheckReferenceCredentials(url, "/discovery/url", _ct);
                return true;
            }
            catch (RegistryException error) when (error.Diagnostic.Code is "endpoint_credentials" or "invalid_endpoint_address")
            {
                return false;
            }
        }

        private void ProjectWotDiscovery(JsonObject attributes, RegistryResourceDefinition definition)
        {
            if (definition.Singular != "thingdescription" || !IsWotResource(definition) || !attributes.ContainsKey("discovery")) { return; }
            if (_discoveryVisibility == WotDiscoveryVisibility.None || attributes["discovery"] is not JsonObject discovery ||
                ServerJson.Text(discovery, "url") is not { } url || !SafeObservationUrl(url) ||
                ServerJson.Text(discovery, "observedat") is not { } observed || !ScalarValues.TryTimestamp(observed, out _))
            {
                attributes.Remove("discovery");
                return;
            }
            if (_discoveryVisibility < WotDiscoveryVisibility.Observer || string.IsNullOrEmpty(ServerJson.Text(discovery, "observerid")))
            {
                discovery.Remove("observerid");
            }
            if (_discoveryVisibility < WotDiscoveryVisibility.Source || !discovery.ContainsKey("observerid") ||
                string.IsNullOrEmpty(ServerJson.Text(discovery, "sourcekey")))
            {
                discovery.Remove("sourcekey");
            }
        }

        private Entity ApplyAssignedVersion(Entity resource, string? requestedVersionId, JsonObject input,
            bool patch, bool documentMode, bool generated, bool? defaultMembership = null)
        {
            var definition = ResourceDefinition(RegistryPath.Parse(resource.Key));
            if (_operation.CreateResolvedWotDescriptionVersion &&
                (!IsWotResource(definition) || definition.Singular != "thingdescription"))
            {
                throw ServerErrors.Create("invalid_request", resource.Key,
                    "A resolved WoT publication requires a Thing Description Resource.");
            }
            WotVersionAssignment? assignment = null;
            Entity? previous = null;
            if (IsWotResource(definition))
            {
                if (requestedVersionId is not null)
                {
                    previous = Find(resource.Key + "/versions/" + Uri.EscapeDataString(requestedVersionId));
                }
                if (previous is not null && input.TryGetPropertyValue("wotid", out var identity) &&
                    !ServerJson.Equal(previous.Attributes["wotid"], identity))
                {
                    throw ServerErrors.With("invalid_attribute", previous.Key,
                        "A WoT revision cannot change its identity.", ("name", "wotid"));
                }
                if (_headerWotAssignment is not null && _headerWotResourceKey == resource.Key)
                {
                    assignment = _headerWotAssignment;
                    _headerWotAssignment = null;
                    foreach (var name in new[] { "wotid", "compatibilityline" })
                    {
                        if (_headerWotInput!.TryGetPropertyValue(name, out var value))
                        {
                            input[name] = value?.DeepClone();
                        }
                    }
                }
                else
                {
                    assignment = AssignWotVersion(resource, definition, input, requestedVersionId);
                }
                if (assignment is not null)
                {
                    foreach (var retained in Children(resource.Key + "/versions"))
                    {
                        Work();
                        if (ServerJson.Text(retained.Attributes, "wotid") != assignment.WotId)
                        {
                            throw ServerErrors.With("mismatched_version_attribute", resource.Key,
                                "All Versions of a WoT Resource must have the same exact wotid.", ("name", "wotid"));
                        }
                    }
                }
                if (previous is not null && IsIncrementalWot(definition) &&
                    (!patch || input.ContainsKey("compatibilityline")) &&
                    !ServerJson.Equal(previous.Attributes["compatibilityline"], input["compatibilityline"]))
                {
                    throw ServerErrors.With("inconsistent-publication", previous.Key,
                        "An incremental Version cannot change its fixed compatibility line.", ("name", "compatibilityline"));
                }
            }
            if (_operation.CreateResolvedWotDescriptionVersion && assignment is null)
            {
                throw ServerErrors.Create("invalid_request", resource.Key,
                    "A resolved WoT publication requires a complete Document.");
            }
            if (assignment is not null && definition.Singular == "thingdescription")
            {
                var resolvedSequence = _snapshot.Find(WotPublicationHeadPrefix + resource.Key) is not null;
                if (_operation.CreateResolvedWotDescriptionVersion && assignment.Origin != "authored")
                {
                    throw ServerErrors.With("invalid-version", resource.Key,
                        "A resolved Thing Description requires a fresh version.instance for the publication profile.",
                        ("name", "versionid"));
                }
                if (_operation.CreateResolvedWotDescriptionVersion != resolvedSequence &&
                    (resolvedSequence || Children(resource.Key + "/versions").Count != 0))
                {
                    throw ServerErrors.Create("policy_denied", resource.Key,
                        "Authored and resolved Thing Descriptions require separate Resource sequences.");
                }
            }
            var versionId = assignment?.VersionId ?? requestedVersionId ?? GenerateVersionId(resource, definition);
            var omitContentType = assignment is not null && !documentMode && !input.ContainsKey("contenttype") &&
                (!patch || previous?.Attributes["contenttype"] is null);
            if (_operation.CreateResolvedWotDescriptionVersion)
            {
                var existing = resource.Key + "/versions/" + Uri.EscapeDataString(versionId);
                if (Find(existing) is not null)
                {
                    throw ServerErrors.Create("wot_publication_version_exists", existing,
                        "The assigned publication Version already exists. Publish the changed view with a new Version.");
                }
            }
            Entity version;
            var previousAssignment = _activeWotAssignment;
            _activeWotAssignment = assignment;
            try
            {
                version = ApplyVersion(resource, versionId, input, patch, documentMode,
                    generated || assignment is not null || requestedVersionId is null, defaultMembership);
            }
            finally
            {
                _activeWotAssignment = previousAssignment;
            }
            if (assignment is not null && ServerJson.Text(version.Attributes, "versionorigin") != assignment.Origin)
            {
                version.Attributes["versionorigin"] = assignment.Origin;
                Touch(version);
            }
            if (omitContentType) { version.Attributes.Remove("contenttype"); }
            if (assignment is not null && definition.Singular == "thingdescription")
            {
                version.Attributes.Remove("manufacturer");
                version.Attributes.Remove("modelname");
                version.Attributes.Remove("discovery");
            }
            if (assignment is not null)
            {
                _publishingWotVersion = true;
                if (IsIncrementalWot(definition)) { _wotRevisionDocuments[version.Key] = assignment.Bytes; }
            }
            if (_operation.CreateResolvedWotDescriptionVersion) { _resolvedWotPublicationVersion = version; }

            return version;
        }

        private void SetWotPublicationResults(RegistryResult result)
        {
            if (_wotRevisionDocuments.Count == 0) { return; }
            var notices = new List<RegistryOperationNotice>();
            var receipts = new List<WotRevisionReceipt>();
            var claims = new List<WotCompatibilityClaim>();
            foreach (var key in _wotRevisionDocuments.Keys.Order(StringComparer.Ordinal))
            {
                Work();
                if (Find(key) is not { } version) { continue; }
                var digest = WotPublicationDigest(_wotRevisionDocuments[key]);
                receipts.Add(new(key, digest));
                if (ServerJson.Text(version.Attributes, "compatibilityline") is { } line)
                {
                    claims.Add(new(WotVersionProfile.Incremental, _engine.PublicRoot.AbsoluteUri.TrimEnd('/'), key,
                        ServerJson.Text(version.Attributes, "wotid")!, line, digest));
                }
                else
                {
                    notices.Add(new("wot-line-ineligible", key,
                        "This revision is not eligible for automatic compatibility-line selection."));
                }
            }
            result.Notices = notices.AsReadOnly();
            result.WotRevisions = receipts.AsReadOnly();
            result.WotCompatibilityClaims = claims.AsReadOnly();
        }

        private bool IsIncrementalWot(RegistryResourceDefinition definition)
        {
            if (!IsWotResource(definition)) { return false; }
            var profile = WotRegistryProfiles.Read(_model);
            if (profile == WotVersionProfile.Incremental &&
                (definition.VersionMode != "manual" || definition.SingleVersionRoot))
            {
                throw ServerErrors.Create("unknown-profile", "/model",
                    "Incremental WoT Resources require manual versioning and multiple roots.");
            }
            return profile == WotVersionProfile.Incremental;
        }

        private WotVersionAssignment? AssignWotVersion(Entity resource, RegistryResourceDefinition definition,
            JsonObject input, string? requestedVersionId)
        {
            var bytes = WotDocumentBytes(definition, input);
            if (bytes is null)
            {
                if (input.ContainsKey(definition.Singular) ||
                    requestedVersionId is null ||
                    Find(resource.Key + "/versions/" + Uri.EscapeDataString(requestedVersionId)) is null)
                {
                    throw ServerErrors.With("invalid_attribute", resource.Key,
                        "A new WoT revision requires its complete Document.", ("name", definition.Singular));
                }
                return null;
            }

            JsonDocument document;
            try
            {
                document = RegistryJson.ParseDocument(bytes, _engine.Limits.Json);
            }
            catch (RegistryException exception)
            {
                throw ServerErrors.Wrap(exception, "invalid_attribute", resource.Key,
                    ("name", definition.Singular));
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw ServerErrors.With("invalid_attribute", resource.Key,
                        "A WoT Document must be a JSON object.", ("name", definition.Singular));
                }
                if (_operation.CreateResolvedWotDescriptionVersion && !RegistryDomainRules.HasWotTd11Context(root))
                {
                    throw ServerErrors.With("invalid_attribute", resource.Key,
                        "A published Thing Description must include the WoT TD 1.1 context.", ("name", definition.Singular));
                }

                if (!input.ContainsKey("wotid"))
                {
                    if (requestedVersionId is null ||
                        Find(resource.Key + "/versions/" + Uri.EscapeDataString(requestedVersionId)) is not { } existingVersion)
                    {
                        throw ServerErrors.With("invalid_attribute", resource.Key,
                            "Creating a WoT Version requires an explicit wotid, even when its Document contains id.", ("name", "wotid"));
                    }
                    input["wotid"] = existingVersion.Attributes["wotid"]?.DeepClone();
                }
                string wotId;
                if (root.TryGetProperty("id", out var idElement))
                {
                    if (idElement.ValueKind != JsonValueKind.String)
                    {
                        throw ServerErrors.With("invalid_attribute", resource.Key,
                            "A WoT Document's id member must be a string.", ("name", definition.Singular));
                    }

                    wotId = idElement.GetString()!;
                    if (input.ContainsKey("wotid") &&
                        (input["wotid"] is not JsonValue submittedWotId ||
                         !submittedWotId.TryGetValue<string>(out var submitted) ||
                         !StringComparer.Ordinal.Equals(wotId, submitted)))
                    {
                        throw ServerErrors.With("invalid_attribute", resource.Key,
                            "The wotid attribute must equal the Document's id member.", ("name", "wotid"));
                    }
                }
                else if (input["wotid"] is JsonValue submittedWotId &&
                    submittedWotId.TryGetValue<string>(out var submitted) && !string.IsNullOrEmpty(submitted))
                {
                    wotId = submitted;
                }
                else
                {
                    throw ServerErrors.With("invalid_attribute", resource.Key,
                        "A WoT Document without an id member requires a supplied wotid.", ("name", "wotid"));
                }

                if (!UriSyntax.IsReference(wotId, out var absolute) || !absolute)
                {
                    throw ServerErrors.With("invalid_attribute", resource.Key, "wotid must be a URI.", ("name", "wotid"));
                }
                input["wotid"] = wotId;
                var versionField = definition.Singular == "thingmodel" ? "model" : "instance";
                if (IsIncrementalWot(definition))
                {
                    return AssignIncrementalWotVersion(resource, definition, input, requestedVersionId, root, versionField, bytes, wotId);
                }
                if (input.ContainsKey("compatibilityline") || WotCompatibilityLineDeclaration(root, resource.Key) is not null)
                {
                    throw ServerErrors.With("invalid-line", resource.Key,
                        "A SemVer Version cannot supply a compatibility line.", ("name", "compatibilityline"));
                }
                var authoredVersion = AuthoredWotVersion(root, versionField, resource.Key);
                var origin = authoredVersion is null ? "generated" : "authored";
                var existingGeneratedVersion = requestedVersionId is not null &&
                    Find(resource.Key + "/versions/" + Uri.EscapeDataString(requestedVersionId)) is { } existing &&
                    ServerJson.Text(existing.Attributes, "versionorigin") == "generated";
                var versionId = authoredVersion ?? (existingGeneratedVersion
                    ? requestedVersionId! : LowestFreeWotVersionId(resource));
                var submittedVersionId = WotVersionIdentifier(input, resource.Key);
                var candidate = requestedVersionId ?? submittedVersionId;
                if (candidate is not null && !StringComparer.Ordinal.Equals(candidate, versionId))
                {
                    throw ServerErrors.With("version-mismatch", resource.Key,
                        "versionid does not match the WoT Document's assigned Version id.",
                        ("singular", "version"), ("invalid_id", candidate), ("expected_id", versionId));
                }

                return new(versionId, origin, wotId, bytes);
            }
        }

        private static string? WotVersionIdentifier(JsonObject input, string path)
        {
            if (!input.TryGetPropertyValue("versionid", out var value))
            {
                return null;
            }

            if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var versionId))
            {
                throw ServerErrors.With("invalid_attribute", path, "A supplied identifier must be a non-null string.",
                    ("name", "versionid"));
            }

            try
            {
                _ = RegistryId.Parse(versionId);
            }
            catch (RegistryException exception)
            {
                throw ServerErrors.Wrap(exception, "invalid-version", path, ("name", "versionid"));
            }

            if (versionId is "null" or "request")
            {
                throw ServerErrors.With("invalid-version", path, "A reserved value is not a Version ID.", ("name", "versionid"));
            }
            return versionId;
        }

        private WotVersionAssignment AssignIncrementalWotVersion(Entity resource, RegistryResourceDefinition definition, JsonObject input,
            string? requestedVersionId, JsonElement root, string versionField, byte[] bytes, string wotId)
        {
            string? authored = null;
            if (root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Object &&
                version.TryGetProperty(versionField, out var value) && value.ValueKind == JsonValueKind.String)
            {
                authored = value.GetString();
            }

            var submitted = WotVersionIdentifier(input, resource.Key);
            if (requestedVersionId is not null && submitted is not null && requestedVersionId != submitted)
            {
                throw ServerErrors.With("version-mismatch", resource.Key, "Conflicting incremental revision ids.",
                    ("singular", "version"), ("invalid_id", submitted), ("expected_id", requestedVersionId));
            }
            var candidate = requestedVersionId ?? submitted;
            ApplyIncrementalLine(input, root, resource.Key, definition);
            if (candidate is not null &&
                Find(resource.Key + "/versions/" + Uri.EscapeDataString(candidate)) is { } existing)
            {
                using var stored = _wotRevisionDocuments.TryGetValue(existing.Key, out var staged)
                    ? new MemoryStream(staged, writable: false) : _snapshot.OpenDocument(existing.Key, _ct);
                var offset = 0;
                Span<byte> buffer = stackalloc byte[4096];
                int count;
                while ((count = stored.Read(buffer)) != 0)
                {
                    Work();
                    if (count > bytes.Length - offset || !buffer[..count].SequenceEqual(bytes.AsSpan(offset, count)))
                    {
                        throw ServerErrors.With("invalid_attribute", existing.Key,
                            "An existing incremental revision's Document cannot change.", ("name", definition.Singular));
                    }
                    offset += count;
                }
                if (offset != bytes.Length)
                {
                    throw ServerErrors.With("invalid_attribute", existing.Key,
                        "An existing incremental revision's Document cannot change.", ("name", definition.Singular));
                }
                return new(candidate, ServerJson.Text(existing.Attributes, "versionorigin")!, wotId, bytes);
            }

            var key = WotAllocationsKey + resource.Key;
            if (!_wotAllocations.TryGetValue(key, out var watermark))
            {
                Work();
                var record = _snapshot.Find(key);
                if (record is null)
                {
                    if (Children(resource.Key + "/versions").Count != 0)
                    {
                        throw ServerErrors.With("invalid-version", resource.Key,
                            "Published incremental revisions have no durable allocation history.", ("name", "versionid"));
                    }
                    watermark = "0";
                }
                else if (!record.Metadata.RootElement.TryGetProperty("highwater", out var highwater) ||
                    highwater.ValueKind != JsonValueKind.String ||
                    (watermark = highwater.GetString()!) == "0" ||
                    watermark.Length is < 1 or > 128 || watermark[0] is < '1' or > '9' ||
                    !watermark.All(char.IsAsciiDigit))
                {
                    throw ServerErrors.With("invalid-version", resource.Key,
                        "The durable incremental allocation history is corrupt.", ("name", "versionid"));
                }
                var maximum = BigInteger.Parse(watermark, NumberStyles.None, CultureInfo.InvariantCulture);
                foreach (var retained in Children(resource.Key + "/versions"))
                {
                    Work();
                    var id = Id(retained);
                    if (id.Length is < 1 or > 128 || id[0] is < '1' or > '9' || !id.All(char.IsAsciiDigit) ||
                        BigInteger.Parse(id, NumberStyles.None, CultureInfo.InvariantCulture) > maximum)
                    {
                        throw ServerErrors.With("invalid-version", resource.Key,
                            "Retained incremental revisions disagree with the durable allocation history.", ("name", "versionid"));
                    }
                }
            }
            WotIncrementalVersionAssignment assignment;
            try
            {
                assignment = WotIncrementalVersionAllocator.Assign(watermark, authored, candidate);
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code is "invalid-version" or "version-exhausted")
            {
                throw ServerErrors.Wrap(exception, exception.Diagnostic.Code, resource.Key, ("name", "versionid"));
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code == "version-mismatch")
            {
                var expected = WotIncrementalVersionAllocator.Assign(watermark, authored).VersionId;
                throw ServerErrors.Wrap(exception, "version-mismatch", resource.Key,
                    ("singular", "version"), ("invalid_id", candidate!), ("expected_id", expected));
            }
            _wotAllocations[key] = assignment.HighWaterMark;
            return new(assignment.VersionId, assignment.Origin, wotId, bytes);
        }

        private void ApplyIncrementalLine(JsonObject input, JsonElement root, string path,
            RegistryResourceDefinition definition)
        {
            string? line = null;
            if (input.TryGetPropertyValue("compatibilityline", out var metadata))
            {
                if (metadata is not JsonValue scalar || !scalar.TryGetValue<string>(out line))
                {
                    throw ServerErrors.With("invalid-line", path, "The compatibility line must be an absolute URI.",
                        ("name", "compatibilityline"));
                }
                ValidateLine(line);
            }
            var declaration = WotCompatibilityLineDeclaration(root, path);
            if (declaration is { } value)
            {
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw ServerErrors.With("invalid-line", path, "A compatibility line must be an absolute URI string.",
                        ("name", "compatibilityline"));
                }
                var authored = value.GetString()!;
                ValidateLine(authored);
                if (line is not null && line != authored)
                {
                    throw ServerErrors.With("inconsistent-publication", path,
                        "Document and metadata compatibility lines must agree exactly.", ("name", "compatibilityline"));
                }
                input["compatibilityline"] = authored;
            }

            void ValidateLine(string candidate)
            {
                try
                {
                    _ = RegistryMetadataValidator.Validate(RegistryJson.Parse(new JsonObject
                    { ["compatibilityline"] = candidate }.ToJsonString()),
                        new Dictionary<string, RegistryAttributeDefinition>
                        { ["compatibilityline"] = definition.Attributes["compatibilityline"] },
                        new() { Limits = _engine.Limits.Json }, _ct);
                }
                catch (RegistryException exception)
                {
                    throw ServerErrors.Wrap(exception, "invalid-line", path, ("name", "compatibilityline"));
                }
            }
        }

        private JsonElement? WotCompatibilityLineDeclaration(JsonElement root, string path)
        {
            const string binding = "http://opcfoundation.org/UA/WoT-Binding/";
            const string tm = "https://www.w3.org/2019/wot/tm#";
            const string td = "https://www.w3.org/2019/wot/td#";
            const string lineIri = binding + "compatibilityLine";
            var prefixes = new Dictionary<string, string?>(StringComparer.Ordinal);
            var terms = new Dictionary<string, string?>(StringComparer.Ordinal);
            string? vocabulary = null;
            var hasUnresolvedContext = false;
            if (root.TryGetProperty("@context", out var context))
            {
                var contexts = context.ValueKind == JsonValueKind.Array
                    ? context.EnumerateArray().ToArray()
                    : [context];
                foreach (var item in contexts)
                {
                    _ct.ThrowIfCancellationRequested();
                    if (item.ValueKind == JsonValueKind.Null)
                    {
                        prefixes.Clear();
                        terms.Clear();
                        vocabulary = null;
                        hasUnresolvedContext = false;
                        continue;
                    }
                    if (item.ValueKind == JsonValueKind.String && item.ValueEquals("https://www.w3.org/2022/wot/td/v1.1"))
                    {
                        prefixes["tm"] = tm;
                        prefixes["td"] = td;
                        continue;
                    }
                    if (item.ValueKind != JsonValueKind.Object || item.TryGetProperty("@import", out _))
                    {
                        hasUnresolvedContext = true;
                        continue;
                    }
                    if (item.TryGetProperty("@vocab", out var vocab))
                    {
                        vocabulary = vocab.ValueKind == JsonValueKind.String ? vocab.GetString() : null;
                    }
                    // Prefixes apply regardless of declaration order. Freeze each alias in the
                    // context where it was defined, before a later context can rebind its prefix.
                    foreach (var term in item.EnumerateObject())
                    {
                        _ct.ThrowIfCancellationRequested();
                        if (term.Name.StartsWith('@')) { continue; }
                        var definition = term.Value;
                        var iri = TermId(definition);
                        var prefix = definition.ValueKind == JsonValueKind.String ||
                            definition.ValueKind == JsonValueKind.Object &&
                            definition.TryGetProperty("@prefix", out var enabled) && enabled.ValueKind == JsonValueKind.True;
                        prefixes[term.Name] = prefix && iri is binding or tm or td ? iri : null;
                    }
                    foreach (var term in item.EnumerateObject())
                    {
                        _ct.ThrowIfCancellationRequested();
                        if (!term.Name.StartsWith('@'))
                        {
                            terms[term.Name] = TermId(term.Value) is { } id ? Expand(id) : null;
                        }
                    }
                }
            }

            JsonElement? declaration = null;
            foreach (var property in root.EnumerateObject())
            {
                _ct.ThrowIfCancellationRequested();
                var name = property.Name;
                if (name.StartsWith('@')) { continue; }
                var meaning = terms.TryGetValue(name, out var term) ? term : Expand(name);
                if (meaning is binding + "minVersion" or tm + "minVersion" or td + "minVersion" ||
                    name is "uav:minVersion" or "tm:minVersion" or "td:minVersion" &&
                    !terms.ContainsKey(name) && !prefixes.ContainsKey(name[..name.IndexOf(':')]))
                {
                    throw ServerErrors.With("invalid-floor", path, "A WoT document root cannot declare a floor.", ("name", name));
                }
                if (name == "uav:compatibilityLine" && !prefixes.ContainsKey("uav") && !terms.ContainsKey(name) ||
                    hasUnresolvedContext && name != lineIri && (name == "uav:compatibilityLine" || meaning == lineIri))
                {
                    throw ServerErrors.With("invalid-line", path,
                        "A compact compatibility-line term requires a resolved WoT Binding namespace.",
                        ("name", "compatibilityline"));
                }
                if (meaning == lineIri)
                {
                    if (declaration is not null)
                    {
                        throw ServerErrors.With("invalid-line", path,
                            "The document declares the compatibility line more than once.",
                            ("name", "compatibilityline"));
                    }
                    declaration = property.Value;
                }
            }
            return declaration;

            static string? TermId(JsonElement definition) => definition.ValueKind switch
            {
                JsonValueKind.String => definition.GetString(),
                JsonValueKind.Object when definition.TryGetProperty("@id", out var id) &&
                    id.ValueKind == JsonValueKind.String => id.GetString(),
                _ => null
            };

            string? Expand(string name)
            {
                var colon = name.IndexOf(':');
                if (colon < 0) { return vocabulary is binding or tm or td ? vocabulary + name : null; }
                return prefixes.TryGetValue(name[..colon], out var prefix)
                    ? prefix is null ? null : prefix + name[(colon + 1)..]
                    : name;
            }
        }

        private JsonElement OriginalWotInput(JsonObject body)
        {
            // Index each envelope once. Collection processing sorts IDs and clones Version
            // attributes, so neither position nor a reserialized JsonNode identifies the bytes.
            _wotInputs ??= new(ReferenceEqualityComparer.Instance);
            if (body.Parent is not JsonObject parent) { return SubmittedMetadata!.RootElement; }
            if (_wotInputs.TryGetValue(body, out var existing)) { return existing; }
            foreach (var member in OriginalWotInput(parent).EnumerateObject())
            {
                _ct.ThrowIfCancellationRequested();
                if (member.Value.ValueKind == JsonValueKind.Object && parent[member.Name] is JsonObject child)
                {
                    _wotInputs[child] = member.Value;
                }
            }
            return _wotInputs[body];
        }

        private byte[]? WotDocumentBytes(RegistryResourceDefinition definition, JsonObject input)
        {
            if (_wotDocumentInput is { } requestDocument)
            {
                return requestDocument;
            }

            var name = definition.Singular;
            var representations = new[] { name, name + "base64", name + "url" }
                .Where(input.ContainsKey).ToArray();
            if (representations.Length > 1)
            {
                throw ServerErrors.With("one_resource", _operation.Path.EscapedPath,
                    "Only one Document representation may be supplied.",
                    ("list", string.Join(", ", representations)));
            }

            if (input.ContainsKey(name + "url"))
            {
                throw ServerErrors.With("invalid_attribute", _operation.Path.EscapedPath,
                    "WoT Versions require the complete Document to be stored by the Registry.",
                    ("name", name + "url"));
            }

            if (input.TryGetPropertyValue(name + "base64", out var encoded))
            {
                if (encoded is not JsonValue scalar || !scalar.TryGetValue<string>(out var text))
                {
                    throw ServerErrors.With("invalid_attribute", _operation.Path.EscapedPath,
                        "The base64 Document must be a string.", ("name", name + "base64"));
                }

                return DecodeBase64Document(text, _operation.Path.EscapedPath, name + "base64", _ct);
            }

            if (input.TryGetPropertyValue(name, out var document) && document is not null)
            {
                if (document is JsonObject)
                {
                    var raw = _wotInputs![input].GetProperty(name).GetRawText();
                    CheckDocumentSize(Encoding.UTF8.GetByteCount(raw), _operation.Path.EscapedPath);
                    return Encoding.UTF8.GetBytes(raw);
                }
                return ServerJson.Encode(document, _engine.Limits.MaxDocumentBytes);
            }

            return null;
        }

        private string LowestFreeWotVersionId(Entity resource)
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var version in Children(resource.Key + "/versions"))
            {
                Work();
                existing.Add(Id(version));
            }

            for (var number = BigInteger.One; ; number++)
            {
                Work();
                string candidate;
                try { candidate = Wot.WotVersionResolver.GeneratedVersionId(number); }
                catch (Wot.WotVersionException exception) when (exception.Code == "version-exhausted")
                {
                    throw ServerErrors.With("version-exhausted", resource.Key,
                        "No generated WoT Version ID fits the Core limit.", ("name", "versionid"));
                }
                if (!existing.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        private static string? AuthoredWotVersion(JsonElement document, string field, string path)
        {
            if (!document.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Object ||
                !version.TryGetProperty(field, out var authored) ||
                authored.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var value = authored.GetString()!;
            if (!SemanticVersion.HasValidSyntax(value, out var hasBuild))
            {
                return null;
            }

            if (hasBuild || value.Length > 128)
            {
                throw ServerErrors.With("invalid-version", path,
                    "A WoT authored Version must be SemVer 2.0.0 without build metadata and fit the Core id limit.",
                    ("name", "versionid"));
            }

            return value;
        }

    }
}
