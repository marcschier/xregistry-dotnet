// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Opc.Ua;
using Opc.Ua.Server;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Binds a single entity's Delete Method to the authoritative Core transaction.</summary>
/// <remarks>The host owns the Object-to-path mapping and must retire its AddressSpace projection
/// when the corresponding entity is removed. This handler does not mutate detached snapshots.</remarks>
public sealed class OpcUaDeleteMethodHandler
{
    private readonly RegistryEngine _engine;
    private readonly Func<IUserIdentity, CancellationToken, ValueTask<ClaimsPrincipal?>> _resolveCaller;

    /// <summary>Uses a trusted Session identity mapper in addition to the engine's authorization policy.</summary>
    public OpcUaDeleteMethodHandler(RegistryEngine engine,
        Func<IUserIdentity, CancellationToken, ValueTask<ClaimsPrincipal?>> resolveCaller)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _resolveCaller = resolveCaller ?? throw new ArgumentNullException(nameof(resolveCaller));
    }

    /// <summary>Attaches the handler to a host-declared Delete(UInt32) Method with no outputs.</summary>
    public void Bind(NodeId owner, RegistryPath path, MethodState method)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(method);
        if (owner.IsNull || method.BrowseName.Name != "Delete" || path.HasView ||
            path.Kind is not (RegistryPathKind.Group or RegistryPathKind.Resource or RegistryPathKind.Version))
        {
            throw new ArgumentException("Expected an entity Object, its Core path and its Delete Method.");
        }
        if (method.OnCallMethod is not null || method.OnCallMethod2 is not null || method.OnCallMethod2Async is not null)
        {
            throw new ArgumentException("The Method already has a Call handler.", nameof(method));
        }
        method.OnCallMethod2Async = async (context, called, objectId, inputs, outputs, token) =>
        {
            outputs.Clear();
            if (objectId != owner || !ReferenceEquals(called, method) || called.BrowseName.Name != "Delete" ||
                context.NamespaceUris?.GetString(called.BrowseName.NamespaceIndex) != "http://opcfoundation.org/UA/xRegistry/")
            {
                return StatusCodes.BadMethodInvalid;
            }
            if (context is not ServerSystemContext { OperationContext: { } operation } ||
                operation.Session is null || operation.SessionId.IsNull ||
                operation.ChannelContext?.EndpointDescription?.SecurityMode != MessageSecurityMode.SignAndEncrypt ||
                operation.UserIdentity is not { TokenType: not UserTokenType.Anonymous } user)
            {
                return StatusCodes.BadUserAccessDenied;
            }
            var caller = await _resolveCaller(user, token).ConfigureAwait(false);
            return await ExecuteAsync(path, inputs, caller, token).ConfigureAwait(false);
        };
    }

    internal async ValueTask<ServiceResult> ExecuteAsync(RegistryPath path, ArrayOf<Variant> inputs,
        ClaimsPrincipal? caller, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (caller is null) { return StatusCodes.BadUserAccessDenied; }
        if (inputs.Count == 0) { return StatusCodes.BadArgumentsMissing; }
        if (inputs.Count > 1) { return StatusCodes.BadTooManyArguments; }
        if (!inputs[0].TryGetValue(out uint expected)) { return StatusCodes.BadInvalidArgument; }
        try
        {
            await _engine.ExecuteAsync(new(RegistryAction.Delete, path) { OpcUaDeleteEpoch = expected },
                new(caller), cancellationToken).ConfigureAwait(false);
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
                "epoch_overflow" => StatusCodes.BadOutOfRange,
                "invalid_state" or "mismatched_epoch" => StatusCodes.BadInvalidState,
                "bad_request" => StatusCodes.BadInvalidArgument,
                "action_not_supported" or "unsupported_operation" => StatusCodes.BadNotSupported,
                _ => StatusCodes.BadUnexpectedError
            };
        }
    }
}
