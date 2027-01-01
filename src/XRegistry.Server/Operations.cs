// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;

namespace XRegistry.Server;

/// <summary>A transport-independent operation corresponding to the core binding's supported verbs.</summary>
public enum RegistryAction
{
    /// <summary>Retrieves a representation.</summary>
    Read,
    /// <summary>Retrieves representation metadata without transmitting its body.</summary>
    Head,
    /// <summary>Discovers the allowed operations.</summary>
    Options,
    /// <summary>Replaces an entity's mutable attributes.</summary>
    Replace,
    /// <summary>Updates only submitted top-level attributes.</summary>
    Patch,
    /// <summary>Upserts collection members or a Resource Version.</summary>
    Post,
    /// <summary>Deletes entities atomically.</summary>
    Delete
}

/// <summary>An authorization decision over one concrete entity or administrative route.</summary>
public enum RegistryAccess
{
    /// <summary>Reads an entity or collection.</summary>
    Read,
    /// <summary>Creates an entity, including implicit parents.</summary>
    Create,
    /// <summary>Updates an existing entity, including lifecycle side effects.</summary>
    Update,
    /// <summary>Deletes an entity, including cascade/retention deletions.</summary>
    Delete,
    /// <summary>Changes model source or the effective model.</summary>
    UpdateModel,
    /// <summary>Changes server capabilities.</summary>
    UpdateCapabilities,
    /// <summary>Reads the internal committed event outbox; authentication is always required.</summary>
    ReadEvents,
    /// <summary>Acknowledges delivered event batches.</summary>
    AcknowledgeEvents
}

/// <summary>An explicit policy, supplied by the host. There is no default production allow policy.</summary>
public interface IRegistryAuthorizationPolicy
{
    /// <summary>Decides access using a trusted per-request principal, never arbitrary request headers.</summary>
    ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
        CancellationToken cancellationToken = default);
}

/// <summary>A bounded core operation. A non-null Document stream represents a present body, even at EOF.</summary>
public sealed record RegistryOperation
{
    /// <summary>Creates an operation; syntax validation belongs to RegistryPath.</summary>
    public RegistryOperation(RegistryAction action, RegistryPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        Action = action;
        Path = path;
    }

    /// <summary>Gets the action.</summary>
    public RegistryAction Action { get; }
    /// <summary>Gets the root-relative route.</summary>
    public RegistryPath Path { get; }
    /// <summary>Gets owned submitted metadata, or null for an absent metadata body.</summary>
    public RegistryJson? Metadata { get; init; }
    /// <summary>
    /// Gets Document-request metadata header fields that the engine decodes inside the mutation snapshot.
    /// </summary>
    /// <remarks>
    /// Absent conditional discriminators resolve from the target Version's retained metadata in that same snapshot.
    /// This input is exclusive with <see cref="Metadata"/> and applies only to Document-form Resource and Version writes.
    /// </remarks>
    public IReadOnlyList<KeyValuePair<string, IReadOnlyList<string?>>>? MetadataHeaders { get; init; }
    /// <summary>Gets the caller-owned input Document, consumed only during execution and never disposed by the engine.</summary>
    public Stream? Document { get; init; }
    /// <summary>Gets the input media type; null is distinct from application/octet-stream.</summary>
    public string? ContentType { get; init; }
    /// <summary>Gets ordered parameters, preserving repetitions and absent versus empty values.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Parameters { get; init; } = [];
    /// <summary>Gets discrete filter expressions grouped as OR branches of AND clauses, without HTTP comma splitting.</summary>
    /// <remarks>Do not combine with textual filter or cursor parameters.</remarks>
    public IReadOnlyList<IReadOnlyList<string>> FilterGroups { get; init; } = [];
    /// <summary>Gets discrete inline paths, without HTTP comma splitting.</summary>
    /// <remarks>Do not combine with textual inline or cursor parameters.</remarks>
    public IReadOnlyList<string> InlinePaths { get; init; } = [];
    /// <summary>Gets an optional model revision pin from DescribeAsync, preventing stale header type decoding.</summary>
    public string? ExpectedModelRevision { get; init; }

    /// <summary>Rejects explicitly requested flags that the enabled capability profile does not support.</summary>
    /// <remarks>Bindings whose contract requires flag support can opt in without changing HTTP's handling of disabled flags.</remarks>
    public bool RequireEnabledFlags { get; init; }

