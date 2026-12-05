// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Models;

public static partial class MessageDefinitionMaterializer
{
    private static readonly Lazy<RegistryModel> DefinitionModel =
        new(static () => BuiltInRegistryModels.Compile(RegistryModelKind.Message));

    private sealed partial class Operation
    {
        internal RegistryJson Complete(RegistryJson metadata, MessageDefinition definition, List<RegistryValidationObligation> obligations)
        {
            Count(metadata.RootElement);
            var attributes = MessageResource(definition).Attributes;
            var declarations = CompleteDeclarations(metadata, attributes);
            var prepared = metadata;
            if (declarations is not null)
            {
                var raw = JsonNode.Parse(metadata.RootElement.GetRawText())!.AsObject();
                RestoreDeclarations(raw, declarations.RootElement);
                prepared = RegistryJson.Create(writer => raw.WriteTo(writer), options.JsonLimits);
            }
            var definitions = attributes.Where(pair => !pair.Value.IsSystemDefined ||
                metadata.RootElement.TryGetProperty(pair.Key, out _))
                .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
            var validated = RegistryMetadataValidator.Validate(prepared, definitions, new()
            {
                Mode = RegistryMetadataMode.CompleteEntity,
                Limits = options.JsonLimits
            }, cancellationToken);
            obligations.AddRange(validated.Obligations.Where(static obligation => obligation.Path != "/basemessage"));
            var normalized = JsonNode.Parse(validated.Metadata.RootElement.GetRawText())!.AsObject();
            if (declarations is not null)
            {
                RestoreDeclarations(normalized, declarations.RootElement);
            }
            foreach (var property in metadata.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Null &&
                    (!normalized.TryGetPropertyValue(property.Name, out var value) || value is null))
                {
                    normalized[property.Name] = null;
                }
            }
            var input = RegistryJson.Create(writer => normalized.WriteTo(writer), options.JsonLimits);
            SourceModelDefaults(input.RootElement, prepared.RootElement, "", definition);
            var completed = RegistryDomainRules.CompleteMessageMetadata(input, options.JsonLimits, cancellationToken);
            return InferEnvelope(completed, obligations, definition);
        }

        // Charges the same work as Count. A value that model completion supplied for an absent or null input value comes
        // from the model selected for the authored definition, so it takes that definition's source context at any depth.
        private void SourceModelDefaults(JsonElement completed, JsonElement prepared, string path, MessageDefinition definition)
        {
            Work();
            if (completed.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in completed.EnumerateObject())
                {
                    if (prepared.ValueKind != JsonValueKind.Object)
                    {
                        Count(property.Value);
                        continue;
                    }
                    var at = At(path, property.Name);
                    if (prepared.TryGetProperty(property.Name, out var before) && before.ValueKind != JsonValueKind.Null)
                    {
                        SourceModelDefaults(property.Value, before, at, definition);
                        continue;
                    }
                    if (property.Value.ValueKind != JsonValueKind.Null)
                    {
                        PropertySources[at] = definition;
                    }
                    Count(property.Value);
                }
            }
            else if (completed.ValueKind == JsonValueKind.Array)
            {
                var items = prepared.ValueKind == JsonValueKind.Array &&
                    prepared.GetArrayLength() == completed.GetArrayLength() ? prepared.EnumerateArray().ToArray() : null;
                var index = 0;
                foreach (var item in completed.EnumerateArray())
                {
                    if (items is null)
                    {
                        Count(item);
                    }
                    else
                    {
                        SourceModelDefaults(item, items[index], At(path, index.ToString(CultureInfo.InvariantCulture)), definition);
                    }
                    index++;
                }
            }
        }
    }

    private static RegistryResourceDefinition MessageResource(MessageDefinition definition)
    {
        var model = definition.Model ?? DefinitionModel.Value;
        if (definition.Path is { } path)
        {
            if (path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version && !path.IsDetails &&
                path.VersionId?.Value is not ("null" or "request") &&
                model.Groups.TryGetValue(path.GroupType!, out var group) &&
                group.Resources.TryGetValue(path.ResourceType!, out var resource) &&
                resource.Annotations.ModelCompatibleWith == "https://xregistry.io/xreg/domains/message/specs/model.json")
            {
                return resource;
            }
            throw Error("invalid_attribute", "", "The supplied definition path must identify a Message Resource or Version.");
        }
        RegistryResourceDefinition? selected = null;
        foreach (var group in model.Groups.Values)
        {
            foreach (var resource in group.Resources.Values)
            {
                if (resource.Annotations.ModelCompatibleWith != "https://xregistry.io/xreg/domains/message/specs/model.json") { continue; }
                if (selected is not null && !ReferenceEquals(selected, resource))
                {
                    throw Error("message_context_required", "", "A definition path is required when the model contains distinct Message types.");
                }
                selected = resource;
            }
        }
        return selected ?? throw Error("message_context_required", "", "The supplied model has no declared Message Resource type.");
    }
}
