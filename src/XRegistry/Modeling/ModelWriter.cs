// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;

namespace XRegistry;

internal static class ModelWriter
{
    internal static void Write(Utf8JsonWriter writer, RegistryModel model,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        Charge(chargeWork, cancellationToken);
        writer.WriteStartObject();
        WriteAnnotations(writer, model.Annotations, chargeWork, cancellationToken);
        WriteAttributes(writer, "attributes", model.Attributes, chargeWork, cancellationToken);
        writer.WriteStartObject("groups");
        Charge(chargeWork, cancellationToken, 1L + model.Groups.Count);
        foreach (var group in model.Groups.OrderBy(static entry => entry.Key, StringComparer.Ordinal).Select(static entry => entry.Value))
        {
            Charge(chargeWork, cancellationToken, 1L + group.Plural.Length + group.Singular.Length);
            writer.WriteStartObject(group.Plural);
            writer.WriteString("plural", group.Plural);
            writer.WriteString("singular", group.Singular);
            WriteAnnotations(writer, group.Annotations, chargeWork, cancellationToken);
            WriteAttributes(writer, "attributes", group.Attributes, chargeWork, cancellationToken);
            WriteConstraints(writer, group.Constraints, chargeWork, cancellationToken);
            writer.WriteStartObject("resources");
            Charge(chargeWork, cancellationToken, 1L + group.Resources.Count);
            foreach (var resource in group.Resources.OrderBy(static entry => entry.Key, StringComparer.Ordinal).Select(static entry => entry.Value))
            {
                Charge(chargeWork, cancellationToken, 1L + resource.Plural.Length + resource.Singular.Length);
                writer.WriteStartObject(resource.Plural);
                writer.WriteString("plural", resource.Plural);
                writer.WriteString("singular", resource.Singular);
                WriteAnnotations(writer, resource.Annotations, chargeWork, cancellationToken);
                Charge(chargeWork, cancellationToken, 1L + resource.MaxVersions.GetByteCount());
                writer.WritePropertyName("maxversions");
                writer.WriteRawValue(resource.MaxVersions.ToString(CultureInfo.InvariantCulture));
                writer.WriteBoolean("setversionid", resource.SetVersionId);
                writer.WriteBoolean("hasdocument", resource.HasDocument);
                writer.WriteString("versionmode", resource.VersionMode);
                writer.WriteBoolean("singleversionroot", resource.SingleVersionRoot);
                writer.WriteBoolean("validateformat", resource.ValidateFormat);
                writer.WriteBoolean("validatecompatibility", resource.ValidateCompatibility);
                writer.WriteBoolean("strictvalidation", resource.StrictValidation);
                writer.WriteStartObject("typemap");
                Charge(chargeWork, cancellationToken, 1L + resource.TypeMap.Count);
                foreach (var mapping in resource.TypeMap.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
                {
                    Charge(chargeWork, cancellationToken, 1L + mapping.Key.Length);
                    writer.WriteString(mapping.Key, mapping.Value switch
                    {
                        RegistryDocumentFormat.Json => "json",
                        RegistryDocumentFormat.String => "string",
                        _ => "binary"
                    });
                }

                writer.WriteEndObject();
                WriteAttributes(writer, "attributes", resource.Attributes, chargeWork, cancellationToken);
                WriteAttributes(writer, "resourceattributes", resource.ResourceAttributes, chargeWork, cancellationToken);
                WriteAttributes(writer, "metaattributes", resource.MetaAttributes, chargeWork, cancellationToken);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteAnnotations(Utf8JsonWriter writer, RegistryModelAnnotations annotations,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        OptionalString(writer, "description", annotations.Description, chargeWork, cancellationToken);
        OptionalString(writer, "documentation", annotations.Documentation, chargeWork, cancellationToken);
        OptionalString(writer, "icon", annotations.Icon, chargeWork, cancellationToken);
        OptionalString(writer, "modelversion", annotations.ModelVersion, chargeWork, cancellationToken);
        OptionalString(writer, "modelcompatiblewith", annotations.ModelCompatibleWith, chargeWork, cancellationToken);
        if (annotations.Labels.Count > 0)
        {
            writer.WriteStartObject("labels");
            Charge(chargeWork, cancellationToken, 1L + annotations.Labels.Count);
            foreach (var label in annotations.Labels.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
            {
                Charge(chargeWork, cancellationToken, 1L + label.Key.Length + label.Value.Length);
                writer.WriteString(label.Key, label.Value);
            }

            writer.WriteEndObject();
        }
    }

    private static void WriteConstraints(Utf8JsonWriter writer, IReadOnlyDictionary<string, RegistryConstraint> constraints,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        if (constraints.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("constraints");
        Charge(chargeWork, cancellationToken, 1L + constraints.Count);
        foreach (var entry in constraints.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            Charge(chargeWork, cancellationToken, 1L + entry.Key.Length);
            writer.WriteStartObject(entry.Key);
            WriteValue(writer, "default", entry.Value.DefaultValue, chargeWork, cancellationToken);
            WriteEnum(writer, entry.Value.EnumValues, chargeWork, cancellationToken);
            OptionalString(writer, "equals", entry.Value.EqualsAttribute, chargeWork, cancellationToken);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteAttributes(Utf8JsonWriter writer, string name, IReadOnlyDictionary<string, RegistryAttributeDefinition> attributes,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        Charge(chargeWork, cancellationToken, 1L + attributes.Count);
        writer.WriteStartObject(name);
        foreach (var attribute in attributes.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            Charge(chargeWork, cancellationToken, 1L + attribute.Key.Length);
            writer.WritePropertyName(attribute.Key);
            WriteAttribute(writer, attribute.Value, chargeWork, cancellationToken);
        }

        writer.WriteEndObject();
    }

    private static void WriteAttribute(Utf8JsonWriter writer, RegistryAttributeDefinition attribute,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        Charge(chargeWork, cancellationToken, 1L + attribute.Name.Length + attribute.TypeName.Length);
        writer.WriteStartObject();
        if (attribute.Name.Length > 0)
        {
            writer.WriteString("name", attribute.Name);
        }

        writer.WriteString("type", attribute.TypeName);
        OptionalString(writer, "target", attribute.Target, chargeWork, cancellationToken);
        if (attribute.Type == RegistryValueType.Object)
        {
            writer.WriteString("namecharset", attribute.NameCharset);
            WriteAttributes(writer, "attributes", attribute.Attributes, chargeWork, cancellationToken);
        }

        if (attribute.Item is not null)
        {
            writer.WritePropertyName("item");
            WriteAttribute(writer, attribute.Item, chargeWork, cancellationToken);
        }

        if (attribute.Name.Length > 0)
        {
            OptionalString(writer, "description", attribute.Description, chargeWork, cancellationToken);
        }

        writer.WriteBoolean("strict", attribute.Strict);
        WriteEnum(writer, attribute.EnumValues, chargeWork, cancellationToken);
        if (attribute.Name.Length > 0)
        {
            writer.WriteBoolean("required", attribute.Required);
            writer.WriteBoolean("readonly", attribute.ReadOnly);
            writer.WriteBoolean("immutable", attribute.Immutable);
            writer.WriteBoolean("matchversions", attribute.MatchVersions);
            WriteValue(writer, "default", attribute.DefaultValue, chargeWork, cancellationToken);
            if (attribute.IfValues.Count > 0)
            {
                writer.WriteStartObject("ifvalues");
                Charge(chargeWork, cancellationToken, 1L + attribute.IfValues.Count);
                foreach (var branch in attribute.IfValues.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
                {
                    Charge(chargeWork, cancellationToken, 1L + branch.Key.Length);
                    writer.WriteStartObject(branch.Key);
                    WriteAttributes(writer, "siblingattributes", branch.Value, chargeWork, cancellationToken);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteEnum(Utf8JsonWriter writer, IReadOnlyList<JsonElement> values,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        if (values.Count == 0)
        {
            return;
        }

        writer.WriteStartArray("enum");
        foreach (var value in values)
        {
            Charge(chargeWork, cancellationToken, chargeWork is null ? 1 : 1L + value.GetRawText().Length);
            value.WriteTo(writer);
        }

        writer.WriteEndArray();
    }

    private static void WriteValue(Utf8JsonWriter writer, string name, JsonElement value,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        if (ModelCompiler.HasValue(value))
        {
            Charge(chargeWork, cancellationToken, chargeWork is null ? 1 : 1L + value.GetRawText().Length);
            writer.WritePropertyName(name);
            value.WriteTo(writer);
        }
    }

    private static void OptionalString(Utf8JsonWriter writer, string name, string? value,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        if (value is not null)
        {
            Charge(chargeWork, cancellationToken, 1L + value.Length);
            writer.WriteString(name, value);
        }
    }

    private static void Charge(Action<long>? chargeWork, CancellationToken cancellationToken, long count = 1)
    {
        cancellationToken.ThrowIfCancellationRequested();
        chargeWork?.Invoke(count);
        cancellationToken.ThrowIfCancellationRequested();
    }
}
