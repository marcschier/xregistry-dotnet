// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Server;

/// <summary>A bounded, transport-independent core registry with atomic persistence and explicit host policies.</summary>
public sealed partial class RegistryEngine : IReadOnlyRegistryHostBackend, IDocumentMetadataRegistryHostBackend
{
    private const string ModelKey = "$modelsource";
    private readonly RegistryEngineOptions _options;
    private readonly IRegistryPersistence _persistence;
    private readonly IRegistryAuthorizationPolicy _authorization;
    private readonly RegistryJson _initialRoot;
    private ModelCache? _modelCache;
    private int _activeOperations;
    private int _activeExternalCalls;

    /// <summary>Creates an engine. The caller retains ownership of persistence and every injected service.</summary>
    public RegistryEngine(RegistryEngineOptions options, IRegistryPersistence persistence, IRegistryAuthorizationPolicy authorization)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(persistence);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(options.PublicRoot);
        ArgumentNullException.ThrowIfNull(options.Model);
        _ = WotRegistryProfiles.Read(options.Model);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        ArgumentNullException.ThrowIfNull(options.Limits);
        ArgumentNullException.ThrowIfNull(options.QueryLimits);
        if ((options.DescriptorPublicationValidator is not null || options.DescriptorRetention is not null) &&
            !options.ProtectPublishedDescriptors)
        {
            throw new ArgumentException("Descriptor publication validation and retention require protected publication history.", nameof(options));
        }
        ValidatePublicRoot(options.PublicRoot, nameof(options));
        var discoveryRegistries = SnapshotDiscoveryRegistries(options.DiscoveryRegistries, nameof(options));

        options.Limits.Validate();
        options.QueryLimits.Validate();
        _ = RegistryId.Parse(options.RegistryId);
        _options = options with
        {
            PublicRoot = new Uri(options.PublicRoot.AbsoluteUri.TrimEnd('/')),
            DiscoveryRegistries = discoveryRegistries
        };
        _persistence = persistence;
        _authorization = authorization;
        _queryCursors = new(options.QueryLimits, options.TimeProvider);
        var root = ServerJson.Object(options.InitialMetadata);
        root["registryid"] = options.RegistryId;
        root["specversion"] = "1.0-rc4";
        root["self"] = PublicRoot.AbsoluteUri.TrimEnd('/');
        root["xid"] = "/";
        root["epoch"] ??= 0;
        var now = ServerJson.Timestamp(options.TimeProvider);
        root["createdat"] ??= now;
        root["modifiedat"] ??= now;
        AddCollectionLinks(root, options.Model.Groups.Keys, "");
        var initial = RegistryMetadataValidator.Validate(ServerJson.Own(root, options.Limits.Json), options.Model.Attributes,
            new() { Model = options.Model, Limits = options.Limits.Json, IsExtensionDisabled = ExtensionPolicy("/") });
        if (initial.Obligations.Count != 0)
        {
            throw new ArgumentException("InitialMetadata has external validation obligations; submit it through an authorized engine operation instead.", nameof(options));
        }

