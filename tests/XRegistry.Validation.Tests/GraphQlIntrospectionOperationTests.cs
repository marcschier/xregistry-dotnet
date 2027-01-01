// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public sealed class GraphQlIntrospectionOperationTests
{
    private const string ApplicationResponse = """
        {"data":{"__schema":{
          "queryType":{"name":"Root"},"mutationType":null,"subscriptionType":{"name":"Events"},
          "types":[
            {"kind":"SCALAR","name":"String","specifiedByURL":null},
            {"kind":"OBJECT","name":"Root","interfaces":[],"fields":[
              {"name":"reading","type":{"kind":"NON_NULL","name":null,"ofType":{"kind":"SCALAR","name":"String","ofType":null}},
               "args":[{"name":"filter","type":{"kind":"INPUT_OBJECT","name":"Filter","ofType":null},
                        "defaultValue":null,"isDeprecated":true,"deprecationReason":"Retained for old callers"}],
               "isDeprecated":false,"deprecationReason":null}
            ]},
            {"kind":"OBJECT","name":"Events","interfaces":[],"fields":[
              {"name":"reading","type":{"kind":"LIST","name":null,"ofType":{"kind":"SCALAR","name":"String","ofType":null}},
               "args":[],"isDeprecated":true,"deprecationReason":"Use updates"}
            ]},
            {"kind":"INPUT_OBJECT","name":"Filter","isOneOf":false,"inputFields":[
              {"name":"source","type":{"kind":"SCALAR","name":"String","ofType":null},
               "defaultValue":null,"isDeprecated":false,"deprecationReason":null}
            ]},
            {"kind":"ENUM","name":"Mode","enumValues":[{"name":"LIVE","isDeprecated":false,"deprecationReason":null}]}
          ],"directives":[]
        }}}
        """;

    internal static string Response { get; } = CompleteResponse();

    private static string CompleteResponse()
    {
        var response = JsonNode.Parse(ApplicationResponse)!;
        var types = response["data"]!["__schema"]!["types"]!.AsArray();
        var objects = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["__Schema"] = "description:String types:[__Type!]! queryType:__Type! mutationType:__Type subscriptionType:__Type directives:[__Directive!]!",
            ["__Type"] = "kind:__TypeKind! name:String description:String specifiedByURL:String fields*:[__Field!] interfaces:[__Type!] possibleTypes:[__Type!] enumValues*:[__EnumValue!] inputFields*:[__InputValue!] ofType:__Type isOneOf:Boolean",
            ["__Field"] = "name:String! description:String args*:[__InputValue!]! type:__Type! isDeprecated:Boolean! deprecationReason:String",
            ["__InputValue"] = "name:String! description:String type:__Type! defaultValue:String isDeprecated:Boolean! deprecationReason:String",
            ["__EnumValue"] = "name:String! description:String isDeprecated:Boolean! deprecationReason:String",
            ["__Directive"] = "name:String! description:String isRepeatable:Boolean! locations:[__DirectiveLocation!]! args*:[__InputValue!]!"
        };
        AddEnum("__TypeKind", "SCALAR OBJECT INTERFACE UNION ENUM INPUT_OBJECT LIST NON_NULL");
        AddEnum("__DirectiveLocation", "QUERY MUTATION SUBSCRIPTION FIELD FRAGMENT_DEFINITION FRAGMENT_SPREAD INLINE_FRAGMENT VARIABLE_DEFINITION SCHEMA SCALAR OBJECT FIELD_DEFINITION ARGUMENT_DEFINITION INTERFACE UNION ENUM ENUM_VALUE INPUT_OBJECT INPUT_FIELD_DEFINITION");
        types.Add(JsonNode.Parse("""{"kind":"SCALAR","name":"Boolean","specifiedByURL":null}"""));
        foreach (var (name, signature) in objects)
        {
            var fields = new JsonArray();
            foreach (var member in signature.Split(' '))
            {
                var parts = member.Split(':');
                var args = new JsonArray();
                if (parts[0].EndsWith('*'))
                {
                    JsonNode argument = new JsonObject
                    {
                        ["name"] = "includeDeprecated",
                        ["type"] = TypeReference("Boolean!"),
                        ["defaultValue"] = "false",
                        ["isDeprecated"] = false,
                        ["deprecationReason"] = null
                    };
                    args.Add(argument);
                }
                JsonNode field = new JsonObject
                {
                    ["name"] = parts[0].TrimEnd('*'),
                    ["type"] = TypeReference(parts[1]),
                    ["args"] = args,
                    ["isDeprecated"] = false,
                    ["deprecationReason"] = null
                };
                fields.Add(field);
            }
            JsonNode declaration = new JsonObject { ["kind"] = "OBJECT", ["name"] = name, ["fields"] = fields, ["interfaces"] = new JsonArray() };
            types.Add(declaration);
        }
        return response.ToJsonString();

        void AddEnum(string name, string names)
        {
            var values = new JsonArray();
            foreach (var value in names.Split(' '))
            {
                JsonNode member = new JsonObject { ["name"] = value, ["isDeprecated"] = false, ["deprecationReason"] = null };
                values.Add(member);
            }
            JsonNode declaration = new JsonObject { ["kind"] = "ENUM", ["name"] = name, ["enumValues"] = values };
            types.Add(declaration);
        }

        static JsonObject TypeReference(string syntax) => syntax switch
        {
            var text when text.EndsWith('!') => new() { ["kind"] = "NON_NULL", ["name"] = null, ["ofType"] = TypeReference(text[..^1]) },
            var text when text.StartsWith('[') => new() { ["kind"] = "LIST", ["name"] = null, ["ofType"] = TypeReference(text[1..^1]) },
            _ => new()
            {
                ["kind"] = syntax is "__TypeKind" or "__DirectiveLocation" ? "ENUM" :
                syntax.StartsWith("__", StringComparison.Ordinal) ? "OBJECT" : "SCALAR",
                ["name"] = syntax,
                ["ofType"] = null
            }
        };
    }

    [Test]
    [Arguments("schema", "0", false)]
    [Arguments("root", "{}", false)]
    [Arguments("type", "false", false)]
    [Arguments("field", "[]", false)]
    [Arguments("argument", "1", false)]
    [Arguments("input", "{}", false)]
    [Arguments("enum", "true", false)]
    [Arguments("directive", "[]", false)]
    [Arguments("field", "\"A published description\"", true)]
    [Arguments("field", "null", true)]
    public async Task IntrospectionChecksSuppliedDescriptionsWithoutRequiringThem(string position, string value, bool valid)
    {
        var response = JsonNode.Parse(Response)!;
        var schema = response["data"]!["__schema"]!;
        var types = schema["types"]!;
        var field = types[1]!["fields"]![0]!;
        var directive = JsonNode.Parse("""{"name":"tag","isRepeatable":false,"locations":["FIELD"],"args":[]}""")!;
        schema["directives"]!.AsArray().Add(directive);
        var target = position switch
        {
            "schema" => schema,
            "root" => schema["queryType"]!,
            "type" => types[0]!,
            "field" => field,
            "argument" => field["args"]![0]!,
            "input" => types[3]!["inputFields"]![0]!,
            "enum" => types[4]!["enumValues"]![0]!,
            _ => directive
        };
        target["description"] = JsonNode.Parse(value);
        var bytes = Encoding.UTF8.GetBytes(response.ToJsonString());
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQLIntrospection/September2025", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("GraphQLIntrospection/September2025", "application/json",
            bytes, ApiOperationReference.Parse("/apigroups/g/apis/a#operations/query/reading"));

        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic?.Code).IsEqualTo(valid ? null : "graphql.introspection");
        if (!valid)
        {
            await Assert.That(selection.Diagnostic!.Detail).IsEqualTo("An introspection description must be a string or null.");
            await Assert.That(selection.GraphQlOperation).IsNull();
        }
    }

    [Test]
    [Arguments("standard", true)]
    [Arguments("missing-field", false)]
    [Arguments("wrong-wrapper", false)]
    [Arguments("extra-field", false)]
    public async Task IntrospectionChecksTheFieldsOfReportedStandardObjects(string scenario, bool valid)
    {
        var response = JsonNode.Parse(Response)!;
        var types = response["data"]!["__schema"]!["types"]!.AsArray();
        var declaration = types.Single(type => (string?)type!["name"] == "__EnumValue")!;
        var fields = declaration["fields"]!.AsArray();
        if (scenario == "missing-field") { fields.RemoveAt(3); }
        if (scenario == "wrong-wrapper") { fields[0]!["type"] = fields[0]!["type"]!["ofType"]!.DeepClone(); }
        if (scenario == "extra-field")
        {
            var extra = fields[1]!.DeepClone();
            extra["name"] = "another";
            fields.Add(extra);
        }

        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Path).StartsWith("$/data/__schema/types/__EnumValue");
        }

    }

    [Test]
    public async Task IntrospectionRequiresTheStandardTypeInventoryEvenForApplicationFieldSelection()
    {
        var response = JsonNode.Parse(Response)!;
        var types = response["data"]!["__schema"]!["types"]!.AsArray();
        types.Remove(types.Single(type => (string?)type!["name"] == "__Schema"));
        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Detail).Contains("missing a standard introspection type");
    }

    [Test]
    [Arguments("\"No longer supported\"", false, true)]
    [Arguments("\"\\u{4e}o longer supported\"", false, true)]
    [Arguments("\"\"\"\n  No longer supported\n\"\"\"", false, true)]
    [Arguments("\"Retired\"", false, false)]
    [Arguments("\"No longer supported\"", true, false)]
    public async Task IntrospectionChecksDecodedStandardDeprecationDefault(string literal, bool deprecatedArgument, bool valid)
    {
        var response = JsonNode.Parse(Response)!;
        var directive = JsonNode.Parse("""
            {"name":"deprecated","locations":["FIELD_DEFINITION","ARGUMENT_DEFINITION","INPUT_FIELD_DEFINITION","ENUM_VALUE"],
             "isRepeatable":false,"args":[{"name":"reason","isDeprecated":false,"deprecationReason":null,
             "type":{"kind":"NON_NULL","name":null,"ofType":{"kind":"SCALAR","name":"String","ofType":null}}}]}
            """)!;
        directive["args"]![0]!["defaultValue"] = literal;
        if (deprecatedArgument)
        {
            directive["args"]![0]!["isDeprecated"] = true;
            directive["args"]![0]!["deprecationReason"] = "Outdated";
        }
        response["data"]!["__schema"]!["directives"]!.AsArray().Add(directive);

        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid) { await Assert.That(result.Diagnostic!.Path).IsEqualTo("$/data/__schema/directives/deprecated"); }
    }

    [Test]
    [Arguments("__TypeKind", false)]
    [Arguments("__DirectiveLocation", false)]
    [Arguments("__Type", false)]
    [Arguments("Mode", true)]
    public async Task IntrospectionDistinguishesStandardMembersFromDeprecatedApplicationMembers(string typeName, bool accepted)
    {
        var response = JsonNode.Parse(Response)!;
        var types = response["data"]!["__schema"]!["types"]!.AsArray();
        var type = types.Single(node => node!["name"]!.GetValue<string>() == typeName)!;
        var member = typeName == "__Type"
            ? type["fields"]!.AsArray().Single(node => node!["name"]!.GetValue<string>() == "fields")!["args"]![0]!
            : type["enumValues"]![0]!;
        member["isDeprecated"] = true;
        member["deprecationReason"] = "Outdated";

        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(accepted ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!accepted) { await Assert.That(result.Diagnostic!.Detail).Contains("cannot be deprecated"); }
    }

    [Test]
    [Arguments("SCALAR", false, "url", true, null, true)]
    [Arguments("OBJECT", false, "url", true, null, false)]
    [Arguments("SCALAR", true, "url", true, null, false)]
    [Arguments("SCALAR", false, "name", true, null, false)]
    [Arguments("SCALAR", false, "url", false, null, false)]
    [Arguments("SCALAR", false, "url", true, "\"https://scalars.example/unit\"", false)]
    public async Task IntrospectionChecksTheDeclaredSpecifiedByDirectiveSignature(
        string location, bool repeatable, string argument, bool required, string? defaultValue, bool valid)
    {
        var response = JsonNode.Parse(Response)!;
        JsonNode directive = new JsonObject
        {
            ["name"] = "specifiedBy",
            ["locations"] = new JsonArray(JsonValue.Create(location)),
            ["isRepeatable"] = repeatable,
            ["args"] = new JsonArray(new JsonObject
            {
                ["name"] = argument,
                ["type"] = JsonNode.Parse(required
                    ? """{"kind":"NON_NULL","name":null,"ofType":{"kind":"SCALAR","name":"String","ofType":null}}"""
                    : """{"kind":"SCALAR","name":"String","ofType":null}"""),
                ["defaultValue"] = defaultValue,
                ["isDeprecated"] = false,
                ["deprecationReason"] = null
            })
        };
        response["data"]!["__schema"]!["directives"]!.AsArray().Add(directive);
        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid) { await Assert.That(result.Diagnostic!.Path).IsEqualTo("$/data/__schema/directives/specifiedBy"); }
    }

    [Test]
    [Arguments(false, "description", "\"spurious\"", false)]
    [Arguments(false, "fields", "[]", false)]
    [Arguments(true, "specifiedByURL", "\"https://scalars.example/string\"", false)]
    [Arguments(false, "description", "null", true)]
    public async Task IntrospectionChecksInapplicableFieldsInsideTypeReferences(bool inner, string name, string value, bool accepted)
    {
        var response = JsonNode.Parse(Response)!;
        var reference = response["data"]!["__schema"]!["types"]![1]!["fields"]![0]!["type"]!;
        var target = inner ? reference["ofType"]! : reference;
        target[name] = JsonNode.Parse(value);

        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(accepted ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!accepted) { await Assert.That(result.Diagnostic!.Path).EndsWith("/" + name); }
    }

    [Test]
    [Arguments("query", "kind", "\"OBJECT\"", true)]
    [Arguments("subscription", "kind", "\"SCALAR\"", false)]
    [Arguments("query", "kind", "null", false)]
    [Arguments("query", "ofType", """{"kind":"SCALAR","name":"String","ofType":null}""", false)]
    [Arguments("subscription", "ofType", "null", true)]
    [Arguments("query", "fields", "false", false)]
    [Arguments("query", "fields", "[null]", false)]
    [Arguments("query", "fields", """[{"name":"reading"}]""", true)]
    [Arguments("subscription", "interfaces", "{}", false)]
    [Arguments("subscription", "interfaces", "[]", true)]
    public async Task IntrospectionRootMetadataMustDescribeTheDeclaredObject(string operation, string field, string value, bool accepted)
    {
        var response = JsonNode.Parse(Response)!;
        var rootMember = operation + "Type";
        response["data"]!["__schema"]![rootMember]![field] = JsonNode.Parse(value);
        var text = response.ToJsonString();
        var result = Resolve(text, operation, "reading");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQLIntrospection/September2025", Encoding.UTF8.GetBytes(text));
        await Assert.That(validation.Status).IsEqualTo(accepted ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Status).IsEqualTo(accepted ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!accepted) { await Assert.That(result.Diagnostic!.Path).IsEqualTo("$/data/__schema/" + rootMember + "/" + field); }
    }

    [Test]
    [Arguments("String", "specifiedByURL", "\"https://scalars.example/string\"", false)]
    [Arguments("Root", "specifiedByURL", "\"https://scalars.example/root\"", false)]
    [Arguments("Root", "specifiedByURL", "null", true)]
    [Arguments("String", "fields", "[]", false)]
    [Arguments("Root", "ofType", """{"kind":"SCALAR","name":"String"}""", false)]
    [Arguments("Mode", "isOneOf", "false", false)]
    [Arguments("Filter", "enumValues", "null", true)]
    public async Task IntrospectionChecksThatInapplicableTypeFieldsAreNull(string name, string field, string value, bool accepted)
    {
        var response = JsonNode.Parse(Response)!;
        var types = response["data"]!["__schema"]!["types"]!.AsArray();
        types.Single(type => type!["name"]!.GetValue<string>() == name)![field] = JsonNode.Parse(value);

        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(accepted ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!accepted) { await Assert.That(result.Diagnostic!.Path).EndsWith("/" + field); }
    }

    [Test]
    [Arguments("https://scalars.example/unit-code", true)]
    [Arguments("https://scalars.example/unit%2Fcode#reference", true)]
    [Arguments("./unit-code", false)]
    [Arguments("https://scalars.example/unit%GGcode", false)]
    [Arguments("https://scalars.example/unit code", false)]
    public async Task IntrospectionChecksSpecifiedByUrlOnCustomScalars(string url, bool valid)
    {
        var response = JsonNode.Parse(Response)!;
        JsonNode scalar = new JsonObject
        {
            ["kind"] = "SCALAR",
            ["name"] = "UnitCode",
            ["specifiedByURL"] = url,
            ["fields"] = null
        };
        response["data"]!["__schema"]!["types"]!.AsArray().Add(scalar);
        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid) { await Assert.That(result.Diagnostic!.Path).IsEqualTo("$/data/__schema/types/specifiedByURL"); }
    }

    [Test]
    [Arguments("__schema")]
    [Arguments("__type")]
    [Arguments("__typename")]
    public async Task IntrospectionSelectionDoesNotTreatImplicitFieldsAsApplicationOperations(string field)
    {
        var result = Resolve(Response, "query", field);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("standard-type", true)]
    [Arguments("unknown-type", false)]
    [Arguments("wrong-type-kind", false)]
    [Arguments("reserved-field", false)]
    [Arguments("incomplete-standard-enum", false)]
    public async Task IntrospectionReservesDoubleUnderscoreNamesForStandardTypeDeclarations(string scenario, bool accepted)
    {
        var response = JsonNode.Parse(Response)!;
        var types = response["data"]!["__schema"]!["types"]!.AsArray();
        if (scenario == "reserved-field")
        {
            types[1]!["fields"]![0]!["name"] = "__reading";
        }
        else if (scenario == "wrong-type-kind")
        {
            types.Single(type => (string?)type!["name"] == "__Type")!["kind"] = "SCALAR";
        }
        else
        {
            var enumType = types.Single(type => (string?)type!["name"] == "__TypeKind")!;
            if (scenario == "incomplete-standard-enum") { enumType["enumValues"]!.AsArray().RemoveAt(7); }
            if (scenario == "unknown-type") { enumType["name"] = "__NotAnIntrospectionType"; }
        }
        var bytes = Encoding.UTF8.GetBytes(response.ToJsonString());
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQLIntrospection/September2025", bytes);
        await Assert.That(validation.Status).IsEqualTo(accepted ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
    }

    [Test]
    [Arguments("unused-built-in", false)]
    [Arguments("directive-argument", true)]
    [Arguments("missing-built-in", false)]
    [Arguments("unused-custom", true)]
    public async Task IntrospectionBuiltInScalarInventoryMatchesNamedReferences(string scenario, bool accepted)
    {
        var response = JsonNode.Parse(Response)!;
        var schema = response["data"]!["__schema"]!;
        if (scenario != "missing-built-in")
        {
            JsonNode scalar = new JsonObject
            {
                ["kind"] = "SCALAR",
                ["name"] = scenario == "unused-custom" ? "Distance" : "Float",
                ["specifiedByURL"] = null
            };
            schema["types"]!.AsArray().Add(scalar);
        }
        if (scenario is "directive-argument" or "missing-built-in")
        {
            schema["directives"]!.AsArray().Add(JsonNode.Parse("""
                {"name":"precision","isRepeatable":false,"locations":["FIELD_DEFINITION"],
                 "args":[{"name":"step","type":{"kind":"SCALAR","name":"Float","ofType":null},
                          "defaultValue":null,"isDeprecated":false,"deprecationReason":null}]}
                """));
        }
        var text = response.ToJsonString();
        var result = Resolve(text, "query", "reading");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("GraphQLIntrospection/September2025", Encoding.UTF8.GetBytes(text));
        await Assert.That(validation.Status).IsEqualTo(accepted ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (accepted)
        {
            await Assert.That(result.GraphQlOperation!.Field).IsEqualTo("reading");
        }
        else
        {
            await Assert.That(result.GraphQlOperation).IsNull();
        }
    }

    [Test]
    [Arguments("query", "Root", "String!", false)]
    [Arguments("subscription", "Events", "[String]", true)]
    public async Task IntrospectionSelectionUsesDeclaredRootAndExactNativeTypes(string operation, string root, string type, bool streaming)
    {
        var result = Resolve(Response, operation, "reading");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var selected = result.GraphQlOperation!;
        await Assert.That(selected.RootType).IsEqualTo(root);
        await Assert.That(selected.ReturnType).IsEqualTo(type);
        await Assert.That(selected.IsStreaming).IsEqualTo(streaming);
        if (streaming)
        {
            using var field = JsonDocument.Parse(selected.FieldDefinition);
            await Assert.That(field.RootElement.GetProperty("isDeprecated").GetBoolean()).IsTrue();
        }
        else
        {
            await Assert.That(selected.Arguments.Single().Type).IsEqualTo("Filter");
        }
        await Assert.That(Resolve(Response, operation, "Reading").Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(Resolve(Response, "mutation", "reading").Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
    }

    [Test]
    [Arguments("consistent", true)]
    [Arguments("missing-implementation", false)]
    [Arguments("false-possible-type", false)]
    [Arguments("self-implementation", false)]
    [Arguments("incompatible-interface-field", false)]
    public async Task IntrospectionChecksPossibleTypesAgainstTheDeclaredInterfaceGraph(string scenario, bool accepted)
    {
        var response = JsonNode.Parse(Response)!;
        var types = response["data"]!["__schema"]!["types"]!.AsArray();
        var contract = JsonNode.Parse("""
            {"kind":"INTERFACE","name":"Reading","interfaces":[],"possibleTypes":[{"kind":"OBJECT","name":"Root","ofType":null}],"fields":[]}
            """)!;
        contract["fields"]!.AsArray().Add(types[1]!["fields"]![0]!.DeepClone());
        var reference = JsonNode.Parse("""{"kind":"INTERFACE","name":"Reading","ofType":null}""")!;
        if (scenario != "missing-implementation")
        {
            types[1]!["interfaces"]!.AsArray().Add(reference.DeepClone());
        }
        if (scenario == "false-possible-type")
        {
            contract["possibleTypes"]![0]!["name"] = "Events";
        }
        else if (scenario == "self-implementation")
        {
            contract["interfaces"]!.AsArray().Add(reference);
        }
        else if (scenario == "incompatible-interface-field")
        {
            contract["fields"]![0]!["type"] = JsonNode.Parse("""{"kind":"ENUM","name":"Mode","ofType":null}""");
        }
        types.Add(contract);
        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(accepted
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
    }

    [Test]
    [Arguments("{source: \"sensor\"}", null)]
    [Arguments("{source: 1}", "graphql.default")]
    [Arguments("{unknown: \"sensor\"}", "graphql.default")]
    [Arguments("null type Unrelated { x: String }", "graphql.default")]
    public async Task IntrospectionDefaultsUseExactGraphQlConstantAndInputTypeRules(string literal, string? code)
    {
        var response = JsonNode.Parse(Response)!;
        var field = response["data"]!["__schema"]!["types"]![1]!["fields"]![0]!;
        field["args"]![0]!["defaultValue"] = literal;
        var json = response.ToJsonString();
        var result = Resolve(json, "query", "reading");
        var validation = await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQLIntrospection/September2025", Encoding.UTF8.GetBytes(json));
        if (code is null)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
            return;
        }
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    public async Task IntrospectionRejectsRequiredSingularInputCyclesBeforeSelecting()
    {
        var response = JsonNode.Parse(Response)!;
        var field = response["data"]!["__schema"]!["types"]![3]!["inputFields"]![0]!;
        field["type"] = JsonNode.Parse("""{"kind":"NON_NULL","name":null,"ofType":{"kind":"INPUT_OBJECT","name":"Filter","ofType":null}}""");
        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("missing-root")]
    [Arguments("missing-default")]
    [Arguments("missing-input-deprecation")]
    [Arguments("missing-enum-inventory")]
    [Arguments("truncated-chain")]
    [Arguments("unresolved-reference")]
    [Arguments("required-deprecated-input")]
    [Arguments("oneof-default")]
    [Arguments("active-with-deprecation-reason")]
    [Arguments("errors")]
    public async Task IntrospectionRejectsIncompleteSchemaEvenWhenTheRequestedFieldExists(string missing)
    {
        var response = JsonNode.Parse(Response)!.AsObject();
        var schema = response["data"]!["__schema"]!.AsObject();
        var types = schema["types"]!.AsArray();
        var field = types[1]!["fields"]![0]!;
        switch (missing)
        {
            case "missing-root": schema.Remove("mutationType"); break;
            case "missing-default": field["args"]![0]!.AsObject().Remove("defaultValue"); break;
            case "missing-input-deprecation": types[3]!["inputFields"]![0]!.AsObject().Remove("isDeprecated"); break;
            case "missing-enum-inventory": types[4]!.AsObject().Remove("enumValues"); break;
            case "truncated-chain": field["type"]!["ofType"]!.AsObject().Remove("ofType"); break;
            case "unresolved-reference": field["type"]!["ofType"]!["name"] = "Missing"; break;
            case "required-deprecated-input":
                var argument = field["args"]![0]!;
                argument["type"] = JsonNode.Parse("""{"kind":"NON_NULL","name":null,"ofType":{"kind":"INPUT_OBJECT","name":"Filter","ofType":null}}""");
                break;
            case "oneof-default":
                types[3]!["isOneOf"] = true;
                types[3]!["inputFields"]![0]!["defaultValue"] = "\"sensor\"";
                break;
            case "active-with-deprecation-reason":
                field["deprecationReason"] = "Not actually deprecated";
                break;
            default: response["errors"] = new JsonArray(); break;
        }
        var result = Resolve(response.ToJsonString(), "query", "reading");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.GraphQlOperation).IsNull();
    }

    [Test]
    [Arguments("complete")]
    [Arguments("field")]
    [Arguments("enum")]
    [Arguments("argument")]
    [Arguments("input")]
    [Arguments("type")]
    [Arguments("signature")]
    [Arguments("deprecation")]
    public async Task AuthoritativeSdlDetectsFilteredApplicationInventoryBeforeSelection(string scenario)
    {
        var sdl = """
            schema { query: Root subscription: Events }
            type Root { legacy: String @deprecated reading(filter: Filter @deprecated): String! }
            type Events { reading: [String] @deprecated }
            input Filter { source: String legacy: String @deprecated }
            enum Mode { HISTORIC @deprecated LIVE }
            """u8.ToArray();
        var response = JsonNode.Parse(Response)!;
        var types = response["data"]!["__schema"]!["types"]!.AsArray();
        var fields = types[1]!["fields"]!.AsArray();
        if (scenario != "field")
        {
            fields.Add(JsonNode.Parse("""
                {"name":"legacy","args":[],"type":{"kind":"SCALAR","name":"String","ofType":null},
                 "isDeprecated":true,"deprecationReason":"No longer supported"}
                """));
        }
        if (scenario != "enum")
        {
            types[4]!["enumValues"]!.AsArray().Add(JsonNode.Parse("""
                {"name":"HISTORIC","isDeprecated":true,"deprecationReason":"No longer supported"}
                """));
        }
        if (scenario != "input")
        {
            types[3]!["inputFields"]!.AsArray().Add(JsonNode.Parse("""
                {"name":"legacy","type":{"kind":"SCALAR","name":"String","ofType":null},
                 "defaultValue":null,"isDeprecated":true,"deprecationReason":"No longer supported"}
                """));
        }
        if (scenario == "argument") { fields[0]!["args"]!.AsArray().Clear(); }
        if (scenario == "type") { types.RemoveAt(4); }
        if (scenario == "signature") { fields[0]!["type"] = fields[0]!["type"]!["ofType"]!.DeepClone(); }
        if (scenario == "deprecation")
        {
            fields[0]!["args"]![0]!["isDeprecated"] = false;
            fields[0]!["args"]![0]!["deprecationReason"] = null;
        }

        var json = response.ToJsonString();
        await Assert.That(Resolve(json, "query", "reading").GraphQlOperation).IsNotNull();
        var bytes = Encoding.UTF8.GetBytes(json);
        var options = new DocumentValidationOptions { GraphQlInventorySdl = sdl, MaxTotalBytes = bytes.Length + sdl.Length };
        var validator = new BuiltInDocumentValidator();
        var result = await validator.ValidateAsync("GraphQLIntrospection/September2025", bytes, options);
        var selection = await ApiOperationDocumentResolver.ResolveGraphQlIntrospectionAsync("application/json", bytes,
            ApiOperationReference.Parse("/apigroups/g/apis/a#operations/query/reading"), sdl);
        if (scenario == "complete")
        {
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(selection.GraphQlOperation).IsNotNull();
            var limited = await validator.ValidateAsync("GraphQLIntrospection/September2025", bytes,
                options with { MaxTotalBytes = options.MaxTotalBytes - 1 });
            await Assert.That(limited.Diagnostics.Single().Code).IsEqualTo("limit.total_bytes");
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("graphql.inventory");
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(selection.GraphQlOperation).IsNull();
        }
    }

    private static ApiOperationResolutionResult Resolve(string json, string operation, string field) =>
        ApiOperationDocumentResolver.Resolve("graphqlintrospection/september2025", "application/json",
            Encoding.UTF8.GetBytes(json), ApiOperationReference.Parse($"/apigroups/g/apis/a#operations/{operation}/{field}"));
}
