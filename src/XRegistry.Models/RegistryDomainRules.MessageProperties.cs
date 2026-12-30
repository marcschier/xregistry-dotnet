// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Models;

public static partial class RegistryDomainRules
{
    private static readonly Dictionary<string, RegistryValueType> PropertyTypes =
        Enum.GetValues<RegistryValueType>().ToDictionary(ModelTypes.Name, StringComparer.Ordinal);

    private readonly record struct MessageProperty(JsonElement Declaration, string Section, string Name, string Path)
    {
        internal bool CloudEvent => Section == "envelopemetadata";
        internal bool ArrayItem => Section is "headers" or "query" or "user_properties";
        internal bool FixedTemplate => Section is "query" or "user_properties";

        internal string DefaultType => Section switch
        {
            "envelopemetadata" when Name is "source" or "dataschema" => "uritemplate",
            "envelopemetadata" when Name == "time" => "timestamp",
            "properties" when Name == "user-id" => "binary",
            "properties" when Name is "to" or "reply-to" or "reply-to-group-id" => "stringtemplate",
            "properties" when Name is "absolute-expiry-time" or "creation-time" => "timestamp",
            "properties" when Name == "group-sequence" => "integer",
            "query" or "user_properties" => "stringtemplate",
            _ => "string",
        };

        internal bool Required => CloudEvent && Name is "specversion" or "id" or "source" or "type";

        internal JsonNode Node(JsonObject root)
        {
            var section = CloudEvent ? root[Section] : root["protocoloptions"]![Section];
            return ArrayItem ? section![int.Parse(Name, CultureInfo.InvariantCulture)]! : section![Name]!;
        }
    }

    // Core deletes null object attributes, but a null member inside a declaration is never a deletion.
    internal static void PrepareMessageWrite(JsonObject metadata, CancellationToken cancellationToken)
    {
        if (Selected("envelope", "CloudEvents/1.0") && metadata["envelopemetadata"] is JsonObject envelope)
        {
            RemoveClearedDeclarations(envelope);
        }
        if (metadata["protocoloptions"] is not JsonObject options) { return; }
        if (Selected("protocol", "AMQP/1.0") && options["properties"] is JsonObject properties)
        {
            RemoveClearedDeclarations(properties);
        }
        if (Selected("protocol", "HTTP") && options["query"] is JsonArray query)
        {
            for (var index = 0; index < query.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (query[index] is not JsonObject declaration) { continue; }
                foreach (var member in declaration)
                {
                    if (member.Value is null)
                    {
                        throw Invalid("Query declaration members must not be null.",
                            At("/protocoloptions/query/" + index.ToString(CultureInfo.InvariantCulture), member.Key));
                    }
                }
            }
        }

        bool Selected(string name, string expected) =>
            metadata[name] is JsonValue value && value.TryGetValue<string>(out var selected) &&
            string.Equals(selected, expected, StringComparison.OrdinalIgnoreCase);

        void RemoveClearedDeclarations(JsonObject declarations)
        {
            foreach (var name in declarations.Where(static pair => pair.Value is null).Select(static pair => pair.Key).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                declarations.Remove(name);
            }
        }
    }

