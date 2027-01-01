// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace XRegistry.Models;

public static partial class RegistryDomainRules
{
    /// <summary>The model compatibility identifier used by the built-in Descriptor server preset.</summary>
    public const string DescriptorModelUri = "https://xregistry.invalid/spec/workingdrafts/models/descriptor/model.json";
    private static readonly UTF8Encoding s_descriptorUtf8 = new(false, true);

    /// <summary>Checks Registry Descriptor Version metadata without retrieving linked documents.</summary>
    public static void ValidateDescriptorMetadata(JsonElement metadata, CancellationToken cancellationToken = default) =>
        ValidateDescriptor(metadata, null, versionAttributes: true, cancellationToken);

    /// <summary>Validates the optional bundle extension's entry map before acquiring linked documents.</summary>
    public static void ValidateDescriptorBundleMetadata(JsonElement metadata, CancellationToken cancellationToken = default)
    {
        ValidateDescriptorMetadata(metadata, cancellationToken);
        ValidateBundleExtension(metadata, null, cancellationToken);
    }

    internal static void ValidateDescriptorDocument(JsonElement document, CancellationToken cancellationToken,
        bool bundleEntries = false)
    {
        ValidateDescriptor(document, null, versionAttributes: false, cancellationToken);
        if (bundleEntries) { ValidateBundleExtension(document, null, cancellationToken); }
    }

    private static void ValidateBundleExtension(JsonElement metadata, RegistryJsonLimits? limits, CancellationToken token)
    {
        if (metadata.TryGetProperty("entries", out var entries))
        {
            ValidateDescriptorLinks("entries", entries, limits, token);
        }
        if (metadata.TryGetProperty("bundleurl", out var bundleUrl) && !IsDescriptorHttpUrl(bundleUrl))
        {
            throw Invalid("A Descriptor bundle URL must be an absolute HTTP(S) URL without a fragment.", "/bundleurl");
        }
    }

    /// <summary>Rechecks a catalog filter hit against an exact decoded entity URI without normalization.</summary>
    public static bool MatchesDescriptorEntity(JsonElement metadata, string entityId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        ValidateDescriptorMetadata(metadata, cancellationToken);
        return metadata.TryGetProperty("entityid", out var value) && value.ValueKind == JsonValueKind.String &&
            value.ValueEquals(entityId);
    }

    /// <summary>Compares a CloudEvent source with the entityid of the Descriptor designated by the event stream rules.</summary>
    /// <remarks>Use only when the stream identifies its source with the described entity.
    /// A missing or invalid input raises a diagnostic; only unequal valid values return false.</remarks>
    public static bool MatchesDescriptorEventSource(JsonElement designatedDescriptor, string source,
        CancellationToken cancellationToken = default)
    {
        ValidateDescriptorMetadata(designatedDescriptor, cancellationToken);
        if (!designatedDescriptor.TryGetProperty("entityid", out var identity) || identity.ValueKind == JsonValueKind.Null)
        {
            throw Invalid("The designated Descriptor has no entity identity to compare.", "/entityid");
        }
        if (string.IsNullOrEmpty(source) || !UriSyntax.IsReference(source, out _))
        {
            throw Invalid("The CloudEvent source must be a nonempty URI-reference.", "/source");
        }
        return identity.ValueEquals(source);
    }