    /// <summary>Starts pagination only when a collection read supplies a limit, without changing cursor continuation.</summary>
    public bool RequireExplicitPageLimit { get; init; }
    /// <summary>Retains a cursor even for a single page when the binding needs a replayable self link.</summary>
    public bool RetainSinglePageCursor { get; init; }
    internal bool CreateResolvedWotDescriptionVersion { get; init; }
    internal string? WotClosureFingerprint { get; init; }
    internal WotPublicationPrecondition? WotPublicationPrecondition { get; init; }
    internal RegistryDeploymentCommit? DeploymentCommit { get; init; }
    internal uint? OpcUaDeleteEpoch { get; init; }
    internal uint? OpcUaWriteEpoch { get; init; }
    internal bool OpcUaLabelUpdate { get; init; }
    internal bool CaptureLocalDocument { get; init; }
    internal RegistryDocumentPin? ExpectedDocument { get; init; }
    internal RegistryNativeCreation? NativeCreation { get; init; }
    internal Func<string, bool>? IsProjectedLabelKey { get; init; }
    internal Func<RegistryJson, RegistryJson>? ApplyNativeChanges { get; init; }
    internal Action<string>? ValidateNativeTimestamp { get; init; }
}

/// <summary>A request-scoped lifetime shared across host authorization, route description, execution and cleanup.</summary>
public interface IRegistryRequestScope : IAsyncDisposable
{
    /// <summary>Gets the trusted caller bound to this request lifetime.</summary>
    ClaimsPrincipal Caller { get; }
}

/// <summary>Per-request caller identity, host scope and response preparation hook.</summary>
public sealed class RegistryOperationContext
{
    /// <summary>Creates a context from the host's authenticated principal or a trusted mapper.</summary>
    public RegistryOperationContext(ClaimsPrincipal caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        Caller = caller;
    }

    /// <summary>Gets the trusted caller. Hosts must not mutate it while the operation is in flight.</summary>
    public ClaimsPrincipal Caller { get; }
    /// <summary>Gets the optional host-owned scope retained through the complete request operation.</summary>
    public IRegistryRequestScope? RequestScope { get; init; }
    /// <summary>Rejects relative external Document references on submission and when preparing a redirect.</summary>
    public bool RequireAbsoluteDocumentRedirect { get; init; }
    /// <summary>Keeps the separate Document in a Document-address response even when doc metadata is requested.</summary>
    /// <remarks>The returned Document is not also inlined into the accompanying metadata.</remarks>
    public bool SeparateDocumentResponse { get; init; }
    internal bool CaptureInlineDocumentDigests { get; init; }
    internal bool Base64InlineNullBytes { get; init; }
    internal bool CaptureNestedDescriptorMetadata { get; init; }
    /// <summary>Gets an optional trusted encoder for unqualified metadata navigation in the response.</summary>
    /// <remarks>Does not change external Document references, creation results, or query-bearing collection links.</remarks>
    public Func<RegistryPath, string>? EncodeReadNavigation { get; init; }

    /// <summary>Encodes local document navigation when the binding uses a separate document route, as MQTT does.</summary>
    public Func<RegistryPath, string>? EncodeDocumentNavigation { get; init; }
    /// <summary>Gets an optional trusted response projection of enabled or offered capabilities for the binding.</summary>
    /// <remarks>The Boolean is true for offered capabilities. This does not change validation or persisted capabilities.</remarks>
    public Func<RegistryJson, bool, RegistryJson>? ProjectReadCapabilities { get; init; }
    internal Func<IRegistrySnapshot, RegistryJson, RegistryJson>? ProjectEnabledCapabilities { get; init; }
    /// <summary>
    /// Gets a hook invoked after full response/lifecycle preparation but before persistence preparation
    /// or publication. Throwing rejects a mutation. HTTP uses it for bounded serialization and headers.
    /// It must not transmit success, mutate persistence, or retain mutable request data.
    /// </summary>
    public Func<RegistryResult, CancellationToken, ValueTask>? PrepareResponseAsync { get; init; }
}

