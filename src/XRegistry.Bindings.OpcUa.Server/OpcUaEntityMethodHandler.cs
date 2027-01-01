// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Opc.Ua;
using Opc.Ua.Server;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Binds Group creation, entity deletion and string label Methods to authoritative Core transactions.</summary>
/// <remarks>The host owns the Object-to-path mapping and must retire its AddressSpace projection
/// when the corresponding entity is removed. This handler does not mutate detached snapshots.</remarks>
public sealed class OpcUaEntityMethodHandler
{
    private readonly RegistryEngine _engine;
    private readonly Func<IUserIdentity, CancellationToken, ValueTask<ClaimsPrincipal?>> _resolveCaller;

    /// <summary>Uses a trusted Session identity mapper in addition to the engine's authorization policy.</summary>
    public OpcUaEntityMethodHandler(RegistryEngine engine,
        Func<IUserIdentity, CancellationToken, ValueTask<ClaimsPrincipal?>> resolveCaller)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _resolveCaller = resolveCaller ?? throw new ArgumentNullException(nameof(resolveCaller));
    }

    /// <summary>Bind CreateGroup or GetOrCreateGroup to a Registry and Group collection. Use
    /// separately named domain Methods for a Registry with more than one Group collection.</summary>
    /// <remarks>The allocator returns the ID from the authoritative domain source without reserving it.
    /// The resolver must return the matching Group node. Publish new nodes only after commit.</remarks>
    public void BindGroupCreation(NodeId registry, RegistryPath collection, MethodState method, bool getOrCreate,
        Func<RegistryPath, RegistryId?> allocateId, Func<RegistryPath, BaseObjectState?> resolveGroup)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(allocateId);
        ArgumentNullException.ThrowIfNull(resolveGroup);
        var name = method.BrowseName;
        var qualified = name.Name is not ("CreateGroup" or "GetOrCreateGroup");
        if (registry.IsNull || collection.Kind != RegistryPathKind.GroupCollection || collection.HasView ||
            string.IsNullOrEmpty(name.Name) || !qualified && getOrCreate != (name.Name == "GetOrCreateGroup") ||
            method.OnCallMethod is not null || method.OnCallMethod2 is not null || method.OnCallMethod2Async is not null)
        {
            throw new ArgumentException("Supply an unbound Registry creation Method and a Group collection.");
        }
        method.OnCallMethod2Async = async (current, called, owner, inputs, outputs, token) =>
        {
            const string companion = "http://opcfoundation.org/UA/xRegistry/";
            if (owner != registry || !ReferenceEquals(method, called) || called.BrowseName != name ||
                !qualified && current.NamespaceUris?.GetString(name.NamespaceIndex) != companion)
            {
                return StatusCodes.BadMethodInvalid;
            }
            if (inputs.Count != 1 || outputs.Count != (getOrCreate ? 2 : 1) ||
                !inputs[0].TryGetValue(out string? id) || !RegistryId.IsValid(id))
            {
                return StatusCodes.BadInvalidArgument;
            }
            var caller = await CallerAsync(current, token).ConfigureAwait(false);
            if (caller is null) { return StatusCodes.BadUserAccessDenied; }
            var path = RegistryPath.ForGroup(collection.GroupType!, RegistryId.Parse(id!));
            var context = new RegistryOperationContext(caller)
            {
                PrepareResponseAsync = (result, _) =>
                {
                    var node = resolveGroup(path);
                    if (node is null || node.NodeId.IsNull || node.NodeId == registry ||
                        node.BrowseName.Name != id || current.NamespaceUris?.GetString(node.BrowseName.NamespaceIndex) != companion ||
                        node.FindChild(current, new QualifiedName("Xid", node.BrowseName.NamespaceIndex)) is not BaseDataVariableState xid ||
                        !xid.Value.TryGetValue(out string? value) || value != path.ToXid())
                    {
                        throw ServerErrors.Create("bad_request", path.EscapedPath, "The mapped Group identity does not match.");
                    }
                    outputs[0] = new Variant(node.NodeId);
                    if (getOrCreate) { outputs[1] = new Variant(result.Kind == RegistryResultKind.Created); }
                    return ValueTask.CompletedTask;
                }
            };
            try
            {
                await _engine.ExecuteAsync(new(RegistryAction.Replace, path)
                {
                    NativeCreation = new(getOrCreate, qualified, allocateId),
                    Metadata = RegistryJson.Parse("{}"),
                    OpcUaWriteEpoch = 0,
                    ValidateNativeTimestamp = OpcUaMetadataWriter.ValidateTimestamp
                }, context, token).ConfigureAwait(false);
                return ServiceResult.Good;
            }
            catch (RegistryConcurrencyException) { return StatusCodes.BadInvalidState; }
            catch (RegistryException error) { return OpcUaDocumentFiles.Failure(error); }
        };
    }

    private ValueTask<ClaimsPrincipal?> CallerAsync(ISystemContext context, CancellationToken token) =>
        context is ServerSystemContext { OperationContext: { Session: not null } operation } &&
        !operation.SessionId.IsNull && operation.ChannelContext?.EndpointDescription?.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
        operation.UserIdentity is { TokenType: not UserTokenType.Anonymous } user
            ? _resolveCaller(user, token) : ValueTask.FromResult<ClaimsPrincipal?>(null);

    /// <summary>Bind Delete to the entity Object, or AddAttribute and RemoveAttribute to its label
    /// container. Supply the Resource path for delegated Labels and the Meta path for MetaLabels.
    /// Bind metadata-only label Methods only when the domain supports them and exposes Epoch.</summary>
    public void Bind(NodeId owner, RegistryPath path, MethodState method)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(method);
        var name = method.BrowseName.Name;
        if (owner.IsNull || path.HasView || name is not ("Delete" or "AddAttribute" or "RemoveAttribute") ||
            path.Kind is not (RegistryPathKind.Group or RegistryPathKind.Resource or RegistryPathKind.Version or RegistryPathKind.Meta) &&
            (name == "Delete" || path.Kind != RegistryPathKind.Registry))
        {
            throw new ArgumentException("Expected a supported Method, its owning Object and the corresponding Core path.");
        }
        if (method.OnCallMethod is not null || method.OnCallMethod2 is not null || method.OnCallMethod2Async is not null)
        {
            throw new ArgumentException("The Method already has a Call handler.", nameof(method));
        }
        method.OnCallMethod2Async = async (context, called, objectId, inputs, outputs, token) =>
        {
            outputs.Clear();
            if (objectId != owner || !ReferenceEquals(called, method) || called.BrowseName.Name != name ||
                context.NamespaceUris?.GetString(called.BrowseName.NamespaceIndex) != "http://opcfoundation.org/UA/xRegistry/")
            {
                return StatusCodes.BadMethodInvalid;
            }
            var caller = await CallerAsync(context, token).ConfigureAwait(false);
            return await ExecuteAsync(path, inputs, caller, token, name).ConfigureAwait(false);
        };
    }

    internal async ValueTask<ServiceResult> ExecuteAsync(RegistryPath path, ArrayOf<Variant> inputs,
        ClaimsPrincipal? caller, CancellationToken cancellationToken, string method = "Delete")
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (caller is null) { return StatusCodes.BadUserAccessDenied; }
        var count = method switch { "Delete" => 1, "AddAttribute" => 3, "RemoveAttribute" => 2, _ => 0 };
        if (count == 0) { return StatusCodes.BadMethodInvalid; }
        if (inputs.Count < count) { return StatusCodes.BadArgumentsMissing; }
        if (inputs.Count > count) { return StatusCodes.BadTooManyArguments; }
        if (!inputs[count - 1].TryGetValue(out uint expected)) { return StatusCodes.BadInvalidArgument; }
        RegistryOperation operation;
        if (method == "Delete")
        {
            if (path.Kind == RegistryPathKind.Meta) { return StatusCodes.BadNotSupported; }
            operation = new(RegistryAction.Delete, path) { OpcUaDeleteEpoch = expected };
        }
        else
        {
            if (!inputs[0].TryGetValue(out string? key) || key is null || !OpcUaLabelKey.IsValid(key))
            {
                return StatusCodes.BadInvalidArgument;
            }
            string? value = null;
            if (method == "AddAttribute" && (!inputs[1].TryGetValue(out value) || value is null))
            {
                return StatusCodes.BadInvalidArgument;
            }
            var target = path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version
                ? RegistryPath.Parse(path.ToXid() + "$details") : path;
            operation = new(RegistryAction.Patch, target)
            {
                OpcUaWriteEpoch = expected,
                OpcUaLabelUpdate = true,
                ValidateNativeTimestamp = OpcUaMetadataWriter.ValidateTimestamp,
                IsProjectedLabelKey = OpcUaLabelKey.IsValid,
                ApplyNativeChanges = original =>
                {
                    var labels = original.RootElement.TryGetProperty("labels", out var map)
                        ? JsonObject.Create(map)! : new JsonObject();
                    if (value is not null) { labels[key] = value; }
                    else if (!labels.Remove(key))
                    {
                        throw ServerErrors.Create("bad_request", path.EscapedPath, "The selected label does not exist.");
                    }
                    return ServerJson.Own(new JsonObject { ["labels"] = labels }, _engine.Limits.Json);
                }
            };
        }
        try
        {
            await _engine.ExecuteAsync(operation, new(caller), cancellationToken).ConfigureAwait(false);
            return ServiceResult.Good;
        }
        catch (RegistryConcurrencyException) { return StatusCodes.BadInvalidState; }
        catch (RegistryCommitOutcomeUnknownException) { return StatusCodes.BadUnexpectedError; }
        catch (RegistryCommittedCleanupException) { return StatusCodes.BadUnexpectedError; }
        catch (RegistryException error)
        {
            return error.Diagnostic.Code switch
            {
                "unauthorized" or "forbidden" or "policy_denied" or "readonly" => StatusCodes.BadUserAccessDenied,
                "not_found" => StatusCodes.BadNodeIdUnknown,
                "epoch_overflow" or "timestamp_range" => StatusCodes.BadOutOfRange,
                "invalid_state" or "mismatched_epoch" => StatusCodes.BadInvalidState,
                "bad_request" or "invalid_attribute" => StatusCodes.BadInvalidArgument,
                "action_not_supported" or "unsupported_operation" => StatusCodes.BadNotSupported,
                _ => StatusCodes.BadUnexpectedError
            };
        }
    }
}
