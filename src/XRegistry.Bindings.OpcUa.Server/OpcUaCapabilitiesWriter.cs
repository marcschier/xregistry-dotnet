// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using Opc.Ua;
using Opc.Ua.Server;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Commits complete Capabilities file replacements through the authoritative Registry.</summary>
public sealed class OpcUaCapabilitiesWriter
{
    private readonly RegistryEngine _engine;
    private readonly Func<IUserIdentity, ClaimsPrincipal?> _authorize;

    /// <summary>The mapper returns the caller only when it may replace this file. The engine
    /// independently checks UpdateCapabilities at commit. Use one writable layout per Registry.</summary>
    public OpcUaCapabilitiesWriter(RegistryEngine engine, Func<IUserIdentity, ClaimsPrincipal?> authorize)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
    }

    internal int MaxBytes => _engine.Limits.Json.MaxBytes;

    internal ClaimsPrincipal? Caller(ISystemContext context) =>
        context is ServerSystemContext { OperationContext: { Session: not null } operation } &&
        !operation.SessionId.IsNull &&
        operation.ChannelContext?.EndpointDescription?.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
        operation.UserIdentity is { TokenType: not UserTokenType.Anonymous } user
            ? _authorize(user) : null;

    internal static bool Writable(RegistryJson capabilities) =>
        capabilities.RootElement.TryGetProperty("available", out var available) &&
        available.ValueKind == JsonValueKind.Object && available.TryGetProperty("capabilities", out var entry) &&
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("mutable", out var mutable) &&
        mutable.ValueKind == JsonValueKind.True;

    internal async ValueTask<ServiceResult> CommitAsync(ClaimsPrincipal caller, ReadOnlyMemory<byte> bytes,
        Func<RegistryJson, Action> prepare, CancellationToken token)
    {
        Action? publish = null;
        var context = new RegistryOperationContext(caller)
        {
            PrepareResponseAsync = (result, _) =>
            {
                publish = prepare(result.Metadata ?? throw new InvalidOperationException("Missing enabled capabilities."));
                return ValueTask.CompletedTask;
            }
        };
        try
        {
            var metadata = RegistryJson.Parse(bytes.Span, _engine.Limits.Json);
            if (metadata.RootElement.ValueKind != JsonValueKind.Object) { return StatusCodes.BadInvalidArgument; }
            await _engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/capabilities"))
            {
                Metadata = metadata
            }, context, token).ConfigureAwait(false);
        }
        catch (RegistryException error)
        {
            return error.Diagnostic.Code switch
            {
                "forbidden" or "unauthorized" or "policy_denied" => StatusCodes.BadUserAccessDenied,
                "readonly" or "unsupported_operation" or "action_not_supported" => StatusCodes.BadNotSupported,
                _ => StatusCodes.BadInvalidArgument
            };
        }
        catch (RegistryConcurrencyException)
        {
            return StatusCodes.BadInvalidState;
        }
        catch (RegistryCommittedCleanupException)
        {
            publish?.Invoke();
            throw;
        }
        (publish ?? throw new InvalidOperationException("Missing prepared capability revision."))();
        return ServiceResult.Good;
    }
}
