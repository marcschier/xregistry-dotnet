// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

internal sealed record MqttNativePage(ulong? Limit, string? Cursor);
internal sealed record MqttNativeAddress(RegistryPath Path, RegistryResourceDefinition? Resource, bool IsDocument);

internal sealed record MqttNativeRequest(string Operation, string AuthoredTarget, RegistryPath Target,
    string? Surface, bool DocumentView, JsonElement Flags, JsonElement Body, MqttNativePage? Page)
{
    internal string? TopicBase { get; init; }

    internal static string Topic(string topicBase, string operation, string target, string? surface, bool document)
    {
        var topic = topicBase + "/" + (surface is not null ? surface + "/" + operation :
            (document ? "document/" : "") + operation + target);
        if (!CatalogBindingSyntax.IsMqttTopicBase(topicBase) || !CatalogBindingSyntax.IsMqttTopicName(topic))
        {
            throw Bad("The request topic exceeds MQTT limits or is not a concrete Topic Name.");
        }
        return topic;
    }

    // Local call descriptors carry routing and arguments together. Only the arguments go on the wire.
    internal static (string Topic, byte[] Payload) Encode(string topicBase, ReadOnlySpan<byte> descriptor, RegistryJsonLimits limits)
    {
        var input = RegistryJson.Parse(descriptor, limits).RootElement;
        var operation = Text(input, "operation");
        var target = StringValue(input, "target");
        var surface = input.TryGetProperty("surface", out var service) ? service.GetString() : null;
        var document = input.TryGetProperty("view", out var view) && view.GetString() == "document";
        var payload = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            foreach (var property in input.EnumerateObject())
            {
                if (property.Name is not ("operation" or "target" or "surface" or "view")) { property.WriteTo(writer); }
            }
            writer.WriteEndObject();
        }, limits);
        return (Topic(topicBase, operation, target, surface, document), Encoding.UTF8.GetBytes(payload.RootElement.GetRawText()));
    }

    internal static MqttNativeRequest Decode(string topicBase, string topic, ReadOnlySpan<byte> payload, RegistryJsonLimits limits)
    {
        var record = RegistryJson.Parse(payload.IsEmpty ? "{}"u8 : payload, limits).RootElement;
        if (record.ValueKind != JsonValueKind.Object || record.TryGetProperty("operation", out _) ||
            record.TryGetProperty("target", out _) || !topic.StartsWith(topicBase + "/", StringComparison.Ordinal))
        {
            throw Bad("The request topic supplies the operation and target.");
        }
        var suffix = topic[(topicBase.Length + 1)..];
        var separator = suffix.IndexOf('/');
        var first = separator < 0 ? suffix : suffix[..separator];
        var document = first == "document";
        var surface = first is "capabilities" or "capabilitiesoffered" or "model" or "modelsource" or "export" or "discovery"
            ? first : null;
        if (document || surface is not null)
        {
            if (separator < 0) { throw Bad("Missing MQTT action."); }
            suffix = suffix[(separator + 1)..];
            separator = suffix.IndexOf('/');
        }
        var action = separator < 0 ? suffix : suffix[..separator];
        if (action.Length == 0) { throw Bad("Missing MQTT action."); }
        RequireOperation(action);
        if (surface is not null && separator >= 0) { throw Bad("A service action cannot have a target suffix."); }
        if (record.EnumerateObject().Any(static item => item.Name is not ("flags" or "body" or "page")))
        {
            throw Bad("An MQTT request contains an unknown argument.");
        }
        var target = surface is not null ? "/" : separator < 0 ? "" : suffix[separator..];
        return ParseArguments(record, limits, action, target, surface, document) with { TopicBase = topicBase };
    }

    private static void RequireOperation(string operation)
    {
        if (operation is not ("read" or "replace" or "update" or "upsert" or "delete" or "options"))
        {
            throw Error("unsupported_operation", "Unknown native MQTT operation.");
        }
    }

    internal bool UsesDocumentProjection =>
        Flags.ValueKind == JsonValueKind.Object &&
        Flags.TryGetProperty("doc", out var doc) && doc.ValueKind == JsonValueKind.True;

    internal bool UsesCollectionsProjection =>
        Flags.ValueKind == JsonValueKind.Object &&
        Flags.TryGetProperty("collections", out var collections) && collections.ValueKind == JsonValueKind.True;

    // Checks the binding shape and model-independent address rules; the dispatcher still owes
    // effective-model applicability, full Core flag semantics, authorization and support checks.
    internal static MqttNativeRequest Parse(ReadOnlySpan<byte> payload, RegistryJsonLimits limits)
    {
        JsonElement record;
        try { record = RegistryJson.Parse(payload, limits).RootElement; }
        catch (RegistryException exception)
        {
            var code = exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal) ? "limit_exceeded" : "bad_request";
            throw new RegistryException(new(code, exception.Diagnostic.Path, "Invalid native MQTT request JSON."), exception);
        }
        return ParseRecord(record, limits);
    }

    internal static MqttNativeRequest ParseRecord(JsonElement record, RegistryJsonLimits limits)
    {
        if (record.ValueKind != JsonValueKind.Object)
        {
            throw Bad("A native MQTT request must be an object.");
        }
        var operation = Text(record, "operation");
        RequireOperation(operation);
        if (record.EnumerateObject().Any(static item => item.Name is not
            ("operation" or "target" or "surface" or "view" or "flags" or "body" or "page")))
        {
            throw Bad("A native MQTT request contains an unknown member.");
        }
        var authoredTarget = StringValue(record, "target");
        var surface = record.TryGetProperty("surface", out _) ? Text(record, "surface") : null;
        var document = (record.TryGetProperty("view", out _) ? Text(record, "view") : "metadata") switch
        {
            "metadata" => false,
            "document" => true,
            _ => throw Bad("An MQTT view must be metadata or document.")
        };
        return ParseArguments(record, limits, operation, authoredTarget, surface, document);
    }

    private static MqttNativeRequest ParseArguments(JsonElement record, RegistryJsonLimits limits, string operation,
        string authoredTarget, string? surface, bool document)
    {
        if (record.TryGetProperty("flags", out var flags))
        {
            ValidateFlagShape(flags, limits);
        }
        var page = record.TryGetProperty("page", out var pageData) ? ParsePage(pageData) : null;
        if (record.TryGetProperty("body", out var body))
        {
            if (operation is "read" or "options" &&
                (body.ValueKind == JsonValueKind.Null || body.ValueKind == JsonValueKind.Object && !body.EnumerateObject().Any()))
            {
                body = default;
            }
            else if (operation is "read" or "options" || body.ValueKind != JsonValueKind.Object)
            {
                throw Bad("This operation does not accept a body of the supplied shape.");
            }
            if (document && operation is "replace" or "upsert")
            {
                ValidateDocumentWrapper(body);
            }
        }

        if (!authoredTarget.StartsWith('/') || authoredTarget.AsSpan().ContainsAny('?', '#', '$') ||
            authoredTarget != "/" &&
            authoredTarget.Split('/').Skip(1).Any(static level => level is "" or "." or ".."))
        {
            throw Error("malformed_xid", "A target must have nonempty Registry-relative path levels.");
        }
        RegistryPath target;
        try { target = RegistryPath.Parse(authoredTarget); }
        catch (RegistryException exception)
        {
            throw new RegistryException(new("malformed_xid", "/target", "Invalid native MQTT target XID."), exception);
        }
        if (target.HasView || target.Kind is not (RegistryPathKind.Registry or RegistryPathKind.Group or
            RegistryPathKind.Resource or RegistryPathKind.Version or RegistryPathKind.Meta or RegistryPathKind.GroupCollection or
            RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection))
        {
            throw Error("malformed_xid", "A native MQTT target must be an entity XID or typed collection path.");
        }
        ValidateAddress(operation, target, surface, document, flags, body, page);
        return new(operation, authoredTarget, target, surface, document, flags, body, page);
    }

    // Address discovery is model-only. In particular, options does not depend on entity existence.
    internal MqttNativeAddress ResolveAddress(RegistryModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        RegistryResourceDefinition? resource = null;
        if (Target.GroupType is { } groupType)
        {
            if (!model.Groups.TryGetValue(groupType, out var group))
            {
                throw Error("unknown_group_type", "The Group type is not defined by the effective model.");
            }
            if (Target.ResourceType is { } resourceType && !group.Resources.TryGetValue(resourceType, out resource))
            {
                throw Error("unknown_resource_type", "The Resource type is not defined by the effective model.");
            }
        }
        if (Surface is { } surface)
        {
            return new(RegistryPath.Parse(surface == "discovery" ? "/.xregistry" : "/" + surface), null, false);
        }
        if (Target.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version))
        {
            return new(Target, resource, false);
        }
        ValidateDocumentAddress(resource);
        if (resource?.HasDocument != true)
        {
            return new(Target, resource, false);
        }
        if (DocumentView)
        {
            return new(Target, resource, true);
        }
        // DELETE is an entity operation even for a document-bearing Resource.
        return new(Operation == "delete" ? Target : RegistryPath.Parse(Target.EscapedPath + "$details"), resource, false);
    }

    internal void ValidateDocumentAddress(RegistryResourceDefinition? resource)
    {
        if (!DocumentView || Operation == "read") { return; }
        if (resource?.HasDocument != true)
        {
            throw Bad("Only read accepts the document view of a metadata-only Resource or Version.");
        }
        if (Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("metadata", out var metadata) &&
            (metadata.TryGetProperty("contenttype", out _) || metadata.TryGetProperty(resource.Singular, out _) ||
             metadata.TryGetProperty(resource.Singular + "url", out _) || metadata.TryGetProperty(resource.Singular + "base64", out _)))
        {
            throw Bad("Document content and media type belong in the document object, not metadata.");
        }
    }

    // Checks the decoded binding portion of a continuation. A cursor store must additionally
    // bind the effective Core flags, initial limit, caller, Registry and expiry.
    internal bool MatchesContinuation(MqttNativeRequest continuation, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        ArgumentNullException.ThrowIfNull(budget);
        cancellationToken.ThrowIfCancellationRequested();
        if (Page?.Limit is null || continuation.Page?.Cursor is null ||
            Operation != "read" || continuation.Operation != "read" ||
            !string.Equals(AuthoredTarget, continuation.AuthoredTarget, StringComparison.Ordinal) ||
            DocumentView != continuation.DocumentView || Surface != continuation.Surface)
        {
            return false;
        }
        return IsEmpty(Flags) || IsEmpty(continuation.Flags)
            ? IsEmpty(Flags) && IsEmpty(continuation.Flags)
            : FederationJson.EqualBounded(Flags, continuation.Flags, budget, cancellationToken);

        static bool IsEmpty(JsonElement flags) => flags.ValueKind == JsonValueKind.Undefined ||
            !flags.EnumerateObject().Any();
    }

    private static void ValidateAddress(string operation, RegistryPath target, string? surface, bool document,
        JsonElement flags, JsonElement body, MqttNativePage? page)
    {
        var collection = target.Kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or
            RegistryPathKind.VersionCollection;
        if (!AppliesToAddress(operation, target, surface, document))
        {
            throw Bad("The action does not apply to this MQTT address.");
        }
        if (operation == "delete" && !collection && body.ValueKind != JsonValueKind.Undefined ||
            operation is "replace" or "update" or "upsert" && body.ValueKind == JsonValueKind.Undefined)
        {
            throw Bad("The body does not apply to the selected native MQTT address.");
        }
        if (operation == "delete" && collection && body.ValueKind == JsonValueKind.Object)
        {
            foreach (var member in body.EnumerateObject())
            {
                var resource = target.Kind == RegistryPathKind.ResourceCollection;
                if (member.Value.ValueKind != JsonValueKind.Object ||
                    member.Value.EnumerateObject().Any(field => field.Name != "epoch" && !(resource && field.Name == "meta")))
                {
                    throw Bad("A collection delete map must contain objects with only an optional epoch or Resource Meta.");
                }
                if (!resource) { continue; }
                var hasMeta = member.Value.TryGetProperty("meta", out var meta);
                if (hasMeta && (meta.ValueKind != JsonValueKind.Object ||
                    meta.EnumerateObject().Any(static field => field.Name != "epoch")))
                {
                    throw Bad("Resource delete Meta can supply only an epoch.");
                }
                if (member.Value.TryGetProperty("epoch", out _) && (!hasMeta || !meta.TryGetProperty("epoch", out _)))
                {
                    throw Error("misplaced_epoch", "Resource deletion uses the member's Meta epoch.");
                }
            }
        }
        if (flags.ValueKind == JsonValueKind.Object)
        {
            if (flags.TryGetProperty("epoch", out _) && (operation != "delete" || collection))
            {
                throw Error("bad_flag", "The epoch flag applies only to single-entity delete.");
            }
            if (flags.TryGetProperty("collections", out _) && target.Kind is not (RegistryPathKind.Registry or RegistryPathKind.Group))
            {
                throw Error("bad_flag", "The collections flag applies only to a Registry or Group.");
            }
            if (flags.TryGetProperty("ignore", out _) && operation is "read" or "options")
            {
                throw Error("bad_ignore", "The ignore flag applies only to writes.");
            }
            if (flags.TryGetProperty("sort", out _) && (!collection || operation is "delete" or "options"))
            {
                throw Error("sort_noncollection", "The sort flag applies only to a direct collection result.");
            }
            if (flags.TryGetProperty("setdefaultversionid", out var selected) &&
                (operation is "read" or "options" ||
                 target.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Meta or RegistryPathKind.Version or RegistryPathKind.VersionCollection) ||
                 selected.ValueKind == JsonValueKind.String && selected.GetString() == "request" &&
                 (operation != "upsert" || target.Kind != RegistryPathKind.Resource)))
            {
                throw Error("bad_flag", "The setdefaultversionid flag does not apply to this operation.");
            }
        }
        if (page is not null && !(collection && operation == "read"))
        {
            if (collection && operation != "options") { throw Bad("The page member applies only to reads."); }
            throw Error("pagination_noncollection", "The operation does not return a collection page.");
        }
    }

    internal static bool AppliesToAddress(string operation, RegistryPath target, string? surface, bool document) =>
        surface is not null
            ? !document && target.Kind == RegistryPathKind.Registry && surface switch
            {
                "capabilities" => operation is "read" or "replace" or "update" or "options",
                "modelsource" => operation is "read" or "replace" or "options",
                "capabilitiesoffered" or "model" or "export" or "discovery" => operation is "read" or "options",
                _ => false
            }
            : document
                ? (target.Kind is RegistryPathKind.Resource or RegistryPathKind.Version) &&
                    (operation is "read" or "replace" or "options" || target.Kind == RegistryPathKind.Resource && operation == "upsert")
                : operation switch
                {
                    "read" or "update" or "options" => true,
                    "replace" => target.Kind is not (RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or
                        RegistryPathKind.VersionCollection),
                    "upsert" => target.Kind is not (RegistryPathKind.Meta or RegistryPathKind.Version),
                    "delete" => target.Kind is not (RegistryPathKind.Registry or RegistryPathKind.Meta),
                    _ => false
                };

    private static void ValidateFlagShape(JsonElement flags, RegistryJsonLimits limits)
    {
        if (flags.ValueKind != JsonValueKind.Object) { throw Bad("MQTT flags must be an object."); }
        foreach (var flag in flags.EnumerateObject())
        {
            var value = flag.Value;
            var valid = flag.Name switch
            {
                "binary" or "collections" or "doc" => value.ValueKind == JsonValueKind.True,
                "filter" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 &&
                    value.EnumerateArray().All(TextArray),
                "ignore" or "inline" => TextArray(value),
                "epoch" => value.ValueKind == JsonValueKind.Number &&
                    RegistryNumber.FromElement(value, limits) is { IsInteger: true, Significand.Sign: >= 0 },
                "setdefaultversionid" => value.ValueKind == JsonValueKind.Null || IsText(value),
                "sort" or "specversion" => IsText(value),
                _ => false
            };
            if (!valid) { throw Bad("A native MQTT flag name or value is malformed."); }
        }
    }

    private static MqttNativePage ParsePage(JsonElement page)
    {
        if (page.ValueKind != JsonValueKind.Object || page.EnumerateObject().Count() != 1)
        {
            throw Bad("The MQTT page object must contain exactly a limit or cursor.");
        }
        if (page.TryGetProperty("limit", out var value) && TryReadPageNumber(value, out var count) &&
            count > 0)
        {
            return new(count, null);
        }
        if (page.TryGetProperty("cursor", out var cursor) && IsText(cursor))
        {
            return new(null, cursor.GetString());
        }
        throw Bad("The MQTT page contains an invalid limit or cursor.");
    }

    internal static bool TryReadPageNumber(JsonElement value, out ulong count)
    {
        count = 0;
        return value.ValueKind == JsonValueKind.Number &&
            value.GetRawText().AsSpan().IndexOfAnyExceptInRange('0', '9') < 0 && value.TryGetUInt64(out count);
    }

    private static void ValidateDocumentWrapper(JsonElement body)
    {
        if (!body.TryGetProperty("document", out var document) || document.ValueKind != JsonValueKind.Object ||
            body.EnumerateObject().Any(static member => member.Name is not ("document" or "metadata")) ||
            body.TryGetProperty("metadata", out var metadata) && metadata.ValueKind != JsonValueKind.Object ||
            document.EnumerateObject().Any(static member => member.Name is not ("base64" or "url" or "contenttype")))
        {
            throw Bad("Invalid MQTT document write wrapper.");
        }
        var hasBytes = document.TryGetProperty("base64", out var bytes);
        var hasUrl = document.TryGetProperty("url", out var url);
        if (hasBytes == hasUrl || hasBytes && bytes.ValueKind != JsonValueKind.String ||
            hasUrl && (!IsText(url) || !UriSyntax.IsReference(url.GetString()!, out _)))
        {
            throw Bad("An MQTT document write requires one byte string or external URL.");
        }
        if (document.TryGetProperty("contenttype", out var media) &&
            (!IsText(media) || !MqttShortReadReply.IsDocumentMediaType(media.GetString()!)))
        {
            throw Bad("An MQTT document write requires a valid HTTP media type when supplied.");
        }
        if (hasBytes && !MqttShortReadReply.IsCanonicalBase64(bytes.GetString()!))
        {
            throw Bad("MQTT Document bytes must use canonical Base64.");
        }
    }

    private static bool TextArray(JsonElement value) => value.ValueKind == JsonValueKind.Array &&
        value.GetArrayLength() > 0 && value.EnumerateArray().All(IsText);

    private static bool IsText(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 };

    private static string Text(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && IsText(value) ? value.GetString()! : throw Bad($"Expected {name}.");

    private static string StringValue(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : throw Bad($"Expected {name}.");

    private static RegistryException Bad(string message) => Error("bad_request", message);

    private static RegistryException Error(string code, string message) => new(new(code, "", message));
}
