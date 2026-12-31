// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Client;
using XRegistry.Http;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>A selected, bounded live HTTP Registry source using the existing core HTTP APIs.</summary>
/// <remarks>
/// Owns its client and session deadline. Reads are serialized rather than silently queued.
/// Observations are best-effort live reads, not an atomic or immutable multi-URL snapshot.
/// </remarks>
public sealed partial class HttpFederationReadSource : IFederationReadSource, IDisposable
{
    private readonly XRegistryHttpClient _client;
    private readonly FederationReadBudget _budget;
    private readonly HttpFederationReadOptions _options;
    private readonly CancellationTokenSource _deadline;
    private readonly List<HttpFederationObservation> _observations = [];
    private readonly ReadOnlyCollection<HttpFederationObservation> _observationView;
    private Queue<(string Uri, string? ETag, string? Type, byte[] Digest)>? _captureBodies;
    private bool _rechecking;
    private JsonElement _bootstrapRoot;
    private Uri? _effectiveRoot;
    private JsonElement _effectiveModel;
    private JsonElement _modelSource;
    private string? _registryId;
    private int _reading;
    private int _disposed;

    private HttpFederationReadSource(XRegistryHttpClient client, HttpFederationReadOptions options,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        _client = client;
        _options = options;
        _budget = budget;
        _deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _deadline.CancelAfter(options.Timeout);
        _observationView = _observations.AsReadOnly();
        Context = new NativeRegistryContext("http", client.Root.AbsoluteUri);
    }

    /// <inheritdoc />
    public NativeRegistryContext Context { get; private set; }
    /// <summary>Gets the independently verified Core version.</summary>
    public string SpecVersion { get; private set; } = "";
    /// <inheritdoc />
    public RegistryModel Model { get; private set; } = null!;
    /// <inheritdoc />
    public JsonElement Capabilities { get; private set; }
    /// <summary>Whether the selected source supplied an enabled-capabilities representation during bootstrap.</summary>
    public bool HasCapabilitiesEvidence => Capabilities.ValueKind == JsonValueKind.Object;
    /// <summary>Gets bounded retrieval evidence without authorizing shared caches or granting an immutable pin.</summary>
    public IReadOnlyList<HttpFederationObservation> Observations => _observationView;
    /// <summary>Outcome of the most recently finished read. Retain this value before initiating another read.
    /// Cancellation leaves an incomplete capture without a Federation failure code.</summary>
    public HttpFederationCapture? LastCapture { get; private set; }

    /// <summary>Verifies the Registry version before acquiring model and enabled-capability context.</summary>
    public static ValueTask<HttpFederationReadSource> OpenAsync(
        Uri registryRoot, XRegistryHttpClientOptions? transportOptions = null,
        HttpFederationReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        return OpenAsync(registryRoot, transportOptions, options, new(options.Limits), cancellationToken);
    }

