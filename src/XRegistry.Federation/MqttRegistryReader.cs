// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>One MQTT read outcome. Non-200 statuses carry no application outcome.</summary>
/// <param name="Status">The status carried by the correlated MQTT reply.</param>
/// <param name="Result">The checked result object, or an undefined element.</param>
/// <param name="Error">The checked application error object, or an undefined element.</param>
public sealed record MqttRegistryReadOutcome(string Status, JsonElement Result, JsonElement Error)
{
    /// <summary>Gets exact bytes when the operation returned a Document rather than metadata or an external URL.</summary>
    public FederationDocument? Document { get; internal init; }
}

/// <summary>Performs bounded MQTT reads and mutations against one explicit broker and Registry topic base.</summary>
/// <remarks>The caller must authorize the broker and reserve and protect the response topic using broker ACLs.
/// Use separate response topics for concurrent exchanges. Each read opens a fresh TLS session.
/// No mutation is retried automatically.</remarks>
public sealed class MqttRegistryReader
{
    private readonly Uri _broker;
    private readonly string _requestTopic;
    private readonly string _responseTopic;
    private readonly TimeSpan _timeout;
    private readonly RegistryJsonLimits _jsonLimits;
    private readonly int _maxPacketBytes;
    private readonly MqttConnectCredentials? _credentials;

    /// <summary>Optional additional authorization for the configured broker, exact request topic and response topic.
    /// Called before opening a connection for a read or options request. It cannot authorize another broker.</summary>
    public Func<Uri, string, string, bool>? AuthorizeRead { get; init; }

    /// <summary>Supplies known serving-side catalog evidence for the result origin or for a named collection member.</summary>
    /// <remarks>A null return means unknown. The callback receives the requested path and, for member origins,
    /// the returned member key. Omitted native origins are allowed. Client-side catalog selection and reply labels
    /// do not establish this evidence.</remarks>
    public Func<RegistryPath, string?, MqttCatalogOriginExpectation?>? CatalogOriginExpectation { get; init; }

    /// <summary>Requires exact reported Registry identities for selected result and member origins when supplied.</summary>
    public Func<RegistryPath, string?, string?>? ExpectedRegistryUri { get; init; }

    /// <summary>Requires origin evidence on all reads, including member origins on every collection page.</summary>
    public bool ProducerResolved { get; init; }

    /// <summary>Establishes the applicable model for a successful native Document read without a preverified model.</summary>
    /// <remarks>The callback receives untrusted reply data. Return null when evidence is absent, or
    /// report InconsistentSnapshot when an independently verified immutable pin contradicts the reply.
    /// A native operation error is returned without invoking this callback.</remarks>
    public Func<RegistryPath, JsonElement, CancellationToken, ValueTask<RegistryModel?>>? VerifyNativeDocumentModel { get; init; }

    /// <summary>Authorizes returning an external Document locator for an exact request target.</summary>
    /// <remarks>Without a policy, locator replies are denied. This never authorizes or performs retrieval.</remarks>
    public Func<RegistryPath, string, bool>? AuthorizeDocumentLocator { get; init; }

    internal bool MatchesPublicationAccess(string broker, string? requestTopic) =>
        _broker.OriginalString == broker && _requestTopic == requestTopic;

