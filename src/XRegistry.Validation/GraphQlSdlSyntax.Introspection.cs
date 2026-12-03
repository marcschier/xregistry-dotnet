// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Validation;

internal sealed partial class GraphQlSdlSyntax
{
    internal void ValidateIntrospectionModel(
        IReadOnlyDictionary<string, JsonElement> definitions, IReadOnlyDictionary<string, string> roots,
        IReadOnlyDictionary<string, HashSet<string>> interfaces, IEnumerable<JsonElement> directives,
        Func<JsonElement, (string Name, string Syntax)> resolveType)
    {
        _hasSchema = true;
        _hasInterfaceSyntax = true;
        foreach (var root in roots) { _roots.Add(root.Key, root.Value); }

        foreach (var (name, value) in definitions)
        {
            TypeKind kind = value.GetProperty("kind").GetString() switch
            {
                "SCALAR" => TypeKind.Scalar,
                "OBJECT" => TypeKind.Object,
                "INTERFACE" => TypeKind.Interface,
                "UNION" => TypeKind.Union,
                "ENUM" => TypeKind.Enum,
                "INPUT_OBJECT" => TypeKind.InputObject,
                _ => throw new InvalidOperationException("The introspection type kind was not validated.")
            };
            if (IsBuiltInScalar(name) && kind != TypeKind.Scalar)
            {
                Invalid("graphql.type", "A GraphQL built-in scalar name must describe a scalar.");
            }

            var type = kind switch
            {
                TypeKind.Object or TypeKind.Interface => new TypeDeclaration(name, kind,
                    value.GetProperty("fields").EnumerateArray().ToDictionary(Name, FieldFrom, StringComparer.Ordinal),
                    ImplementedInterfaces: interfaces[name]),
                TypeKind.InputObject => new TypeDeclaration(name, kind, null,
                    InputFields: value.GetProperty("inputFields").EnumerateArray()
                        .ToDictionary(Name, member => InputFieldFrom(member), StringComparer.Ordinal),
                    IsOneOf: value.GetProperty("isOneOf").GetBoolean()),
                TypeKind.Union => new TypeDeclaration(name, kind, null,
                    UnionMembers: value.GetProperty("possibleTypes").EnumerateArray().Select(Name).ToHashSet(StringComparer.Ordinal)),
                TypeKind.Enum => new TypeDeclaration(name, kind, null,
                    EnumValues: value.GetProperty("enumValues").EnumerateArray().Select(Name).ToHashSet(StringComparer.Ordinal)),
                _ => new TypeDeclaration(name, kind, null)
            };
            if (type.Kind == TypeKind.Object && type.Name.StartsWith("__", StringComparison.Ordinal))
            {
                ValidateStandardIntrospectionObject(type);
            }
            AddType(type);
        }
        foreach (var directive in directives)
        {
            foreach (var input in directive.GetProperty("args").EnumerateArray())
            {
                _ = InputFieldFrom(input, standardDeprecationReason: Name(directive) == "deprecated");
            }
        }
        ValidateTypes();
        ValidateRoots();
        ValidateDefaults();

        TypeReference TypeOf(JsonElement member)
        {
            var reference = resolveType(member.GetProperty("type"));
            return new(reference.Name, reference.Syntax);
        }

        Field FieldFrom(JsonElement value) => new(Name(value), TypeOf(value),
            value.GetProperty("args").EnumerateArray().Select(argument =>
            {
                var input = InputFieldFrom(argument);
                return new Argument(Name(argument), input.Type, input.DefaultValue);
            }).ToList(), 0, 0, value.GetProperty("isDeprecated").GetBoolean());

        InputField InputFieldFrom(JsonElement value, bool standardDeprecationReason = false)
        {
            var type = TypeOf(value);
            var literal = value.GetProperty("defaultValue").GetString();
            if (literal is null) { return new(type, null); }

            context.Work(literal.Length + 1L);
            var parser = new GraphQlSdlSyntax(context) { _source = literal };
            parser.LexSource();
            var parsed = parser.ReadDefaultValue();
            ValidationContext.Require(parser.Current.Kind == TokenKind.End, "$/data/__schema", "graphql.default",
                "An introspection default must contain exactly one GraphQL constant.");
            if (standardDeprecationReason)
            {
                ValidationContext.Require(parsed.Scalar is { Kind: TokenKind.String } token &&
                    parser.DecodeString(token) == "No longer supported", "$/data/__schema/directives/deprecated",
                    "graphql.default", "The built-in @deprecated reason must use the standard default value.");
            }
            _defaults.Add(new(type, parsed));
            return new(type, parsed);
        }
    }

    private void ValidateStandardIntrospectionObject(TypeDeclaration declaration)
    {
        (string Name, string Type, bool IncludeDeprecated)[] required = declaration.Name switch
        {
            "__Schema" =>
            [
                ("description", "String", false), ("types", "[__Type!]!", false), ("queryType", "__Type!", false),
                ("mutationType", "__Type", false), ("subscriptionType", "__Type", false), ("directives", "[__Directive!]!", false)
            ],
            "__Type" =>
            [
                ("kind", "__TypeKind!", false), ("name", "String", false), ("description", "String", false),
                ("specifiedByURL", "String", false), ("fields", "[__Field!]", true), ("interfaces", "[__Type!]", false),
                ("possibleTypes", "[__Type!]", false), ("enumValues", "[__EnumValue!]", true),
                ("inputFields", "[__InputValue!]", true), ("ofType", "__Type", false), ("isOneOf", "Boolean", false)
            ],
            "__Field" =>
            [
                ("name", "String!", false), ("description", "String", false), ("args", "[__InputValue!]!", true),
                ("type", "__Type!", false), ("isDeprecated", "Boolean!", false), ("deprecationReason", "String", false)
            ],
            "__InputValue" =>
            [
                ("name", "String!", false), ("description", "String", false), ("type", "__Type!", false),
                ("defaultValue", "String", false), ("isDeprecated", "Boolean!", false), ("deprecationReason", "String", false)
            ],
            "__EnumValue" =>
            [
                ("name", "String!", false), ("description", "String", false), ("isDeprecated", "Boolean!", false),
                ("deprecationReason", "String", false)
            ],
            "__Directive" =>
            [
                ("name", "String!", false), ("description", "String", false), ("isRepeatable", "Boolean!", false),
                ("locations", "[__DirectiveLocation!]!", false), ("args", "[__InputValue!]!", true)
            ],
            _ => throw new InvalidOperationException("The introspection object name was not validated.")
        };

        var path = "$/data/__schema/types/" + declaration.Name;
        var fields = declaration.Fields!;
        ValidationContext.Require(fields.Count == required.Length && declaration.ImplementedInterfaces!.Count == 0,
            path, "graphql.introspection", "A standard introspection object must have its standard fields and no interfaces.");
        foreach (var (name, type, includeDeprecated) in required)
        {
            context.Work();
            ValidationContext.Require(fields.TryGetValue(name, out var field) && field.Type.Syntax == type &&
                !field.Deprecated && (includeDeprecated
                    ? field.Arguments is [
                        {
                            Name: "includeDeprecated", Type.Syntax: "Boolean!",
                            DefaultValue.Scalar: { Kind: TokenKind.Name, Text: "false" }
                        }]
                    : field.Arguments.Count == 0),
                path + "/" + name, "graphql.introspection", "A standard introspection field must have its standard signature.");
        }
    }

    private static string Name(JsonElement value) => value.GetProperty("name").GetString()!;
}
