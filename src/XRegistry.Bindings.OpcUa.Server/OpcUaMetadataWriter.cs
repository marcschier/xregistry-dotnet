// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Opc.Ua;
using Opc.Ua.Server;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>One member or zero-based array index in a decoded native change path.</summary>
public readonly record struct OpcUaChangeStep(string? Member = null, int? Index = null);

/// <summary>Set uses an explicit JSON value, including JSON null. Remove has no value.</summary>
public sealed record OpcUaMetadataChange(IReadOnlyList<OpcUaChangeStep> Path, bool Remove, RegistryJson? Value = null);

/// <summary>Supply either replacement Metadata or ordered Changes. CollectionsOnly is a domain operation
/// on a Registry or Group's nested collections or an explicit Versions collection, not a base ApplyChanges option.</summary>
public sealed record OpcUaMetadataWrite(RegistryPath Target, RegistryJson? Metadata, uint ExpectedEpoch,
    bool IgnoreDocumentEpoch = false, bool CollectionsOnly = false, IReadOnlyList<OpcUaMetadataChange>? Changes = null);

/// <summary>Fields for the host's mutation result encoder. No metadata is returned on rejection.</summary>
public sealed record OpcUaMetadataResult(StatusCode StatusCode, IReadOnlyList<StatusCode> Issues, RegistryJson? Metadata)
{
    /// <summary>Optional Core diagnostic code for a domain error payload. No request values or private messages.</summary>
    public string? CoreErrorCode { get; internal init; }
    /// <summary>Core interaction ID for successful transaction-returning Method codecs.
    /// Do not add an output to Methods that do not declare one.</summary>
    public string? TransactionId { get; internal init; }
}

/// <summary>Executes decoded Group, sole-Version metadata Resource and domain Version writes in a Core transaction.</summary>
/// <remarks>The host owns the companion codecs and binds the operation to its authorized Registry.
/// A domain operation is required for collections-only processing and explicit ignore options.
/// The encoder must prepare, not send, the result. Only transmit the returned value after completion.</remarks>
public sealed class OpcUaMetadataWriter
{
    private readonly RegistryEngine _engine;
    private readonly Func<IUserIdentity, CancellationToken, ValueTask<ClaimsPrincipal?>> _resolveCaller;

