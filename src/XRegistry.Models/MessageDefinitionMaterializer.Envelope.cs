// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Models;

public static partial class MessageDefinitionMaterializer
{
    private sealed partial class Operation
    {
        private RegistryJson InferEnvelope(RegistryJson metadata, List<RegistryValidationObligation> obligations,
            MessageDefinition definition)
        {
            var root = metadata.RootElement;
            if (!root.TryGetProperty("envelope", out var selector) || selector.ValueKind != JsonValueKind.String ||
                !string.Equals(selector.GetString(), "CloudEvents/1.0", StringComparison.OrdinalIgnoreCase))
            {
                return metadata;
            }
            var result = JsonNode.Parse(root.GetRawText())!.AsObject();
            var envelope = result["envelopemetadata"]!.AsObject();
            var envelopeSource = PropertySource("/envelope", definition);
            foreach (var name in new[] { "specversion", "id", "type", "source", "time" })
            {
                Work();
                if (!envelope.ContainsKey(name))
                {
                    envelope[name] = new JsonObject();
                    PropertySources[At("/envelopemetadata", name)] = envelopeSource;
                }
            }
            var schemaSource = PropertySource("/dataschemauri", definition);
            var locator = root.TryGetProperty("dataschemauri", out var schemaUri) && schemaUri.ValueKind == JsonValueKind.String
                ? ResolveSchemaUri(schemaUri.GetString()!, schemaSource) : null;
            if (envelope["dataschema"]?["value"] is { } declaredSchema)
            {
                var declared = declaredSchema.GetValue<string>();
                if (declared.Contains('{', StringComparison.Ordinal))
                {
                    obligations.Add(new("message_schema_uri", "/envelopemetadata/dataschema/value",
                        "Resolve the declared schema template before publication."));
                }
                else if (locator is not null && !RegistryDomainRules.SameSchemaUri(declared, locator))
                {
                    throw Error("invalid_attribute", "/envelopemetadata/dataschema/value",
                        "The CloudEvents dataschema and dataschemauri must identify the same schema object.");
                }
            }
            else if (locator is not null)
            {
                SetInferred(envelope, "dataschema", locator, schemaSource);
            }
            else if (schemaUri.ValueKind == JsonValueKind.String || result["dataschema"] is not null ||
                result["dataschemaxid"] is not null || envelope["dataschema"]?["required"]?.GetValue<bool>() == true)
            {
                obligations.Add(new("message_schema_uri", "/envelopemetadata/dataschema/value",
                    "No absolute URI for the schema object is available."));
            }
            if (!HasValue(envelope, "datacontenttype") &&
                result["envelopeoptions"]?["mode"]?.GetValue<string>() == "binary" &&
                result["datacontenttype"] is { } contentType)
            {
                SetInferred(envelope, "datacontenttype", contentType.GetValue<string>(), PropertySource("/datacontenttype", definition));
            }
            if (envelope["datacontenttype"] is JsonObject content &&
                (content["value"]?.GetValue<string>().Contains('{', StringComparison.Ordinal) == true ||
                content["value"] is null && content["required"]?.GetValue<bool>() == true))
            {
                obligations.Add(new("message_payload_content_type", "/envelopemetadata/datacontenttype/value",
                    "Supply an event data media type or resolve its declaration before publication."));
            }
            var inferredMetadata = RegistryJson.Create(writer => result.WriteTo(writer), options.JsonLimits);
            Count(inferredMetadata.RootElement);
            return RegistryDomainRules.CompleteMessageMetadata(inferredMetadata, options.JsonLimits, cancellationToken);
        }

        private static string? ResolveSchemaUri(string locator, MessageDefinition source)
        {
            if (locator.Length == 0 || !UriSyntax.IsReference(locator, out var absolute)) { return null; }
            if (absolute) { return locator; }
            var basis = source.Location;
            var authored = locator.StartsWith("//", StringComparison.Ordinal) ? basis.Scheme + ":" + locator : basis.OriginalString;
            if (locator.StartsWith('/') && !locator.StartsWith("//", StringComparison.Ordinal))
            {
                if (source.RegistryRoot is not { IsAbsoluteUri: true, Query.Length: 0, Fragment.Length: 0 } root) { return null; }
                authored = root.OriginalString;
                basis = root.AbsoluteUri.EndsWith('/') ? root : new Uri(root.AbsoluteUri + "/", UriKind.Absolute);
                locator = locator[1..];
            }
            if (!DocumentUriReference.TryResolve(basis, locator, out var resolved) || !resolved.IsAbsoluteUri) { return null; }
            return DocumentUriReference.SerializePreservingAuthoredHost(resolved, authored);
        }

        private static bool HasValue(JsonObject envelope, string name) =>
            envelope[name] is JsonObject declaration && declaration.ContainsKey("value");

        private MessageDefinition PropertySource(string path, MessageDefinition definition) =>
            PropertySources.TryGetValue(path, out var source) ? source : definition;

        private void SetInferred(JsonObject envelope, string name, string value, MessageDefinition source)
        {
            Work();
            if (envelope[name] is not JsonObject declaration)
            {
                declaration = new JsonObject();
                envelope[name] = declaration;
                PropertySources[At("/envelopemetadata", name)] = source;
            }
            declaration["value"] = value;
            PropertySources[At(At("/envelopemetadata", name), "value")] = source;
        }
    }
}
