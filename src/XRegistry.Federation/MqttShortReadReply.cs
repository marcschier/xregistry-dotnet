// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

internal sealed record MqttShortReadReply(JsonElement Result, JsonElement Error, FederationDocument? Document)
{
    // Only pass a Resource type after establishing that its model applies to this reply.
    internal static MqttShortReadReply Parse(ReadOnlySpan<byte> utf8, MqttShortReadRequest request,
        RegistryJsonLimits limits, RegistryResourceDefinition? verifiedResourceType = null) =>
        Validate(RegistryJson.Parse(utf8, limits).RootElement, request, verifiedResourceType);

    internal static MqttShortReadReply Validate(JsonElement root, MqttShortReadRequest request,
        RegistryResourceDefinition? verifiedResourceType)
    {
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
        {
            throw Invalid("An MQTT reply must contain exactly one result or error object.");
        }
        if (root.TryGetProperty("error", out var error))
        {
            ValidateError(error);
            return new(default, error, null);
        }

        var result = Field(root, "result");
        Object(result);
        var collection = request.Operation == "collection";
        if (result.EnumerateObject().Any(member => member.Name is not ("value" or "origin") &&
            !(collection && member.Name == "memberorigins")))
        {
            throw Invalid("The MQTT result has an unexpected member.");
        }
        var value = Field(result, "value");
        Object(value);
        var origin = Origin(Field(result, "origin"));
        if ((collection && origin.Kind != request.Target.Kind) ||
            (request.Operation is "model" or "capabilities" && origin.Kind != RegistryPathKind.Registry))
        {
            throw Invalid("The MQTT origin does not identify the requested kind of result.");
        }
        if (collection)
        {
            var memberOrigins = Field(result, "memberorigins");
            Object(memberOrigins);
            if (value.EnumerateObject().Count() != memberOrigins.EnumerateObject().Count())
            {
                throw Invalid("An MQTT collection must have one origin per member.");
            }
            if (request.Label is not null && value.EnumerateObject().Count() != 1)
            {
                throw Invalid("A selected MQTT collection must have exactly one member.");
            }
            var memberKind = request.Target.Kind switch
            {
                RegistryPathKind.GroupCollection => RegistryPathKind.Group,
                RegistryPathKind.ResourceCollection => RegistryPathKind.Resource,
                _ => RegistryPathKind.Version
            };
            var siblingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in value.EnumerateObject())
            {
                if (!RegistryId.IsValid(member.Name) || !siblingIds.Add(member.Name) ||
                    Origin(Field(memberOrigins, member.Name)).Kind != memberKind)
                {
                    throw Invalid("The MQTT collection includes an invalid member ID or origin.");
                }
                Object(member.Value);
                ValidateCollectionMemberIdentity(member, request.Target);
            }
        }
        else if (request.Operation == "model")
        {
            ValidateServiceValue("model", Field(value, "model"));
            if (value.TryGetProperty("modelsource", out var source))
            {
                ValidateServiceValue("modelsource", source);
            }
            if (value.EnumerateObject().Any(static member => member.Name is not ("model" or "modelsource")))
            {
                throw Invalid("The MQTT model result has an unexpected member.");
            }
        }
        else if (request.Operation == "capabilities")
        {
            ValidateServiceValue("capabilities", value);
        }
        else if (request.Operation == "document")
        {
            if (verifiedResourceType is null)
            {
                throw Invalid("The applicable Resource type has not been established for this MQTT reply.");
            }
            if (verifiedResourceType.HasDocument)
            {
                ValidateDocumentOrigin(origin, request.Target.VersionId);
                return new(result, default, ReadDocument(value));
            }
        }
        if (request.Operation is "entity" or "document")
        {
            ValidateMetadataOrigin(origin, request.Target);
            ValidateMetadataIdentity(value, request.Target);
        }
        return new(result, default, null);
    }

    internal static void ValidateMetadataOrigin(RegistryPath origin, RegistryPath target)
    {
        if (origin.Kind != target.Kind)
        {
            throw Invalid("The MQTT metadata origin does not identify the requested kind of entity.");
        }
    }

    internal static RegistryPath ValidateCollectionMemberIdentity(JsonProperty member, RegistryPath collection)
    {
        RegistryPath memberTarget;
        try
        {
            memberTarget = RegistryPath.Parse(collection.EscapedPath.TrimEnd('/') + "/" +
                Uri.EscapeDataString(member.Name));
        }
        catch (RegistryException) { throw Invalid("The MQTT collection includes an invalid member path."); }
        ValidateMetadataIdentity(member.Value, memberTarget);
        return memberTarget;
    }

    internal static void ValidateMetadataIdentity(JsonElement metadata, RegistryPath target)
    {
        if (target.Kind == RegistryPathKind.Version)
        {
            ValidateExactVersionMetadata(metadata, target);
            return;
        }
        if (!metadata.TryGetProperty("xid", out var xid)) { return; }
        if (xid.ValueKind != JsonValueKind.String)
        {
            throw Invalid("The MQTT read reply has an invalid entity XID.");
        }
        RegistryPath selected;
        try { selected = RegistryPath.Parse(xid.GetString()!); }
        catch (RegistryException) { throw Invalid("The MQTT read reply has an invalid entity XID."); }
        if (!MatchesMetadataTarget(selected, target))
        {
            throw Invalid("The MQTT read reply metadata identifies a different entity.");
        }
    }

    internal static void ValidateExactVersionMetadata(JsonElement metadata, RegistryPath target)
    {
        if (target.Kind != RegistryPathKind.Version) { return; }
        if (metadata.TryGetProperty("versionid", out var version) &&
            (version.ValueKind != JsonValueKind.String || version.GetString() != target.VersionId!.Value))
        {
            throw Invalid("The MQTT read reply identifies a different Version.");
        }
        if (!metadata.TryGetProperty("xid", out var xid)) { return; }
        if (xid.ValueKind != JsonValueKind.String)
        {
            throw Invalid("The MQTT read reply has an invalid Version XID.");
        }
        RegistryPath selected;
        try { selected = RegistryPath.Parse(xid.GetString()!); }
        catch (RegistryException) { throw Invalid("The MQTT read reply has an invalid Version XID."); }
        if (!MatchesMetadataTarget(selected, target))
        {
            throw Invalid("The MQTT read reply identifies a different Version.");
        }
    }

    private static bool MatchesMetadataTarget(RegistryPath selected, RegistryPath target) =>
        selected.Kind == target.Kind && !selected.HasView &&
        selected.GroupType == target.GroupType && selected.GroupId == target.GroupId &&
        selected.ResourceType == target.ResourceType && selected.ResourceId == target.ResourceId &&
        selected.VersionId == target.VersionId;

    internal static void ValidateDocumentOrigin(RegistryPath origin, RegistryId? version)
    {
        if (origin.Kind != RegistryPathKind.Version || version is not null && origin.VersionId != version)
        {
            throw Invalid("The MQTT document origin does not identify the selected exact Version.");
        }
    }

    internal static void ValidateServiceValue(string surface, JsonElement value)
    {
        Object(value);
        if (surface is "model" or "modelsource")
        {
            foreach (var member in value.EnumerateObject())
            {
                if (member.Name is not ("groups" or "attributes") || member.Value.ValueKind == JsonValueKind.Null) { continue; }
                Object(member.Value);
                foreach (var definition in member.Value.EnumerateObject())
                {
                    if (surface == "modelsource" && member.Name == "attributes" &&
                        definition.Value.ValueKind == JsonValueKind.String)
                    {
                        try
                        {
                            if (ModelTypes.Parse(definition.Value.GetString()!, "") is not
                                (RegistryValueType.Array or RegistryValueType.Map)) { continue; }
                        }
                        catch (RegistryException exception) when (exception.Diagnostic.Code == "model_error")
                        {
                            throw Invalid("An MQTT model source contains an unknown attribute type.");
                        }
                    }
                    Object(definition.Value);
                }
            }
        }
        else if (surface == "discovery")
        {
            var registries = Field(value, "registries");
            if (registries.ValueKind != JsonValueKind.Array)
            {
                throw Invalid("An MQTT discovery reply requires a registries array.");
            }
            foreach (var entry in registries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String ||
                    !Uri.TryCreate(entry.GetString(), UriKind.Absolute, out var registry) ||
                    !registry.IsWellFormedOriginalString() || DocumentUriReference.HasAuthoredUserInfo(registry.OriginalString))
                {
                    throw Invalid("An MQTT discovery entry must be an absolute Registry URL without user information.");
                }
            }
        }
        else if (surface == "capabilitiesoffered")
        {
            foreach (var definition in value.EnumerateObject()) { Object(definition.Value); }
        }
        else if (surface == "capabilities")
        {
            foreach (var member in value.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "available":
                        Object(member.Value);
                        foreach (var entry in member.Value.EnumerateObject())
                        {
                            Object(entry.Value);
                            if (Field(entry.Value, "mutable").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            {
                                throw Invalid("An available metadata type requires a Boolean mutable value.");
                            }
                        }
                        break;
                    case "pagination" or "shortself":
                        if (member.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            throw Invalid("The MQTT capability must be a Boolean.");
                        }
                        break;
                    case "flags" or "formats" or "ignores" or "specversions" or "versionmodes":
                        StringList(member.Value);
                        break;
                    case "compatibilities":
                        Object(member.Value);
                        foreach (var entry in member.Value.EnumerateObject()) { StringList(entry.Value); }
                        break;
                }
            }
            if (value.TryGetProperty("pagination", out var pagination) && pagination.ValueKind == JsonValueKind.True &&
                (!value.TryGetProperty("flags", out var flags) || !flags.EnumerateArray().Any(
                    static flag => RegistryCaseFolding.CapabilityComparer.Equals(flag.GetString(), "limit"))))
            {
                throw Invalid("An MQTT Registry with pagination must advertise the limit flag.");
            }
        }

        static void StringList(JsonElement list)
        {
            if (list.ValueKind != JsonValueKind.Array || list.EnumerateArray().Any(static item => item.ValueKind != JsonValueKind.String))
            {
                throw Invalid("The MQTT capability must be an array of strings.");
            }
        }
    }

    internal static void ValidateError(JsonElement error)
    {
        Object(error);
        var code = Text(error, "code");
        if (code.All(char.IsAsciiDigit) || code.Length > 3 && code[3] == ' ' &&
            char.IsAsciiDigit(code[0]) && char.IsAsciiDigit(code[1]) && char.IsAsciiDigit(code[2]))
        {
            throw Invalid("An MQTT error requires a named code, not a status number.");
        }
        foreach (var field in error.EnumerateObject())
        {
            switch (field.Name)
            {
                case "type":
                    if (!UriSyntax.IsReference(Text(error, "type"), out var absolute) || !absolute)
                    {
                        throw Invalid("An MQTT error type must be an absolute URI.");
                    }
                    break;
                case "title" or "txid" or "source" or "subject":
                    _ = Text(error, field.Name);
                    break;
                case "message" or "detail":
                    if (field.Value.ValueKind != JsonValueKind.String) { throw Invalid("An MQTT error diagnostic must be a string."); }
                    break;
                case "args":
                    Object(field.Value);
                    foreach (var argument in field.Value.EnumerateObject())
                    {
                        var key = argument.Name;
                        if (key is "subject" || key.Length is 0 or > 63 || !char.IsAsciiLetterLower(key[0]) ||
                            key.Any(static c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_') ||
                            argument.Value.ValueKind != JsonValueKind.String)
                        {
                            throw Invalid("An MQTT error argument must name a Core substitution and supply a string.");
                        }
                    }
                    break;
            }
        }
    }

    internal static RegistryPath Origin(JsonElement origin)
    {
        Object(origin);
        if (origin.EnumerateObject().Any(static member => member.Name is not ("source" or "selectedxid" or "revision" or "registryuri" or "catalog")))
        {
            throw Invalid("The MQTT origin has an unexpected member.");
        }
        _ = Text(origin, "source");
        try { _ = FederationSyntax.RegistryIdentity(origin); }
        catch (FederationException) { throw Invalid("The MQTT origin Registry identity is invalid."); }
        var selected = Xid(origin);
        var revision = Field(origin, "revision");
        if (revision.ValueKind != JsonValueKind.Null &&
            (revision.ValueKind != JsonValueKind.String || revision.GetString()!.Length == 0))
        {
            throw Invalid("The MQTT origin revision must be a nonempty string or null.");
        }
        if (origin.TryGetProperty("catalog", out var catalog))
        {
            Object(catalog);
            if (catalog.EnumerateObject().Count() != 3 || Xid(catalog).Kind != RegistryPathKind.Version)
            {
                throw Invalid("The MQTT catalog origin must identify a description Version and its advertisement.");
            }
            _ = Text(catalog, "source");
            RegistryDomainRules.ValidateCatalogAdvertisement(Field(catalog, "advertisement"));
        }
        return selected;
    }

    private static RegistryPath Xid(JsonElement origin)
    {
        var xid = Text(origin, "selectedxid");
        RegistryPath path;
        try { path = RegistryPath.Parse(xid); }
        catch (RegistryException exception)
        {
            throw new RegistryException(new("invalid_package", "/selectedxid", "The MQTT origin XID is invalid."), exception);
        }
        if (path.HasView || path.Kind is not (RegistryPathKind.Registry or RegistryPathKind.GroupCollection or
            RegistryPathKind.Group or RegistryPathKind.ResourceCollection or RegistryPathKind.Resource or
            RegistryPathKind.Meta or RegistryPathKind.VersionCollection or RegistryPathKind.Version))
        {
            throw Invalid("An MQTT origin must identify a Registry entity or typed collection.");
        }
        return path;
    }

    private static FederationDocument ReadDocument(JsonElement value)
    {
        if (value.EnumerateObject().Any(static member => member.Name is not ("base64" or "contenttype")))
        {
            throw Invalid("The MQTT document result has an unexpected member.");
        }
        var base64 = Field(value, "base64");
        if (base64.ValueKind != JsonValueKind.String)
        {
            throw Invalid("The MQTT document base64 must be a string.");
        }
        var encoded = base64.GetString()!;
        if (!IsCanonicalBase64(encoded))
        {
            throw Invalid("The MQTT document base64 must use canonical encoding.");
        }
        return new FederationDocument(Convert.FromBase64String(encoded), DocumentContentType(value));
    }

    internal static string? DocumentContentType(JsonElement value)
    {
        if (!value.TryGetProperty("contenttype", out var media)) { return null; }
        return media.ValueKind == JsonValueKind.String ? media.GetString()
            : throw Invalid("The MQTT document contenttype must be a string.");
    }

    internal static bool CompatibleDocumentTypes(string? contentType, string? metadataType) =>
        contentType is null || metadataType is null ||
        TryParseDocumentMediaType(contentType, out var actual) &&
        TryParseDocumentMediaType(metadataType, out var declared) &&
        RegistryDomainRules.SameContentType(declared, actual);

    private static bool TryParseDocumentMediaType(string value,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out MediaTypeHeaderValue? parsed) =>
        FederationJson.TryParseConcreteMediaType(value, out parsed) &&
        !value.Any(static character => character > '~' || character < ' ' && character != '\t');

    internal static bool IsCanonicalBase64(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        if (text.Length == 0) { return true; }
        if ((text.Length & 3) != 0) { return false; }
        var length = text.Length;
        if (text[^1] == '=') { length -= text[^2] == '=' ? 2 : 1; }
        var last = 0;
        foreach (var character in text.AsSpan(0, length))
        {
            last = alphabet.IndexOf(character, StringComparison.Ordinal);
            if (last < 0) { return false; }
        }
        return (text.Length - length) switch
        {
            1 => (last & 3) == 0,
            2 => (last & 15) == 0,
            _ => true
        };
    }

    private static void Object(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("An MQTT reply member must be an object.");
        }
    }

    private static JsonElement Field(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) ? field : throw Invalid($"An MQTT reply is missing '{name}'.");

    private static string Text(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.String } field && field.GetString() is { Length: > 0 } text
        ? text : throw Invalid($"MQTT reply member '{name}' must be a nonempty string.");

    private static RegistryException Invalid(string message) => new(new("invalid_package", "", message));
}