/// <summary>The semantic outcome; HTTP maps these to 200, 201, 204 and 303 respectively.</summary>
public enum RegistryResultKind
{
    /// <summary>The operation completed with a representation.</summary>
    Success,
    /// <summary>A new entity was created.</summary>
    Created,
    /// <summary>The operation completed without a representation.</summary>
    NoContent,
    /// <summary>The Document is externally located; no server-side fetching occurred.</summary>
    SeeOther
}

internal sealed record RegistryDocumentPin(string Incarnation, uint Epoch, bool ReadOnly);

internal sealed record RegistryNativeCreation(bool GetOrCreate, bool CollectionQualified,
    Func<RegistryPath, RegistryId?> AllocateId);

/// <summary>An independently owned, bounded, immutable exact Document.</summary>
public sealed class RegistryDocument
{
    private readonly byte[] _bytes;
    internal RegistryDocument(byte[] bytes) => _bytes = bytes;

    /// <summary>Creates an owned Document from exact content bytes.</summary>
    public RegistryDocument(ReadOnlyMemory<byte> bytes) => _bytes = bytes.ToArray();

    /// <summary>Gets the exact byte count, including zero for a present empty Document.</summary>
    public int Length => _bytes.Length;
    /// <summary>Opens a caller-owned read-only stream; it is independent of persistence snapshot lifetimes.</summary>
    public Stream OpenRead() => new MemoryStream(_bytes, writable: false);
    internal ReadOnlyMemory<byte> Bytes => _bytes;
}

/// <summary>An advisory about a successful operation, not a validation failure or a wire metadata field.</summary>
/// <param name="Code">The machine-readable advisory code.</param>
/// <param name="Path">The affected Registry-relative entity path.</param>
/// <param name="Message">The advisory without Document content or rejected values.</param>
public sealed record RegistryOperationNotice(string Code, string Path, string Message);

/// <summary>Identifies an incremental WoT revision and the SHA-256 digest of its exact stored Document.</summary>
public sealed record WotRevisionReceipt(string VersionXid, string DocumentDigest);

/// <summary>A fully prepared result. A mutation result is returned only after its atomic commit succeeds.</summary>
public sealed class RegistryResult
{
    /// <summary>Gets the exact authored absolute Document redirect URI, when available.</summary>
    public string? AuthoredDocumentRedirect { get; internal init; }