    /// <summary>Applies the Message domain's declaration defaults without interpreting opaque schema contents or acquiring references.</summary>
    public static RegistryJson CompleteMessageMetadata(RegistryJson metadata, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        cancellationToken.ThrowIfCancellationRequested();
        limits ??= new();
        var bounded = RegistryJson.FromElement(metadata.RootElement, limits);
        ValidateMessageMetadata(bounded.RootElement, cancellationToken);
        var result = JsonNode.Parse(bounded.RootElement.GetRawText())!.AsObject();
        foreach (var property in PropertyDeclarations(bounded.RootElement))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = property.Node(result);
            if (!property.FixedTemplate) { node["type"] ??= property.DefaultType; }
            node["required"] ??= property.Required;
            if (property.CloudEvent && !property.Declaration.TryGetProperty("value", out _))
            {
                if (property.Name == "specversion") { node["value"] = "1.0"; }
                if (property.Name == "time") { node["value"] = "0000-01-01T00:00:00Z"; }
            }
        }
        return RegistryJson.Create(writer => result.WriteTo(writer), limits);
    }

    private static IEnumerable<MessageProperty> PropertyDeclarations(JsonElement message)
    {
        if (SelectorIs(message, "envelope", "CloudEvents/1.0") && TryObject(message, "envelopemetadata", out var envelope))
        {
            foreach (var property in envelope.EnumerateObject())
            {
                if (property.Name.Length == 0 || property.Name.Any(static c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c)))
                {
                    throw Invalid("CloudEvents attribute names must be lowercase alphanumeric.", At("/envelopemetadata", property.Name));
                }
                yield return new(property.Value, "envelopemetadata", property.Name, At("/envelopemetadata", property.Name));
            }
        }
        if (!TryObject(message, "protocoloptions", out var options)) { yield break; }
        var protocol = AsciiCase.ToUpper(OptionalText(message, "protocol", "/protocol"));
        string[] sections = protocol switch
        {
            "AMQP/1.0" => ["properties", "application-properties", "message-annotations", "delivery-annotations", "footer"],
            "MQTT/5.0" => ["user_properties"],
            "HTTP" => ["headers", "query"],
            "KAFKA" or "NATS" => ["headers"],
            _ => []
        };
        foreach (var section in sections)
        {
            if (!options.TryGetProperty(section, out var collection) ||
                section == "query" && collection.ValueKind == JsonValueKind.Null) { continue; }
            var path = "/protocoloptions/" + section;
            if (protocol != "AMQP/1.0")
            {
                if (collection.ValueKind != JsonValueKind.Array) { throw Invalid("This property collection must be an array.", path); }
                var index = 0;
                foreach (var item in collection.EnumerateArray())
                {
                    var name = (index++).ToString(CultureInfo.InvariantCulture);
                    yield return new(item, section, name, At(path, name));
                }
                continue;
            }
            if (collection.ValueKind != JsonValueKind.Object) { throw Invalid("AMQP property declarations must form an object.", path); }
            foreach (var property in collection.EnumerateObject())
            {
                if (section is "message-annotations" or "delivery-annotations" or "footer" &&
                    property.Name.Any(static c => !char.IsAscii(c)))
                {
                    throw Invalid("AMQP annotation keys must be ASCII symbols.", At(path, property.Name));
                }
                if (section == "properties" && property.Name is not ("message-id" or "user-id" or "to" or "subject" or "reply-to" or
                    "correlation-id" or "content-type" or "content-encoding" or "absolute-expiry-time" or "creation-time" or
                    "group-id" or "group-sequence" or "reply-to-group-id"))
                {
                    throw Invalid("Unknown fixed AMQP property.", At(path, property.Name));
                }
                yield return new(property.Value, section, property.Name, At(path, property.Name));
            }
        }
    }

    private static void ValidateMessageProperties(JsonElement message, CancellationToken cancellationToken)
    {
        foreach (var property in PropertyDeclarations(message))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (declaration, section, name, path) = property;
            if (declaration.ValueKind != JsonValueKind.Object) { throw Invalid("A property declaration must be an object.", path); }
            foreach (var field in declaration.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Null && !(field.Name == "value" && section == "application-properties"))
                {
                    throw Invalid("Only an AMQP application property value can be literal null.", At(path, field.Name));
                }
                if (field.Name is not ("description" or "required" or "specurl" or "value") &&
                    !(field.Name == "type" && !property.FixedTemplate) && !(property.ArrayItem && field.Name == "name"))
                {
                    throw Invalid("Unknown property declaration member.", At(path, field.Name));
                }
            }
            _ = OptionalText(declaration, "description", At(path, "description"));
            if (declaration.TryGetProperty("specurl", out var specification))
            {
                Scalar("uri", specification, At(path, "specurl"), cancellationToken);
            }
            if (declaration.TryGetProperty("required", out var required) &&
                (required.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                 property.Required && required.ValueKind == JsonValueKind.False))
            {
                throw Invalid("The required flag must be boolean and cannot relax a mandatory attribute.", At(path, "required"));
            }
            if (property.ArrayItem)
            {
                var atName = At(path, "name");
                var headerName = OptionalText(declaration, "name", atName) ?? throw Invalid("A declaration needs a name.", atName);
                ValidatePropertyText(headerName, atName, cancellationToken);
                if (section == "headers" && SelectorIs(message, "protocol", "HTTP")) { ValidateHttpToken(headerName, atName); }
                else { _ = TemplateLiteral(headerName, atName, true); }
            }
            var type = OptionalText(declaration, "type", At(path, "type")) ?? property.DefaultType;
            if (!AllowedPropertyType(property, type, SelectorIs(message, "protocol", "KAFKA")))
            {
                throw Invalid("This type is not permitted for the property.", At(path, "type"));
            }
            if (!declaration.TryGetProperty("value", out var value) || value.ValueKind == JsonValueKind.Null) { continue; }
            var at = At(path, "value");
            if (property.CloudEvent && name == "specversion" && (value.ValueKind != JsonValueKind.String || value.GetString() != "1.0"))
            {
                throw Invalid("CloudEvents specversion must be 1.0.", at);
            }
            if (property.CloudEvent && name is "id" or "source" or "type" or "subject" or "dataschema" &&
                value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0)
            {
                throw Invalid("The declared CloudEvents context attribute value must not be empty.", at);
            }
            ValidatePropertyValue(property, value, type, at, cancellationToken);
        }
    }

    private static bool AllowedPropertyType(MessageProperty property, string type, bool kafka)
    {
        if (property.Section == "properties")
        {
            return property.Name switch
            {
                "message-id" => type is "ulong" or "uuid" or "binary" or "string" or "stringtemplate",
                "user-id" or "correlation-id" => type is "binary" or "string" or "stringtemplate",
                "content-encoding" or "absolute-expiry-time" or "creation-time" or "group-sequence" => type == property.DefaultType,
                _ => type is "string" or "stringtemplate"
            };
        }
        if (!PropertyTypes.TryGetValue(type, out var kind))
        {
            return type == "number" && !property.CloudEvent && !property.ArrayItem;
        }
        if (property.CloudEvent)
        {
            return property.Name switch
            {
                "specversion" => type == "string",
                "time" => type == "timestamp",
                "id" => type is "string" or "stringtemplate",
                "source" or "dataschema" => type is "string" or "uri" or "uriabsolute" or "uritemplate",
                "type" or "subject" or "datacontenttype" => IsTextProperty(type),
                _ => true
            };
        }
        if (property.ArrayItem) { return IsTextProperty(type) || type == "any" || kafka && type == "binary"; }
        return property.Section != "application-properties" || kind is not (RegistryValueType.Array or RegistryValueType.Object or RegistryValueType.Map);
    }

    private static bool IsTextProperty(string type) => type is "string" or "stringtemplate" or "uri" or "uriabsolute" or
        "urirelative" or "uritemplate" or "url" or "urlabsolute" or "urlrelative" or "timestamp" or "xid" or "xidtype";

    private static void ValidatePropertyValue(MessageProperty property, JsonElement value, string type, string path,
        CancellationToken cancellationToken)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var valid = type switch
        {
            "any" when property.ArrayItem => text is not null,
            "any" when property.Section == "application-properties" => value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object),
            "any" => true,
            "array" => value.ValueKind == JsonValueKind.Array && ValidArray(value, cancellationToken),
            "object" or "map" => value.ValueKind == JsonValueKind.Object,
            "integer" when property.Section == "properties" => IntegerRange(value, 0, uint.MaxValue),
            "integer" when property.CloudEvent => IntegerRange(value, int.MinValue, int.MaxValue),
            "ulong" => IntegerRange(value, 0, ulong.MaxValue),
            "number" => value.ValueKind == JsonValueKind.Number,
            "uuid" => text is not null && Guid.TryParseExact(text, "D", out _),
            "timestamp" when text == "0000-01-01T00:00:00Z" => true,
            "url" or "urlabsolute" when text?.StartsWith("urn:", StringComparison.OrdinalIgnoreCase) == true => false,
            _ => ScalarValues.Matches(PropertyTypes[type], value)
        };
        if (!valid) { throw Invalid("The literal value does not match its Message property type.", path); }
        if (text is null) { return; }
        ValidatePropertyText(text, path, cancellationToken);
        var literal = type is "stringtemplate" or "uritemplate" ? TemplateLiteral(text, path, true) : text;
        if (property.Section == "headers" && type == "string") { _ = TemplateLiteral(text, path, false); }
        if (property.CloudEvent && property.Name is "source" or "dataschema" &&
            (!UriSyntax.IsReference(literal, out var absolute) || property.Name == "dataschema" && !absolute && literal == text))
        {
            throw Invalid("CloudEvents source must be a URI reference and dataschema must be absolute.", path);
        }
    }

    private static bool ValidArray(JsonElement value, CancellationToken cancellationToken)
    {
        JsonValueKind? kind = null;
        foreach (var item in value.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = item.ValueKind == JsonValueKind.False ? JsonValueKind.True : item.ValueKind;
            if (current == JsonValueKind.Null || kind is not null && current != kind) { return false; }
            kind = current;
        }
        return true;
    }

    private static void ValidatePropertyText(string text, string path, CancellationToken cancellationToken)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rune.Value < 0x20 || rune.Value is >= 0x7f and <= 0x9f or >= 0xfdd0 and <= 0xfdef ||
                (rune.Value & 0xffff) >= 0xfffe)
            {
                throw Invalid("The property string contains a forbidden control or Unicode noncharacter.", path);
            }
        }
    }

    private static bool IntegerRange(JsonElement value, BigInteger minimum, BigInteger maximum)
    {
        if (value.ValueKind != JsonValueKind.Number) { return false; }
        var number = RegistryNumber.FromElement(value);
        if (!number.IsInteger) { return false; }
        var integer = number.ToBigInteger();
        return integer >= minimum && integer <= maximum;
    }

    private static void Scalar(string type, JsonElement value, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ScalarValues.Matches(PropertyTypes[type], value))
        {
            throw Invalid("The declared property value has invalid " + type + " syntax.", path);
        }
    }
}