        ValidateRegistryIdentity(options.Model, initial.Metadata);
        _initialRoot = initial.Metadata;
    }

    private static void ValidateRegistryIdentity(RegistryModel model, RegistryJson metadata)
    {
        if (metadata.RootElement.TryGetProperty("registryuri", out var identity) &&
            (!model.Attributes.TryGetValue("registryuri", out var definition) ||
             definition.Type != RegistryValueType.UriAbsolute || identity.ValueKind != JsonValueKind.String ||
             identity.GetString()!.Contains('#')))
        {
            throw ServerErrors.With("invalid_attribute", "/",
                "Registry identity requires an explicit uriabsolute declaration and no fragment.",
                ("name", "registryuri"));
        }
    }

    private Func<string, bool>? ExtensionPolicy(string subject)
    {
        if (_options.IsExtensionDisabled is not { } disabled) { return null; }
        var path = RegistryPath.Parse(subject);
        return pointer => disabled(path, pointer);
    }

    internal static Uri[] SnapshotDiscoveryRegistries(IReadOnlyList<Uri> registries, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(registries, parameterName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(registries.Count, 1024, parameterName);
        var snapshot = registries.ToArray();
        foreach (var registry in snapshot)
        {
            if (registry is not { IsAbsoluteUri: true } || !registry.IsWellFormedOriginalString() ||
                DocumentUriReference.HasAuthoredUserInfo(registry.OriginalString))
            {
                throw new ArgumentException("Discovery requires absolute Registry URLs without user information.", parameterName);
            }
        }
        return snapshot;
    }

    internal static void ValidatePublicRoot(Uri? root, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(root, parameterName);
        if (!root.IsAbsoluteUri || root.Scheme is not ("https" or "http"))
        {
            throw new ArgumentException("PublicRoot must be a well-formed absolute HTTP(S) URL without credentials, query, or fragment.", parameterName);
        }
        // Disabled URI canonicalization also disables normal fragment and path parsing.
        try
        {
            _ = root.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        }
        catch (InvalidOperationException exception)
        {
            throw new ArgumentException("PublicRoot requires standard URI path and query validation.", parameterName, exception);
        }
        if (DocumentUriReference.HasIpv6Scope(root))
        {
            throw new ArgumentException("Scoped IPv6 Registry roots are not supported.", parameterName);
        }
        if (DocumentUriReference.ReinterpretsIpv4Host(root.OriginalString, root))
        {
            throw new ArgumentException("PublicRoot must not contain a host that is reinterpreted as a different IPv4 address.", parameterName);
        }
        if (!root.OriginalString.StartsWith(root.Scheme + "://", StringComparison.OrdinalIgnoreCase) ||
            char.IsWhiteSpace(root.OriginalString[^1]) ||
            !root.IsWellFormedOriginalString() ||
            root.OriginalString.IndexOfAny(['?', '#', '\\']) >= 0 ||
            root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0)
        {
            throw new ArgumentException("PublicRoot must be a well-formed absolute HTTP(S) URL without credentials, query, or fragment.", parameterName);
        }
        var authority = root.OriginalString.AsSpan(root.Scheme.Length + 3);
        var slash = authority.IndexOf('/');
        if ((slash < 0 ? authority : authority[..slash]).Contains('@'))
        {
            throw new ArgumentException("PublicRoot must not contain credentials.", parameterName);
        }
        if (!UriSyntax.IsReference(root.AbsoluteUri, out var absolute) || !absolute)
        {
            throw new ArgumentException("PublicRoot must serialize as an absolute RFC 3986 URL; encode internationalized host names.", parameterName);
        }
    }

    /// <summary>Gets the trusted advertised root, never derived from an incoming request.</summary>
    public Uri PublicRoot => _options.PublicRoot;
    /// <summary>Gets the immutable operation limits used by the HTTP adapter as well.</summary>
    public RegistryLimits Limits => _options.Limits;
    /// <summary>Gets whether the underlying persistence prohibits mutations.</summary>
    public bool IsReadOnly => _persistence.IsReadOnly;

    /// <inheritdoc />
    public async ValueTask<RegistryResult> ExecuteAsync(RegistryOperation operation, RegistryOperationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);
        if (Interlocked.Increment(ref _activeOperations) > Limits.MaxConcurrentOperations)
        {
            Interlocked.Decrement(ref _activeOperations);
            throw ServerErrors.Create("server_busy", operation.Path.EscapedPath, "The concurrent operation budget is exhausted.");
        }

        try
        {
            return await ExecuteCoreAsync(operation, context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeOperations);
        }
    }

    private async ValueTask<RegistryResult> ExecuteCoreAsync(RegistryOperation operation, RegistryOperationContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (operation.DeploymentCommit is { } deployment &&
            (operation.Action is not (RegistryAction.Replace or RegistryAction.Patch) ||
             operation.Path.Kind != RegistryPathKind.Version || operation.Path.ToXid() != deployment.Target.ToXid() ||
             operation.Parameters.Count != 0 || operation.FilterGroups.Count != 0 || operation.InlinePaths.Count != 0))
        {
            throw ServerErrors.Create("invalid_request", operation.Path.EscapedPath,
                "A deployment commit requires one exact Version mutation without request flags.");
        }
        await AuthorizeRequestAsync(operation.Action, operation.Path, context, cancellationToken).ConfigureAwait(false);
        if (operation.MetadataHeaders is not null &&
            (operation.Metadata is not null || operation.Action is not (RegistryAction.Replace or RegistryAction.Post) ||
             operation.Path.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version) || operation.Path.HasView))
        {
            throw ServerErrors.Create("bad_request", operation.Path.EscapedPath,
                "Metadata headers are exclusive with metadata bodies and require a Document-form Resource or Version write.");
        }

        if (operation.Parameters.Any(static parameter => parameter.Key == "cursor"))
        {
            var queryFlags = RequestFlags.Parse(operation, Limits);
            return await ContinueQueryAsync(operation, context, queryFlags, cancellationToken).ConfigureAwait(false);
        }

        if (operation.Metadata is { } metadata)
        {
            _ = RegistryJson.FromElement(metadata.RootElement, Limits.Json);
        }

        var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The registry persistence returned no snapshot.");
        Exception? failure = null;
        Request? request = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation.DeploymentCommit is { } guard)
            {
                CheckDeploymentCommit(snapshot, operation.Path, guard);
            }
            if (operation.WotPublicationPrecondition is { } wot &&
                ReadWotPublicationHead(snapshot, ServerJson.Key(operation.Path))?.VersionId != wot.VersionId)
            {
                throw new RegistryConcurrencyException();
            }
            if (operation.ExpectedModelRevision is { } expected && expected != StateRevision(snapshot))
            {
                throw new RegistryConcurrencyException();
            }

            var compiled = LoadModel(snapshot, cancellationToken);
            var model = compiled.Model;
            var capabilities = LoadCapabilities(snapshot, cancellationToken);
            var allowed = Allowed(operation.Path, model);
            if (!allowed.Contains(operation.Action))
            {
                var detailsRequired = operation.Action == RegistryAction.Patch && operation.Path.ResourceType is not null &&
                    operation.Path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version &&
                    !operation.Path.HasView && model.Groups[operation.Path.GroupType!].Resources[operation.Path.ResourceType].HasDocument;
                throw ServerErrors.With(detailsRequired ? "view_required" : "action_not_supported", ServerJson.Key(operation.Path),
                    detailsRequired ? "PATCH requires the metadata view for document-bearing entities." : "This action is not supported on this route.",
                    ("action", ActionName(operation.Action)));
            }

            CheckAvailability(operation.Path, operation.Action, capabilities);
            if (operation.NativeCreation is { } creation)
            {
                await AuthorizeAsync(context, operation.Path, RegistryAccess.Read, cancellationToken).ConfigureAwait(false);
                operation = ResolveNativeCreation(operation, creation, snapshot, model);
            }
            if (operation.DeploymentCommit is { } stage)
            {
                CheckDeploymentTarget(snapshot, operation.Path, stage, model);
            }
            if (operation.Action == RegistryAction.Options)
            {
                using var options = new Request(this, operation, context, snapshot, model, compiled.Source, capabilities, cancellationToken);
                var path = operation.Path.Kind == RegistryPathKind.Export ? RegistryPath.Parse("/") : operation.Path;
                await options.InitializeQueryAsync(path, validateOnly: true).ConfigureAwait(false);
                var result = new RegistryResult(RegistryResultKind.Success, operation.Path) { AllowedActions = EffectiveAllowed(operation.Path, allowed, capabilities) };
                if (context.PrepareResponseAsync is { } prepare)
                {
                    await prepare(result, cancellationToken).ConfigureAwait(false);
                }

                return result;
            }

            request = new Request(this, operation, context, snapshot, model, compiled.Source, capabilities, cancellationToken);
            Exception? requestFailure = null;
            try
            {
                return await request.ExecuteAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                requestFailure = exception;
                throw;
            }
            finally
            {
                DisposeAfterOperation(request, requestFailure, request.MutationCommitted, "Registry.RequestDisposeFailure");
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            DisposeAfterOperation(snapshot, failure, request?.MutationCommitted == true, "Registry.SnapshotDisposeFailure");
        }
    }

    private static void CheckDeploymentCommit(IRegistrySnapshot snapshot, RegistryPath path, RegistryDeploymentCommit guard)
    {
        if (snapshot.Generation != guard.Generation)
        {
            throw new RegistryConcurrencyException();
        }
        if (snapshot.Find(guard.StageKey) is null)
        {
            throw ServerErrors.Create("stage_not_found", path.EscapedPath, "The deployment stage is no longer live.");
        }
        guard.CheckExpiry();
    }

    private static void CheckDeploymentTarget(IRegistrySnapshot snapshot, RegistryPath path, RegistryDeploymentCommit guard,
        RegistryModel model)
    {
        if (RegistryDeploymentProtection.IsProtected(snapshot, path, model))
        {
            throw ServerErrors.Create("policy_denied", path.EscapedPath, "The target is protected from deployment.");
        }
        var definition = model.Groups[path.GroupType!].Resources[path.ResourceType!];
        if (definition.HasDocument != guard.HasDocument)
        {
            throw ServerErrors.Create("validation_error", path.EscapedPath, "The stage descriptor does not match the destination model.");
        }
        var group = RegistryPath.ForGroup(path.GroupType!, path.GroupId!);
        if (snapshot.Find(ServerJson.Key(group)) is null)
        {
            throw ServerErrors.Create("validation_error", path.EscapedPath, "Deployment cannot create a destination Group.");
        }
        var resource = RegistryPath.ForResource(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!);
        if (snapshot.Find(ServerJson.Key(resource)) is { } existing)
        {
            var envelope = existing.Metadata.RootElement;
            if (!OwnedByGrant(envelope) || HasAttribute(envelope, "xref"))
            {
                throw ServerErrors.Create("validation_error", path.EscapedPath, "Deployment requires a managed local Resource.");
            }
        }
        var version = snapshot.Find(ServerJson.Key(path));
        if ((version is null) != guard.Create)
        {
            throw ServerErrors.Create("stale_precondition", path.EscapedPath, "The target no longer matches the deployment mode.");
        }
        if (version is not null &&
            (!OwnedByGrant(version.Metadata.RootElement) ||
             definition.HasDocument && HasAttribute(version.Metadata.RootElement, definition.Singular + "url")))
        {
            throw ServerErrors.Create("validation_error", path.EscapedPath,
                "Deployment requires a managed Version without an external Document reference.");
        }

        bool OwnedByGrant(System.Text.Json.JsonElement envelope) => RegistryDeploymentOwnership.Read(envelope)?.Owner == guard.Owner;
        static bool HasAttribute(System.Text.Json.JsonElement envelope, string name) =>
            envelope.GetProperty("attributes").TryGetProperty(name, out var value) &&
            value.ValueKind != System.Text.Json.JsonValueKind.Null;
    }

    private static RegistryOperation ResolveNativeCreation(RegistryOperation operation, RegistryNativeCreation creation,
        IRegistrySnapshot snapshot, RegistryModel model)
    {
        var path = operation.Path;
        var isGroup = path.Kind == RegistryPathKind.Group;
        var identity = path;
        if (isGroup)
        {
            if (!creation.CollectionQualified && model.Groups.Count != 1)
            {
                throw ServerErrors.Create("bad_request", path.EscapedPath, "A unique Group collection is required.");
            }
        }
        else
        {
            var collections = model.Groups[path.GroupType!].Resources;
            if (!collections[path.ResourceType!].HasDocument ||
                !creation.CollectionQualified && collections.Values.Count(static resource => resource.HasDocument) != 1)
            {
                throw ServerErrors.Create("bad_request", path.EscapedPath, "A unique document collection is required.");
            }
            var group = RegistryPath.ForGroup(path.GroupType!, path.GroupId!);
            if (snapshot.Find(ServerJson.Key(group)) is null)
            {
                throw ServerErrors.Create("not_found", group.EscapedPath, "The owning Group does not exist.");
            }
            identity = RegistryPath.ForResource(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!);
        }
        var exists = snapshot.Find(ServerJson.Key(path)) is not null;
        if ((!isGroup || !exists) && creation.AllocateId(identity) != (isGroup ? path.GroupId : path.ResourceId))
        {
            throw ServerErrors.Create("bad_request", identity.EscapedPath, "The domain identity does not match.");
        }
        if (!exists) { return operation; }
        if (creation.GetOrCreate) { return new(RegistryAction.Read, path) { CaptureLocalDocument = !isGroup }; }
        if (path.Kind == RegistryPathKind.Resource) { return operation; }
        throw ServerErrors.Create("already_exists", path.EscapedPath, "The exact entity already exists.");
    }

    private static void DisposeAfterOperation(IDisposable resource, Exception? failure, bool committed, string key)
    {
        try
        {
            resource.Dispose();
        }
        catch (Exception cleanupFailure)
        {
            if (failure is not null)
            {
                failure.Data[key] = cleanupFailure;
            }
            else if (committed)
            {
                var committedFailure = new RegistryCommittedCleanupException(cleanupFailure);
                committedFailure.Data[key] = cleanupFailure;
                throw committedFailure;
            }
            else
            {
                throw;
            }
        }
    }

    /// <summary>Authorizes the requested action and returns the model-aware route shape before body decoding.</summary>
    public async ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
        RegistryOperationContext context, CancellationToken cancellationToken = default)
        => await DescribeCoreAsync(action, path, context, [], cancellationToken).ConfigureAwait(false);

    private async ValueTask<RegistryRouteDescription> DescribeCoreAsync(RegistryAction action, RegistryPath path,
        RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
        CancellationToken cancellationToken)
    {
        await AuthorizeRequestAsync(action, path, context, cancellationToken).ConfigureAwait(false);
        using var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var model = LoadModel(snapshot, cancellationToken).Model;
        var allowed = Allowed(path, model);
        var capabilities = LoadCapabilities(snapshot, cancellationToken);
        _ = RequestFlags.Parse(new(action, path) { Parameters = parameters }, Limits, capabilities);
        CheckAvailability(path, allowed.Contains(action) ? action : RegistryAction.Read, capabilities);
        return new(path, StateRevision(snapshot), path.ResourceType is null ? null :
            model.Groups[path.GroupType!].Resources[path.ResourceType], EffectiveAllowed(path, allowed, capabilities));
    }

    private static string ModelRevision(IRegistrySnapshot snapshot) =>
        snapshot.Find(ModelKey)?.Metadata.RootElement.GetProperty("revision").GetString() ?? "initial";

    private string StateRevision(IRegistrySnapshot snapshot)
    {
        var capabilities = snapshot.Find(CapabilitiesKey);
        return capabilities is null && !_options.AllowCapabilityUpdates ? ModelRevision(snapshot) :
            ModelRevision(snapshot) + ":caps:" + (capabilities?.Metadata.RootElement.GetProperty("revision").GetString() ?? "initial");
    }

    /// <summary>Checks route-level access before an HTTP adapter consumes a request body. ExecuteAsync rechecks it.</summary>
    public ValueTask AuthorizeRequestAsync(RegistryAction action, RegistryPath path, RegistryOperationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(context);
        var write = action is not (RegistryAction.Read or RegistryAction.Head or RegistryAction.Options);
        if (write && IsReadOnly)
        {
            throw ServerErrors.Create("readonly", ServerJson.Key(path), "The persistence backend is read-only.");
        }

        var access = !write ? RegistryAccess.Read : path.Kind switch
        {
            RegistryPathKind.ModelSource => RegistryAccess.UpdateModel,
            RegistryPathKind.Capabilities => RegistryAccess.UpdateCapabilities,
            _ => action == RegistryAction.Delete ? RegistryAccess.Delete : RegistryAccess.Update
        };
        return AuthorizeAsync(context, path, access, cancellationToken);
    }

    private ModelCache LoadModel(IRegistrySnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stored = snapshot.Find(ModelKey);
        if (stored is null)
        {
            return new("initial", _options.Model, _options.Model.Source);
        }

        var revision = stored.Metadata.RootElement.GetProperty("revision").GetString()!;
        var cache = Volatile.Read(ref _modelCache);
        if (cache?.Revision == revision)
        {
            return cache;
        }

        if (!stored.Metadata.RootElement.TryGetProperty("compiledsource", out var frozen))
        {
            throw new InvalidDataException("The persisted model has no frozen compiled source.");
        }

        RegistryModel model;
        try
        {
            model = RegistryModel.CompileWithCancellation(RegistryJson.FromElement(frozen, _options.ModelCompilation.JsonLimits),
                _options.ModelCompilation with { Resolver = null, SourceUri = null }, cancellationToken);
            _ = WotRegistryProfiles.Read(model);
        }
        catch (RegistryException exception)
        {
            throw new InvalidDataException("The persisted compiled model is invalid.", exception);
        }

        cache = new(revision, model, RegistryJson.FromElement(stored.Metadata.RootElement.GetProperty("source"), _options.ModelCompilation.JsonLimits));
        cancellationToken.ThrowIfCancellationRequested();
        Volatile.Write(ref _modelCache, cache);
        return cache;
    }

    private List<RegistryAction> Allowed(RegistryPath path, RegistryModel model)
    {
        if (path.GroupType is { } groupType && !model.Groups.ContainsKey(groupType))
        {
            throw ServerErrors.With("unknown_group_type", ServerJson.Key(path), "The Group type is not defined by the effective model.",
                ("name", groupType));
        }

        if (path.ResourceType is { } resourceType && !model.Groups[path.GroupType!].Resources.ContainsKey(resourceType))
        {
            throw ServerErrors.With("unknown_resource_type", ServerJson.Key(path), "The Resource type is not defined by the effective model.",
                ("group", path.GroupType!), ("name", resourceType));
        }

        var actions = new List<RegistryAction> { RegistryAction.Read, RegistryAction.Head, RegistryAction.Options };
        if (IsReadOnly)
        {
            return actions;
        }

        switch (path.Kind)
        {
            case RegistryPathKind.Registry:
            case RegistryPathKind.Group:
            case RegistryPathKind.Resource:
                actions.AddRange([RegistryAction.Replace, RegistryAction.Patch, RegistryAction.Post]);
                if (path.Kind != RegistryPathKind.Registry)
                {
                    actions.Add(RegistryAction.Delete);
                }

                break;
            case RegistryPathKind.GroupCollection:
            case RegistryPathKind.ResourceCollection:
            case RegistryPathKind.VersionCollection:
                actions.AddRange([RegistryAction.Patch, RegistryAction.Post, RegistryAction.Delete]);
                break;
            case RegistryPathKind.Meta:
            case RegistryPathKind.Version:
                actions.AddRange([RegistryAction.Replace, RegistryAction.Patch]);
                if (path.Kind == RegistryPathKind.Version)
                {
                    actions.Add(RegistryAction.Delete);
                }

                break;
            case RegistryPathKind.ModelSource:
                actions.Add(RegistryAction.Replace);
                break;
            case RegistryPathKind.Capabilities when _options.AllowCapabilityUpdates:
                actions.AddRange([RegistryAction.Replace, RegistryAction.Patch]);
                break;
        }

        if (path.ResourceType is { } type && model.Groups[path.GroupType!].Resources[type].HasDocument &&
            path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version && !path.HasView)
        {
            actions.Remove(RegistryAction.Patch);
        }

        return actions;
    }

    private async ValueTask AuthorizeAsync(RegistryOperationContext context, RegistryPath path, RegistryAccess access,
        CancellationToken cancellationToken)
    {
        var authenticated = context.Caller.Identities.Any(static identity => identity.IsAuthenticated);
        if (!authenticated && (access != RegistryAccess.Read || !_options.AllowAnonymousReads))
        {
            throw ServerErrors.Create("unauthorized", path.EscapedPath, "Authentication is required.");
        }

        if (!await _authorization.AuthorizeAsync(context.Caller, access, path, cancellationToken).ConfigureAwait(false))
        {
            throw ServerErrors.Create("forbidden", path.EscapedPath, "The caller is not authorized for this action.");
        }
    }

    private void AddCollectionLinks(JsonObject metadata, IEnumerable<string> names, string parent)
    {
        foreach (var name in names)
        {
            metadata[name + "url"] = Url(parent + "/" + name);
            metadata[name + "count"] = 0;
        }
    }

    private string Url(string key, bool details = false) =>
        PublicRoot.AbsoluteUri.TrimEnd('/') + (key == "/" ? "" : key) + (details ? "$details" : "");

    private static string ActionName(RegistryAction action) => action switch
    {
        RegistryAction.Read => "GET",
        RegistryAction.Head => "HEAD",
        RegistryAction.Options => "OPTIONS",
        RegistryAction.Replace => "PUT",
        RegistryAction.Patch => "PATCH",
        RegistryAction.Post => "POST",
        RegistryAction.Delete => "DELETE",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private async ValueTask<T> ExternalCallAsync<T>(Func<CancellationToken, ValueTask<T>> action, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Increment(ref _activeExternalCalls) > Limits.MaxConcurrentExternalCalls)
        {
            Interlocked.Decrement(ref _activeExternalCalls);
            throw ServerErrors.Create("server_busy", path, "The concurrent external-work budget is exhausted.");
        }

        var task = Task.Run(async () =>
        {
            try
            {
                using var deadline = new CancellationTokenSource(Limits.ValidationTimeout, _options.TimeProvider);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                return await action(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _activeExternalCalls);
            }
        }, CancellationToken.None);
        try
        {
            return await task.WaitAsync(Limits.ValidationTimeout, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new RegistryException(new("server_busy", path, "The external validation/compilation time budget was exhausted."), exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RegistryException(new("server_busy", path, "The external validation/compilation call did not complete."), exception);
        }
    }

    private sealed record ModelCache(string Revision, RegistryModel Model, RegistryJson Source);
}