    /// <summary>Creates a reader without connecting to the broker.</summary>
    public MqttRegistryReader(Uri broker, string requestTopic, string responseTopic, TimeSpan? timeout = null,
        RegistryJsonLimits? jsonLimits = null, int maxPacketBytes = 4 * 1024 * 1024,
        MqttConnectCredentials? credentials = null)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(requestTopic);
        ArgumentNullException.ThrowIfNull(responseTopic);
        if (!CatalogBindingSyntax.IsMqttTlsEndpoint(broker))
        {
            throw new ArgumentException("Expected an explicit MQTT TLS broker authority.", nameof(broker));
        }
        if (!CatalogBindingSyntax.IsMqttTopicBase(requestTopic) || !CatalogBindingSyntax.IsMqttTopicName(responseTopic) ||
            responseTopic.StartsWith("$share/", StringComparison.Ordinal) || requestTopic == responseTopic)
        {
            throw new ArgumentException("A valid Registry topic base and a separate non-shared response topic are required.");
        }
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPacketBytes, 268_435_460);
        _broker = broker;
        _requestTopic = requestTopic;
        _responseTopic = responseTopic;
        _maxPacketBytes = maxPacketBytes;
        _jsonLimits = jsonLimits ?? new();
        _jsonLimits.Validate();
        credentials?.Validate();
        _credentials = credentials;
    }

    /// <summary>Sends one metadata read (model, capabilities, collection, or entity) over TLS.</summary>
    /// <param name="request">A local request descriptor. The binding puts the route in the topic, not in the payload.</param>
    /// <param name="trustRoot">An optional caller-supplied private trust root for this broker.</param>
    /// <param name="cancellationToken">Cancels the complete connection and request.</param>
    public ValueTask<MqttRegistryReadOutcome> ReadAsync(RegistryJson request, X509Certificate2? trustRoot = null,
        CancellationToken cancellationToken = default) =>
        ReadCoreAsync(request, null, trustRoot, cancellationToken);

    /// <summary>Reads the selected Registry root and checks its registryuri against an independent expectation.</summary>
    /// <remarks>Returns failed reads unchanged. A matching assertion does not authenticate the source or pin a revision.</remarks>
    public async ValueTask<MqttRegistryReadOutcome> ReadRegistryRootAsync(string expectedRegistryUri,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedRegistryUri);
        cancellationToken.ThrowIfCancellationRequested();
        _ = FederationSyntax.RegistryIdentity(expectedRegistryUri);
        var result = await ReadNativeAsync(RegistryJson.Parse("""{"operation":"read","target":"/"}"""),
            trustRoot: trustRoot, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.Result.ValueKind == JsonValueKind.Object)
        {
            var root = result.Result.GetProperty("value");
            FederationSyntax.CheckRegistryIdentity(FederationSyntax.RegistryIdentity(root), expectedRegistryUri);
        }
        return result;
    }

    /// <summary>Follows one native read URI only when exactly one caller-authorized Registry matches.</summary>
    /// <remarks>Only supply readers, model evidence and a trust root authorized for this operation.
    /// The URI cannot introduce a broker, topic base or credentials. No returned link is followed automatically.</remarks>
    public static ValueTask<MqttRegistryReadOutcome> ReadNavigationAsync(string address,
        IReadOnlyList<MqttRegistryReader> authorizedRegistries, RegistryModel? verifiedModel = null,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorizedRegistries);
        cancellationToken.ThrowIfCancellationRequested();
        var (broker, topic) = MqttNavigationAddress.DecodeTopic(address);
        var endpoint = MqttTlsConnection.BrokerAddress(broker);
        MqttRegistryReader? selected = null;
        MqttNativeRequest? read = null;
        foreach (var reader in authorizedRegistries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(reader);
            if (!endpoint.Equals(MqttTlsConnection.BrokerAddress(reader._broker)) ||
                MqttNavigationAddress.TryRead(reader._requestTopic, topic) is not { } candidate) { continue; }
            if (selected is not null)
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    "More than one authorized Registry matches the MQTT read address.");
            }
            selected = reader;
            read = candidate;
        }
        if (selected is null || read is null)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The MQTT address does not identify a read on an authorized Registry.");
        }
        var descriptor = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", "read");
            writer.WriteString("target", read.AuthoredTarget);
            if (read.Surface is not null) { writer.WriteString("surface", read.Surface); }
            if (read.DocumentView) { writer.WriteString("view", "document"); }
            writer.WriteEndObject();
        }, selected._jsonLimits);
        return read.Target.Kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection
            ? selected.ReadNativeCollectionAsync(descriptor, trustRoot: trustRoot, verifiedModel: verifiedModel,
                cancellationToken: cancellationToken)
            : selected.ReadNativeAsync(descriptor, verifiedModel, trustRoot, cancellationToken);
    }

    /// <summary>Reads an exact Version or a Resource's selected Document, using an independently verified reply model.</summary>
    /// <remarks>The callback receives the exact request target and untrusted result object. It must return a model only
    /// when a deployment guarantee or independently verified immutable snapshot binds that model to this Registry view
    /// and reply. A prior model read, the reply shape, or matching correlation alone is insufficient.</remarks>
    public ValueTask<MqttRegistryReadOutcome> ReadDocumentAsync(RegistryPath target,
        Func<RegistryPath, JsonElement, CancellationToken, ValueTask<RegistryModel?>> verifyReplyModel,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(verifyReplyModel);
        if (target.HasView || target.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version))
        {
            throw new ArgumentException("A short Document read requires a Resource or exact Version target.", nameof(target));
        }
        var request = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", "document");
            writer.WriteString("target", target.ToXid());
            writer.WriteEndObject();
        }, _jsonLimits);
        return ReadCoreAsync(request, async (path, result, token) =>
        {
            var model = await verifyReplyModel(path, result, token).ConfigureAwait(false);
            return model is not null && model.Groups.TryGetValue(path.GroupType!, out var group) &&
                group.Resources.TryGetValue(path.ResourceType!, out var resource) ? resource : null;
        }, trustRoot, cancellationToken);
    }

    /// <summary>Sends a native collection read and validates the returned member order and page.</summary>
    /// <remarks>For a continuation, supply the original limit request as <paramref name="initialRequest"/>.
    /// A broker or Registry may scope a cursor to a specific session; this reader does not resume a prior connection.</remarks>
    public ValueTask<MqttRegistryReadOutcome> ReadNativeCollectionAsync(RegistryJson request,
        RegistryJson? initialRequest = null, bool sortedByDefault = false, X509Certificate2? trustRoot = null,
        RegistryModel? verifiedModel = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits) with { TopicBase = _requestTopic };
        MqttNativeCollectionReply.RequireRead(native);
        var address = verifiedModel is null ? null : native.ResolveAddress(verifiedModel);
        ulong? continuationLimit = null;
        if (native.Page?.Cursor is not null)
        {
            ArgumentNullException.ThrowIfNull(initialRequest);
            var initial = MqttNativeRequest.Parse(EncodeRequest(initialRequest), _jsonLimits);
            if (!initial.MatchesContinuation(native, new FederationReadBudget(), cancellationToken))
            {
                throw new ArgumentException("The pagination continuation must match its initial native collection read.",
                    nameof(request));
            }
            continuationLimit = initial.Page!.Limit;
        }
        CheckReadAccess(native.Operation, native.AuthoredTarget, native.Surface, native.DocumentView, cancellationToken);
        return ReadThroughSessionAsync<MqttRegistryReadOutcome>(async (session, seconds, token) =>
        {
            var result = await session.RequestNativeCollectionAsync(_requestTopic, payload, native, seconds,
                _jsonLimits, continuationLimit, sortedByDefault, address, token).ConfigureAwait(false);
            MqttCatalogOriginExpectation.Validate(result.Reply?.Result ?? default, native.Target, CatalogOriginExpectation, token);
            MqttCatalogOriginExpectation.ValidateIdentities(result.Reply?.Result ?? default, native.Target,
                ExpectedRegistryUri, ProducerResolved, token);
            return new(result.Status, result.Reply?.Result ?? default, result.Reply?.Error ?? default);
        }, trustRoot, cancellationToken);
    }

    /// <summary>Follows next links from an initial native collection read with a page limit.</summary>
    /// <remarks>Each request uses this reader's authorized route and a fresh connection. A failed
    /// exchange is yielded unchanged as the final outcome. Do not use partial results to infer
    /// absence or uniqueness. Completing a live traversal does not establish a snapshot.</remarks>
    public async IAsyncEnumerable<MqttRegistryReadOutcome> ReadNativePagesAsync(RegistryJson initialRequest,
        X509Certificate2? trustRoot = null, FederationReadBudget? budget = null,
        RegistryModel? verifiedModel = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var initial = MqttNativeRequest.Parse(EncodeRequest(initialRequest), _jsonLimits);
        MqttNativeCollectionReply.RequireRead(initial);
        if (initial.Page?.Limit is null)
        {
            throw new ArgumentException("A page traversal must start with a limit.", nameof(initialRequest));
        }
        budget ??= new();
        budget.ChargeSource();
        var chain = new MqttNativeCollectionReply.PageChain();
        var request = initialRequest;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeRequest();
            var reply = await ReadNativeCollectionAsync(request, initialRequest, trustRoot: trustRoot,
                verifiedModel: verifiedModel, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (reply.Result.ValueKind == JsonValueKind.Undefined)
            {
                yield return reply;
                yield break;
            }
            var next = chain.Accept(reply.Result, budget, cancellationToken);
            yield return reply;
            if (next is null) { yield break; }
            request = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var field in initialRequest.RootElement.EnumerateObject())
                {
                    if (!field.NameEquals("page")) { field.WriteTo(writer); }
                }
                writer.WriteStartObject("page");
                writer.WriteString("cursor", next);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, _jsonLimits);
        }
    }

    /// <summary>Selects one member from an unfiltered, unpaged API view of a single authorized Registry.</summary>
    /// <remarks>Retains the complete reply, including all member origins. A failed exchange returns
    /// its original outcome and no member ID. A complete collection with zero or multiple matches
    /// raises NotFound or Ambiguous. Compose multiple sources before selecting across them.</remarks>
    public async ValueTask<(MqttRegistryReadOutcome Collection, string? MemberId)> SelectNativeMemberAsync(
        RegistryPath collection, FederationLabelSelector selector, X509Certificate2? trustRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        cancellationToken.ThrowIfCancellationRequested();
        var request = SelectionRequest(collection, null);
        var reply = await ReadNativeCollectionAsync(request, trustRoot: trustRoot,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (reply.Result.ValueKind == JsonValueKind.Undefined) { return (reply, null); }
        var selection = new NativeMemberSelection(collection, selector, new FederationReadBudget());
        selection.Inspect(reply, cancellationToken);
        return selection.UniqueMember();
    }

    /// <summary>Selects one member across all native API pages of one authorized Registry view.</summary>
    /// <remarks>Returns the matching page with its origins, or the failed exchange and no member ID.
    /// A partial traversal never establishes uniqueness. The selector is not sent to the broker.</remarks>
    public async ValueTask<(MqttRegistryReadOutcome Page, string? MemberId)> SelectNativeMemberPagedAsync(
        RegistryPath collection, FederationLabelSelector selector, ulong limit, X509Certificate2? trustRoot = null,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentOutOfRangeException.ThrowIfZero(limit);
        cancellationToken.ThrowIfCancellationRequested();
        var request = SelectionRequest(collection, limit);
        budget ??= new();
        var selection = new NativeMemberSelection(collection, selector, budget);
        await foreach (var page in ReadNativePagesAsync(request, trustRoot, budget,
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (page.Result.ValueKind == JsonValueKind.Undefined) { return (page, null); }
            selection.Inspect(page, cancellationToken);
        }
        return selection.UniqueMember();
    }

    private RegistryJson SelectionRequest(RegistryPath collection, ulong? limit)
    {
        ArgumentNullException.ThrowIfNull(collection);
        if (collection.HasView || collection.Kind is not (RegistryPathKind.GroupCollection or
            RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection))
        {
            throw new ArgumentException("A typed collection path is required.", nameof(collection));
        }
        return RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", "read");
            writer.WriteString("target", collection.EscapedPath);
            if (limit.HasValue)
            {
                writer.WriteStartObject("page");
                writer.WriteNumber("limit", limit.Value);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }, _jsonLimits);
    }

    private sealed class NativeMemberSelection(RegistryPath collection, FederationLabelSelector selector, FederationReadBudget budget)
    {
        private (MqttRegistryReadOutcome Page, string Id)? _match;
        private bool _ambiguous;

        internal void Inspect(MqttRegistryReadOutcome reply, CancellationToken cancellationToken)
        {
            foreach (var member in reply.Result.GetProperty("value").EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (collection.Kind == RegistryPathKind.ResourceCollection &&
                    (!member.Value.TryGetProperty("versionid", out var version) ||
                        version.ValueKind != JsonValueKind.String || !RegistryId.IsValid(version.GetString())))
                {
                    throw new FederationException(FederationErrorCode.Unavailable,
                        "Resource label selection requires the default Version projection of every member.");
                }
                member.Value.TryGetProperty("labels", out var labels);
                if (!selector.Matches(labels, budget, cancellationToken)) { continue; }
                _ambiguous |= _match.HasValue;
                _match = (reply, member.Name);
            }
        }

        internal (MqttRegistryReadOutcome, string) UniqueMember() => _match.HasValue && !_ambiguous
            ? _match.Value
            : throw new FederationException(_ambiguous ? FederationErrorCode.Ambiguous : FederationErrorCode.NotFound,
                "The complete MQTT collection did not contain exactly one label match.");
    }

    /// <summary>Sends a native noncollection read or options request and validates the reply.</summary>
    /// <remarks>Supply <paramref name="verifiedModel"/> only when independent evidence establishes that it applies
    /// to the selected Registry view and reply. An external Document URL remains data and is never fetched.</remarks>
    public ValueTask<MqttRegistryReadOutcome> ReadNativeAsync(RegistryJson request, RegistryModel? verifiedModel = null,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits) with { TopicBase = _requestTopic };
        MqttNativeReadReply.RequireRead(native);
        var documentRead = native.Operation == "read" && native.DocumentView;
        var address = verifiedModel is null || documentRead ? null : native.ResolveAddress(verifiedModel);
        CheckReadAccess(native.Operation, native.AuthoredTarget, native.Surface, native.DocumentView, cancellationToken);
        return ReadThroughSessionAsync<MqttRegistryReadOutcome>(async (session, seconds, token) =>
        {
            var result = await session.RequestNativeReadAsync(_requestTopic, payload, native, seconds,
                _jsonLimits, address, token).ConfigureAwait(false);
            MqttCatalogOriginExpectation.Validate(result.Reply?.Result ?? default, native.Target, CatalogOriginExpectation, token);
            MqttCatalogOriginExpectation.ValidateIdentities(result.Reply?.Result ?? default, native.Target,
                ExpectedRegistryUri, ProducerResolved && native.Operation == "read", token);
            if (documentRead && result.Reply?.Result is { ValueKind: JsonValueKind.Object } successful)
            {
                var model = verifiedModel;
                if (model is null && VerifyNativeDocumentModel is { } verify)
                {
                    model = await verify(native.Target, successful, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                if (model is null)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The applicable model was not established for this MQTT document reply.");
                }
                MqttNativeReadReply.ValidateKnownModel(successful.GetProperty("value"), native, native.ResolveAddress(model));
                CheckDocumentLocator(native.Target, successful, token);
            }
            return new(result.Status, result.Reply?.Result ?? default, result.Reply?.Error ?? default)
            {
                Document = result.Reply?.Document
            };
        }, trustRoot, cancellationToken);
    }

    /// <summary>Sends one native delete for the specified exact Version, with an optional Core epoch precondition.</summary>
    /// <remarks>A lost or invalid reply is not proof of failure. Inspect the target under caller policy before deciding
    /// whether to issue another mutation.</remarks>
    public ValueTask<MqttVersionDeletionOutcome> DeleteVersionAsync(RegistryPath target, BigInteger? epoch = null,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireVersionTarget(target);
        var payload = EncodeDeleteRequest(target, epoch);
        return ReadThroughSessionAsync((session, seconds, token) =>
            session.RequestNativeDeleteAsync(_requestTopic, payload, target, seconds, _jsonLimits, token),
            trustRoot, cancellationToken);
    }

    /// <summary>Sends one native exact-Version delete with applicable request flags.</summary>
    /// <remarks>The Registry checks flag applicability. A lost or invalid reply is not proof of failure.</remarks>
    public ValueTask<MqttVersionDeletionOutcome> DeleteVersionWithFlagsAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (target, payload) = ParseFlaggedDelete(request, RegistryPathKind.Version);
        return ReadThroughSessionAsync((session, seconds, token) =>
            session.RequestNativeDeleteAsync(_requestTopic, payload, target, seconds, _jsonLimits, token),
            trustRoot, cancellationToken);
    }

    /// <summary>Sends one native Resource metadata replace.</summary>
    /// <remarks>URLs are not followed. Inspect the Resource after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttResourceMutationOutcome> ReplaceResourceMetadataAsync(RegistryPath target,
        RegistryJson metadata, X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return MutateResourceAsync("replace", target, metadata, null, trustRoot, cancellationToken);
    }

    /// <summary>Sends one native Resource metadata update.</summary>
    /// <remarks>URLs are not followed. Inspect the Resource after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttResourceMutationOutcome> UpdateResourceMetadataAsync(RegistryPath target,
        RegistryJson metadata, X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return MutateResourceAsync("update", target, metadata, null, trustRoot, cancellationToken);
    }

    /// <summary>Sends one native Resource or Meta metadata mutation with applicable request flags.</summary>
    /// <remarks>Supply a native replace or update request. The Registry checks flag applicability.
    /// No navigation is followed and no mutation is retried after an unknown outcome.</remarks>
    public ValueTask<MqttResourceMutationOutcome> MutateResourceMetadataAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits);
        if (native.Operation is not ("replace" or "update") || native.Surface is not null || native.DocumentView ||
            native.Target is not { Kind: RegistryPathKind.Resource or RegistryPathKind.Meta, HasView: false })
        {
            throw new ArgumentException("Expected a native metadata replace or update of a Resource or its Meta.", nameof(request));
        }
        return ReadThroughSessionAsync((session, seconds, token) =>
            session.RequestNativeResourceMutationAsync(_requestTopic, payload, native.Target, documentView: false,
                delete: false, seconds, _jsonLimits, token, native.UsesDocumentProjection), trustRoot, cancellationToken);
    }

    /// <summary>Sends one native replace at a Resource's Meta address.</summary>
    /// <remarks>Inspect the Meta entity after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttResourceMutationOutcome> ReplaceResourceMetaAsync(RegistryPath target,
        RegistryJson metadata, X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return MutateResourceAsync("replace", target, metadata, null, trustRoot, cancellationToken, RegistryPathKind.Meta);
    }

    /// <summary>Sends one native update at a Resource's Meta address.</summary>
    /// <remarks>Inspect the Meta entity after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttResourceMutationOutcome> UpdateResourceMetaAsync(RegistryPath target,
        RegistryJson metadata, X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return MutateResourceAsync("update", target, metadata, null, trustRoot, cancellationToken, RegistryPathKind.Meta);
    }

    /// <summary>Sends one native Resource Document replace with a native Document object and optional metadata.</summary>
    /// <remarks>URLs are not followed. Inspect the Resource after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttResourceMutationOutcome> ReplaceResourceDocumentAsync(RegistryPath target,
        RegistryJson document, RegistryJson? metadata = null, X509Certificate2? trustRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        return MutateResourceAsync("replace", target, metadata, document, trustRoot, cancellationToken);
    }

    /// <summary>Sends one native Resource deletion with an optional Core epoch precondition.</summary>
    /// <remarks>Inspect the Resource after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttResourceMutationOutcome> DeleteResourceAsync(RegistryPath target, BigInteger? epoch = null,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireResourceTarget(target);
        var payload = EncodeDeleteRequest(target, epoch);
        return ReadThroughSessionAsync((session, seconds, token) => session.RequestNativeResourceMutationAsync(
            _requestTopic, payload, target, documentView: false, delete: true, seconds, _jsonLimits, token),
            trustRoot, cancellationToken);
    }

    /// <summary>Sends one native Resource delete with applicable request flags.</summary>
    /// <remarks>The Registry checks flag applicability. A lost or invalid reply is not proof of failure.</remarks>
    public ValueTask<MqttResourceMutationOutcome> DeleteResourceWithFlagsAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (target, payload) = ParseFlaggedDelete(request, RegistryPathKind.Resource);
        return ReadThroughSessionAsync((session, seconds, token) => session.RequestNativeResourceMutationAsync(
            _requestTopic, payload, target, documentView: false, delete: true, seconds, _jsonLimits, token),
            trustRoot, cancellationToken);
    }

    private ValueTask<MqttResourceMutationOutcome> MutateResourceAsync(string operation, RegistryPath target,
        RegistryJson? metadata, RegistryJson? document, X509Certificate2? trustRoot, CancellationToken cancellationToken,
        RegistryPathKind targetKind = RegistryPathKind.Resource)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireResourceTarget(target, targetKind);
        var payload = EncodeWriteRequest(operation, target, metadata, document);
        return ReadThroughSessionAsync((session, seconds, token) => session.RequestNativeResourceMutationAsync(
            _requestTopic, payload, target, documentView: document is not null, delete: false, seconds, _jsonLimits, token),
            trustRoot, cancellationToken);
    }

    /// <summary>Sends one native mutation to a Registry root, Group, or typed collection.</summary>
    /// <remarks>Supply the native request object, including any body and applicable mutation flags.
    /// Navigation is not followed. Inspect the target after an unknown outcome
    /// before issuing another mutation.</remarks>
    public ValueTask<MqttContainerMutationOutcome> MutateContainerAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits);
        if (native.Operation is not ("replace" or "update" or "upsert" or "delete") ||
            native.Surface is not null || native.DocumentView ||
            native.Target.Kind is not (RegistryPathKind.Registry or RegistryPathKind.Group or
                RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection) ||
            native.Flags.ValueKind == JsonValueKind.Object && native.Flags.EnumerateObject().Any(static flag =>
                flag.Name is not ("epoch" or "ignore" or "setdefaultversionid" or "specversion" or
                    "binary" or "inline" or "filter" or "sort" or "doc" or "collections")))
        {
            throw new ArgumentException("Expected a Registry, Group, or collection mutation supported by this requester.", nameof(request));
        }
        return ReadThroughSessionAsync((session, seconds, token) => session.RequestNativeContainerMutationAsync(
            _requestTopic, payload, native, seconds, _jsonLimits, token), trustRoot, cancellationToken);
    }

    /// <summary>Sends one native replace to the Registry's model source service.</summary>
    /// <remarks>Inspect the model source after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttRegistryServiceMutationOutcome> ReplaceModelSourceAsync(RegistryJson modelSource,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default) =>
        MutateServiceAsync("replace", "modelsource", modelSource, trustRoot, cancellationToken);

    /// <summary>Sends one native replacement of the Registry's shared capability configuration.</summary>
    /// <remarks>Omitted capabilities reset to Core defaults. Inspect the configuration after an unknown outcome before retrying.</remarks>
    public ValueTask<MqttRegistryServiceMutationOutcome> ReplaceCapabilitiesAsync(RegistryJson capabilities,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default) =>
        MutateServiceAsync("replace", "capabilities", capabilities, trustRoot, cancellationToken);

    /// <summary>Sends one native update of the supplied top-level Registry capabilities.</summary>
    /// <remarks>Inspect the configuration after an unknown outcome before retrying.</remarks>
    public ValueTask<MqttRegistryServiceMutationOutcome> UpdateCapabilitiesAsync(RegistryJson capabilities,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default) =>
        MutateServiceAsync("update", "capabilities", capabilities, trustRoot, cancellationToken);

    /// <summary>Sends a native model source replacement or capabilities replacement or update with applicable flags.</summary>
    /// <remarks>The Registry checks flag applicability. An unknown outcome is not retried.</remarks>
    public ValueTask<MqttRegistryServiceMutationOutcome> MutateRegistryServiceWithFlagsAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits);
        if (native is not ({ Surface: "modelsource", Operation: "replace" } or
            { Surface: "capabilities", Operation: "replace" or "update" }))
        {
            throw new ArgumentException("Expected a native model source or capabilities mutation.", nameof(request));
        }
        return SendServiceMutationAsync(payload, native.Target, native.Surface, trustRoot, cancellationToken);
    }

    private ValueTask<MqttRegistryServiceMutationOutcome> MutateServiceAsync(string operation, string surface,
        RegistryJson body, X509Certificate2? trustRoot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        cancellationToken.ThrowIfCancellationRequested();
        if (body.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("A native Registry service mutation requires an object.", nameof(body));
        }
        var target = RegistryPath.Parse("/");
        var request = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", operation);
            writer.WriteString("target", target.ToXid());
            writer.WriteString("surface", surface);
            writer.WritePropertyName("body");
            body.RootElement.WriteTo(writer);
            writer.WriteEndObject();
        }, _jsonLimits);
        return SendServiceMutationAsync(EncodeRequest(request), target, surface, trustRoot, cancellationToken);
    }

    private ValueTask<MqttRegistryServiceMutationOutcome> SendServiceMutationAsync(byte[] payload, RegistryPath target, string surface,
        X509Certificate2? trustRoot, CancellationToken cancellationToken) =>
        ReadThroughSessionAsync((session, seconds, token) => session.RequestNativeServiceMutationAsync(
            _requestTopic, payload, target, surface, seconds, _jsonLimits, token), trustRoot, cancellationToken);

    private (RegistryPath Target, byte[] Payload) ParseFlaggedDelete(RegistryJson request, RegistryPathKind kind)
    {
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits);
        if (native.Operation != "delete" || native.Surface is not null || native.DocumentView ||
            native.Target.Kind != kind || native.Target.HasView)
        {
            throw new ArgumentException($"Expected a native delete request at a {kind}.", nameof(request));
        }
        return (native.Target, payload);
    }

    private byte[] EncodeDeleteRequest(RegistryPath target, BigInteger? epoch)
    {
        if (epoch is { Sign: < 0 }) { throw new ArgumentOutOfRangeException(nameof(epoch)); }
        var request = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", "delete");
            writer.WriteString("target", target.ToXid());
            if (epoch is { } value)
            {
                writer.WriteStartObject("flags");
                writer.WritePropertyName("epoch");
                writer.WriteRawValue(value.ToString(CultureInfo.InvariantCulture));
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }, _jsonLimits);
        return EncodeRequest(request);
    }

    /// <summary>Sends one native replace with the supplied exact-Version metadata body.</summary>
    /// <remarks>An epoch precondition belongs in the body. A lost or invalid reply does not establish failure.
    /// Inspect the target under caller policy before deciding whether to send another mutation.</remarks>
    public ValueTask<MqttVersionMetadataMutationOutcome> ReplaceVersionMetadataAsync(RegistryPath target,
        RegistryJson metadata, X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default) =>
        WriteVersionMetadataAsync("replace", target, metadata, trustRoot, cancellationToken);

    /// <summary>Sends one native update with the supplied exact-Version metadata patch.</summary>
    /// <remarks>An epoch precondition belongs in the body. A lost or invalid reply does not establish failure.
    /// Inspect the target under caller policy before deciding whether to send another mutation.</remarks>
    public ValueTask<MqttVersionMetadataMutationOutcome> UpdateVersionMetadataAsync(RegistryPath target,
        RegistryJson metadata, X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default) =>
        WriteVersionMetadataAsync("update", target, metadata, trustRoot, cancellationToken);

    /// <summary>Sends one native exact-Version metadata mutation with applicable request flags.</summary>
    /// <remarks>Supply a native replace or update request. The Registry checks flag applicability.
    /// No navigation is followed and no mutation is retried after an unknown outcome.</remarks>
    public ValueTask<MqttVersionMetadataMutationOutcome> MutateVersionMetadataAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits);
        if (native.Operation is not ("replace" or "update") || native.Surface is not null || native.DocumentView ||
            native.Target is not { Kind: RegistryPathKind.Version, HasView: false })
        {
            throw new ArgumentException("Expected a native metadata replace or update of one exact Version.", nameof(request));
        }
        return ReadThroughSessionAsync((session, seconds, token) =>
            session.RequestNativeMetadataWriteAsync(_requestTopic, payload, native.Target, seconds, _jsonLimits, token,
                native.UsesDocumentProjection), trustRoot, cancellationToken);
    }

    /// <summary>Sends one native replace at an exact Version's Document address.</summary>
    /// <param name="target">The exact Version XID.</param>
    /// <param name="document">The native Document object, containing canonical <c>base64</c> or a <c>url</c> and optional <c>contenttype</c>.</param>
    /// <param name="metadata">Optional Core metadata, including any epoch precondition.</param>
    /// <param name="trustRoot">An optional private trust root for the configured broker.</param>
    /// <param name="cancellationToken">Cancels the connection and request.</param>
    /// <remarks>URLs are not followed. Inspect the target under caller policy before retrying a mutation with an unknown outcome.</remarks>
    public ValueTask<MqttVersionDocumentMutationOutcome> ReplaceVersionDocumentAsync(RegistryPath target,
        RegistryJson document, RegistryJson? metadata = null, X509Certificate2? trustRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        RequireVersionTarget(target);
        var payload = EncodeWriteRequest("replace", target, metadata, document);
        return ReadThroughSessionAsync((session, seconds, token) =>
            session.RequestNativeDocumentWriteAsync(_requestTopic, payload, target, seconds, _jsonLimits, token),
            trustRoot, cancellationToken);
    }

    /// <summary>Sends a native replace at an exact Version's Document address with applicable request flags.</summary>
    /// <remarks>Neither Document URLs nor creation links are followed. An unknown outcome is not retried.</remarks>
    public ValueTask<MqttVersionDocumentMutationOutcome> ReplaceVersionDocumentWithFlagsAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (native, payload) = ParseDocumentMutation(request, "replace", RegistryPathKind.Version);
        return ReadThroughSessionAsync((session, seconds, token) =>
            session.RequestNativeDocumentWriteAsync(_requestTopic, payload, native.Target, seconds, _jsonLimits, token,
                native.UsesDocumentProjection), trustRoot, cancellationToken);
    }

    /// <summary>Sends a native replace at a Resource's Document address with applicable request flags.</summary>
    /// <remarks>Neither Document URLs nor creation links are followed. An unknown outcome is not retried.</remarks>
    public ValueTask<MqttResourceMutationOutcome> ReplaceResourceDocumentWithFlagsAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (native, payload) = ParseDocumentMutation(request, "replace", RegistryPathKind.Resource);
        return ReadThroughSessionAsync((session, seconds, token) =>
            session.RequestNativeResourceMutationAsync(_requestTopic, payload, native.Target, documentView: true,
                delete: false, seconds, _jsonLimits, token, native.UsesDocumentProjection), trustRoot, cancellationToken);
    }

    /// <summary>Sends one upsert at a Resource's metadata address using the supplied Version metadata.</summary>
    /// <remarks>URLs are not followed. Inspect the Resource after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttResourceUpsertOutcome> UpsertResourceMetadataAsync(RegistryPath target,
        RegistryJson metadata, X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return UpsertResourceAsync(target, metadata, null, trustRoot, cancellationToken);
    }

    /// <summary>Sends one native Resource metadata upsert request with applicable flags.</summary>
    /// <remarks>The reply identifies the processed Version. The Registry checks flag applicability.
    /// This method does not follow links or retry a mutation after an unknown outcome.</remarks>
    public ValueTask<MqttResourceUpsertOutcome> UpsertResourceMetadataWithFlagsAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits);
        if (native.Operation != "upsert" || native.Surface is not null || native.DocumentView ||
            native.Target is not { Kind: RegistryPathKind.Resource, HasView: false })
        {
            throw new ArgumentException("Expected a native metadata upsert request at a Resource.", nameof(request));
        }
        var requestedVersion = RequestedProcessVersion(native.Body);
        return ReadThroughSessionAsync((session, seconds, token) => session.RequestNativeResourceUpsertAsync(
            _requestTopic, payload, native.Target, documentView: false, requestedVersion, seconds, _jsonLimits, token,
            native.UsesDocumentProjection), trustRoot, cancellationToken);
    }

    /// <summary>Sends one upsert at a Resource's Document address using a native Document object and optional Version metadata.</summary>
    /// <remarks>URLs are not followed. Inspect the Resource after an unknown outcome before issuing another mutation.</remarks>
    public ValueTask<MqttResourceUpsertOutcome> UpsertResourceDocumentAsync(RegistryPath target,
        RegistryJson document, RegistryJson? metadata = null, X509Certificate2? trustRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        return UpsertResourceAsync(target, metadata, document, trustRoot, cancellationToken);
    }

    /// <summary>Sends a native upsert at a Resource's Document address with applicable request flags.</summary>
    /// <remarks>The reply identifies the processed Version. An unknown outcome is not retried.</remarks>
    public ValueTask<MqttResourceUpsertOutcome> UpsertResourceDocumentWithFlagsAsync(RegistryJson request,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (native, payload) = ParseDocumentMutation(request, "upsert", RegistryPathKind.Resource);
        native.Body.TryGetProperty("metadata", out var metadata);
        var requestedVersion = RequestedProcessVersion(metadata);
        return ReadThroughSessionAsync((session, seconds, token) => session.RequestNativeResourceUpsertAsync(
            _requestTopic, payload, native.Target, documentView: true, requestedVersion, seconds, _jsonLimits, token,
            native.UsesDocumentProjection), trustRoot, cancellationToken);
    }

    private (MqttNativeRequest Native, byte[] Payload) ParseDocumentMutation(RegistryJson request, string operation,
        RegistryPathKind kind)
    {
        var payload = EncodeRequest(request);
        var native = MqttNativeRequest.Parse(payload, _jsonLimits);
        if (native.Operation != operation || native.Surface is not null || !native.DocumentView ||
            native.Target.Kind != kind || native.Target.HasView)
        {
            throw new ArgumentException($"Expected a native document {operation} request at a {kind}.", nameof(request));
        }
        return (native, payload);
    }

    private ValueTask<MqttResourceUpsertOutcome> UpsertResourceAsync(RegistryPath target, RegistryJson? metadata,
        RegistryJson? document, X509Certificate2? trustRoot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireResourceTarget(target);
        var payload = EncodeWriteRequest("upsert", target, metadata, document);
        var requestedVersion = RequestedProcessVersion(metadata?.RootElement ?? default);
        return ReadThroughSessionAsync((session, seconds, token) => session.RequestNativeResourceUpsertAsync(
            _requestTopic, payload, target, document is not null, requestedVersion, seconds, _jsonLimits, token),
            trustRoot, cancellationToken);
    }

    private static RegistryId? RequestedProcessVersion(JsonElement metadata)
    {
        if (metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("versionid", out var version))
        {
            if (version.ValueKind != JsonValueKind.String || !RegistryId.IsValid(version.GetString()))
            {
                throw new ArgumentException("A supplied Version identifier must be a valid ID string.", nameof(metadata));
            }
            return RegistryId.Parse(version.GetString()!);
        }
        return null;
    }

    private ValueTask<MqttVersionMetadataMutationOutcome> WriteVersionMetadataAsync(string operation,
        RegistryPath target, RegistryJson metadata, X509Certificate2? trustRoot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        cancellationToken.ThrowIfCancellationRequested();
        RequireVersionTarget(target);
        var payload = EncodeWriteRequest(operation, target, metadata, null);
        return ReadThroughSessionAsync((session, seconds, token) =>
            session.RequestNativeMetadataWriteAsync(_requestTopic, payload, target, seconds, _jsonLimits, token),
            trustRoot, cancellationToken);
    }

    private byte[] EncodeWriteRequest(string operation, RegistryPath target, RegistryJson? metadata, RegistryJson? document)
    {
        if (metadata is not null && metadata.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("A native Version metadata body must be an object.", nameof(metadata));
        }
        var request = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", operation);
            writer.WriteString("target", target.ToXid());
            if (document is null)
            {
                writer.WritePropertyName("body");
                (metadata ?? throw new ArgumentNullException(nameof(metadata))).RootElement.WriteTo(writer);
            }
            else
            {
                writer.WriteString("view", "document");
                writer.WriteStartObject("body");
                writer.WritePropertyName("document");
                document.RootElement.WriteTo(writer);
                if (metadata is not null)
                {
                    writer.WritePropertyName("metadata");
                    metadata.RootElement.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }, _jsonLimits);
        var payload = EncodeRequest(request);
        if (document is not null)
        {
            _ = MqttNativeRequest.Parse(payload, _jsonLimits);
        }
        return payload;
    }

    private static void RequireVersionTarget(RegistryPath target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Kind != RegistryPathKind.Version || target.HasView)
        {
            throw new ArgumentException("Native MQTT writes require an exact Version XID.", nameof(target));
        }
    }

    private static void RequireResourceTarget(RegistryPath target, RegistryPathKind kind = RegistryPathKind.Resource)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Kind != kind || target.HasView)
        {
            throw new ArgumentException(kind == RegistryPathKind.Meta
                ? "Native MQTT Meta mutations require a Resource Meta XID."
                : "Native MQTT Resource mutations require a Resource XID.", nameof(target));
        }
    }

    private ValueTask<MqttRegistryReadOutcome> ReadCoreAsync(RegistryJson request,
        Func<RegistryPath, JsonElement, CancellationToken, ValueTask<RegistryResourceDefinition?>>? verifyDocumentReply,
        X509Certificate2? trustRoot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = EncodeRequest(request);
        var parsed = MqttShortReadRequest.Parse(payload, _jsonLimits);
        if (parsed.Operation == "document" && verifyDocumentReply is null)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The MQTT metadata reader does not support document-byte reads.");
        }
        CheckReadAccess("read", parsed.Target.EscapedPath,
            parsed.Operation is "model" or "capabilities" ? parsed.Operation : null,
            parsed.Operation == "document", cancellationToken);
        return ReadThroughSessionAsync<MqttRegistryReadOutcome>(async (session, seconds, token) =>
        {
            var result = await session.RequestAsync(_requestTopic, payload, seconds, _jsonLimits, _jsonLimits,
                verifiedResourceType: null, token, verifyDocumentReply).ConfigureAwait(false);
            MqttCatalogOriginExpectation.Validate(result.Reply?.Result ?? default, parsed.Target, CatalogOriginExpectation, token);
            MqttCatalogOriginExpectation.ValidateIdentities(result.Reply?.Result ?? default, parsed.Target,
                ExpectedRegistryUri, ProducerResolved, token);
            if (parsed.Operation == "document" && result.Reply?.Result is { ValueKind: JsonValueKind.Object } successful)
            {
                CheckDocumentLocator(parsed.Target, successful, token);
            }
            return new(result.Status, result.Reply?.Result ?? default, result.Reply?.Error ?? default)
            {
                Document = result.Reply?.Document
            };
        }, trustRoot, cancellationToken);
    }

    private void CheckDocumentLocator(RegistryPath target, JsonElement result, CancellationToken token)
    {
        var value = result.GetProperty("value");
        if (!MqttNativeReadReply.IsWrapper(value) || !value.GetProperty("document").TryGetProperty("url", out var url))
        {
            return;
        }
        var locator = url.GetString()!;
        if (DocumentUriReference.HasAuthoredUserInfo(locator) || AuthorizeDocumentLocator?.Invoke(target, locator) != true)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, "The MQTT Document locator is not authorized.");
        }
        token.ThrowIfCancellationRequested();
    }

    private void CheckReadAccess(string operation, string target, string? surface, bool document, CancellationToken token)
    {
        var topic = MqttNativeRequest.Topic(_requestTopic, operation, target, surface, document);
        if (topic == _responseTopic || AuthorizeRead?.Invoke(_broker, topic, _responseTopic) == false)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, "The MQTT read route is not authorized.");
        }
        token.ThrowIfCancellationRequested();
    }

    private byte[] EncodeRequest(RegistryJson request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = request.RootElement.GetRawText();
        if (Encoding.UTF8.GetByteCount(text) > _jsonLimits.MaxBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT request exceeds its JSON byte limit.");
        }
        return Encoding.UTF8.GetBytes(text);
    }

    private async ValueTask<T> ReadThroughSessionAsync<T>(
        Func<MqttShortReadSession, ushort, CancellationToken, ValueTask<T>> read,
        X509Certificate2? trustRoot, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(_timeout);
        var started = Stopwatch.GetTimestamp();
        var stream = await MqttTlsConnection.ConnectAsync(_broker, _timeout, trustRoot, lifetime.Token).ConfigureAwait(false);
        await using var connection = stream.ConfigureAwait(false);
        var clientId = "xreg" + Guid.NewGuid().ToString("N")[..19];
        var seconds = (ushort)Math.Ceiling(_timeout.TotalSeconds);
        var session = await MqttShortReadSession.OpenAsync(stream, clientId, _responseTopic, seconds,
            _maxPacketBytes, _maxPacketBytes, 64, lifetime.Token, _credentials).ConfigureAwait(false);
        session.CatalogOriginExpectation = CatalogOriginExpectation;
        session.ExpectedRegistryUri = ExpectedRegistryUri;
        session.JsonLimits = _jsonLimits;
        if (session.Limits.KeepAliveSeconds is > 0 and var brokerKeepAlive &&
            TimeSpan.FromSeconds(brokerKeepAlive) < _timeout)
        {
            var remaining = TimeSpan.FromSeconds(brokerKeepAlive) - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) { lifetime.Cancel(); }
            else { lifetime.CancelAfter(remaining); }
        }
        return await read(session, seconds, lifetime.Token).ConfigureAwait(false);
    }
}
