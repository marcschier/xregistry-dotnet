// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Models;

public static partial class MessageDefinitionMaterializer
{
    // The protocols whose options hold property declarations, as in RegistryDomainRules.PropertyDeclarations.
    private static readonly string[] DeclarationProtocols = ["AMQP/1.0", "HTTP", "NATS", "KAFKA", "MQTT/5.0"];

    private static readonly string[] AmqpDeclarationSections =
        ["properties", "application-properties", "message-annotations", "delivery-annotations", "footer"];

    private static readonly string[] HeaderDeclarationSections = ["headers"];

    private static readonly string[] HttpDeclarationSections = ["headers", "query"];

    private static readonly string[] UserPropertyDeclarationSections = ["user_properties"];

    private static string[] DeclarationSections(string protocol) => protocol switch
    {
        "AMQP/1.0" => AmqpDeclarationSections,
        "MQTT/5.0" => UserPropertyDeclarationSections,
        "HTTP" => HttpDeclarationSections,
        _ => HeaderDeclarationSections
    };

    private sealed partial class Operation
    {
        internal RegistryJson CompleteAvailableDeclarations(RegistryJson metadata)
        {
            var declarations = CompleteDeclarations(metadata, null);
            if (declarations is null) { return metadata; }
            var result = JsonNode.Parse(metadata.RootElement.GetRawText())!.AsObject();
            RestoreDeclarations(result, declarations.RootElement);
            return RegistryJson.Create(writer => result.WriteTo(writer), options.JsonLimits);
        }

        private RegistryJson? CompleteDeclarations(RegistryJson metadata,
            IReadOnlyDictionary<string, RegistryAttributeDefinition>? attributes)
        {
            var root = metadata.RootElement;
            var projection = new JsonObject();
            if (EffectiveSelector(root, attributes, "envelope", "CloudEvents/1.0") &&
                root.TryGetProperty("envelopemetadata", out var envelope))
            {
                Count(envelope);
                projection["envelope"] = "CloudEvents/1.0";
                projection["envelopemetadata"] = JsonNode.Parse(envelope.GetRawText());
            }
            var selected = DeclarationProtocols.FirstOrDefault(name => EffectiveSelector(root, attributes, "protocol", name));
            if (selected is not null &&
                root.TryGetProperty("protocoloptions", out var protocolOptions) && protocolOptions.ValueKind == JsonValueKind.Object)
            {
                var protocol = new JsonObject();
                foreach (var name in DeclarationSections(selected))
                {
                    if (protocolOptions.TryGetProperty(name, out var section))
                    {
                        Count(section);
                        protocol[name] = JsonNode.Parse(section.GetRawText());
                    }
                }
                if (protocol.Count != 0)
                {
                    projection["protocol"] = selected;
                    projection["protocoloptions"] = protocol;
                }
            }
            return projection.Count == 0 ? null : RegistryDomainRules.CompleteMessageMetadata(
                RegistryJson.Create(writer => projection.WriteTo(writer), options.JsonLimits),
                options.JsonLimits, cancellationToken);
        }

        private void RestoreDeclarations(JsonObject normalized, JsonElement declarations)
        {
            if (Selected(declarations, "envelope", "CloudEvents/1.0") &&
                declarations.TryGetProperty("envelopemetadata", out var envelope))
            {
                Count(envelope);
                normalized["envelopemetadata"] = JsonNode.Parse(envelope.GetRawText());
            }
            var selected = DeclarationProtocols.FirstOrDefault(name => Selected(declarations, "protocol", name));
            if (selected is null ||
                !declarations.TryGetProperty("protocoloptions", out var protocolOptions) ||
                protocolOptions.ValueKind != JsonValueKind.Object ||
                normalized["protocoloptions"] is not JsonObject protocol)
            {
                return;
            }
            foreach (var name in DeclarationSections(selected))
            {
                if (protocolOptions.TryGetProperty(name, out var section))
                {
                    Count(section);
                    protocol[name] = JsonNode.Parse(section.GetRawText());
                }
            }
        }

        private static bool Selected(JsonElement metadata, string name, string expected) =>
            metadata.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            string.Equals(value.GetString(), expected, StringComparison.OrdinalIgnoreCase);

        private static bool EffectiveSelector(JsonElement metadata,
            IReadOnlyDictionary<string, RegistryAttributeDefinition>? attributes, string name, string expected)
        {
            var present = metadata.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;
            if (!present && attributes is not null && attributes.TryGetValue(name, out var definition))
            {
                value = definition.DefaultValue;
            }
            return value.ValueKind == JsonValueKind.String &&
                string.Equals(value.GetString(), expected, StringComparison.OrdinalIgnoreCase);
        }
    }
}
