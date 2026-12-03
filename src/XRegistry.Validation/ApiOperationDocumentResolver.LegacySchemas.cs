// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Validation;

public static partial class ApiOperationDocumentResolver
{
    private static ApiOperationResolutionResult? ValidateLegacySchemaKeywordRelationships(JsonElement schema,
        string pointer, bool swagger, ValidationContext budget)
    {
        if (!swagger && schema.TryGetProperty("discriminator", out var discriminator))
        {
            var failure = ValidateOpenApiDiscriminator(discriminator, pointer + "/discriminator", budget);
            if (failure is not null) { return failure; }
        }
        if (swagger)
        {
            if (schema.TryGetProperty("exclusiveMinimum", out _) && !schema.TryGetProperty("minimum", out _))
            {
                return Invalid("exclusiveMinimum", "Swagger 2.0 exclusiveMinimum requires minimum.");
            }
            if (schema.TryGetProperty("exclusiveMaximum", out _) && !schema.TryGetProperty("maximum", out _))
            {
                return Invalid("exclusiveMaximum", "Swagger 2.0 exclusiveMaximum requires maximum.");
            }
        }

        if (!swagger && IsTrue(schema, "readOnly") && IsTrue(schema, "writeOnly"))
        {
            return Invalid("writeOnly", "An OpenAPI 3.0 schema cannot be both readOnly and writeOnly.");
        }
        if (!schema.TryGetProperty("type", out var type)) { return null; }
        if (schema.TryGetProperty("xml", out var xml) && xml.TryGetProperty("wrapped", out _) &&
            (type.ValueKind == JsonValueKind.Array
                ? !type.EnumerateArray().Any(static item => item.ValueEquals("array"))
                : !type.ValueEquals("array")))
        {
            return Invalid("xml/wrapped", "A Schema XML Object can declare wrapped only for an array definition.");
        }
        if (!swagger && type.ValueEquals("array") && !schema.TryGetProperty("items", out _))
        {
            return Invalid("items", "An OpenAPI 3.0 array schema requires items.");
        }
        if (!schema.TryGetProperty("default", out var value)) { return null; }
        if (type.ValueKind == JsonValueKind.Array)
        {
            var acceptsInteger = false;
            foreach (var member in type.EnumerateArray())
            {
                var name = member.GetString();
                if (name == "integer") { acceptsInteger = true; }
                else if (MatchesType(name)) { return null; }
            }
            if (acceptsInteger && MatchesType("integer")) { return null; }
        }
        else if (MatchesType(type.GetString()) || !swagger && value.ValueKind == JsonValueKind.Null &&
            IsTrue(schema, "nullable"))
        {
            return null;
        }
        return Invalid("default",
            $"The {(swagger ? "Swagger 2.0" : "OpenAPI 3.0")} default must match a type declared in the same Schema Object.");

        bool MatchesType(string? name) => name switch
        {
            "array" => value.ValueKind == JsonValueKind.Array,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "integer" => value.ValueKind == JsonValueKind.Number &&
                JsonNumber.Read(value, budget, pointer + "/default").IsInteger,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "object" => value.ValueKind == JsonValueKind.Object,
            "string" => value.ValueKind == JsonValueKind.String,
            _ => false
        };

        ApiOperationResolutionResult Invalid(string keyword, string message) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword", message, pointer + "/" + keyword);

        static bool IsTrue(JsonElement schema, string keyword) =>
            schema.TryGetProperty(keyword, out var value) && value.ValueKind == JsonValueKind.True;
    }

