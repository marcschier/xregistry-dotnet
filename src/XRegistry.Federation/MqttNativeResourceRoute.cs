// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using XRegistry.Server;

namespace XRegistry.Federation;

internal static class MqttNativeResourceRoute
{
    private static readonly JsonElement s_null = RegistryJson.Parse("null").RootElement;

    // The host must authenticate the caller, preauthorize the Response Topic and make the configured
    // MQTT metadata addresses retrievable before enabling this bridge.
    internal static async ValueTask<byte[]> ExecuteAsync(MqttVersionDeletion configuration, ClaimsPrincipal caller,
        MqttNativeRequest request, Uri? metadataBroker, MqttPublishProperties envelope, ushort replyIdentifier,
        uint expiry, int maxPacketBytes, RegistryJsonLimits limits, CancellationToken cancellationToken,
        MqttCapabilityProjection? capabilityProjection = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        cancellationToken.ThrowIfCancellationRequested();
        var engine = configuration.Engine;
        if (!caller.Identities.Any(static identity => identity.IsAuthenticated))
        {
            throw Error("policy_denied", "A native MQTT mutation requires an authenticated caller.");
        }
        var resourceTarget = request.Target.Kind == RegistryPathKind.Resource;
        var metaTarget = request.Target.Kind == RegistryPathKind.Meta && request.Operation is "replace" or "update";
        var collectionTarget = IsCollection(request.Target.Kind);
        var ownerTarget = collectionTarget || request.Target.Kind is RegistryPathKind.Registry or RegistryPathKind.Group;
        var processingResource = resourceTarget && request.Operation == "upsert";
        var replacingModelSource = request is { Target.Kind: RegistryPathKind.Registry, Surface: "modelsource", Operation: "replace" };
        var mutatingCapabilities = request is { Target.Kind: RegistryPathKind.Registry, Surface: "capabilities", Operation: "replace" or "update" };
        var serviceMutation = replacingModelSource || mutatingCapabilities;
        if (!(ownerTarget || resourceTarget || metaTarget || request.Target.Kind == RegistryPathKind.Version && request.Operation != "upsert") ||
            request.Surface is not null && !serviceMutation || request.DocumentView && request.Operation is not ("replace" or "upsert") ||
            MqttEnvelope.ValidateRequest(envelope, envelope.Topic, envelope.ContentType is null) != MqttEnvelopeDisposition.Admitted)
        {
            throw Error("unsupported_operation", "The requested native entity address does not support this mutation.");
        }
        var action = request.Operation switch
        {
            "replace" => RegistryAction.Replace,
            "update" => RegistryAction.Patch,
            "upsert" => RegistryAction.Post,
            "delete" => RegistryAction.Delete,
            _ => throw Error("unsupported_operation", "This native MQTT mutation is not supported.")
        };
        var (parameters, inlinePaths, filterGroups) = CoreFlags(request, cancellationToken);
        var preparationContext = new RegistryOperationContext(caller);
        var path = serviceMutation ? ReadPath(request) :
            await engine.ResolvePathAsync(action, request.AuthoredTarget, preparationContext, cancellationToken).ConfigureAwait(false);
        var route = await engine.DescribeAsync(action, path, preparationContext, parameters, cancellationToken)
            .ConfigureAwait(false);
        var resource = route.ResourceDefinition;
        request.ValidateDocumentAddress(resource);
        var enabled = replacingModelSource ? configuration.EnableModelSourceMutation && configuration.EnableRegistryServiceReads
            : mutatingCapabilities ? capabilityProjection?.HasCapabilityMutations == true && configuration.EnableCapabilityMutations &&
                configuration.EnableRegistryServiceReads
            : ownerTarget ? SupportsOwnerMutation(configuration, path.Kind) : resource is not null && SupportsMutation(resource.HasDocument);
        if (!enabled || metadataBroker is null)
        {
            throw Error("unsupported_operation", "The destination does not expose this native entity operation.");
        }
        if (resource?.HasDocument == true && !metaTarget && !request.DocumentView && action != RegistryAction.Delete)
        {
            route = await engine.DescribeAsync(action, Details(path), preparationContext, parameters, cancellationToken)
                .ConfigureAwait(false);
            if (route.ResourceDefinition is not { HasDocument: true })
            {
                throw Error("unsupported_operation", "The selected Version type changed while describing its metadata address.");
            }
        }
        if (!route.AllowedActions.Contains(action))
        {
            throw Error("unsupported_operation", "The destination does not expose this native entity operation.");
        }
        if (path.Kind == RegistryPathKind.Registry && action is RegistryAction.Replace or RegistryAction.Patch &&
            (request.Body.TryGetProperty("capabilities", out _) || request.Body.TryGetProperty("modelsource", out _)))
        {
            throw Error("unsupported_operation", "Registry-root mutations cannot modify native service metadata.");
        }
        var (body, bytes, contentType) = request.DocumentView
            ? ReadDocumentInput(request.Body, resource!.Singular, engine.Limits.MaxDocumentBytes, limits)
            : (mutatingCapabilities ? capabilityProjection!.PrepareMutation(request.Body, limits)
                : ReadMutationMetadata(request, limits, cancellationToken), null, null);
        using var documentStream = bytes is null ? null : new MemoryStream(bytes, writable: false);
        byte[]? frame = null;
        var context = new RegistryOperationContext(caller)
        {
            RequireAbsoluteDocumentRedirect = request.DocumentView,
            Base64InlineNullBytes = true,
            SeparateDocumentResponse = request.DocumentView,
            EncodeReadNavigation = target => MqttNavigationAddress.EncodeMetadataRead(metadataBroker, request.TopicBase ?? envelope.Topic, target),
            EncodeDocumentNavigation = target => MqttNavigationAddress.EncodeRead(metadataBroker,
                request.TopicBase ?? envelope.Topic, target.PathWithoutView, null, true),
            ProjectReadCapabilities = !mutatingCapabilities || capabilityProjection is null ? null :
                (profile, offered) => capabilityProjection.Project(profile, offered, limits),
            PrepareResponseAsync = async (candidate, token) =>
            {
                token.ThrowIfCancellationRequested();
                var resultKind = processingResource ? RegistryPathKind.Version : path.Kind;
                if (candidate.Path.Kind != resultKind)
                {
                    throw Error("unsupported_operation", "The operation did not select a retrievable Resource or Version.");
                }
                var topicBase = request.TopicBase ?? envelope.Topic;
                var location = candidate.Kind == RegistryResultKind.Created ? Location(candidate.Location, metadataBroker, topicBase) : null;
                var contentLocation = Location(candidate.ContentLocation, metadataBroker, topicBase);
                if (processingResource) { location = contentLocation; }
                if (collectionTarget && (location is not null || contentLocation is not null) ||
                    location is not null && location.Kind != resultKind ||
                    contentLocation is { Kind: not RegistryPathKind.Version })
                {
                    throw Error("unsupported_operation", "The mutation requires navigation outside the supported read routes.");
                }
                var value = s_null;
                if (action != RegistryAction.Delete)
                {
                    var metadata = candidate.Metadata?.RootElement ??
                        throw Error("unsupported_operation", "The engine did not prepare native mutation metadata.");
                    if (collectionTarget || serviceMutation)
                    {
                        value = metadata;
                    }
                    else
                    {
                        var locator = request.DocumentView && request.Body.GetProperty("document").TryGetProperty("url", out var url)
                            ? url.GetString() : null;
                        var document = await ReadDocumentResultAsync(candidate, request.DocumentView, limits, token, locator)
                            .ConfigureAwait(false);
                        value = RegistryJson.Create(writer =>
                            WriteValue(writer, metadata, resource?.Singular, document, token), limits).RootElement;
                    }
                }
                frame = MqttNativeMutationReply.Prepare(request, new(value,
                    location is not null, contentLocation is not null, location, contentLocation),
                    metadataBroker, envelope, replyIdentifier, expiry, maxPacketBytes, limits, candidate.CorrelationId);
            }
        };
        await engine.ExecuteAsync(new(action, route.Path)
        {
            Metadata = body,
            Document = documentStream,
            ContentType = contentType,
            Parameters = parameters,
            InlinePaths = inlinePaths,
            FilterGroups = filterGroups,
            RequireEnabledFlags = true,
            ExpectedModelRevision = route.ModelRevision
        }, context, cancellationToken).ConfigureAwait(false);
        // Core only returns after committing the prepared candidate. Do not synthesize a reply after an exception.
        return frame ?? throw new InvalidOperationException("The committed mutation did not prepare an MQTT frame.");

        bool SupportsMutation(bool hasDocument)
        {
            if (metaTarget)
            {
                return configuration.EnableMetaMutations && configuration.EnableResourceReads && !request.DocumentView &&
                    (hasDocument ? configuration.EnableDocumentReads : configuration.EnableMetadataReads);
            }
            if (resourceTarget)
            {
                return (processingResource ? configuration.EnableResourceUpsert : configuration.EnableResourceMutations) &&
                    configuration.EnableResourceReads &&
                    (hasDocument ? configuration.EnableDocumentReads : !request.DocumentView && configuration.EnableMetadataReads);
            }
            return request.DocumentView ? hasDocument && configuration.DocumentWritesEnabled
                : hasDocument ? configuration.DocumentMetadataWritesEnabled
                    : action == RegistryAction.Delete || configuration.MetadataWritesEnabled;
        }
    }