    /// <summary>Opens a source using an existing operation-wide budget, including bootstrap and subsequent HTTP reads.</summary>
    /// <remarks>When options are supplied, their Limits must be the shared budget's Limits instance. No independent counter set is created.</remarks>
    public static async ValueTask<HttpFederationReadSource> OpenAsync(
        Uri registryRoot, XRegistryHttpClientOptions? transportOptions, HttpFederationReadOptions? options,
        FederationReadBudget budget, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registryRoot);
        ArgumentNullException.ThrowIfNull(budget);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new() { Limits = budget.Limits };
        ArgumentNullException.ThrowIfNull(options.Limits);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        if (!ReferenceEquals(options.Limits, budget.Limits))
        {
            throw new ArgumentException("Shared HTTP source options must use budget.Limits.", nameof(options));
        }
        if (options.Timeout <= TimeSpan.Zero || options.Timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "A finite live-capture deadline up to ten minutes is required.");
        }
        if (options.RequireImmutableSnapshot)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Ordinary live HTTP cannot supply an immutable producer snapshot pin.");
        }

        budget.ChargeSource();
        var source = new HttpFederationReadSource(new XRegistryHttpClient(registryRoot, transportOptions), options, budget, cancellationToken);
        var opened = false;
        try
        {
            source._client.SelectReadRoot(registryRoot);
            var root = await source.MetadataAsync("", "/", null, source._deadline.Token).ConfigureAwait(false);
            source.SpecVersion = FederationJson.String(root, "specversion");
            if (source.SpecVersion != "1.0-rc4")
            {
                throw new FederationException(FederationErrorCode.UnsupportedVersion, "The selected HTTP Registry returns an unsupported Core version.");
            }
            source.ValidateIdentity(root, "/");
            var effective = source._effectiveRoot ?? registryRoot;
            if (effective.Query.Length != 0)
            {
                throw FederationJson.Invalid("The verified Registry root cannot contain a query.");
            }
            source._client.SelectReadRoot(effective);
            source.Context = new NativeRegistryContext("http", effective.OriginalString)
            {
                RegistryUri = FederationSyntax.RegistryIdentity(root), RootIdentityChecked = true
            };
            source._bootstrapRoot = root;
            if (root.TryGetProperty("registryid", out _))
            {
                source._registryId = FederationJson.String(root, "registryid");
            }

            source._effectiveModel = root.TryGetProperty("model", out var model) ? model :
                await source.MetadataAsync("model", null, null, source._deadline.Token).ConfigureAwait(false);
            source.Capabilities = root.TryGetProperty("capabilities", out var capabilities) ? capabilities :
                await source.MetadataAsync("capabilities", null, null, source._deadline.Token).ConfigureAwait(false);
            FederationCapabilities.GetResolutionOwner(source.Capabilities);
            source.ValidateAvailableApis(source._deadline.Token);
            if (source.Capabilities.TryGetProperty("flags", out var flags) && flags.ValueKind != JsonValueKind.Null)
            {
                if (flags.ValueKind != JsonValueKind.Array)
                {
                    throw FederationJson.Invalid("Enabled HTTP capability flags must be null or an array of strings.");
                }
                foreach (var flag in flags.EnumerateArray())
                {
                    source._deadline.Token.ThrowIfCancellationRequested();
                    source._budget.ChargeWork();
                    if (flag.ValueKind != JsonValueKind.String)
                    {
                        throw FederationJson.Invalid("Enabled HTTP capability flags must be null or an array of strings.");
                    }
                }
            }

            source._modelSource = root.TryGetProperty("modelsource", out var declared) ? declared : default;
            if (source._modelSource.ValueKind == JsonValueKind.Undefined && source.ApiAvailable("modelsource"))
            {
                try
                {
                    source._modelSource = await source.MetadataAsync("modelsource", null, null, source._deadline.Token).ConfigureAwait(false);
                }
                catch (FederationException exception) when (ExplicitlyUnsupportedModelSource(exception) &&
                    (source.HasEnabledFlag("inline") || source.ApiAvailable("export")))
                {
                    source._modelSource = await source.ReadAlternateModelSourceAsync(root, source._deadline.Token).ConfigureAwait(false);
                }
            }
            var compileSource = source._modelSource.ValueKind == JsonValueKind.Undefined ||
                source._modelSource.ValueKind == JsonValueKind.Object && !source._modelSource.EnumerateObject().MoveNext()
                ? source._effectiveModel : source._modelSource;
            var modelLimits = new RegistryJsonLimits
            {
                MaxBytes = options.Limits.MaxObjectBytes,
                MaxDepth = options.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Max(1, Math.Min(int.MaxValue, options.Limits.MaxWork - source._budget.Work)),
            };
            source.Model = RegistryModel.CompileWithCancellation(RegistryJson.FromElement(compileSource, modelLimits),
                new RegistryModelCompilationOptions
                {
                    SourceUri = new Uri(source._client.Root, "modelsource"),
                    Resolver = options.ModelResolver is null ? null : new ModelResolver(options.ModelResolver, source._budget, source._deadline.Token),
                    MaxIncludeDepth = Math.Min(32, options.Limits.MaxDepth),
                    MaxResourceImportDepth = Math.Min(64, options.Limits.MaxDepth),
                    JsonLimits = modelLimits,
                    MaxExpandedNodes = modelLimits.MaxNodes,
                    ChargeWork = count =>
                    {
                        source._deadline.Token.ThrowIfCancellationRequested();
                        source._budget.ChargeWork(count);
                    },
                }, source._deadline.Token);
            if (!FederationJson.EqualBounded(source._effectiveModel, source.Model.EffectiveModel.RootElement,
                source._budget, source._deadline.Token))
            {
                throw FederationJson.Invalid("The HTTP effective model contradicts the captured model material.");
            }
            opened = true;
            return source;
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code is "model_resolution_required" or "model_resolution_failed")
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The source model requires explicitly authorized include resolution.", exception.Diagnostic.Code, exception);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
        catch (HttpRequestException exception)
        {
            throw TransportFailure(exception);
        }
        finally
        {
            if (!opened)
            {
                source.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<FederationReadResult> ReadAsync(
        FederationReadRequest request, CancellationToken cancellationToken = default) =>
        ReadCoreAsync(request, null, cancellationToken);

    internal ValueTask<FederationReadResult> ReadWotCandidatesAsync(FederationReadRequest collection,
        string identity, CancellationToken cancellationToken)
    {
        // A wildcard or group separator must never change the meaning of an authored identifier.
        var filter = _options.FilterWotCandidates && HasCapabilitiesEvidence && HasEnabledFlag("filter") &&
            identity.Length is > 0 and <= 1024 && identity.IndexOfAny(['*', ',', '\\']) < 0;
        return ReadCoreAsync(collection, null, cancellationToken, wotId: filter ? identity : null);
    }

    /// <summary>Reads the advertised Core export as a live document-view Registry result.</summary>
    /// <remarks>Inlined navigation is checked within the returned document. This does not fetch omitted
    /// entities or Documents, establish capture completeness, or claim an immutable snapshot.</remarks>
    public ValueTask<FederationReadResult> ReadExportAsync(CancellationToken cancellationToken = default) =>
        ReadCoreAsync(new(FederationOperation.Entity, "/"), null, cancellationToken, export: true);

    /// <summary>Reads the advertised export and verifies its graph and supplied inline Documents against a Publication.</summary>
    /// <remarks>Verifies retained attributes and case-sensitive membership. Inline JSON must preserve the pinned
    /// token bytes; no external Documents or uninlined navigation URLs are fetched.</remarks>
    public ValueTask<FederationReadResult> ReadVerifiedPublicationExportAsync(PublicationOpenedSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ReadCoreAsync(new(FederationOperation.Entity, "/"), null, cancellationToken, export: true, publication: snapshot);
    }

    /// <summary>Reads one exact Version's raw Document using an explicit strong HTTP validator.</summary>
    /// <remarks>The caller must use a tag from this raw representation under the same authorization and
    /// content negotiation. No default selection, redirects, ranges, or cached bytes are used.</remarks>
    public ValueTask<FederationReadResult> ReadDocumentIfMatchAsync(string versionXid, string strongEntityTag,
        CancellationToken cancellationToken = default)
    {
        var request = new FederationReadRequest(FederationOperation.Document, versionXid);
        if (request.Parts.Length != 6)
        {
            throw new ArgumentException("A conditional Document read requires an exact Version XID.", nameof(versionXid));
        }
        return ReadCoreAsync(request, XRegistryHttpClient.ParseStrongEntityTag(strongEntityTag), cancellationToken);
    }

    /// <summary>Reads one exact Version's Document from this HTTP projection and verifies it against the retained Publication.</summary>
    /// <remarks>The caller must select and authorize this HTTP view independently. This checks the Registry ID,
    /// any retained model representations, and exact Document bytes. Supports one retained alias hop.
    /// It does not claim that other responses
    /// or an external redirect target match the snapshot.</remarks>
    public async ValueTask<FederationDocument> ReadVerifiedPublicationDocumentAsync(PublicationOpenedSnapshot snapshot,
        string versionXid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var request = new FederationReadRequest(FederationOperation.Document, versionXid);
        if (request.Parts.Length != 6)
        {
            throw new ArgumentException("A verified Publication Document read requires an exact Version XID.", nameof(versionXid));
        }
        var result = await ReadCoreAsync(request, null, cancellationToken, publication: snapshot).ConfigureAwait(false);
        return result.Document!;
    }

    /// <summary>Reads the Document of a Resource's retained default Version and verifies its Publication pin.</summary>
    /// <remarks>Checks projected Resource Meta before and after the exact Version read. Supports one retained
    /// alias hop and never uses a projected URL to select an alias target or Version.</remarks>
    public async ValueTask<FederationDocument> ReadVerifiedPublicationDefaultDocumentAsync(PublicationOpenedSnapshot snapshot,
        string resourceXid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var request = new FederationReadRequest(FederationOperation.Document, resourceXid);
        if (request.Parts.Length != 4)
        {
            throw new ArgumentException("A verified default Document read requires a Resource XID.", nameof(resourceXid));
        }
        var result = await ReadCoreAsync(request, null, cancellationToken, publication: snapshot).ConfigureAwait(false);
        return result.Document!;
    }

    /// <summary>Reads exact Version metadata and checks the retained Version attributes against the HTTP response.</summary>
    /// <remarks>Does not fetch Document content or verify attributes absent from the capture. Representation-local
    /// navigation is validated by the ordinary document-view reader rather than compared to stored URLs.</remarks>
    public ValueTask<FederationReadResult> ReadVerifiedPublicationVersionAsync(PublicationOpenedSnapshot snapshot,
        string versionXid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var request = new FederationReadRequest(FederationOperation.Entity, versionXid);
        if (request.Parts.Length != 6)
        {
            throw new ArgumentException("A verified Publication metadata read requires an exact Version XID.", nameof(versionXid));
        }
        return ReadCoreAsync(request, null, cancellationToken, publication: snapshot);
    }

    /// <summary>Reads Resource Meta and checks its retained attributes, including the default Version ID.</summary>
    /// <remarks>The input is the exact Meta XID. This does not resolve the default Version or follow its navigation URL.</remarks>
    public ValueTask<FederationReadResult> ReadVerifiedPublicationMetaAsync(PublicationOpenedSnapshot snapshot,
        string metaXid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var request = new FederationReadRequest(FederationOperation.Entity, metaXid);
        if (request.Parts.Length != 5 || request.Parts[^1] != "meta")
        {
            throw new ArgumentException("A verified Publication Meta read requires a Resource Meta XID.", nameof(metaXid));
        }
        return ReadCoreAsync(request, null, cancellationToken, publication: snapshot);
    }

    /// <summary>Reads an exact Resource's Version collection and compares it with the retained collection.</summary>
    /// <remarks>Verifies membership and retained metadata across all returned pages. Does not read Documents.</remarks>
    public ValueTask<FederationReadResult> ReadVerifiedPublicationVersionsAsync(PublicationOpenedSnapshot snapshot,
        string collectionXid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var request = new FederationReadRequest(FederationOperation.Collection, collectionXid);
        if (request.Parts.Length != 5 || request.Parts[^1] != "versions")
        {
            throw new ArgumentException("A verified Publication collection read requires a Version collection path.", nameof(collectionXid));
        }
        return ReadCoreAsync(request, null, cancellationToken, publication: snapshot);
    }

    /// <summary>Verifies a Group, Resource, or Version collection against its retained Publication map.</summary>
    /// <remarks>Compares every page and does not request inline entities or Documents.</remarks>
    public ValueTask<FederationReadResult> ReadVerifiedPublicationCollectionAsync(PublicationOpenedSnapshot snapshot,
        string collectionXid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ReadCoreAsync(new(FederationOperation.Collection, collectionXid), null, cancellationToken, publication: snapshot);
    }

    /// <summary>Verifies standalone Registry, Group, Resource, Meta, or Version metadata against the retained Publication.</summary>
    /// <remarks>Does not fetch Document content, follow entity navigation, or verify absent capture attributes.</remarks>
    public ValueTask<FederationReadResult> ReadVerifiedPublicationEntityAsync(PublicationOpenedSnapshot snapshot,
        string entityXid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var request = new FederationReadRequest(FederationOperation.Entity, entityXid);
        return ReadCoreAsync(request, null, cancellationToken, publication: snapshot);
    }

    private async ValueTask<FederationReadResult> ReadCoreAsync(
        FederationReadRequest request, EntityTagHeaderValue? ifMatch, CancellationToken cancellationToken, bool export = false,
        PublicationOpenedSnapshot? publication = null, string? wotId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            throw new InvalidOperationException("A live HTTP source session permits only one active read.");
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _deadline.Token);
        var start = _observations.Count;
        string? selectedXid = null;
        IReadOnlyList<string> versions = [];
        FederationErrorCode? failure = null;
        try
        {
            if (_options.RecheckLiveCapture && publication is null) { _captureBodies = new(); }
            var result = await ReadSelectedAsync().ConfigureAwait(false);
            if (_captureBodies is not null && _observations.Count - start > 1)
            {
                _rechecking = true;
                FederationReadResult repeated;
                try
                {
                    repeated = await ReadSelectedAsync().ConfigureAwait(false);
                }
                catch (FederationException exception) when (exception.Code is FederationErrorCode.NotFound or FederationErrorCode.Ambiguous)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The previously selected result changed during the live capture.", exception.Diagnostic, exception)
                    {
                        HttpStatusCode = exception.HttpStatusCode,
                        HttpProblemDetails = exception.HttpProblemDetails,
                        HttpTransactionId = exception.HttpTransactionId,
                        HasInvalidHttpTransactionId = exception.HasInvalidHttpTransactionId
                    };
                }
                if (_captureBodies.Count != 0 || repeated.SelectedXid != result.SelectedXid)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The live capture did not repeat the same selection.");
                }
            }
            versions = CaptureVersionXids(request, result, linked.Token);
            selectedXid = result.SelectedXid;
            return result;
        }
        catch (FederationException exception)
        {
            failure = exception.Code;
            throw;
        }
        catch (RegistryException exception)
        {
            var translated = FederationJson.FromCore(exception);
            failure = translated.Code;
            throw translated;
        }
        catch (HttpRequestException exception)
        {
            var translated = TransportFailure(exception);
            failure = translated.Code;
            throw translated;
        }
        finally
        {
            _captureBodies = null;
            _rechecking = false;
            LastCapture = new(Context.Source, SpecVersion, request, export, publication?.OpenRecord.Snapshot.Digest,
                start, _observations.Count - start, selectedXid, failure) { VersionXids = versions };
            Volatile.Write(ref _reading, 0);
        }

        async ValueTask<FederationReadResult> ReadSelectedAsync()
        {
            linked.Token.ThrowIfCancellationRequested();
            Context.CheckIdentity(request.ExpectedRegistryUri);
            if (export) { return await ReadExportCoreAsync(publication, linked.Token).ConfigureAwait(false); }
            if (request.Operation == FederationOperation.Document)
            {
                if (publication is not null)
                {
                    return await ReadVerifiedPublicationDocumentCoreAsync(request, publication, linked.Token).ConfigureAwait(false);
                }
                return await DocumentAsync(request, linked.Token, ifMatch: ifMatch).ConfigureAwait(false);
            }
            if (request.Operation == FederationOperation.Model)
            {
                return FromJson("/", writer =>
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName("model");
                    _effectiveModel.WriteTo(writer);
                    if (_modelSource.ValueKind != JsonValueKind.Undefined)
                    {
                        writer.WritePropertyName("modelsource");
                        _modelSource.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }, linked.Token);
            }
            if (request.Operation == FederationOperation.Capabilities)
            {
                return FromJson("/", Capabilities.WriteTo, linked.Token);
            }
            if (publication is not null)
            {
                return await ReadVerifiedPublicationMetadataCoreAsync(request, publication, linked.Token).ConfigureAwait(false);
            }
            if (request.Operation == FederationOperation.Collection)
            {
                return await CollectionAsync(request, linked.Token, wotId: wotId).ConfigureAwait(false);
            }
            return await EntityAsync(request, linked.Token).ConfigureAwait(false);
        }
    }

    private async ValueTask<FederationReadResult> ReadVerifiedPublicationDocumentCoreAsync(FederationReadRequest request,
        PublicationOpenedSnapshot snapshot, CancellationToken token)
    {
        try
        {
            var captured = CheckPublicationContext(snapshot, token);
            FederationReadRequest? metaRequest = null;
            FederationReadRequest? aliasRequest = null;
            var retainedMeta = default(JsonElement);
            var retainedAlias = default(JsonElement);
            var useDefault = request.Parts.Length == 4;
            var selectedResource = useDefault ? request.Target : "/" + WirePath(request.Parts[..4]);
            var sourceMeta = new FederationReadRequest(FederationOperation.Entity, selectedResource + "/meta");
            var sourceMetadata = LocatePublicationEntity(captured, sourceMeta.Parts, token);
            if (sourceMetadata.ValueKind == JsonValueKind.Object && sourceMetadata.TryGetProperty("xref", out var xref))
            {
                aliasRequest = sourceMeta;
                retainedAlias = sourceMetadata;
                selectedResource = ReadAliasTarget(xref.ValueKind == JsonValueKind.String ? xref.GetString() : null,
                    DocumentTreeFormat.Resource(Model, request.Parts));
                metaRequest = new(FederationOperation.Entity, selectedResource + "/meta");
                retainedMeta = RequireRetainedMeta(LocatePublicationEntity(captured, metaRequest.Parts, token));
                if (retainedMeta.TryGetProperty("xref", out _))
                {
                    throw new FederationException(FederationErrorCode.NotFound, "A second retained alias hop has no retrievable Document.");
                }
            }
            else if (useDefault)
            {
                metaRequest = sourceMeta;
                retainedMeta = RequireRetainedMeta(sourceMetadata);
            }
            if (metaRequest is not null)
            {
                var id = useDefault ? ReadDefaultVersionId(FederationJson.Required(retainedMeta, "defaultversionid")) : request.Parts[^1];
                request = new(FederationOperation.Document, selectedResource + "/versions/" + Uri.EscapeDataString(id));
            }
            var association = snapshot.Manifest.FindDocument(request.Target) ??
                throw new FederationException(FederationErrorCode.NotFound, "The selected Version has no Publication Document association.");
            snapshot.CheckRetainedDocumentPolicy(request.Target, token);
            if (association.Content.Size > _budget.Limits.MaxObjectBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The retained Document exceeds the HTTP object budget.");
            }
            _budget.CheckResultBytes((long)association.Content.Size);
            var retainedVersion = LocatePublicationEntity(captured, request.Parts, token);
            if (retainedVersion.ValueKind == JsonValueKind.Object)
            {
                CheckRetainedPublicationIdentity(retainedVersion, request.Target, request.Parts);
            }
            else if (LocatePublicationEntity(captured, request.Parts[..4], token) is
            { ValueKind: JsonValueKind.Object } retainedResource && retainedResource.TryGetProperty("versions", out _))
            {
                throw FederationJson.Invalid("A Publication Document association has no Version in the retained collection.");
            }
            if (aliasRequest is not null) { CheckRetainedPublicationIdentity(retainedAlias, aliasRequest.Target, aliasRequest.Parts); }
            if (metaRequest is not null) { CheckRetainedPublicationIdentity(retainedMeta, metaRequest.Target, metaRequest.Parts); }
            if (retainedVersion.ValueKind == JsonValueKind.Object &&
                PublicationDocumentField(request.Parts) is { } field && retainedVersion.TryGetProperty(field + "url", out _))
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "A retained external Document reference cannot verify a local HTTP Document response.");
            }
            ValidateRetainedDocumentMediaType(retainedVersion, token);
            RegistryNumber? expectedEpoch = null;
            if (retainedVersion.ValueKind == JsonValueKind.Object && retainedVersion.TryGetProperty("epoch", out var epoch))
            {
                if (epoch.ValueKind != JsonValueKind.Number ||
                    RegistryNumber.FromElement(epoch) is not { IsInteger: true, Significand.Sign: >= 0 } number)
                {
                    throw FederationJson.Invalid("A retained Publication Version epoch must be an unsigned integer.");
                }
                expectedEpoch = number;
            }
            if (aliasRequest is not null || metaRequest is not null)
            {
                _budget.CheckRemainingBytes((long)association.Content.Size);
            }
            if (aliasRequest is not null) { await CheckMetaAsync(aliasRequest, retainedAlias, alias: true).ConfigureAwait(false); }
            if (metaRequest is not null) { await CheckMetaAsync(metaRequest, retainedMeta, alias: false).ConfigureAwait(false); }
            token.ThrowIfCancellationRequested();
            _budget.CheckRemainingBytes((long)association.Content.Size);
            var result = await DocumentAsync(request, token, requireSelectedDefault: useDefault,
                    expectedEpoch: expectedEpoch, pinnedDocument: association.Content, retainedVersion: retainedVersion,
                    publication: snapshot)
                .ConfigureAwait(false);
            if (result.Document is not { } document)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "An external Document reference cannot verify the projected bytes.");
            }
            if (metaRequest is not null) { await CheckMetaAsync(metaRequest, retainedMeta, alias: false, recheck: true).ConfigureAwait(false); }
            if (aliasRequest is not null) { await CheckMetaAsync(aliasRequest, retainedAlias, alias: true, recheck: true).ConfigureAwait(false); }
            snapshot.CheckRetainedContextPolicy(token);
            snapshot.CheckRetainedDocumentPolicy(request.Target, token);
            return FederationReadResult.FromDocument(result.SelectedXid, result.Context, document.WithBase(association.Base));

            static JsonElement RequireRetainedMeta(JsonElement metadata)
            {
                if (metadata.ValueKind != JsonValueKind.Object)
                {
                    throw new FederationException(FederationErrorCode.NotFound, "The Resource has no retained Publication Meta.");
                }
                return metadata;
            }

            async ValueTask CheckMetaAsync(FederationReadRequest meta, JsonElement retained, bool alias, bool recheck = false)
            {
                CheckSelectionPolicy(token);
                JsonElement projectedMeta;
                try
                {
                    projectedMeta = (await EntityAsync(meta, token, snapshot.HasVersionPolicy ? CheckSelectionPolicy : null)
                        .ConfigureAwait(false)).Metadata.GetProperty("entity");
                }
                catch (HttpRequestException exception) when (recheck)
                {
                    token.ThrowIfCancellationRequested();
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The transport could not recheck projected Resource Meta after the Document read.", innerException: exception)
                    { HttpStatusCode = (int?)exception.StatusCode };
                }
                catch (FederationException exception) when (recheck &&
                    exception.Code is FederationErrorCode.NotFound or FederationErrorCode.Unavailable)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The projected Resource Meta could not be rechecked after the Document read.",
                        exception.Diagnostic, exception)
                    {
                        HttpStatusCode = exception.HttpStatusCode,
                        HttpProblemDetails = exception.HttpProblemDetails,
                        HttpTransactionId = exception.HttpTransactionId,
                        HasInvalidHttpTransactionId = exception.HasInvalidHttpTransactionId
                    };
                }
                if (projectedMeta.TryGetProperty("xref", out _) != alias) { throw MetadataMismatch(); }
                if (alias || useDefault)
                {
                    CheckPublicationAttributes(retained, projectedMeta, null, meta: true, null,
                        verifyInlineSeparately: false, token);
                }
                CheckSelectionPolicy(token);
            }

            void CheckSelectionPolicy(CancellationToken readToken)
            {
                snapshot.CheckRetainedContextPolicy(readToken);
                snapshot.CheckRetainedDocumentPolicy(request.Target, readToken);
            }
        }
        catch (PublicationException exception) when (exception.Code is "size_mismatch" or "digest_mismatch")
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The HTTP Document does not match the retained Publication bytes.", innerException: exception);
        }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The retained Publication Document is not authorized.", innerException: exception);
        }
    }

    private async ValueTask<FederationReadResult> ReadVerifiedPublicationMetadataCoreAsync(FederationReadRequest request,
        PublicationOpenedSnapshot snapshot, CancellationToken token)
    {
        try
        {
            var captured = CheckPublicationContext(snapshot, token);
            Action<CancellationToken>? checkPolicy = snapshot.HasVersionPolicy ? snapshot.CheckRetainedContextPolicy : null;
            var retained = LocatePublicationEntity(captured, request.Parts, token);
            if (retained.ValueKind != JsonValueKind.Object)
            {
                throw new FederationException(FederationErrorCode.NotFound, "The selected entity has no retained Publication metadata.");
            }
            var versionCollection = request.Operation == FederationOperation.Collection && request.Parts.Length == 5;
            var exactVersion = request.Parts.Length == 6;
            var resource = request.Parts.Length switch
            {
                4 when request.Operation == FederationOperation.Entity => retained,
                5 or 6 => LocatePublicationEntity(captured, request.Parts[..4], token),
                _ => default
            };
            if (resource.ValueKind == JsonValueKind.Object && resource.TryGetProperty("versions", out _) &&
                !PublicationJson.HasValidExportDefaultVersion(resource))
            {
                throw FederationJson.Invalid("A retained Publication default Version does not exist in its Resource.");
            }
            var capturedDefault = versionCollection || exactVersion ? CapturedDefaultVersion(resource) : null;
            var documentField = request.Parts.Length >= 3 ? PublicationDocumentField(request.Parts) : null;
            if (request.Operation == FederationOperation.Collection)
            {
                var parent = versionCollection ? resource : LocatePublicationEntity(captured, request.Parts[..^1], token);
                var collectionName = request.Parts[^1];
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var associatedUrls = new List<string>();
                foreach (var member in retained.EnumerateObject())
                {
                    CheckRetainedCollectionMember(member, ids, token);
                    var id = member.Name;
                    var memberXid = request.Target + "/" + Uri.EscapeDataString(id);
                    CheckRetainedPublicationIdentity(member.Value, memberXid, [.. request.Parts, id]);
                    if (versionCollection && documentField is not null)
                    {
                        ValidateRetainedDocumentMediaType(member.Value, token);
                        if (HasAssociatedUrl(member.Value, memberXid))
                        {
                            snapshot.CheckRetainedDocumentPolicy(memberXid, token);
                            associatedUrls.Add(memberXid);
                        }
                    }
                }
                if (parent.ValueKind == JsonValueKind.Object &&
                    parent.TryGetProperty(collectionName + "count", out var count) &&
                    (count.ValueKind != JsonValueKind.Number || !count.TryGetUInt64(out var declared) ||
                        declared != (ulong)ids.Count))
                {
                    throw InvalidRetainedCollectionCount();
                }
                var collection = await CollectionAsync(request, token, checkPolicy).ConfigureAwait(false);
                var observedMembers = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var member in collection.Metadata.GetProperty("entities").EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    _budget.ChargeWork(1L + member.Name.Length);
                    observedMembers.Add(member.Name, member.Value);
                }
                var (nested, collectionFields) = PublicationMetadataScope(request.Parts, request.Parts.Length + 1, token);
                foreach (var member in retained.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    _budget.ChargeWork(1L + member.Name.Length);
                    if (!observedMembers.Remove(member.Name, out var value)) { throw MetadataMismatch(); }
                    RejectUnsolicitedPublicationEntities(value, nested, token);
                    CheckPublicationAttributes(member.Value, value, documentField, meta: false,
                        collectionFields, verifyInlineSeparately: false, token);
                    CheckPublicationDefaultMarker(value, member.Name, capturedDefault);
                }
                if (observedMembers.Count != 0) { throw MetadataMismatch(); }
                foreach (var xid in associatedUrls) { snapshot.CheckRetainedDocumentPolicy(xid, token); }
                snapshot.CheckRetainedContextPolicy(token);
                return collection;
            }
            CheckRetainedPublicationIdentity(retained, request.Target, request.Parts);
            if (exactVersion && documentField is not null) { ValidateRetainedDocumentMediaType(retained, token); }
            var associatedUrl = exactVersion && HasAssociatedUrl(retained, request.Target);
            if (associatedUrl) { snapshot.CheckRetainedDocumentPolicy(request.Target, token); }
            var result = await EntityAsync(request, token, checkPolicy).ConfigureAwait(false);
            var meta = request.Parts.Length == 5;
            var observed = result.Metadata.GetProperty("entity");
            var (nestedEntities, ignoredFields) = PublicationMetadataScope(request.Parts, request.Parts.Length, token);
            RejectUnsolicitedPublicationEntities(observed, nestedEntities, token);
            CheckPublicationAttributes(retained, observed,
                request.Parts.Length is 4 or 6 ? documentField : null, meta, ignoredFields,
                verifyInlineSeparately: false, token);
            if (exactVersion) { CheckPublicationDefaultMarker(observed, request.Parts[^1], capturedDefault); }
            if (associatedUrl) { snapshot.CheckRetainedDocumentPolicy(request.Target, token); }
            snapshot.CheckRetainedContextPolicy(token);
            return result;

            bool HasAssociatedUrl(JsonElement version, string xid) =>
                snapshot.HasVersionPolicy && documentField is not null &&
                version.TryGetProperty(documentField + "url", out _) && snapshot.Manifest.FindDocument(xid) is not null;
        }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The retained Publication metadata is not authorized.", innerException: exception);
        }
    }

    private static FederationException InvalidRetainedCollectionCount() =>
        FederationJson.Invalid("A retained Publication collection count disagrees with its members.");

    private void CheckRetainedCollectionMember(JsonProperty member, HashSet<string> ids, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var id = member.Name;
        _budget.ChargeWork(1L + id.Length);
        if (member.Value.ValueKind != JsonValueKind.Object || !FederationSyntax.Id(id) || !ids.Add(id))
        {
            throw FederationJson.Invalid("A retained Publication collection has an invalid member or a colliding ID.");
        }
    }

    private static string? CapturedDefaultVersion(JsonElement resource) =>
        resource.ValueKind == JsonValueKind.Object &&
        resource.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
        meta.TryGetProperty("defaultversionid", out var selection) && selection.ValueKind == JsonValueKind.String
            ? selection.GetString() : null;

    private static void CheckPublicationDefaultMarker(JsonElement entity, string versionId, string? capturedDefault)
    {
        if (capturedDefault is not null && entity.TryGetProperty("isdefault", out var marker) &&
            marker.ValueKind != (versionId == capturedDefault ? JsonValueKind.True : JsonValueKind.False))
        {
            throw MetadataMismatch();
        }
    }

    private (string[] Nested, HashSet<string>? IgnoredFields) PublicationMetadataScope(string[] path, int entityLength,
        CancellationToken token)
    {
        string[] nested = entityLength switch
        {
            0 => [.. Model.Groups.Keys, "model", "modelsource", "capabilities", "capabilitiesoffered"],
            2 => DocumentTreeFormat.Group(Model, path).Resources.Keys.ToArray(),
            4 => ["meta", "versions"],
            _ => []
        };
        if (nested.Length == 0) { return (nested, null); }
        var ignored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in nested)
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork(1L + name.Length);
            ignored.UnionWith([name, name + "url", name + "count"]);
        }
        return (nested, ignored);
    }

    private static void RejectUnsolicitedPublicationEntities(JsonElement observed, string[] nested, CancellationToken token)
    {
        foreach (var name in nested)
        {
            token.ThrowIfCancellationRequested();
            if (observed.TryGetProperty(name, out _))
            {
                throw FederationJson.Invalid("The HTTP metadata contains unsolicited inline entities.");
            }
        }
    }

    private string? PublicationDocumentField(string[] parts) =>
        DocumentTreeFormat.Resource(Model, parts) is { HasDocument: true } resource ? resource.Singular : null;

    private void CheckRetainedPublicationIdentity(JsonElement retained, string xid, string[] parts)
    {
        if (retained.TryGetProperty("xid", out var retainedXid) &&
            (retainedXid.ValueKind != JsonValueKind.String ||
             !FederationSyntax.SameXid(retainedXid.GetString()!, xid)))
        {
            throw FederationJson.Invalid("The retained Publication entity XID does not match its position.");
        }
        foreach (var (member, expected) in ExpectedIds(parts))
        {
            if (retained.TryGetProperty(member, out var value))
            {
                var id = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                _budget.ChargeWork(1L + (id?.Length ?? 0));
                if (id != expected)
                {
                    throw FederationJson.Invalid("The retained Publication entity identifier does not match its position.");
                }
            }
        }
    }

    private void CheckPublicationAttributes(JsonElement retained, JsonElement observed, string? documentField,
        bool meta, HashSet<string>? ignoredFields, bool verifyInlineSeparately, CancellationToken token)
    {
        if (meta && !PublicationJson.HasSameMetaSelectionFields(retained, observed)) { throw MetadataMismatch(); }
        var base64Field = documentField is null ? null : documentField + "base64";
        var urlField = documentField is null ? null : documentField + "url";
        if (urlField is not null)
        {
            var hasRetainedReference = retained.TryGetProperty(urlField, out var retainedReference);
            var hasObservedReference = observed.TryGetProperty(urlField, out var observedReference);
            if (hasRetainedReference != hasObservedReference) { throw MetadataMismatch(); }
            if (hasRetainedReference)
            {
                if (retainedReference.ValueKind != JsonValueKind.String ||
                    retainedReference.GetString() is not { Length: > 0 } reference)
                {
                    throw FederationJson.Invalid("A retained Publication Document URL must be a nonempty URI reference.");
                }
                _ = FederationJson.DocumentUrlReference(reference, _budget, token);
                if (observedReference.ValueKind != JsonValueKind.String ||
                    !string.Equals(reference, observedReference.GetString(), StringComparison.Ordinal))
                {
                    throw MetadataMismatch();
                }
            }
        }
        if (!verifyInlineSeparately && documentField is not null &&
            (observed.TryGetProperty(documentField, out _) || observed.TryGetProperty(base64Field!, out _)))
        {
            throw FederationJson.Invalid("The HTTP metadata response contains an unsolicited inline Document.");
        }
        Action<long> chargeWork = _budget.ChargeWork;
        foreach (var attribute in retained.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (attribute.Name is "self" or "shortself" or "xid" ||
                meta && attribute.Name == "defaultversionurl" ||
                ignoredFields?.Contains(attribute.Name) == true ||
                attribute.Name == documentField || attribute.Name == base64Field || attribute.Name == urlField)
            {
                continue;
            }
            _budget.ChargeWork(1L + attribute.Name.Length);
            if (!observed.TryGetProperty(attribute.Name, out var value) ||
                !PublicationJson.Equal(attribute.Value, value, null, token, chargeWork))
            {
                throw MetadataMismatch();
            }
        }
    }

    private static FederationException MetadataMismatch() => new(FederationErrorCode.InconsistentSnapshot,
        "The HTTP metadata does not preserve the retained Publication members or attributes.")
    { HttpStatusCode = (int)HttpStatusCode.OK };

    private JsonElement CheckPublicationContext(PublicationOpenedSnapshot snapshot, CancellationToken token)
    {
        var captured = FederationJson.Parse(snapshot.ReadRetainedRegistryBytes(token), _budget, token);
        snapshot.CheckRetainedContextPolicy(token);
        if (!string.Equals(_registryId, PublicationHttpContext.RegistryIdentity(captured, _budget, token), StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The HTTP source identifies a different Registry than the Publication.");
        }
        PublicationHttpContext.CheckRegistryRevision(_bootstrapRoot, captured, _budget, token);
        CheckRetainedModel("model", _effectiveModel);
        CheckRetainedModel("modelsource", _modelSource);
        return captured;

        void CheckRetainedModel(string name, JsonElement observed)
        {
            if (!captured.TryGetProperty(name, out var retained)) { return; }
            if (retained.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid($"The retained Publication {name} must be an object.");
            }
            if (observed.ValueKind != JsonValueKind.Undefined)
            {
                FederationJson.CountWork(observed, _budget, token);
            }
            if (!PublicationJson.Equal(retained, observed, null, token, _budget.ChargeWork))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    $"The HTTP source's {name} does not match the retained Publication.");
            }
        }
    }

    private JsonElement LocatePublicationEntity(JsonElement captured, string[] parts, CancellationToken token)
    {
        var entity = captured;
        foreach (var part in parts)
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork(1L + part.Length);
            if (entity.ValueKind != JsonValueKind.Object || !entity.TryGetProperty(part, out var child)) { return default; }
            entity = child;
        }
        return entity;
    }

    private void ValidateRetainedDocumentMediaType(JsonElement entity, CancellationToken token)
    {
        if (entity.ValueKind != JsonValueKind.Object || !entity.TryGetProperty("contenttype", out var retained)) { return; }
        var mediaType = retained.ValueKind == JsonValueKind.String ? retained.GetString() : null;
        _budget.ChargeWork(1L + (mediaType?.Length ?? 0));
        token.ThrowIfCancellationRequested();
        try { _ = PublicationIntegrity.ReadDeclaredMediaType(retained); }
        catch (PublicationException exception) when (exception.Code == "invalid_media_type")
        {
            throw FederationJson.Invalid("The retained Publication Version has an invalid Document media type.");
        }
    }

    private void CheckRetainedDocumentMediaType(JsonElement entity, string? actual, CancellationToken token)
    {
        if (entity.ValueKind != JsonValueKind.Object || !entity.TryGetProperty("contenttype", out var retained)) { return; }
        _budget.ChargeWork(1L + (retained.ValueKind == JsonValueKind.String ? retained.GetString()!.Length : 0) + (actual?.Length ?? 0));
        token.ThrowIfCancellationRequested();
        try { PublicationIntegrity.VerifyMediaType(retained, actual); }
        catch (PublicationException exception) when (exception.Code == "invalid_media_type")
        {
            throw FederationJson.Invalid("The retained Publication Version has an invalid Document media type.");
        }
        catch (PublicationException exception) when (exception.Code == "media_type_mismatch")
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The HTTP Document media type does not match the retained Publication Version.", innerException: exception)
            { HttpStatusCode = (int)HttpStatusCode.OK };
        }
    }

    private async ValueTask<FederationReadResult> ReadExportCoreAsync(PublicationOpenedSnapshot? publication,
        CancellationToken token)
    {
        if (!ApiAvailable("export"))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "The HTTP source did not advertise Core export.");
        }
        var captured = default(JsonElement);
        JsonElement export;
        try
        {
            if (publication is not null) { captured = CheckPublicationContext(publication, token); }
            export = await MetadataAsync("export", "/", null, token,
                publication is { HasVersionPolicy: true } ? publication.CheckRetainedContextPolicy : null)
                .ConfigureAwait(false);
        }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw PublicationExportDenied(exception);
        }
        ValidateExportRoot(export);
        var id = FederationJson.String(export, "registryid");
        if (!FederationSyntax.Id(id))
        {
            throw FederationJson.Invalid("The HTTP export requires a valid Registry ID.");
        }
        if ((_registryId is not null && id != _registryId) ||
            (export.TryGetProperty("model", out var model) && !FederationJson.EqualBounded(model, _effectiveModel, _budget, token)) ||
            (export.TryGetProperty("modelsource", out var source) && _modelSource.ValueKind != JsonValueKind.Undefined &&
                !FederationJson.EqualBounded(source, _modelSource, _budget, token)) ||
            (export.TryGetProperty("capabilities", out var capabilities) &&
                !FederationJson.EqualBounded(capabilities, Capabilities, _budget, token)))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The HTTP export disagrees with the Registry identity, model, or enabled capabilities established at bootstrap.")
            { HttpStatusCode = (int)HttpStatusCode.OK };
        }
        if (publication is null) { return MaterializeExport(); }
        try
        {
            var checkedDocuments = VerifyPublicationExport(captured, export, publication, token);
            var result = MaterializeExport();
            publication.CheckRetainedContextPolicy(token);
            foreach (var xid in checkedDocuments)
            {
                publication.CheckRetainedDocumentPolicy(xid, token);
            }
            return result;
        }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw PublicationExportDenied(exception);
        }
        catch (PublicationException exception) when (exception.Code is "digest_mismatch" or "size_mismatch" or "invalid_inline_document")
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "An HTTP export Document does not match the retained Publication bytes.", innerException: exception);
        }

        FederationReadResult MaterializeExport() => FromJson("/", new JsonObject
        {
            ["kind"] = Kind(0),
            ["entity"] = EnvelopeEntity(export, [], FederationRepresentation.DocumentView, "/entity", token)
        }, token);
    }

    private static FederationException PublicationExportDenied(PublicationException exception) =>
        new(FederationErrorCode.PolicyDenied, "The retained Publication export is not authorized.", innerException: exception);

    private async ValueTask<FederationReadResult> DocumentAsync(
        FederationReadRequest request, CancellationToken token, bool followedAlias = false,
        EntityTagHeaderValue? ifMatch = null, bool requireSelectedDefault = false, RegistryNumber? expectedEpoch = null,
        PublicationByteDescriptor? pinnedDocument = null, JsonElement retainedVersion = default, PublicationOpenedSnapshot? publication = null)
    {
        var resource = DocumentTreeFormat.Resource(Model, request.Parts);
        if (!resource.HasDocument)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "The requested Resource model has no domain Document.");
        }
        var versionXid = request.Target;
        var useDefault = request.Parts.Length == 4;
        var metaPath = WirePath(request.Parts[..4]) + "/meta";
        var metaXid = "/" + metaPath;
        JsonElement meta = default;
        FederationException? missingEvidence = null;
        if (publication is null)
        {
            try
            {
                meta = await MetadataAsync(metaPath, metaXid, null, token).ConfigureAwait(false);
            }
            catch (FederationException exception) when (!useDefault &&
                (exception is { Code: FederationErrorCode.UnsupportedOperation, HttpStatusCode: 400 or 404 or 405 or 501 } ||
                 exception is { Code: FederationErrorCode.Unavailable, HttpStatusCode: 404 }))
            {
                // Preserve more specific Version failures, but never return an unverified supplier.
                missingEvidence = exception;
            }
            if (meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("xref", out var alias))
            {
                if (followedAlias)
                {
                    throw new FederationException(FederationErrorCode.NotFound, "A second alias hop has no retrievable Document.");
                }
                var target = ReadAliasTarget(alias.ValueKind == JsonValueKind.String ? alias.GetString() : null, resource);
                if (ifMatch is not null)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "A conditional Version read cannot transfer an alias-facing validator to its target.");
                }
                if (!useDefault) { target += "/versions/" + Uri.EscapeDataString(request.Parts[^1]); }
                FederationReadResult selectedResult;
                try
                {
                    selectedResult = await DocumentAsync(
                        new FederationReadRequest(FederationOperation.Document, target, representation: request.Representation),
                        token, followedAlias: true).ConfigureAwait(false);
                }
                catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
                {
                    await RecheckAliasAsync().ConfigureAwait(false);
                    throw;
                }
                await RecheckAliasAsync().ConfigureAwait(false);
                return selectedResult;

                async ValueTask RecheckAliasAsync()
                {
                    var aliasAfter = await DependentMetadataAsync(metaPath, metaXid, token).ConfigureAwait(false);
                    if (!FederationJson.EqualBounded(meta, aliasAfter, _budget, token))
                    {
                        throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                            "The local alias changed during its dependent read.");
                    }
                }
            }
            if (useDefault)
            {
                var selected = ReadDefaultVersionId(FederationJson.Required(meta, "defaultversionid"));
                versionXid += "/versions/" + Uri.EscapeDataString(selected);
            }
        }
        try
        {
            var path = WirePath(FederationSyntax.Xid(versionXid));
            Action<CancellationToken>? checkPolicy = publication is { HasVersionPolicy: true } ? readToken =>
            {
                publication.CheckRetainedContextPolicy(readToken);
                publication.CheckRetainedDocumentPolicy(versionXid, readToken);
            }
            : null;
            checkPolicy?.Invoke(token);
            using var response = ifMatch is null
                ? await CompleteReadRouteAsync(await SendAsync(path, versionXid, null, token).ConfigureAwait(false),
                    versionXid, visited: null, allowSeeOther: false, token, checkPolicy).ConfigureAwait(false)
                : await SendAsync(path, versionXid, null, token, ifMatch).ConfigureAwait(false);
            checkPolicy?.Invoke(token);
            if (ifMatch is not null && IsReadRedirect(response.StatusCode, allowSeeOther: true))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "A conditional Document read cannot move its validator to a redirect target.")
                { HttpStatusCode = (int)response.StatusCode };
            }
            var selectedDefault = requireSelectedDefault || useDefault;
            var reportedDefault = response.StatusCode is HttpStatusCode.OK or HttpStatusCode.SeeOther
                ? ValidateDocumentIdentity(response, versionXid, resource.Singular, selectedDefault)
                : null;
            FederationReadResult result;
            if (response.StatusCode == HttpStatusCode.SeeOther)
            {
                var body = await BodyAsync(response, token, checkReadPolicy: checkPolicy).ConfigureAwait(false);
                var locations = response.Headers.NonValidated.TryGetValues("Location", out var values)
                    ? values.Take(2).ToArray() : [];
                if (body.Length != 0 || locations.Length != 1 || locations[0].Length == 0)
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "An external Document redirect requires an empty body and one Location.")
                    { HttpStatusCode = (int)response.StatusCode };
                }
                var location = locations[0];
                bool absolute;
                try
                {
                    absolute = FederationJson.DocumentUrlReference(location, _budget, token);
                }
                catch (FederationException exception)
                {
                    throw new FederationException(exception.Code, exception.Message, exception.Diagnostic, exception)
                    { HttpStatusCode = (int)response.StatusCode };
                }
                var headerUrl = ReadDocumentHeader(response, "xRegistry-" + resource.Singular + "url");
                var documentUrl = ReadDocumentHeader(response, "xRegistry-documenturl");
                if (headerUrl is not null && !StringComparer.Ordinal.Equals(headerUrl, location) ||
                    documentUrl is not null && documentUrl != location)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The Document redirect disagrees with its Core Document URL header.")
                    { HttpStatusCode = (int)response.StatusCode };
                }
                var redirectEpoch = ReadDocumentEpoch(response);
                var version = await DependentMetadataAsync(path + "$details", versionXid, token, checkPolicy).ConfigureAwait(false);
                if (version.TryGetProperty("isdefault", out var detailsDefault))
                {
                    if (detailsDefault.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            "The HTTP Version details isdefault field must be a Boolean.")
                        { HttpStatusCode = (int)HttpStatusCode.OK };
                    }
                    var isDefault = detailsDefault.GetBoolean();
                    if (selectedDefault && !isDefault || reportedDefault is { } reported && reported != isDefault)
                    {
                        throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                            "The HTTP Version details isdefault field contradicts the selected Version state.")
                        { HttpStatusCode = (int)HttpStatusCode.OK };
                    }
                }
                if (redirectEpoch is not null && version.TryGetProperty("epoch", out var detailsEpoch))
                {
                    if (detailsEpoch.ValueKind != JsonValueKind.Number ||
                        RegistryNumber.FromElement(detailsEpoch) is not { IsInteger: true, Significand.Sign: >= 0 } observedEpoch)
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            "The HTTP Version details epoch must be an unsigned integer.")
                        { HttpStatusCode = (int)HttpStatusCode.OK };
                    }
                    if (!redirectEpoch.Equals(observedEpoch))
                    {
                        throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                            "The HTTP Document redirect and its Version details report different epochs.")
                        { HttpStatusCode = (int)response.StatusCode };
                    }
                }
                var uri = FederationJson.String(version, resource.Singular + "url");
                _budget.ChargeWork(1L + location.Length + uri.Length);
                token.ThrowIfCancellationRequested();
                if (!StringComparer.Ordinal.Equals(location, uri))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The Document redirect disagrees with its Version metadata.")
                    { HttpStatusCode = (int)response.StatusCode };
                }
                if (_options.CanReferenceExternalDocument is { } allowReference && !allowReference(uri, response.RequestUri))
                {
                    throw new FederationException(FederationErrorCode.PolicyDenied,
                        "Caller policy denied the external Document reference.")
                    { HttpStatusCode = (int)response.StatusCode };
                }
                token.ThrowIfCancellationRequested();
                var descriptor = new JsonObject { ["kind"] = "external", ["uri"] = uri };
                if (!absolute)
                {
                    descriptor["base"] = response.RequestUri.AbsoluteUri;
                }
                result = FederationReadResult.FromExternalDocument(versionXid, Context,
                    RegistryJson.Parse(descriptor.ToJsonString()).RootElement);
            }
            else if (response.StatusCode != HttpStatusCode.OK)
            {
                throw await FailureAsync(response, token, checkPolicy).ConfigureAwait(false);
            }
            else
            {
                if (publication is not null)
                {
                    publication.CheckRetainedContextPolicy(token);
                    publication.CheckRetainedDocumentPolicy(versionXid, token);
                }
                if (expectedEpoch is not null && ReadDocumentEpoch(response) is { } actualEpoch && !expectedEpoch.Equals(actualEpoch))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The HTTP Document epoch does not match the retained Publication Version.")
                    { HttpStatusCode = (int)response.StatusCode };
                }
                if (ifMatch is not null && !response.ConfirmsStrongEntityTag(ifMatch))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "A conditional Document response did not confirm the requested strong ETag.")
                    { HttpStatusCode = (int)response.StatusCode };
                }
                if (ReadDocumentHeader(response, "xRegistry-" + resource.Singular + "url") is not null)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "A raw HTTP Document response cannot contain both local bytes and an external Document URL.")
                    { HttpStatusCode = (int)response.StatusCode };
                }
                if (ReadDocumentHeader(response, "xRegistry-documenturl") is { } documentUrl)
                {
                    ValidateVersionUrl(response, documentUrl, versionXid, "xRegistry-documenturl",
                        "The HTTP Document locator disagrees with the exact supplying Version.",
                        requireAbsolute: true, allowDetails: false);
                }
                if (response.ContentHeaders.NonValidated.TryGetValues("Content-Location", out var locations))
                {
                    ValidateVersionContentLocation(response, locations, versionXid,
                        "Content-Location disagrees with the exact selected Version.", rawDocument: true);
                }
                var contentType = ReadDocumentContentType(response);
                CheckRetainedDocumentMediaType(retainedVersion, contentType, token);
                var bytes = await BodyAsync(response, token, pinnedDocument, checkPolicy, returnsDocument: true).ConfigureAwait(false);
                result = FederationReadResult.FromDocument(versionXid, Context, FederationDocument.TakeOwnership(
                    bytes, contentType, documentOrigin: response.RequestUri.AbsoluteUri));
            }
            if (publication is null)
            {
                if (missingEvidence is not null)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The HTTP Version read lacks evidence of the supplying Resource.", innerException: missingEvidence);
                }
                var after = await DependentMetadataAsync(metaPath, metaXid, token).ConfigureAwait(false);
                if (!FederationJson.EqualBounded(meta, after, _budget, token))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The Resource Meta changed while reading its selected Version Document.");
                }
            }
            return result;
        }
        catch (FederationException exception) when (useDefault &&
            exception.Code == FederationErrorCode.NotFound)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "A dependent read could not complete the previously selected default-Version capture.", exception.Diagnostic, exception)
            {
                HttpStatusCode = exception.HttpStatusCode,
                HttpProblemDetails = exception.HttpProblemDetails,
                HttpTransactionId = exception.HttpTransactionId,
                HasInvalidHttpTransactionId = exception.HasInvalidHttpTransactionId
            };
        }
    }

    private string? ReadDocumentContentType(XRegistryHttpResponse response)
    {
        if (!response.ContentHeaders.NonValidated.TryGetValues("Content-Type", out var fields)) { return null; }
        if (fields.Count == 1)
        {
            var value = fields.First();
            _budget.ChargeWork(1L + value.Length);
            if (FederationJson.TryParseConcreteMediaType(value, out _)) { return value; }
        }
        throw new FederationException(FederationErrorCode.InvalidPackage,
            "The HTTP Document Content-Type must contain one concrete media type with distinct, valued parameters.")
        { HttpStatusCode = (int)response.StatusCode };
    }

    private bool? ValidateDocumentIdentity(XRegistryHttpResponse response, string versionXid, string resourceName, bool selectedDefault)
    {
        var parts = FederationSyntax.Xid(versionXid);
        Check("xRegistry-xid", value => FederationSyntax.Xid(value).SequenceEqual(parts, StringComparer.Ordinal));
        Check("xRegistry-versionid", value => value == parts[5]);
        Check("xRegistry-" + resourceName + "id", value => value == parts[3]);
        ValidateDocumentDisposition(response, parts[3]);
        if (ReadDocumentHeader(response, "xRegistry-self") is { } self)
        {
            ValidateVersionUrl(response, self, versionXid, "xRegistry-self",
                "The HTTP Document xRegistry-self disagrees with the exact selected Version.",
                requireAbsolute: true, allowDetails: false);
        }
        if (ReadDocumentHeader(response, "xRegistry-detailsurl") is { } details)
        {
            if (!details.EndsWith("$details", StringComparison.Ordinal))
            {
                throw InvalidVersionUrl(response, "xRegistry-detailsurl must select the Details View.");
            }
            ValidateVersionUrl(response, details, versionXid, "xRegistry-detailsurl",
                "The HTTP Document xRegistry-detailsurl disagrees with the exact selected Version.",
                requireAbsolute: true, allowDetails: true);
        }
        var marker = ReadDocumentHeader(response, "xRegistry-isdefault");
        if (marker is not null and not ("true" or "false"))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The HTTP Document isdefault header must be true or false.")
            { HttpStatusCode = (int)response.StatusCode };
        }
        if (selectedDefault && marker == "false")
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The HTTP Document isdefault header contradicts the selected default Version.")
            { HttpStatusCode = (int)response.StatusCode };
        }
        return marker is null ? null : marker == "true";

        void Check(string header, Func<string, bool> matches)
        {
            var decoded = ReadDocumentHeader(response, header);
            if (decoded is null) { return; }
            bool matchesIdentity;
            try
            {
                matchesIdentity = matches(decoded);
            }
            catch (FederationException exception) when (exception.HttpStatusCode is null)
            {
                throw new FederationException(exception.Code, exception.Message, exception.Diagnostic, exception)
                { HttpStatusCode = (int)response.StatusCode };
            }
            if (!matchesIdentity)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    $"The HTTP Document identity header {header} disagrees with the selected Version.")
                { HttpStatusCode = (int)response.StatusCode };
            }
        }
    }

    private void ValidateDocumentDisposition(XRegistryHttpResponse response, string resourceId)
    {
        if (!response.ContentHeaders.NonValidated.TryGetValues("Content-Disposition", out var fields)) { return; }
        if (fields.Count == 1)
        {
            var value = fields.First();
            _budget.ChargeWork(1L + value.Length);
            if (ContentDispositionHeaderValue.TryParse(value, out var disposition))
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var filename = disposition.Parameters.FirstOrDefault(parameter =>
                    parameter.Name.Equals("filename", StringComparison.OrdinalIgnoreCase))?.Value;
                if (disposition.Parameters.All(parameter => names.Add(parameter.Name)) && filename is not null)
                {
                    filename = FederationJson.Unquote(filename);
                    if (FederationSyntax.Id(filename))
                    {
                        if (filename == resourceId) { return; }
                        throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                            "The HTTP Document Content-Disposition filename disagrees with the selected Resource ID.")
                        { HttpStatusCode = (int)response.StatusCode };
                    }
                }
            }
        }
        throw new FederationException(FederationErrorCode.InvalidPackage,
            "The HTTP Document Content-Disposition must contain one valid Core Resource ID as its filename.")
        { HttpStatusCode = (int)response.StatusCode };
    }

    private string? ReadDocumentHeader(XRegistryHttpResponse response, string header)
    {
        if (!response.Headers.TryGetValues(header, out var fields)) { return null; }
        var values = fields.Take(2).ToArray();
        try
        {
            var decoded = values.Length == 1 ? RegistryHeaderEncoding.Decode(values[0]) :
                throw new FormatException("The Document header is repeated.");
            _budget.ChargeWork(1L + decoded.Length);
            return decoded;
        }
        catch (FormatException exception)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                $"The HTTP Document header {header} is malformed.", innerException: exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
        catch (FederationException exception) when (exception.HttpStatusCode is null)
        {
            throw new FederationException(exception.Code, exception.Message, exception.Diagnostic, exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
    }

    private RegistryNumber? ReadDocumentEpoch(XRegistryHttpResponse response)
    {
        var value = ReadDocumentHeader(response, "xRegistry-epoch");
        if (value is null) { return null; }
        if (value.Length != 0 && value.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0)
        {
            try
            {
                var digits = value.TrimStart('0');
                return RegistryNumber.Parse(digits.Length == 0 ? "0" : digits);
            }
            catch (RegistryException exception)
            {
                throw new FederationException(FederationJson.FromCore(exception).Code,
                    "The HTTP Document epoch exceeds the numeric bounds.", innerException: exception)
                { HttpStatusCode = (int)response.StatusCode };
            }
        }
        throw new FederationException(FederationErrorCode.InvalidPackage,
            "The HTTP Document epoch must be an unsigned integer.")
        { HttpStatusCode = (int)response.StatusCode };
    }

    private string ReadAliasTarget(string? target, RegistryResourceDefinition resource) =>
        DocumentViewNavigation.RequireLocalAliasTarget(Model, resource, target);

    private async ValueTask<JsonElement> DependentMetadataAsync(string path, string xid, CancellationToken token,
        Action<CancellationToken>? checkReadPolicy = null)
    {
        try
        {
            return await MetadataAsync(path, xid, null, token, checkReadPolicy).ConfigureAwait(false);
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "A dependent HTTP metadata read could not complete the capture.", exception.Diagnostic, exception)
            {
                HttpStatusCode = exception.HttpStatusCode,
                HttpProblemDetails = exception.HttpProblemDetails,
                HttpTransactionId = exception.HttpTransactionId,
                HasInvalidHttpTransactionId = exception.HasInvalidHttpTransactionId
            };
        }
    }

    private async ValueTask<JsonElement> MetadataAsync(string path, string? xid,
        IReadOnlyList<KeyValuePair<string, string?>>? query, CancellationToken token,
        Action<CancellationToken>? checkReadPolicy = null)
    {
        checkReadPolicy?.Invoke(token);
        using var response = await CompleteReadRouteAsync(await SendAsync(path, xid, query, token).ConfigureAwait(false),
            xid, visited: null, allowSeeOther: true, token, checkReadPolicy).ConfigureAwait(false);
        checkReadPolicy?.Invoke(token);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw await FailureAsync(response, token, checkReadPolicy, sourceLookup: path.Length == 0 || Model is null)
                .ConfigureAwait(false);
        }
        var json = await ReadMetadataBodyAsync(response, token, checkReadPolicy).ConfigureAwait(false);
        if (xid is not null)
        {
            ValidateIdentity(json, xid);
            if (query is null && !path.EndsWith("$doc", StringComparison.Ordinal))
            {
                var parts = FederationSyntax.Xid(xid);
                ValidateApiSelf(json, parts);
                if (parts.Length == 4) { ValidateDefaultContentLocation(response, json, xid); }
            }
        }
        return json;
    }

    private void ValidateApiSelf(JsonElement metadata, string[] parts)
    {
        if (parts.Length is not (4 or 6)) { return; }
        var resource = DocumentTreeFormat.Resource(Model, parts);
        var hasLocator = metadata.TryGetProperty("documenturl", out var documentUrl);
        if (hasLocator && (!resource.HasDocument || documentUrl.ValueKind != JsonValueKind.String))
        {
            throw FederationJson.Invalid("A documenturl must be a URI on a document-bearing Resource or Version.");
        }
        if (!metadata.TryGetProperty("self", out var self) ||
            self.ValueKind != JsonValueKind.String || self.GetString() is not { } link)
        {
            throw FederationJson.Invalid("API-view Resource and Version self values must be absolute HTTP URLs.");
        }
        _budget.ChargeWork(1L + link.Length);
        if (DocumentUriReference.HasAuthoredUserInfo(link))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "API-view self URLs must not include user information.");
        }
        if (!UriSyntax.IsReference(link, out var absolute) || !absolute ||
            !Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
        {
            throw FederationJson.Invalid("API-view Resource and Version self values must be absolute HTTP URLs.");
        }
        var path = uri.AbsolutePath;
        var details = path.EndsWith("$details", StringComparison.Ordinal);
        if (details != resource.HasDocument)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The API-view self URL uses the wrong $details form for its Resource model.");
        }
        if (details) { path = path[..^8]; }
        var start = path.Length;
        foreach (var _ in parts)
        {
            start = start == 0 ? -1 : path.LastIndexOf('/', start - 1);
            if (start < 0) { break; }
        }
        if (start < 0 || !FederationSyntax.Xid(path[start..]).SequenceEqual(parts, StringComparer.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The API-view self URL does not identify the selected entity.");
        }
        if (resource.HasDocument && (parts.Length == 6 || metadata.TryGetProperty("versionid", out _)))
        {
            if (!hasLocator) { throw FederationJson.Invalid("A document-bearing Version must include documenturl in API view."); }
            var expected = metadata.TryGetProperty(resource.Singular + "url", out _)
                ? FederationJson.String(metadata, resource.Singular + "url") : link[..^8];
            if (documentUrl.GetString() != expected)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The documenturl disagrees with the selected entity's document locator.");
            }
        }
    }

    private void ValidateDefaultContentLocation(XRegistryHttpResponse response, JsonElement metadata, string xid)
    {
        if (!response.ContentHeaders.NonValidated.TryGetValues("Content-Location", out var fields)) { return; }
        if (!metadata.TryGetProperty("versionid", out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } id || !FederationSyntax.Id(id))
        {
            throw InvalidVersionUrl(response, "A default Resource response requires a valid Version ID to verify Content-Location.");
        }
        ValidateVersionContentLocation(response, fields, xid + "/versions/" + Uri.EscapeDataString(id),
            "Content-Location disagrees with the projected default Version.");
    }

    private void ValidateVersionContentLocation(XRegistryHttpResponse response, HeaderStringValues fields,
        string expected, string mismatch, bool rawDocument = false)
    {
        if (fields.Count != 1 || fields.First() is not { Length: > 0 } reference)
        {
            throw InvalidVersionUrl(response, "A Version Content-Location must contain one nonempty URI reference.");
        }
        ValidateVersionUrl(response, reference, expected, "Content-Location", mismatch,
            requireAbsolute: false, allowDetails: !rawDocument);
    }

    private void ValidateVersionUrl(XRegistryHttpResponse response, string reference, string expected, string header,
        string mismatch, bool requireAbsolute, bool allowDetails)
    {
        _budget.ChargeWork(1L + reference.Length);
        if (!UriSyntax.IsReference(reference, out var absolute) || requireAbsolute && !absolute ||
            DocumentUriReference.HasAuthoredUserInfo(reference) ||
            !Uri.TryCreate(response.RequestUri, reference, out var location) ||
            DocumentUriReference.ReinterpretsIpv4Host(reference, location) ||
            location.GetLeftPart(UriPartial.Authority) != _client.Root.GetLeftPart(UriPartial.Authority) ||
            location.Query.Length != 0 || location.Fragment.Length != 0 ||
            !location.AbsolutePath.StartsWith(_client.Root.AbsolutePath, StringComparison.Ordinal))
        {
            throw InvalidVersionUrl(response, $"{header} must identify a Version within the selected Registry.");
        }
        var withinRoot = "/" + location.AbsolutePath[_client.Root.AbsolutePath.Length..];
        if (withinRoot.EndsWith("$details", StringComparison.Ordinal))
        {
            if (!allowDetails)
            {
                throw InvalidVersionUrl(response, $"{header} cannot identify a $details representation.");
            }
            withinRoot = withinRoot[..^8];
        }
        try
        {
            if (FederationSyntax.SameXid(withinRoot, expected)) { return; }
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.InvalidPackage)
        {
            throw InvalidVersionUrl(response, $"{header} must identify a typed Version XID.", exception);
        }
        throw new FederationException(FederationErrorCode.InconsistentSnapshot, mismatch)
        { HttpStatusCode = (int)response.StatusCode };
    }

    private static FederationException InvalidVersionUrl(XRegistryHttpResponse response, string message, Exception? cause = null) =>
        new(FederationErrorCode.InvalidPackage, message, innerException: cause)
        { HttpStatusCode = (int)response.StatusCode };

    private async ValueTask<XRegistryHttpResponse> CompleteReadRouteAsync(XRegistryHttpResponse response,
        string? xid, HashSet<string>? visited, bool allowSeeOther, CancellationToken token,
        Action<CancellationToken>? checkReadPolicy = null)
    {
        if (!_options.FollowSameRegistryRedirects || !IsReadRedirect(response.StatusCode, allowSeeOther))
        {
            return response;
        }
        try
        {
            visited ??= new(StringComparer.Ordinal) { response.RequestUri.AbsoluteUri };
            var hops = 0;
            while (IsReadRedirect(response.StatusCode, allowSeeOther))
            {
                checkReadPolicy?.Invoke(token);
                var redirect = response;
                response = await FollowReadRedirectAsync(redirect, visited, ++hops,
                    allowSeeOther ? null : xid, token)
                    .ConfigureAwait(false);
                redirect.Dispose();
                Observe(response, xid, token);
            }
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool IsReadRedirect(HttpStatusCode status, bool allowSeeOther) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
            HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect ||
        (allowSeeOther && status == HttpStatusCode.SeeOther);

    private async ValueTask<XRegistryHttpResponse> FollowReadRedirectAsync(XRegistryHttpResponse redirect,
        HashSet<string> visited, int hops, string? documentVersion, CancellationToken token)
    {
        var locations = redirect.Headers.NonValidated.TryGetValues("Location", out var fields) ? fields.Take(2).ToArray() : [];
        if (locations.Length != 1 || locations[0].Length == 0)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage, "An HTTP read redirect requires one Location.")
            { HttpStatusCode = (int)redirect.StatusCode };
        }
        try
        {
            var next = await _client.GetLinkAsync(redirect.RequestUri, locations[0], ValidateTarget, token).ConfigureAwait(false);
            return next.Response;
        }
        catch (InvalidDataException exception)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The HTTP redirect target failed locator validation.", innerException: exception)
            { HttpStatusCode = (int)redirect.StatusCode };
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The HTTP redirect request expired before the target responded.", innerException: exception);
        }

        void ValidateTarget(Uri target)
        {
            token.ThrowIfCancellationRequested();
            if (hops > _budget.Limits.MaxHops || !visited.Add(target.AbsoluteUri))
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "HTTP redirect traversal exceeded its limit or repeated a target.")
                { HttpStatusCode = (int)redirect.StatusCode };
            }
            RequireRegistryLinkPolicy(redirect.RequestUri, target, (int)redirect.StatusCode, token);
            if (documentVersion is not null && _options.IsDocumentSource?.Invoke(documentVersion, target) != true)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The redirect does not establish the exact supplying Version.")
                { HttpStatusCode = (int)redirect.StatusCode };
            }
            _budget.ChargeRequest();
            _budget.ChargeObject();
        }
    }

    private void RequireRegistryLinkPolicy(Uri responseUri, Uri target, int? status, CancellationToken token)
    {
        if (_options.CanFollowRegistryLink is { } allowLink && !allowLink(responseUri, target))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, "Caller policy denied the HTTP Registry link.")
            { HttpStatusCode = status };
        }
        token.ThrowIfCancellationRequested();
    }

    private async ValueTask<JsonElement> ReadMetadataBodyAsync(XRegistryHttpResponse response, CancellationToken token,
        Action<CancellationToken>? checkReadPolicy = null, bool collectionPage = false)
    {
        token.ThrowIfCancellationRequested();
        _ = ReadMetadataMediaType(response);
        var bytes = await BodyAsync(response, token, checkReadPolicy: checkReadPolicy, collectionPage: collectionPage)
            .ConfigureAwait(false);
        try
        {
            return FederationJson.Parse(bytes, _budget, token);
        }
        catch (FederationException exception)
        {
            throw new FederationException(exception.Code, exception.Message, exception.Diagnostic, exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
    }

    private static string? ReadMetadataMediaType(XRegistryHttpResponse response)
    {
        if (response.TryReadContentMediaType(out var mediaType)) { return mediaType; }
        throw new FederationException(FederationErrorCode.InvalidPackage,
            "HTTP Registry metadata cannot have a malformed or repeated Content-Type.")
        { HttpStatusCode = (int)response.StatusCode };
    }

    private async ValueTask<XRegistryHttpResponse> SendAsync(string path, string? xid,
        IReadOnlyList<KeyValuePair<string, string?>>? query, CancellationToken token, EntityTagHeaderValue? ifMatch = null)
    {
        _budget.ChargeRequest();
        _budget.ChargeObject();
        XRegistryHttpResponse response;
        try
        {
            response = ifMatch is null
                ? await _client.SendAsync(HttpMethod.Get, path, query: query, cancellationToken: token).ConfigureAwait(false)
                : await _client.GetIfMatchAsync(path, ifMatch.Tag, query, cancellationToken: token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The HTTP request expired before the selected source returned a response.", innerException: exception);
        }
        try
        {
            Observe(response, xid, token);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private void Observe(XRegistryHttpResponse response, string? xid, CancellationToken token)
    {
        var uri = response.RequestUri;
        var (transaction, invalidTransaction) = ReadResponseTransactionId(response);
        _observations.Add(new HttpFederationObservation
        {
            RequestUri = uri,
            StatusCode = (int)response.StatusCode,
            TransactionId = transaction,
            HasInvalidTransactionId = invalidTransaction,
            RetrievedAt = _options.TimeProvider.GetUtcNow(),
            ETag = response.Headers.ETag?.ToString(),
            LastModified = response.ContentHeaders.LastModified,
            ExpiresAt = response.ReadExpiresAt(),
            CacheControl = response.Headers.CacheControl?.ToString(),
            Vary = string.Join(", ", response.Headers.Vary),
            ContentEncoding = string.Join(", ", response.ContentHeaders.ContentEncoding),
            SelectedXid = xid
        });
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return;
        }
        string? assertedRoot = null;
        Uri? servingRoot = null;
        foreach (var link in ReadLinks(response))
        {
            // An overridden link context is not used to identify this response's Registry.
            if (!link.HasRelation("xregistry-root") || link.Parameters.ContainsKey("anchor"))
            {
                continue;
            }
            if (!UriSyntax.IsReference(link.Reference, out var absolute) ||
                !Uri.TryCreate(uri, link.Reference, out var root) || root.Scheme is not ("https" or "http") ||
                root.Query.Length != 0 || root.Fragment.Length != 0)
            {
                throw FederationJson.Invalid("The response has a malformed Registry root assertion.");
            }
            var resolved = absolute ? link.Reference : DocumentUriReference.ResolveSpelling(uri, link.Reference, root);
            if (assertedRoot is not null && assertedRoot != resolved)
            {
                throw FederationJson.Invalid("The response asserts multiple distinct Registry roots.");
            }
            assertedRoot = resolved;
            servingRoot = root;
            if (DocumentUriReference.HasAuthoredUserInfo(link.Reference) ||
                DocumentUriReference.ReinterpretsIpv4Host(link.Reference, root) || root.UserInfo.Length != 0 ||
                root.GetLeftPart(UriPartial.Authority) != _client.Root.GetLeftPart(UriPartial.Authority))
            {
                throw new FederationException(FederationErrorCode.PolicyDenied, "The serving Registry link crosses the selected trust boundary.")
                { HttpStatusCode = (int)response.StatusCode };
            }
        }
        var bootstrap = xid == "/" && _bootstrapRoot.ValueKind == JsonValueKind.Undefined && response.StatusCode == HttpStatusCode.OK;
        if (servingRoot is not null)
        {
            RequireRegistryLinkPolicy(uri, servingRoot, (int)response.StatusCode, token);
            // The descendant base appends a slash; it is not evidence of an equivalent Registry view.
            if (assertedRoot != (bootstrap ? uri : _client.ReadRoot).OriginalString)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation, "A relocated Registry root requires a new explicit source selection.");
            }
        }
        if (bootstrap)
        {
            _effectiveRoot = uri;
        }
    }

    private static IReadOnlyList<RegistryHttpLink> ReadLinks(XRegistryHttpResponse response)
    {
        if (!response.Headers.TryGetValues("Link", out var fields))
        {
            return [];
        }
        try
        {
            return RegistryHttpLink.Parse(fields);
        }
        catch (InvalidDataException exception)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The HTTP response has invalid Link metadata.", innerException: exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
    }

    private async ValueTask<byte[]> BodyAsync(XRegistryHttpResponse response, CancellationToken token,
        PublicationByteDescriptor? pinnedDocument = null, Action<CancellationToken>? checkReadPolicy = null,
        bool returnsDocument = false, bool collectionPage = false)
    {
        if ((int)response.StatusCode is >= 200 and < 300 && response.ContentHeaders.NonValidated.Contains("Content-Range"))
        {
            token.ThrowIfCancellationRequested();
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "A complete HTTP response cannot carry Content-Range.")
            { HttpStatusCode = (int)response.StatusCode };
        }
        using var destination = new BudgetedContent(_budget, pinnedDocument, returnsDocument);
        try
        {
            if (returnsDocument && !response.ContentHeaders.NonValidated.Contains("Content-Encoding") &&
                response.ContentHeaders.ContentLength is { } length)
            {
                if (pinnedDocument is { } pinned && length != pinned.Size)
                {
                    throw new PublicationException("size_mismatch", "",
                        "The HTTP Document Content-Length does not match the retained descriptor size.");
                }
                _budget.CheckObjectBytes(length);
                _budget.CheckResultBytes(length);
                _budget.CheckRemainingBytes(length);
            }
            await response.CopyDocumentToAsync(destination, checkReadPolicy, token).ConfigureAwait(false);
        }
        catch (NotSupportedException exception)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The HTTP response uses a content coding this reader cannot decode.", innerException: exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
        catch (InvalidDataException exception)
        {
            throw new FederationException(FederationErrorCode.IntegrityError, "The HTTP body is invalid or exceeds its transport body limit.",
                innerException: exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.LimitExceeded && exception.HttpStatusCode is null)
        {
            throw new FederationException(exception.Code, exception.Message, exception.Diagnostic, exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException)
        {
            token.ThrowIfCancellationRequested();
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The selected HTTP response ended before its body could be captured.", innerException: exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
        {
            throw new FederationException(collectionPage ? FederationErrorCode.Unavailable : FederationErrorCode.InconsistentSnapshot,
                "The HTTP request expired before the selected response body could be captured.", innerException: exception)
            { HttpStatusCode = (int)response.StatusCode };
        }
        token.ThrowIfCancellationRequested();
        var bytes = destination.Complete();
        if (_captureBodies is not null && response.StatusCode is HttpStatusCode.OK or HttpStatusCode.SeeOther)
        {
            _budget.ChargeWork(bytes.Length);
            var uri = response.RequestUri.OriginalString;
            var etag = response.Headers.ETag?.ToString();
            var type = response.ContentHeaders.ContentType?.ToString();
            var digest = SHA256.HashData(bytes);
            if (!_rechecking)
            {
                _captureBodies.Enqueue((uri, etag, type, digest));
            }
            else if (!_captureBodies.TryDequeue(out var prior) || uri != prior.Uri || etag != prior.ETag ||
                type != prior.Type || !digest.AsSpan().SequenceEqual(prior.Digest))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "A dependent HTTP representation changed during the live capture.")
                { HttpStatusCode = (int)response.StatusCode };
            }
        }
        return bytes;
    }

    private async ValueTask<FederationException> FailureAsync(XRegistryHttpResponse response, CancellationToken token,
        Action<CancellationToken>? checkReadPolicy = null, bool sourceLookup = false)
    {
        var (transaction, invalidTransaction) = ReadResponseTransactionId(response);
        if (response.StatusCode is HttpStatusCode.NotModified or HttpStatusCode.PartialContent)
        {
            token.ThrowIfCancellationRequested();
            return new FederationException(response.StatusCode == HttpStatusCode.NotModified
                    ? FederationErrorCode.Unavailable : FederationErrorCode.InconsistentSnapshot,
                response.StatusCode == HttpStatusCode.NotModified
                    ? "The HTTP source returned Not Modified without a stored representation for this capture."
                    : "The HTTP source returned an unsolicited partial representation for this capture.")
            {
                HttpStatusCode = (int)response.StatusCode,
                HttpTransactionId = transaction,
                HasInvalidHttpTransactionId = invalidTransaction
            };
        }
        FederationErrorCode? statusOutcome = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => FederationErrorCode.PolicyDenied,
            HttpStatusCode.PreconditionFailed => FederationErrorCode.InconsistentSnapshot,
            _ => null
        };
        JsonElement problem = default;
        string? type = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var mediaType = ReadMetadataMediaType(response);
            if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true)
            {
                var body = await BodyAsync(response, token, checkReadPolicy: checkReadPolicy).ConfigureAwait(false);
                if (body.Length != 0)
                {
                    problem = FederationJson.Parse(body, _budget, token);
                    if (problem.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String)
                    {
                        type = kind.GetString();
                    }
                    if (problem.TryGetProperty("txid", out var bodyId))
                    {
                        var supplied = bodyId.ValueKind == JsonValueKind.String ? bodyId.GetString() : null;
                        invalidTransaction |= string.IsNullOrEmpty(supplied) || transaction is not null && transaction != supplied;
                        transaction = invalidTransaction ? null : transaction ?? supplied;
                    }
                }
            }
        }
        catch (FederationException exception) when (statusOutcome == FederationErrorCode.PolicyDenied)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The HTTP source denied the read; its problem details could not be captured.", innerException: exception)
            {
                HttpStatusCode = (int)response.StatusCode,
                HttpTransactionId = transaction,
                HasInvalidHttpTransactionId = invalidTransaction
            };
        }
        catch (FederationException exception)
        {
            var failureCode = response.StatusCode == HttpStatusCode.PreconditionFailed
                ? FederationErrorCode.InconsistentSnapshot
                : exception.HttpStatusCode is null && exception.Code == FederationErrorCode.InvalidPackage
                    ? statusOutcome ?? exception.Code
                    : exception.Code;
            throw new FederationException(failureCode, exception.Message, exception.Diagnostic, exception)
            {
                HttpStatusCode = exception.HttpStatusCode ?? (int)response.StatusCode,
                HttpTransactionId = transaction,
                HasInvalidHttpTransactionId = invalidTransaction
            };
        }
        var code = statusOutcome ?? (response.StatusCode switch
        {
            HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented => FederationErrorCode.UnsupportedOperation,
            HttpStatusCode.BadRequest when type is NotAvailableProblem or CannotDocXrefProblem =>
                FederationErrorCode.UnsupportedOperation,
            HttpStatusCode.NotFound when type == ApiNotFoundProblem => FederationErrorCode.UnsupportedOperation,
            HttpStatusCode.NotFound when type == NotFoundProblem => FederationErrorCode.NotFound,
            HttpStatusCode.NotFound => FederationErrorCode.Unavailable,
            _ when (int)response.StatusCode is >= 300 and < 400 => FederationErrorCode.PolicyDenied,
            _ when type == UnsupportedVersionProblem => FederationErrorCode.UnsupportedVersion,
            _ => FederationErrorCode.Unavailable
        });
        // An arbitrary problem type can itself carry private query parameters or credentials.
        var diagnostic = type switch
        {
            NotAvailableProblem or CannotDocXrefProblem or ApiNotFoundProblem or NotFoundProblem or UnsupportedVersionProblem => type,
            _ => null
        };
        return new FederationException(code, "The selected HTTP source rejected the read.", diagnostic)
        {
            IsSourceLookupFailure = sourceLookup,
            HttpStatusCode = (int)response.StatusCode,
            HttpProblemDetails = problem,
            HttpTransactionId = transaction,
            HasInvalidHttpTransactionId = invalidTransaction
        };
    }

    private static (string? Id, bool Invalid) ReadResponseTransactionId(XRegistryHttpResponse response)
    {
        try { return (response.TransactionId, false); }
        catch (InvalidDataException) { return (null, true); }
    }

    private static FederationException TransportFailure(HttpRequestException exception) =>
        new(FederationErrorCode.Unavailable, "The selected HTTP source could not complete its request.", innerException: exception)
        { HttpStatusCode = (int?)exception.StatusCode };

    private bool ApiAvailable(string name) => Capabilities.TryGetProperty("available", out var available) &&
        available.ValueKind == JsonValueKind.Object && available.EnumerateObject().Any(api =>
            RegistryCaseFolding.CapabilityComparer.Equals(api.Name, name) && api.Value.ValueKind == JsonValueKind.Object);

    private void ValidateAvailableApis(CancellationToken token)
    {
        if (!Capabilities.TryGetProperty("available", out var available)) { return; }
        if (available.ValueKind != JsonValueKind.Object)
        {
            throw FederationJson.Invalid("Enabled HTTP capability available must be an object.");
        }
        var names = new HashSet<string>(RegistryCaseFolding.CapabilityComparer);
        foreach (var api in available.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork(1L + api.Name.Length);
            if (!names.Add(api.Name) || api.Value.ValueKind != JsonValueKind.Object ||
                api.Value.TryGetProperty("mutable", out var mutable) &&
                mutable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw FederationJson.Invalid("Enabled HTTP capability available requires distinct API names and valid API objects.");
            }
        }
    }

    private bool HasEnabledFlag(string name) => Capabilities.TryGetProperty("flags", out var flags) &&
        flags.ValueKind == JsonValueKind.Array && flags.EnumerateArray().Any(flag =>
            flag.ValueKind == JsonValueKind.String && RegistryCaseFolding.CapabilityComparer.Equals(flag.GetString(), name));

    private const string NotAvailableProblem = "https://github.com/xregistry/spec/blob/main/core/spec.md#not_available";
    private const string CannotDocXrefProblem = "https://github.com/xregistry/spec/blob/main/core/spec.md#cannot_doc_xref";
    private const string ApiNotFoundProblem = "https://github.com/xregistry/spec/blob/main/core/http.md#api_not_found";
    private const string NotFoundProblem = "https://github.com/xregistry/spec/blob/main/core/spec.md#not_found";
    private const string UnsupportedVersionProblem = "https://github.com/xregistry/spec/blob/main/core/spec.md#unsupported_specversion";

    private static bool ExplicitlyUnsupportedModelSource(FederationException exception) =>
        exception.Code == FederationErrorCode.UnsupportedOperation &&
        (exception.HttpStatusCode is 404 or 405 or 501 ||
         exception.HttpStatusCode == 400 &&
         exception.Diagnostic == NotAvailableProblem &&
         (!exception.HttpProblemDetails.TryGetProperty("subject", out var subject) ||
          subject.ValueKind == JsonValueKind.String &&
          string.Equals(subject.GetString(), "modelsource", StringComparison.OrdinalIgnoreCase)));

    private async ValueTask<JsonElement> ReadAlternateModelSourceAsync(JsonElement original, CancellationToken token)
    {
        var exportAvailable = ApiAvailable("export");
        if (HasEnabledFlag("inline"))
        {
            JsonElement inline = default;
            try
            {
                inline = await MetadataAsync("", "/", [new("inline", "modelsource")], token).ConfigureAwait(false);
            }
            catch (FederationException exception) when (exportAvailable && ExplicitlyUnsupportedModelSource(exception))
            {
                token.ThrowIfCancellationRequested();
            }
            if (inline.ValueKind != JsonValueKind.Undefined)
            {
                ValidateAlternateRoot(inline);
                if (inline.TryGetProperty("modelsource", out var inlined)) { return inlined; }
            }
        }
        if (exportAvailable)
        {
            var export = await MetadataAsync("export", "/", null, token).ConfigureAwait(false);
            ValidateExportRoot(export);
            ValidateAlternateRoot(export);
            if (export.TryGetProperty("modelsource", out var exported)) { return exported; }
        }
        throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "The alternate HTTP Registry representation did not return Model Source.")
        { HttpStatusCode = (int)HttpStatusCode.OK };

        void ValidateAlternateRoot(JsonElement current)
        {
            if (FederationJson.String(current, "registryid") != FederationJson.String(original, "registryid") ||
                original.TryGetProperty("epoch", out var epoch) &&
                (!current.TryGetProperty("epoch", out var currentEpoch) || !FederationJson.EqualBounded(epoch, currentEpoch, _budget, token)) ||
                current.TryGetProperty("model", out var effective) && !FederationJson.EqualBounded(effective, _effectiveModel, _budget, token))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The HTTP Registry identity, epoch, or effective model changed during alternate Model Source acquisition.")
                { HttpStatusCode = (int)HttpStatusCode.OK };
            }
        }

    }

    private static void ValidateExportRoot(JsonElement export)
    {
        if (!export.TryGetProperty("self", out var self) || self.ValueKind != JsonValueKind.String || !self.ValueEquals("#"))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The HTTP export must identify its Registry root with a document-local self pointer.")
            { HttpStatusCode = (int)HttpStatusCode.OK };
        }
    }

    private void ValidateIdentity(JsonElement entity, string xid)
    {
        if (!FederationSyntax.SameXid(FederationJson.String(entity, "xid"), xid))
        {
            throw FederationJson.Invalid("An HTTP representation has the wrong typed XID.");
        }
        if (xid == "/" && SpecVersion.Length != 0 && FederationJson.String(entity, "specversion") != SpecVersion)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The source Core version changed during the session.");
        }
        if (xid == "/" && Context.RootIdentityChecked && FederationSyntax.RegistryIdentity(entity) != Context.RegistryUri)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The source Registry identity changed during the session.");
        }
        foreach (var (member, expected) in ExpectedIds(FederationSyntax.Xid(xid)))
        {
            if (entity.TryGetProperty(member, out var supplied))
            {
                CheckId(member, supplied.ValueKind == JsonValueKind.String ? supplied.GetString() : null, expected);
            }
        }
    }

    private IEnumerable<(string Member, string Expected)> ExpectedIds(string[] parts)
    {
        if (parts.Length == 2)
        {
            yield return (DocumentTreeFormat.Group(Model, parts).Singular + "id", parts[1]);
        }
        else if (parts.Length >= 4)
        {
            yield return (DocumentTreeFormat.Resource(Model, parts).Singular + "id", parts[3]);
            if (parts.Length == 6) { yield return ("versionid", parts[5]); }
        }
    }

    private void CheckId(string member, string? id, string expected)
    {
        _budget.ChargeWork(1L + (id?.Length ?? 0));
        if (id != expected)
        {
            throw FederationJson.Invalid($"An HTTP representation's {member} must match its source position.");
        }
    }

    private static string WirePath(IEnumerable<string> parts) => string.Join('/', parts.Select(Uri.EscapeDataString));

    private FederationReadResult FromJson(string xid, JsonObject metadata, CancellationToken cancellationToken) =>
        FromJson(xid, writer => metadata.WriteTo(writer), cancellationToken);

    private FederationReadResult FromJson(string xid, Action<Utf8JsonWriter> write, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owned = RegistryJson.Create(write, new RegistryJsonLimits
        {
            MaxBytes = _budget.Limits.MaxResultBytes,
            MaxDepth = _budget.Limits.MaxJsonDepth,
            MaxNodes = (int)Math.Max(1, Math.Min(int.MaxValue, _budget.Limits.MaxWork - _budget.Work)),
        });
        FederationJson.CountWork(owned.RootElement, _budget, cancellationToken);
        return FederationReadResult.FromMetadata(xid, Context, owned.RootElement);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _deadline.Cancel();
            _client.Dispose();
            _deadline.Dispose();
        }
    }

    private sealed class ModelResolver(IRegistryModelResolver resolver, FederationReadBudget budget,
        CancellationToken cancellationToken) : IRegistryModelResolver
    {
        public RegistryJson Resolve(Uri documentUri)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeRequest();
            budget.ChargeObject();
            var document = resolver.Resolve(documentUri) ??
                throw new InvalidOperationException("An explicit model resolver returned no owned model document.");
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = document.EncodedByteCount;
            budget.CheckObjectBytes(bytes);
            budget.ChargeBytes(bytes);
            FederationJson.CountWork(document.RootElement, budget, cancellationToken);
            return document;
        }
    }

    private sealed class BudgetedContent(FederationReadBudget budget, PublicationByteDescriptor? pinnedDocument,
        bool returnsDocument) : Stream
    {
        private readonly MemoryStream _buffer = new();
        private readonly int? _pinnedSize = pinnedDocument is null ? null : (int)pinnedDocument.Size;
        private readonly IncrementalHash? _hash = pinnedDocument is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly int _maximumCapacity = Math.Min(pinnedDocument is null ? budget.Limits.MaxObjectBytes : (int)pinnedDocument.Size,
            returnsDocument ? budget.Limits.MaxResultBytes : budget.Limits.MaxObjectBytes);

        internal byte[] Complete()
        {
            if (pinnedDocument is not null)
            {
                if (_buffer.Length != _pinnedSize)
                {
                    throw new PublicationException("size_mismatch", "",
                        "The HTTP Document ended before reaching its retained descriptor size.");
                }
                budget.ChargeWork();
                PublicationIntegrity.VerifyDigest(_hash!.GetHashAndReset(), pinnedDocument);
            }
            return _buffer.TryGetBuffer(out var segment) && segment is { Offset: 0, Array: { } array } &&
                segment.Count == array.Length ? array : _buffer.ToArray();
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _buffer.Length;
        public override long Position { get => _buffer.Position; set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var length = _buffer.Length + buffer.Length;
            if (_pinnedSize is { } size && length > size)
            {
                throw new PublicationException("size_mismatch", "", "The HTTP Document exceeds its retained descriptor size.");
            }
            budget.CheckObjectBytes(length);
            if (returnsDocument) { budget.CheckResultBytes(length); }
            budget.ChargeBytes(buffer.Length);
            if (_hash is not null)
            {
                budget.ChargeWork(buffer.Length);
                _hash.AppendData(buffer);
            }
            if (length > _buffer.Capacity)
            {
                _buffer.Capacity = (int)Math.Min(_maximumCapacity, Math.Max(length, Math.Max(256, 2L * _buffer.Capacity)));
            }
            _buffer.Write(buffer);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _buffer.Dispose();
                _hash?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