    /// <summary>Configures the authoritative engine and trusted Session identity mapper.</summary>
    public OpcUaMetadataWriter(RegistryEngine engine,
        Func<IUserIdentity, CancellationToken, ValueTask<ClaimsPrincipal?>> resolveCaller)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _resolveCaller = resolveCaller ?? throw new ArgumentNullException(nameof(resolveCaller));
    }

    /// <summary>Processes a well-typed invocation and prepares one structured result. Encoding and
    /// uncertain publication failures escape to the host as Call failures, not Bad mutation results.</summary>
    public async ValueTask<Variant> WriteAsync(ISystemContext context, OpcUaMetadataWrite request,
        Func<OpcUaMetadataResult, Variant> encode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(encode);
        cancellationToken.ThrowIfCancellationRequested();
        if (context is not ServerSystemContext { OperationContext: { } operation } ||
            operation.Session is null || operation.SessionId.IsNull ||
            operation.ChannelContext?.EndpointDescription?.SecurityMode != MessageSecurityMode.SignAndEncrypt ||
            operation.UserIdentity is not { TokenType: not UserTokenType.Anonymous } user)
        {
            return Encode(encode, Failure(StatusCodes.BadUserAccessDenied));
        }
        var caller = await _resolveCaller(user, cancellationToken).ConfigureAwait(false);
        return await ExecuteAsync(request, caller, encode, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<Variant> ExecuteAsync(OpcUaMetadataWrite request, ClaimsPrincipal? caller,
        Func<OpcUaMetadataResult, Variant> encode, CancellationToken cancellationToken)
    {
        if (caller is null) { return Encode(encode, Failure(StatusCodes.BadUserAccessDenied)); }
        var path = request.Target;
        var changes = request.Changes;
        if (changes is not null && request.IgnoreDocumentEpoch)
        {
            return Encode(encode, Failure(StatusCodes.BadNotSupported));
        }
        if (path is null || path.HasView ||
            (request.CollectionsOnly ? path.Kind is not (RegistryPathKind.Registry or RegistryPathKind.Group or RegistryPathKind.VersionCollection) :
                path.Kind is not (RegistryPathKind.Group or RegistryPathKind.Resource or RegistryPathKind.Version or RegistryPathKind.Meta)) ||
            path.Kind == RegistryPathKind.Meta && changes is not { Count: > 0 } ||
            path.Kind == RegistryPathKind.VersionCollection && request.ExpectedEpoch != 0 ||
            (changes is null ? request.Metadata?.RootElement.ValueKind != JsonValueKind.Object :
                request.Metadata is not null || request.CollectionsOnly))
        {
            return Encode(encode, Failure(StatusCodes.BadInvalidArgument));
        }
        var result = default(Variant);
        var preparing = false;
        var context = new RegistryOperationContext(caller)
        {
            PrepareResponseAsync = (response, _) =>
            {
                preparing = true;
                result = Encode(encode, new(StatusCodes.Good, [], response.Metadata)
                {
                    TransactionId = response.CorrelationId ??
                        throw new InvalidOperationException("The native mutation has no Core transaction ID.")
                });
                preparing = false;
                return ValueTask.CompletedTask;
            }
        };
        try
        {
            if (path.Kind == RegistryPathKind.Version)
            {
                path = RegistryPath.ForVersion(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!,
                    path.VersionId!, details: true);
            }
            await _engine.AuthorizeRequestAsync(RegistryAction.Read, path, context, cancellationToken).ConfigureAwait(false);
            var action = changes is not null ? RegistryAction.Patch :
                request.CollectionsOnly ? RegistryAction.Post : RegistryAction.Replace;
            await _engine.ExecuteAsync(new(action, path)
            {
                Metadata = request.Metadata,
                ApplyNativeChanges = changes is null ? null : original => Apply(original, changes, cancellationToken),
                OpcUaWriteEpoch = request.ExpectedEpoch,
                ValidateNativeTimestamp = ValidateTimestamp,
                IsProjectedLabelKey = OpcUaLabelKey.IsValid,
                RequireEnabledFlags = true,
                Parameters = request.IgnoreDocumentEpoch ? [new("ignore", "epoch")] : []
            }, context, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (RegistryConcurrencyException) when (!preparing)
        {
            return Encode(encode, Failure(StatusCodes.BadInvalidState));
        }
        catch (RegistryException error) when (!preparing)
        {
            var failure = Failure(error.Diagnostic.Code switch
            {
                "forbidden" or "unauthorized" or "policy_denied" or "readonly" => StatusCodes.BadUserAccessDenied,
                "invalid_state" or "mismatched_epoch" => StatusCodes.BadInvalidState,
                "not_found" => StatusCodes.BadNodeIdUnknown,
                "epoch_overflow" or "timestamp_range" => StatusCodes.BadOutOfRange,
                "unsupported_operation" or "action_not_supported" => StatusCodes.BadNotSupported,
                "server_busy" or "operation_limit" => StatusCodes.BadResourceUnavailable,
                _ => StatusCodes.BadInvalidArgument
            });
            return Encode(encode, failure with { CoreErrorCode = error.Diagnostic.Code });
        }
    }

    private static OpcUaMetadataResult Failure(StatusCode status) => new(status, [status], null);

    private static Variant Encode(Func<OpcUaMetadataResult, Variant> encode, OpcUaMetadataResult result)
    {
        var encoded = encode(result);
        return encoded.IsNull ? throw new ServiceResultException(StatusCodes.BadEncodingError) : encoded;
    }

    private RegistryJson Apply(RegistryJson original, IReadOnlyList<OpcUaMetadataChange> changes, CancellationToken token)
    {
        var limits = _engine.Limits;
        var work = limits.MaxEntityOperations;
        long bytes = limits.Json.MaxBytes;
        var current = ServerJson.Object(original);
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            if (change?.Path is not { Count: > 0 } path || path[0].Member is not { } field ||
                field == "epoch" || change.Remove != (change.Value is null))
            {
                throw InvalidChange();
            }
            if (path.Count > limits.Json.MaxDepth || path.Count > work)
            {
                throw ServerErrors.Create("operation_limit", "", "The native change path exceeds the work budget.");
            }
            work -= path.Count;
            touched.Add(field);
            JsonNode? parent = current;
            for (var i = 0; i < path.Count; i++)
            {
                var last = i == path.Count - 1;
                var step = path[i];
                if (parent is JsonObject obj && step is { Member: { } member, Index: null })
                {
                    ChargeBytes(Encoding.UTF8.GetByteCount(member));
                    if (!last) { parent = obj[member]; }
                    else if (!change.Remove) { obj[member] = Value(change.Value!); }
                    else if (!obj.Remove(member)) { throw InvalidChange(); }
                }
                else if (parent is JsonArray array && step is { Member: null, Index: int index } &&
                    index >= 0 && index < array.Count)
                {
                    if (!last) { parent = array[index]; }
                    else if (change.Remove) { array.RemoveAt(index); }
                    else { array[index] = Value(change.Value!); }
                }
                else { throw InvalidChange(); }
            }
        }
        var patch = new JsonObject();
        foreach (var field in touched)
        {
            var value = current[field];
            current.Remove(field);
            patch[field] = value;
        }
        return ServerJson.Own(patch, limits.Json);

        JsonNode? Value(RegistryJson input)
        {
            var encoded = ServerJson.Encode(input.RootElement, limits.Json.MaxBytes);
            ChargeBytes(encoded.Length);
            return JsonNode.Parse(encoded, documentOptions: new() { MaxDepth = limits.Json.MaxDepth });
        }

        void ChargeBytes(int count)
        {
            bytes -= count;
            if (bytes < 0) { throw ServerErrors.Create("operation_limit", "", "Native changes exceed the byte budget."); }
        }

        static RegistryException InvalidChange() =>
            ServerErrors.Create("bad_request", "", "The native change path or value is invalid.");
    }

    internal static void ValidateTimestamp(string text)
    {
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp) ||
            !OpcUaRegistryLayout.Representable(timestamp) ||
            ServerJson.CompareTimestamps(text, timestamp.ToString("O", CultureInfo.InvariantCulture)) != 0)
        {
            throw ServerErrors.Create("timestamp_range", "", "The timestamp is not exactly representable as an OPC UA DateTime.");
        }
    }
}
