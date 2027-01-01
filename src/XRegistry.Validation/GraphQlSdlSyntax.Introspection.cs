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
                    EnumValues: value.GetProperty("enumValues").EnumerateArray().Select(member =>
                    {
                        var key = Name(member);
                        if (member.GetProperty("isDeprecated").GetBoolean()) { _deprecatedEnumValues.Add((name, key)); }
                        return key;
                    }).ToHashSet(StringComparer.Ordinal)),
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
        if (context.Options.GraphQlInventorySdl is { } inventory)
        {
            var source = new GraphQlSdlSyntax(context);
            source.Validate(inventory);
            CheckInventory(source);
        }

        TypeReference TypeOf(JsonElement member)
        {
            var reference = resolveType(member.GetProperty("type"));
            return new(reference.Name, reference.Syntax);
        }

        Field FieldFrom(JsonElement value) => new(Name(value), TypeOf(value),
            value.GetProperty("args").EnumerateArray().Select(argument =>
            {
                var input = InputFieldFrom(argument);
                return new Argument(Name(argument), input.Type, input.DefaultValue, input.Deprecated);
            }).ToList(), 0, 0, value.GetProperty("isDeprecated").GetBoolean());

        InputField InputFieldFrom(JsonElement value, bool standardDeprecationReason = false)
        {
            var type = TypeOf(value);
            var literal = value.GetProperty("defaultValue").GetString();
            var deprecated = value.GetProperty("isDeprecated").GetBoolean();
            if (literal is null) { return new(type, null, deprecated); }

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
            return new(type, parsed, deprecated);
        }
    }

    private void CheckInventory(GraphQlSdlSyntax source)
    {
        context.Work(source._deprecatedEnumValues.Count);
        Check(_deprecatedEnumValues.SetEquals(source._deprecatedEnumValues));
        Check(_roots.Count == source._roots.Count && source._roots.All(root =>
            _roots.TryGetValue(root.Key, out var name) && name == root.Value));
        foreach (var (name, type) in source._types)
        {
            context.Work();
            if (IsBuiltInScalar(name)) { continue; }
            if (!_types.TryGetValue(name, out var actual))
            {
                Invalid("graphql.inventory", "An application type is missing from the introspection response.");
            }
            Check(type.Kind == actual.Kind && type.IsOneOf == actual.IsOneOf);
            CheckNames(type.EnumValues, actual.EnumValues);
            CheckNames(type.UnionMembers, actual.UnionMembers);
            CheckNames(type.ImplementedInterfaces, actual.ImplementedInterfaces);
            if (type.InputFields is { } inputs)
            {
                Check(inputs.Count == actual.InputFields!.Count);
                foreach (var (key, input) in inputs)
                {
                    Check(actual.InputFields.TryGetValue(key, out var member) && member.Type == input.Type &&
                        member.Deprecated == input.Deprecated);
                }
            }
            if (type.Fields is not { } fields) { continue; }
            Check(fields.Count == actual.Fields!.Count);
            foreach (var (key, field) in fields)
            {
                if (!actual.Fields.TryGetValue(key, out var member))
                {
                    Invalid("graphql.inventory", "An application field is missing from the introspection response.");
                }
                Check(field.Type == member.Type && field.Deprecated == member.Deprecated &&
                    field.Arguments.Count == member.Arguments.Count);
                var arguments = member.Arguments.ToDictionary(argument => argument.Name, StringComparer.Ordinal);
                foreach (var argument in field.Arguments)
                {
                    Check(arguments.TryGetValue(argument.Name, out var value) && value.Type == argument.Type &&
                        value.Deprecated == argument.Deprecated);
                }
            }
        }
        foreach (var name in _types.Keys)
        {
            Check(name.StartsWith("__", StringComparison.Ordinal) || IsBuiltInScalar(name) || source._types.ContainsKey(name));
        }

        void CheckNames(HashSet<string>? expected, HashSet<string>? actual)
        {
            context.Work(expected?.Count ?? 0);
            Check(expected is null ? actual is null or { Count: 0 } : actual is not null && expected.SetEquals(actual));
        }

        void Check(bool matches)
        {
            context.Work();
            ValidationContext.Require(matches, "$/data/__schema", "graphql.inventory",
                "The introspection application inventory differs from the supplied SDL.");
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
