// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using XRegistry.Server;
using static XRegistry.Federation.DeploymentRequest;

namespace XRegistry.Federation;

/// <summary>Owns one HTTPS deployment receiver and its leased staging directory.</summary>
public sealed partial class HttpsDeploymentReceiver : IDisposable
{
    private readonly RegistryEngine _engine;
    private readonly string _registry;
    private readonly string _binding;
    private readonly string _directory;
    private readonly DeploymentStageIndex _stages;
    private DeploymentTargetPreconditions _targets;
    private readonly TimeProvider _clock;
    private readonly HttpsDeploymentReply.Limits _limits;
    private readonly RegistryJsonLimits _controlLimits;
    private readonly FileStream _directoryLease;
    private readonly SemaphoreSlim _stageGate = new(1, 1);
    private bool _restoreInvalidationPending;
    private bool _endpointMapped;

    /// <summary>Opens a configured deployment receiver without mapping any routes.</summary>
    public HttpsDeploymentReceiver(RegistryEngine engine, HttpsDeploymentReceiverOptions options)
        : this(engine, (options ?? throw new ArgumentNullException(nameof(options))).Registry, options.Binding,
            options.StagingDirectory, new(options.MaxDocumentBytes, options.MaxChunkBytes, options.MaxControlBytes,
                options.MaxStageBytesPerGrant, options.MaxStagesPerGrant, options.StageLifetimeSeconds, options.MaxPreconditionAgeSeconds),
            options.MaxTotalStages, options.MaxTotalStageBytes, options.TimeProvider)
    {
    }

