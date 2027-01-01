// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Models;

public static partial class RegistryDomainRules
{
    internal static MessagePropertyBinding BindMessageProperties(MessageMaterializationResult definition,
        RegistryJson? values, RegistryJson? variables, TimeProvider? clock, RegistryJsonLimits limits,
        string? cloudEventsMode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        cancellationToken.ThrowIfCancellationRequested();
        if (!definition.IsComplete || MessageDefinitionMaterializer.IsUnresolvedCrossReference(definition.Original))
        {
            throw Invalid("A complete Message inheritance chain is required.", "/basemessage");
        }
        var source = RegistryJson.FromElement(definition.Metadata.RootElement, limits).RootElement;
        var metadata = JsonNode.Parse(source.GetRawText(), documentOptions: new() { MaxDepth = limits.MaxDepth })!.AsObject();
        if (cloudEventsMode is not null)
        {
            if (cloudEventsMode is not ("binary" or "structured") || !SelectorIs(source, "envelope", "CloudEvents/1.0") ||
                metadata["envelopeoptions"]?["mode"]?.GetValue<string>() is { } declared && declared != cloudEventsMode)
            {
                throw Invalid("The binding mode must agree with the CloudEvents declaration.", "/envelopeoptions/mode");
            }
            metadata["envelopeoptions"] ??= new JsonObject();
            if (cloudEventsMode == "binary" && metadata["envelopeoptions"]!["format"] is not null)
            {
                throw Invalid("Binary mode cannot select a structured envelope format.", "/envelopeoptions/format");
            }
            metadata["envelopeoptions"]!["mode"] = cloudEventsMode;
            if (cloudEventsMode == "binary" && metadata["datacontenttype"] is { } media)
            {
                var envelope = metadata["envelopemetadata"]!;
                envelope["datacontenttype"] ??= new JsonObject { ["type"] = "string", ["required"] = false };
                envelope["datacontenttype"]!["value"] ??= media.DeepClone();
            }
            source = RegistryJson.Create(writer => metadata.WriteTo(writer), limits).RootElement;
        }
        var supplied = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (values is not null)
        {
            var input = RegistryJson.FromElement(values.RootElement, limits).RootElement;
            RequireMetadataObject(input);
            foreach (var member in input.EnumerateObject()) { supplied.Add(member.Name, member.Value); }
        }
        if (variables is not null)
        {
            variables = RegistryJson.FromElement(variables.RootElement, limits);
        }
        var protocol = AsciiCase.ToUpper(definition.Constraints.Protocol);
        var expansion = EndpointTemplateExpansion.Create(variables, new()
        {
            JsonLimits = limits,
            MaxExpansionBytes = limits.MaxBytes,
            MaxExpandedStringBytes = limits.MaxBytes
        }, protocol, cancellationToken);
        var bound = new JsonObject();
        string? now = null;
        foreach (var property in PropertyDeclarations(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var declaration = property.Declaration;
            var output = property.Node(metadata);
            var type = property.FixedTemplate ? property.DefaultType : declaration.GetProperty("type").GetString()!;
            if (property.ArrayItem)
            {
                var name = declaration.GetProperty("name").GetString()!;
                var rendered = Expand(name, property.Path + "/name", false);
                if (rendered.Length == 0) { throw Invalid("The property name cannot be empty.", property.Path + "/name"); }
                output["name"] = rendered;
            }
            var constrained = declaration.TryGetProperty("value", out var literal);
            var currentTime = type == "timestamp" && literal.ValueKind == JsonValueKind.String &&
                literal.ValueEquals("0000-01-01T00:00:00Z");
            var present = supplied.Remove(property.Path, out var actual);
            var required = declaration.GetProperty("required").GetBoolean();
            if (!present && (!constrained || clock is null))
            {
                if (required || constrained && !currentTime)
                {
                    throw Invalid("A required or constrained Message property is missing.", property.Path);
                }
                output.AsObject().Remove("value");
                continue;
            }
            JsonNode? expected = output["value"];
            if (currentTime)
            {
                if (clock is null)
                {
                    if (actual.ValueKind != JsonValueKind.String || !ScalarValues.TryTimestamp(actual.GetString()!, out _))
                    {
                        throw Invalid("A concrete timestamp is required.", property.Path);
                    }
                    constrained = false;
                }
                else
                {
                    now ??= clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
                    expected = JsonValue.Create(now);
                }
            }
            else if (literal.ValueKind == JsonValueKind.String &&
                (type is "stringtemplate" or "uritemplate" || type == "string" && property.Section == "headers"))
            {
                expected = JsonValue.Create(Expand(literal.GetString()!, property.Path, type == "uritemplate"));
            }
            var value = Bind(property.Path, expected, constrained, present, actual);
            if (type == "timestamp" && value is JsonValue stamp && stamp.TryGetValue<string>(out var text) &&
                text == "0000-01-01T00:00:00Z")
            {
                throw Invalid("The timestamp sentinel is not a runtime value.", property.Path);
            }
            if (type == "uritemplate" && value is JsonValue uri && uri.TryGetValue<string>(out var reference) &&
                !UriSyntax.IsReference(reference, out _))
            {
                throw Invalid("The expanded property must be a URI reference.", property.Path);
            }
            output["value"] = value;
        }

        if (metadata["protocoloptions"] is JsonObject options)
        {
            if (protocol == "AMQP/1.0" && options["header"] is JsonObject header)
            {
                BindFixed(header, "/protocoloptions/header", ["durable", "priority", "ttl", "first-acquirer", "delivery-count"]);
            }
            if (protocol is "MQTT/3.1.1" or "MQTT/5.0")
            {
                BindFixed(options, "/protocoloptions", ["qos", "retain"]);
                if (protocol == "MQTT/5.0")
                {
                    BindFixed(options, "/protocoloptions", ["payload_format_indicator", "message_expiry_interval", "correlation_data_binary"]);
                }
            }
            if (protocol == "KAFKA") { BindFixed(options, "/protocoloptions", ["partition", "key_binary"]); }
            foreach (var name in MessageTextFields(protocol))
            {
                if (options[name] is not JsonValue field) { continue; }
                var path = "/protocoloptions/" + name;
                var expected = JsonValue.Create(Expand(field.GetValue<string>(), path, name == "path"));
                var present = supplied.Remove(path, out var actual);
                options[name] = Bind(path, expected, true, present, actual);
            }
        }
        if (supplied.Count != 0)
        {
            throw Invalid("The supplied value does not identify a declared Message property.", supplied.Keys.First());
        }
        var resolved = RegistryJson.Create(writer => metadata.WriteTo(writer), limits);
        ValidateMessageMetadata(resolved.RootElement, cancellationToken);
        if (SelectorIs(source, "envelope", "CloudEvents/1.0") &&
            bound["/envelopemetadata/dataschema"] is JsonValue schema &&
            definition.Constraints.DataSchemaUri is { } locator &&
            (MessageDefinitionMaterializer.ResolveSchemaUri(locator,
                definition.PropertySources.GetValueOrDefault("/dataschemauri", definition.Original)) is not { } address ||
             !SameSchemaUri(schema.GetValue<string>(), address)))
        {
            throw Invalid("The bound dataschema must identify the declared schema object.", "/envelopemetadata/dataschema");
        }
        return new(definition, RegistryJson.Create(writer => bound.WriteTo(writer), limits), resolved);

        void BindFixed(JsonObject attributes, string prefix, string[] names)
        {
            foreach (var name in names)
            {
                if (attributes[name] is not { } expected) { continue; }
                var path = prefix + "/" + name;
                var present = supplied.Remove(path, out var actual);
                _ = Bind(path, expected, true, present, actual);
            }
        }

        string Expand(string text, string path, bool uri)
        {
            var result = expansion.Expand(text, path, uri, raw: !uri);
            if (result.AsSpan().ContainsAny('{', '}'))
            {
                throw Invalid("A bound template cannot introduce another placeholder.", path);
            }
            return result;
        }

        JsonNode? Bind(string path, JsonNode? expected, bool constrained, bool present, JsonElement actual)
        {
            if (clock is null && !present) { throw Invalid("A declared Message property is missing.", path); }
            var value = present ? JsonNode.Parse(actual.GetRawText(), documentOptions: new() { MaxDepth = limits.MaxDepth }) :
                expected?.DeepClone();
            if (present && constrained && !JsonNode.DeepEquals(value, expected))
            {
                throw Invalid("The Message property differs from its declared value.", path);
            }
            bound[path] = value?.DeepClone();
            return value;
        }
    }
}