    /// <summary>Creates a fully prepared result for a custom host backend.</summary>
    /// <param name="kind">The semantic operation outcome.</param>
    /// <param name="path">The actual represented Registry path.</param>
    /// <param name="metadata">The owned metadata representation, when present.</param>
    /// <param name="document">The exact owned Document, when present.</param>
    /// <param name="isDocument">Whether metadata is represented in HTTP headers.</param>
    /// <param name="contentType">The Document media type, when declared.</param>
    /// <param name="location">The creation or external Document URL, when applicable.</param>
    /// <param name="contentLocation">The URL supplied in the Content-Location response header, when applicable.</param>
    /// <param name="allowedActions">The supported actions for OPTIONS or method discovery.</param>
    /// <param name="resourceDefinition">The compiled Resource definition for model-aware representation encoding.</param>
    /// <param name="correlationId">The interaction ID shared by committed change events.</param>
    /// <param name="page">The frozen collection pagination metadata, when applicable.</param>
    /// <param name="notices">Operation advisories, copied independently of the caller's collection.</param>
    public RegistryResult(RegistryResultKind kind, RegistryPath path, RegistryJson? metadata = null,
        RegistryDocument? document = null, bool isDocument = false, string? contentType = null, Uri? location = null,
        Uri? contentLocation = null, IReadOnlyList<RegistryAction>? allowedActions = null,
        RegistryResourceDefinition? resourceDefinition = null, string? correlationId = null, RegistryPageInfo? page = null,
        IReadOnlyList<RegistryOperationNotice>? notices = null)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        ArgumentNullException.ThrowIfNull(path);
        Kind = kind;
        Path = path;
        Metadata = metadata;
        Document = document;
        IsDocument = isDocument;
        ContentType = contentType;
        Location = location;
        ContentLocation = contentLocation;
        AllowedActions = allowedActions is null ? [] : Array.AsReadOnly(allowedActions.ToArray());
        ResourceDefinition = resourceDefinition;
        CorrelationId = correlationId;
        Page = page;
        Notices = notices is null ? [] : Array.AsReadOnly(notices.ToArray());
    }

    /// <summary>Gets the semantic outcome.</summary>
    public RegistryResultKind Kind { get; internal set; }
    /// <summary>Gets the actual represented entity/collection path, which can differ for POST to a Resource.</summary>
    public RegistryPath Path { get; }
    /// <summary>Gets owned metadata; in Document mode it supplies the scalar header projection.</summary>
    public RegistryJson? Metadata { get; }
    /// <summary>Gets the scalar management attributes removed from a top-level Bare View entity.</summary>
    public RegistryJson? PrunedMetadata { get; init; }
    /// <summary>Gets owned Document bytes, or null for a metadata representation.</summary>
    public RegistryDocument? Document { get; internal init; }
    /// <summary>Gets the exact Version that supplied the Document bytes or redirect, including through an alias.</summary>
    public RegistryPath? DocumentVersion { get; init; }
    internal RegistryDocumentPin? DocumentPin { get; init; }
    internal IReadOnlyList<InlinedRegistryDocument> InlinedDocuments { get; init; } = [];
    internal IReadOnlyList<NestedDescriptorMetadata> NestedDescriptors { get; init; } = [];
    /// <summary>Gets whether metadata belongs in headers rather than in the response body.</summary>
    public bool IsDocument { get; internal init; }
    /// <summary>Gets the Document media type, if declared.</summary>
    public string? ContentType { get; internal init; }
    /// <summary>Gets the creation or external Document URL, if applicable.</summary>
    public Uri? Location { get; internal set; }
    /// <summary>Gets the URL for the Content-Location response header, if applicable.</summary>
    public Uri? ContentLocation { get; internal set; }
    /// <summary>Gets the supported actions for OPTIONS or method discovery.</summary>
    public IReadOnlyList<RegistryAction> AllowedActions { get; internal init; } = [];
    /// <summary>Gets the actual compiled Resource definition for model-aware representation encoding.</summary>
    public RegistryResourceDefinition? ResourceDefinition { get; internal init; }
    /// <summary>Gets the unique interaction ID, shared by all committed change events.</summary>
    public string? CorrelationId { get; internal set; }
    /// <summary>Gets frozen collection pagination metadata, if this is a paged collection read.</summary>
    public RegistryPageInfo? Page { get; internal init; }
    /// <summary>
    /// Gets immutable operation advisories. Preparation hooks see proposed advisories before commit;
    /// callers must not report them as committed until ExecuteAsync succeeds.
    /// </summary>
    public IReadOnlyList<RegistryOperationNotice> Notices { get; internal set; } = [];
    /// <summary>Gets the incremental TM and TD revisions published or replayed by this operation.</summary>
    /// <remarks>These receipts are provisional during response preparation and confirmed only after commit.</remarks>
    public IReadOnlyList<WotRevisionReceipt> WotRevisions { get; internal set; } = [];
    /// <summary>Incremental line assertions bound to the publishing Registry and exact committed bytes.
    /// The host must authenticate their delivery separately.</summary>
    public IReadOnlyList<Models.WotCompatibilityClaim> WotCompatibilityClaims { get; internal set; } = [];
}

internal readonly record struct InlinedRegistryDocument(string VersionXid, long Length, string? Digest);
internal readonly record struct NestedDescriptorMetadata(RegistryPath Path, string Pointer);

