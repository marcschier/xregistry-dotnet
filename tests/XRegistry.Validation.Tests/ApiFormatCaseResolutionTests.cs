// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class ApiFormatCaseResolutionTests
{
    [Test]
    [Arguments("OpenAPI/3.0")]
    [Arguments("OpenAPI/3.1")]
    [Arguments("Swagger/2.0")]
    [Arguments("OpenRPC/1.4")]
    [Arguments("AvroProtocol/1.12.0")]
    [Arguments("AvroIDL/1.12.0")]
    [Arguments("Smithy/2.0")]
    [Arguments("gRPC/proto3")]
    [Arguments("GraphQL/September2025")]
    [Arguments("WSDL/1.1")]
    [Arguments("WSDL/2.0")]
    public async Task SupportedFormatCasingPreservesTheSelectedNativeOperation(string canonicalFormat)
    {
        var fixture = Fixture(canonicalFormat);
        var reference = ApiOperationReference.Parse(fixture.Reference);
        var bytes = Encoding.UTF8.GetBytes(fixture.Document);
        var baseline = await ApiOperationDocumentResolver.ResolveAsync(canonicalFormat, fixture.ContentType, bytes, reference);
        await Assert.That(baseline.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);

        foreach (var spelling in new[] { canonicalFormat.ToLowerInvariant(), canonicalFormat.ToUpperInvariant() })
        {
            var actual = await ApiOperationDocumentResolver.ResolveAsync(spelling, fixture.ContentType, bytes, reference);
            await Assert.That(actual.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(actual.Diagnostic).IsNull();
            await Assert.That(actual.DocumentPath).IsEqualTo(baseline.DocumentPath);
            await Assert.That(actual.Operation.ValueKind).IsEqualTo(baseline.Operation.ValueKind);
            if (baseline.Operation.ValueKind == JsonValueKind.Object)
            {
                await Assert.That(actual.Operation.GetRawText()).IsEqualTo(baseline.Operation.GetRawText());
            }
            if (baseline.GrpcOperation is { } grpc)
            {
                var selected = actual.GrpcOperation ?? throw new InvalidOperationException("Expected a gRPC operation.");
                await Assert.That(selected.ServiceName).IsEqualTo(grpc.ServiceName);
                await Assert.That(selected.MethodName).IsEqualTo(grpc.MethodName);
                await Assert.That(selected.RequestType).IsEqualTo(grpc.RequestType);
                await Assert.That(selected.ResponseType).IsEqualTo(grpc.ResponseType);
                await Assert.That(selected.ClientStreaming).IsEqualTo(grpc.ClientStreaming);
                await Assert.That(selected.ServerStreaming).IsEqualTo(grpc.ServerStreaming);
            }
            if (baseline.GraphQlOperation is { } graphQl)
            {
                var selected = actual.GraphQlOperation ?? throw new InvalidOperationException("Expected a GraphQL operation.");
                await Assert.That(selected.Kind).IsEqualTo(graphQl.Kind);
                await Assert.That(selected.RootType).IsEqualTo(graphQl.RootType);
                await Assert.That(selected.Field).IsEqualTo(graphQl.Field);
                await Assert.That(selected.ReturnType).IsEqualTo(graphQl.ReturnType);
                await Assert.That(selected.FieldDefinition).IsEqualTo(graphQl.FieldDefinition);
                await Assert.That(selected.IsStreaming).IsEqualTo(graphQl.IsStreaming);
            }
            if (baseline.WsdlOperation is { } wsdl)
            {
                var selected = actual.WsdlOperation ?? throw new InvalidOperationException("Expected a WSDL operation.");
                await Assert.That(selected.OperationName).IsEqualTo(wsdl.OperationName);
                await Assert.That(selected.MessageExchangePattern).IsEqualTo(wsdl.MessageExchangePattern);
                await Assert.That(selected.OperationXml).IsEqualTo(wsdl.OperationXml);
            }
            if (baseline.Wsdl20Operation is { } wsdl20)
            {
                var selected = actual.Wsdl20Operation ?? throw new InvalidOperationException("Expected a WSDL 2.0 operation.");
                await Assert.That(selected.OperationName).IsEqualTo(wsdl20.OperationName);
                await Assert.That(selected.MessageExchangePattern).IsEqualTo(wsdl20.MessageExchangePattern);
                await Assert.That(selected.OperationXml).IsEqualTo(wsdl20.OperationXml);
            }
        }
    }

    [Test]
    [Arguments("OpenAPI/3.0")]
    [Arguments("OpenAPI/3.1")]
    [Arguments("Swagger/2.0")]
    [Arguments("OpenRPC/1.4")]
    [Arguments("AvroProtocol/1.12.0")]
    [Arguments("AvroIDL/1.12.0")]
    [Arguments("Smithy/2.0")]
    [Arguments("gRPC/proto3")]
    [Arguments("GraphQL/September2025")]
    [Arguments("WSDL/1.1")]
    [Arguments("WSDL/2.0")]
    public async Task CaseInsensitiveFormatDoesNotChangeCaseSensitiveOperationNames(string canonicalFormat)
    {
        var fixture = Fixture(canonicalFormat);
        var wrongCase = fixture.Reference.Replace("Get", "get", StringComparison.Ordinal)
            .Replace("Read", "read", StringComparison.Ordinal);
        var result = await ApiOperationDocumentResolver.ResolveAsync(canonicalFormat.ToLowerInvariant(),
            fixture.ContentType, Encoding.UTF8.GetBytes(fixture.Document), ApiOperationReference.Parse(wrongCase));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("selection.not_found");
    }

    [Test]
    [Arguments("openapi/3.2")]
    [Arguments("OPENRPC/1.5")]
    [Arguments("avroprotocol/1.12.1")]
    [Arguments("SMITHY/1.0")]
    [Arguments("grpc/proto2")]
    [Arguments("wsdl/3.0")]
    [Arguments("GraphQLIntrospection/October2021")]
    [Arguments("AcmeApi/1.0")]
    public async Task DifferentProfilesRemainUnsupportedRegardlessOfSpelling(string format)
    {
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/json",
            "{}"u8.ToArray(), ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Get"),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("format.unsupported");
        await Assert.That(result.Diagnostic.Detail).IsEqualTo($"The API format '{format}' is not supported.");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("OpenAPI/3.0", """
        openapi: 3.0.4
        info: { title: API, version: "1" }
        paths:
          /users:
            get:
              operationId: GetUser
              responses:
                "200":
                  description: ok
        """)]
    [Arguments("OpenAPI/3.1", """
        openapi: 3.1.1
        info: { title: API, version: "1" }
        paths:
          /users:
            get:
              operationId: GetUser
              responses:
                "200":
                  description: ok
        """)]
    [Arguments("Swagger/2.0", """
        swagger: "2.0"
        info: { title: API, version: "1" }
        paths:
          /users:
            get:
              operationId: GetUser
              responses:
                "200":
                  description: ok
        """)]
    public async Task YamlRepresentationsSelectExactOperationsAcrossOpenApiAndSwaggerProfiles(
        string format, string document)
    {
        var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/yaml",
            Encoding.UTF8.GetBytes(document),
            ApiOperationReference.Parse("/apigroups/g/apis/a#operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("GetUser");
        await Assert.That(result.DocumentPath).IsEqualTo("$/paths/~1users/get");
        await Assert.That(result.Diagnostic).IsNull();
    }

    [Test]
    [Arguments("application/json", "\"2.0\"", true)]
    [Arguments("application/json", "\"2.1\"", false)]
    [Arguments("application/json", "2.0", false)]
    [Arguments("application/yaml", "\"2.0\"", true)]
    [Arguments("application/yaml", "\"2.1\"", false)]
    [Arguments("application/yaml", "2.0", false)]
    public async Task SwaggerProfileChecksTheRootVersionIndependentlyOfInfoVersion(
        string mediaType, string rootVersion, bool valid)
    {
        var infoVersion = valid ? "7.4" : "2.0";
        var document = mediaType == "application/json" ? $$"""
            {"swagger":{{rootVersion}},"info":{"title":"API","version":"{{infoVersion}}"},
             "paths":{"/users":{"get":{"operationId":"GetUser","responses":{"200":{"description":"ok"} } } } } }
            """ : $$"""
            swagger: {{rootVersion}}
            info: { title: API, version: "{{infoVersion}}" }
            paths:
              /users:
                get:
                  operationId: GetUser
                  responses:
                    "200": { description: ok }
            """;
        var result = ApiOperationDocumentResolver.Resolve("Swagger/2.0", mediaType, Encoding.UTF8.GetBytes(document),
            ApiOperationReference.Parse("/apigroups/g/apis/a#operations/GetUser"));
        await Assert.That(result.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(result.DocumentPath).IsEqualTo("$/paths/~1users/get");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.swagger_version");
            await Assert.That(result.Diagnostic.Path).IsEqualTo("$/swagger");
        }
    }

    private static (string ContentType, string Document, string Reference) Fixture(string format)
    {
        const string operation = "/apigroups/g/apis/a#operations/Get";
        return format switch
        {
            "OpenAPI/3.0" => ("application/json",
                """{"openapi":"3.0.4","paths":{"/p":{"get":{"operationId":"Get","responses":{"200":{"description":"ok"}}}}}}""",
                operation),
            "OpenAPI/3.1" => ("application/json",
                """{"openapi":"3.1.1","paths":{"/p":{"get":{"operationId":"Get","responses":{"200":{"description":"ok"}}}}}}""",
                operation),
            "Swagger/2.0" => ("application/json",
                """{"swagger":"2.0","paths":{"/p":{"get":{"operationId":"Get","responses":{"200":{"description":"ok"}}}}}}""",
                operation),
            "OpenRPC/1.4" => ("application/json",
                """{"openrpc":"1.4.0","info":{"title":"Test","version":"1"},"methods":[{"name":"Get","params":[]}]}""",
                operation),
            "AvroProtocol/1.12.0" => ("application/json",
                """{"protocol":"Test","messages":{"Get":{"request":[],"response":"null","one-way":true}}}""",
                operation),
            "AvroIDL/1.12.0" => ("text/plain",
                "protocol Test { void Get() oneway; }",
                operation),
            "Smithy/2.0" => ("application/json",
                """{"smithy":"2.0","shapes":{"sample#Get":{"type":"operation"}}}""",
                "/apigroups/g/apis/a#operations/sample%23Get"),
            "gRPC/proto3" => ("text/plain",
                "syntax='proto3'; package sample; message M {} service S { rpc Get(stream M) returns (stream M); }",
                "/apigroups/g/apis/a#services/sample.S/operations/Get"),
            "GraphQL/September2025" => ("text/plain", "type Query { Get: String }",
                "/apigroups/g/apis/a#operations/query/Get"),
            "WSDL/1.1" => ("application/xml",
                """<definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:api" targetNamespace="urn:api"><message name="M"/><portType name="Port"><operation name="Read"><input message="t:M"/></operation></portType></definitions>""",
                "/apigroups/g/apis/a#interfaces/%7Burn:api%7DPort/operations/Read"),
            "WSDL/2.0" => ("application/xml",
                """<description xmlns="http://www.w3.org/ns/wsdl" targetNamespace="urn:api"><interface name="Port"><operation name="Read" pattern="http://www.w3.org/ns/wsdl/in-only"><input element="#none"/></operation></interface></description>""",
                "/apigroups/g/apis/a#interfaces/%7Burn:api%7DPort/operations/%7Burn:api%7DRead"),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }
}
