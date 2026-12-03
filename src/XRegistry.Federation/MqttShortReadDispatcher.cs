// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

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
        MqttVersionDeletion? versionDeletion = null, Uri? metadataBroker = null, MqttPaginationRoute? pagination = null)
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
        if (MqttEnvelope.ValidateRequest(publish, requestTopic) != MqttEnvelopeDisposition.Admitted ||
            !await authorizeReply(publish.ResponseTopic!, cancellationToken).ConfigureAwait(false))
        {
            return new(acknowledgment, null);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var available = MqttPublishPacket.ReplyPayloadLimit(publish.ResponseTopic!, maxReplyPacketBytes, replyLimits.MaxBytes);
        if (available < LimitError.Length)
        {
            return LimitFailure();
        }
        if (packet.Payload.Length > requestLimits.MaxBytes)
        {
            return ApplicationLimitFailure();
        }
        var jsonLimits = replyLimits with { MaxBytes = available };
        var capabilityProjection = versionDeletion?.EnableRegistryServiceReads == true
            ? new MqttCapabilityProjection(pagination is not null,
                enableNativeDocumentViewCollections || versionDeletion.GroupReadRoutesEnabled && metadataBroker is not null,
                versionDeletion.EnableModelSourceMutation, versionDeletion.EnableCapabilityMutations,
                versionDeletion.EnableCollectionMutations)
            : null;
        try
        {
            var result = await DispatchAdmittedAsync(packet.Payload, requestLimits, jsonLimits,
                ReadShort,
                cancellationToken, enableNativeModelReads || enableNativeDocumentViewCollections ? ReadNative : null,
                versionDeletion is null ? null : PrepareResourceRoute,
                pagination is null ? null : PrepareCollection, enableNativeDocumentViewCollections, versionDeletion)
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

        ValueTask<RegistryJson?> ReadNative(MqttNativeRequest request, CancellationToken token) =>
            ReadNativeAsync(request, source, jsonLimits, originLabel, enableNativeModelReads,
                enableNativeDocumentViewCollections, token);

        async ValueTask<(RegistryJson Result, RegistryResourceDefinition? ResourceType)> ReadShort(
            MqttShortReadRequest request, CancellationToken token)
        {
            var (result, resourceType) = await MqttShortReadSource.ReadAsync(source, request, jsonLimits, originLabel, token)
                .ConfigureAwait(false);
            if (capabilityProjection is null || request.Operation != "capabilities")
            {
                return (result, resourceType);
            }
            var enabled = capabilityProjection.Project(
                RegistryJson.FromElement(result.RootElement.GetProperty("value"), jsonLimits), offered: false, jsonLimits);
            return (RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var member in result.RootElement.EnumerateObject())
                {
                    if (member.Name == "value")
                    {
                        writer.WritePropertyName(member.Name);
                        enabled.RootElement.WriteTo(writer);
                    }
                    else { member.WriteTo(writer); }
                }
                writer.WriteEndObject();
            }, jsonLimits), resourceType);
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
                        publish.Topic, capabilityProjection, jsonLimits, token).ConfigureAwait(false);
                return MqttPublishPacket.EncodeReply(publish, replyPacketIdentifier, replyExpiry, "200",
                    Encoding.UTF8.GetBytes(json.RootElement.GetRawText()), maxReplyPacketBytes);
            }
            return await MqttNativeResourceRoute.ExecuteAsync(versionDeletion, caller,
                request, metadataBroker ?? throw new InvalidOperationException("The selected MQTT broker is required."),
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

        MqttShortReadExchange LimitFailure()
        {
            try
            {
                return new(acknowledgment, MqttPublishPacket.EncodeReply(publish, replyPacketIdentifier,
                    replyExpiry, "500", [], maxReplyPacketBytes), ReplyLimitExceeded: true);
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
        Func<MqttShortReadRequest, CancellationToken, ValueTask<(RegistryJson Result, RegistryResourceDefinition? ResourceType)>> read,
        CancellationToken cancellationToken,
        Func<MqttNativeRequest, CancellationToken, ValueTask<RegistryJson?>>? readNative = null,
        Func<MqttNativeRequest, CancellationToken, ValueTask<byte[]?>>? resourceRoute = null,
        Func<MqttNativeRequest, CancellationToken, ValueTask<byte[]?>>? readCoreCollection = null,
        bool enableUnpagedCoreCollections = false, MqttVersionDeletion? versionConfiguration = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MqttShortReadRequest? request;
        MqttNativeRequest? native;
        try
        {
            request = MqttShortReadRequest.ParseForDispatch(payload, requestLimits, out native);
        }
        catch (RegistryException exception)
        {
            return (Error(exception.Diagnostic.Code), null);
        }

        try
        {
            if (request is null)
            {
                var prepare = native switch
                {
                    { Operation: "delete", Target.Kind: RegistryPathKind.Version } or
                    { Operation: "options", Target.Kind: RegistryPathKind.Version, DocumentView: false } => resourceRoute,
                    { Operation: "options", Target.Kind: RegistryPathKind.Version } when versionConfiguration?.EnableDocumentReads == true => resourceRoute,
                    { Operation: "read", Target.Kind: RegistryPathKind.Version }
                        when versionConfiguration is { EnableMetadataReads: true } or { EnableDocumentReads: true } => resourceRoute,
                    { Operation: "replace" or "update", Target.Kind: RegistryPathKind.Version, DocumentView: false }
                        when versionConfiguration is { MetadataWritesEnabled: true } or { DocumentMetadataWritesEnabled: true } => resourceRoute,
                    { Operation: "replace", Target.Kind: RegistryPathKind.Version, DocumentView: true }
                        when versionConfiguration?.DocumentWritesEnabled == true => resourceRoute,
                    { Operation: "process", Target.Kind: RegistryPathKind.Resource }
                        when versionConfiguration is { EnableResourceProcess: true, EnableResourceReads: true } => resourceRoute,
                    { Operation: "replace" or "update" or "delete", Target.Kind: RegistryPathKind.Resource }
                        when versionConfiguration is { EnableResourceMutations: true, EnableResourceReads: true } => resourceRoute,
                    { Operation: "replace" or "update", Target.Kind: RegistryPathKind.Meta }
                        when versionConfiguration is { EnableMetaMutations: true, EnableResourceReads: true } => resourceRoute,
                    { Operation: "replace" or "update" or "process" or "delete", Target.Kind: RegistryPathKind.Group }
                        when versionConfiguration is { EnableGroupMutations: true, EnableGroupReads: true } => resourceRoute,
                    { Operation: "replace" or "update" or "process", Target.Kind: RegistryPathKind.Registry, Surface: null }
                        when versionConfiguration is { EnableRegistryMutations: true, EnableRegistryReads: true } => resourceRoute,
                    { Operation: "replace", Target.Kind: RegistryPathKind.Registry, Surface: "modelsource" }
                        when versionConfiguration is { EnableModelSourceMutation: true, EnableRegistryServiceReads: true } => resourceRoute,
                    { Operation: "replace" or "update", Target.Kind: RegistryPathKind.Registry, Surface: "capabilities" }
                        when versionConfiguration is { EnableCapabilityMutations: true, EnableRegistryServiceReads: true } => resourceRoute,
                    {
                        Operation: "update" or "process" or "delete", Target.Kind: RegistryPathKind.GroupCollection or
                        RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection
                    }
                        when versionConfiguration is { EnableCollectionMutations: true, GroupReadRoutesEnabled: true } => resourceRoute,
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
            var (result, resourceType) = await read(request, cancellationToken).ConfigureAwait(false);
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
        catch (RegistryException exception) when (exception.Diagnostic.Code == "unsupported_specversion")
        {
            return (Error("unsupported_specversion"), null);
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
        bool modelReads, bool documentViewCollections, CancellationToken cancellationToken)
    {
        if (modelReads && request.Surface == "model" &&
            (request.Operation == "read" && MqttNativeResourceRoute.HasOnlyVersionNegotiation(request) ||
             request.Operation == "options" && MqttNativeResourceRoute.HasNoFlags(request)))
        {
            return await ReadNativeModelAsync(request, source, limits, originLabel, cancellationToken).ConfigureAwait(false);
        }
        if (!documentViewCollections || request.Page is not null || !MqttNativePagination.IsDocumentCollectionRead(request) ||
            request.Flags.EnumerateObject().Any(static flag => flag.Name is not ("doc" or "specversion")))
        {
            return null;
        }
        if (source.Model is null) { return null; }

        var (result, _) = await MqttShortReadSource.ReadAsync(source, new("collection", request.Target, null, null),
            limits, originLabel, cancellationToken, RequestedSpecVersion(request)).ConfigureAwait(false);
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
        CancellationToken cancellationToken)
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
        var value = FederationJson.Required(read.Metadata, "model");
        FederationJson.RequireObject(value);
        var label = MqttShortReadSource.CacheOriginLabels(originLabel);
        return RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WritePropertyName("value");
            value.WriteTo(writer);
            MqttShortReadSource.WriteOrigin(writer, "origin", read.SelectedXid, evidence.Context, label);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, limits);
    }

    private static string? RequestedSpecVersion(MqttNativeRequest request) =>
        request.Flags.ValueKind == JsonValueKind.Object && request.Flags.TryGetProperty("specversion", out var version)
            ? version.GetString() : null;
}
