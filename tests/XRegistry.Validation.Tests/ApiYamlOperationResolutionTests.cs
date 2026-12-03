// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class ApiYamlOperationResolutionTests
{
    private const string Document = """
        openapi: 3.1.1
        info: { title: API, version: "1" }
        paths:
          /users:
            get:
              operationId: GetUser
              responses:
                200:
                  description: ok
        """;

    private static readonly ApiOperationReference s_operation =
        ApiOperationReference.Parse("/apigroups/g/apis/a#operations/GetUser");

    [Test]
    [Arguments("application/yaml")]
    [Arguments("application/x-yaml")]
    [Arguments("text/yaml")]
    [Arguments("text/x-yaml")]
    [Arguments("APPLICATION/YAML; charset=utf-8")]
    [Arguments("application/yaml; charset=utf-8; profile=\"one,two\"")]
    public async Task YamlMediaTypesSelectTheExactOperation(string contentType)
    {
        var result = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", contentType, Bytes(Document), s_operation);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentPath).IsEqualTo("$/paths/~1users/get");
        await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("GetUser");
        await Assert.That(result.Operation.GetProperty("responses").GetProperty("200")
            .GetProperty("description").GetString()).IsEqualTo("ok");
        await Assert.That(ApiOperationDocumentResolver.Capabilities.SupportsApiDocumentValidation).IsFalse();
    }

    [Test]
    [Arguments(1200, false)]
    [Arguments(1200, true)]
    [Arguments(1201, false)]
    [Arguments(1201, true)]
    [Arguments(12000, false)]
    [Arguments(12000, true)]
    [Arguments(12001, false)]
    [Arguments(12001, true)]
    [Arguments(65001, true)]
    public async Task YamlUnicodeEncodingsPreserveOperationAndScalarValues(int codePage, bool bom)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var document = encoding.GetBytes(Document.Replace("description: ok", "description: Caf\u00e9 \U0001f680",
            StringComparison.Ordinal));
        var bytes = bom ? encoding.GetPreamble().Concat(document).ToArray() : document;
        var result = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml", bytes, s_operation);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("GetUser");
        await Assert.That(result.Operation.GetProperty("responses").GetProperty("200")
            .GetProperty("description").GetString()).IsEqualTo("Caf\u00e9 \U0001f680");
    }

    [Test]
    [Arguments(1200)]
    [Arguments(12001)]
    public async Task TruncatedYamlUnicodeIsRejectedBeforeParsing(int codePage)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(Document)).ToArray();
        var result = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            bytes.AsMemory(0, bytes.Length - 1), s_operation);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Detail).Contains("detected encoding");
    }

    [Test]
    public async Task YamlScalarsAnchorsAndAliasesPreserveJsonValues()
    {
        var document = Document + """

                  x-values: &values [true, False, null, ~, 0012, 0x10, 0o10, .5, 1., 1e2, "01", yes, 2024-01-01]
                  x-copy: *values
                  x-string: !!str true
                  x-forced-string: ! true
                  x-integer: !!int 0007
                  x-float: !!float 1.5
                  x-text: |
                    first
                    second
            """;
        var result = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes(document), s_operation);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var values = result.Operation.GetProperty("x-values");
        await Assert.That(values[0].GetBoolean()).IsTrue();
        await Assert.That(values[1].GetBoolean()).IsFalse();
        await Assert.That(values[2].ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(values[3].ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(values[4].GetInt32()).IsEqualTo(12);
        await Assert.That(values[5].GetInt32()).IsEqualTo(16);
        await Assert.That(values[6].GetInt32()).IsEqualTo(8);
        await Assert.That(values[7].GetDouble()).IsEqualTo(0.5);
        await Assert.That(values[8].GetDouble()).IsEqualTo(1.0);
        await Assert.That(values[9].GetDouble()).IsEqualTo(100.0);
        await Assert.That(values[10].GetString()).IsEqualTo("01");
        await Assert.That(values[11].GetString()).IsEqualTo("yes");
        await Assert.That(values[12].GetString()).IsEqualTo("2024-01-01");
        await Assert.That(result.Operation.GetProperty("x-copy").GetRawText()).IsEqualTo(values.GetRawText());
        await Assert.That(result.Operation.GetProperty("x-string").GetString()).IsEqualTo("true");
        await Assert.That(result.Operation.GetProperty("x-forced-string").GetString()).IsEqualTo("true");
        await Assert.That(result.Operation.GetProperty("x-integer").GetInt32()).IsEqualTo(7);
        await Assert.That(result.Operation.GetProperty("x-float").GetDouble()).IsEqualTo(1.5);
        await Assert.That(result.Operation.GetProperty("x-text").GetString()).IsEqualTo("first\nsecond");
    }

    [Test]
    public async Task YamlAliasesCanSupplyAnOperationSelectedByPointer()
    {
        const string document = """
            openapi: 3.1.1
            info: { title: API, version: "1" }
            x-operation: &operation
              operationId: GetUser
              responses: { "200": { description: ok } }
            paths:
              /users:
                get: *operation
            """;
        var pointer = ApiOperationReference.Parse("/apigroups/g/apis/a#/paths/~1users/get");
        var result = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes(document), pointer);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentPath).IsEqualTo("$/paths/~1users/get");
        await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("GetUser");
    }

    [Test]
    [Arguments("x-invalid: !danger value")]
    [Arguments("x-invalid: !!timestamp 2026-01-01")]
    [Arguments("x-invalid: .nan")]
    [Arguments("x-invalid: {a: 1, a: 2}")]
    [Arguments("x-invalid: &loop [*loop]")]
    [Arguments("x-invalid: *missing")]
    [Arguments("x-invalid: { ? [a, b] : value }")]
    [Arguments("x-invalid: { !!int 1: value }")]
    public async Task InvalidYamlCannotAcquireAnExternalDependency(string invalid)
    {
        const string document = """
            openapi: 3.1.1
            info: { title: API, version: "1" }
            paths:
              /users:
                $ref: ./shared.yaml#/path
            """;
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenAPI/3.1", "application/yaml",
            Bytes(document + "\n" + invalid), s_operation, new Uri("https://api.example/root.yaml"),
            (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.yaml");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task MultipleDocumentsAndInvalidUtf8AreRejected()
    {
        var multiple = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes(Document + "\n---\nother: document"), s_operation);
        var invalidUtf8 = Bytes(Document + "\n# ").Concat(new byte[] { 0xff }).ToArray();
        var invalid = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            invalidUtf8, s_operation);

        await Assert.That(multiple.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(multiple.Diagnostic!.Code).IsEqualTo("document.yaml");
        await Assert.That(invalid.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(invalid.Diagnostic!.Code).IsEqualTo("document.yaml");
    }

    [Test]
    public async Task ExplicitYaml11DirectiveReportsUnsupported()
    {
        var result = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes("%YAML 1.1\n---\n" + Document), s_operation);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("yaml.version");
    }

    [Test]
    public async Task ExplicitYaml12DirectiveSelectsTheOperation()
    {
        var result = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes("%YAML 1.2\n---\n" + Document), s_operation);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentPath).IsEqualTo("$/paths/~1users/get");
        await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("GetUser");
    }

    [Test]
    public async Task MediaTypesDoNotInferYamlForJsonOrOtherApiFormats()
    {
        var json = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/json",
            Bytes(Document), s_operation);
        var openRpc = ApiOperationDocumentResolver.Resolve("OpenRPC/1.4", "application/yaml",
            Bytes(Document), s_operation);

        await Assert.That(json.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(json.Diagnostic!.Code).IsEqualTo("document.json");
        await Assert.That(openRpc.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(openRpc.Diagnostic!.Code).IsEqualTo("contenttype.unsupported");
    }

    [Test]
    [Arguments("OpenAPI/3.1", "application/yaml; charset")]
    [Arguments("OpenAPI/3.1", "application/json; charset=\"utf-8")]
    [Arguments("OpenAPI/3.1", "application/yaml; charset=utf-8; CHARSET=utf-16")]
    [Arguments("OpenAPI/3.1", "application/json; profile=one; PROFILE=one")]
    [Arguments("OpenAPI/3.1", "application/yaml; profile=\"caf\u00e9\"")]
    [Arguments("OpenRPC/1.4", "application/json; profile=\"caf\u00e9\"")]
    [Arguments("OpenRPC/1.4", "application/json; charset")]
    [Arguments("Swagger/2.0", "application/json; charset")]
    public async Task MalformedEntryMediaTypeFailsBeforeDocumentParsing(string format, string mediaType)
    {
        var result = ApiOperationDocumentResolver.Resolve(format, mediaType, "not a document"u8.ToArray(), s_operation);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.contenttype");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Undefined);
    }

    [Test]
    public async Task YamlByteLimitIsInclusive()
    {
        var prefix = Document + "\n#";
        var boundary = prefix.PadRight(ApiOperationDocumentResolver.Capabilities.MaxDocumentBytes, 'x');
        var accepted = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes(boundary), s_operation);
        var rejected = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes(boundary + "x"), s_operation);

        await Assert.That(accepted.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(rejected.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(rejected.Diagnostic!.Code).IsEqualTo("limit.bytes");
    }

    [Test]
    public async Task AliasExpansionRespectsNodeAndEncodedByteLimits()
    {
        var nodes = Document + "\nx-seed: &seed [1,1,1,1,1,1,1,1,1,1]\nx-many: [" +
            string.Join(",", Enumerable.Repeat("*seed", 10001)) + "]";
        var large = Document + "\nx-seed: &seed \"" + new string('x', 10000) + "\"\nx-many: [" +
            string.Join(",", Enumerable.Repeat("*seed", 110)) + "]";
        var nodeResult = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes(nodes), s_operation);
        var byteResult = ApiOperationDocumentResolver.Resolve("OpenAPI/3.1", "application/yaml",
            Bytes(large), s_operation);

        await Assert.That(nodeResult.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(nodeResult.Diagnostic!.Code).IsEqualTo("limit.nodes");
        await Assert.That(byteResult.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(byteResult.Diagnostic!.Code).IsEqualTo("limit.bytes");
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task ContentAwareReferencesUseEachDependencyMediaType(bool jsonEntry, bool utf16Dependency)
    {
        const string jsonRoot = """
            {"openapi":"3.1.1","info":{"title":"API","version":"1"},"paths":{"/users":{"$ref":"./part.yaml#/path"}}}
            """;
        const string yamlRoot = """
            openapi: 3.1.1
            info: { title: API, version: "1" }
            paths:
              /users:
                $ref: ./part.json#/path
            """;
        const string yamlDependency = """
            path:
              get:
                operationId: GetUser
                responses: { "200": { description: ok } }
            """;
        const string jsonDependency = """
            {"path":{"get":{"operationId":"GetUser","responses":{"200":{"description":"ok"}}}}}
            """;
        var dependency = utf16Dependency ? Encoding.BigEndianUnicode.GetBytes(yamlDependency) :
            Bytes(jsonEntry ? yamlDependency : jsonDependency);
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenAPI/3.1",
            jsonEntry ? "application/json" : "application/yaml", Bytes(jsonEntry ? jsonRoot : yamlRoot),
            s_operation, new Uri("https://api.example/root"), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(
                    new(dependency,
                        jsonEntry ? "application/x-yaml" : "application/json"));
            });

        var expectedUri = jsonEntry ? "https://api.example/part.yaml" : "https://api.example/part.json";
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("GetUser");
        await Assert.That(result.DocumentPath).IsEqualTo("$/path/get");
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(expectedUri);
        await Assert.That(calls.SequenceEqual([expectedUri])).IsTrue();
    }

    [Test]
    [Arguments("https://cdn.example/relocated/part.yaml", true)]
    [Arguments("./relocated/part.yaml", false)]
    [Arguments("https://cdn.example/part.yaml#path", false)]
    [Arguments("https://user@cdn.example/part.yaml", false)]
    public async Task ContentAwareDependenciesUseTheAuthorizedEffectiveUriForNestedReferences(string effectiveUri, bool valid)
    {
        const string root = """
            {"openapi":"3.1.1","info":{"title":"API","version":"1"},"paths":{"/users":{"$ref":"./part.yaml#/path"}}}
            """;
        const string relocated = "https://cdn.example/relocated/leaf.json";
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenAPI/3.1",
            "application/json", Bytes(root), s_operation, new Uri("https://api.example/root"), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(uri switch
                {
                    "https://api.example/part.yaml" => new(Bytes("path:\n  $ref: ./leaf.json#/path"), "application/yaml")
                    {
                        EffectiveUri = effectiveUri
                    },
                    relocated => new(Bytes("""{"path":{"get":{"operationId":"GetUser","responses":{"200":{"description":"ok"}}}}}"""),
                        "application/json"),
                    _ => throw new InvalidOperationException(uri)
                });
            });

        if (valid)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(relocated);
            await Assert.That(calls.SequenceEqual(["https://api.example/part.yaml", relocated])).IsTrue();
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.effective_uri");
            await Assert.That(calls.Single()).IsEqualTo("https://api.example/part.yaml");
        }
    }

    [Test]
    public async Task ContentAwareReferencesRejectWrongTypesAndRespectCallerDenial()
    {
        const string root = """
            {"openapi":"3.1.1","info":{"title":"API","version":"1"},"paths":{"/users":{"$ref":"./part#/path"}}}
            """;
        var baseUri = new Uri("https://api.example/root");
        var wrongMedia = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenAPI/3.1",
            "application/json", Bytes(root), s_operation, baseUri, (_, _) =>
                ValueTask.FromResult<ApiOperationDependencyDocument?>(new(Bytes("path: {}"), "text/plain")));
        var wrongSyntax = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenAPI/3.1",
            "application/json", Bytes(root), s_operation, baseUri, (_, _) =>
                ValueTask.FromResult<ApiOperationDependencyDocument?>(new(Bytes("path: {}"), "application/json")));
        var denied = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenAPI/3.1",
            "application/json", Bytes(root), s_operation, baseUri, (_, _) =>
                throw new UnauthorizedAccessException("denied"));

        await Assert.That(wrongMedia.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(wrongMedia.Diagnostic!.Code).IsEqualTo("contenttype.unsupported");
        await Assert.That(wrongSyntax.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(wrongSyntax.Diagnostic!.Code).IsEqualTo("dependency.json");
        await Assert.That(denied.Status).IsEqualTo(ApiOperationResolutionStatus.Denied);
        await Assert.That(denied.Diagnostic!.Code).IsEqualTo("dependency.denied");
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
}