    internal HttpsDeploymentReceiver(RegistryEngine engine, string registry, string binding, string stagingDirectory,
        HttpsDeploymentReply.Limits limits, int maxTotalStages, ulong maxTotalStageBytes, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentException.ThrowIfNullOrWhiteSpace(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        if (!Path.IsPathFullyQualified(stagingDirectory) || !Directory.Exists(stagingDirectory))
        {
            throw new ArgumentException("An existing private staging directory is required.", nameof(stagingDirectory));
        }
        if (limits.MaxControlBytes is < 128 or > int.MaxValue || limits.MaxChunkBytes is 0 or > int.MaxValue ||
            limits.MaxDocumentBytes > (ulong)engine.Limits.MaxDocumentBytes ||
            limits.MaxDocumentBytes != 0 && limits.MaxChunkBytes > limits.MaxDocumentBytes ||
            limits.StageLifetimeSeconds == 0 || limits.MaxPreconditionAgeSeconds == 0 || limits.MaxStages > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(limits), "Invalid HTTPS deployment limits.");
        }
        _engine = engine;
        _registry = registry;
        _binding = binding;
        _directory = Path.GetFullPath(stagingDirectory);
        _clock = clock;
        _limits = limits;
        _controlLimits = new() { MaxBytes = (int)limits.MaxControlBytes };
        _stages = new(clock, TimeSpan.FromSeconds(limits.StageLifetimeSeconds), maxTotalStages, (int)limits.MaxStages,
            maxTotalStageBytes, limits.MaxStageBytes);
        _targets = CreateTargetPreconditions();
        _directoryLease = new FileStream(Path.Combine(_directory, ".receiver.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>Provisions a grant from trusted administrative configuration, not from a deployment request.</summary>
    public ValueTask<HttpsDeploymentGrantHandle> ProvisionGrantAsync(HttpsDeploymentGrantOptions options,
        CancellationToken cancellationToken = default) =>
        ProvisionGrantCoreAsync(options, topics: null, cancellationToken);

    internal ValueTask<HttpsDeploymentGrantHandle> ProvisionMqttGrantAsync(HttpsDeploymentGrantOptions options,
        MqttDeploymentTopics topics, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topics);
        return ProvisionGrantCoreAsync(options, topics, cancellationToken);
    }

    private async ValueTask<HttpsDeploymentGrantHandle> ProvisionGrantCoreAsync(HttpsDeploymentGrantOptions options,
        MqttDeploymentTopics? topics, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Group);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ResourceType);
        ArgumentNullException.ThrowIfNull(options.ResourceIds);
        ArgumentNullException.ThrowIfNull(options.WritableFields);
        await _stageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var snapshot = await _engine.DeploymentPersistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var modes = new HashSet<DeploymentMode>();
            if (options.AllowCreate) { modes.Add(DeploymentMode.Create); }
            if (options.AllowReplace) { modes.Add(DeploymentMode.Replace); }
            var scope = new DeploymentGrantScope(_registry, _binding, options.Principal, options.Group, options.ResourceType,
                options.ResourceIds.ToHashSet(StringComparer.Ordinal), modes, options.WritableFields.ToHashSet(StringComparer.Ordinal),
                Math.Min(options.MaxDocumentBytes ?? _limits.MaxDocumentBytes, _limits.MaxDocumentBytes))
            {
                ReadableFields = options.ReadableFields?.ToHashSet(StringComparer.Ordinal)
            };
            var provisioned = DeploymentGrants.Provision(snapshot, _engine.ReadDeploymentModel(snapshot, cancellationToken), scope, cancellationToken);
            IReadOnlyList<RegistryMutation> changes = topics is null ? [provisioned.Change] :
                [provisioned.Change, .. topics.Reserve(snapshot, provisioned.Grant.Owner)];
            await PublishAsync(snapshot, changes, cancellationToken).ConfigureAwait(false);
            return new(provisioned.Grant.Owner.GrantId, provisioned.Grant.Owner.GrantGeneration);
        }
        finally
        {
            _stageGate.Release();
        }
    }

    /// <summary>Excludes an exact local Version from deployment before publishing a linked reference to it.</summary>
    /// <remarks>This administrative guard is durable for the XID, including reuse of that XID. It does not retain
    /// the Version's Document or change permissions for ordinary Core operations.</remarks>
    public async ValueTask ProtectPublicationVersionAsync(RegistryPath version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (version is not { Kind: RegistryPathKind.Version, HasView: false })
        {
            throw new ArgumentException("Expected an exact local Version XID.", nameof(version));
        }
        await _stageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var snapshot = await _engine.DeploymentPersistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (!RegistryDeploymentProtection.IsProtected(snapshot, version))
            {
                if (snapshot.Find(ServerJson.Key(version)) is null)
                {
                    throw new RegistryException(new("not_found", version.EscapedPath, "The Version to protect is not present."));
                }
                await PublishAsync(snapshot, [RegistryDeploymentProtection.Retain(version)], cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _stageGate.Release();
        }
    }

    /// <summary>Revokes a grant and consumes all its pending stages atomically.</summary>
    public async ValueTask<bool> RevokeGrantAsync(HttpsDeploymentGrantHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        await _stageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var snapshot = await _engine.DeploymentPersistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var grant = DeploymentGrants.ReadGrant(snapshot, handle.Id);
            if (grant is null || grant.Owner.Registry != _registry || grant.Owner.Binding != _binding ||
                grant.Owner.GrantGeneration != handle.Generation)
            {
                return false;
            }
            var revocation = DeploymentGrants.Revoke(snapshot, grant.Owner, cancellationToken) ??
                throw new InvalidOperationException("The selected live grant could not be revoked.");
            await PublishAsync(snapshot, revocation.Changes, cancellationToken).ConfigureAwait(false);
            foreach (var retired in revocation.RetiredStageIds)
            {
                RemovePublishedSpool(retired);
            }
            return true;
        }
        finally
        {
            _stageGate.Release();
        }
    }

    /// <summary>Invalidates tokens and retires pending stages at this entry point after backup restore.</summary>
    /// <remarks>Stop deployment traffic before restoring and keep it stopped until this operation succeeds.
    /// Run it for every restored binding and review restored grants before resuming traffic.
    /// It does not change committed Versions or the restored grant configuration.</remarks>
    public async ValueTask<int> InvalidateAfterRestoreAsync(CancellationToken cancellationToken = default)
    {
        await _stageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _restoreInvalidationPending, true);
            _targets = CreateTargetPreconditions();
            using var snapshot = await _engine.DeploymentPersistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var (changes, retired) = DeploymentStageIndex.RetireBinding(snapshot, _registry, _binding, cancellationToken);
            if (changes.Count != 0)
            {
                await PublishAsync(snapshot, changes, cancellationToken).ConfigureAwait(false);
            }
            await RemoveOrphanSpoolsAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _restoreInvalidationPending, false);
            return retired.Count;
        }
        finally
        {
            _stageGate.Release();
        }
    }

    /// <summary>Retires expired stages in this binding and removes upload files that no stage references.</summary>
    /// <returns>The number of expired stage records retired. Live stages and their accepted offsets are unchanged.</returns>
    public async ValueTask<int> CollectExpiredStagesAsync(CancellationToken cancellationToken = default)
    {
        await _stageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var snapshot = await _engine.DeploymentPersistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var (changes, retired) = _stages.RetireExpired(snapshot, _registry, _binding, cancellationToken);
            if (changes.Count != 0)
            {
                await PublishAsync(snapshot, changes, cancellationToken).ConfigureAwait(false);
            }
            await RemoveOrphanSpoolsAsync(cancellationToken).ConfigureAwait(false);
            return retired.Count;
        }
        finally
        {
            _stageGate.Release();
        }
    }

    private async ValueTask RemoveOrphanSpoolsAsync(CancellationToken cancellationToken)
    {
        using var snapshot = await _engine.DeploymentPersistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        foreach (var path in Directory.EnumerateFiles(_directory, "*.part"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".part", StringComparison.Ordinal)) { continue; }
            var id = name[..^5];
            if (DeploymentStageIndex.IsStageId(id) && !DeploymentStageIndex.HasStageRecord(snapshot, id))
            {
                RemovePublishedSpool(id);
            }
        }
    }

    private DeploymentTargetPreconditions CreateTargetPreconditions() =>
        new(_engine, new(_clock), TimeSpan.FromSeconds(_limits.MaxPreconditionAgeSeconds));

    internal RegistryJsonLimits ControlLimits => _controlLimits;
    internal int MaxChunkBytes => (int)_limits.MaxChunkBytes;
    internal bool UsesEngine(RegistryEngine engine) => ReferenceEquals(_engine, engine);
    internal void MarkEndpointMapped() => Volatile.Write(ref _endpointMapped, true);

    internal bool CanAdvertise(IRegistrySnapshot snapshot, string principal, CancellationToken cancellationToken) =>
        Volatile.Read(ref _endpointMapped) && !Volatile.Read(ref _restoreInvalidationPending) && !_engine.IsReadOnly &&
        DeploymentGrants.FindEntryLimit(snapshot, _registry, _binding, principal, cancellationToken).HasValue;

    private delegate T EncodeReply<T>(HttpsDeploymentReply reply, bool missingAuthentication = false, bool quotaExceeded = false)
        where T : class;

    internal ValueTask<HttpsDeploymentResponse> ExecuteAsync(DeploymentRequest request, ClaimsPrincipal caller,
        string principal, CancellationToken cancellationToken) =>
        ExecuteCoreAsync(request, caller, principal,
            (reply, missing, quota) => HttpsDeploymentResponse.Encode(reply, _controlLimits, missing, quota),
            requiredGrant: null, cancellationToken);

    internal ValueTask<byte[]> ExecuteMqttAsync(DeploymentRequest request, ClaimsPrincipal caller, string principal,
        HttpsDeploymentGrantHandle grant, string replyTopic, int maxReplyPacketBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var limits = MqttReplyLimits(replyTopic, maxReplyPacketBytes);
        return ExecuteCoreAsync(request, caller, principal, (reply, _, _) => HttpsDeploymentResponse.EncodeMqtt(reply, limits),
            new(_registry, _binding, principal, grant.Id, grant.Generation), cancellationToken);
    }

    // The UA host must verify the configured Registry, qualified Method and authenticated SignAndEncrypt Session first.
    internal ValueTask<OpcUaDeploymentReply> ExecuteOpcUaAsync(DeploymentRequest request, ClaimsPrincipal caller, string principal,
        int maxResultUtf8Bytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResultUtf8Bytes);
        return ExecuteCoreAsync(request, caller, principal,
            (reply, _, quota) => OpcUaDeploymentReply.Encode(reply, _controlLimits, quota, maxResultUtf8Bytes),
            requiredGrant: null, cancellationToken);
    }

    private async ValueTask<T> ExecuteCoreAsync<T>(DeploymentRequest request, ClaimsPrincipal caller,
        string principal, EncodeReply<T> encode, DeploymentStageOwner? requiredGrant, CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        cancellationToken.ThrowIfCancellationRequested();
        if (!caller.Identities.Any(static identity => identity.IsAuthenticated))
        {
            return encode(new HttpsDeploymentReply.Error("policy_denied", null, null, null), missingAuthentication: true);
        }
        await _stageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_restoreInvalidationPending)
            {
                return encode(Error("unsupported_operation"));
            }
            return await ExecuteAuthorizedAsync(request, caller, principal, encode, requiredGrant, cancellationToken).ConfigureAwait(false);
        }
        catch (RegistryConcurrencyException exception) when (!exception.HasCleanupFailure)
        {
            return encode(Error("conflict"));
        }
        catch (IOException) when (request is InspectTarget)
        {
            return encode(Error("unavailable"));
        }
        catch (RegistryException exception)
        {
            var code = exception.Diagnostic.Code switch
            {
                "unauthorized" or "forbidden" or "policy_denied" => "policy_denied",
                "stage_not_found" => "stage_unavailable",
                "unavailable" or "not_available" or "data_retrieval_error" when request is InspectTarget => "unavailable",
                "invalid_request" or "not_found" or "stage_unavailable" or "conflict" or "stale_precondition" or
                    "unsupported_operation" or "integrity_error" or "validation_error" => exception.Diagnostic.Code,
                "limit_exceeded" or "byte_limit" or "depth_limit" or "node_limit" or "number_limit" or "too_large" => "limit_exceeded",
                _ => "validation_error"
            };
            var coreError = exception.Diagnostic.Code switch
            {
                "invalid_attribute" or "unknown_attribute" or "required_attribute_missing" or
                    "constraint_failure" or "versionid_not_allowed" or "format_violation" or "format_unknown" or
                    "compatibility_violation" or "model_compliance_error" or "multiple_roots" => exception.Diagnostic.Code,
                _ => null
            };
            return encode(new HttpsDeploymentReply.Error(code, null, coreError, null));
        }
        finally
        {
            _stageGate.Release();
        }
    }

    private async ValueTask<T> ExecuteAuthorizedAsync<T>(DeploymentRequest request, ClaimsPrincipal caller,
        string principal, EncodeReply<T> encode, DeploymentStageOwner? requiredGrant, CancellationToken cancellationToken) where T : class
    {
        using var snapshot = await _engine.DeploymentPersistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var callerLimit = requiredGrant is { } grantOwner
            ? CheckMqttGrant(snapshot, grantOwner, request, cancellationToken)
            : DeploymentGrants.AuthorizeEntry(snapshot, _registry, _binding, principal, cancellationToken);
        var context = new RegistryOperationContext(caller);
        switch (request)
        {
            case Limits:
                var maximum = Math.Min(callerLimit, _limits.MaxDocumentBytes);
                return encode(_limits with
                {
                    MaxDocumentBytes = maximum,
                    MaxChunkBytes = maximum == 0 ? _limits.MaxChunkBytes : Math.Min(_limits.MaxChunkBytes, maximum)
                });
            case InspectTarget inspect:
                return encode(await _targets.InspectDetailsAsync(snapshot, _registry, _binding, principal,
                    inspect, context, cancellationToken).ConfigureAwait(false));
            case Begin begin:
                return await StartAsync(snapshot, principal, begin, context, encode, cancellationToken).ConfigureAwait(false);
            case InspectStage inspect:
                var grant = AuthorizeTarget(snapshot, principal, inspect.Target, mode: null, cancellationToken);
                var stage = _stages.Inspect(snapshot, grant.Owner, inspect.Target, inspect.Stage, cancellationToken);
                return stage is null ? encode(Error("stage_unavailable")) : encode(StageReply(stage, grant));
            case Append append:
                return await AppendAsync(snapshot, principal, append, encode, cancellationToken).ConfigureAwait(false);
            case Commit commit:
                return await CommitAsync(snapshot, caller, principal, commit, encode, cancellationToken).ConfigureAwait(false);
            case Abort abort:
                var abortGrant = AuthorizeTarget(snapshot, principal, abort.Target, mode: null, cancellationToken);
                var removal = _stages.Abort(snapshot, abortGrant.Owner, abort, cancellationToken);
                var reply = encode(new HttpsDeploymentReply.Aborted(removal is not null));
                if (removal is not null)
                {
                    await PublishAsync(snapshot, [removal], cancellationToken).ConfigureAwait(false);
                    RemovePublishedSpool(abort.Stage);
                }

                return reply;
            default:
                return encode(Error("unsupported_operation"));
        }
    }

    private ulong CheckMqttGrant(IRegistrySnapshot snapshot, DeploymentStageOwner owner, DeploymentRequest request,
        CancellationToken cancellationToken)
    {
        (RegistryPath? Target, DeploymentMode? Mode, string? Stage) selection = request switch
        {
            InspectTarget inspect => (inspect.Target, null, null),
            Begin begin => (begin.Target, begin.Mode, null),
            InspectStage inspect => (inspect.Target, null, null),
            Abort abort => (abort.Target, null, null),
            Append append => (null, null, append.Stage),
            Commit commit => (null, null, commit.Stage),
            _ => (null, null, null)
        };
        if (selection.Target is { } target)
        {
            return DeploymentGrants.RequireActive(snapshot, owner, target, selection.Mode, cancellationToken).Scope.MaxDocumentBytes;
        }

        var grant = DeploymentGrants.RequireEntryGrant(snapshot, owner, cancellationToken);
        if (selection.Stage is { } stage && _stages.Find(snapshot, owner, stage, cancellationToken) is null)
        {
            throw new RegistryException(new("stage_unavailable", "/stage", "The stage is not available in this grant generation."));
        }
        return grant.Scope.MaxDocumentBytes;
    }

    private async ValueTask<T> StartAsync<T>(IRegistrySnapshot snapshot, string principal, Begin request,
        RegistryOperationContext context, EncodeReply<T> encode, CancellationToken cancellationToken) where T : class
    {
        var model = _engine.ReadDeploymentModel(snapshot, cancellationToken);
        var grant = DeploymentGrants.Authorize(snapshot, model, _registry, _binding, principal, request.Target,
            request.Mode, cancellationToken);
        if (RegistryDeploymentProtection.IsProtected(snapshot, request.Target, model))
        {
            return encode(Error("policy_denied"));
        }
        if ((request.Descriptor?.Size ?? 0) > Math.Min(grant.Scope.MaxDocumentBytes, _limits.MaxDocumentBytes))
        {
            return encode(Error("limit_exceeded"));
        }
        var definition = model.Groups[request.Target.GroupType!].Resources[request.Target.ResourceType!];
        if (definition.HasDocument != (request.Descriptor is not null))
        {
            return encode(Error("validation_error"));
        }
        if (_stages.Inspect(snapshot, grant.Owner, request.Target, id: null, cancellationToken) is null)
        {
            var observation = await _targets.InspectAsync(snapshot, _registry, _binding, principal, request.Target, context,
                cancellationToken).ConfigureAwait(false);
            if ((observation.State == "version_present") != (request.Mode == DeploymentMode.Replace))
            {
                return encode(Error("conflict"));
            }
            if (observation.Mode != request.Mode)
            {
                if (request.Mode == DeploymentMode.Create && !definition.SetVersionId)
                {
                    return encode(new HttpsDeploymentReply.Error("validation_error", null, "versionid_not_allowed", null));
                }
                return encode(Error("validation_error"));
            }
        }
        DeploymentStageAllocation allocation;
        try
        {
            allocation = _stages.Begin(snapshot, grant.Owner, request, cancellationToken);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code == "limit_exceeded")
        {
            return encode(Error("limit_exceeded"), quotaExceeded: true);
        }
        var reply = encode(StageReply(allocation.Stage, grant));
        if (allocation.Changes.Count == 0) { return reply; }
        if (allocation.Stage.Descriptor is not null)
        {
            using var spool = OpenSpool(allocation.Stage.Id, FileMode.CreateNew);
            spool.Flush(flushToDisk: true);
        }
        try
        {
            await PublishAsync(snapshot, allocation.Changes, cancellationToken).ConfigureAwait(false);
        }
        catch (RegistryConcurrencyException exception) when (!exception.HasCleanupFailure)
        {
            File.Delete(StagePath(allocation.Stage.Id));
            throw;
        }
        foreach (var retired in allocation.RetiredStageIds)
        {
            RemovePublishedSpool(retired);
        }
        return reply;
    }

    private async ValueTask<T> AppendAsync<T>(IRegistrySnapshot snapshot, string principal, Append request,
        EncodeReply<T> encode, CancellationToken cancellationToken) where T : class
    {
        var stage = RequireStage(snapshot, principal, request.Stage, cancellationToken);
        var grant = DeploymentGrants.RequireActive(snapshot, stage.Owner, stage.Target, stage.Mode, cancellationToken);
        if (snapshot.Find(ServerJson.Key(grant.Scope.Group)) is null) { return encode(Error("not_found")); }
        if (RegistryDeploymentProtection.IsProtected(snapshot, stage.Target, _engine.ReadDeploymentModel(snapshot, cancellationToken)))
        {
            return encode(Error("policy_denied"));
        }
        if (request.Offset != stage.NextOffset)
        {
            return encode(new HttpsDeploymentReply.Error("offset_mismatch", null, null, stage.NextOffset));
        }
        if (stage.Descriptor is not { } descriptor) { return encode(Error("unsupported_operation")); }
        if (request.Data.IsEmpty) { return encode(Error("invalid_request")); }
        var maximum = (int)StageReply(stage, grant).MaxChunkBytes;
        if (request.Data.Length > maximum || (ulong)request.Data.Length > descriptor.Size - stage.NextOffset)
        {
            return encode(Error("limit_exceeded"));
        }
        var reply = encode(new HttpsDeploymentReply.Progress(stage.NextOffset + (ulong)request.Data.Length));
        using var spool = OpenSpool(stage.Id, FileMode.Open);
        var progress = await DeploymentStageContent.AppendAsync(spool, descriptor, stage.NextOffset, request.Offset,
            request.Data, maximum, cancellationToken).ConfigureAwait(false);
        await PublishAsync(snapshot, [_stages.Advance(snapshot, stage.Owner, stage.Id, stage.NextOffset, progress.NextOffset,
            cancellationToken)], cancellationToken).ConfigureAwait(false);
        return reply;
    }

    private async ValueTask<T> CommitAsync<T>(IRegistrySnapshot snapshot, ClaimsPrincipal caller,
        string principal, Commit request, EncodeReply<T> encode, CancellationToken cancellationToken) where T : class
    {
        var stage = RequireStage(snapshot, principal, request.Stage, cancellationToken);
        T? reply = null;
        var context = new RegistryOperationContext(caller)
        {
            PrepareResponseAsync = (candidate, token) =>
            {
                token.ThrowIfCancellationRequested();
                var expectedCreate = stage.Mode == DeploymentMode.Create;
                if (candidate.Path.ToXid() != stage.Target.ToXid() || (candidate.Kind == RegistryResultKind.Created) != expectedCreate ||
                    candidate.Metadata is null || !candidate.Metadata.RootElement.TryGetProperty("epoch", out var epoch) ||
                    !epoch.TryGetUInt64(out var number) ||
                    stage.Descriptor is { } document && (candidate.Document is null ||
                        (ulong)candidate.Document.Length != document.Size || candidate.ContentType != document.ContentType))
                {
                    throw new RegistryException(new("validation_error", "/commit", "The prepared Core result does not match the deployment."));
                }
                reply = encode(new HttpsDeploymentReply.Committed(expectedCreate, stage.Target, number, stage.Descriptor));
                return ValueTask.CompletedTask;
            }
        };
        using (var spool = stage.Descriptor is null ? null : OpenSpool(stage.Id, FileMode.Open))
        {
            _ = await _targets.CommitAsync(snapshot, _stages, stage.Owner, stage.Id, request.Token,
                context, RegistryJson.FromElement(request.Metadata, _controlLimits), spool, cancellationToken).ConfigureAwait(false);
        }
        RemovePublishedSpool(stage.Id);
        return reply ?? throw new InvalidOperationException("The deployment committed without a prepared response.");
    }

    private DeploymentGrant AuthorizeTarget(IRegistrySnapshot snapshot, string principal, RegistryPath path,
        DeploymentMode? mode, CancellationToken cancellationToken) =>
        DeploymentGrants.Authorize(snapshot, _engine.ReadDeploymentModel(snapshot, cancellationToken), _registry, _binding, principal,
            path, mode, cancellationToken);

    private DeploymentStage RequireStage(IRegistrySnapshot snapshot, string principal, string id, CancellationToken cancellationToken) =>
        _stages.FindForCaller(snapshot, _registry, _binding, principal, id, cancellationToken) ??
        throw new RegistryException(new("stage_unavailable", "/stage", "The stage is not available in this binding context."));

    private HttpsDeploymentReply.Stage StageReply(DeploymentStage stage, DeploymentGrant grant)
    {
        var max = Math.Min(grant.Scope.MaxDocumentBytes, _limits.MaxDocumentBytes);
        var chunk = max == 0 ? _limits.MaxChunkBytes : Math.Min(_limits.MaxChunkBytes, max);
        return new(stage.Id, stage.Target, stage.Mode, stage.Descriptor, stage.NextOffset, chunk, stage.Expires);
    }

    private async ValueTask PublishAsync(IRegistrySnapshot snapshot, IReadOnlyList<RegistryMutation> changes,
        CancellationToken cancellationToken)
    {
        using var pending = await _engine.DeploymentPersistence.PrepareAsync(snapshot.Generation, changes, cancellationToken)
            .ConfigureAwait(false);
        _ = await pending.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private string StagePath(string id) => Path.Combine(_directory, id + ".part");
    private FileStream OpenSpool(string id, FileMode mode)
    {
        try { return new(StagePath(id), mode, FileAccess.ReadWrite, FileShare.None, 4096, useAsync: true); }
        catch (FileNotFoundException exception) when (mode == FileMode.Open)
        {
            throw new RegistryException(new("integrity_error", "/stage", "The stage content file is missing."), exception);
        }
    }

    private void RemovePublishedSpool(string id)
    {
        try { File.Delete(StagePath(id)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new RegistryCommittedCleanupException(exception);
        }
    }

    private static HttpsDeploymentReply.Error Error(string code) => new(code, null, null, null);

    public void Dispose()
    {
        Volatile.Write(ref _endpointMapped, false);
        _directoryLease.Dispose();
        _stageGate.Dispose();
    }
}