    internal static async ValueTask<RegistryJson> DescribeAsync(MqttVersionDeletion configuration, ClaimsPrincipal caller,
        MqttNativeRequest request, RegistryJsonLimits limits,
        CancellationToken cancellationToken)
    {
        RequireAuthenticatedCaller(caller);
        if (request.Operation != "options")
        {
            throw Error("unsupported_operation", "A native options request is required.");
        }

        var (parameters, _, _) = CoreFlags(request, cancellationToken);
        var route = await configuration.Engine.DescribeAsync(RegistryAction.Options, ReadPath(request), new(caller),
            parameters, cancellationToken)
            .ConfigureAwait(false);
        request.ValidateDocumentAddress(route.ResourceDefinition);
        RequireReadRoute(configuration, request);
        if (IsOwnerRead(request.Target.Kind))
        {
            if (!route.AllowedActions.Contains(RegistryAction.Read))
            {
                throw Error("unsupported_operation", "The destination does not expose a native read at this Registry or Group address.");
            }
            if (request.Surface is null && SupportsOwnerMutation(configuration, request.Target.Kind))
            {
                return DescribeOwnerOperations(route, limits);
            }
            if (request.Surface == "modelsource" && configuration.EnableModelSourceMutation &&
                route.AllowedActions.Contains(RegistryAction.Replace))
            {
                return MqttNativeReadReply.CreateOptions(["read", "replace"], limits);
            }
            if (request.Surface == "capabilities" && configuration.EnableCapabilityMutations)
            {
                var serviceOperations = new List<string> { "read" };
                AddMetadataMutations(serviceOperations, route);
                return MqttNativeReadReply.CreateOptions(serviceOperations, limits);
            }
            return MqttNativeReadReply.CreateOptions(["read"], limits);
        }
        if (request.Target.Kind != RegistryPathKind.Version)
        {
            if (route.ResourceDefinition is not { } resource || !ReadEnabled(configuration, resource) ||
                request.DocumentView && !resource.HasDocument ||
                !route.AllowedActions.Contains(RegistryAction.Read))
            {
                throw Error("unsupported_operation", "The destination does not expose a native read at this Resource address.");
            }
            if (request.Target.Kind != RegistryPathKind.Resource)
            {
                if (request.Target.Kind == RegistryPathKind.VersionCollection && SupportsOwnerMutation(configuration, request.Target.Kind))
                {
                    return DescribeOwnerOperations(route, limits);
                }
                if (request.Target.Kind == RegistryPathKind.Meta && configuration.EnableMetaMutations)
                {
                    var metaOperations = new List<string> { "read" };
                    AddMetadataMutations(metaOperations, route);
                    return MqttNativeReadReply.CreateOptions(metaOperations, limits);
                }
                return MqttNativeReadReply.CreateOptions(["read"], limits);
            }
            var resourceOperations = new List<string> { "read" };
            if (configuration.EnableResourceUpsert && route.AllowedActions.Contains(RegistryAction.Post))
            {
                resourceOperations.Add("upsert");
            }
            if (configuration.EnableResourceMutations)
            {
                if (request.DocumentView)
                {
                    if (route.AllowedActions.Contains(RegistryAction.Replace)) { resourceOperations.Add("replace"); }
                }
                else
                {
                    if (resource.HasDocument)
                    {
                        route = await configuration.Engine.DescribeAsync(RegistryAction.Options,
                            Details(request.Target), new(caller), cancellationToken).ConfigureAwait(false);
                        if (route.ResourceDefinition is not { HasDocument: true })
                        {
                            throw Error("unsupported_operation", "The selected Resource type changed while describing its metadata address.");
                        }
                    }
                    AddMetadataMutations(resourceOperations, route);
                }
            }
            return MqttNativeReadReply.CreateOptions(resourceOperations, limits);
        }
        var operations = new List<string>(4);
        if (route.ResourceDefinition is { HasDocument: true })
        {
            if (configuration.EnableDocumentReads && route.AllowedActions.Contains(RegistryAction.Read)) { operations.Add("read"); }
            if (request.DocumentView && configuration.DocumentWritesEnabled && route.AllowedActions.Contains(RegistryAction.Replace))
            {
                operations.Add("replace");
            }
            if (!request.DocumentView && configuration.DocumentMetadataWritesEnabled)
            {
                var metadata = await configuration.Engine.DescribeAsync(RegistryAction.Options,
                    Details(request.Target), new(caller), cancellationToken).ConfigureAwait(false);
                if (metadata.ResourceDefinition is not { HasDocument: true })
                {
                    throw Error("unsupported_operation", "The selected Version type changed while describing its metadata address.");
                }
                AddMetadataMutations(operations, metadata);
            }
        }
        else if (route.ResourceDefinition is { HasDocument: false } && !request.DocumentView)
        {
            if (configuration.EnableMetadataReads && route.AllowedActions.Contains(RegistryAction.Read)) { operations.Add("read"); }
            if (configuration.MetadataWritesEnabled)
            {
                AddMetadataMutations(operations, route);
            }
            else if (route.AllowedActions.Contains(RegistryAction.Delete))
            {
                operations.Add("delete");
            }
        }
        if (operations.Count == 0)
        {
            throw Error("unsupported_operation", "The destination does not expose a native operation at this Version address.");
        }
        return MqttNativeReadReply.CreateOptions(operations, limits);
    }