/// <summary>The public engine operation boundary.</summary>
public interface IRegistryEngine
{
    /// <summary>Validates, authorizes, prepares and (for mutations) commits one bounded atomic operation.</summary>
    ValueTask<RegistryResult> ExecuteAsync(RegistryOperation operation, RegistryOperationContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>A route's model-aware input shape and supported actions at one model revision.</summary>
public sealed record RegistryRouteDescription(
    RegistryPath Path, string ModelRevision, RegistryResourceDefinition? ResourceDefinition,
    IReadOnlyList<RegistryAction> AllowedActions);

/// <summary>Retention for one published Descriptor and the local WoT documents it names.</summary>
/// <param name="Until">Exclusive end of the processing and replay period.</param>
/// <param name="PinnedThingModels">Complete direct and transitive publisher pins in this Registry.
/// Supply exact Thing Model Version paths, never Resource defaults or remote locators.</param>
public sealed record RegistryDescriptorRetention(DateTimeOffset Until, IReadOnlyList<RegistryPath> PinnedThingModels);

/// <summary>An authorized, not-yet-published Descriptor Version and its completed portable metadata.</summary>
/// <param name="Version">The exact Version path.</param>
/// <param name="Metadata">Owned prospective Version metadata.</param>
/// <param name="Caller">The trusted writer.</param>
public sealed record RegistryDescriptorPublicationCheck(RegistryPath Version, RegistryJson Metadata, ClaimsPrincipal Caller)
{
    /// <summary>Checks an event Descriptor's optional documentation link before publication.</summary>
    /// <remarks>Use from the publication validator for event Descriptors only. The host must authorize
    /// retrieval and confirm that the document covers this Version and its events. No URL is opened implicitly.</remarks>
    public ValueTask<bool> ValidateEventDocumentationAsync(Func<Uri, CancellationToken, ValueTask<bool>> verify,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verify);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Metadata.RootElement.TryGetProperty("documentation", out var value)) { return ValueTask.FromResult(true); }
        if (value.ValueKind != System.Text.Json.JsonValueKind.String || value.GetString() is not { } text ||
            !UriSyntax.IsReference(text, out var absolute) || !absolute ||
            !Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
            url.Host.Length == 0 || DocumentUriReference.HasAuthoredUserInfo(text) ||
            DocumentUriReference.ReinterpretsIpv4Host(text, url))
        {
            return ValueTask.FromResult(false);
        }
        return verify(url, cancellationToken);
    }
}

