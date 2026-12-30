// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;

namespace XRegistry.Models;

public static partial class MessageDefinitionMaterializer
{
    private sealed class MergeNode(JsonElement value, MessageDefinition source)
    {
        internal JsonElement Value { get; } = value;
        internal MessageDefinition Source { get; set; } = source;
        internal Dictionary<string, MergeNode>? Members { get; set; }
    }

    private sealed partial class Operation
    {
        private static readonly string[] Selectors = ["protocol", "envelope"];

        internal Dictionary<string, MessageDefinition> PropertySources { get; } = new(StringComparer.Ordinal);

        internal void CheckGroupSelectors(MergeNode node)
        {
            var members = Members(node);
            var selectors = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var name in Selectors)
                {
                    if (!members.TryGetValue(name, out var selector)) { continue; }
                    writer.WritePropertyName(name);
                    selector.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
            }, options.JsonLimits);
            ValidateOwningGroup(node.Source, selectors.RootElement, cancellationToken);
        }

        internal MergeNode MergeDefinition(MergeNode baseline, MessageDefinition source)
        {
            var overlay = source.Metadata.RootElement;
            var members = Members(baseline);
            var attributes = MessageResource(baseline.Source).Attributes;
            foreach (var name in members.Keys)
            {
                Work();
                if (name is "basemessage" or "xref" or "meta" or "metaurl" or "versions" or "versionscount" or "versionsurl" or "$schema" ||
                    attributes.TryGetValue(name, out var attribute) && attribute.IsSystemDefined)
                {
                    members.Remove(name);
                }
            }
            if (Changed("protocol")) { members.Remove("protocoloptions"); }
            if (Changed("envelope"))
            {
                members.Remove("envelopemetadata");
                members.Remove("envelopeoptions");
            }
            return Merge(baseline, overlay, source);

            bool Changed(string name) =>
                overlay.TryGetProperty(name, out var next) && members.TryGetValue(name, out var previous) &&
                (previous.Value.ValueKind != JsonValueKind.String || next.ValueKind != JsonValueKind.String ||
                    !RegistryCaseFolding.SelectorComparer.Equals(previous.Value.GetString(), next.GetString()));
        }

        private Dictionary<string, MergeNode> Members(MergeNode baseline)
        {
            if (baseline.Members is null)
            {
                baseline.Members = new(StringComparer.Ordinal);
                foreach (var property in baseline.Value.EnumerateObject())
                {
                    Work();
                    baseline.Members.Add(property.Name, new(property.Value, baseline.Source));
                }
            }
            return baseline.Members;
        }

        private MergeNode Merge(MergeNode baseline, JsonElement overlay, MessageDefinition source)
        {
            Work();
            if (baseline.Value.ValueKind != JsonValueKind.Object || overlay.ValueKind != JsonValueKind.Object)
            {
                return new(overlay, source);
            }
            var members = Members(baseline);
            foreach (var property in overlay.EnumerateObject())
            {
                Work();
                members[property.Name] = members.TryGetValue(property.Name, out var previous)
                    ? Merge(previous, property.Value, source) : new(property.Value, source);
            }
            baseline.Source = source;
            return baseline;
        }

        internal void Write(Utf8JsonWriter writer, MergeNode node, string path = "")
        {
            if (node.Members is null)
            {
                WriteValue(writer, node.Value, node.Source, path);
                return;
            }
            Work();
            PropertySources[path] = node.Source;
            writer.WriteStartObject();
            foreach (var property in node.Members)
            {
                writer.WritePropertyName(property.Key);
                Write(writer, property.Value, At(path, property.Key));
            }
            writer.WriteEndObject();
        }

        private void WriteValue(Utf8JsonWriter writer, JsonElement value, MessageDefinition source, string path)
        {
            Work();
            PropertySources[path] = source;
            if (value.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteValue(writer, property.Value, source, At(path, property.Name));
                }
                writer.WriteEndObject();
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    WriteValue(writer, item, source, At(path, index.ToString(CultureInfo.InvariantCulture)));
                    index++;
                }
                writer.WriteEndArray();
            }
            else
            {
                value.WriteTo(writer);
            }
        }

        // Builds the returned map from the final metadata, so a recorded path that completion removed is not returned.
        internal void CompleteSources(JsonElement value, string path, MessageDefinition inheritedSource,
            Dictionary<string, MessageDefinition> completed)
        {
            Work();
            if (!PropertySources.TryGetValue(path, out var source))
            {
                source = inheritedSource;
            }
            completed[path] = source;
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                {
                    CompleteSources(property.Value, At(path, property.Name), source, completed);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    CompleteSources(item, At(path, index.ToString(CultureInfo.InvariantCulture)), source, completed);
                    index++;
                }
            }
        }
    }
}
