// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using XRegistry.Server;

namespace XRegistry.Federation;

internal sealed record MqttShortReadExchange(byte[]? Acknowledgment, byte[]? Reply, bool ReplyLimitExceeded = false);

internal static class MqttShortReadDispatcher
{
    private static ReadOnlySpan<byte> LimitError => """{"error":{"code":"limit_exceeded"}}"""u8;

    internal static async ValueTask<MqttShortReadExchange> DispatchPacketAsync(MqttPublishPacket packet,
        string requestTopic, ushort replyPacketIdentifier, uint replyExpiry, int maxReplyPacketBytes,
        RegistryJsonLimits requestLimits, RegistryJsonLimits replyLimits,
        Func<string, CancellationToken, ValueTask<bool>> authorizeReply, IFederationReadSource source,
        Func<NativeRegistryContext, string> originLabel, CancellationToken cancellationToken,
        bool enableNativeModelReads = false, bool enableNativeDocumentViewCollections = false,
        MqttVersionDeletion? versionDeletion = null, Uri? metadataBroker = null, MqttPaginationRoute? pagination = null,
        Func<string, NativeRegistryContext, bool>? discloseRegistryUri = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfZero(replyPacketIdentifier);
        ArgumentOutOfRangeException.ThrowIfZero(replyExpiry);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReplyPacketBytes, 2);
        requestLimits.Validate();
        replyLimits.Validate();
        var publish = packet.Properties;
        var acknowledgment = publish.QualityOfService == 1 && packet.PacketIdentifier is { } incoming
            ? MqttPubAckPacket.EncodeSuccess(incoming) : null;
        var admission = MqttEnvelope.ValidateRequest(publish, publish.Topic, packet.Payload.IsEmpty);
        if (!publish.Topic.StartsWith(requestTopic + "/", StringComparison.Ordinal) ||
            admission == MqttEnvelopeDisposition.Discard ||
            !await authorizeReply(publish.ResponseTopic!, cancellationToken).ConfigureAwait(false))
        {
            return new(acknowledgment, null);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (admission != MqttEnvelopeDisposition.Admitted)
        {
            return EnvelopeFailure(admission switch
            {
                MqttEnvelopeDisposition.UnsupportedVersion => "505",
                MqttEnvelopeDisposition.UnsupportedContent => "415",
                _ => "400"
            });
        }
        var available = MqttPublishPacket.ReplyPayloadLimit(publish.ResponseTopic!, maxReplyPacketBytes, replyLimits.MaxBytes);
        if (available < LimitError.Length)
        {
            return EnvelopeFailure("503");
        }
        if (packet.Payload.Length > requestLimits.MaxBytes)
        {
            return ApplicationLimitFailure();
        }
        var jsonLimits = replyLimits with { MaxBytes = available };
        var engineOnly = versionDeletion is not null && !enableNativeModelReads && !enableNativeDocumentViewCollections;
        var capabilityProjection = versionDeletion?.EnableRegistryServiceReads == true
            ? new MqttCapabilityProjection(pagination is not null,
                enableNativeDocumentViewCollections || versionDeletion.GroupReadRoutesEnabled && metadataBroker is not null,
                versionDeletion.EnableModelSourceMutation, versionDeletion.EnableCapabilityMutations,
                versionDeletion.EnableCollectionMutations)
            : null;
        try
        {
            var result = await DispatchAdmittedAsync(packet.Payload, requestLimits, jsonLimits,
                null,
                cancellationToken, ReadNative,
                versionDeletion is null ? null : PrepareResourceRoute,
                pagination is null ? null : PrepareCollection, enableNativeDocumentViewCollections, versionDeletion,
                engineOnly ? CheckDisabledAddress : null,
                requestTopic, publish.Topic)
                .ConfigureAwait(false);
            if (result.Frame is not null) { return new(acknowledgment, result.Frame); }
            if (result.Json is not { } json) { return new(acknowledgment, null); }
            return new(acknowledgment, MqttPublishPacket.EncodeReply(publish, replyPacketIdentifier, replyExpiry, "200",
                Encoding.UTF8.GetBytes(json.RootElement.GetRawText()), maxReplyPacketBytes));
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            return ApplicationLimitFailure();
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code is "invalid_json" or "invalid_utf8")
        {
            return EnvelopeFailure("400");
        }

        async ValueTask<RegistryJson?> ReadNative(MqttNativeRequest request, CancellationToken token)
        {
            if (engineOnly &&
                request is not { Operation: "read", Target.Kind: RegistryPathKind.Registry, Surface: null or "model" or "capabilities" })
            {
                return null;
            }
            var reply = await ReadNativeAsync(request, source, jsonLimits, originLabel, enableNativeModelReads,
                enableNativeDocumentViewCollections, metadataBroker,
                discloseRegistryUri is null ? null : context => discloseRegistryUri(publish.ResponseTopic!, context), token)
                .ConfigureAwait(false);
            if (request is { Operation: "read", Surface: "capabilities" } && reply is not null &&
                versionDeletion is { EnableDocumentReads: true } or { EnableMetadataReads: true } &&
                FederationCapabilities.GetResolutionOwner(reply.RootElement.GetProperty("result").GetProperty("value")) ==
                    FederationResolutionOwner.Producer)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "Core read routes cannot serve a producer-resolved MQTT view.");
            }
            return reply;
        }

        async ValueTask<byte[]?> CheckDisabledAddress(MqttNativeRequest request, CancellationToken token)
        {
            var caller = await versionDeletion!.ResolveCaller(publish.ResponseTopic!, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (caller is null) { return null; }
            MqttNativeResourceRoute.RequireAuthenticatedCaller(caller);
            var action = request.Operation == "read" ? RegistryAction.Read : RegistryAction.Options;
            var route = await versionDeletion.Engine.DescribeAsync(action, request.Target,
                new(caller), token).ConfigureAwait(false);
            request.ValidateDocumentAddress(route.ResourceDefinition);
            throw new RegistryException(new("unsupported_operation", request.AuthoredTarget,
                "The native MQTT route is disabled."));
        }

        async ValueTask<byte[]?> PrepareResourceRoute(MqttNativeRequest request, CancellationToken token)
        {
            var caller = await versionDeletion!.ResolveCaller(publish.ResponseTopic!, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (caller is null) { return null; }
            if (request.Operation is "options" or "read")
            {
                var json = request.Operation == "options"
                    ? await MqttNativeResourceRoute.DescribeAsync(versionDeletion, caller,
                        request, jsonLimits, token).ConfigureAwait(false)
                    : await MqttNativeResourceRoute.ReadAsync(versionDeletion, caller, request,
                        metadataBroker ?? throw new InvalidOperationException("The selected MQTT broker is required."),
                        requestTopic, capabilityProjection, jsonLimits, token).ConfigureAwait(false);
                return MqttPublishPacket.EncodeReply(publish, replyPacketIdentifier, replyExpiry, "200",
                    Encoding.UTF8.GetBytes(json.RootElement.GetRawText()), maxReplyPacketBytes);
            }
            return await MqttNativeResourceRoute.ExecuteAsync(versionDeletion, caller,
                request, metadataBroker,
                publish, replyPacketIdentifier, replyExpiry, maxReplyPacketBytes, jsonLimits, token, capabilityProjection).ConfigureAwait(false);
        }

        async ValueTask<byte[]?> PrepareCollection(MqttNativeRequest request, CancellationToken token)
        {
            var caller = await pagination!.ResolveCaller(publish.ResponseTopic!, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return caller is null ? null : await pagination.Pager.ReadAsync(request, caller.Principal, caller.Scope,
                publish, replyPacketIdentifier, replyExpiry, maxReplyPacketBytes, jsonLimits, token,
                versionDeletion?.GroupReadRoutesEnabled == true ? metadataBroker : null).ConfigureAwait(false);
        }

        MqttShortReadExchange EnvelopeFailure(string status)
        {
            try
            {
                return new(acknowledgment, MqttPublishPacket.EncodeReply(publish, replyPacketIdentifier,
                    replyExpiry, status, [], maxReplyPacketBytes), ReplyLimitExceeded: status == "503");
            }
            catch (FederationException exception) when (exception.Code == FederationErrorCode.LimitExceeded)
            {
                return new(acknowledgment, null, ReplyLimitExceeded: true);
            }
        }

        MqttShortReadExchange ApplicationLimitFailure() =>
            new(acknowledgment, MqttPublishPacket.EncodeReply(publish, replyPacketIdentifier, replyExpiry, "200",
                LimitError, maxReplyPacketBytes));
    }

    internal static ValueTask<RegistryJson?> DispatchAsync(MqttPublishProperties publish,
        string requestTopic, ReadOnlyMemory<byte> payload, RegistryJsonLimits requestLimits,
        RegistryJsonLimits replyLimits, Func<string, CancellationToken, ValueTask<bool>> authorizeReply,
        IFederationReadSource source, Func<NativeRegistryContext, string> originLabel,
        CancellationToken cancellationToken) =>
        DispatchAsync(publish, requestTopic, payload, requestLimits, replyLimits, authorizeReply,
            (request, token) => MqttShortReadSource.ReadAsync(source, request, replyLimits, originLabel, token),
            cancellationToken);

    internal static async ValueTask<RegistryJson?> DispatchAsync(MqttPublishProperties publish,
        string requestTopic, ReadOnlyMemory<byte> payload, RegistryJsonLimits requestLimits,
        RegistryJsonLimits replyLimits, Func<string, CancellationToken, ValueTask<bool>> authorizeReply,
        Func<MqttShortReadRequest, CancellationToken, ValueTask<(RegistryJson Result, RegistryResourceDefinition? ResourceType)>> read,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        requestLimits.Validate();
        replyLimits.Validate();
        if (MqttEnvelope.ValidateRequest(publish, requestTopic) != MqttEnvelopeDisposition.Admitted ||
            !await authorizeReply(publish.ResponseTopic!, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (payload.Length > requestLimits.MaxBytes)
        {
            return RegistryJson.Parse(LimitError, replyLimits);
        }

        var result = await DispatchAdmittedAsync(payload, requestLimits, replyLimits, read, cancellationToken)
            .ConfigureAwait(false);
        return result.Json;
    }

    private static async ValueTask<(RegistryJson? Json, byte[]? Frame)> DispatchAdmittedAsync(ReadOnlyMemory<byte> payload,
        RegistryJsonLimits requestLimits, RegistryJsonLimits replyLimits,
        Func<MqttShortReadRequest, CancellationToken, ValueTask<(RegistryJson Result, RegistryResourceDefinition? ResourceType)>>? read,
        CancellationToken cancellationToken,
        Func<MqttNativeRequest, CancellationToken, ValueTask<RegistryJson?>>? readNative = null,
        Func<MqttNativeRequest, CancellationToken, ValueTask<byte[]?>>? resourceRoute = null,
        Func<MqttNativeRequest, CancellationToken, ValueTask<byte[]?>>? readCoreCollection = null,
        bool enableUnpagedCoreCollections = false, MqttVersionDeletion? versionConfiguration = null,
        Func<MqttNativeRequest, CancellationToken, ValueTask<byte[]?>>? checkDisabledAddress = null,
        string? topicBase = null, string? topic = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MqttShortReadRequest? request;
        MqttNativeRequest? native;
        try
        {
            if (topicBase is not null)
            {
                request = null;
                native = MqttNativeRequest.Decode(topicBase, topic!, payload.Span, requestLimits);
            }
            else
            {
                request = MqttShortReadRequest.ParseForDispatch(payload, requestLimits, out native);
            }
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code is not ("invalid_json" or "invalid_utf8"))
        {
            var code = exception.Diagnostic.Code;
            return (Error(code.EndsWith("_limit", StringComparison.Ordinal) ? "limit_exceeded" :
                code == "duplicate_member" ? "bad_request" : code), null);
        }

        try
        {
            if (request is null)
            {
                var prepare = native switch
                {
                    // Core checks model applicability before the individual write switches.
                    { Operation: "replace" or "update" or "upsert" or "delete", Target.GroupType: not null } or
                    { Operation: "options", Target.Kind: RegistryPathKind.Version, DocumentView: false } => resourceRoute,
                    { Operation: "options", DocumentView: true } => resourceRoute,
                    { Operation: "read", Target.Kind: RegistryPathKind.Version }
                        when versionConfiguration is { EnableMetadataReads: true } or { EnableDocumentReads: true } => resourceRoute,
                    { Operation: "replace" or "update" or "upsert", Target.Kind: RegistryPathKind.Registry, Surface: null }
                        when versionConfiguration is { EnableRegistryMutations: true, EnableRegistryReads: true } => resourceRoute,
                    { Operation: "replace", Target.Kind: RegistryPathKind.Registry, Surface: "modelsource" }
                        when versionConfiguration is { EnableModelSourceMutation: true, EnableRegistryServiceReads: true } => resourceRoute,
                    { Operation: "replace" or "update", Target.Kind: RegistryPathKind.Registry, Surface: "capabilities" }
                        when versionConfiguration is { EnableCapabilityMutations: true, EnableRegistryServiceReads: true } => resourceRoute,
                    { Operation: "read", Page: not null } => readCoreCollection,
                    {
                        Operation: "read" or "options", Target.Kind: RegistryPathKind.Resource or RegistryPathKind.Meta or
                        RegistryPathKind.VersionCollection
                    } resource when versionConfiguration?.EnableResourceReads == true &&
                            (resource.Target.Kind != RegistryPathKind.VersionCollection ||
                             MqttNativeResourceRoute.HasOnlyVersionNegotiation(resource)) => resourceRoute,
                    {
                        Operation: "read" or "options", Target.Kind: RegistryPathKind.Group or RegistryPathKind.GroupCollection or
                        RegistryPathKind.ResourceCollection
                    } group when versionConfiguration?.EnableGroupReads == true &&
                            (group.Target.Kind == RegistryPathKind.Group ||
                             MqttNativeResourceRoute.HasOnlyVersionNegotiation(group)) => resourceRoute,
                    { Operation: "read" or "options", Target.Kind: RegistryPathKind.Registry, Surface: null or "export" }
                        when versionConfiguration?.EnableRegistryReads == true => resourceRoute,
                    { Operation: "read" or "options", Target.Kind: RegistryPathKind.Registry }
                        service when versionConfiguration?.EnableRegistryServiceReads == true &&
                            MqttNativeResourceRoute.IsRegistryService(service) => resourceRoute,
                    { } unpaged when enableUnpagedCoreCollections && MqttNativePagination.IsDocumentCollectionRead(unpaged) => readCoreCollection,
                    { } unpaged when versionConfiguration?.GroupReadRoutesEnabled == true &&
                        MqttNativePagination.IsCollectionRead(unpaged) && !MqttNativePagination.IsDocumentCollectionRead(unpaged) &&
                        !MqttNativeResourceRoute.HasNoFlags(unpaged) => readCoreCollection,
                    { Target.GroupType: not null } => checkDisabledAddress,
                    _ => null
                };
                if (prepare is not null)
                {
                    try { return (null, await prepare(native!, cancellationToken).ConfigureAwait(false)); }
                    catch (RegistryException exception)
                    {
                        var code = exception.Diagnostic.Code == "too_large" ||
                            exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal)
                            ? "limit_exceeded" : exception.Diagnostic.Code;
                        return (Error(code), null);
                    }
                }
                var nativeReply = readNative is null ? null :
                    await readNative(native!, cancellationToken).ConfigureAwait(false);
                return (nativeReply ?? Error("unsupported_operation"), null);
            }
            var (result, resourceType) = await read!(request, cancellationToken).ConfigureAwait(false);
            if (result.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("The MQTT short-read handler returned a non-object result.");
            }
            var reply = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WritePropertyName("result");
                result.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }, replyLimits);
            _ = MqttShortReadReply.Validate(reply.RootElement, request, resourceType);
            return (reply, null);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            return (Error("limit_exceeded"), null);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code is "unsupported_specversion" or
            "data_retrieval_error" or "unsupported_operation" or "bad_request" or "unknown_group_type" or "unknown_resource_type")
        {
            return (Error(exception.Diagnostic.Code), null);
        }
        catch (FederationException exception)
        {
            return (Error(exception.Code switch
            {
                FederationErrorCode.UnsupportedBinding => "unsupported_binding",
                FederationErrorCode.UnsupportedVersion => "unsupported_version",
                FederationErrorCode.UnsupportedOperation => "unsupported_operation",
                FederationErrorCode.NotFound => "not_found",
                FederationErrorCode.Ambiguous => "ambiguous",
                FederationErrorCode.PolicyDenied => "policy_denied",
                FederationErrorCode.IntegrityError => "integrity_error",
                FederationErrorCode.InvalidPackage => "invalid_package",
                FederationErrorCode.InconsistentSnapshot => "inconsistent_snapshot",
                FederationErrorCode.LimitExceeded => "limit_exceeded",
                FederationErrorCode.Unavailable => "unavailable",
                _ => throw new InvalidOperationException("Unrecognized Federation outcome.", exception)
            }), null);
        }

        RegistryJson Error(string code) => RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("error");
            writer.WriteString("code", code);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, replyLimits);
    }

    private static async ValueTask<RegistryJson?> ReadNativeAsync(MqttNativeRequest request,
        IFederationReadSource source, RegistryJsonLimits limits, Func<NativeRegistryContext, string> originLabel,
        bool modelReads, bool documentViewCollections, Uri? broker, Func<NativeRegistryContext, bool>? discloseRegistryUri,
        CancellationToken cancellationToken)
    {
        if (request.Target.GroupType is not null && source.Model is { } model)
        {
            // Model applicability precedes route support, even when this source is read-only.
            _ = request.ResolveAddress(model);
        }
        if (request.Surface is "model" or "modelsource" &&
            (request.Operation == "read" && MqttNativeResourceRoute.HasOnlyVersionNegotiation(request) ||
             modelReads && request.Operation == "options" && MqttNativeResourceRoute.HasNoFlags(request)))
        {
            return await ReadNativeModelAsync(request, source, limits, originLabel, discloseRegistryUri, cancellationToken)
                .ConfigureAwait(false);
        }
        if (request.Operation == "read" && request.Page is null && request.Surface is null or "capabilities" &&
            request.Target.Kind is not (RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or
                RegistryPathKind.VersionCollection) &&
            (MqttNativeResourceRoute.HasOnlyVersionNegotiation(request) || request.UsesDocumentProjection &&
                request.Flags.EnumerateObject().All(static flag => flag.Name is "doc" or "specversion")))
        {
            var operation = request.Surface ?? (request.DocumentView ? "document" : "entity");
            var (read, _) = await MqttShortReadSource.ReadAsync(source, new(operation, request.Target, null, null),
                limits, originLabel, cancellationToken, RequestedSpecVersion(request), request,
                broker, discloseRegistryUri).ConfigureAwait(false);
            return RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WritePropertyName("result");
                read.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }, limits);
        }
        if (!documentViewCollections || request.Page is not null || !MqttNativePagination.IsCollectionRead(request) ||
            !request.UsesDocumentProjection && broker is null ||
            request.Flags.ValueKind == JsonValueKind.Object &&
            request.Flags.EnumerateObject().Any(static flag => flag.Name is not ("doc" or "specversion")))
        {
            return null;
        }
        if (source.Model is null) { return null; }

        var (result, _) = await MqttShortReadSource.ReadAsync(source, new("collection", request.Target, null, null),
            limits, originLabel, cancellationToken, RequestedSpecVersion(request), request, broker, discloseRegistryUri).ConfigureAwait(false);
        return RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            foreach (var member in result.RootElement.EnumerateObject()) { member.WriteTo(writer); }
            writer.WriteStartArray("order");
            foreach (var member in result.RootElement.GetProperty("value").EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStringValue(member.Name);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, limits);
    }

    private static async ValueTask<RegistryJson> ReadNativeModelAsync(MqttNativeRequest request,
        IFederationReadSource source, RegistryJsonLimits limits, Func<NativeRegistryContext, string> originLabel,
        Func<NativeRegistryContext, bool>? discloseRegistryUri, CancellationToken cancellationToken)
    {
        if (request.Operation == "options")
        {
            return MqttNativeReadReply.CreateOptions(["read"], limits);
        }
        var evidence = MqttShortReadSource.CaptureSourceEvidence(source);
        var read = await source.ReadAsync(new(FederationOperation.Model, "/"), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        MqttShortReadSource.RequireSourceEvidence(source, evidence, read.Context, RequestedSpecVersion(request), "/");
        if (read.Document is not null || read.SelectedXid != "/")
        {
            throw FederationJson.Invalid("A native model read must return metadata for the selected Registry.");
        }
        if (!read.Metadata.TryGetProperty(request.Surface!, out var value))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "The selected model service is unavailable.");
        }
        FederationJson.RequireObject(value);
        var label = MqttShortReadSource.CacheOriginLabels(originLabel);
        return RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WritePropertyName("value");
            value.WriteTo(writer);
            MqttShortReadSource.WriteOrigin(writer, "origin", read.SelectedXid, evidence.Context, label,
                discloseRegistryUri?.Invoke(evidence.Context) != false);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, limits);
    }

    private static string? RequestedSpecVersion(MqttNativeRequest request) =>
        request.Flags.ValueKind == JsonValueKind.Object && request.Flags.TryGetProperty("specversion", out var version)
            ? version.GetString() : null;
}
