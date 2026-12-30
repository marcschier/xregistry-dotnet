// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Opc.Ua;
using Opc.Ua.Server;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Maps an authenticated OPC UA Session user to a stable grant principal and Core caller.</summary>
public sealed record OpcUaDeploymentPrincipal(string Principal, ClaimsPrincipal Caller);

/// <summary>Binds deployment Method handlers to a caller-configured OPC UA Deployment Object.</summary>
public sealed class OpcUaDeploymentMethodHandler
{
    private readonly HttpsDeploymentReceiver _receiver;
    private readonly Func<IUserIdentity, CancellationToken, ValueTask<OpcUaDeploymentPrincipal?>> _resolvePrincipal;
    private readonly int _maxResultUtf8Bytes;
    private readonly Func<OperationContext, int>? _negotiatedResultUtf8Bytes;

    /// <summary>Configures trusted identity mapping and the maximum UTF-8 bytes for the result String.</summary>
    /// <remarks>The host must reserve UA framing and other Call results. For variable Session or channel
    /// budgets, supply the remaining Result string capacity for each invocation. Otherwise the configured
    /// limit must fit every accepted Session.</remarks>
    public OpcUaDeploymentMethodHandler(HttpsDeploymentReceiver receiver,
        Func<IUserIdentity, CancellationToken, ValueTask<OpcUaDeploymentPrincipal?>> resolvePrincipal, int maxResultUtf8Bytes,
        Func<OperationContext, int>? negotiatedResultUtf8Bytes = null)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(resolvePrincipal);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResultUtf8Bytes);
        _receiver = receiver;
        _resolvePrincipal = resolvePrincipal;
        _maxResultUtf8Bytes = maxResultUtf8Bytes;
        _negotiatedResultUtf8Bytes = negotiatedResultUtf8Bytes;
    }

    /// <summary>Attaches one handler to a Method owned by the configured Deployment Object.</summary>
    /// <remarks>Declare the Method and its InputArguments and OutputArguments in the address space before binding.
    /// Use a NodeManager with asynchronous Call dispatch, such as a <c>CustomNodeManager2</c> subclass
    /// implementing <c>ICallAsyncNodeManager</c>. Bind each Method once without installing another callback.</remarks>
    public void Bind(NodeId deploymentObject, MethodState method)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (deploymentObject.IsNull || method.BrowseName.Name is not
            ("GetLimits" or "InspectTarget" or "Begin" or "InspectStage" or "Append" or "Commit" or "Abort"))
        {
            throw new ArgumentException("Expected a deployment Method and its owning Object.");
        }
        if (method.OnCallMethod is not null || method.OnCallMethod2 is not null || method.OnCallMethod2Async is not null)
        {
            throw new ArgumentException("The selected Method already has a Call handler.", nameof(method));
        }

        var methodName = method.BrowseName.Name;
        method.OnCallMethod2Async = async (context, called, objectId, inputs, outputs, token) =>
        {
            outputs.Clear();
            if (objectId != deploymentObject || called.BrowseName.Name != methodName ||
                context.NamespaceUris?.GetString(called.BrowseName.NamespaceIndex) != OpcUaDeploymentRequest.NamespaceUri)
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
            var principal = await _resolvePrincipal(user, token).ConfigureAwait(false);
            return await ExecuteAuthorizedAsync(methodName, inputs, outputs, principal, token,
                _negotiatedResultUtf8Bytes?.Invoke(operation) ?? _maxResultUtf8Bytes).ConfigureAwait(false);
        };
    }

    internal async ValueTask<ServiceResult> ExecuteAuthorizedAsync(string methodName, ArrayOf<Variant> inputs,
        List<Variant> outputs, OpcUaDeploymentPrincipal? principal, CancellationToken cancellationToken,
        int negotiatedResultUtf8Bytes = int.MaxValue)
    {
        outputs.Clear();
        cancellationToken.ThrowIfCancellationRequested();
        if (principal?.Caller is not { } caller || string.IsNullOrWhiteSpace(principal.Principal) ||
            !caller.Identities.Any(static identity => identity.IsAuthenticated))
        {
            return StatusCodes.BadUserAccessDenied;
        }
        if (!TryReadInputs(methodName, inputs, out var arguments, out var oversizedChunk))
        {
            return StatusCodes.BadInvalidArgument;
        }

        var capacity = Math.Min(_maxResultUtf8Bytes, negotiatedResultUtf8Bytes);
        if (capacity <= 0) { return StatusCodes.BadEncodingLimitsExceeded; }
        OpcUaDeploymentReply reply;
        try
        {
            reply = await ExecuteAsync().ConfigureAwait(false);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code == "byte_limit")
        {
            try
            {
                reply = EncodeError("limit_exceeded");
            }
            catch (RegistryException failure) when (failure.Diagnostic.Code == "byte_limit")
            {
                return StatusCodes.BadEncodingLimitsExceeded;
            }
        }
        catch (Exception exception) when (methodName == "Commit" &&
            exception is RegistryCommitOutcomeUnknownException or RegistryCommittedCleanupException)
        {
            return StatusCodes.BadUnexpectedError;
        }
        outputs.Add(new Variant(new StatusCode(reply.StatusCode)));
        outputs.Add(new Variant(reply.Result));
        return ServiceResult.Good;

        OpcUaDeploymentReply EncodeError(string code) => OpcUaDeploymentReply.Encode(
            new HttpsDeploymentReply.Error(code, null, null, null), _receiver.ControlLimits, maxResultUtf8Bytes: capacity);

        async ValueTask<OpcUaDeploymentReply> ExecuteAsync()
        {
            try
            {
                if (oversizedChunk)
                {
                    throw new RegistryException(new("limit_exceeded", "/data", "The deployment chunk exceeds the byte limit."));
                }
                var request = OpcUaDeploymentRequest.Decode(methodName, arguments, _receiver.ControlLimits, _receiver.MaxChunkBytes);
                return await _receiver.ExecuteOpcUaAsync(request, caller, principal.Principal, capacity, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code is "invalid_request" or "limit_exceeded")
            {
                return EncodeError(exception.Diagnostic.Code);
            }
        }
    }

    private bool TryReadInputs(string method, ArrayOf<Variant> inputs, out object?[] values, out bool oversizedChunk)
    {
        oversizedChunk = false;
        values = [];
        ReadOnlySpan<BuiltInType> expected = method switch
        {
            "GetLimits" => [],
            "InspectTarget" => [BuiltInType.String, BuiltInType.String],
            "InspectStage" or "Abort" => [BuiltInType.String, BuiltInType.String],
            "Begin" or "Commit" => [BuiltInType.String, BuiltInType.String, BuiltInType.String],
            "Append" => [BuiltInType.String, BuiltInType.UInt64, BuiltInType.ByteString],
            _ => throw new ArgumentException("Unknown deployment Method.", nameof(method))
        };
        if (inputs.Count != expected.Length) { return false; }
        values = new object?[expected.Length];
        for (var index = 0; index < expected.Length; index++)
        {
            var input = inputs[index];
            var array = method == "InspectTarget" && index == 1;
            if (input.TypeInfo.BuiltInType != expected[index] ||
                input.TypeInfo.ValueRank != (array ? ValueRanks.OneDimension : ValueRanks.Scalar))
            {
                return false;
            }
            if (array && input.TryGetValue(out ArrayOf<string> fields) && !input.IsNull)
            {
                values[index] = fields.ToArray() ?? [];
            }
            else if (!array && expected[index] == BuiltInType.String && input.TryGetValue(out string? text) && text is not null)
            {
                values[index] = text;
            }
            else if (expected[index] == BuiltInType.UInt64 && input.TryGetValue(out ulong offset))
            {
                values[index] = offset;
            }
            else if (expected[index] == BuiltInType.ByteString && input.TryGetValue(out ByteString chunk) && !input.IsNull)
            {
                oversizedChunk = chunk.Length > _receiver.MaxChunkBytes;
                values[index] = oversizedChunk ? null : chunk.ToArray();
            }
            else
            {
                return false;
            }
        }
        return true;
    }
}