    private static ApiOperationResolutionResult? ValidateOpenApiDiscriminator(
        JsonElement discriminator, string pointer, ValidationContext budget)
    {
        if (!discriminator.TryGetProperty("propertyName", out var propertyName) ||
            propertyName.ValueKind != JsonValueKind.String)
        {
            return Invalid("An OpenAPI discriminator requires a string propertyName.", pointer + "/propertyName");
        }
        if (!discriminator.TryGetProperty("mapping", out var mapping)) { return null; }
        if (mapping.ValueKind != JsonValueKind.Object)
        {
            return Invalid("An OpenAPI discriminator mapping must be an object.", pointer + "/mapping");
        }
        foreach (var entry in mapping.EnumerateObject())
        {
            budget.Work(1L + entry.Name.Length, pointer);
            var entryPath = pointer + "/mapping/" + Escape(entry.Name);
            if (entry.Value.ValueKind != JsonValueKind.String)
            {
                return Invalid("An OpenAPI discriminator mapping value must be a string.", entryPath);
            }
            var target = entry.Value.GetString()!;
            budget.Work(target.Length, entryPath);
            if (!IsOpenApiComponentName(target) && !IsHttpMetadataUriReference(target))
            {
                return Invalid("An OpenAPI discriminator mapping value must be a schema name or URI reference.", entryPath);
            }
        }
        return null;

        static ApiOperationResolutionResult Invalid(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword", message, path);
    }

    private static async ValueTask<ApiOperationResolutionResult?> ValidateSwaggerDiscriminatorAsync(
        LegacySchemaNode schema, ReferenceContext references, CancellationToken cancellationToken)
    {
        var name = schema.Value.GetProperty("discriminator").GetString()!;
        var pending = new Stack<LegacySchemaNode>();
        var visited = new HashSet<(string Document, string Pointer)>();
        var defined = false;
        var isRequired = false;
        pending.Push(schema);
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            references.Work(current.Pointer);
            if (!visited.Add((current.Document.Identity, current.Pointer))) { continue; }
            if (current.Value.TryGetProperty("$ref", out var reference))
            {
                var resolution = await references.ResolveAsync(current.Document, reference.GetString()!,
                    current.Pointer + "/$ref", cancellationToken).ConfigureAwait(false);
                if (resolution.Failure is not null) { return resolution.Failure; }
                var target = resolution.Target!;
                pending.Push(new(target.Document, target.Value, target.Pointer, current.Depth));
                continue;
            }
            if (!defined && current.Value.TryGetProperty("properties", out var properties))
            {
                foreach (var property in properties.EnumerateObject())
                {
                    references.Budget.Work(1L + name.Length, current.Pointer);
                    if (property.NameEquals(name))
                    {
                        defined = true;
                        break;
                    }
                }
            }
            if (!isRequired && current.Value.TryGetProperty("required", out var required))
            {
                foreach (var property in required.EnumerateArray())
                {
                    references.Budget.Work(1L + name.Length, current.Pointer);
                    if (property.ValueEquals(name))
                    {
                        isRequired = true;
                        break;
                    }
                }
            }
            if (defined && isRequired) { return null; }
            if (!current.Value.TryGetProperty("allOf", out var parents)) { continue; }
            for (var index = parents.GetArrayLength() - 1; index >= 0; index--)
            {
                references.Work(current.Pointer);
                pending.Push(new(current.Document, parents[index], current.Pointer + "/allOf/" +
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture), current.Depth + 1));
            }
        }
        return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword",
            defined
                ? "The Swagger 2.0 discriminator property must be required by its schema or an allOf member."
                : "The Swagger 2.0 discriminator property must be declared in properties on its schema or an allOf member.",
            schema.Pointer + "/discriminator");
    }

    private static ApiOperationResolutionResult? ValidateLegacySchemaKeyword(JsonProperty member, string path,
        bool swagger, bool allowSwaggerFile, ValidationContext budget)
    {
        var value = member.Value;
        var valid = member.Name switch
        {
            "title" or "description" or "format" or "pattern" => value.ValueKind == JsonValueKind.String,
            "maximum" or "minimum" => value.ValueKind == JsonValueKind.Number,
            "multipleOf" => value.ValueKind == JsonValueKind.Number && IsPositive(value, budget, path),
            "maxLength" or "minLength" or "maxItems" or "minItems" or "maxProperties" or "minProperties" =>
                value.ValueKind == JsonValueKind.Number && IsNonnegativeInteger(value, budget, path),
            "exclusiveMaximum" or "exclusiveMinimum" or "uniqueItems" or "readOnly" =>
                value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "nullable" or "writeOnly" or "deprecated" when !swagger =>
                value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "required" => IsStringSet(value, typeNames: false, budget, path),
            "enum" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0,
            "type" => value.ValueKind == JsonValueKind.String ?
                IsLegacyType(value.GetString()!, swagger) || allowSwaggerFile && value.ValueEquals("file") :
                swagger && IsStringSet(value, typeNames: true, budget, path),
            "discriminator" => value.ValueKind == (swagger ? JsonValueKind.String : JsonValueKind.Object),
            "xml" or "externalDocs" => value.ValueKind == JsonValueKind.Object,
            "default" or "example" or "items" or "properties" or "allOf" or "additionalProperties" => true,
            "not" or "oneOf" or "anyOf" when !swagger => true,
            _ => member.Name.StartsWith("x-", StringComparison.Ordinal)
        };
        if (!valid)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword",
                $"The schema keyword is not allowed in {(swagger ? "Swagger 2.0" : "OpenAPI 3.0")} or has an invalid value.", path);
        }
        return member.Name switch
        {
            "xml" => ValidateSchemaXml(value, path, swagger, budget),
            "externalDocs" => ValidateSchemaExternalDocs(value, path, swagger, budget),
            "enum" when swagger => ValidateSwaggerSchemaEnum(value, path, budget),
            _ => null
        };

        static bool IsPositive(JsonElement value, ValidationContext budget, string path)
        {
            var number = JsonNumber.Read(value, budget, path);
            return !number.IsZero && !number.Negative;
        }

        static bool IsNonnegativeInteger(JsonElement value, ValidationContext budget, string path)
        {
            var number = JsonNumber.Read(value, budget, path);
            return number.IsInteger && (number.IsZero || !number.Negative);
        }

        static bool IsLegacyType(string name, bool swagger) =>
            name is "array" or "boolean" or "integer" or "number" or "object" or "string" || swagger && name == "null";

        static bool IsStringSet(JsonElement value, bool typeNames, ValidationContext budget, string path)
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0) { return false; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) { return false; }
                var name = item.GetString()!;
                budget.Work(1L + name.Length, path);
                if (!seen.Add(name) || typeNames && !IsLegacyType(name, swagger: true)) { return false; }
            }
            return true;
        }
    }

    private static ApiOperationResolutionResult? ValidateSchemaXml(JsonElement xml, string path, bool swagger,
        ValidationContext budget)
    {
        foreach (var member in xml.EnumerateObject())
        {
            budget.Work(1L + member.Name.Length, path);
            var value = member.Value;
            var valid = member.Name switch
            {
                "name" or "prefix" => value.ValueKind == JsonValueKind.String,
                "namespace" => value.ValueKind == JsonValueKind.String && (swagger ||
                    ApiUriSyntax.IsReference(value.GetString()!, out var absolute) && absolute),
                "attribute" or "wrapped" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => member.Name.StartsWith("x-", StringComparison.Ordinal)
            };
            if (!valid)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword",
                    "The Schema XML Object member is not allowed or has an invalid value.", path + "/" + Escape(member.Name));
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateSchemaExternalDocs(JsonElement documentation, string path,
        bool swagger, ValidationContext budget)
    {
        if (!documentation.TryGetProperty("url", out _))
        {
            return Invalid("The Schema External Documentation Object requires a URL.", path + "/url");
        }
        foreach (var member in documentation.EnumerateObject())
        {
            budget.Work(1L + member.Name.Length, path);
            var value = member.Value;
            var memberPath = path + "/" + Escape(member.Name);
            if (member.NameEquals("url"))
            {
                if (value.ValueKind != JsonValueKind.String)
                {
                    return Invalid("The Schema External Documentation URL must be a string.", memberPath);
                }
                var url = value.GetString()!;
                budget.Work(1L + url.Length, memberPath);
                if (!IsHttpMetadataUriReference(url) ||
                    swagger && (!ApiUriSyntax.IsReference(url, out var absolute) || !absolute))
                {
                    return Invalid(swagger ? "The Swagger 2.0 Schema documentation URL must be absolute."
                        : "The OpenAPI Schema documentation URL must be a URI reference.", memberPath);
                }
            }
            else if (member.NameEquals("description") ? value.ValueKind != JsonValueKind.String
                : !member.Name.StartsWith("x-", StringComparison.Ordinal))
            {
                return Invalid("The Schema External Documentation Object member is not allowed or has an invalid value.", memberPath);
            }
        }
        return null;

        static ApiOperationResolutionResult Invalid(string message, string path) =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword", message, path);
    }

    private static ApiOperationResolutionResult? ValidateSwaggerSchemaEnum(JsonElement values, string path,
        ValidationContext budget)
    {
        for (var index = 0; index < values.GetArrayLength(); index++)
        {
            for (var previous = 0; previous < index; previous++)
            {
                if (SchemaJson.Equal(values[index], values[previous], budget))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.schema_keyword",
                        "A Swagger 2.0 Schema Object enum cannot repeat a value.", path);
                }
            }
        }
        return null;
    }
}
