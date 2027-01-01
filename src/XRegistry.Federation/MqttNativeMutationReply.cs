// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

internal sealed record MqttNativeMutationResult(JsonElement Value, bool EntityCreated, bool VersionCreated,
    RegistryPath? EntityLocation = null, RegistryPath? VersionLocation = null);

internal static class MqttNativeMutationReply
{
    internal static MqttVersionDeletionOutcome ParseDelete(ReadOnlySpan<byte> payload, RegistryJsonLimits limits,
        Action<JsonElement>? validateResult = null)
    {
        var (result, error) = ReadDeleteReply(payload, limits);
        if (result.ValueKind != JsonValueKind.Undefined) { validateResult?.Invoke(result); }
        return new("200", result.ValueKind != JsonValueKind.Undefined, error);
    }

    private static (JsonElement Result, JsonElement Error) ReadDeleteReply(ReadOnlySpan<byte> payload,
        RegistryJsonLimits limits)
    {
        var root = RegistryJson.Parse(payload, limits).RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
        {
            throw InvalidDelete();
        }
        if (root.TryGetProperty("error", out var error))
        {
            MqttShortReadReply.ValidateError(error);
            return (default, error);
        }
        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
            result.EnumerateObject().Any(static item => item.Name is not ("value" or "origin")) ||
            !result.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Null)
        {
            throw InvalidDelete();
        }
        if (result.TryGetProperty("origin", out var origin))
        {
            _ = MqttShortReadReply.Origin(origin);
        }
        return (result, default);
    }

    internal static MqttVersionMetadataMutationOutcome ParseMetadataWrite(ReadOnlySpan<byte> payload,
        RegistryPath target, RegistryJsonLimits limits, bool documentProjection = false)
    {
        var (result, error, _) = ParseVersionWrite(payload, target, limits, documentView: false,
            documentProjection: documentProjection);
        return new("200", result, error);
    }

    internal static MqttVersionDocumentMutationOutcome ParseDocumentWrite(ReadOnlySpan<byte> payload,
        RegistryPath target, RegistryJsonLimits limits, bool documentProjection = false)
    {
        var (result, error, document) = ParseVersionWrite(payload, target, limits, documentView: true,
            documentProjection: documentProjection);
        return new("200", result, error, document);
    }

    internal static MqttResourceUpsertOutcome ParseResourceUpsert(ReadOnlySpan<byte> payload,
        RegistryPath target, RegistryJsonLimits limits, bool documentView, RegistryId? requestedVersion,
        bool documentProjection = false)
    {
        var (result, error, document) = ParseVersionWrite(payload, target, limits, documentView, requestedVersion, documentProjection);
        return new("200", result, error, document);
    }

    internal static MqttResourceMutationOutcome ParseResourceMutation(ReadOnlySpan<byte> payload,
        RegistryPath target, RegistryJsonLimits limits, bool documentView, bool delete, bool documentProjection = false)
    {
        if (delete)
        {
            var (deleted, error) = ReadDeleteReply(payload, limits);
            return new("200", deleted, error);
        }
        var (result, value, failure) = ReadWriteReply(payload, limits);
        if (failure.ValueKind != JsonValueKind.Undefined) { return new("200", default, failure); }
        var metadata = value;
        var document = documentView ? MqttNativeReadReply.ParseDocumentValue(value, resource: null, out metadata) : null;
        if (!metadata.TryGetProperty("xid", out var xid) || xid.ValueKind != JsonValueKind.String ||
            RegistryPath.Parse(xid.GetString()!) is not { HasView: false } resource || resource.Kind != target.Kind ||
            !MatchesResource(resource, target) || !metadata.TryGetProperty("self", out var selfValue) ||
            selfValue.ValueKind != JsonValueKind.String)
        {
            throw InvalidWrite();
        }
        var self = selfValue.GetString()!;
        ValidateSelf(self, documentProjection, MatchesTarget);
        if (result.TryGetProperty("location", out var location))
        {
            if (location.ValueKind != JsonValueKind.String || !documentProjection && location.GetString() != self)
            {
                throw InvalidWrite();
            }
            if (documentProjection) { ValidateNavigation(location.GetString()!, MatchesTarget); }
        }
        RegistryId? createdVersion = null;
        if (result.TryGetProperty("contentlocation", out var version))
        {
            if (target.Kind == RegistryPathKind.Meta || version.ValueKind != JsonValueKind.String) { throw InvalidWrite(); }
            createdVersion = ValidateNavigation(version.GetString()!,
                path => path.Kind == RegistryPathKind.Version && MatchesResource(path, resource))?.VersionId;
        }
        if (result.TryGetProperty("origin", out var origin))
        {
            var selectedOrigin = MqttShortReadReply.Origin(origin);
            if (documentView) { MqttShortReadReply.ValidateDocumentOrigin(selectedOrigin, createdVersion); }
            else if (selectedOrigin.Kind != target.Kind) { throw InvalidWrite(); }
        }
        return new("200", result, default, document);

        bool MatchesTarget(RegistryPath path) => path.Kind == target.Kind && MatchesResource(path, resource);
    }

    internal static MqttContainerMutationOutcome ParseContainerMutation(ReadOnlySpan<byte> payload,
        MqttNativeRequest request, RegistryJsonLimits limits)
    {
        var target = request.Target;
        var projectionRoot = request.UsesDocumentProjection ? "#" : null;
        var collection = target.Kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or
            RegistryPathKind.VersionCollection;
        if (request.Operation == "delete")
        {
            var (deleted, error) = ReadDeleteReply(payload, limits);
            return new("200", deleted, error);
        }
        if (collection)
        {
            // Collection writes have the same member and origin shape as an unpaged read.
            var reply = MqttNativeCollectionReply.Parse(payload, request with { Operation = "read" }, limits);
            if (reply.Error.ValueKind == JsonValueKind.Undefined)
            {
                ValidateCollectionMembers(reply.Result.GetProperty("value"), target, projectionRoot, request.Body);
            }
            return new("200", reply.Result, reply.Error);
        }

        var (result, value, failure) = ReadWriteReply(payload, limits);
        if (failure.ValueKind != JsonValueKind.Undefined) { return new("200", default, failure); }
        if (result.TryGetProperty("contentlocation", out _) ||
            result.TryGetProperty("origin", out var origin) && MqttShortReadReply.Origin(origin).Kind != target.Kind)
        {
            throw InvalidWrite();
        }
        var hasLocation = result.TryGetProperty("location", out var location);
        if (request.Operation == "upsert")
        {
            if (hasLocation) { throw InvalidWrite(); }
            foreach (var member in value.EnumerateObject())
            {
                if (!request.Body.TryGetProperty(member.Name, out var submitted)) { throw InvalidWrite(); }
                var path = ChildPath(target, member.Name);
                if (path.Kind is not (RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection))
                {
                    throw InvalidWrite();
                }
                ValidateCollectionMembers(member.Value, path, MemberPointer(projectionRoot, member.Name), submitted);
            }
        }
        else
        {
            string? self = null;
            if (request.UsesCollectionsProjection)
            {
                ValidateProjectedCollections(value, target, projectionRoot);
            }
            else
            {
                self = ValidateEntity(value, target, projectionRoot);
            }
            if (hasLocation)
            {
                if (target.Kind != RegistryPathKind.Group || location.ValueKind != JsonValueKind.String ||
                    projectionRoot is null && self is not null && location.GetString() != self)
                {
                    throw InvalidWrite();
                }
                if (projectionRoot is not null || self is null)
                {
                    ValidateNavigation(location.GetString()!, path => MatchesEntity(path, target));
                }
            }
        }
        return new("200", result, default);
    }

    internal static MqttRegistryServiceMutationOutcome ParseServiceMutation(ReadOnlySpan<byte> payload, string surface,
        RegistryJsonLimits limits)
    {
        var (result, value, error) = ReadWriteReply(payload, limits);
        if (error.ValueKind != JsonValueKind.Undefined) { return new("200", default, error); }
        if (result.TryGetProperty("location", out _) || result.TryGetProperty("contentlocation", out _) ||
            result.TryGetProperty("origin", out var origin) && MqttShortReadReply.Origin(origin).Kind != RegistryPathKind.Registry)
        {
            throw new RegistryException(new("invalid_package", "/result",
                "A native service mutation cannot report creation or a non-Registry origin."));
        }
        MqttShortReadReply.ValidateServiceValue(surface, value);
        return new("200", result, default);
    }

    private static void ValidateProjectedCollections(JsonElement value, RegistryPath target, string? projectionRoot)
    {
        foreach (var member in value.EnumerateObject())
        {
            if (member.Value.ValueKind == JsonValueKind.Object && RegistryId.IsValid(member.Name))
            {
                var collection = ChildPath(target, member.Name);
                if (collection.Kind is not (RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection))
                {
                    throw InvalidWrite();
                }
                ValidateCollectionMembers(member.Value, collection, MemberPointer(projectionRoot, member.Name));
            }
            else if (!(member.Name.EndsWith("url", StringComparison.Ordinal) &&
                       member.Value.ValueKind == JsonValueKind.String && HasMap(member.Name[..^3])) &&
                     !(member.Name.EndsWith("count", StringComparison.Ordinal) &&
                       member.Value.ValueKind == JsonValueKind.Number && member.Value.TryGetUInt64(out _) &&
                       HasMap(member.Name[..^5])))
            {
                throw InvalidWrite();
            }
        }

        bool HasMap(string name) => value.TryGetProperty(name, out var map) && map.ValueKind == JsonValueKind.Object;
    }

    private static void ValidateCollectionMembers(JsonElement value, RegistryPath collection,
        string? projectionRoot, JsonElement submitted = default)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            submitted.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
        {
            throw InvalidWrite();
        }
        var submittedIds = submitted.ValueKind == JsonValueKind.Object
            ? submitted.EnumerateObject().Select(static member => member.Name).ToHashSet(StringComparer.Ordinal)
            : null;
        var returnedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in value.EnumerateObject())
        {
            if (!RegistryId.IsValid(member.Name) ||
                !returnedIds.Add(member.Name) || submittedIds?.Contains(member.Name) == false)
            {
                throw InvalidWrite();
            }
            _ = ValidateEntity(member.Value, ChildPath(collection, member.Name), MemberPointer(projectionRoot, member.Name));
        }
    }

    private static string? MemberPointer(string? parent, string member) =>
        parent is null ? null : parent + "/" + DocumentViewNavigation.PointerToken(member);

    private static string ValidateEntity(JsonElement metadata, RegistryPath target, string? projectionPointer)
    {
        if (metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("xid", out var xid) || xid.ValueKind != JsonValueKind.String ||
            !MatchesEntity(RegistryPath.Parse(xid.GetString()!), target) ||
            !metadata.TryGetProperty("self", out var selfValue) || selfValue.ValueKind != JsonValueKind.String)
        {
            throw InvalidWrite();
        }
        MqttShortReadReply.ValidateExactVersionMetadata(metadata, target);
        var self = selfValue.GetString()!;
        if (projectionPointer is null) { ValidateNavigation(self, path => MatchesEntity(path, target)); }
        else if (self != projectionPointer) { throw InvalidWrite(); }
        return self;
    }

    private static bool MatchesEntity(RegistryPath path, RegistryPath target) =>
        path.Kind == target.Kind && !path.HasView && MatchesResource(path, target) && path.VersionId == target.VersionId;

    private static RegistryPath ChildPath(RegistryPath parent, string name) =>
        RegistryPath.Parse(parent.EscapedPath.TrimEnd('/') + "/" + Uri.EscapeDataString(name));

    private static (JsonElement Result, JsonElement Error, FederationDocument? Document) ParseVersionWrite(
        ReadOnlySpan<byte> payload, RegistryPath target, RegistryJsonLimits limits, bool documentView,
        RegistryId? requestedVersion = null, bool documentProjection = false)
    {
        var (result, value, error) = ReadWriteReply(payload, limits);
        if (error.ValueKind != JsonValueKind.Undefined) { return (default, error, null); }
        var metadata = value;
        var document = documentView ? MqttNativeReadReply.ParseDocumentValue(value, resource: null, out metadata) : null;
        if (!metadata.TryGetProperty("xid", out var xid) || xid.ValueKind != JsonValueKind.String)
        {
            throw InvalidWrite();
        }
        var selected = RegistryPath.Parse(xid.GetString()!);
        var process = target.Kind == RegistryPathKind.Resource;
        var expectedVersion = process ? requestedVersion : target.VersionId;
        if (!MatchesVersion(selected, expectedVersion) || !metadata.TryGetProperty("versionid", out var version) ||
            version.ValueKind != JsonValueKind.String || !version.ValueEquals(selected.VersionId!.Value) ||
            !metadata.TryGetProperty("self", out var selfValue) ||
            selfValue.ValueKind != JsonValueKind.String)
        {
            throw InvalidWrite();
        }
        var self = selfValue.GetString()!;
        ValidateSelf(self, documentProjection, path => MatchesVersion(path, selected.VersionId));
        var hasLocation = result.TryGetProperty("location", out var location);
        var hasContentLocation = result.TryGetProperty("contentlocation", out var contentLocation);
        if (hasContentLocation && (contentLocation.ValueKind != JsonValueKind.String ||
                !hasLocation && (process || !documentView || document is not null) ||
                !documentProjection && contentLocation.GetString() != self) ||
            hasLocation && (!hasContentLocation || location.ValueKind != JsonValueKind.String ||
                location.GetString() != (documentProjection ? contentLocation.GetString() : self)))
        {
            throw InvalidWrite();
        }
        if (documentProjection && hasContentLocation)
        {
            ValidateNavigation(contentLocation.GetString()!, path => MatchesVersion(path, selected.VersionId));
        }
        if (result.TryGetProperty("origin", out var origin))
        {
            var selectedOrigin = MqttShortReadReply.Origin(origin);
            if (documentView) { MqttShortReadReply.ValidateDocumentOrigin(selectedOrigin, selected.VersionId); }
            else if (selectedOrigin.Kind != RegistryPathKind.Version) { throw InvalidWrite(); }
        }
        return (result, default, document);

        bool MatchesVersion(RegistryPath actual, RegistryId? versionId) =>
            actual is { Kind: RegistryPathKind.Version, HasView: false } && MatchesResource(actual, target) &&
            (versionId is null || actual.VersionId == versionId);
    }

    private static (JsonElement Result, JsonElement Value, JsonElement Error) ReadWriteReply(
        ReadOnlySpan<byte> payload, RegistryJsonLimits limits)
    {
        var root = RegistryJson.Parse(payload, limits).RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
        {
            throw InvalidWrite();
        }
        if (root.TryGetProperty("error", out var error))
        {
            MqttShortReadReply.ValidateError(error);
            return (default, default, error);
        }
        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
            result.EnumerateObject().Any(static item => item.Name is not ("value" or "origin" or "location" or "contentlocation")) ||
            !result.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object)
        {
            throw InvalidWrite();
        }
        return (result, value, default);
    }

    private static bool MatchesResource(RegistryPath actual, RegistryPath target) =>
        actual.GroupType == target.GroupType && actual.GroupId == target.GroupId &&
        actual.ResourceType == target.ResourceType && actual.ResourceId == target.ResourceId;

    private static void ValidateSelf(string text, bool documentProjection, Func<RegistryPath, bool> matches)
    {
        if (!documentProjection) { ValidateNavigation(text, matches); }
        else if (text != "#") { throw InvalidWrite(); }
    }

    private static RegistryPath? ValidateNavigation(string text, Func<RegistryPath, bool> matches)
    {
        if (text.StartsWith("mqtts://", StringComparison.OrdinalIgnoreCase))
        {
            var address = MqttNavigationAddress.Parse(text);
            if (address.Read.DocumentView || address.Read.Surface is not null || !matches(address.Read.Target))
            {
                throw InvalidWrite();
            }
            return address.Read.Target;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 || !uri.IsWellFormedOriginalString())
        {
            throw InvalidWrite();
        }
        return null;
    }

    // Call before publishing a Core mutation. The host must authorize the reply topic and ensure that
    // its native metadata reads make the prepared navigation retrievable.
    internal static byte[] Prepare(MqttNativeRequest request, MqttNativeMutationResult result, Uri metadataBroker,
        MqttPublishProperties envelope, ushort replyIdentifier, uint expiry, int maxPacketBytes, RegistryJsonLimits limits,
        string? transactionId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        if (request.Operation is not ("replace" or "update" or "upsert" or "delete"))
        {
            throw new ArgumentException("Expected a native mutation request.", nameof(request));
        }
        var deletion = request.Operation == "delete";
        if (deletion ? result.Value.ValueKind != JsonValueKind.Null : result.Value.ValueKind != JsonValueKind.Object)
        {
            throw new RegistryException(new("invalid_package", "/result/value", "The prepared value does not match the mutation."));
        }
        if ((deletion || request.Surface is not null) && (result.EntityCreated || result.VersionCreated) ||
            request is { Operation: "upsert", Target.Kind: RegistryPathKind.Resource } &&
                (result.EntityCreated != result.VersionCreated ||
                 result.EntityLocation?.PathWithoutView != result.VersionLocation?.PathWithoutView) ||
            result.EntityCreated != (result.EntityLocation is not null) ||
            result.VersionCreated != (result.VersionLocation is not null) ||
            result.VersionLocation is { Kind: not RegistryPathKind.Version })
        {
            throw UnsupportedNavigation();
        }
        var location = Location(result.EntityLocation);
        var contentLocation = Location(result.VersionLocation);
        var responseTopic = envelope.ResponseTopic ??
            throw new ArgumentException("The prepared reply needs an admitted Response Topic.", nameof(envelope));
        var payloadLimit = MqttPublishPacket.ReplyPayloadLimit(responseTopic, maxPacketBytes, limits.MaxBytes, transactionId);
        if (payloadLimit == 0)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT mutation reply cannot fit in a packet.");
        }
        var json = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WritePropertyName("value");
            result.Value.WriteTo(writer);
            if (!deletion && request.Target.Kind is RegistryPathKind.GroupCollection or
                RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection)
            {
                writer.WriteStartArray("order");
                foreach (var member in result.Value.EnumerateObject()) { writer.WriteStringValue(member.Name); }
                writer.WriteEndArray();
            }
            if (location is not null) { writer.WriteString("location", location); }
            if (contentLocation is not null) { writer.WriteString("contentlocation", contentLocation); }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, limits with { MaxBytes = payloadLimit });
        return MqttPublishPacket.EncodeReply(envelope, replyIdentifier, expiry, "200",
            Encoding.UTF8.GetBytes(json.RootElement.GetRawText()), maxPacketBytes, transactionId);

        string? Location(RegistryPath? target)
        {
            if (target is null) { return null; }
            try { return MqttNavigationAddress.EncodeMetadataEntity(metadataBroker, request.TopicBase ?? envelope.Topic, target); }
            catch (RegistryException exception) { throw UnsupportedNavigation(exception); }
        }
    }

    private static RegistryException UnsupportedNavigation(Exception? cause = null) =>
        new(new("unsupported_operation", "/result", "The mutation requires retrievable MQTT creation navigation."), cause);

    private static RegistryException InvalidDelete() =>
        new(new("invalid_package", "/result", "A native delete success must contain null without creation or pagination members."));

    private static RegistryException InvalidWrite() =>
        new(new("invalid_package", "/result", "The native mutation reply does not identify the expected entity and its metadata navigation."));
}