    private static RegistryJson DescribeOwnerOperations(RegistryRouteDescription route, RegistryJsonLimits limits)
    {
        var operations = new List<string> { "read" };
        AddMetadataMutations(operations, route);
        if (route.AllowedActions.Contains(RegistryAction.Post)) { operations.Add("upsert"); }
        return MqttNativeReadReply.CreateOptions(operations, limits);
    }

    private static void AddMetadataMutations(List<string> operations, RegistryRouteDescription route)
    {
        if (route.AllowedActions.Contains(RegistryAction.Delete)) { operations.Add("delete"); }
        if (route.AllowedActions.Contains(RegistryAction.Replace)) { operations.Add("replace"); }
        if (route.AllowedActions.Contains(RegistryAction.Patch)) { operations.Add("update"); }
    }

    internal static async ValueTask<RegistryJson> ReadAsync(MqttVersionDeletion configuration, ClaimsPrincipal caller,
        MqttNativeRequest request, Uri broker, string requestTopic, MqttCapabilityProjection? capabilityProjection,
        RegistryJsonLimits limits, CancellationToken cancellationToken)
    {
        RequireAuthenticatedCaller(caller);
        RequireReadRoute(configuration, request);
        if (request.Operation != "read")
        {
            throw Error("unsupported_operation", "The request is not a native Resource or Version read.");
        }
        var (parameters, inlinePaths, filterGroups) = CoreFlags(request, cancellationToken);
        var context = new RegistryOperationContext(caller)
        {
            RequireAbsoluteDocumentRedirect = true,
            Base64InlineNullBytes = true,
            SeparateDocumentResponse = request.DocumentView,
            EncodeReadNavigation = target => MqttNavigationAddress.EncodeMetadataRead(broker, requestTopic, target),
            EncodeDocumentNavigation = target => MqttNavigationAddress.EncodeRead(broker, requestTopic, target.PathWithoutView, null, true),
            ProjectReadCapabilities = capabilityProjection is null ? null :
                (profile, offered) => capabilityProjection.Project(profile, offered, limits)
        };
        var route = await configuration.Engine.DescribeAsync(RegistryAction.Read, ReadPath(request), context, cancellationToken)
            .ConfigureAwait(false);
        var resource = route.ResourceDefinition;
        if (!route.AllowedActions.Contains(RegistryAction.Read) ||
            !IsOwnerRead(request.Target.Kind) && (resource is null || !ReadEnabled(configuration, resource)))
        {
            throw Error("unsupported_operation", "The destination does not expose this native Resource or Version read.");
        }
        var hasDocument = resource?.HasDocument == true;
        var documentView = hasDocument && request.DocumentView;
        var path = hasDocument && !documentView && route.Path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version
            ? Details(route.Path) : route.Path;
        var result = await configuration.Engine.ExecuteAsync(new(RegistryAction.Read, path)
        {
            ExpectedModelRevision = route.ModelRevision,
            RequireExplicitPageLimit = true,
            RequireEnabledFlags = true,
            Parameters = parameters,
            InlinePaths = inlinePaths,
            FilterGroups = filterGroups
        }, context, cancellationToken).ConfigureAwait(false);
        var metadata = result.Metadata?.RootElement ??
            throw new InvalidOperationException("A Core Resource or Version read must return metadata.");
        if (IsCollection(path.Kind))
        {
            return RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartObject("result");
                writer.WriteStartObject("value");
                foreach (var member in metadata.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WritePropertyName(member.Name);
                    WriteMetadata(writer, member.Value, null, cancellationToken);
                }
                writer.WriteEndObject();
                writer.WriteStartArray("order");
                foreach (var member in metadata.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteStringValue(member.Name);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, limits);
        }
        var document = await ReadDocumentResultAsync(result, documentView, limits, cancellationToken).ConfigureAwait(false);
        return RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WritePropertyName("value");
            if (IsRegistryService(request)) { metadata.WriteTo(writer); }
            else { WriteValue(writer, metadata, resource?.Singular, document, cancellationToken); }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, limits);
    }

    private static RegistryJson? ReadMutationMetadata(MqttNativeRequest request, RegistryJsonLimits limits,
        CancellationToken cancellationToken)
    {
        if (request.Body.ValueKind == JsonValueKind.Undefined) { return null; }
        if (request is not { Operation: "delete", Target.Kind: RegistryPathKind.ResourceCollection })
        {
            return RegistryJson.FromElement(request.Body, limits);
        }

        // When both are present Core compares only the Resource Meta epoch.
        return RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            foreach (var member in request.Body.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStartObject(member.Name);
                if (member.Value.TryGetProperty("meta", out var meta))
                {
                    writer.WritePropertyName("meta");
                    meta.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }, limits);
    }

    private static (RegistryJson Metadata, byte[]? Bytes, string? ContentType) ReadDocumentInput(JsonElement body,
        string documentAttribute, int maxDocumentBytes, RegistryJsonLimits limits)
    {
        var input = body.GetProperty("document");
        var contentType = input.TryGetProperty("contenttype", out var mediaType) ? mediaType.GetString() : null;
        var urlAttribute = documentAttribute + "url";
        var metadata = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            if (body.TryGetProperty("metadata", out var supplied))
            {
                foreach (var member in supplied.EnumerateObject())
                {
                    member.WriteTo(writer);
                }
            }
            if (input.TryGetProperty("url", out var url))
            {
                writer.WriteString(urlAttribute, url.GetString());
            }
            writer.WriteEndObject();
        }, limits);
        if (!input.TryGetProperty("base64", out var base64))
        {
            return (metadata, null, contentType);
        }
        var text = base64.GetString()!;
        var padding = text.EndsWith("==", StringComparison.Ordinal) ? 2 : text.EndsWith('=') ? 1 : 0;
        if (3L * (text.Length / 4) - padding > maxDocumentBytes)
        {
            throw Error("too_large", "The Document exceeds its byte limit.");
        }
        return (metadata, Convert.FromBase64String(text), contentType);
    }

    private static async ValueTask<DocumentValue?> ReadDocumentResultAsync(RegistryResult result, bool documentView,
        RegistryJsonLimits limits, CancellationToken cancellationToken, string? submittedLocator = null)
    {
        if (result.IsDocument != documentView)
        {
            throw new InvalidOperationException("Core returned the wrong representation for the selected Version view.");
        }
        if (!documentView) { return null; }
        if (result.Document is { } document)
        {
            if (4 * ((document.Length + 2L) / 3) > limits.MaxBytes)
            {
                throw Error("too_large", "The Base64 Document cannot fit in the MQTT reply.");
            }
            var bytes = new byte[document.Length];
            using var stream = document.OpenRead();
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return new(bytes, null, result.ContentType);
        }
        // Core writes validate the authored locator, but Location on creation addresses the new entity.
        var redirect = submittedLocator ?? result.AuthoredDocumentRedirect ?? result.Location?.AbsoluteUri ??
            throw new InvalidOperationException("A Core Document result must contain bytes or a redirect.");
        if (!MqttNativeReadReply.IsDocumentUrl(redirect))
        {
            throw Error("unsupported_operation", "The selected Document redirect cannot be represented in MQTT.");
        }
        return new(null, redirect, result.ContentType);
    }

    private sealed record DocumentValue(byte[]? Bytes, string? Reference, string? ContentType);

    private static void WriteValue(Utf8JsonWriter writer, JsonElement metadata, string? documentAttribute,
        DocumentValue? document, CancellationToken cancellationToken)
    {
        if (document is null)
        {
            WriteMetadata(writer, metadata, null, cancellationToken);
            return;
        }
        if (document.Bytes is not null && !MqttShortReadReply.CompatibleDocumentTypes(document.ContentType,
            MqttShortReadReply.DocumentContentType(metadata)))
        {
            throw Error("unsupported_operation", "The selected Document and its metadata do not agree on a valid media type.");
        }
        writer.WriteStartObject();
        writer.WriteStartObject("document");
        if (document.Bytes is { } bytes) { writer.WriteBase64String("base64", bytes); }
        else { writer.WriteString("url", document.Reference); }
        if (document.ContentType is { } mediaType) { writer.WriteString("contenttype", mediaType); }
        writer.WriteEndObject();
        writer.WritePropertyName("metadata");
        WriteMetadata(writer, metadata, documentAttribute, cancellationToken);
        writer.WriteEndObject();
    }

    internal static void WriteMetadata(Utf8JsonWriter writer, JsonElement metadata, string? documentAttribute,
        CancellationToken cancellationToken)
    {
        var binaryAttribute = documentAttribute is null ? null : documentAttribute + "base64";
        var urlAttribute = documentAttribute is null ? null : documentAttribute + "url";
        writer.WriteStartObject();
        foreach (var member in metadata.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member.Name != "shortself" && member.Name != documentAttribute &&
                member.Name != binaryAttribute && member.Name != urlAttribute)
            {
                member.WriteTo(writer);
            }
        }
        writer.WriteEndObject();
    }

    internal static bool HasNoFlags(MqttNativeRequest request) =>
        request.Flags.ValueKind == JsonValueKind.Undefined || !request.Flags.EnumerateObject().Any();

    internal static bool HasOnlyVersionNegotiation(MqttNativeRequest request) =>
        HasNoFlags(request) || !request.Flags.EnumerateObject().Any(static flag => flag.Name != "specversion");

    internal static void RequireAuthenticatedCaller(ClaimsPrincipal caller)
    {
        if (!caller.Identities.Any(static identity => identity.IsAuthenticated))
        {
            throw Error("policy_denied", "The native MQTT Resource route requires an authenticated caller.");
        }
    }

    private static void RequireReadRoute(MqttVersionDeletion configuration, MqttNativeRequest request)
    {
        var groupReads = configuration.GroupReadRoutesEnabled;
        var registry = request.Target.Kind == RegistryPathKind.Registry;
        var service = IsRegistryService(request);
        var supported = request.Target.Kind switch
        {
            RegistryPathKind.Version => true,
            RegistryPathKind.Resource or RegistryPathKind.Meta or RegistryPathKind.VersionCollection => configuration.EnableResourceReads,
            RegistryPathKind.Registry => groupReads && configuration.EnableRegistryReads &&
                (!service || configuration.EnableRegistryServiceReads),
            _ => IsOwnerRead(request.Target.Kind) && groupReads
        };
        if (!supported || request.Page is not null ||
            (!service && (registry ? request.Surface is not (null or "export") : request.Surface is not null)) ||
            (request.Operation == "options" || service || IsCollection(request.Target.Kind)) &&
                !HasOnlyVersionNegotiation(request))
        {
            throw Error("unsupported_operation", "This native route does not support the requested read or options.");
        }
    }

    private static bool ReadEnabled(MqttVersionDeletion configuration, RegistryResourceDefinition resource) =>
        resource.HasDocument ? configuration.EnableDocumentReads : configuration.EnableMetadataReads;

    private static bool IsOwnerRead(RegistryPathKind kind) =>
        kind is RegistryPathKind.Registry or RegistryPathKind.Group or RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection;

    private static bool SupportsOwnerMutation(MqttVersionDeletion configuration, RegistryPathKind kind) => kind switch
    {
        RegistryPathKind.Registry => configuration.GroupReadRoutesEnabled && configuration.EnableRegistryReads && configuration.EnableRegistryMutations,
        RegistryPathKind.Group => configuration.GroupReadRoutesEnabled && configuration.EnableGroupMutations,
        _ => IsCollection(kind) && configuration.GroupReadRoutesEnabled && configuration.EnableCollectionMutations
    };

    private static bool IsCollection(RegistryPathKind kind) =>
        kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection;

    internal static bool IsRegistryService(MqttNativeRequest request) =>
        request.Target.Kind == RegistryPathKind.Registry &&
        request.Surface is "model" or "modelsource" or "capabilities" or "capabilitiesoffered" or "discovery";

    private static RegistryPath ReadPath(MqttNativeRequest request) => request.Surface switch
    {
        "discovery" => RegistryPath.Parse("/.xregistry"),
        "export" or "model" or "modelsource" or "capabilities" or "capabilitiesoffered" => RegistryPath.Parse("/" + request.Surface),
        _ => request.Target
    };

    private static (IReadOnlyList<KeyValuePair<string, string?>> Parameters, IReadOnlyList<string> InlinePaths,
        IReadOnlyList<IReadOnlyList<string>> FilterGroups) CoreFlags(
        MqttNativeRequest request, CancellationToken cancellationToken)
    {
        if (HasNoFlags(request)) { return ([], [], []); }
        var parameters = new List<KeyValuePair<string, string?>>();
        var inline = new List<string>();
        var filters = new List<IReadOnlyList<string>>();
        foreach (var flag in request.Flags.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (flag.Name)
            {
                case "doc" or "binary" or "collections":
                    parameters.Add(new(flag.Name, null));
                    break;
                case "epoch":
                    parameters.Add(new(flag.Name, flag.Value.GetRawText()));
                    break;
                case "sort" or "specversion" or "setdefaultversionid":
                    parameters.Add(new(flag.Name, flag.Value.GetString() ?? "null"));
                    break;
                case "ignore":
                    foreach (var item in flag.Value.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var value = item.GetString()!;
                        if (value.Contains(',', StringComparison.Ordinal))
                        {
                            throw Error("bad_ignore", "A native ignore array entry must identify one Core ignore value.");
                        }
                        parameters.Add(new(flag.Name, value));
                    }
                    break;
                case "inline":
                    foreach (var path in flag.Value.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        inline.Add(path.GetString()!);
                    }
                    break;
                case "filter":
                    foreach (var group in flag.Value.EnumerateArray())
                    {
                        var conjunction = new List<string>();
                        foreach (var expression in group.EnumerateArray())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            conjunction.Add(expression.GetString()!);
                        }
                        filters.Add(conjunction);
                    }
                    break;
                default:
                    throw Error("unsupported_operation", "This native operation does not support the requested flag.");
            }
        }
        return (parameters, inline, filters);
    }

    private static RegistryPath Details(RegistryPath path) => RegistryPath.Parse(path.ToXid() + "$details");

    private static RegistryPath? Location(Uri? location, Uri broker, string topicBase)
    {
        if (location is null) { return null; }
        var address = MqttNavigationAddress.Parse(location.OriginalString, topicBase);
        if (address.Broker != broker || address.Read.Surface is not null || address.Read.DocumentView)
        {
            throw Error("unsupported_operation", "Creation navigation is outside the configured Registry root.");
        }
        return address.Read.Target;
    }

    private static RegistryException Error(string code, string message) => new(new(code, "", message));
}
