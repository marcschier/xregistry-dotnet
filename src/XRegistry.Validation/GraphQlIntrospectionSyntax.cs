// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using static XRegistry.Validation.ValidationContext;

namespace XRegistry.Validation;

internal sealed class GraphQlIntrospectionSyntax(ValidationContext budget)
{
    private const string Code = "graphql.introspection";

    internal void Validate(ReadOnlyMemory<byte> bytes) => _ = Read(bytes, null, null);

    internal GraphQlOperationSelection? Select(ReadOnlyMemory<byte> bytes, string operation, string field) =>
        Read(bytes, operation, field);

    private GraphQlOperationSelection? Read(ReadOnlyMemory<byte> bytes, string? operation, string? field)
    {
        using var document = budget.ReadJson(bytes);
        var schema = BuiltInDocumentValidator.ReadGraphQlIntrospectionEnvelope(document.RootElement, budget);
        CheckDescription(schema, "$/data/__schema");
        var definitions = Index(Property(schema, "types"), allowReservedNames: true);
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        var referencedScalars = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, type) in definitions)
        {
            var kind = Text(type, "kind");
            Require(IsNamedTypeKind(kind),
                "$/data/__schema/types", Code, "A schema type requires a named type kind.");
            Require(!IsReserved(name) || IsIntrospectionType(name, kind), "$/data/__schema/types", Code,
                "Only the standard introspection type names are reserved.");
            kinds.Add(name, kind);
        }

        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        Root("query", required: true);
        Root("mutation", required: false);
        Root("subscription", required: false);
        var implementations = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var possibleTypes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        JsonElement selected = default;
        string? selectedType = null;
        foreach (var (name, type) in definitions)
        {
            budget.Work();
            var kind = kinds[name];
            CheckTypeFields(type, kind, name, budget);
            switch (kind)
            {
                case "OBJECT":
                case "INTERFACE":
                    implementations.Add(name, ReadTypeList(Property(type, "interfaces"), "INTERFACE"));
                    if (kinds[name] == "INTERFACE")
                    {
                        possibleTypes.Add(name, ReadTypeList(Property(type, "possibleTypes"), "OBJECT"));
                    }
                    var fields = Index(Property(type, "fields"), requireMembers: true);
                    foreach (var (fieldName, declaration) in fields)
                    {
                        var output = Reference(Property(declaration, "type"), input: false, output: true);
                        InputValues(Property(declaration, "args"), allowDeprecation: !IsReserved(name));
                        _ = Deprecation(declaration);
                        if (operation is not null && roots.TryGetValue(operation, out var root) && name == root && fieldName == field)
                        {
                            selected = declaration;
                            selectedType = output.Syntax;
                        }
                    }
                    break;
                case "UNION":
                    _ = ReadTypeList(Property(type, "possibleTypes"), "OBJECT", requireMembers: true);
                    break;
                case "ENUM":
                    var values = Index(Property(type, "enumValues"), requireMembers: true);
                    Require(name switch
                    {
                        "__TypeKind" => values.Count == 8 && values.Keys.All(static name =>
                            IsNamedTypeKind(name) || name is "LIST" or "NON_NULL"),
                        "__DirectiveLocation" => values.Count == 19 && values.Keys.All(IsDirectiveLocation),
                        _ => true
                    }, "$/data/__schema/types", Code, "A standard introspection enum must contain exactly its specified values.");
                    foreach (var (valueName, value) in values)
                    {
                        Require(valueName is not ("true" or "false" or "null"), "$/data/__schema/types", Code,
                            "An enum value cannot be a Boolean or null literal.");
                        var deprecated = Deprecation(value);
                        Require(!deprecated || !IsReserved(name), "$/data/__schema/types/" + name + "/" + valueName, Code,
                            "A standard introspection enum value cannot be deprecated.");
                    }
                    break;
                case "INPUT_OBJECT":
                    InputValues(Property(type, "inputFields"), requireMembers: true, oneOf: Boolean(type, "isOneOf"));
                    break;
                case "SCALAR":
                    if (NullableText(type, "specifiedByURL") is { } url)
                    {
                        budget.Work(url.Length + 1L);
                        Require(UriSyntax.IsReference(url, out var absolute) && absolute,
                            "$/data/__schema/types/specifiedByURL", Code,
                            "The specifiedByURL for a custom scalar must be an absolute URI.");
                    }
                    break;
            }
        }
        CheckImplementations(implementations, possibleTypes);

        var directives = Index(Property(schema, "directives"));
        foreach (var (name, directive) in directives)
        {
            var repeatable = Boolean(directive, "isRepeatable");
            var locations = Array(Property(directive, "locations"));
            Require(locations.GetArrayLength() > 0, "$/data/__schema/directives", Code, "A directive requires locations.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var location in locations.EnumerateArray())
            {
                budget.Work();
                Require(location.ValueKind == JsonValueKind.String && IsDirectiveLocation(location.GetString()) && names.Add(location.GetString()!),
                    "$/data/__schema/directives", Code, "Directive locations must be defined and distinct.");
            }
            var directiveArguments = Property(directive, "args");
            InputValues(directiveArguments);
            CheckBuiltInDirective(name, repeatable, names, directiveArguments);
        }
        foreach (var name in kinds.Keys)
        {
            budget.Work();
            Require(!IsBuiltInScalar(name) || referencedScalars.Contains(name), "$/data/__schema/types", Code,
                "The introspection type inventory must not include an unreferenced built-in scalar.");
        }
        new GraphQlSdlSyntax(budget).ValidateIntrospectionModel(definitions, roots, implementations, directives.Values, value =>
        {
            var reference = Reference(value);
            return (reference.Name, reference.Syntax);
        });
        string[] standardTypes = ["__Schema", "__Type", "__Field", "__InputValue", "__EnumValue", "__Directive",
            "__TypeKind", "__DirectiveLocation"];
        foreach (var name in standardTypes)
        {
            budget.Work();
            if (!definitions.ContainsKey(name))
            {
                Fail(DocumentValidationStatus.Invalid, "$/data/__schema/types", Code,
                    $"The introspection type inventory is missing a standard introspection type: {name}.");
            }
        }
        if (operation is not null && roots.ContainsKey(operation) &&
            (field == "__typename" || (operation == "query" && field is ("__schema" or "__type"))))
        {
            Fail(DocumentValidationStatus.Unsupported, "$/data/__schema", "graphql.unsupported",
                "GraphQL introspection field selection is not supported.");
        }

        if (operation is null || field is null || selected.ValueKind == JsonValueKind.Undefined) { return null; }
        var arguments = Property(selected, "args").EnumerateArray().Select(item =>
            new GraphQlArgument(Name(item), Reference(Property(item, "type"), input: true).Syntax));
        return new(operation, roots[operation], field, selectedType!, selected.GetRawText(), arguments);

        void Root(string operationKind, bool required)
        {
            var value = Property(schema, operationKind + "Type");
            if (!required && value.ValueKind == JsonValueKind.Null) { return; }
            var name = Name(value);
            Require(!IsReserved(name) && kinds.TryGetValue(name, out var kind) && kind == "OBJECT" && !roots.ContainsValue(name),
                "$/data/__schema", Code, "A root operation type must be a distinct declared Object.");
            var path = "$/data/__schema/" + operationKind + "Type";
            if (value.TryGetProperty("kind", out var suppliedKind))
            {
                Require(suppliedKind.ValueKind == JsonValueKind.String && suppliedKind.GetString() == "OBJECT", path + "/kind", Code,
                    "A supplied root operation type kind must be OBJECT.");
            }
            CheckTypeFields(value, "OBJECT", name, budget, path, supplemental: true);
            roots.Add(operationKind, name);
        }

        void InputValues(JsonElement values, bool requireMembers = false, bool oneOf = false, bool allowDeprecation = true)
        {
            foreach (var value in Index(values, requireMembers).Values)
            {
                var input = Reference(Property(value, "type"), input: true);
                var defaultValue = NullableText(value, "defaultValue");
                var deprecated = Deprecation(value);
                Require(allowDeprecation || !deprecated, "$/data/__schema/types", Code,
                    "A standard introspection field argument cannot be deprecated.");
                Require(!deprecated || input.Kind != "NON_NULL" || defaultValue is not null,
                    "$/data/__schema/types", Code, "A required input without a default cannot be deprecated.");
                Require(!oneOf || input.Kind != "NON_NULL" && defaultValue is null,
                    "$/data/__schema/types", Code, "A OneOf input field must be nullable and have no default.");
            }
        }

        void CheckBuiltInDirective(string name, bool repeatable, HashSet<string> locations, JsonElement directiveArguments)
        {
            var expected = StandardDirective(name);
            if (expected.Locations is null) { return; }
            var valid = !repeatable && locations.SetEquals(expected.Locations);
            if (expected.Argument is null)
            {
                valid &= directiveArguments.GetArrayLength() == 0;
            }
            else if (directiveArguments.GetArrayLength() == 1)
            {
                var argument = directiveArguments[0];
                valid &= Name(argument) == expected.Argument &&
                    Reference(Property(argument, "type"), input: true).Syntax == expected.Type &&
                    (NullableText(argument, "defaultValue") is not null) == expected.HasDefault &&
                    !Deprecation(argument);
            }
            else { valid = false; }
            Require(valid, "$/data/__schema/directives/" + name, Code,
                "A built-in GraphQL directive must have its standard argument signature and locations.");
        }

        HashSet<string> ReadTypeList(JsonElement value, string kind, bool requireMembers = false)
        {
            value = Array(value);
            Require(!requireMembers || value.GetArrayLength() > 0, "$/data/__schema/types", Code, "The type list must not be empty.");
            var members = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in value.EnumerateArray())
            {
                var member = Reference(item);
                Require(member.Kind == kind && members.Add(member.Syntax), "$/data/__schema/types", Code,
                    "The schema type list must contain distinct references of the expected kind.");
            }
            return members;
        }

        (string Kind, string Name, string Syntax) Reference(JsonElement value, bool input = false, bool output = false,
            bool wrappedNonNull = false)
        {
            budget.Work();
            var kind = Text(value, "kind");
            var name = Property(value, "name");
            var nested = Property(value, "ofType");
            CheckTypeFields(value, kind, name.ValueKind == JsonValueKind.String ? name.GetString() : null,
                budget, supplemental: true);
            if (kind is "LIST" or "NON_NULL")
            {
                Require(name.ValueKind == JsonValueKind.Null && nested.ValueKind == JsonValueKind.Object &&
                    !(wrappedNonNull && kind == "NON_NULL"), "$/data/__schema/types", Code,
                    "A wrapping type requires a complete and valid ofType chain.");
                var inner = Reference(nested, input, output, wrappedNonNull: kind == "NON_NULL");
                budget.Work(inner.Syntax.Length);
                return (kind, inner.Name, kind == "LIST" ? "[" + inner.Syntax + "]" : inner.Syntax + "!");
            }

            var typeName = Name(value);
            Require(nested.ValueKind == JsonValueKind.Null && kinds.TryGetValue(typeName, out var declared) && declared == kind &&
                (!input || kind is "SCALAR" or "ENUM" or "INPUT_OBJECT") && (!output || kind != "INPUT_OBJECT"),
                "$/data/__schema/types", Code, "A named type reference must resolve to a declared type permitted in that position.");
            if (kind == "SCALAR" && IsBuiltInScalar(typeName)) { referencedScalars.Add(typeName); }
            return (kind, typeName, typeName);
        }
    }

    private static void CheckTypeFields(JsonElement type, string kind, string? name, ValidationContext budget,
        string path = "$/data/__schema/types", bool supplemental = false)
    {
        foreach (var property in type.EnumerateObject())
        {
            budget.Work();
            if (property.Value.ValueKind == JsonValueKind.Null) { continue; }
            var allowed = property.Name switch
            {
                "specifiedByURL" => kind == "SCALAR" && !IsBuiltInScalar(name),
                "fields" or "interfaces" => kind is "OBJECT" or "INTERFACE",
                "possibleTypes" => kind is "INTERFACE" or "UNION",
                "enumValues" => kind == "ENUM",
                "inputFields" or "isOneOf" => kind == "INPUT_OBJECT",
                "ofType" => kind is "LIST" or "NON_NULL",
                "description" => kind is not ("LIST" or "NON_NULL"),
                _ => true
            };
            if (!allowed)
            {
                Fail(DocumentValidationStatus.Invalid, path + "/" + property.Name, Code,
                    "An introspection type field must be null when it does not apply to the declared type.");
            }
            if (property.Name == "description")
            {
                Require(property.Value.ValueKind == JsonValueKind.String, path + "/description", Code,
                    "An introspection description must be a string or null.");
            }
            if (supplemental)
            {
                CheckSupplementalTypeField(property, path, budget);
            }
        }
    }

    private static void CheckSupplementalTypeField(JsonProperty property, string path, ValidationContext budget)
    {
        var value = property.Value;
        switch (property.Name)
        {
            case "fields" or "interfaces" or "possibleTypes" or "enumValues" or "inputFields":
                var memberPath = path + "/" + property.Name;
                Require(value.ValueKind == JsonValueKind.Array, memberPath, Code,
                    "A supplied introspection member list must be an array or null.");
                foreach (var member in value.EnumerateArray())
                {
                    budget.Work(path: memberPath);
                    Require(member.ValueKind == JsonValueKind.Object, memberPath, Code,
                        "A supplied introspection member list must contain non-null objects.");
                }
                break;
            case "specifiedByURL":
                Require(value.ValueKind == JsonValueKind.String, path + "/specifiedByURL", Code,
                    "A supplied introspection specifiedByURL must be a string or null.");
                break;
            case "isOneOf":
                Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False, path + "/isOneOf", Code,
                    "A supplied introspection isOneOf must be a Boolean or null.");
                break;
        }
    }

    private static bool IsBuiltInScalar(string? name) => name is "Int" or "Float" or "String" or "Boolean" or "ID";

    private void CheckImplementations(Dictionary<string, HashSet<string>> implementations,
        Dictionary<string, HashSet<string>> possibleTypes)
    {
        var actual = possibleTypes.Keys.ToDictionary(static name => name, static _ => new HashSet<string>(StringComparer.Ordinal),
            StringComparer.Ordinal);
        foreach (var (name, interfaces) in implementations)
        {
            foreach (var implemented in interfaces)
            {
                var inherited = implementations[implemented];
                budget.Work(inherited.Count + 1L);
                Require(implemented != name && !inherited.Contains(name) && inherited.IsSubsetOf(interfaces),
                    "$/data/__schema/types", Code, "A type must implement every inherited interface without an implementation cycle.");
                if (!possibleTypes.ContainsKey(name))
                {
                    actual[implemented].Add(name);
                }
            }
        }

        foreach (var (name, members) in possibleTypes)
        {
            budget.Work((long)members.Count + actual[name].Count + 1);
            Require(members.SetEquals(actual[name]), "$/data/__schema/types", Code,
                "The possible types of an interface must match its declared Object implementations.");
        }
    }

    private Dictionary<string, JsonElement> Index(JsonElement value, bool requireMembers = false, bool allowReservedNames = false)
    {
        value = Array(value);
        Require(!requireMembers || value.GetArrayLength() > 0, "$/data/__schema", Code, "A schema member list must not be empty.");
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            budget.Work();
            var name = Name(item);
            CheckDescription(item, "$/data/__schema");
            Require(allowReservedNames || !IsReserved(name), "$/data/__schema", Code, "The schema member uses a reserved name.");
            Require(result.TryAdd(name, item), "$/data/__schema", Code, "The schema member name is duplicated.");
        }
        return result;
    }

    private static void CheckDescription(JsonElement value, string path)
    {
        if (value.TryGetProperty("description", out var description))
        {
            Require(description.ValueKind is JsonValueKind.String or JsonValueKind.Null, path + "/description", Code,
                "An introspection description must be a string or null.");
        }
    }

    private static bool Deprecation(JsonElement value)
    {
        var deprecated = Boolean(value, "isDeprecated");
        var reason = NullableText(value, "deprecationReason");
        Require(deprecated || reason is null, "$/data/__schema", Code, "An active schema member cannot have a deprecation reason.");
        return deprecated;
    }

    private static string Name(JsonElement value)
    {
        var name = Text(value, "name");
        Require(name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
            name.All(static character => char.IsAsciiLetterOrDigit(character) || character == '_'),
            "$/data/__schema", Code, "A schema member requires a valid GraphQL name.");
        return name;
    }

    private static bool Boolean(JsonElement value, string name)
    {
        var property = Property(value, name);
        Require(property.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "$/data/__schema", Code, $"The introspection member {name} must be Boolean.");
        return property.GetBoolean();
    }

    private static string? NullableText(JsonElement value, string name)
    {
        var property = Property(value, name);
        Require(property.ValueKind is JsonValueKind.String or JsonValueKind.Null,
            "$/data/__schema", Code, $"The introspection member {name} must be a string or null.");
        return property.GetString();
    }

    private static string Text(JsonElement value, string name)
    {
        var property = Property(value, name);
        Require(property.ValueKind == JsonValueKind.String,
            "$/data/__schema", Code, $"The introspection member {name} must be a string.");
        return property.GetString()!;
    }

    private static JsonElement Property(JsonElement value, string name)
    {
        Object(value);
        Require(value.TryGetProperty(name, out var property), "$/data/__schema", Code, $"The introspection member {name} is missing.");
        return property;
    }

    private static JsonElement Array(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Array, "$/data/__schema", Code, "A complete introspection list must be an array.");
        return value;
    }

    private static void Object(JsonElement value) =>
        Require(value.ValueKind == JsonValueKind.Object, "$/data/__schema", Code, "An introspection record must be an object.");

    private static bool IsReserved(string name) => name.StartsWith("__", StringComparison.Ordinal);

    private static bool IsNamedTypeKind(string kind) => kind is "SCALAR" or "OBJECT" or "INTERFACE" or "UNION" or "ENUM" or "INPUT_OBJECT";

    private static bool IsIntrospectionType(string name, string kind) => name switch
    {
        "__Schema" or "__Type" or "__Field" or "__InputValue" or "__EnumValue" or "__Directive" => kind == "OBJECT",
        "__TypeKind" or "__DirectiveLocation" => kind == "ENUM",
        _ => false
    };

    internal static bool IsDirectiveLocation(string? name) => name is
        "QUERY" or "MUTATION" or "SUBSCRIPTION" or "FIELD" or "FRAGMENT_DEFINITION" or "FRAGMENT_SPREAD" or
        "INLINE_FRAGMENT" or "VARIABLE_DEFINITION" or "SCHEMA" or "SCALAR" or "OBJECT" or "FIELD_DEFINITION" or
        "ARGUMENT_DEFINITION" or "INTERFACE" or "UNION" or "ENUM" or "ENUM_VALUE" or "INPUT_OBJECT" or "INPUT_FIELD_DEFINITION";

    internal static (string? Argument, string? Type, bool HasDefault, string[]? Locations) StandardDirective(string name) => name switch
    {
        "skip" or "include" => ("if", "Boolean!", false, ["FIELD", "FRAGMENT_SPREAD", "INLINE_FRAGMENT"]),
        "deprecated" => ("reason", "String!", true,
            ["FIELD_DEFINITION", "ARGUMENT_DEFINITION", "INPUT_FIELD_DEFINITION", "ENUM_VALUE"]),
        "specifiedBy" => ("url", "String!", false, ["SCALAR"]),
        "oneOf" => (null, null, false, ["INPUT_OBJECT"]),
        _ => default
    };
}