    /// <summary>Checks the exact asset URL across the named asset map. A hit does not identify the entity.</summary>
    public static bool MatchesDescriptorAssetUrl(JsonElement metadata, string assetUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetUrl);
        ValidateDescriptorMetadata(metadata, cancellationToken);
        if (metadata.TryGetProperty("usdasset", out var assets) && assets.ValueKind == JsonValueKind.Object)
        {
            foreach (var asset in assets.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (asset.Value.GetProperty("url").ValueEquals(assetUrl)) { return true; }
            }
        }
        return false;
    }

    /// <summary>Checks a complete Descriptor bundle and the root affordances selected by its WoT entries.</summary>
    /// <remarks>The byte limit applies to each embedded document after decoding Base64 when present.
    /// JSON structure limits apply to both embedded JSON values and byte-preserving JSON documents.
    /// This check does not retrieve URLs or establish
    /// authorization, freshness, or full linked-document conformance.</remarks>
    public static void ValidateDescriptorBundle(RegistryJson bundle, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        ValidateDescriptor(bundle.RootElement, limits, versionAttributes: false, cancellationToken);
        ValidateBundleExtension(bundle.RootElement, limits, cancellationToken);
    }

    private static void ValidateDescriptor(JsonElement metadata, RegistryJsonLimits? bundleLimits,
        bool versionAttributes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireMetadataObject(metadata);
        if (metadata.TryGetProperty("entityid", out var identity) && identity.ValueKind != JsonValueKind.Null &&
            !IsDescriptorUri(identity, allowFragment: false))
        {
            throw Invalid("A Descriptor entityid must be an absolute URI without a fragment.", "/entityid");
        }

        if (metadata.TryGetProperty("entitytype", out var type) && type.ValueKind != JsonValueKind.Null &&
            (identity.ValueKind != JsonValueKind.String || !IsDescriptorUri(type, allowFragment: true)))
        {
            throw Invalid("A Descriptor entitytype must be an absolute URI and requires entityid.", "/entitytype");
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in metadata.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = At("", property.Name);
            if (property.Name.Length == 0 || !names.Add(property.Name))
            {
                throw Invalid("Descriptor properties require nonempty, unique names.", path);
            }
            if (versionAttributes && !RegistryNames.IsAttribute(property.Name))
            {
                throw Invalid("A Descriptor Version property must have a valid Core attribute name.", path);
            }
            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                if (!versionAttributes && property.Name is "thingdescription" or "thingmodel" or "opcua" or "usdasset")
                {
                    throw Invalid("A present Descriptor extension must be an object.", path);
                }
                continue;
            }
            switch (property.Name)
            {
                case "endpoint" or "message":
                    if (!IsDescriptorHttpUrl(property.Value))
                    {
                        throw Invalid("A Descriptor link requires an absolute, fragment-free HTTP(S) URL.", path);
                    }
                    break;
                case "opcua":
                    if (property.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw Invalid("The OPC UA Descriptor property must be an object.", path);
                    }
                    ValidateDescriptorOpcUaWriter(property.Value, path);
                    break;
                case "schema" when bundleLimits is not null:
                case "thingdescription" or "thingmodel" or "usdasset":
                    ValidateDescriptorLinks(property.Name, property.Value, bundleLimits, cancellationToken);
                    break;
            }
        }
    }

    private static void ValidateDescriptorLinks(string propertyName, JsonElement entries,
        RegistryJsonLimits? bundleLimits, CancellationToken cancellationToken)
    {
        if (entries.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("A Descriptor link map must be an object.", "/" + propertyName);
        }
        if (propertyName == "thingdescription" && !entries.EnumerateObject().Any())
        {
            throw Invalid("A present thingdescription map must contain at least one entry.", "/thingdescription");
        }
        var entryNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = "/" + propertyName + "/" + entry.Name.Replace("~", "~0", StringComparison.Ordinal)
                .Replace("/", "~1", StringComparison.Ordinal);
            if (entry.Name.Length == 0 || !entryNames.Add(entry.Name) ||
                propertyName == "entries" && !RegistryNames.IsAttribute(entry.Name, extended: true))
            {
                throw Invalid("Descriptor link names must be nonempty and unique.", path);
            }
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("A Descriptor link entry must be an object.", path);
            }
            var kind = propertyName;
            if (propertyName == "entries")
            {
                if (!entry.Value.TryGetProperty("class", out var entryClass) || entryClass.ValueKind != JsonValueKind.String ||
                    entryClass.GetString() is not { Length: > 0 } className || className.EnumerateRunes().Take(64).Count() > 63)
                {
                    throw Invalid("A Descriptor bundle entry class must contain 1 to 63 characters.", path + "/class");
                }
                kind = className;
            }
            var hasUrl = entry.Value.TryGetProperty("url", out var url);
            if (hasUrl ? kind == "opcuawriter" || !IsDescriptorHttpUrl(url) :
                kind is "schema" or "endpoint" or "thingdescription" or "thingmodel" or "usdasset")
            {
                throw Invalid("A linked Descriptor entry requires an absolute HTTP(S) URL without a fragment.", path + "/url");
            }
            var hasDocument = entry.Value.TryGetProperty("document", out var document);
            if (hasDocument && (bundleLimits is null || !hasUrl))
            {
                throw Invalid("Only linked entries in a Descriptor bundle can contain a document.", path + "/document");
            }
            if (bundleLimits is not null && hasUrl && !hasDocument)
            {
                throw Invalid("A linked entry in a Descriptor bundle requires a document.", path + "/document");
            }
            if (kind is "thingdescription" or "thingmodel")
            {
                if (entry.Value.TryGetProperty("affordanceselector", out var selector) &&
                    (selector.ValueKind != JsonValueKind.String || !IsAffordanceSelector(selector.GetString()!)))
                {
                    throw Invalid("A WoT Descriptor selector must be a JSON Pointer to one root affordance.", path + "/affordanceselector");
                }
                if (entry.Value.TryGetProperty("planurl", out var planUrl) && !IsDescriptorHttpUrl(planUrl))
                {
                    throw Invalid("A WoT Descriptor plan URL must be an absolute HTTP(S) URL without a fragment.", path + "/planurl");
                }
                if (kind == "thingmodel" && entry.Value.TryGetProperty("type", out var eventType) &&
                    (eventType.ValueKind != JsonValueKind.String || !IsDescriptorWotEventType(eventType.GetString()!)))
                {
                    throw Invalid("A Thing Model event binding requires a valid WoT event type.", path + "/type");
                }
            }
            else if (kind == "usdasset")
            {
                ValidateDescriptorUsdEntry(entry.Value, path, cancellationToken);
            }
            else if (kind == "opcuawriter")
            {
                ValidateDescriptorOpcUaWriter(entry.Value, path);
            }
            if (hasDocument && bundleLimits is not null)
            {
                ValidateDescriptorBundleDocument(entry.Value, kind, document, path, bundleLimits, cancellationToken);
            }
        }
    }

    private static void ValidateDescriptorBundleDocument(JsonElement entry, string className, JsonElement document,
        string entryPath, RegistryJsonLimits limits, CancellationToken cancellationToken)
    {
        var path = entryPath + "/document";
        if (document.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("A bundled document must be an object.", path);
        }
        var checkWoT = className is "thingdescription" or "thingmodel";
        if (!document.TryGetProperty("contenttype", out var type) || type.ValueKind != JsonValueKind.String ||
            !TryDescriptorDocumentMediaType(type.GetString()!, out var isJson, interpretAsJson: checkWoT))
        {
            throw Invalid("A bundled document requires a valid media type.", path + "/contenttype");
        }
        if (document.TryGetProperty("baseurl", out var baseUrl) && !IsDescriptorHttpUrl(baseUrl))
        {
            throw Invalid("A bundled document base URL must be an absolute HTTP(S) URL without a fragment.", path + "/baseurl");
        }
        var hasContent = document.TryGetProperty("content", out var content);
        var hasBytes = document.TryGetProperty("contentbase64", out var bytes);
        if (hasContent == hasBytes || hasContent && !isJson)
        {
            throw Invalid("A bundled document requires exactly one content member appropriate to its media type.", path);
        }

        var base64 = hasBytes && bytes.ValueKind == JsonValueKind.String ? bytes.GetString() : null;
        var decodedSize = 0;
        if (hasBytes && (base64 is null || !ScalarValues.IsCanonicalBase64(base64, out decodedSize)))
        {
            throw Invalid("Bundled document bytes must be canonical Base64.", path + "/contentbase64");
        }
        if (hasBytes && decodedSize > limits.MaxBytes)
        {
            throw Diagnostics.Error("byte_limit", path + "/contentbase64",
                "The bundled document exceeds its decoded byte budget.");
        }
        if (hasContent || base64 is not null && (isJson || checkWoT))
        {
            var contentPath = path + (hasContent ? "/content" : "/contentbase64");
            try
            {
                content = hasContent ? RegistryJson.FromElement(content, limits).RootElement :
                    RegistryJson.Parse(Convert.FromBase64String(base64!), limits).RootElement;
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code is "invalid_json" or "invalid_utf8")
            {
                throw Invalid("The bundled document must contain valid JSON.", contentPath);
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
            {
                throw new RegistryException(exception.Diagnostic with
                {
                    Path = contentPath + exception.Diagnostic.Path
                }, exception);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (checkWoT)
        {
            _ = SelectDescriptorAffordance(entry, content, entryPath);
        }
    }

    internal static bool TryDescriptorDocumentMediaType(string value, out bool isJson, bool interpretAsJson = false)
    {
        isJson = false;
        if (value.Any(static ch => ch is < ' ' or > '~') ||
            !MediaTypeHeaderValue.TryParse(value, out var parsed) || parsed.MediaType is not { } media ||
            media.Contains('*', StringComparison.Ordinal))
        {
            return false;
        }
        isJson = media.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            media.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parsed.Parameters)
        {
            if (parameter.Value is not { Length: > 0 } text || !names.Add(parameter.Name) ||
                (isJson || interpretAsJson) && parameter.Name.Equals("charset", StringComparison.OrdinalIgnoreCase) &&
                !ParameterValue(text).Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Checks that a linked WoT entry selects an existing root affordance in the retrieved JSON.</summary>
    /// <remarks>Does not retrieve the document, expand JSON-LD or establish full TD/TM conformance.</remarks>
    public static void ValidateDescriptorAffordance(JsonElement entry, JsonElement document)
    {
        RequireMetadataObject(entry);
        if (entry.TryGetProperty("class", out var kind) && kind.ValueKind == JsonValueKind.String &&
            kind.GetString() is not ("thingdescription" or "thingmodel")) { return; }
        _ = SelectDescriptorAffordance(entry, document, "");
    }

    /// <summary>Returns the linked WoT entry's selected root declaration, or null when it has no selector.</summary>
    public static JsonElement? SelectDescriptorAffordance(JsonElement entry, JsonElement document) =>
        SelectDescriptorAffordance(entry, document, "");

    private static JsonElement? SelectDescriptorAffordance(JsonElement entry, JsonElement document, string path)
    {
        RequireMetadataObject(entry);
        if (document.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("A linked WoT Descriptor entry requires a JSON object.", path + "/document");
        }
        if (!entry.TryGetProperty("affordanceselector", out var selector))
        {
            return null;
        }
        if (selector.ValueKind != JsonValueKind.String || !IsAffordanceSelector(selector.GetString()!))
        {
            throw Invalid("A WoT Descriptor selector must be a JSON Pointer to one root affordance.", path + "/affordanceselector");
        }

        return ReadWoTAffordance(document, selector.GetString()!, path + "/affordanceselector");
    }

    private static JsonElement ReadWoTAffordance(JsonElement document, string pointer, string path)
    {
        var separator = pointer.IndexOf('/', 1);
        var name = pointer[(separator + 1)..].Replace("~1", "/", StringComparison.Ordinal)
            .Replace("~0", "~", StringComparison.Ordinal);
        if (!document.TryGetProperty(pointer[1..separator], out var affordances) ||
            affordances.ValueKind != JsonValueKind.Object ||
            !affordances.TryGetProperty(name, out var affordance) || affordance.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("A WoT Descriptor selector must identify an existing root affordance.", path);
        }
        return affordance;
    }

    private static bool IsDescriptorUri(JsonElement value, bool allowFragment) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
        (allowFragment || !text.Contains('#', StringComparison.Ordinal)) &&
        UriSyntax.IsReference(text, out var absolute) && absolute;

    private static void ValidateDescriptorOpcUaWriter(JsonElement entry, string path)
    {
        if (entry.TryGetProperty("opcuapublisherid", out var publisher) &&
            (publisher.ValueKind != JsonValueKind.String || !IsDescriptorPublisherId(publisher.GetString()!)))
        {
            throw Invalid("An OPC UA Descriptor PublisherId must have a supported type and canonical value.",
                path + "/opcuapublisherid");
        }

        Name("opcuadatasetwritername");
        Name("opcuadatasetname");
        Number("opcuadatasetwriterid", 1, ushort.MaxValue);
        Number("opcuametadatamajorversion", 0, uint.MaxValue);
        Number("opcuametadataminorversion", 0, uint.MaxValue);

        void Name(string name)
        {
            if (entry.TryGetProperty(name, out var value) &&
                (value.ValueKind != JsonValueKind.String || value.GetString()!.Length == 0))
            {
                throw Invalid("The OPC UA Descriptor name must be a non-empty string.", path + "/" + name);
            }
        }

        void Number(string name, uint minimum, uint maximum)
        {
            if (entry.TryGetProperty(name, out var value) && !InRange(value, minimum, maximum))
            {
                throw Invalid("The OPC UA Descriptor number must be an integer within its native range.", path + "/" + name);
            }
        }

        static bool InRange(JsonElement value, uint minimum, uint maximum)
        {
            if (value.ValueKind != JsonValueKind.Number) { return false; }
            var number = RegistryNumber.FromElement(value);
            if (number.Exponent is < 0 or > 9 || number.Significand < 0 || number.Significand > maximum) { return false; }
            var integer = number.ToBigInteger();
            return integer >= minimum && integer <= maximum;
        }
    }

    private static bool IsDescriptorPublisherId(string publisher)
    {
        var separator = publisher.IndexOf(':');
        if (separator <= 0 || separator == publisher.Length - 1) { return false; }
        var value = publisher.AsSpan(separator + 1);
        var type = publisher.AsSpan(0, separator);
        if (type.SequenceEqual("String"))
        {
            var remainder = value.Length % 4;
            if (remainder == 1) { return false; }
            foreach (var character in value)
            {
                if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')) { return false; }
            }
            var base64 = value.ToString().Replace('-', '+').Replace('_', '/') + new string('=', (4 - remainder) % 4);
            if (!ScalarValues.IsCanonicalBase64(base64)) { return false; }
            try
            {
                return s_descriptorUtf8.GetCharCount(Convert.FromBase64String(base64)) > 0;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }
        var maximum = type switch
        {
            "Byte" => byte.MaxValue,
            "UInt16" => ushort.MaxValue,
            "UInt32" => uint.MaxValue,
            "UInt64" => ulong.MaxValue,
            _ => 0UL
        };
        return value[0] is >= '1' and <= '9' && value.IndexOfAnyExceptInRange('0', '9') < 0 &&
            ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed <= maximum;
    }

    private static bool IsDescriptorHttpUrl(JsonElement value) =>
        IsDescriptorUri(value, allowFragment: false) &&
        Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.Host.Length != 0 && uri.UserInfo.Length == 0;

    private static bool IsAffordanceSelector(string pointer)
    {
        if (pointer.Length == 0 || pointer[0] != '/')
        {
            return false;
        }
        var separator = pointer.IndexOf('/', 1);
        if (separator < 0 || separator == pointer.Length - 1 ||
            pointer[..separator] is not ("/properties" or "/actions" or "/events"))
        {
            return false;
        }
        for (var index = separator + 1; index < pointer.Length; index++)
        {
            if (pointer[index] == '/' ||
                pointer[index] == '~' && (++index == pointer.Length || pointer[index] is not ('0' or '1')))
            {
                return false;
            }
        }
        return true;
    }

    private static void ValidateDescriptorUsdEntry(JsonElement entry, string path, CancellationToken cancellationToken)
    {
        var hasPrim = entry.TryGetProperty("primpath", out var prim);
        var hasMode = entry.TryGetProperty("fieldmode", out var mode);
        var hasMappings = entry.TryGetProperty("fieldmappings", out var mappings);
        if (hasPrim ? !IsPortablePrimPath(prim, absolute: true) : hasMode || hasMappings)
        {
            throw Invalid("OpenUSD Descriptor mappings require an absolute, non-root anchor prim path.", path + "/primpath");
        }
        if (hasMode && (mode.ValueKind != JsonValueKind.String || mode.GetString() != "byname"))
        {
            throw Invalid("OpenUSD Descriptor fieldmode must be byname when present.", path + "/fieldmode");
        }
        if (!hasMappings)
        {
            return;
        }
        var mappingsPath = path + "/fieldmappings";
        if (mappings.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("OpenUSD Descriptor fieldmappings must be an array.", mappingsPath);
        }
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mapping in mappings.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mapping.ValueKind != JsonValueKind.Object ||
                !mapping.TryGetProperty("field", out var field) || field.ValueKind != JsonValueKind.String ||
                field.GetString() is not { Length: > 0 } pointer || !IsFieldPointer(pointer) || !fields.Add(pointer))
            {
                throw Invalid("Each OpenUSD Descriptor mapping requires a unique, nonempty JSON Pointer.", mappingsPath);
            }
            if (!mapping.TryGetProperty("prim", out var descendant) || !IsPortablePrimPath(descendant, absolute: false))
            {
                throw Invalid("Each OpenUSD Descriptor mapping must identify a relative descendant prim path.", mappingsPath);
            }
        }
    }

    private static bool IsPortablePrimPath(JsonElement value, bool absolute)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text ||
            text.StartsWith('/') != absolute)
        {
            return false;
        }
        var remaining = text.AsSpan(absolute ? 1 : 0);
        while (true)
        {
            var separator = remaining.IndexOf('/');
            if (separator < 0) { return IsPortableOpenUsdPrimName(remaining); }
            if (!IsPortableOpenUsdPrimName(remaining[..separator])) { return false; }
            remaining = remaining[(separator + 1)..];
        }
    }

    internal static bool IsPortableOpenUsdPrimName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty) { return false; }
        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];
            if (char.IsAscii(character))
            {
                if (character != '_' && !char.IsAsciiLetter(character) &&
                    (index == 0 || !char.IsAsciiDigit(character)))
                {
                    return false;
                }
            }
            else if (char.IsWhiteSpace(character) || char.IsControl(character) || character == '\uFEFF') { return false; }
        }
        return true;
    }

    private static bool IsFieldPointer(string text)
    {
        if (text[0] != '/')
        {
            return false;
        }
        for (var index = 1; index < text.Length; index++)
        {
            if (text[index] == '~' && (++index == text.Length || text[index] is not ('0' or '1')))
            {
                return false;
            }
        }
        return true;
    }
}