/// <summary>Trusted configuration, independent of request Host or forwarding headers.</summary>
public sealed record RegistryEngineOptions
{
    /// <summary>Gets the required externally advertised absolute HTTP(S) Registry root.</summary>
    public required Uri PublicRoot { get; init; }
    /// <summary>Gets the immutable Registry identifier.</summary>
    public required string RegistryId { get; init; }
    /// <summary>Gets the initial effective model; persisted model source takes precedence on restart.</summary>
    public required RegistryModel Model { get; init; }
    /// <summary>Gets initial Registry attributes for a previously empty store.</summary>
    public RegistryJson InitialMetadata { get; init; } = RegistryJson.Parse("{}");
    /// <summary>Gets the only external model resolver, with bounded include work. Null prohibits egress.</summary>
    public RegistryModelCompilationOptions ModelCompilation { get; init; } = new();
    /// <summary>Checks a proposed model against the current model for compatibility with deployed clients.</summary>
    /// <remarks>Compare effective definitions, not source syntax. Use a deterministic local decision.
    /// False rejects the update even for unused types. Approval does not bypass built-in checks.</remarks>
    public Func<RegistryModel, RegistryModel, CancellationToken, bool>? ApproveModelUpdate { get; init; }
    /// <summary>Gets whether unauthenticated reads may be considered by the authorization policy.</summary>
    public bool AllowAnonymousReads { get; init; }
    /// <summary>Gets whether authenticated, authorized clients may edit capabilities. Defaults to false and cannot be enabled by capability data.</summary>
    public bool AllowCapabilityUpdates { get; init; }
    /// <summary>Identifies known extension features that the host does not support or has disabled.</summary>
    /// <remarks>Receives the entity path and an entity-relative JSON Pointer to a model-admitted
    /// extension. Return false for unknown extensions. Use a stable, side-effect-free local decision
    /// across restarts. This checks completed values, including defaults, not opaque payload contents.</remarks>
    public Func<RegistryPath, string, bool>? IsExtensionDisabled { get; init; }
    /// <summary>Identifies Endpoint Groups that must satisfy the Media Endpoint contract, including HTTP.</summary>
    /// <remarks>Use a stable, local decision by Group path across restarts. Media-only protocols always
    /// receive these checks. An unselected HTTP Endpoint retains its messaging semantics.</remarks>
    public Func<RegistryPath, bool>? IsMediaEndpoint { get; init; }
    /// <summary>Checks completed catalog description Versions and Media Endpoint Groups against the publisher's local policy.</summary>
    /// <remarks>Supply a deterministic, side-effect-free decision for administrator identities, relationship
    /// targets and public values, including opaque extensions. Completion can run repeatedly in one transaction.
    /// False rejects the transaction before publication. Null performs only the built-in domain checks.</remarks>
    public Func<RegistryPath, JsonElement, CancellationToken, bool>? ApprovePublicMetadata { get; init; }
    /// <summary>Checks each authored Endpoint authorization alternative against trusted provider configuration.</summary>
    /// <remarks>Supply a deterministic local policy. Check provider-specific fields and template contracts,
    /// not runtime credentials. False rejects the entire write; null leaves provider checks to consumers.</remarks>
    public Func<RegistryPath, JsonElement, CancellationToken, bool>? ApproveEndpointAuthorization { get; init; }
    /// <summary>Checks embedded API descriptions before publication, independently of format validation.</summary>
    /// <remarks>Use a bounded local policy for the declared language, including examples and extensions.
    /// Reject embedded credentials or unreviewed content. External URLs use DocumentReferencePolicy instead.
    /// The callback can run for retained Versions as well as new ones. False rejects the transaction.</remarks>
    public Func<RegistryPath, RegistryVersionCandidate, CancellationToken, bool>? ApproveApiDocument { get; init; }
    /// <summary>Treats committed Descriptor Versions as published for use and retains their identities and entries after deletion.</summary>
    /// <remarks>Enable before exposing a Descriptor Registry to catalog readers and keep enabled across restarts.</remarks>
    public bool ProtectPublishedDescriptors { get; init; }
    /// <summary>Checks required Descriptor dependencies before publishing or restoring a protected local Version.</summary>
    /// <remarks>Requires <see cref="ProtectPublishedDescriptors"/>. The host owns dependency selection,
    /// retrieval authorization, and validation; a false result prevents publication. No network access is implicit.</remarks>
    public Func<RegistryDescriptorPublicationCheck, CancellationToken, ValueTask<bool>>? DescriptorPublicationValidator { get; init; }
    /// <summary>Selects protected Descriptor publications for time-limited retention. Null skips enrollment.</summary>
    /// <remarks>Requires protected publication history. The scope is locally stored WoT Versions at
    /// this Registry's public root. The trusted publisher supplies its full dependency pin inventory.
    /// This callback does not grant read access or cause external retrieval.</remarks>
    public Func<RegistryDescriptorPublicationCheck, CancellationToken, ValueTask<RegistryDescriptorRetention?>>? DescriptorRetention { get; init; }
    /// <summary>Identifies a trusted observation of the exact incoming Thing Description bytes, or returns null.</summary>
    /// <remarks>The host must establish the final URL, exclude credentials including signed query parameters,
    /// and match the bytes to the observation. No URL is fetched by the engine.</remarks>
    public Func<RegistryPath, RegistryDocument, CancellationToken, ValueTask<WotDiscoveryObservation?>>? ObserveWotDescription { get; init; }
    /// <summary>Controls visibility of trusted TD observations after ordinary read authorization. Defaults to no disclosure.</summary>
    public Func<ClaimsPrincipal, WotDiscoveryVisibility>? WotDiscoveryAccess { get; init; }
    /// <summary>Gets the operation budgets.</summary>
    public RegistryLimits Limits { get; init; } = new();
    /// <summary>Gets bounded query evaluation and retained-pagination limits.</summary>
    public RegistryQueryLimits QueryLimits { get; init; } = new();
    /// <summary>Gets the injected clock; one timestamp is used throughout each interaction.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    /// <summary>Gets advertised Registry-based discovery peers. Empty advertises this Registry.</summary>
    /// <remarks>The engine snapshots up to 1024 absolute URLs without user information and preserves their original spelling.</remarks>
    public IReadOnlyList<Uri> DiscoveryRegistries { get; init; } = [];
    /// <summary>Gets the optional format/compatibility implementation; absence is reported as unsupported, not valid.</summary>
    public IRegistryResourceValidator? ResourceValidator { get; init; }
    /// <summary>Gets the explicit external Document reference policy. Null prohibits setting external references.</summary>
    public IRegistryDocumentReferencePolicy? DocumentReferencePolicy { get; init; }
    /// <summary>Gets the explicit validator for Core's external metadata obligations. Null rejects unresolved obligations.</summary>
    public IRegistryMetadataObligationValidator? ObligationValidator { get; init; }
}
