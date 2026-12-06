// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class GraphQlIntrospectionValidationTests
{
    [Test]
    [Arguments("null", "graphql.introspection_response", "$")]
    [Arguments("[]", "graphql.introspection_response", "$")]
    [Arguments("\"response\"", "graphql.introspection_response", "$")]
    [Arguments("{\"errors\":[],\"data\":{\"__schema\":{}}}", "graphql.introspection_errors", "$.errors")]
    [Arguments("{\"errors\":null,\"data\":{\"__schema\":{}}}", "graphql.introspection_errors", "$.errors")]
    [Arguments("{\"errors\":[],\"data\":{\"__schema\":{}},\"extensions\":null}", "graphql.introspection_errors", "$.errors")]
    [Arguments("{}", "graphql.introspection_data", "$.data")]
    [Arguments("{\"data\":null}", "graphql.introspection_data", "$.data")]
    [Arguments("{\"data\":null,\"extensions\":null}", "graphql.introspection_data", "$.data")]
    [Arguments("{\"data\":[]}", "graphql.introspection_data", "$.data")]
    [Arguments("{\"data\":{}}", "graphql.introspection_schema", "$.data.__schema")]
    [Arguments("{\"data\":{\"__schema\":null}}", "graphql.introspection_schema", "$.data.__schema")]
    [Arguments("{\"data\":{\"__schema\":[]}}", "graphql.introspection_schema", "$.data.__schema")]
    public async Task InvalidEnvelopeReportsTheViolatedRequirement(string json, string code, string path)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQLIntrospection/September2025", Encoding.UTF8.GetBytes(json));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo(code);
        await Assert.That(result.Diagnostics[0].Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("{", "json.syntax")]
    [Arguments("{\"data\":{},\"data\":{}}", "json.duplicate_property")]
    [Arguments("{\"data\":{\"__schema\":{\"name\":1,\"name\":2}}}", "json.duplicate_property")]
    public async Task JsonParsingRejectsMalformedOrDuplicateMembers(string json, string code)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQLIntrospection/September2025", Encoding.UTF8.GetBytes(json));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo(code);
    }

    [Test]
    public async Task JsonParsingRejectsInvalidUtf8()
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQLIntrospection/September2025", new byte[] { (byte)'{', 0xff, (byte)'}' });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("json.syntax");
    }

    [Test]
    [Arguments("GraphQLIntrospection/September2025")]
    [Arguments("graphqlintrospection/september2025")]
    public async Task PartialSchemaIsInvalidAndDoesNotResolveReferences(string format)
    {
        const string json = """
            {"data":{"__schema":{"queryType":{"name":"Query"},"types":[{"kind":"OBJECT","name":"Query"}]}},"extensions":{"trace":"retained"}}
            """;
        var calls = 0;
        var options = new DocumentValidationOptions
        {
            DocumentUri = new Uri("https://registry.example/graphql"),
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            }
        };
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(json), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("graphql.introspection");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("null")]
    [Arguments("[]")]
    [Arguments("\"trace\"")]
    [Arguments("true")]
    [Arguments("0")]
    public async Task NonObjectExtensionsInvalidateTheResponse(string extensions)
    {
        var json = "{\"data\":{\"__schema\":{}},\"extensions\":" + extensions + "}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQLIntrospection/September2025", Encoding.UTF8.GetBytes(json));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(1);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("graphql.introspection_extensions");
        await Assert.That(result.Diagnostics[0].Path).IsEqualTo("$.extensions");
    }

    [Test]
    [Arguments("{}")]
    [Arguments("{\"trace\":{\"attempts\":[1,null]}}")]
    public async Task ObjectExtensionsRemainUninterpreted(string extensions)
    {
        var response = JsonNode.Parse(GraphQlIntrospectionOperationTests.Response)!;
        response["extensions"] = JsonNode.Parse(extensions);
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQLIntrospection/September2025", Encoding.UTF8.GetBytes(response.ToJsonString()));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task UnknownResponseMembersAreIgnored()
    {
        var response = JsonNode.Parse(GraphQlIntrospectionOperationTests.Response)!;
        response["unknown"] = JsonNode.Parse("""{"extensions":null}""");
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQLIntrospection/September2025", Encoding.UTF8.GetBytes(response.ToJsonString()));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task ExtensionValuesRespectInclusiveResourceLimits()
    {
        var document = Encoding.UTF8.GetBytes(
            """{"data":{"__schema":{}},"extensions":{"trace":{"span":[1,null]}}}""");
        var validator = new BuiltInDocumentValidator();
        var exact = new DocumentValidationOptions
        {
            MaxDocumentBytes = document.Length,
            MaxTotalBytes = document.Length,
            MaxNodes = 8,
            MaxDepth = 5,
            MaxWork = document.Length + 5
        };
        var sufficient = await validator.ValidateAsync("GraphQLIntrospection/September2025", document, exact);
        var nodeLimited = await validator.ValidateAsync("GraphQLIntrospection/September2025", document,
            exact with { MaxNodes = 7 });
        var depthLimited = await validator.ValidateAsync("GraphQLIntrospection/September2025", document,
            exact with { MaxDepth = 4 });
        var workLimited = await validator.ValidateAsync("GraphQLIntrospection/September2025", document,
            exact with { MaxWork = document.Length + 4 });

        await Assert.That(sufficient.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(sufficient.Diagnostics[0].Code).IsEqualTo("graphql.introspection");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics[0].Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics[0].Code).IsEqualTo("limit.depth");
        await Assert.That(workLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workLimited.Diagnostics[0].Code).IsEqualTo("limit.work");
    }

    [Test]
    public async Task EnvelopeChecksHonorInclusiveBudgets()
    {
        var document = Encoding.UTF8.GetBytes("""{"data":{"__schema":{}}}""");
        var validator = new BuiltInDocumentValidator();
        var exact = new DocumentValidationOptions
        {
            MaxDocumentBytes = document.Length,
            MaxTotalBytes = document.Length,
            MaxNodes = 3,
            MaxDepth = 3,
            MaxWork = document.Length + 5
        };
        var sufficient = await validator.ValidateAsync("GraphQLIntrospection/September2025", document, exact);
        var byteLimited = await validator.ValidateAsync("GraphQLIntrospection/September2025", document,
            exact with { MaxDocumentBytes = document.Length - 1 });
        var totalLimited = await validator.ValidateAsync("GraphQLIntrospection/September2025", document,
            exact with { MaxTotalBytes = document.Length - 1 });
        var nodeLimited = await validator.ValidateAsync("GraphQLIntrospection/September2025", document,
            exact with { MaxNodes = 2 });
        var depthLimited = await validator.ValidateAsync("GraphQLIntrospection/September2025", document,
            exact with { MaxDepth = 2 });
        var workLimited = await validator.ValidateAsync("GraphQLIntrospection/September2025", document,
            exact with { MaxWork = document.Length + 4 });

        await Assert.That(sufficient.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(sufficient.Diagnostics[0].Code).IsEqualTo("graphql.introspection");
        await Assert.That(byteLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(byteLimited.Diagnostics[0].Code).IsEqualTo("limit.bytes");
        await Assert.That(totalLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(totalLimited.Diagnostics[0].Code).IsEqualTo("limit.total_bytes");
        await Assert.That(nodeLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodeLimited.Diagnostics[0].Code).IsEqualTo("limit.nodes");
        await Assert.That(depthLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthLimited.Diagnostics[0].Code).IsEqualTo("limit.depth");
        await Assert.That(workLimited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workLimited.Diagnostics[0].Code).IsEqualTo("limit.work");
    }

    [Test]
    public async Task CancelledValidationPropagatesCancellation()
    {
        var document = Encoding.UTF8.GetBytes("""{"data":{"__schema":{}}}""");

        await Assert.That(async () => await new BuiltInDocumentValidator().ValidateAsync(
            "GraphQLIntrospection/September2025", document, cancellationToken: new CancellationToken(true)))
            .Throws<OperationCanceledException>();
    }
}
