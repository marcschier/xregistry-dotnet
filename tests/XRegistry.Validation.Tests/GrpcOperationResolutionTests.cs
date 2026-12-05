// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class GrpcOperationResolutionTests
{
    [Test]
    [Arguments(false, "text/plain; charset=utf-8", true)]
    [Arguments(false, "text/plain; charset=iso-8859-1", false)]
    [Arguments(false, "application/octet-stream", false)]
    [Arguments(true, "application/octet-stream", true)]
    [Arguments(true, "application/json", false)]
    public async Task BuiltInGrpcValidationHonorsDeclaredSourceAndDescriptorRepresentations(
        bool descriptor, string mediaType, bool valid)
    {
        var source = descriptor ? CreateDescriptorSet() :
            "syntax='proto3'; message Row {} service Catalog { rpc Read(Row) returns(Row); }"u8.ToArray();
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            descriptor ? "gRPC/descriptor-set" : "gRPC/proto3", source, new() { DocumentContentType = mediaType });

        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(valid ? null : "contenttype.unsupported");
    }

    [Test]
    [Arguments("full_imports_lite", false)]
    [Arguments("full_direct_imports_lite", false)]
    [Arguments("lite_imports_lite", true)]
    [Arguments("lite_generic_cpp", false)]
    [Arguments("lite_generic_java", false)]
    [Arguments("lite_generic_direct_java", false)]
    [Arguments("full_generic_java", true)]
    public async Task GrpcDescriptorSetUsesFileOptimizationModeForImportsAndServices(string scenario, bool valid)
    {
        var lite = scenario.StartsWith("lite_", StringComparison.Ordinal);
        var genericField = scenario.EndsWith("_cpp", StringComparison.Ordinal) ? 16 :
            scenario.EndsWith("_java", StringComparison.Ordinal) ? 17 : 0;
        var optimize = scenario.Contains("_direct_", StringComparison.Ordinal)
            ? DescriptorUninterpretedOption("optimize_for", false, lite ? "LITE_RUNTIME" : "SPEED")
            : VarintField(9, lite ? 3UL : 1UL);
        var generic = scenario == "lite_generic_direct_java"
            ? DescriptorUninterpretedOption("java_generic_services", false, "true")
            : genericField == 0 ? [] : VarintField(genericField, 1);
        var options = LengthDelimitedField(8, Concat(optimize, generic));
        var imports = scenario.EndsWith("_imports_lite", StringComparison.Ordinal);
        var root = CreateDescriptorSet(dependency: imports ? "types.proto" : null, additionalFileField: options);
        var document = imports
            ? Concat(root, LengthDelimitedField(1, DescriptorFile("types.proto", "fixture", LengthDelimitedField(8, VarintField(9, 3)))))
            : root;

        await AssertDescriptorOutcomeAsync(document, valid, imports ? "protobuf.lite_import" : "protobuf.lite_service");
    }

    [Test]
    [Arguments(1000, "bare", null)]
    [Arguments(1001, "bare", null)]
    [Arguments(1001, "overlap", "protobuf.extension")]
    [Arguments(1000, "reserved", "protobuf.reserved")]
    [Arguments(1001, "ordinary_field", "protobuf.reserved")]
    [Arguments(1001, "option", "descriptor.edition_extension")]
    public async Task GrpcEditionDescriptorsValidateBareExtensionRanges(int edition, string scenario, string? code)
    {
        var range = scenario == "option" ? LengthDelimitedField(5,
            Concat(DescriptorRange(100, 200), LengthDelimitedField(3, VarintField(10, 0)))) : DescriptorExtensionRange(100, 200);
        var members = new List<byte[]> { range };
        if (scenario == "overlap") { members.Add(DescriptorExtensionRange(150, 201)); }
        if (scenario == "reserved") { members.Add(DescriptorReservedRange(120, 121)); }
        if (scenario == "ordinary_field") { members.Add(DescriptorField("used", 120)); }
        var descriptor = CreateDescriptorSet(edition: edition, syntax: "editions",
            requestMessage: DescriptorMessage("Request", members.ToArray()));

        if (scenario == "option") { await AssertDescriptorUnsupportedAsync(descriptor, code!); }
        else { await AssertDescriptorOutcomeAsync(descriptor, code is null, code ?? "protobuf.extension"); }
    }

    [Test]
    [Arguments("declared", true)]
    [Arguments("reserved", true)]
    [Arguments("out_of_range", false)]
    [Arguments("duplicate_number", false)]
    [Arguments("duplicate_name", false)]
    [Arguments("unqualified_type", false)]
    [Arguments("unverified", false)]
    public async Task GrpcEdition2024ValidatesRetainedExtensionRangeDeclarations(string scenario, bool valid)
    {
        static byte[] Declaration(int number, string? name, string? type, bool reserved = false) =>
            LengthDelimitedField(2, Concat(VarintField(1, (ulong)number),
                name is null ? [] : LengthDelimitedField(2, Encoding.UTF8.GetBytes(name)),
                type is null ? [] : LengthDelimitedField(3, Encoding.UTF8.GetBytes(type)),
                reserved ? VarintField(5, 1) : []));
        static byte[] Range(int start, int end, params byte[][] options) =>
            LengthDelimitedField(5, Concat(DescriptorRange(start, end), LengthDelimitedField(3, Concat(options))));

        var first = scenario == "reserved" ? Declaration(100, null, null, reserved: true) :
            Declaration(scenario == "out_of_range" ? 200 : 100, ".sample.item",
                scenario == "unqualified_type" ? "Request" : ".sample.Request");
        var range = Range(100, 200, first,
            scenario == "duplicate_number" ? Declaration(100, ".sample.other", "int32") :
                VarintField(3, scenario == "unverified" ? 1UL : 0UL));
        var request = DescriptorMessage("Request", range,
            scenario == "duplicate_name" ? Range(200, 300, Declaration(200, ".sample.item", "int32")) : []);

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(edition: 1001, syntax: "editions", requestMessage: request),
            valid, "protobuf.extension_declaration");
    }

    [Test]
    [Arguments(1000, "weak", true)]
    [Arguments(1001, "weak", false)]
    [Arguments(1000, "java_false", true)]
    [Arguments(1001, "java_false", false)]
    [Arguments(1001, "java_true", false)]
    [Arguments(1001, "java_direct", false)]
    [Arguments(1001, "java_extension", true)]
    public async Task GrpcEdition2024RejectsLegacyWeakImportsAndJavaMultipleFiles(
        int edition, string scenario, bool valid)
    {
        var extra = scenario switch
        {
            "weak" => VarintField(11, 0),
            "java_direct" or "java_extension" => LengthDelimitedField(8,
                DescriptorUninterpretedOption("java_multiple_files", scenario == "java_extension", "false")),
            _ => LengthDelimitedField(8, VarintField(10, scenario == "java_true" ? 1UL : 0UL))
        };
        var root = CreateDescriptorSet(edition: edition, syntax: "editions",
            dependency: scenario == "weak" ? "types.proto" : null, additionalFileField: extra);
        var document = scenario == "weak"
            ? Concat(root, LengthDelimitedField(1, DescriptorFile("types.proto", "fixture"))) : root;

        await AssertDescriptorOutcomeAsync(document, valid,
            scenario == "weak" ? "descriptor.weak_dependency" : "protobuf.option");
    }

    [Test]
    public async Task GrpcDescriptorSetAcceptsProtocEdition2024WithStrippedNamingStyle()
    {
        // protoc 33.5 compiled an Edition 2024 schema with STYLE_LEGACY and a camelCase field.
        var descriptor = Convert.FromBase64String(
            "CpgBCg1maXh0dXJlLnByb3RvEgZzYW1wbGUiKgoHUmVxdWVzdBIfCgljYW1lbENhc2UYASABKAU6ATVSCWNhbWVsQ2FzZSIKCghSZXNwb25zZTI1CgVVc2VycxIsCgdHZXRVc2VyEg8uc2FtcGxlLlJlcXVlc3QaEC5zYW1wbGUuUmVzcG9uc2VCA5IDAGIIZWRpdGlvbnNw6Qc=");

        await AssertDescriptorOutcomeAsync(descriptor, true);
    }

    [Test]
    [Arguments(1001, "plain", null)]
    [Arguments(1001, "visibility", null)]
    [Arguments(1001, "unknown_visibility", "descriptor.visibility")]
    [Arguments(1001, "source_naming", null)]
    [Arguments(1002, "plain", "descriptor.edition")]
    public async Task GrpcDescriptorSetRecognizesEdition2024RuntimeDescriptors(int edition, string scenario, string? code)
    {
        var field = DescriptorField("camelCase", 1, defaultValue: "5");
        var request = scenario is "visibility" or "unknown_visibility"
            ? DescriptorMessage("Request", field, VarintField(11, scenario == "visibility" ? 1UL : 42UL))
            : DescriptorMessage("Request", field);
        var options = scenario == "source_naming"
            ? LengthDelimitedField(8, LengthDelimitedField(50, VarintField(7, 2))) : null;
        var descriptor = CreateDescriptorSet(edition: edition, syntax: "editions",
            requestMessage: request, additionalFileField: options);

        if (code is not null) { await AssertDescriptorUnsupportedAsync(descriptor, code); }
        else { await AssertDescriptorOutcomeAsync(descriptor, true); }
    }

    [Test]
    [Arguments("normal", true)]
    [Arguments("underscore", false)]
    [Arguments("message_legacy", true)]
    [Arguments("field_legacy", true)]
    [Arguments("nested_strict", false)]
    [Arguments("oneof", false)]
    [Arguments("oneof_legacy", true)]
    [Arguments("enum_value", false)]
    [Arguments("method", false)]
    public async Task GrpcEdition2024ValidatesRetainedNamingStylesWithScopedOverrides(string scenario, bool valid)
    {
        static byte[] Style(int option, int feature, ulong value) =>
            LengthDelimitedField(option, LengthDelimitedField(feature, VarintField(7, value)));
        var fieldStyle = scenario == "field_legacy" ? new[] { Style(8, 21, 2) } : [];
        var field = DescriptorField(scenario switch
        {
            "underscore" => "value_2",
            "message_legacy" or "field_legacy" => "camelCase",
            _ => "valid_name"
        }, 1, extraFields: fieldStyle);
        var request = scenario switch
        {
            "message_legacy" => DescriptorMessage("Request", field, Style(7, 12, 2)),
            "nested_strict" => DescriptorMessage("Request", LengthDelimitedField(3, DescriptorMessage("nested", Style(7, 12, 1)))),
            "oneof" => DescriptorMessage("Request", DescriptorField("value", 1, extraFields: [VarintField(9, 0)]),
                LengthDelimitedField(8, LengthDelimitedField(1, "camelCase"u8.ToArray()))),
            "oneof_legacy" => DescriptorMessage("Request", DescriptorField("camelCase", 1, extraFields: [VarintField(9, 0)]),
                LengthDelimitedField(8, Concat(LengthDelimitedField(1, "choice"u8.ToArray()), Style(2, 1, 2)))),
            "enum_value" => DescriptorMessage("Request", LengthDelimitedField(4,
                DescriptorEnumDeclaration("State", DescriptorEnumValue("lowercase", 0)))),
            _ => DescriptorMessage("Request", field)
        };
        var additionalMethod = scenario == "method" ? DescriptorMethod("lowercase", ".sample.Request", ".sample.Response") : null;
        var document = CreateDescriptorSet(edition: 1001, syntax: "editions", requestMessage: request,
            additionalFileField: Style(8, 50, scenario == "nested_strict" ? 2UL : 1UL), additionalMethod: additionalMethod);

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.naming_style");
    }

    [Test]
    [Arguments(1, true, null, null)]
    [Arguments(2, false, null, null)]
    [Arguments(2, true, null, "protobuf.visibility")]
    [Arguments(2, true, 2, null)]
    [Arguments(3, false, null, "protobuf.visibility")]
    [Arguments(3, false, 2, null)]
    [Arguments(1, false, 1, "protobuf.visibility")]
    [Arguments(4, false, null, "protobuf.visibility")]
    [Arguments(4, false, 2, null)]
    public async Task GrpcEdition2024FieldsHonorRetainedFileVisibilityDefaults(
        int visibilityDefault, bool nested, int? explicitVisibility, string? code)
    {
        var foreign = explicitVisibility is { } own
            ? DescriptorMessage("Foreign", VarintField(11, (ulong)own))
            : DescriptorMessage("Foreign");
        var declaration = LengthDelimitedField(4, nested
            ? DescriptorMessage("Outer", LengthDelimitedField(3, foreign)) : foreign);
        var features = LengthDelimitedField(8, LengthDelimitedField(50, VarintField(8, (ulong)visibilityDefault)));
        var dependency = LengthDelimitedField(1, Concat(LengthDelimitedField(1, "types.proto"u8.ToArray()),
            LengthDelimitedField(2, "fixture"u8.ToArray()), declaration, features,
            LengthDelimitedField(12, "editions"u8.ToArray()), VarintField(14, 1001)));
        var field = DescriptorField("item", 1, type: 11,
            typeName: nested ? ".fixture.Outer.Foreign" : ".fixture.Foreign");
        var root = CreateDescriptorSet(edition: 1001, syntax: "editions", dependency: "types.proto",
            requestMessage: DescriptorMessage("Request", field));
        var document = Concat(root, dependency);

        await AssertDescriptorOutcomeAsync(document, code is null, code ?? "protobuf.visibility");
    }

    [Test]
    [Arguments("message", false)]
    [Arguments("without_range", false)]
    [Arguments("canonical", true)]
    [Arguments("starts_at_one", true)]
    [Arguments("wrong_range", false)]
    [Arguments("exported_parent", false)]
    [Arguments("nested_parent", false)]
    public async Task GrpcEdition2024StrictVisibilityLimitsNestedExports(string scenario, bool valid)
    {
        var exportEnum = LengthDelimitedField(4, DescriptorEnumDeclaration("State",
            DescriptorEnumValue("LIVE", 0), VarintField(6, 2)));
        var container = scenario switch
        {
            "message" => DescriptorMessage("Request", LengthDelimitedField(3, DescriptorMessage("Nested", VarintField(11, 2)))),
            "without_range" => DescriptorMessage("Request", exportEnum),
            "starts_at_one" => DescriptorMessage("Request", exportEnum, DescriptorReservedRange(1, 9)),
            "wrong_range" => DescriptorMessage("Request", exportEnum, DescriptorReservedRange(2, 9)),
            "exported_parent" => DescriptorMessage("Request", exportEnum, DescriptorReservedRange(1, 536870912), VarintField(11, 2)),
            "nested_parent" => DescriptorMessage("Request", LengthDelimitedField(3,
                DescriptorMessage("Namespace", exportEnum, DescriptorReservedRange(1, 536870912)))),
            _ => DescriptorMessage("Request", exportEnum, DescriptorReservedRange(1, 536870912))
        };
        var features = LengthDelimitedField(8, LengthDelimitedField(50, VarintField(8, 4)));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(edition: 1001, syntax: "editions",
            requestMessage: container, additionalFileField: features), valid, "protobuf.visibility");
    }

    [Test]
    [Arguments(false, 1, false)]
    [Arguments(false, 2, true)]
    [Arguments(true, 1, false)]
    [Arguments(true, 2, true)]
    public async Task GrpcEdition2024FieldReferencesHonorExplicitVisibilityAcrossFiles(bool enumeration, int visibility, bool valid)
    {
        var declared = enumeration
            ? LengthDelimitedField(5, DescriptorEnumDeclaration("Foreign", DescriptorEnumValue("LIVE", 0), VarintField(6, (ulong)visibility)))
            : LengthDelimitedField(4, DescriptorMessage("Foreign", VarintField(11, (ulong)visibility)));
        var dependency = LengthDelimitedField(1, Concat(LengthDelimitedField(1, "types.proto"u8.ToArray()),
            LengthDelimitedField(2, "fixture"u8.ToArray()), declared,
            LengthDelimitedField(12, "editions"u8.ToArray()), VarintField(14, 1001)));
        var field = DescriptorField("item", 1, type: null, typeName: ".fixture.Foreign");
        var root = CreateDescriptorSet(edition: 1001, syntax: "editions", dependency: "types.proto",
            requestMessage: DescriptorMessage("Request", field));

        await AssertDescriptorOutcomeAsync(Concat(root, dependency), valid, "protobuf.visibility");
    }

    [Test]
    [Arguments(2, "message", true)]
    [Arguments(1, "repeated_message", true)]
    [Arguments(1, "scalar", false)]
    [Arguments(2, "map", false)]
    [Arguments(1, "map", false)]
    [Arguments(2, "file", true)]
    public async Task GrpcEdition2023MessageEncodingUsesResolvedNonMapMessageTypes(int encoding, string scenario, bool valid)
    {
        var features = VarintField(5, (ulong)encoding);
        var fieldOptions = LengthDelimitedField(8, LengthDelimitedField(21, features));
        var fileOptions = scenario == "file" ? LengthDelimitedField(8, LengthDelimitedField(50, features)) : null;
        var members = new List<byte[]>();
        if (scenario == "map")
        {
            var entry = DescriptorMessage("ValuesEntry", DescriptorField("key", 1, type: 9),
                DescriptorField("value", 2, type: 11, typeName: ".sample.Response"),
                LengthDelimitedField(7, VarintField(7, 1)));
            members.Add(LengthDelimitedField(3, entry));
            members.Add(DescriptorField("values", 1, 3, 11, typeName: ".sample.Request.ValuesEntry", extraFields: [fieldOptions]));
        }
        else
        {
            var message = scenario is "message" or "repeated_message";
            members.Add(DescriptorField("value", 1, scenario == "repeated_message" ? 3 : 1,
                type: message ? null : 5, typeName: message ? ".sample.Response" : null,
                extraFields: fileOptions is null ? [fieldOptions] : []));
        }

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(edition: 1000, syntax: "editions",
            requestMessage: DescriptorMessage("Request", members.ToArray()), additionalFileField: fileOptions),
            valid, "protobuf.message_encoding");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcSelectionUsesServiceScopeForResolvedRpcMessageTypes(bool absolute)
    {
        var type = absolute ? ".p.Owner.Child" : "Owner.Child";
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; package p; message Row {} message Owner { message Child {} } " +
                "service S { rpc Owner(Row) returns(Row); rpc Get(" + type + ") returns(" + type + "); }"),
            Reference());
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("p.Owner.Child");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("p.Owner.Child");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcSelectionChecksSingleRelativeTypesAgainstServiceMethods(bool absolute)
    {
        var type = absolute ? ".p.Request" : "Request";
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; package p; message Request {} message Response {} " +
                "service S { rpc Get(" + type + ") returns(.p.Response); " +
                "rpc Request(.p.Request) returns(.p.Response); }"), Reference());
        await Assert.That(result.Status).IsEqualTo(absolute
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (absolute)
        {
            await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("p.Request");
            await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("p.Response");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.type");
            await Assert.That(result.GrpcOperation).IsNull();
        }
    }

    [Test]
    public async Task GrpcSelectionIgnoresPrivateTransitiveTypeOwners()
    {
        var source = Encoding.UTF8.GetBytes("""
            syntax='proto3'; package p.q; import 'outer.proto'; import 'bridge.proto';
            message Row {} service S { rpc Get(Owner.Child) returns(Row); }
            """);
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain", source,
            Reference("p.q.S"), new Uri("https://example.test/root.proto"),
            (uri, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(uri switch
            {
                "https://example.test/outer.proto" => "syntax='proto3'; package p; message Owner { message Child {} }",
                "https://example.test/bridge.proto" => "syntax='proto3'; import 'hidden.proto';",
                "https://example.test/hidden.proto" => "syntax='proto3'; package p.q; message Owner {}",
                _ => throw new InvalidOperationException("Unexpected import: " + uri)
            })));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("p.Owner.Child");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("p.q.Row");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcSelectionReturnsTheNearestVisibleMessageType(bool absolute)
    {
        var type = absolute ? ".p.Owner.Child" : "Owner.Child";
        var source = Encoding.UTF8.GetBytes("syntax='proto3'; package p.q; import 'outer.proto'; " +
            "message Owner { message Child {} } message Response {} " +
            "service S { rpc Get(" + type + ") returns(Response); }");
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain", source,
            Reference("p.q.S"), new Uri("https://example.test/root.proto"),
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                "syntax='proto3'; package p; message Owner { message Child {} }")));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo(
            absolute ? "p.Owner.Child" : "p.q.Owner.Child");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("p.q.Response");
    }

    [Test]
    [Arguments("has space.proto")]
    [Arguments("has\\tcontrol.proto")]
    [Arguments("has\\ncontrol.proto")]
    [Arguments("bad%.proto")]
    [Arguments("bad%GG.proto")]
    public async Task GrpcRejectsMalformedImportUrisBeforeRetrieval(string import)
    {
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; import '" + import + "'; service S {}"),
            Reference("S"), new Uri("https://example.test/root.proto"), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("syntax='proto3';"));
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.uri");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task GrpcPreservesEncodedImportPathsForCallerAuthorization()
    {
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("""
                syntax='proto3'; import 'has%20space.proto';
                option java_package = 'test.example.service';
                service S {
                  // Deployed endpoint: https://service.example.test/invoke
                  rpc Get(Row) returns(Row);
                }
                """), Reference("S"), new Uri("https://example.test/root.proto"), (uri, _) =>
            {
                calls.Add(uri);
                if (uri != "https://example.test/has%20space.proto")
                {
                    throw new InvalidOperationException("Only a declared Protobuf import may be acquired.");
                }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("syntax='proto3'; message Row {}"));
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("Row");
        await Assert.That(calls.SequenceEqual(["https://example.test/has%20space.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcValidatesImportedDocumentUriSpellingsBeforeResolvingTheirDependencies()
    {
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("""
                syntax='proto3'; import 'child.proto'; message Row {} service S { rpc Get(Row) returns(Row); }
                """), Reference("S"), new Uri("https://example.test/root.proto"), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    "syntax='proto3'; import 'bad%.proto';"));
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.uri");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/child.proto"])).IsTrue();
    }

    private static ApiOperationReference Reference(string service = "p.S", string method = "Get") =>
        ApiOperationReference.Parse("/apigroups/g/apis/a#services/" + service + "/operations/" + method);

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task GrpcSelectsTheExactRootServiceMethodAndItsStreamingModes(bool clientStreaming, bool serverStreaming)
    {
        var source = "syntax='proto3'; package p; message Request {} message Response {} " +
            "service Other { rpc Get(Response) returns(Request); } " +
            "service S { rpc Other(Response) returns(Request); rpc Get(" +
            (clientStreaming ? "stream " : "") + "Request) returns(" +
            (serverStreaming ? "stream " : "") + "Response); }";
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain; charset=utf-8",
            Encoding.UTF8.GetBytes(source), Reference());
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        var selected = result.GrpcOperation ?? throw new InvalidOperationException("Expected a native RPC selection.");
        await Assert.That(selected.ServiceName).IsEqualTo("p.S");
        await Assert.That(selected.MethodName).IsEqualTo("Get");
        await Assert.That(selected.RequestType).IsEqualTo("p.Request");
        await Assert.That(selected.ResponseType).IsEqualTo("p.Response");
        await Assert.That(selected.ClientStreaming).IsEqualTo(clientStreaming);
        await Assert.That(selected.ServerStreaming).IsEqualTo(serverStreaming);
    }

    [Test]
    public async Task GrpcSelectsAnUnpackagedServiceAndNestedQualifiedMessageTypes()
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "TEXT/PLAIN",
            Encoding.UTF8.GetBytes("""
                syntax='proto3'; message Envelope { message Input {} message Output {} }
                service S { rpc Get(Envelope.Input) returns(.Envelope.Output) {} }
                """), Reference("S"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var selected = result.GrpcOperation ?? throw new InvalidOperationException("Expected a native RPC selection.");
        await Assert.That(selected.ServiceName).IsEqualTo("S");
        await Assert.That(selected.RequestType).IsEqualTo("Envelope.Input");
        await Assert.That(selected.ResponseType).IsEqualTo("Envelope.Output");
    }

    [Test]
    [Arguments("S", "Get")]
    [Arguments(".p.S", "Get")]
    [Arguments("p.s", "Get")]
    [Arguments("p.S", "get")]
    [Arguments("p.S", "Missing")]
    public async Task GrpcDoesNotFallBackFromAnInexactServiceOrMethod(string service, string method)
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; package p; message Row {} service S { rpc Get(Row) returns(Row); }"),
            Reference(service, method));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("selection.not_found");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("syntax='proto2'; service S {}", "protobuf.syntax")]
    [Arguments("service S {}", "protobuf.syntax")]
    [Arguments("syntax='proto3'; message Row {}", "grpc.service")]
    [Arguments("syntax='proto3'; service S { rpc Get(Missing) returns(Missing); }", "protobuf.type")]
    [Arguments("syntax='proto3'; service S { rpc Get(string) returns(string); }", "protobuf.type")]
    [Arguments("syntax='proto3'; enum E { ZERO=0; } service S { rpc Get(E) returns(E); }", "protobuf.type")]
    [Arguments("syntax='proto3'; message Row {} service S { rpc Get(Row) returns(Row); rpc Get(Row) returns(Row); }", "protobuf.duplicate")]
    [Arguments("syntax='proto3'; service S {} service S {}", "protobuf.duplicate")]
    public async Task GrpcValidatesTheWholeSourceBeforeReturningASelection(string source, string code)
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes(source), Reference("S"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("application/json")]
    [Arguments("application/octet-stream")]
    [Arguments("application/yaml")]
    public async Task GrpcRejectsUnsupportedRepresentationsWithoutCallingTheResolver(string contentType)
    {
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", contentType,
            Encoding.UTF8.GetBytes("syntax='proto3'; import 'types.proto'; service S {}"), Reference("S"),
            resolveReference: (_, _) => throw new InvalidOperationException("Representation rejection must precede retrieval."));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("contenttype.unsupported");
    }

    [Test]
    [Arguments("gRPC/proto2")]
    [Arguments("gRPC/editions")]
    public async Task GrpcDoesNotAdvertiseOrSelectUnsupportedProfiles(string format)
    {
        var result = ApiOperationDocumentResolver.Resolve(format, "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; service S {}"), Reference("S"));
        await Assert.That(ApiOperationDocumentResolver.Capabilities.Formats.Contains(format)).IsFalse();
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("format.unsupported");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("operations/Get")]
    [Arguments("/services/S/operations/Get")]
    [Arguments("interfaces/S/operations/Get")]
    public async Task GrpcDoesNotInterpretJsonPointersOrOtherLocatorForms(string selector)
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; service S {}"),
            ApiOperationReference.Parse("/apigroups/g/apis/a#" + selector));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("selector.unsupported");
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task GrpcResolvesImportedMessageTypesOnlyThroughAuthorizedDocumentUris(int dependencySyntax)
    {
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("""
                syntax='proto3'; package p; import 'types.proto';
                service S { rpc Get(.shared.Row) returns(shared.Row); }
                """), Reference(), new Uri("https://example.test/apis/root.proto"), (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    "syntax='proto" + dependencySyntax + "'; package shared; message Row {}"));
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls.SequenceEqual(["https://example.test/apis/types.proto"])).IsTrue();
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo("https://example.test/apis/root.proto");
        var selected = result.GrpcOperation ?? throw new InvalidOperationException("Expected a native RPC selection.");
        await Assert.That(selected.RequestType).IsEqualTo("shared.Row");
        await Assert.That(selected.ResponseType).IsEqualTo("shared.Row");
    }

    [Test]
    public async Task GrpcCannotSelectAServiceDeclaredOnlyInAnImportedDocument()
    {
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; import 'import.proto'; service Local {}"),
            Reference("Remote"), new Uri("https://example.test/root.proto"),
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                Encoding.UTF8.GetBytes("syntax='proto3'; message Row {} service Remote { rpc Get(Row) returns(Row); }")));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("selection.not_found");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcReportsUnavailableAndDeniedDependenciesWithoutSelection(bool denied)
    {
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; import 'types.proto'; service S {}"),
            Reference("S"), new Uri("https://example.test/root.proto"), (_, _) =>
            denied ? throw new UnauthorizedAccessException("No egress.") : ValueTask.FromResult<ReadOnlyMemory<byte>?>(null));
        await Assert.That(result.Status).IsEqualTo(denied ? ApiOperationResolutionStatus.Denied : ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(denied ? "dependency.denied" : "reference.unresolved");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
    }

    [Test]
    public async Task GrpcRelativeImportsWithoutABaseNeverInvokeAnAbsoluteUriResolver()
    {
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; import 'types.proto'; service S {}"), Reference("S"),
            resolveReference: (_, _) => throw new InvalidOperationException("No absolute base is available."));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.base_uri");
    }

    [Test]
    public async Task GrpcRejectsAnInvalidUnselectedImportedService()
    {
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("""
                syntax='proto3'; import 'types.proto'; message Row {}
                service S { rpc Get(Row) returns(Row); }
                """), Reference("S"), new Uri("https://example.test/root.proto"),
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                Encoding.UTF8.GetBytes("syntax='proto3'; service Other { rpc Call(Missing) returns(Missing); }")));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.type");
    }

    [Test]
    public async Task GrpcRejectsSourceAboveTheAdvertisedByteLimit()
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain",
            new byte[ApiOperationDocumentResolver.Capabilities.MaxDocumentBytes + 1], Reference("S"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.bytes");
    }

    [Test]
    public async Task GrpcAcceptsSourceAtTheAdvertisedByteLimit()
    {
        var source = "syntax='proto3'; message Row {} service S { rpc Get(Row) returns(Row); }"
            .PadRight(ApiOperationDocumentResolver.Capabilities.MaxDocumentBytes);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes(source), Reference("S"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("Row");
    }

    [Test]
    public async Task GrpcBoundsTheCombinedImportedDocumentBytes()
    {
        var calls = 0;
        var dependency = Encoding.UTF8.GetBytes("syntax='proto3';"
            .PadRight(ApiOperationDocumentResolver.Capabilities.MaxDocumentBytes));
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("""
                syntax='proto3'; import 'a.proto'; import 'b.proto'; import 'c.proto'; import 'd.proto'; service S {}
                """), Reference("S"), new Uri("https://example.test/root.proto"), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.total_bytes");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(4);
    }

    [Test]
    public async Task GrpcBoundsDistinctImportsBeforeInvokingTheNextResolver()
    {
        var calls = 0;
        var source = "syntax='proto3'; service S {} " +
            string.Concat(Enumerable.Range(0, ApiOperationDocumentResolver.Capabilities.MaxReferencedDocuments + 1)
                .Select(index => "import 'file" + index + ".proto'; "));
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes(source), Reference("S"), new Uri("https://example.test/root.proto"), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("syntax='proto3';"));
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.references");
        await Assert.That(calls).IsEqualTo(ApiOperationDocumentResolver.Capabilities.MaxReferencedDocuments);
    }

    [Test]
    public async Task GrpcBoundsParsedTokens()
    {
        var source = "syntax='proto3'; service S {} " + new string(';',
            ApiOperationDocumentResolver.Capabilities.MaxDocumentNodes + 1);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes(source), Reference("S"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.nodes");
    }

    [Test]
    public async Task GrpcRequiresPublicImportVisibilityForRequestAndResponseTypes()
    {
        foreach (var isPublic in new[] { false, true })
        {
            var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
                Encoding.UTF8.GetBytes("""
                    syntax='proto3'; import 'bridge.proto'; service S { rpc Get(p.Row) returns(p.Row); }
                    """), Reference("S"), new Uri("https://example.test/root.proto"), (uri, _) =>
                    ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(uri.EndsWith("bridge.proto", StringComparison.Ordinal)
                        ? "syntax='proto3'; import " + (isPublic ? "public " : "") + "'types.proto';"
                        : "syntax='proto3'; package p; message Row {}")));
            await Assert.That(result.Status).IsEqualTo(isPublic ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
            if (isPublic)
            {
                await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("p.Row");
                await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("p.Row");
            }
            else
            {
                await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.type");
                await Assert.That(result.GrpcOperation).IsNull();
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDetectsDirectAndTransitiveImportCyclesWithoutRefetchingTheRoot(bool transitive)
    {
        var calls = 0;
        var source = "syntax='proto3'; import '" + (transitive ? "child.proto" : "root.proto") +
            "'; message Row {} service S { rpc Get(Row) returns(Row); }";
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes(source), Reference("S"), new Uri("https://example.test/root.proto"), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    Encoding.UTF8.GetBytes("syntax='proto3'; import 'root.proto';"));
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.cycle");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(transitive ? 1 : 0);
    }

    [Test]
    public async Task GrpcSharesRepeatedImportsWithoutReportingAnAcyclicGraphAsACycle()
    {
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("""
                syntax='proto3'; import 'bridge.proto'; import 'types.proto';
                service S { rpc Get(p.Row) returns(p.Row); }
                """), Reference("S"), new Uri("https://example.test/root.proto"), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    uri.EndsWith("bridge.proto", StringComparison.Ordinal)
                        ? "syntax='proto3'; import 'types.proto';"
                        : "syntax='proto3'; package p; message Row {}"));
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("p.Row");
        await Assert.That(calls.SequenceEqual(["https://example.test/bridge.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcCallerCancellationPropagatesDuringDependencyRetrieval()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.That(async () => await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes("syntax='proto3'; import 'types.proto'; service S {}"),
            Reference("S"), new Uri("https://example.test/root.proto"), async (_, token) =>
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.Infinite, token);
                return null;
            }, cancellation.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcSourceEntryMustDeclareAServiceBeforeLoadingDependencies(bool virtualTree)
    {
        var calls = 0;
        var entry = "syntax='proto3'; import 'base.proto'; message Local {}"u8.ToArray();
        var origin = new Uri("https://registry.example/idl/entry.proto");
        ValueTask<ReadOnlyMemory<byte>?> ResolveImport(string _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; package p; service S {}"u8.ToArray());
        }

        var result = virtualTree
            ? await ApiOperationDocumentResolver.ResolveGrpcSourceTreeAsync("text/plain", entry, Reference(), "entry.proto", ResolveImport, origin)
            : await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain", entry, Reference(), origin, ResolveImport);

        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("grpc.service");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcVirtualDependencyDenialDoesNotExposeCallerDetails(bool descriptor)
    {
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Deny(string name, CancellationToken _)
        {
            calls.Add(name);
            throw new UnauthorizedAccessException("Internal policy detail.");
        }

        var result = descriptor
            ? await ApiOperationDocumentResolver.ResolveGrpcDescriptorTreeAsync(
                CreateDescriptorSet(dependency: "types.proto"), Reference("sample.Users", "GetUser"), Deny)
            : await ApiOperationDocumentResolver.ResolveGrpcSourceTreeAsync("text/plain",
                "syntax='proto3'; import 'types.proto'; service S {}"u8.ToArray(), Reference(), "entry.proto", Deny);

        await Assert.That(calls.SequenceEqual(["types.proto"])).IsTrue();
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Denied);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.denied");
        await Assert.That(result.Diagnostic.Detail).IsEqualTo("Caller policy denied a gRPC dependency.");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcSourceTreeUsesExactRootRelativeNamesEvenWithADocumentUri()
    {
        var requests = new List<string>();
        var origin = new Uri("https://registry.example/revisions/v2/service.proto");
        var result = await ApiOperationDocumentResolver.ResolveGrpcSourceTreeAsync("text/plain", """
            syntax='proto3'; package p;
            import 'inner/bridge.proto'; import 'shared/row%20name.proto';
            service S { rpc Get(Row) returns(Row); }
            """u8.ToArray(), Reference(), "app/service.proto", (name, _) =>
            {
                requests.Add(name);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(name switch
                {
                    "inner/bridge.proto" => "syntax='proto3'; import public 'shared/row%20name.proto';"u8.ToArray(),
                    "shared/row%20name.proto" => "syntax='proto3'; package p; message Row {}"u8.ToArray(),
                    _ => throw new InvalidOperationException("Unexpected source-tree import.")
                });
            }, origin);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(origin);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("p.Row");
        await Assert.That(requests.SequenceEqual(["inner/bridge.proto", "shared/row%20name.proto"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcSourceTreeRejectsCyclesWithoutAcquiringItsExplicitEntry(bool transitive)
    {
        var requests = new List<string>();
        var root = transitive ? "syntax='proto3'; import 'app/base.proto'; service S {}"u8.ToArray() :
            "syntax='proto3'; import 'app/service.proto'; service S {}"u8.ToArray();
        var result = await ApiOperationDocumentResolver.ResolveGrpcSourceTreeAsync("text/plain", root, Reference(),
            "app/service.proto", (name, _) =>
            {
                requests.Add(name);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; import 'app/service.proto';"u8.ToArray());
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.cycle");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(requests.SequenceEqual(transitive ? ["app/base.proto"] : Array.Empty<string>())).IsTrue();
    }

    [Test]
    [Arguments("../common.proto")]
    [Arguments("C:/models/common.proto")]
    public async Task GrpcSourceTreeRejectsNonVirtualImportBeforeAcquisition(string name)
    {
        var requests = 0;
        var source = Encoding.UTF8.GetBytes($"syntax='proto3'; import 'shared/valid.proto'; import '{name}'; service S {{}}");
        var result = await ApiOperationDocumentResolver.ResolveGrpcSourceTreeAsync("text/plain", source, Reference(),
            "app/service.proto", (_, _) =>
            {
                requests++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.import");
        await Assert.That(requests).IsEqualTo(0);
    }

    [Test]
    public async Task GrpcDescriptorSetSelectsTheExactServiceMethodAndTypes()
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            CreateDescriptorSet(), ApiOperationReference.Parse(
                "/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();

        var selected = result.GrpcOperation ?? throw new InvalidOperationException("Expected a native RPC selection.");
        await Assert.That(selected.ServiceName).IsEqualTo("sample.Users");
        await Assert.That(selected.MethodName).IsEqualTo("GetUser");
        await Assert.That(selected.RequestType).IsEqualTo("sample.Request");
        await Assert.That(selected.ResponseType).IsEqualTo("sample.Response");
        await Assert.That(selected.ClientStreaming).IsFalse();
        await Assert.That(selected.ServerStreaming).IsFalse();
    }

    [Test]
    [Arguments("Request", "Response")]
    [Arguments("sample.Request", "sample.Response")]
    [Arguments(".sample.Request", ".sample.Response")]
    public async Task GrpcDescriptorSetResolvesRelativeAndAbsoluteMethodTypes(string request, string response)
    {
        var document = CreateDescriptorSet(requestType: request, responseType: response);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("sample.Response");
    }

    [Test]
    [Arguments("Request", "Response")]
    [Arguments(".Request", ".Response")]
    public async Task GrpcDescriptorSetResolvesTypesWithoutAPackage(string request, string response)
    {
        var document = CreateDescriptorSet(package: "", requestType: request, responseType: response);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("Request");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("Response");
    }

    [Test]
    [Arguments("Request..Nested")]
    [Arguments(".")]
    [Arguments("3Bad")]
    [Arguments("..sample.Request")]
    public async Task GrpcDescriptorSetRejectsMalformedRelativeOrAbsoluteTypeNames(string request)
    {
        var document = CreateDescriptorSet(requestType: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.type_name");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("descriptor.type_name");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetMethodNamesDoNotShadowCompoundTypes(bool ownerFirst)
    {
        var owner = DescriptorMessage("Owner", LengthDelimitedField(3, DescriptorMessage("Child")));
        var otherMethod = DescriptorMethod("Owner", ".sample.Owner.Child", "Response");
        var document = CreateDescriptorSet(requestMessage: owner, requestType: "Owner.Child",
            responseType: "Response", additionalMethod: otherMethod, additionalMethodFirst: ownerFirst);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Owner.Child");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("sample.Response");
    }

    [Test]
    [Arguments("GetUser", false)]
    [Arguments(".sample.GetUser", true)]
    public async Task GrpcDescriptorSetMethodNamesShadowSingleRelativeTypes(string request, bool valid)
    {
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("GetUser"),
            requestType: request, responseType: "Response");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(validation.Status).IsEqualTo(valid
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.GetUser");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.type");
            await Assert.That(result.GrpcOperation).IsNull();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetSingleTypeLookupIncludesEveryServiceMethod(bool otherFirst)
    {
        var otherMethod = DescriptorMethod("Request", ".sample.Request", ".sample.Response");
        var document = CreateDescriptorSet(requestType: "Request", additionalMethod: otherMethod,
            additionalMethodFirst: otherFirst);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.type");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("message", "Owner.Child", false)]
    [Arguments("enum", "Owner.Child", false)]
    [Arguments("service", "Owner.Child", false)]
    [Arguments("package", "Owner.Child", false)]
    [Arguments("message", ".sample.Owner.Child", true)]
    [Arguments("enum", ".sample.Owner.Child", true)]
    [Arguments("service", ".sample.Owner.Child", true)]
    [Arguments("package", ".sample.Owner.Child", true)]
    public async Task GrpcDescriptorSetCompoundTypesRespectVisibleNearerOwners(
        string ownerKind, string request, bool valid)
    {
        var outer = DescriptorFile("outer.proto", "sample",
            LengthDelimitedField(4, DescriptorMessage("Owner", LengthDelimitedField(3, DescriptorMessage("Child")))));
        var extra = ownerKind switch
        {
            "message" => LengthDelimitedField(4, DescriptorMessage("Owner")),
            "enum" => LengthDelimitedField(5, Concat(
                LengthDelimitedField(1, "Owner"u8.ToArray()),
                LengthDelimitedField(2, Concat(
                    LengthDelimitedField(1, "ZERO"u8.ToArray()), VarintField(2, 0))))),
            "service" => LengthDelimitedField(6, LengthDelimitedField(1, "Owner"u8.ToArray())),
            "package" => LengthDelimitedField(3, "near.proto"u8.ToArray()),
            _ => throw new InvalidOperationException("Unexpected owner kind.")
        };
        var root = CreateDescriptorSet(dependency: "outer.proto", package: "sample.inner",
            requestType: request, responseType: "Response", additionalFileField: extra);
        var near = ownerKind == "package"
            ? LengthDelimitedField(1, DescriptorFile("near.proto", "sample.inner.Owner",
                LengthDelimitedField(4, DescriptorMessage("Other"))))
            : [];
        var document = Concat(root, LengthDelimitedField(1, outer), near);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.inner.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Owner.Child");
            await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("sample.inner.Response");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.type");
            await Assert.That(result.GrpcOperation).IsNull();
        }
    }

    [Test]
    public async Task GrpcDescriptorSetIgnoresUnimportedOwnersDuringRelativeLookup()
    {
        var outer = DescriptorFile("outer.proto", "sample",
            LengthDelimitedField(4, DescriptorMessage("Owner", LengthDelimitedField(3, DescriptorMessage("Child")))));
        var hidden = DescriptorFile("hidden.proto", "sample.inner",
            LengthDelimitedField(4, DescriptorMessage("Owner")));
        var document = Concat(
            CreateDescriptorSet(dependency: "outer.proto", package: "sample.inner",
                requestType: "Owner.Child", responseType: "Response"),
            LengthDelimitedField(1, outer), LengthDelimitedField(1, hidden));
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.inner.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Owner.Child");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("sample.inner.Response");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetReturnsTheNearestVisibleMessageType(bool absolute)
    {
        var outer = DescriptorFile("outer.proto", "sample",
            LengthDelimitedField(4, DescriptorMessage("Owner", LengthDelimitedField(3, DescriptorMessage("Child")))));
        var inner = DescriptorMessage("Owner", LengthDelimitedField(3, DescriptorMessage("Child")));
        var document = Concat(
            CreateDescriptorSet(dependency: "outer.proto", package: "sample.inner", additionalMessage: inner,
                requestType: absolute ? ".sample.Owner.Child" : "Owner.Child", responseType: "Response"),
            LengthDelimitedField(1, outer));
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.inner.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo(
            absolute ? "sample.Owner.Child" : "sample.inner.Owner.Child");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("sample.inner.Response");
    }

    [Test]
    [Arguments("message")]
    [Arguments("enum")]
    public async Task GrpcDescriptorSetRejectsServiceAndTypeNameCollisions(string kind)
    {
        var declaration = kind == "message"
            ? LengthDelimitedField(4, DescriptorMessage("Users"))
            : LengthDelimitedField(5, Concat(LengthDelimitedField(1, "Users"u8.ToArray()),
                LengthDelimitedField(2, Concat(LengthDelimitedField(1, "ZERO"u8.ToArray()), VarintField(2, 0)))));
        var document = CreateDescriptorSet(additionalFileField: declaration);
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate");
    }

    [Test]
    [Arguments("message")]
    [Arguments("enum")]
    [Arguments("service")]
    public async Task GrpcDescriptorSetRejectsPackageAndDeclarationNameCollisions(string kind)
    {
        var owner = kind switch
        {
            "message" => "Request",
            "enum" => "Role",
            "service" => "Users",
            _ => throw new InvalidOperationException("Unexpected declaration kind.")
        };
        var declaration = kind == "enum"
            ? LengthDelimitedField(5, Concat(LengthDelimitedField(1, "Role"u8.ToArray()),
                LengthDelimitedField(2, Concat(LengthDelimitedField(1, "ZERO"u8.ToArray()), VarintField(2, 0)))))
            : null;
        var other = DescriptorFile("other.proto", "sample." + owner,
            LengthDelimitedField(4, DescriptorMessage("Nested")));
        var document = Concat(CreateDescriptorSet(dependency: "other.proto", additionalFileField: declaration),
            LengthDelimitedField(1, other));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(10000, DocumentValidationStatus.Indeterminate)]
    [Arguments(20000, DocumentValidationStatus.Valid)]
    public async Task GrpcDescriptorSetRelativeTypeLookupRespectsTheWorkBudget(
        long maxWork, DocumentValidationStatus expected)
    {
        var package = string.Join(".", Enumerable.Repeat("p", 60));
        var types = DescriptorFile("types.proto", "",
            LengthDelimitedField(4, DescriptorMessage("Request")),
            LengthDelimitedField(4, DescriptorMessage("Response")));
        var document = Concat(
            CreateDescriptorSet(dependency: "types.proto", package: package, includeMethodTypes: false,
                requestType: "Request", responseType: "Response"),
            LengthDelimitedField(1, types));
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxWork = maxWork });

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/file/service/method/input_type");
        }
        else
        {
            await Assert.That(result.Diagnostics).IsEmpty();
        }
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsAnInvalidLaterMethodAfterTheRequestedMethod()
    {
        var requestedMethod = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("GetUser")),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(".sample.Request")),
            LengthDelimitedField(3, Encoding.UTF8.GetBytes(".sample.Response")));
        var invalidLaterMethod = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("Broken")),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(".sample.Missing")),
            LengthDelimitedField(3, Encoding.UTF8.GetBytes(".sample.Response")));
        var service = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("Users")),
            LengthDelimitedField(2, requestedMethod),
            LengthDelimitedField(2, invalidLaterMethod));
        var file = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("api.proto")),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes("sample")),
            LengthDelimitedField(4, LengthDelimitedField(1, Encoding.UTF8.GetBytes("Request"))),
            LengthDelimitedField(4, LengthDelimitedField(1, Encoding.UTF8.GetBytes("Response"))),
            LengthDelimitedField(6, service),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes("proto3")));
        var descriptorSet = LengthDelimitedField(1, file);

        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            descriptorSet, ApiOperationReference.Parse(
                "/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.type");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("proto2", 0, false)]
    [Arguments("proto2", 1, true)]
    [Arguments("proto2", 18999, true)]
    [Arguments("proto2", 19000, false)]
    [Arguments("proto2", 19999, false)]
    [Arguments("proto2", 20000, true)]
    [Arguments("proto2", 536870911, true)]
    [Arguments("proto2", 536870912, false)]
    [Arguments("proto3", 0, false)]
    [Arguments("proto3", 1, true)]
    [Arguments("proto3", 18999, true)]
    [Arguments("proto3", 19000, false)]
    [Arguments("proto3", 19999, false)]
    [Arguments("proto3", 20000, true)]
    [Arguments("proto3", 536870911, true)]
    [Arguments("proto3", 536870912, false)]
    [Arguments("", 1, true)]
    [Arguments("", 19000, false)]
    public async Task GrpcDescriptorSetChecksMessageFieldNumberBoundaries(string syntax, int number, bool valid)
    {
        var request = DescriptorMessage("Request", DescriptorField("value", number));
        var document = CreateDescriptorSet(requestMessage: request, syntax: syntax);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(valid
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.tag");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.tag");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
    }

    [Test]
    [Arguments("proto2", 5, 0, true)]
    [Arguments("proto2", 5, 1, false)]
    [Arguments("proto2", 5, 2, false)]
    [Arguments("proto2", 9, 0, true)]
    [Arguments("proto2", 9, 1, false)]
    [Arguments("proto2", 9, 2, false)]
    [Arguments("proto3", 5, 0, true)]
    [Arguments("proto3", 5, 1, false)]
    [Arguments("proto3", 5, 2, false)]
    [Arguments("proto3", 9, 0, true)]
    [Arguments("proto3", 9, 1, false)]
    [Arguments("proto3", 9, 2, false)]
    public async Task GrpcDescriptorSetChecksEncodedJsTypeOnNon64BitFields(
        string syntax, int fieldType, int jsType, bool valid)
    {
        var document = DescriptorSetWithJsType(syntax, fieldType, false, false, jsType);
        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.jstype");
    }

    [Test]
    [Arguments("proto2", 3)]
    [Arguments("proto2", 4)]
    [Arguments("proto2", 6)]
    [Arguments("proto2", 16)]
    [Arguments("proto2", 18)]
    [Arguments("proto3", 3)]
    [Arguments("proto3", 4)]
    [Arguments("proto3", 6)]
    [Arguments("proto3", 16)]
    [Arguments("proto3", 18)]
    public async Task GrpcDescriptorSetAcceptsEncodedJsTypesOn64BitIntegralFields(string syntax, int fieldType)
    {
        foreach (var jsType in new[] { 0, 1, 2 })
        {
            var document = DescriptorSetWithJsType(syntax, fieldType, false, false, jsType);
            await AssertDescriptorOutcomeAsync(document, true);
        }
    }

    [Test]
    [Arguments("proto2", false, 1, 0, true)]
    [Arguments("proto2", false, 0, 1, false)]
    [Arguments("proto2", true, 1, 0, true)]
    [Arguments("proto2", true, 0, 1, false)]
    [Arguments("proto3", false, 1, 0, true)]
    [Arguments("proto3", false, 0, 1, false)]
    [Arguments("proto3", true, 1, 0, true)]
    [Arguments("proto3", true, 0, 1, false)]
    public async Task GrpcDescriptorSetUsesLastEncodedJsType(
        string syntax, bool separateOptions, int first, int last, bool valid)
    {
        var document = DescriptorSetWithJsType(syntax, 5, separateOptions, false, first, last);
        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.jstype");
    }

    [Test]
    [Arguments("proto2")]
    [Arguments("proto3")]
    public async Task GrpcDescriptorSetChecksEncodedJsTypeInUnselectedMessages(string syntax)
    {
        var document = DescriptorSetWithJsType(syntax, 5, false, true, 1);
        await AssertDescriptorOutcomeAsync(document, false, "protobuf.jstype");
    }

    [Test]
    [Arguments("proto2")]
    [Arguments("proto3")]
    public async Task GrpcDescriptorSetChecksEncodedJsTypeInSuppliedDependencies(string syntax)
    {
        var document = Concat(CreateDescriptorSet(syntax: syntax, dependency: "types.proto"),
            LengthDelimitedField(1, DescriptorDependencyWithJsType(syntax)));
        await AssertDescriptorOutcomeAsync(document, false, "protobuf.jstype");
    }

    [Test]
    [Arguments("proto2")]
    [Arguments("proto3")]
    public async Task GrpcDescriptorSetChecksEncodedJsTypeInAcquiredDependencies(string syntax)
    {
        var dependency = LengthDelimitedField(1, DescriptorDependencyWithJsType(syntax));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
        }

        var document = CreateDescriptorSet(syntax: syntax, dependency: "types.proto");
        var origin = new Uri("https://example.test/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.jstype");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.jstype");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"]))
            .IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvalidEncodedJsTypeCannotProduceFormatValidatedMetadata(bool strictValidation)
    {
        var document = DescriptorSetWithJsType("proto3", 5, false, false, 1);
        var result = await new DocumentValidationPolicy().EvaluateAsync(new()
        {
            ValidateFormat = true,
            StrictValidation = strictValidation,
            Format = "gRPC/descriptor-set"
        }, document, []);

        await Assert.That(result.Accepted).IsFalse();
        await Assert.That(result.FormatValidated).IsNull();
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.jstype");
    }

    [Test]
    [Arguments(null, 2, 1, true)]
    [Arguments(2, null, 1, true)]
    [Arguments(2, 1, 1, false)]
    [Arguments(1, 2, 1, true)]
    [Arguments(2, null, 0, true)]
    public async Task GrpcEdition2023EnumOpennessUsesEnumOverrideBeforeFileDefault(
        int? fileType, int? enumType, int firstNumber, bool valid)
    {
        var first = DescriptorEnumValue("LIVE", firstNumber);
        var declaration = enumType is { } own
            ? DescriptorEnumDeclaration("State", first, LengthDelimitedField(3, LengthDelimitedField(7, VarintField(2, (ulong)own))))
            : DescriptorEnumDeclaration("State", first);
        var request = DescriptorMessage("Request", LengthDelimitedField(4, declaration));
        var options = fileType is { } inherited
            ? LengthDelimitedField(8, LengthDelimitedField(50, VarintField(2, (ulong)inherited))) : null;
        var descriptor = CreateDescriptorSet(edition: 1000, syntax: "editions", requestMessage: request,
            additionalFileField: options);

        await AssertDescriptorOutcomeAsync(descriptor, valid, "protobuf.enum");
    }

    [Test]
    [Arguments(1, true)]
    [Arguments(2, false)]
    public async Task GrpcEdition2023ImplicitPresenceUsesResolvedEditionEnumOpenness(int enumType, bool valid)
    {
        var closedOrOpen = DescriptorEnumDeclaration("State", DescriptorEnumValue("LIVE", 0),
            LengthDelimitedField(3, LengthDelimitedField(7, VarintField(2, (ulong)enumType))));
        var field = DescriptorField("state", 1, type: 14, typeName: ".sample.Request.State",
            extraFields: [LengthDelimitedField(8, LengthDelimitedField(21, VarintField(1, 2)))]);
        var descriptor = CreateDescriptorSet(edition: 1000, syntax: "editions",
            requestMessage: DescriptorMessage("Request", field, LengthDelimitedField(4, closedOrOpen)));

        await AssertDescriptorOutcomeAsync(descriptor, valid, "protobuf.field_presence");
    }

    [Test]
    [Arguments(1, true)]
    [Arguments(2, false)]
    public async Task GrpcEdition2023FieldPresenceChecksTheResolvedEnum(int presence, bool valid)
    {
        var closedEnum = LengthDelimitedField(5, DescriptorEnumDeclaration("State", DescriptorEnumValue("LIVE", 1)));
        var dependency = LengthDelimitedField(1, Concat(LengthDelimitedField(1, "legacy.proto"u8.ToArray()),
            LengthDelimitedField(2, "fixture"u8.ToArray()), closedEnum));
        var options = LengthDelimitedField(8, LengthDelimitedField(21, VarintField(1, (ulong)presence)));
        var field = DescriptorField("state", 1, type: null, typeName: ".fixture.State", extraFields: [options]);
        var request = DescriptorMessage("Request", field);
        var root = CreateDescriptorSet(edition: 1000, syntax: "editions", dependency: "legacy.proto", requestMessage: request);

        await AssertDescriptorOutcomeAsync(Concat(root, dependency), valid, "protobuf.field_presence");
    }

    [Test]
    [Arguments(1, "scalar", null, false)]
    [Arguments(2, "scalar", null, false)]
    [Arguments(3, "default", null, false)]
    [Arguments(2, "default", "protobuf.field_presence", false)]
    [Arguments(2, "message", "protobuf.field_presence", false)]
    [Arguments(1, "repeated", "protobuf.field_presence", false)]
    [Arguments(1, "oneof", "protobuf.field_presence", false)]
    [Arguments(42, "scalar", "descriptor.features", true)]
    [Arguments(1, "mixed_feature", "descriptor.features", true)]
    public async Task GrpcEdition2023ChecksExplicitFieldPresence(
        int presence, string scenario, string? code, bool unsupported)
    {
        var feature = VarintField(1, (ulong)presence);
        if (scenario == "mixed_feature") { feature = Concat(feature, VarintField(80, 1)); }
        var options = LengthDelimitedField(8, LengthDelimitedField(21, feature));
        var field = DescriptorField("count", 1, label: scenario == "repeated" ? 3 : 1,
            type: scenario == "message" ? 11 : 5,
            typeName: scenario == "message" ? ".sample.Response" : null,
            defaultValue: scenario == "default" ? "5" : null,
            extraFields: scenario == "oneof" ? [options, VarintField(9, 0)] : [options]);
        var request = scenario == "oneof"
            ? DescriptorMessage("Request", field, LengthDelimitedField(8, LengthDelimitedField(1, "choice"u8.ToArray())))
            : DescriptorMessage("Request", field);
        var descriptor = CreateDescriptorSet(edition: 1000, syntax: "editions", requestMessage: request);

        if (unsupported) { await AssertDescriptorUnsupportedAsync(descriptor, code!); }
        else { await AssertDescriptorOutcomeAsync(descriptor, code is null, code ?? "protobuf.field_presence"); }
    }

    [Test]
    [Arguments("default", null)]
    [Arguments("explicit_feature", "descriptor.features")]
    [Arguments("nonzero_enum", "protobuf.enum")]
    [Arguments("packed_false", "protobuf.packed")]
    public async Task GrpcEdition2023UsesPublisherDefaultsWithoutApplyingProto3FieldPresence(
        string scenario, string? code)
    {
        var field = scenario == "packed_false"
            ? DescriptorField("count", 1, label: 3, extraFields: [LengthDelimitedField(8, VarintField(2, 0))])
            : DescriptorField("count", 1, defaultValue: "5");
        var request = DescriptorMessage("Request", field);
        var extra = scenario switch
        {
            "explicit_feature" => LengthDelimitedField(8, LengthDelimitedField(50, VarintField(80, 1))),
            "nonzero_enum" => LengthDelimitedField(5, DescriptorEnumDeclaration("State", DescriptorEnumValue("LIVE", 1))),
            _ => null
        };
        var descriptor = CreateDescriptorSet(edition: 1000, syntax: "editions", requestMessage: request,
            additionalFileField: extra);

        if (scenario == "explicit_feature")
        {
            await AssertDescriptorUnsupportedAsync(descriptor, code!);
        }
        else
        {
            await AssertDescriptorOutcomeAsync(descriptor, code is null, code ?? "descriptor.edition");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcEdition2023NestedMessagesInheritJsonFormatUnlessOverridden(bool strict)
    {
        var first = DescriptorField("sample_name", 1);
        var second = DescriptorField("sampleName", 2);
        var nested = strict
            ? DescriptorMessage("Nested", first, second, LengthDelimitedField(7, LengthDelimitedField(12, VarintField(6, 1))))
            : DescriptorMessage("Nested", first, second);
        var request = DescriptorMessage("Request", LengthDelimitedField(3, nested),
            LengthDelimitedField(7, LengthDelimitedField(12, VarintField(6, 2))));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(edition: 1000, syntax: "editions",
            requestMessage: request), !strict, "protobuf.json_name");
    }

    [Test]
    [Arguments(2, null, false, true)]
    [Arguments(2, 1, false, false)]
    [Arguments(1, 2, false, true)]
    [Arguments(2, null, true, false)]
    public async Task GrpcEdition2023JsonFormatControlsDerivedNameConflicts(
        int fileFormat, int? messageFormat, bool customConflict, bool valid)
    {
        var first = customConflict ? DescriptorField("first", 1,
            extraFields: [LengthDelimitedField(10, "shared"u8.ToArray())]) : DescriptorField("sample_name", 1);
        var second = customConflict ? DescriptorField("second", 2,
            extraFields: [LengthDelimitedField(10, "shared"u8.ToArray())]) : DescriptorField("sampleName", 2);
        var request = messageFormat is { } own
            ? DescriptorMessage("Request", first, second, LengthDelimitedField(7, LengthDelimitedField(12, VarintField(6, (ulong)own))))
            : DescriptorMessage("Request", first, second);
        var fileOptions = LengthDelimitedField(8, LengthDelimitedField(50, VarintField(6, (ulong)fileFormat)));
        var descriptor = CreateDescriptorSet(edition: 1000, syntax: "editions", requestMessage: request,
            additionalFileField: fileOptions);

        await AssertDescriptorOutcomeAsync(descriptor, valid, "protobuf.json_name");
    }

    [Test]
    [Arguments(2, "string", true)]
    [Arguments(3, "string", true)]
    [Arguments(3, "bytes", false)]
    [Arguments(2, "integer", false)]
    [Arguments(2, "file", true)]
    [Arguments(3, "string_key", true)]
    [Arguments(2, "string_value", true)]
    [Arguments(3, "integer_map", false)]
    public async Task GrpcEdition2023Utf8FeatureAppliesOnlyToFieldsWithStringValues(
        int mode, string scenario, bool valid)
    {
        var feature = VarintField(4, (ulong)mode);
        var fileOptions = scenario == "file" ? LengthDelimitedField(8, LengthDelimitedField(50, feature)) : null;
        var fieldOptions = LengthDelimitedField(8, LengthDelimitedField(21, feature));
        byte[] request;
        if (scenario is "string_key" or "string_value" or "integer_map")
        {
            var entry = DescriptorMessage("ValuesEntry", DescriptorField("key", 1, type: scenario == "string_key" ? 9 : 5),
                DescriptorField("value", 2, type: scenario == "string_value" ? 9 : 5),
                LengthDelimitedField(7, VarintField(7, 1)));
            request = DescriptorMessage("Request", LengthDelimitedField(3, entry),
                DescriptorField("values", 1, 3, 11, typeName: ".sample.Request.ValuesEntry", extraFields: [fieldOptions]));
        }
        else
        {
            var type = scenario switch { "string" => 9, "bytes" => 12, _ => 5 };
            request = DescriptorMessage("Request", DescriptorField("value", 1, type: type,
                extraFields: fileOptions is null ? [fieldOptions] : []));
        }

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(edition: 1000, syntax: "editions",
            requestMessage: request, additionalFileField: fileOptions), valid, "protobuf.utf8_validation");
    }

    [Test]
    [Arguments(2, 1, 5, false, false)]
    [Arguments(1, 3, 5, false, true)]
    [Arguments(1, 3, 9, false, false)]
    [Arguments(2, 3, 9, false, true)]
    [Arguments(2, 3, 11, false, true)]
    [Arguments(1, 3, 11, false, false)]
    [Arguments(1, 3, 9, true, true)]
    public async Task GrpcEdition2023RepeatedEncodingValidatesAuthoredOverrides(
        int encoding, int label, int type, bool fileDefault, bool valid)
    {
        var features = VarintField(3, (ulong)encoding);
        var field = DescriptorField("values", 1, label, type, typeName: type == 11 ? ".sample.Response" : null,
            extraFields: fileDefault ? [] : [LengthDelimitedField(8, LengthDelimitedField(21, features))]);
        var descriptor = CreateDescriptorSet(edition: 1000, syntax: "editions",
            requestMessage: DescriptorMessage("Request", field),
            additionalFileField: fileDefault ? LengthDelimitedField(8, LengthDelimitedField(50, features)) : null);

        await AssertDescriptorOutcomeAsync(descriptor, valid, "protobuf.repeated_field_encoding");
    }

    [Test]
    [Arguments(2, "scalar", null)]
    [Arguments(2, "inherited_default", "protobuf.field_presence")]
    [Arguments(2, "overridden_default", null)]
    [Arguments(2, "inherited_message", null)]
    [Arguments(2, "repeated", null)]
    [Arguments(3, "scalar", "protobuf.field_presence")]
    public async Task GrpcEdition2023InheritsFileFieldPresenceOnlyWhereApplicable(
        int presence, string scenario, string? code)
    {
        var features = LengthDelimitedField(8, LengthDelimitedField(50, VarintField(1, (ulong)presence)));
        var field = DescriptorField("count", 1, label: scenario == "repeated" ? 3 : 1,
            type: scenario == "inherited_message" ? null : 5,
            typeName: scenario == "inherited_message" ? ".sample.Response" : null,
            defaultValue: scenario.EndsWith("_default", StringComparison.Ordinal) ? "5" : null,
            extraFields: scenario == "overridden_default" ? [LengthDelimitedField(8, LengthDelimitedField(21, VarintField(1, 1)))] : []);
        var descriptor = CreateDescriptorSet(edition: 1000, syntax: "editions",
            requestMessage: DescriptorMessage("Request", field), additionalFileField: features);

        await AssertDescriptorOutcomeAsync(descriptor, code is null, code ?? "protobuf.field_presence");
    }

    [Test]
    [Arguments(false, "matches", null)]
    [Arguments(true, "matches", null)]
    [Arguments(false, "wrong_value", "protobuf.option")]
    [Arguments(true, "wrong_value", "protobuf.option")]
    [Arguments(false, "conflict", "descriptor.debug_redact_option")]
    [Arguments(true, "conflict", "descriptor.debug_redact_option")]
    [Arguments(true, "duplicate_direct", "protobuf.option")]
    [Arguments(false, "extension", null)]
    public async Task GrpcDescriptorSetValidatesDebugRedactOnFieldsAndEnumValues(bool enumValue, string scenario, string? code)
    {
        var direct = DescriptorUninterpretedOption("debug_redact", scenario == "extension",
            scenario is "wrong_value" or "extension" ? "yes" : "true");
        var options = scenario switch
        {
            "matches" or "conflict" => Concat(VarintField(enumValue ? 3 : 16, scenario == "matches" ? 1UL : 0UL), direct),
            "duplicate_direct" => Concat(direct, direct),
            _ => direct
        };
        var member = enumValue
            ? LengthDelimitedField(4, DescriptorEnumDeclaration("Mode",
                DescriptorEnumValue("LIVE", 0, LengthDelimitedField(3, options))))
            : DescriptorField("value", 1, extraFields: [LengthDelimitedField(8, options)]);
        var descriptor = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", member));

        if (code?.StartsWith("descriptor.", StringComparison.Ordinal) == true)
        {
            await AssertDescriptorUnsupportedAsync(descriptor, code);
        }
        else
        {
            await AssertDescriptorOutcomeAsync(descriptor, code is null, code ?? "protobuf.option");
        }
    }

    [Test]
    [Arguments(8, false)]
    [Arguments(7, true)]
    public async Task GrpcDescriptorUninterpretedAggregateValidatesUtf8ButByteValuesRemainOpaque(int field, bool valid)
    {
        var option = DescriptorUninterpretedOption("sample.custom", true, null, LengthDelimitedField(field, [0xff]));
        var descriptor = CreateDescriptorSet(additionalSelectedMethodField: LengthDelimitedField(4, option));
        await AssertDescriptorOutcomeAsync(descriptor, valid, "descriptor.utf8");
    }

    [Test]
    [Arguments(0, null, null, false)]
    [Arguments(1, "NO_SIDE_EFFECTS", null, false)]
    [Arguments(null, "IDEMPOTENT", null, true)]
    [Arguments(9, null, "descriptor.idempotency_level", false)]
    [Arguments(null, "UNKNOWN", "protobuf.option", true)]
    [Arguments(1, "IDEMPOTENT", "descriptor.idempotency_level_option", true)]
    public async Task GrpcDescriptorSetValidatesMethodIdempotencyOptions(int? encoded, string? direct,
        string? code, bool unselected)
    {
        var options = new List<byte[]>();
        if (encoded is { } level) { options.Add(VarintField(34, (ulong)level)); }
        if (direct is not null) { options.Add(DescriptorUninterpretedOption("idempotency_level", false, direct)); }
        var field = LengthDelimitedField(4, Concat(options.ToArray()));
        var descriptor = unselected
            ? CreateDescriptorSet(additionalMethod: Concat(DescriptorMethod("Other", ".sample.Request", ".sample.Response"), field))
            : CreateDescriptorSet(additionalSelectedMethodField: field);

        if (code?.StartsWith("descriptor.", StringComparison.Ordinal) == true)
        {
            await AssertDescriptorUnsupportedAsync(descriptor, code);
        }
        else
        {
            await AssertDescriptorOutcomeAsync(descriptor, code is null, code ?? "protobuf.option");
        }
    }

    [Test]
    [Arguments(3, "COLOR_NAME_FIRST_VALUE", "FIRST_VALUE", 1, false, false)]
    [Arguments(3, "COLOR_NAME_FIRST_VALUE", "FIRSTVALUE", 1, false, true)]
    [Arguments(3, "COLOR_NAME_FIRST_VALUE", "FIRST_VALUE", 0, false, true)]
    [Arguments(3, "COLOR_NAME_FIRST_VALUE", "FIRST_VALUE", 1, true, false)]
    [Arguments(2, "COLOR_NAME_FIRST_VALUE", "FIRST_VALUE", 1, false, false)]
    [Arguments(2, "COLOR_NAME_FIRST_VALUE", "FIRST_VALUE", 1, true, true)]
    [Arguments(3, "COLOR_NAME", "COLORNAME", 1, false, true)]
    public async Task GrpcEnumValueNamesHonorPublisherNormalizationInSourceAndDescriptors(
        int syntax, string first, string second, int secondNumber, bool legacy, bool valid)
    {
        var options = (legacy ? "option deprecated_legacy_json_field_conflicts=true;" : "") +
            (secondNumber == 0 ? "option allow_alias=true;" : "");
        var source = Encoding.UTF8.GetBytes(
            $"syntax='proto{syntax}'; enum Color_Name {{ {options} {first}=0; {second}={secondNumber}; }}");
        var sourceResult = await new BuiltInDocumentValidator().ValidateAsync($"Protobuf/{syntax}", source);
        await Assert.That(sourceResult.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (!valid) { await Assert.That(sourceResult.Diagnostics.Single().Code).IsEqualTo("protobuf.enum_name"); }

        var members = new List<byte[]> { DescriptorEnumValue(first, 0), DescriptorEnumValue(second, secondNumber) };
        if (legacy) { members.Add(LengthDelimitedField(3, VarintField(6, 1))); }
        if (secondNumber == 0) { members.Add(LengthDelimitedField(3, VarintField(2, 1))); }
        var request = DescriptorMessage("Request",
            LengthDelimitedField(4, DescriptorEnumDeclaration("Color_Name", members.ToArray())));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: $"proto{syntax}", requestMessage: request),
            valid, "protobuf.enum_name");
    }

    [Test]
    [Arguments("proto3", "valid", true)]
    [Arguments("proto3", "", true)]
    [Arguments("proto3", "bad\0name", false)]
    [Arguments("proto2", "bad\0name", false)]
    public async Task GrpcDescriptorSetRejectsNulInFieldJsonNames(string syntax, string jsonName, bool valid)
    {
        var field = DescriptorField("value", 1,
            extraFields: [LengthDelimitedField(10, Encoding.UTF8.GetBytes(jsonName))]);
        var document = CreateDescriptorSet(syntax: syntax, requestMessage: DescriptorMessage("Request", field));

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.json_name");
    }

    [Test]
    [Arguments("proto3", "sample_name", null, "sampleName", null, null, false)]
    [Arguments("proto3", "sample_name", "renamed", "sampleName", null, null, false)]
    [Arguments("proto3", "sample_name", null, "other", "sampleName", null, false)]
    [Arguments("proto3", "first", "Key", "second", "key", null, true)]
    [Arguments("proto2", "sample_name", null, "sampleName", "sampleName", null, true)]
    [Arguments("proto2", "first", "key", "second", "key", null, false)]
    [Arguments("proto3", "first", "[package.extension]", "second", null, null, false)]
    [Arguments("proto3", "sample_name", null, "sampleName", null, "encoded", true)]
    [Arguments("proto3", "sample_name", null, "sampleName", null, "direct", true)]
    public async Task GrpcDescriptorSetAppliesDefaultAndCustomJsonNameRules(string syntax,
        string firstName, string? firstJsonName, string secondName, string? secondJsonName, string? legacy, bool valid)
    {
        var first = DescriptorField(firstName, 1, extraFields:
            firstJsonName is null ? [] : [LengthDelimitedField(10, Encoding.UTF8.GetBytes(firstJsonName))]);
        var second = DescriptorField(secondName, 2, extraFields:
            secondJsonName is null ? [] : [LengthDelimitedField(10, Encoding.UTF8.GetBytes(secondJsonName))]);
        var request = legacy switch
        {
            "encoded" => DescriptorMessage("Request", first, second, LengthDelimitedField(7, VarintField(11, 1))),
            "direct" => DescriptorMessage("Request", first, second, LengthDelimitedField(7,
                DescriptorUninterpretedOption("deprecated_legacy_json_field_conflicts", false, "true"))),
            _ => DescriptorMessage("Request", first, second)
        };

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: syntax, requestMessage: request),
            valid, "protobuf.json_name");
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsInvalidUtf8InFieldJsonNames()
    {
        var field = DescriptorField("value", 1, extraFields: [LengthDelimitedField(10, [0xff])]);
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));

        await AssertDescriptorOutcomeAsync(document, false, "descriptor.utf8");
    }

    [Test]
    [Arguments("same", 1, "same", 2)]
    [Arguments("first", 1, "second", 1)]
    public async Task GrpcDescriptorSetRejectsDuplicateMessageFields(
        string firstName, int firstNumber, string secondName, int secondNumber)
    {
        var request = DescriptorMessage("Request",
            DescriptorField(firstName, firstNumber), DescriptorField(secondName, secondNumber));
        var document = CreateDescriptorSet(requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.duplicate");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.duplicate");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("proto2", "_1a", "1aEntry")]
    [Arguments("proto3", "_1a", "1aEntry")]
    [Arguments("proto2", "_1_a", "1AEntry")]
    [Arguments("proto3", "_1_a", "1AEntry")]
    [Arguments("proto2", "_1", "1Entry")]
    [Arguments("proto3", "_1", "1Entry")]
    [Arguments("proto2", "__1__a", "1AEntry")]
    [Arguments("proto3", "__1__a", "1AEntry")]
    public async Task GrpcDescriptorSetAcceptsCompilerGeneratedDigitLeadingMapEntries(
        string syntax, string fieldName, string entryName)
    {
        var entry = DescriptorMessage(entryName,
            DescriptorField("key", 1, type: 9),
            DescriptorField("value", 2, type: 5),
            LengthDelimitedField(7, VarintField(7, 1)));
        var request = DescriptorMessage("Request",
            DescriptorField(fieldName, 1, label: 3, type: 11,
                typeName: ".sample.Request." + entryName),
            LengthDelimitedField(3, entry));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: syntax, requestMessage: request),
            true, "protobuf.map");
    }

    [Test]
    [Arguments("relative")]
    [Arguments("inferred_type")]
    [Arguments("implicit_entry_labels")]
    public async Task GrpcDescriptorSetAcceptsSupportedDigitLeadingMapRepresentations(string scenario)
    {
        var entry = DescriptorMessage("1aEntry",
            DescriptorField("key", 1, label: scenario == "implicit_entry_labels" ? null : 1, type: 9),
            DescriptorField("value", 2, label: scenario == "implicit_entry_labels" ? null : 1, type: 5),
            LengthDelimitedField(7, VarintField(7, 1)));
        var request = DescriptorMessage("Request",
            DescriptorField("_1a", 1, label: 3, type: scenario == "inferred_type" ? null : 11,
                typeName: scenario == "relative" ? "1aEntry" : ".sample.Request.1aEntry"),
            LengthDelimitedField(3, entry));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: request), true, "protobuf.map");
    }

    [Test]
    [Arguments("missing_option", "descriptor.identifier")]
    [Arguments("false_option", "descriptor.identifier")]
    [Arguments("false_last", "descriptor.identifier")]
    [Arguments("wrong_option_wire", "descriptor.identifier")]
    [Arguments("invalid_name", "descriptor.identifier")]
    [Arguments("missing_key", "protobuf.map")]
    [Arguments("missing_value", "protobuf.map")]
    [Arguments("extra_field", "protobuf.map")]
    [Arguments("key_name", "protobuf.map")]
    [Arguments("key_number", "protobuf.map")]
    [Arguments("key_repeated", "protobuf.map")]
    [Arguments("key_required", "protobuf.map")]
    [Arguments("key_bytes", "protobuf.map")]
    [Arguments("key_double", "protobuf.map")]
    [Arguments("key_type_omitted", "protobuf.map")]
    [Arguments("value_name", "protobuf.map")]
    [Arguments("value_number", "protobuf.map")]
    [Arguments("value_repeated", "protobuf.map")]
    [Arguments("value_required", "protobuf.map")]
    [Arguments("nested_message", "protobuf.map")]
    [Arguments("nested_enum", "protobuf.map")]
    [Arguments("extension_range", "protobuf.map")]
    [Arguments("top_level", "protobuf.map")]
    [Arguments("unreferenced", "protobuf.map")]
    [Arguments("wrong_field_name", "protobuf.map")]
    [Arguments("optional_field", "protobuf.map")]
    [Arguments("multiple_fields", "protobuf.map")]
    public async Task GrpcDescriptorSetRejectsInvalidDigitLeadingMapEntries(string scenario, string diagnosticCode)
    {
        var entryName = scenario == "invalid_name" ? "1_aEntry" : "1aEntry";
        var key = DescriptorField(scenario == "key_name" ? "other" : "key",
            scenario == "key_number" ? 3 : 1,
            label: scenario == "key_repeated" ? 3 : scenario == "key_required" ? 2 : 1,
            type: scenario == "key_bytes" ? 12 : scenario == "key_double" ? 1 :
                scenario == "key_type_omitted" ? null : 9);
        var value = DescriptorField(scenario == "value_name" ? "other" : "value",
            scenario == "value_number" ? 3 : 2,
            label: scenario == "value_repeated" ? 3 : scenario == "value_required" ? 2 : 1);
        var members = new List<byte[]>();
        if (scenario != "missing_key") { members.Add(key); }
        if (scenario != "missing_value") { members.Add(value); }
        if (scenario != "missing_option")
        {
            members.Add(LengthDelimitedField(7, scenario == "wrong_option_wire"
                ? LengthDelimitedField(7, "true"u8.ToArray())
                : VarintField(7, scenario == "false_option" ? 0UL : 1UL)));
        }
        if (scenario == "false_last") { members.Add(LengthDelimitedField(7, VarintField(7, 0))); }
        if (scenario == "extra_field") { members.Add(DescriptorField("extra", 3)); }
        if (scenario == "nested_message") { members.Add(LengthDelimitedField(3, DescriptorMessage("Child"))); }
        if (scenario == "nested_enum") { members.Add(LengthDelimitedField(4, DescriptorEnum("State", "ZERO"))); }
        if (scenario == "extension_range") { members.Add(DescriptorExtensionRange(100, 200)); }
        var entry = DescriptorMessage(entryName, members.ToArray());
        var requestMembers = new List<byte[]> { LengthDelimitedField(3, entry) };
        if (scenario != "unreferenced")
        {
            requestMembers.Add(DescriptorField(scenario == "wrong_field_name" ? "_2a" : "_1a", 1,
                label: scenario == "optional_field" ? 1 : 3, type: 11,
                typeName: ".sample.Request." + entryName));
        }
        if (scenario == "multiple_fields")
        {
            requestMembers.Add(DescriptorField("__1a", 2, label: 3, type: 11,
                typeName: ".sample.Request." + entryName));
        }
        var document = scenario == "top_level"
            ? CreateDescriptorSet(additionalMessage: entry)
            : CreateDescriptorSet(syntax: scenario == "multiple_fields" ? "proto2" : "proto3",
                requestMessage: DescriptorMessage("Request", requestMembers.ToArray()));

        await AssertDescriptorOutcomeAsync(document, false, diagnosticCode);
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsDigitMapReferencesFromAnotherMessage()
    {
        var foreignOwner = DescriptorDigitLeadingMapOwner("Other", "sample", 9);
        var request = DescriptorMessage("Request",
            DescriptorField("_1a", 1, label: 3, type: 11, typeName: ".sample.Other.1aEntry"));

        await AssertDescriptorOutcomeAsync(
            CreateDescriptorSet(requestMessage: request, additionalMessage: foreignOwner), false, "protobuf.map");
    }

    [Test]
    [Arguments("false_then_true", true)]
    [Arguments("true_then_unrelated", true)]
    [Arguments("true_then_unknown_wire", true)]
    [Arguments("true_then_false", false)]
    public async Task GrpcDescriptorSetMergesEncodedMapEntryOptions(string scenario, bool valid)
    {
        var first = scenario == "false_then_true" ? VarintField(7, 0) : VarintField(7, 1);
        var second = scenario switch
        {
            "true_then_unrelated" => VarintField(500, 1),
            "true_then_unknown_wire" => LengthDelimitedField(7, [1]),
            _ => VarintField(7, scenario == "true_then_false" ? 0UL : 1UL)
        };
        var entry = DescriptorMessage("1aEntry",
            DescriptorField("key", 1, type: 9),
            DescriptorField("value", 2),
            LengthDelimitedField(7, first),
            LengthDelimitedField(7, second));
        var request = DescriptorMessage("Request",
            DescriptorField("_1a", 1, label: 3, type: 11, typeName: ".sample.Request.1aEntry"),
            LengthDelimitedField(3, entry));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: request), valid, "descriptor.identifier");
    }

    [Test]
    [Arguments("unselected", true)]
    [Arguments("unselected", false)]
    [Arguments("supplied", true)]
    [Arguments("supplied", false)]
    public async Task GrpcDescriptorSetChecksDigitLeadingMapEntriesAcrossSuppliedFiles(string location, bool valid)
    {
        var package = location == "unselected" ? "sample" : "other";
        var owner = DescriptorDigitLeadingMapOwner("Unused", package, valid ? 9 : 12);
        var document = location == "unselected"
            ? CreateDescriptorSet(additionalMessage: owner)
            : Concat(CreateDescriptorSet(), LengthDelimitedField(1,
                DescriptorFile("other.proto", package, LengthDelimitedField(4, owner))));

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.map");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GrpcDescriptorSetChecksDigitLeadingMapEntriesInAuthorizedDependencies(bool valid)
    {
        var owner = DescriptorDigitLeadingMapOwner("Unused", "external", valid ? 9 : 12);
        var dependency = DescriptorFile("types.proto", "external", LengthDelimitedField(4, owner));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.map");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.map");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetLeavesEditionDigitMapSemanticsUnchecked()
    {
        var request = DescriptorDigitLeadingMapOwner("Request", "sample", 12);
        var document = CreateDescriptorSet(edition: 123456, syntax: "editions", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetDigitMapNameChecksRespectTheInclusiveWorkBudget()
    {
        var entry = DescriptorMessage("1aEntry",
            DescriptorField("key", 1, type: 9),
            DescriptorField("value", 2),
            LengthDelimitedField(7, VarintField(7, 1)));
        var request = DescriptorMessage("Request",
            DescriptorField(new string('_', 128) + "2a", 1, label: 3, type: 11,
                typeName: ".sample.Request.1aEntry"),
            LengthDelimitedField(3, entry));
        var document = CreateDescriptorSet(requestMessage: request);
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 200000;
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Invalid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.map");
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }
        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/field/type_name");
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("protobuf.map");
    }

    [Test]
    [Arguments("valid", true)]
    [Arguments("relative", true)]
    [Arguments("inferred_type", true)]
    [Arguments("unreferenced", true)]
    [Arguments("unreferenced_empty", true)]
    [Arguments("multiple_matching_fields", true)]
    [Arguments("false_flag", true)]
    [Arguments("entry_oneof", true)]
    [Arguments("wrong_field_name", false)]
    [Arguments("optional_field", false)]
    [Arguments("missing_key", false)]
    [Arguments("extra_field", false)]
    [Arguments("reverse_fields", false)]
    [Arguments("key_name", false)]
    [Arguments("key_number", false)]
    [Arguments("key_repeated", false)]
    [Arguments("key_bytes", false)]
    [Arguments("key_float", false)]
    [Arguments("key_type_omitted", false)]
    [Arguments("value_name", false)]
    [Arguments("value_number", false)]
    [Arguments("value_repeated", false)]
    [Arguments("nested_message", false)]
    [Arguments("nested_enum", false)]
    [Arguments("extension_range", false)]
    public async Task GrpcDescriptorSetChecksReferencedOrdinaryMapEntries(string scenario, bool valid)
    {
        var keyType = scenario switch
        {
            "key_bytes" or "false_flag" => 12,
            "key_float" => 2,
            "key_type_omitted" => (int?)null,
            _ => 9
        };
        var entryMembers = new List<byte[]>();
        if (scenario is not ("missing_key" or "unreferenced_empty"))
        {
            entryMembers.Add(DescriptorField(scenario == "key_name" ? "other" : "key",
                scenario == "key_number" ? 3 : 1, label: scenario == "key_repeated" ? 3 : 1, type: keyType));
        }
        if (scenario != "unreferenced_empty")
        {
            entryMembers.Add(scenario == "entry_oneof"
                ? DescriptorOneofField("value", 2, 0)
                : DescriptorField(scenario == "value_name" ? "other" : "value",
                    scenario == "value_number" ? 3 : 2, label: scenario == "value_repeated" ? 3 : 1));
        }
        if (scenario == "reverse_fields") { entryMembers.Reverse(); }
        entryMembers.Add(LengthDelimitedField(7, VarintField(7, scenario == "false_flag" ? 0UL : 1UL)));
        if (scenario == "entry_oneof") { entryMembers.Add(LengthDelimitedField(8, DescriptorOneof("choice"))); }
        if (scenario == "extra_field") { entryMembers.Add(DescriptorField("extra", 3)); }
        if (scenario == "nested_message") { entryMembers.Add(LengthDelimitedField(3, DescriptorMessage("Child"))); }
        if (scenario == "nested_enum") { entryMembers.Add(LengthDelimitedField(4, DescriptorEnum("State", "ZERO"))); }
        if (scenario == "extension_range") { entryMembers.Add(DescriptorExtensionRange(100, 200)); }
        var requestMembers = new List<byte[]>
        {
            LengthDelimitedField(3, DescriptorMessage("ValuesEntry", entryMembers.ToArray()))
        };
        if (scenario is not ("unreferenced" or "unreferenced_empty"))
        {
            requestMembers.Add(DescriptorField(scenario == "wrong_field_name" ? "other" : "values", 1,
                label: scenario == "optional_field" ? 1 : 3,
                type: scenario == "inferred_type" ? null : 11,
                typeName: scenario == "relative" ? "ValuesEntry" : ".sample.Request.ValuesEntry"));
        }
        if (scenario == "multiple_matching_fields")
        {
            requestMembers.Add(DescriptorField("_values", 2, label: 3, type: 11,
                typeName: ".sample.Request.ValuesEntry"));
        }

        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax,
                requestMessage: DescriptorMessage("Request", requestMembers.ToArray()));
            var code = scenario == "extension_range" && syntax == "proto3"
                ? "protobuf.extension" : "protobuf.map";
            await AssertDescriptorOutcomeAsync(document, valid, code);
        }
    }

    [Test]
    public async Task GrpcDescriptorSetAcceptsAProtoTwoGroupTypedOrdinaryMapReference()
    {
        var entry = DescriptorMessage("ValuesEntry",
            DescriptorField("key", 1, type: 9),
            DescriptorField("value", 2),
            LengthDelimitedField(7, VarintField(7, 1)));
        var request = DescriptorMessage("Request",
            DescriptorField("values", 1, label: 3, type: 10, typeName: ".sample.Request.ValuesEntry"),
            LengthDelimitedField(3, entry));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            true, "protobuf.map");
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsOrdinaryMapReferencesFromAnotherMessage()
    {
        var foreignOwner = DescriptorMapOwner("Other", "sample", "ValuesEntry", "values", 9);
        var request = DescriptorMessage("Request",
            DescriptorField("values", 1, label: 3, type: 11, typeName: ".sample.Other.ValuesEntry"));

        await AssertDescriptorOutcomeAsync(
            CreateDescriptorSet(requestMessage: request, additionalMessage: foreignOwner), false, "protobuf.map");
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsAnOrdinaryTopLevelMapEntryReference()
    {
        var entry = DescriptorMessage("ValuesEntry",
            DescriptorField("key", 1, type: 9),
            DescriptorField("value", 2),
            LengthDelimitedField(7, VarintField(7, 1)));
        var request = DescriptorMessage("Request",
            DescriptorField("values", 1, label: 3, type: 11, typeName: ".sample.ValuesEntry"));

        await AssertDescriptorOutcomeAsync(
            CreateDescriptorSet(requestMessage: request, additionalMessage: entry), false, "protobuf.map");
    }

    [Test]
    [Arguments("false_then_true", false)]
    [Arguments("true_then_false", true)]
    [Arguments("true_then_unrelated", false)]
    [Arguments("false_then_unrelated", true)]
    public async Task GrpcDescriptorSetMergesEncodedOrdinaryMapOptions(string scenario, bool valid)
    {
        var first = scenario.StartsWith("false_", StringComparison.Ordinal) ? 0UL : 1UL;
        var second = scenario.EndsWith("_unrelated", StringComparison.Ordinal)
            ? VarintField(500, 1)
            : VarintField(7, scenario == "false_then_true" ? 1UL : 0UL);
        var entry = DescriptorMessage("ValuesEntry",
            DescriptorField("key", 1, type: 12),
            DescriptorField("value", 2),
            LengthDelimitedField(7, VarintField(7, first)),
            LengthDelimitedField(7, second));
        var request = DescriptorMessage("Request",
            DescriptorField("values", 1, label: 3, type: 11, typeName: ".sample.Request.ValuesEntry"),
            LengthDelimitedField(3, entry));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: request), valid, "protobuf.map");
    }

    [Test]
    [Arguments("unselected", true)]
    [Arguments("unselected", false)]
    [Arguments("supplied", true)]
    [Arguments("supplied", false)]
    public async Task GrpcDescriptorSetChecksOrdinaryMapEntriesAcrossSuppliedFiles(string location, bool valid)
    {
        var package = location == "unselected" ? "sample" : "other";
        var owner = DescriptorMapOwner("Unused", package, "ValuesEntry", "values", valid ? 9 : 12);
        var document = location == "unselected"
            ? CreateDescriptorSet(additionalMessage: owner)
            : Concat(CreateDescriptorSet(), LengthDelimitedField(1,
                DescriptorFile("other.proto", package, LengthDelimitedField(4, owner))));

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.map");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GrpcDescriptorSetChecksOrdinaryMapEntriesInAuthorizedDependencies(bool valid)
    {
        var owner = DescriptorMapOwner("Unused", "external", "ValuesEntry", "values", valid ? 9 : 12);
        var dependency = DescriptorFile("types.proto", "external", LengthDelimitedField(4, owner));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.map");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.map");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsReferencesToAnAcquiredMapEntryFromAnotherOwner()
    {
        var foreignOwner = DescriptorMapOwner("Other", "external", "ValuesEntry", "values", 9);
        var dependency = DescriptorFile("types.proto", "external", LengthDelimitedField(4, foreignOwner));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var request = DescriptorMessage("Request",
            DescriptorField("values", 1, label: 3, type: 11, typeName: ".external.Other.ValuesEntry"));
        var document = CreateDescriptorSet(dependency: "types.proto", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.map");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.map");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetLeavesEditionOrdinaryMapSemanticsUnchecked()
    {
        var request = DescriptorMapOwner("Request", "sample", "ValuesEntry", "values", 12);
        var document = CreateDescriptorSet(edition: 123456, syntax: "editions", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("name", "$/file/message_type/field/type_name")]
    [Arguments("shape", "$/file/message_type/nested_type")]
    public async Task GrpcDescriptorSetOrdinaryMapChecksRespectTheInclusiveWorkBudget(string scenario, string path)
    {
        var entry = DescriptorMessage("ValuesEntry",
            DescriptorField("key", 1, type: scenario == "shape" ? 12 : 9),
            DescriptorField("value", 2),
            LengthDelimitedField(7, VarintField(7, 1)));
        var request = DescriptorMessage("Request",
            DescriptorField(scenario == "shape" ? "values" : new string('_', 128) + "other", 1, label: 3, type: 11,
                typeName: ".sample.Request.ValuesEntry"),
            LengthDelimitedField(3, entry));
        var document = CreateDescriptorSet(requestMessage: request);
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 200000;
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Invalid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.map");
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }
        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo(path);
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("protobuf.map");
    }

    [Test]
    [Arguments("true")]
    [Arguments("false")]
    [Arguments("invalid")]
    [Arguments("missing_value")]
    [Arguments("numeric_value")]
    [Arguments("identifier_and_numeric")]
    [Arguments("duplicate")]
    [Arguments("compound")]
    [Arguments("encoded_and_uninterpreted")]
    [Arguments("encoded_false_matching")]
    [Arguments("encoded_true_conflict")]
    [Arguments("encoded_false_conflict")]
    [Arguments("encoded_last_conflict")]
    [Arguments("digit_name")]
    [Arguments("digit_false")]
    public async Task GrpcDescriptorSetInterpretsDirectUninterpretedMapOptions(string scenario)
    {
        var identifier = scenario switch
        {
            "missing_value" or "numeric_value" => null,
            "invalid" => "yes",
            "false" or "digit_false" or "encoded_false_matching" or "encoded_true_conflict" => "false",
            _ => "true"
        };
        var option = DescriptorUninterpretedOption("map_entry", false,
            identifier,
            scenario == "compound"
                ? [LengthDelimitedField(2, Concat(LengthDelimitedField(1, "child"u8.ToArray()), VarintField(2, 0)))]
                : scenario is "numeric_value" or "identifier_and_numeric"
                ? [VarintField(4, 1)]
                : []);
        var options = new List<byte[]>();
        if (scenario is "encoded_and_uninterpreted" or "encoded_true_conflict")
        {
            options.Add(VarintField(7, 1));
        }
        if (scenario is "encoded_false_matching" or "encoded_false_conflict")
        {
            options.Add(VarintField(7, 0));
        }
        options.Add(option);
        if (scenario == "duplicate") { options.Add(option); }
        if (scenario == "encoded_last_conflict") { options.Add(VarintField(7, 0)); }
        var digit = scenario is "digit_name" or "digit_false";
        var entryName = digit ? "1aEntry" : "ValuesEntry";
        var entry = DescriptorMessage(entryName,
            DescriptorField("key", 1, type: 9),
            DescriptorField("value", 2),
            LengthDelimitedField(7, Concat(options.ToArray())));
        var request = DescriptorMessage("Request",
            DescriptorField(digit ? "_1a" : "values", 1, label: 3, type: 11,
                typeName: ".sample.Request." + entryName),
            LengthDelimitedField(3, entry));
        foreach (var syntax in new string?[] { "proto2", "proto3", "", null })
        {
            var document = CreateDescriptorSet(syntax: syntax, requestMessage: request);
            if (scenario is "encoded_true_conflict" or "encoded_false_conflict" or "encoded_last_conflict")
            {
                await AssertDescriptorUnsupportedAsync(document, "descriptor.map_entry_option");
            }
            else if (scenario is "invalid" or "missing_value" or "numeric_value" or "duplicate" or "compound")
            {
                await AssertDescriptorOutcomeAsync(document, false, "protobuf.option");
            }
            else if (scenario == "digit_false")
            {
                await AssertDescriptorOutcomeAsync(document, false, "descriptor.identifier");
            }
            else
            {
                await AssertDescriptorOutcomeAsync(document, true);
            }
        }
    }

    [Test]
    [Arguments(true, false, false, true)]
    [Arguments(false, true, true, true)]
    [Arguments(true, false, true, false)]
    [Arguments(false, true, false, false)]
    public async Task GrpcDescriptorSetComparesUninterpretedMapOptionWithLastEncodedValue(
        bool first, bool last, bool interpreted, bool supported)
    {
        var entry = DescriptorMessage("ValuesEntry",
            DescriptorField("key", 1, type: 9), DescriptorField("value", 2),
            LengthDelimitedField(7, VarintField(7, first ? 1UL : 0UL)),
            LengthDelimitedField(7, DescriptorUninterpretedOption("map_entry", false, interpreted ? "true" : "false")),
            LengthDelimitedField(7, VarintField(7, last ? 1UL : 0UL)));
        var request = DescriptorMessage("Request",
            DescriptorField("values", 1, label: 3, type: 11, typeName: ".sample.Request.ValuesEntry"),
            LengthDelimitedField(3, entry));

        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax, requestMessage: request);
            if (supported)
            {
                await AssertDescriptorOutcomeAsync(document, true);
            }
            else
            {
                await AssertDescriptorUnsupportedAsync(document, "descriptor.map_entry_option");
            }
        }
    }

    [Test]
    [Arguments("duplicate")]
    [Arguments("matching_before")]
    [Arguments("matching_after")]
    [Arguments("conflicting_before")]
    [Arguments("conflicting_after")]
    public async Task GrpcDescriptorSetMergesSeparateUninterpretedMapOptions(string scenario)
    {
        var interpreted = LengthDelimitedField(7, DescriptorUninterpretedOption("map_entry", false, "true"));
        var encoded = LengthDelimitedField(7, VarintField(7, scenario.StartsWith("conflicting", StringComparison.Ordinal)
            ? 0UL : 1UL));
        byte[][] options = scenario switch
        {
            "duplicate" => [interpreted, interpreted],
            "matching_before" or "conflicting_before" => [encoded, interpreted],
            "matching_after" or "conflicting_after" => [interpreted, encoded],
            _ => throw new InvalidOperationException("Unexpected map-option combination.")
        };
        var entry = DescriptorMessage("ValuesEntry",
            [DescriptorField("key", 1, type: 9), DescriptorField("value", 2), .. options]);
        var request = DescriptorMessage("Request",
            DescriptorField("values", 1, label: 3, type: 11, typeName: ".sample.Request.ValuesEntry"),
            LengthDelimitedField(3, entry));

        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax, requestMessage: request);
            if (scenario == "duplicate")
            {
                await AssertDescriptorOutcomeAsync(document, false, "protobuf.option");
            }
            else if (scenario.StartsWith("conflicting", StringComparison.Ordinal))
            {
                await AssertDescriptorUnsupportedAsync(document, "descriptor.map_entry_option");
            }
            else
            {
                await AssertDescriptorOutcomeAsync(document, true);
            }
        }
    }

    [Test]
    [Arguments("other_option", false)]
    [Arguments("extension_name", true)]
    public async Task GrpcDescriptorSetDoesNotTreatOtherUninterpretedOptionsAsMapOptions(
        string scenario, bool isExtension)
    {
        var optionName = scenario == "other_option" ? "other" : "map_entry";
        var entry = DescriptorMessage("ValuesEntry",
            DescriptorField("key", 1, type: 9),
            DescriptorField("value", 2),
            LengthDelimitedField(7, Concat(VarintField(7, 1),
                DescriptorUninterpretedOption(optionName, isExtension, "true"))));
        var request = DescriptorMessage("Request",
            DescriptorField("values", 1, label: 3, type: 11, typeName: ".sample.Request.ValuesEntry"),
            LengthDelimitedField(3, entry));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: request), true, "protobuf.map");
    }

    [Test]
    [Arguments("missing_extension", "descriptor.option")]
    [Arguments("invalid_identifier_utf8", "descriptor.utf8")]
    public async Task GrpcDescriptorSetRejectsMalformedUninterpretedMapOptionWire(
        string scenario, string diagnosticCode)
    {
        var option = scenario switch
        {
            "invalid_identifier_utf8" => DescriptorUninterpretedOption("map_entry", false, null,
                LengthDelimitedField(3, [0xff])),
            _ => DescriptorUninterpretedOption("map_entry", null, "true")
        };
        var request = DescriptorMessage("Request", LengthDelimitedField(7, option));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: request), false, diagnosticCode);
    }

    [Test]
    [Arguments("unselected", true)]
    [Arguments("unselected", false)]
    [Arguments("supplied", true)]
    [Arguments("supplied", false)]
    public async Task GrpcDescriptorSetChecksUninterpretedMapOptionsAcrossSuppliedFiles(string location, bool valid)
    {
        var package = location == "unselected" ? "sample" : "other";
        var entry = DescriptorMessage("ValuesEntry",
            DescriptorField("key", 1, type: valid ? 9 : 12),
            DescriptorField("value", 2),
            LengthDelimitedField(7, DescriptorUninterpretedOption("map_entry", false, "true")));
        var owner = DescriptorMessage("Unused",
            DescriptorField("values", 1, label: 3, type: 11,
                typeName: $".{package}.Unused.ValuesEntry"),
            LengthDelimitedField(3, entry));
        var document = location == "unselected"
            ? CreateDescriptorSet(additionalMessage: owner)
            : Concat(CreateDescriptorSet(), LengthDelimitedField(1,
                DescriptorFile("other.proto", "other", LengthDelimitedField(4, owner))));

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.map");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetReportsRootUninterpretedMapOptionBeforeResolvingDependencies(bool conflict)
    {
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var option = conflict
            ? Concat(VarintField(7, 1), DescriptorUninterpretedOption("map_entry", false, "false"))
            : DescriptorUninterpretedOption("map_entry", false, "yes");
        var request = DescriptorMessage("Request",
            LengthDelimitedField(7, option));
        var document = CreateDescriptorSet(dependency: "types.proto", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        var code = conflict ? "descriptor.map_entry_option" : "protobuf.option";
        await Assert.That(validation.Status).IsEqualTo(conflict
            ? DocumentValidationStatus.Unsupported : DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(conflict
            ? ApiOperationResolutionStatus.Unsupported : ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GrpcDescriptorSetChecksUninterpretedMapOptionsInAuthorizedDependencies(bool valid)
    {
        var entry = DescriptorMessage("ValuesEntry",
            DescriptorField("key", 1, type: valid ? 9 : 12),
            DescriptorField("value", 2),
            LengthDelimitedField(7, DescriptorUninterpretedOption("map_entry", false, "true")));
        var owner = DescriptorMessage("Unused",
            DescriptorField("values", 1, label: 3, type: 11,
                typeName: ".external.Unused.ValuesEntry"),
            LengthDelimitedField(3, entry));
        var dependency = DescriptorFile("types.proto", "external", LengthDelimitedField(4, owner));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(valid
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.map");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.map");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetLeavesEditionUninterpretedMapOptionsUnchecked()
    {
        var entry = DescriptorMessage("1aEntry",
            DescriptorField("key", 1, type: 9),
            DescriptorField("value", 2),
            LengthDelimitedField(7, DescriptorUninterpretedOption("map_entry", false, "true")));
        var request = DescriptorMessage("Request",
            DescriptorField("_1a", 1, label: 3, type: 11, typeName: ".sample.Request.1aEntry"),
            LengthDelimitedField(3, entry));
        var document = CreateDescriptorSet(edition: 123456, syntax: "editions", requestMessage: request);

        await AssertDescriptorUnsupportedAsync(document, "descriptor.edition");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUninterpretedMapOptionChecksRespectTheInclusiveWorkBudget(bool conflict)
    {
        var option = conflict
            ? Concat(VarintField(7, 1), DescriptorUninterpretedOption("map_entry", false, "false"))
            : DescriptorUninterpretedOption("map_entry", false, "yes");
        var owner = DescriptorMessage("Unused",
            LengthDelimitedField(7, option));
        var document = CreateDescriptorSet(additionalMessage: owner);
        var validator = new BuiltInDocumentValidator();
        var status = conflict ? DocumentValidationStatus.Unsupported : DocumentValidationStatus.Invalid;
        var code = conflict ? "descriptor.map_entry_option" : "protobuf.option";
        long lower = 1;
        long upper = 200000;
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == status)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }
        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/options/uninterpreted_option");
        await Assert.That(at.Status).IsEqualTo(status);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("proto2", "optional", true)]
    [Arguments("proto2", "required", true)]
    [Arguments("proto2", "omitted_label", true)]
    [Arguments("", "optional", true)]
    [Arguments("proto2", "oneof", true)]
    [Arguments("proto2", "repeated", false)]
    [Arguments("proto2", "repeated_empty", false)]
    [Arguments("proto3", "optional", false)]
    [Arguments("proto3", "oneof", false)]
    [Arguments("proto2", "message", false)]
    [Arguments("proto2", "inferred_message", false)]
    [Arguments("proto2", "group", false)]
    [Arguments("proto2", "omitted_type", true)]
    public async Task GrpcDescriptorSetChecksFieldDefaultPlacement(string syntax, string scenario, bool valid)
    {
        byte[][] members = scenario switch
        {
            "optional" => [DescriptorField("value", 1, defaultValue: "42")],
            "required" => [DescriptorField("value", 1, label: 2, defaultValue: "42")],
            "omitted_label" => [DescriptorField("value", 1, label: null, defaultValue: "42")],
            "oneof" => [LengthDelimitedField(8, DescriptorOneof("choice")),
                DescriptorOneofField("value", 1, 0, extraFields: [LengthDelimitedField(7, "42"u8.ToArray())])],
            "repeated" => [DescriptorField("value", 1, label: 3, defaultValue: "42")],
            "repeated_empty" => [DescriptorField("value", 1, label: 3, type: 9, defaultValue: "")],
            "message" => [DescriptorField("value", 1, type: 11, typeName: ".sample.Response", defaultValue: "x")],
            "inferred_message" => [DescriptorField("value", 1, type: null, typeName: ".sample.Response", defaultValue: "x")],
            "group" => [DescriptorField("value", 1, type: 10, typeName: ".sample.Response", defaultValue: "x")],
            "omitted_type" => [DescriptorField("value", 1, type: null, defaultValue: "1.25")],
            _ => throw new InvalidOperationException("Unexpected default placement scenario.")
        };
        var document = CreateDescriptorSet(syntax: syntax, requestMessage: DescriptorMessage("Request", members));

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.default");
    }

    [Test]
    [Arguments("true", true)]
    [Arguments("false", true)]
    [Arguments("True", false)]
    [Arguments("1", false)]
    [Arguments("false ", false)]
    [Arguments("", false)]
    public async Task GrpcDescriptorSetChecksBooleanFieldDefaults(string value, bool valid)
    {
        var request = DescriptorMessage("Request", DescriptorField("value", 1, type: 8, defaultValue: value));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            valid, "protobuf.default");
    }

    [Test]
    [Arguments(5, "2147483647", true)]
    [Arguments(5, "2147483648", false)]
    [Arguments(5, "-2147483648", true)]
    [Arguments(5, "-2147483649", false)]
    [Arguments(3, "9223372036854775807", true)]
    [Arguments(3, "9223372036854775808", false)]
    [Arguments(3, "-9223372036854775808", true)]
    [Arguments(3, "-9223372036854775809", false)]
    [Arguments(13, "4294967295", true)]
    [Arguments(13, "4294967296", false)]
    [Arguments(13, "-1", false)]
    [Arguments(13, "-0", true)]
    [Arguments(13, "-0x0", true)]
    [Arguments(4, "18446744073709551615", true)]
    [Arguments(4, "18446744073709551616", false)]
    [Arguments(4, "-1", false)]
    [Arguments(6, "18446744073709551615", true)]
    [Arguments(6, "18446744073709551616", false)]
    [Arguments(7, "4294967295", true)]
    [Arguments(7, "4294967296", false)]
    [Arguments(15, "-2147483648", true)]
    [Arguments(15, "-2147483649", false)]
    [Arguments(16, "-9223372036854775808", true)]
    [Arguments(16, "-9223372036854775809", false)]
    [Arguments(17, "2147483647", true)]
    [Arguments(17, "2147483648", false)]
    [Arguments(18, "9223372036854775807", true)]
    [Arguments(18, "9223372036854775808", false)]
    [Arguments(5, "0x7fffffff", true)]
    [Arguments(5, "-0x80000000", true)]
    [Arguments(4, "0xffffffffffffffff", true)]
    [Arguments(4, "0x10000000000000000", false)]
    [Arguments(5, "017", true)]
    [Arguments(13, "037777777777", true)]
    [Arguments(13, "040000000000", false)]
    [Arguments(5, "000000000000000000001", true)]
    [Arguments(5, "+12", true)]
    [Arguments(5, " 12", true)]
    [Arguments(5, "08", false)]
    [Arguments(5, "0x", false)]
    [Arguments(5, "0b1", false)]
    [Arguments(5, "1_0", false)]
    [Arguments(5, "12 ", false)]
    [Arguments(5, "", false)]
    public async Task GrpcDescriptorSetChecksIntegerFieldDefaults(int type, string value, bool valid)
    {
        var request = DescriptorMessage("Request", DescriptorField("value", 1, type: type, defaultValue: value));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            valid, "protobuf.default");
    }

    [Test]
    [Arguments(1, "0", true)]
    [Arguments(1, "1.", true)]
    [Arguments(1, ".1", true)]
    [Arguments(1, "1e+4", true)]
    [Arguments(1, "1e9999", true)]
    [Arguments(1, "0x1.2p-3", true)]
    [Arguments(1, "0x1e1", true)]
    [Arguments(1, "-0x1", true)]
    [Arguments(1, "Infinity", true)]
    [Arguments(1, "INF", true)]
    [Arguments(1, "nan()", true)]
    [Arguments(1, "-nan(payload_1)", true)]
    [Arguments(2, "inf", true)]
    [Arguments(2, "-nan", true)]
    [Arguments(1, "+1", false)]
    [Arguments(1, " 1", false)]
    [Arguments(1, "1 ", false)]
    [Arguments(1, "1e", false)]
    [Arguments(1, "0x.", false)]
    [Arguments(1, "0x1p", false)]
    [Arguments(1, "nan(a-b)", false)]
    [Arguments(1, "", false)]
    public async Task GrpcDescriptorSetChecksFloatingFieldDefaults(int type, string value, bool valid)
    {
        var request = DescriptorMessage("Request", DescriptorField("value", 1, type: type, defaultValue: value));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            valid, "protobuf.default");
    }

    [Test]
    [Arguments("", true)]
    [Arguments("abc", true)]
    [Arguments("\\377", true)]
    [Arguments("\\3777", true)]
    [Arguments("\\x000FF", true)]
    [Arguments("\\x1G", true)]
    [Arguments("\\u0041", true)]
    [Arguments("\\u00E9", true)]
    [Arguments("\\303\\251", true)]
    [Arguments("\\U0010FFFF", true)]
    [Arguments("\\?", true)]
    [Arguments("\\400", false)]
    [Arguments("\\x", false)]
    [Arguments("\\x100", false)]
    [Arguments("\\uD800", false)]
    [Arguments("\\U00110000", false)]
    [Arguments("\\u12", false)]
    [Arguments("\u00e9", false)]
    [Arguments("\\q", false)]
    [Arguments("\\", false)]
    public async Task GrpcDescriptorSetChecksBytesFieldDefaultEscapes(string value, bool valid)
    {
        var request = DescriptorMessage("Request", DescriptorField("value", 1, type: 12, defaultValue: value));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            valid, "protobuf.default");
    }

    [Test]
    public async Task GrpcDescriptorSetKeepsStringDefaultsLiteralAndRejectsNumericNul()
    {
        var text = string.Concat("raw\\n\n", '\0', "\u00e9");
        var valid = DescriptorMessage("Request", DescriptorField("value", 1, type: 9, defaultValue: text));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: valid),
            true, "protobuf.default");
        foreach (var type in new[] { 1, 5 })
        {
            var invalid = DescriptorMessage("Request",
                DescriptorField("value", 1, type: type, defaultValue: string.Concat("1", '\0', "ignored")));
            await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: invalid),
                false, "protobuf.default");
        }
    }

    [Test]
    [Arguments("ONE", true, true)]
    [Arguments("ONE", false, true)]
    [Arguments("ZERO", true, true)]
    [Arguments("one", true, false)]
    [Arguments("FOREIGN", true, false)]
    [Arguments(".sample.Request.ONE", true, false)]
    [Arguments("", true, false)]
    public async Task GrpcDescriptorSetChecksDefaultsAgainstTheResolvedEnum(
        string value, bool explicitType, bool valid)
    {
        var request = DescriptorMessage("Request",
            DescriptorField("value", 1, type: explicitType ? 14 : null, typeName: "Status", defaultValue: value),
            LengthDelimitedField(4, DescriptorEnum("Status", "ZERO", "ONE")),
            LengthDelimitedField(4, DescriptorEnum("Other", "FOREIGN")));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            valid, "protobuf.default");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastSingularFieldDefault(bool validLast)
    {
        var field = DescriptorField("value", 1, type: 8, defaultValue: validLast ? "invalid" : "true",
            extraFields: [LengthDelimitedField(7, Encoding.UTF8.GetBytes(validLast ? "true" : "invalid"))]);
        var request = DescriptorMessage("Request", field);
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            validLast, "protobuf.default");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetSkipsUnknownWireTypesForFieldDefaults(bool hasDefault)
    {
        var request = DescriptorMessage("Request", DescriptorField("value", 1, type: 8,
            defaultValue: hasDefault ? "true" : null, extraFields: [VarintField(7, 1)]));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request), true);
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsInvalidUtf8FieldDefaults()
    {
        var request = DescriptorMessage("Request",
            DescriptorField("value", 1, extraFields: [LengthDelimitedField(7, [0xff])]));
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            false, "descriptor.utf8");
    }

    [Test]
    public async Task GrpcDescriptorSetLeavesEditionFieldDefaultsUnchecked()
    {
        var request = DescriptorMessage("Request", DescriptorField("value", 1, type: 8, defaultValue: "invalid"));
        var document = CreateDescriptorSet(edition: 123456, syntax: "editions", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("nested")]
    [Arguments("unselected")]
    [Arguments("supplied")]
    public async Task GrpcDescriptorSetChecksFieldDefaultsInEverySuppliedMessageAndFile(string location)
    {
        var badField = DescriptorField("value", 1, type: 8, defaultValue: "invalid");
        var document = location switch
        {
            "nested" => CreateDescriptorSet(syntax: "proto2", requestMessage: DescriptorMessage("Request",
                LengthDelimitedField(3, DescriptorMessage("Nested", badField)))),
            "unselected" => CreateDescriptorSet(syntax: "proto2",
                additionalMessage: DescriptorMessage("Unused", badField)),
            "supplied" => Concat(CreateDescriptorSet(syntax: "proto2"), LengthDelimitedField(1,
                DescriptorFile("other.proto", "other",
                    LengthDelimitedField(4, DescriptorMessage("Unused", badField)),
                    LengthDelimitedField(12, "proto2"u8.ToArray())))),
            _ => throw new InvalidOperationException("Unexpected default location.")
        };
        await AssertDescriptorOutcomeAsync(document, false, "protobuf.default");
    }

    [Test]
    public async Task GrpcDescriptorSetChecksFieldDefaultsInAuthorizedDependencies()
    {
        var dependency = DescriptorFile("types.proto", "external",
            LengthDelimitedField(4, DescriptorMessage("Unused",
                DescriptorField("value", 1, type: 8, defaultValue: "invalid"))),
            LengthDelimitedField(12, "proto2"u8.ToArray()));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto", syntax: "proto2");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.default");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.default");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    [Arguments("ONE", true)]
    [Arguments("MISSING", false)]
    public async Task GrpcDescriptorSetResolvesEnumDefaultsFromAuthorizedDependencies(string value, bool valid)
    {
        var dependency = DescriptorFile("types.proto", "external",
            LengthDelimitedField(5, DescriptorEnum("Status", "ZERO", "ONE")),
            LengthDelimitedField(12, "proto2"u8.ToArray()));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var request = DescriptorMessage("Request",
            DescriptorField("value", 1, type: 14, typeName: ".external.Status", defaultValue: value));
        var document = CreateDescriptorSet(dependency: "types.proto", syntax: "proto2", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.default");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.default");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetEnumDefaultsRespectPublicImportVisibility(bool isPublic)
    {
        var request = DescriptorMessage("Request",
            DescriptorField("value", 1, type: 14, typeName: ".external.Status", defaultValue: "ONE"));
        var root = CreateDescriptorSet(dependency: "middle.proto", syntax: "proto2", requestMessage: request);
        var middleFields = new List<byte[]>
        {
            LengthDelimitedField(3, "types.proto"u8.ToArray()),
            LengthDelimitedField(12, "proto2"u8.ToArray())
        };
        if (isPublic) { middleFields.Add(VarintField(10, 0)); }
        var middle = DescriptorFile("middle.proto", "middle", middleFields.ToArray());
        var dependency = DescriptorFile("types.proto", "external",
            LengthDelimitedField(5, DescriptorEnum("Status", "ZERO", "ONE")),
            LengthDelimitedField(12, "proto2"u8.ToArray()));
        var document = Concat(root, LengthDelimitedField(1, middle), LengthDelimitedField(1, dependency));

        await AssertDescriptorOutcomeAsync(document, isPublic, "protobuf.type");
    }

    [Test]
    public async Task GrpcDescriptorSetFieldDefaultChecksRespectTheInclusiveWorkBudget()
    {
        var value = new string('0', 127) + "8";
        var request = DescriptorMessage("Request", DescriptorField("value", 1, defaultValue: value));
        var document = CreateDescriptorSet(syntax: "proto2", requestMessage: request);
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 200000;
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Invalid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.default");
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }
        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/field/default_value");
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("protobuf.default");
    }

    [Test]
    public async Task GrpcDescriptorSetChargesEachEnumDefaultComparison()
    {
        static byte[] Document(bool last)
        {
            var names = Enumerable.Range(0, 64).Select(index => $"V{index:D2}").ToArray();
            var field = DescriptorField("value", 1, type: 14, typeName: "Status",
                defaultValue: last ? "V63" : "V00");
            var request = DescriptorMessage("Request", field, LengthDelimitedField(4, DescriptorEnum("Status", names)));
            return CreateDescriptorSet(syntax: "proto2", requestMessage: request);
        }

        async Task<long> Threshold(byte[] document)
        {
            var validator = new BuiltInDocumentValidator();
            long lower = 1;
            long upper = 200000;
            while (lower < upper)
            {
                var work = lower + (upper - lower) / 2;
                var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
                if (result.Status == DocumentValidationStatus.Valid)
                {
                    upper = work;
                }
                else
                {
                    await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                    await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                    lower = work + 1;
                }
            }
            return lower;
        }

        var first = await Threshold(Document(false));
        var last = await Threshold(Document(true));
        await Assert.That(last - first).IsEqualTo(63L * 7);
    }

    [Test]
    [Arguments("proto3", null, 0, 1, true)]
    [Arguments("proto3", 0, 0, 1, false)]
    [Arguments("proto3", -1, 1, 1, false)]
    [Arguments("proto3", 0, 1, null, true)]
    [Arguments("proto3", 0, 1, 1, true)]
    [Arguments("proto3", 1, 1, 1, false)]
    [Arguments("proto3", int.MaxValue, 1, 1, false)]
    [Arguments("proto3", 0, 1, 3, false)]
    [Arguments("proto2", null, 0, 2, true)]
    [Arguments("proto2", 0, 1, 1, true)]
    [Arguments("proto2", 0, 1, 2, false)]
    [Arguments("proto2", 0, 1, 3, false)]
    public async Task GrpcDescriptorSetChecksOneofIndexAndMemberLabel(
        string syntax, int? index, int declarationCount, int? label, bool valid)
    {
        var members = new List<byte[]>();
        for (var declaration = 0; declaration < declarationCount; declaration++)
        {
            members.Add(LengthDelimitedField(8, DescriptorOneof("choice" + declaration)));
        }
        members.Add(DescriptorOneofField("value", 1, index, label));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: syntax,
            requestMessage: DescriptorMessage("Request", members.ToArray())), valid);
    }

    [Test]
    [Arguments("empty", false)]
    [Arguments("unused", false)]
    [Arguments("single", true)]
    [Arguments("consecutive", true)]
    [Arguments("distinct", true)]
    [Arguments("reverse", true)]
    [Arguments("after_ordinary", true)]
    [Arguments("interleaved", false)]
    [Arguments("ordinary_between", false)]
    public async Task GrpcDescriptorSetChecksOneofMembershipAndFieldOrder(string scenario, bool valid)
    {
        var first = LengthDelimitedField(8, DescriptorOneof("first"));
        var second = LengthDelimitedField(8, DescriptorOneof("second"));
        var value1 = DescriptorOneofField("value1", 1, 0);
        var value2 = DescriptorOneofField("value2", 2, 0);
        var other = DescriptorOneofField("other", 3, 1);
        var ordinary = DescriptorField("ordinary", 4);
        byte[][] members = scenario switch
        {
            "empty" => [first],
            "unused" => [first, second, value1],
            "single" => [first, value1],
            "consecutive" => [first, value1, value2],
            "distinct" => [first, second, value1, other],
            "reverse" => [first, second, other, value1],
            "after_ordinary" => [first, second, value1, value2, ordinary, other],
            "interleaved" => [first, second, value1, other, value2],
            "ordinary_between" => [first, second, value1, ordinary, value2, other],
            _ => throw new InvalidOperationException("Unexpected oneof scenario.")
        };
        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: syntax,
                requestMessage: DescriptorMessage("Request", members)), valid);
        }
    }

    [Test]
    [Arguments("missing_index", false)]
    [Arguments("proto2", false)]
    [Arguments("single", true)]
    [Arguments("implicit_label", true)]
    [Arguments("explicit_false", true)]
    [Arguments("repeated", false)]
    [Arguments("shared_real", false)]
    [Arguments("shared_synthetic", false)]
    [Arguments("before_real", false)]
    [Arguments("after_real", true)]
    [Arguments("field_order", true)]
    [Arguments("two_synthetic", true)]
    public async Task GrpcDescriptorSetChecksProto3OptionalSyntheticOneofs(string scenario, bool valid)
    {
        var first = LengthDelimitedField(8, DescriptorOneof("first"));
        var second = LengthDelimitedField(8, DescriptorOneof("second"));
        var optional = DescriptorOneofField("value1", 1, 0, proto3Optional: true);
        var ordinary = DescriptorOneofField("value2", 2, 0);
        var syntax = scenario == "proto2" ? "proto2" : "proto3";
        byte[][] members = scenario switch
        {
            "missing_index" => [DescriptorOneofField("value1", 1, null, proto3Optional: true)],
            "proto2" or "single" => [first, optional],
            "implicit_label" => [first, DescriptorOneofField("value1", 1, 0, label: null, proto3Optional: true)],
            "explicit_false" => [first, DescriptorOneofField("value1", 1, 0, proto3Optional: false), ordinary],
            "repeated" => [first, DescriptorOneofField("value1", 1, 0, label: 3, proto3Optional: true)],
            "shared_real" => [first, optional, ordinary],
            "shared_synthetic" => [first, optional, DescriptorOneofField("value2", 2, 0, proto3Optional: true)],
            "before_real" => [first, second, optional, DescriptorOneofField("value2", 2, 1)],
            "after_real" => [first, second, ordinary, DescriptorOneofField("value1", 1, 1, proto3Optional: true)],
            "field_order" => [first, second, DescriptorOneofField("value1", 1, 1, proto3Optional: true), ordinary],
            "two_synthetic" => [first, second, optional, DescriptorOneofField("value2", 2, 1, proto3Optional: true)],
            _ => throw new InvalidOperationException("Unexpected synthetic oneof scenario.")
        };

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: syntax,
            requestMessage: DescriptorMessage("Request", members)), valid);
    }

    [Test]
    [Arguments("index", false)]
    [Arguments("index", true)]
    [Arguments("optional", false)]
    [Arguments("optional", true)]
    public async Task GrpcDescriptorSetUsesLastOneofIndexAndProto3OptionalValue(string kind, bool validLast)
    {
        var declaration = LengthDelimitedField(8, DescriptorOneof("choice"));
        var member = kind == "index"
            ? DescriptorOneofField("value1", 1, validLast ? -1 : 0, 1, null,
                VarintField(9, validLast ? 0 : unchecked((ulong)-1L)))
            : DescriptorOneofField("value1", 1, 0, 1, !validLast, VarintField(17, validLast ? 0UL : 1UL));
        var other = kind == "optional" ? DescriptorOneofField("value2", 2, 0) : [];
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration, member, other));

        await AssertDescriptorOutcomeAsync(document, validLast);
    }

    [Test]
    [Arguments(9)]
    [Arguments(17)]
    public async Task GrpcDescriptorSetSkipsUnknownWireTypesForOneofFields(int fieldNumber)
    {
        var member = DescriptorOneofField("value", 1, 0, 1, null, LengthDelimitedField(fieldNumber, []));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request",
            LengthDelimitedField(8, DescriptorOneof("choice")), member));

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    public async Task GrpcDescriptorSetAllowsProto2OneofFieldDefaults()
    {
        var member = DescriptorOneofField("value", 1, 0, 1, null, LengthDelimitedField(7, "5"u8.ToArray()));
        var document = CreateDescriptorSet(syntax: "proto2", requestMessage: DescriptorMessage("Request",
            LengthDelimitedField(8, DescriptorOneof("choice")), member));

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksOneofsInUnselectedAndNestedMessages(bool nested)
    {
        var invalid = DescriptorMessage(nested ? "Nested" : "Unused",
            LengthDelimitedField(8, DescriptorOneof("choice")), DescriptorOneofField("value", 1, 1));
        var document = nested
            ? CreateDescriptorSet(requestMessage: DescriptorMessage("Request", LengthDelimitedField(3, invalid)))
            : CreateDescriptorSet(additionalMessage: invalid);

        await AssertDescriptorOutcomeAsync(document, false);
    }

    [Test]
    public async Task GrpcDescriptorSetChecksOneofsInAuthorizedDependencies()
    {
        var dependency = DescriptorFile("types.proto", "external",
            LengthDelimitedField(4, DescriptorMessage("Unused",
                LengthDelimitedField(8, DescriptorOneof("choice")), DescriptorOneofField("value", 1, -1))));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.oneof");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.oneof");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetOneofChecksRespectTheInclusiveWorkBudget()
    {
        var members = new List<byte[]> { LengthDelimitedField(8, DescriptorOneof("choice")) };
        for (var index = 0; index < 64; index++)
        {
            members.Add(DescriptorOneofField("value" + index, index + 1, index == 63 ? 1 : 0));
        }
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", members.ToArray()));
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 100000;
        var unlimited = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = upper });
        await Assert.That(unlimited.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(unlimited.Diagnostics.Single().Code).IsEqualTo("protobuf.oneof");

        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Invalid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.oneof");
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }
        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/field/oneof_index");
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("protobuf.oneof");
    }

    [Test]
    public async Task GrpcDescriptorSetLeavesEditionOneofSemanticsUnchecked()
    {
        var request = DescriptorMessage("Request", DescriptorOneofField("value", 1, -1, proto3Optional: true));
        var document = CreateDescriptorSet(edition: 123456, syntax: "editions", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("proto2", "empty", false)]
    [Arguments("proto3", "empty", false)]
    [Arguments("proto2", "missing_number", true)]
    [Arguments("proto3", "missing_number", true)]
    [Arguments("proto2", "first_positive", true)]
    [Arguments("", "first_positive", true)]
    [Arguments("proto3", "first_positive", false)]
    [Arguments("proto2", "first_negative", true)]
    [Arguments("proto3", "first_negative", false)]
    [Arguments("proto2", "boundaries", true)]
    [Arguments("proto3", "boundaries", true)]
    [Arguments("proto2", "duplicate", false)]
    [Arguments("proto3", "duplicate", false)]
    [Arguments("proto3", "alias_false", false)]
    [Arguments("proto2", "alias_true", true)]
    [Arguments("proto3", "alias_true", true)]
    [Arguments("proto3", "unused_alias", true)]
    [Arguments("proto3", "unknown_option", true)]
    public async Task GrpcDescriptorSetChecksEnumNumbersAndAliases(string syntax, string scenario, bool valid)
    {
        var zero = DescriptorEnumValue("ZERO", 0);
        var other = DescriptorEnumValue("OTHER", 0);
        byte[][] members = scenario switch
        {
            "empty" => [],
            "missing_number" => [DescriptorEnumValue("ZERO", null)],
            "first_positive" => [DescriptorEnumValue("ONE", 1)],
            "first_negative" => [DescriptorEnumValue("NEG", -1)],
            "boundaries" => [zero, DescriptorEnumValue("MIN", int.MinValue), DescriptorEnumValue("MAX", int.MaxValue)],
            "duplicate" => [zero, other],
            "alias_false" => [zero, other, DescriptorEnumOptions(VarintField(2, 0))],
            "alias_true" => [zero, other, DescriptorEnumOptions(VarintField(2, 1))],
            "unused_alias" => [zero, DescriptorEnumValue("ONE", 1), DescriptorEnumOptions(VarintField(2, 1))],
            "unknown_option" => [zero, DescriptorEnumOptions(VarintField(99, 7))],
            _ => throw new InvalidOperationException("Unexpected enum scenario.")
        };
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", members));
        var document = CreateDescriptorSet(syntax: syntax, requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.enum");
    }

    [Test]
    [Arguments("separate_false_true", true)]
    [Arguments("separate_true_false", false)]
    [Arguments("separate_true_empty", true)]
    [Arguments("same_false_true", true)]
    [Arguments("same_true_false", false)]
    public async Task GrpcDescriptorSetMergesSingularEnumOptions(string scenario, bool valid)
    {
        var zero = DescriptorEnumValue("ZERO", 0);
        var other = DescriptorEnumValue("OTHER", 0);
        byte[][] options = scenario switch
        {
            "separate_false_true" => [DescriptorEnumOptions(VarintField(2, 0)), DescriptorEnumOptions(VarintField(2, 1))],
            "separate_true_false" => [DescriptorEnumOptions(VarintField(2, 1)), DescriptorEnumOptions(VarintField(2, 0))],
            "separate_true_empty" => [DescriptorEnumOptions(VarintField(2, 1)), DescriptorEnumOptions()],
            "same_false_true" => [DescriptorEnumOptions(VarintField(2, 0), VarintField(2, 1))],
            "same_true_false" => [DescriptorEnumOptions(VarintField(2, 1), VarintField(2, 0))],
            _ => throw new InvalidOperationException("Unexpected enum option scenario.")
        };
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", [zero, other, .. options]));
        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax,
                requestMessage: DescriptorMessage("Request", declaration));
            await AssertDescriptorOutcomeAsync(document, valid, "protobuf.enum");
        }
    }

    [Test]
    [Arguments("true", true, "protobuf.enum")]
    [Arguments("false", false, "protobuf.enum")]
    [Arguments("invalid_identifier", false, "protobuf.option")]
    [Arguments("missing_identifier", false, "protobuf.option")]
    [Arguments("duplicate", false, "protobuf.option")]
    [Arguments("identifier_and_string", true, "protobuf.enum")]
    [Arguments("extension_name", false, "protobuf.enum")]
    [Arguments("compound_name", false, "protobuf.option")]
    public async Task GrpcDescriptorSetInterpretsUninterpretedEnumAliasOptions(
        string scenario, bool valid, string diagnosticCode)
    {
        var trueOption = DescriptorUninterpretedEnumOption("allow_alias", false, "true");
        var falseOption = DescriptorUninterpretedEnumOption("allow_alias", false, "false");
        byte[][] options = scenario switch
        {
            "true" => [trueOption],
            "false" => [falseOption],
            "invalid_identifier" => [DescriptorUninterpretedEnumOption("allow_alias", false, "TRUE")],
            "missing_identifier" => [DescriptorUninterpretedEnumOption("allow_alias", false, null, VarintField(4, 1))],
            "duplicate" => [trueOption, trueOption],
            "identifier_and_string" => [DescriptorUninterpretedEnumOption("allow_alias", false, "true",
                LengthDelimitedField(7, "false"u8.ToArray()))],
            "extension_name" => [DescriptorUninterpretedEnumOption("allow_alias", true, "true")],
            "compound_name" => [DescriptorUninterpretedEnumOption("allow_alias", false, "true",
                LengthDelimitedField(2, Concat(LengthDelimitedField(1, "child"u8.ToArray()), VarintField(2, 0))))],
            _ => throw new InvalidOperationException("Unexpected uninterpreted enum option scenario.")
        };
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            [DescriptorEnumValue("ZERO", 0), DescriptorEnumValue("OTHER", 0), .. options]));
        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax,
                requestMessage: DescriptorMessage("Request", declaration));
            await AssertDescriptorOutcomeAsync(document, valid, diagnosticCode);
        }
    }

    [Test]
    [Arguments(false, false, false, false)]
    [Arguments(false, false, false, true)]
    [Arguments(false, false, true, false)]
    [Arguments(false, false, true, true)]
    [Arguments(false, true, false, false)]
    [Arguments(false, true, false, true)]
    [Arguments(false, true, true, false)]
    [Arguments(false, true, true, true)]
    [Arguments(true, false, false, false)]
    [Arguments(true, false, false, true)]
    [Arguments(true, false, true, false)]
    [Arguments(true, false, true, true)]
    [Arguments(true, true, false, false)]
    [Arguments(true, true, false, true)]
    [Arguments(true, true, true, false)]
    [Arguments(true, true, true, true)]
    public async Task GrpcDescriptorSetComparesEncodedAndUninterpretedEnumAliasOptions(
        bool encoded, bool interpreted, bool uninterpretedFirst, bool separateOptions)
    {
        var encodedField = VarintField(2, encoded ? 1UL : 0UL);
        var uninterpretedField = DescriptorUninterpretedOption("allow_alias", false, interpreted ? "true" : "false");
        byte[][] fields = uninterpretedFirst
            ? [uninterpretedField, encodedField] : [encodedField, uninterpretedField];
        byte[][] options = separateOptions
            ? fields.Select(field => DescriptorEnumOptions(field)).ToArray()
            : [DescriptorEnumOptions(fields)];
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            [DescriptorEnumValue("ZERO", 0), DescriptorEnumValue("OTHER", 0), .. options]));

        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax,
                requestMessage: DescriptorMessage("Request", declaration));
            if (encoded != interpreted)
            {
                await AssertDescriptorUnsupportedAsync(document, "descriptor.allow_alias_option");
            }
            else
            {
                await AssertDescriptorOutcomeAsync(document, encoded, "protobuf.enum");
            }
        }
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, false)]
    [Arguments(false, true, true)]
    [Arguments(true, false, false)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    [Arguments(true, true, true)]
    public async Task GrpcDescriptorSetUsesLastEncodedEnumAliasValueWhenComparingUninterpretedOption(
        bool last, bool interpreted, bool separateOptions)
    {
        byte[][] fields =
        [
            VarintField(2, last ? 0UL : 1UL),
            DescriptorUninterpretedOption("allow_alias", false, interpreted ? "true" : "false"),
            VarintField(2, last ? 1UL : 0UL)
        ];
        byte[][] options = separateOptions
            ? fields.Select(field => DescriptorEnumOptions(field)).ToArray()
            : [DescriptorEnumOptions(fields)];
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            [DescriptorEnumValue("ZERO", 0), DescriptorEnumValue("OTHER", 0), .. options]));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        if (last == interpreted)
        {
            await AssertDescriptorOutcomeAsync(document, last, "protobuf.enum");
        }
        else
        {
            await AssertDescriptorUnsupportedAsync(document, "descriptor.allow_alias_option");
        }
    }

    [Test]
    [Arguments(false, "extension")]
    [Arguments(false, "different_name")]
    [Arguments(true, "extension")]
    [Arguments(true, "different_name")]
    public async Task GrpcDescriptorSetIgnoresUnrelatedUninterpretedEnumOptions(bool encoded, string kind)
    {
        var option = kind == "extension"
            ? DescriptorUninterpretedOption("allow_alias", true, encoded ? "false" : "true")
            : DescriptorUninterpretedOption("Allow_alias", false, encoded ? "false" : "true");
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("ZERO", 0), DescriptorEnumValue("OTHER", 0),
            DescriptorEnumOptions(VarintField(2, encoded ? 1UL : 0UL), option)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, encoded, "protobuf.enum");
    }

    [Test]
    public async Task GrpcDescriptorSetDoesNotTreatAnUnknownEnumAliasWireTagAsEncoded()
    {
        var options = DescriptorEnumOptions(LengthDelimitedField(2, [1]),
            DescriptorUninterpretedOption("allow_alias", false, "true"));
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("ZERO", 0), DescriptorEnumValue("OTHER", 0), options));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    [Arguments("nested")]
    [Arguments("unselected")]
    [Arguments("supplied")]
    public async Task GrpcDescriptorSetChecksConflictingEnumAliasOptionsInSuppliedFiles(string location)
    {
        var declaration = DescriptorEnumDeclaration("Status", DescriptorEnumValue("ZERO", 0),
            DescriptorEnumOptions(VarintField(2, 0)),
            DescriptorUninterpretedEnumOption("allow_alias", false, "true"));
        var nested = LengthDelimitedField(4, declaration);
        var document = location switch
        {
            "nested" => CreateDescriptorSet(requestMessage: DescriptorMessage("Request",
                LengthDelimitedField(3, DescriptorMessage("Nested", nested)))),
            "unselected" => CreateDescriptorSet(additionalMessage: DescriptorMessage("Unused", nested)),
            "supplied" => Concat(CreateDescriptorSet(), LengthDelimitedField(1,
                DescriptorFile("other.proto", "other", LengthDelimitedField(5, declaration)))),
            _ => throw new InvalidOperationException("Unexpected enum location.")
        };

        await AssertDescriptorUnsupportedAsync(document, "descriptor.allow_alias_option");
    }

    [Test]
    public async Task GrpcDescriptorSetChecksConflictingEnumAliasOptionsBeforeResolvingDependencies()
    {
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("ZERO", 0), DescriptorEnumOptions(VarintField(2, 0)),
            DescriptorUninterpretedEnumOption("allow_alias", false, "true")));
        var document = CreateDescriptorSet(dependency: "types.proto",
            requestMessage: DescriptorMessage("Request", declaration));
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Array.Empty<byte>());
        }

        var origin = new Uri("https://example.test/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.allow_alias_option");
        await Assert.That(validation.Diagnostics.Single().Path)
            .IsEqualTo("$/file/message_type/enum_type/options/uninterpreted_option");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.allow_alias_option");
        await Assert.That(selection.Diagnostic!.Path)
            .IsEqualTo("$/file/message_type/enum_type/options/uninterpreted_option");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task GrpcDescriptorSetChecksConflictingEnumAliasOptionsInAcquiredFiles()
    {
        var declaration = DescriptorEnumDeclaration("Status", DescriptorEnumValue("ZERO", 0),
            DescriptorEnumOptions(VarintField(2, 0)),
            DescriptorUninterpretedEnumOption("allow_alias", false, "true"));
        var dependency = LengthDelimitedField(1,
            DescriptorFile("types.proto", "external", LengthDelimitedField(5, declaration)));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var origin = new Uri("https://example.test/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.allow_alias_option");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.allow_alias_option");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"]))
            .IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetConflictingEnumAliasOptionsRespectTheInclusiveWorkBudget()
    {
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("ZERO", 0), DescriptorEnumOptions(VarintField(2, 0)),
            DescriptorUninterpretedEnumOption("allow_alias", false, "true")));
        var document = CreateDescriptorSet(additionalMessage: DescriptorMessage("Unused", declaration));
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 200000;
        var unlimited = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = upper });
        await Assert.That(unlimited.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(unlimited.Diagnostics.Single().Code).IsEqualTo("descriptor.allow_alias_option");
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Unsupported)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("descriptor.allow_alias_option");
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }

        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path)
            .IsEqualTo("$/file/message_type/enum_type/options/uninterpreted_option");
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("descriptor.allow_alias_option");
    }

    [Test]
    public async Task GrpcDescriptorSetRequiresUninterpretedOptionNameParts()
    {
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", DescriptorEnumValue("ZERO", 0),
            DescriptorUninterpretedEnumOption("allow_alias", null, "true")));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, false, "descriptor.option");
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsLegacyMessageFeatureOption()
    {
        var option = LengthDelimitedField(12, []);
        var document = CreateDescriptorSetWithFeatureOption("message", "proto3", option);

        await AssertDescriptorOutcomeAsync(document, false, "protobuf.option");
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetRejectsLegacyEncodedFeatureSets(string scope)
    {
        var featureNumber = DescriptorFeatureNumber(scope);
        foreach (var syntax in new string?[] { "proto2", "proto3", "", null })
        {
            foreach (var contents in new byte[][] { [], VarintField(1, 1) })
            {
                var options = LengthDelimitedField(featureNumber, contents);
                var document = CreateDescriptorSetWithFeatureOption(scope, syntax, options);
                var code = IsProtoThreeExtensionFeatureFixture(scope, syntax)
                    ? "protobuf.extension" : "protobuf.option";
                await AssertDescriptorOutcomeAsync(document, false, code);
            }
        }
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetRejectsUninterpretedFeatureOptionsInLegacyFiles(string scope)
    {
        var child = LengthDelimitedField(2,
            Concat(LengthDelimitedField(1, "field_presence"u8.ToArray()), VarintField(2, 0)));
        foreach (var syntax in new string?[] { "proto2", "proto3", "", null })
        {
            foreach (var options in new byte[][]
            {
                DescriptorUninterpretedOption("features", false, "EXPLICIT"),
                DescriptorUninterpretedOption("features", false, "EXPLICIT", child)
            })
            {
                var document = CreateDescriptorSetWithFeatureOption(scope, syntax, options);
                var code = IsProtoThreeExtensionFeatureFixture(scope, syntax)
                    ? "protobuf.extension" : "protobuf.option";
                await AssertDescriptorOutcomeAsync(document, false, code);
            }
        }
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetPreservesOtherUninterpretedOptionsAtFeatureScopes(string scope)
    {
        foreach (var syntax in new string?[] { "proto2", "proto3", "", null })
        {
            foreach (var options in new byte[][]
            {
                [],
                DescriptorUninterpretedOption("features", true, "EXPLICIT"),
                DescriptorUninterpretedOption("features_extra", false, "EXPLICIT"),
                DescriptorOptionGroup(1000,
                    DescriptorOptionGroup(1001, LengthDelimitedField(DescriptorFeatureNumber(scope), [])))
            })
            {
                var document = CreateDescriptorSetWithFeatureOption(scope, syntax, options);
                var valid = !IsProtoThreeExtensionFeatureFixture(scope, syntax);
                await AssertDescriptorOutcomeAsync(document, valid, "protobuf.extension");
            }
        }
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetRejectsMalformedFeatureOptionWire(string scope)
    {
        var featureNumber = DescriptorFeatureNumber(scope);
        foreach (var options in new byte[][]
        {
            LengthDelimitedField(featureNumber, [0]),
            LengthDelimitedField(featureNumber, [8, 0x80])
        })
        {
            var document = CreateDescriptorSetWithFeatureOption(scope, "proto2", options);
            await AssertDescriptorOutcomeAsync(document, false, "descriptor.wire");
        }

        var unknownFeatureWire = CreateDescriptorSetWithFeatureOption(scope, "proto2", VarintField(featureNumber, 1));
        await AssertDescriptorOutcomeAsync(unknownFeatureWire, true);
        var wrongOptionsWire = CreateDescriptorSetWithFeatureOption(scope, "proto2", [],
            malformedOptionsWire: true);
        await AssertDescriptorOutcomeAsync(wrongOptionsWire, true);
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetRejectsMalformedGroupsInFeatureOptions(string scope)
    {
        foreach (var options in new byte[][]
        {
            DescriptorWireTag(1000, 3),
            Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1001, 4)),
            DescriptorWireTag(1000, 4),
            Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1001, 3),
                DescriptorWireTag(1000, 4), DescriptorWireTag(1001, 4)),
            LengthDelimitedField(DescriptorFeatureNumber(scope),
                Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1001, 4))),
            LengthDelimitedField(999, DescriptorWireTag(1000, 4)),
            LengthDelimitedField(999, LengthDelimitedField(2, DescriptorWireTag(1000, 4)))
        })
        {
            var document = CreateDescriptorSetWithFeatureOption(scope, "proto2", options);
            await AssertDescriptorOutcomeAsync(document, false, "descriptor.wire");
        }
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetPreservesGroupsWithinUninterpretedOptions(string scope)
    {
        var group = DescriptorOptionGroup(1000, DescriptorOptionGroup(1001, VarintField(1, 1)));
        var name = Concat(LengthDelimitedField(1, "other"u8.ToArray()), VarintField(2, 0), group);
        var option = LengthDelimitedField(999,
            Concat(LengthDelimitedField(2, name), LengthDelimitedField(3, "value"u8.ToArray()), group));
        var document = CreateDescriptorSetWithFeatureOption(scope, "proto2", option);

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    [Arguments("name")]
    [Arguments("identifier")]
    [Arguments("name_part")]
    [Arguments("is_extension")]
    public async Task GrpcDescriptorSetSkipsUnknownTagsWithinUninterpretedOptions(string scenario)
    {
        var part = Concat(
            LengthDelimitedField(1, "other"u8.ToArray()),
            VarintField(2, 0),
            scenario == "name_part" ? VarintField(1, 1) :
                scenario == "is_extension" ? LengthDelimitedField(2, [0xff]) : []);
        var option = LengthDelimitedField(999, Concat(
            LengthDelimitedField(2, part),
            LengthDelimitedField(3, "value"u8.ToArray()),
            scenario == "name" ? VarintField(2, 1) :
                scenario == "identifier" ? VarintField(3, 1) : []));

        var document = CreateDescriptorSetWithFeatureOption("file", "proto2", option);
        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    [Arguments("name_part")]
    [Arguments("is_extension")]
    public async Task GrpcDescriptorSetRequiresRecognizedUninterpretedOptionNameTags(string missing)
    {
        var part = missing == "name_part"
            ? Concat(VarintField(1, 1), VarintField(2, 0))
            : Concat(LengthDelimitedField(1, "other"u8.ToArray()), LengthDelimitedField(2, [1]));
        var option = LengthDelimitedField(999, LengthDelimitedField(2, part));
        var document = CreateDescriptorSetWithFeatureOption("file", "proto2", option);

        await AssertDescriptorOutcomeAsync(document, false, "descriptor.option");
    }

    [Test]
    [Arguments("set")]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("reserved_range")]
    [Arguments("enum_reserved_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetSkipsUnknownGroupsInParsedMessages(string scope)
    {
        foreach (var group in new byte[][]
        {
            DescriptorOptionGroup(1000, []),
            DescriptorOptionGroup(1000, Concat(
                VarintField(1, 150),
                DescriptorWireTag(2, 1), new byte[8],
                LengthDelimitedField(3, "payload"u8.ToArray()),
                DescriptorOptionGroup(1001, Concat(VarintField(4, 1), DescriptorWireTag(5, 5), new byte[4]))))
        })
        {
            await AssertDescriptorOutcomeAsync(CreateDescriptorSetWithInjectedField(scope, group), true);
        }
    }

    [Test]
    [Arguments("set")]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("reserved_range")]
    [Arguments("enum_reserved_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetRejectsMalformedUnknownGroupsInParsedMessages(string scope)
    {
        foreach (var group in new byte[][]
        {
            DescriptorWireTag(1000, 3),
            Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1001, 4)),
            DescriptorWireTag(1000, 4),
            Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1001, 3),
                DescriptorWireTag(1000, 4), DescriptorWireTag(1001, 4)),
            Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1, 6), DescriptorWireTag(1000, 4))
        })
        {
            await AssertDescriptorOutcomeAsync(CreateDescriptorSetWithInjectedField(scope, group),
                false, "descriptor.wire");
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(5)]
    public async Task GrpcDescriptorSetRejectsTruncatedUnknownGroupPayloads(int wire)
    {
        byte[] partial = wire switch
        {
            0 => [0x80],
            1 or 5 => [0],
            2 => [3, 0],
            _ => throw new InvalidOperationException("Unexpected wire type.")
        };
        var group = Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1, wire), partial);

        await AssertDescriptorOutcomeAsync(CreateDescriptorSetWithInjectedField("field", group),
            false, "descriptor.wire");
    }

    [Test]
    [Arguments("set")]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("reserved_range")]
    [Arguments("enum_reserved_range")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetSkipsUnknownTagsWithKnownFieldNumbers(string scope)
    {
        var wrongScalarWire = scope is "extension_range" or "reserved_range" or "enum_reserved_range"
            ? LengthDelimitedField(1, [1])
            : VarintField(1, 1);
        foreach (var unknown in new byte[][]
        {
            wrongScalarWire,
            Concat(DescriptorWireTag(1, 1), new byte[8]),
            DescriptorOptionGroup(1, []),
            Concat(DescriptorWireTag(1, 5), new byte[4])
        })
        {
            await AssertDescriptorOutcomeAsync(CreateDescriptorSetWithInjectedField(scope, unknown), true);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(5)]
    public async Task GrpcDescriptorSetRejectsTruncatedUnknownTagsWithKnownFieldNumbers(int wire)
    {
        byte[] partial = wire switch
        {
            0 => [0x80],
            1 or 5 => [0],
            2 => [3, 0],
            _ => throw new InvalidOperationException("Unexpected wire type.")
        };
        var field = wire == 2 ? 3 : 1;
        var scope = wire == 2 ? "field" : "message";
        var unknown = Concat(DescriptorWireTag(field, wire), partial);

        await AssertDescriptorOutcomeAsync(CreateDescriptorSetWithInjectedField(scope, unknown),
            false, "descriptor.wire");
    }

    [Test]
    [Arguments("missing_end")]
    [Arguments("mismatched_end")]
    [Arguments("stray_end")]
    public async Task GrpcDescriptorSetRejectsMalformedGroupTagsWithKnownFieldNumbers(string scenario)
    {
        var group = scenario switch
        {
            "missing_end" => DescriptorWireTag(1, 3),
            "mismatched_end" => Concat(DescriptorWireTag(1, 3), DescriptorWireTag(2, 4)),
            "stray_end" => DescriptorWireTag(1, 4),
            _ => throw new InvalidOperationException("Unexpected group scenario.")
        };

        await AssertDescriptorOutcomeAsync(CreateDescriptorSetWithInjectedField("message", group),
            false, "descriptor.wire");
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("reserved_range")]
    [Arguments("enum_reserved_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetMatchesInspectedFieldsByTheirCompleteTags(string scope)
    {
        (int Field, int Wire)[] fields = scope switch
        {
            "file" => [(1, 0), (2, 0), (3, 0), (4, 0), (5, 0), (6, 0), (7, 0), (8, 0),
                (10, 5), (11, 5), (12, 0), (14, 2), (15, 0)],
            "message" => [(1, 0), (2, 0), (3, 0), (4, 0), (5, 0), (6, 0), (7, 0), (8, 0),
                (9, 0), (10, 0)],
            "field" => [(1, 0), (2, 0), (3, 2), (4, 2), (5, 2), (6, 0), (7, 0), (8, 0),
                (9, 2), (17, 2)],
            "oneof" => [(1, 0), (2, 0)],
            "enum" => [(1, 0), (2, 0), (3, 0), (4, 0), (5, 0)],
            "enum_value" => [(1, 0), (2, 2), (3, 0)],
            "extension_range" => [(1, 2), (2, 2), (3, 0)],
            "reserved_range" or "enum_reserved_range" => [(1, 2), (2, 2)],
            "file_extension" or "message_extension" => [(8, 0)],
            "service" => [(1, 0), (2, 0), (3, 0)],
            "method" => [(1, 0), (2, 0), (3, 0), (4, 0), (5, 2), (6, 2)],
            _ => throw new InvalidOperationException("Unexpected descriptor tag scope.")
        };
        foreach (var (field, wire) in fields)
        {
            var unknown = wire switch
            {
                0 => VarintField(field, 1),
                2 => LengthDelimitedField(field, [1]),
                5 => Concat(DescriptorWireTag(field, 5), new byte[4]),
                _ => throw new InvalidOperationException("Unexpected wire type.")
            };
            await AssertDescriptorOutcomeAsync(CreateDescriptorSetWithInjectedField(scope, unknown), true);
        }
    }

    [Test]
    [Arguments(5)]
    [Arguments(6)]
    public async Task GrpcDescriptorSetKeepsStreamingValuesWhenUnknownTagFollows(int field)
    {
        var document = CreateDescriptorSet(clientStreaming: true, serverStreaming: true,
            additionalSelectedMethodField: LengthDelimitedField(field, [0xff]));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.ClientStreaming).IsTrue();
        await Assert.That(selection.GrpcOperation.ServerStreaming).IsTrue();
    }

    [Test]
    [Arguments(10)]
    [Arguments(11)]
    [Arguments(15)]
    public async Task GrpcDescriptorSetSkipsGroupsWithUnrecognizedImportFieldWireTypes(int field)
    {
        var group = DescriptorOptionGroup(field, VarintField(1, 1));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(additionalFileField: group), true);
    }

    [Test]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetChecksUnknownGroupsInUnselectedDeclarations(string scope)
    {
        var group = DescriptorOptionGroup(1000, VarintField(1, 1));
        var malformed = Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1001, 4));

        await AssertDescriptorOutcomeAsync(
            CreateDescriptorSetWithInjectedField(scope, group, unselected: true), true);
        await AssertDescriptorOutcomeAsync(
            CreateDescriptorSetWithInjectedField(scope, malformed, unselected: true), false, "descriptor.wire");
    }

    [Test]
    [Arguments(false, 1)]
    [Arguments(true, 1)]
    [Arguments(false, 1000)]
    [Arguments(true, 1000)]
    public async Task GrpcDescriptorSetChecksUnknownGroupsInSuppliedFiles(bool valid, int field)
    {
        var group = valid
            ? DescriptorOptionGroup(field, VarintField(1, 1))
            : Concat(DescriptorWireTag(field, 3), DescriptorWireTag(field + 1, 4));
        var supplied = CreateDescriptorSetWithInjectedField("file", group,
            fileName: "types.proto", package: "external");
        var document = Concat(CreateDescriptorSet(dependency: "types.proto"), supplied);

        await AssertDescriptorOutcomeAsync(document, valid, "descriptor.wire");
    }

    [Test]
    [Arguments(false, 1)]
    [Arguments(true, 1)]
    [Arguments(false, 1000)]
    [Arguments(true, 1000)]
    public async Task GrpcDescriptorSetChecksUnknownGroupsInAuthorizedDependencies(bool valid, int field)
    {
        var group = valid
            ? DescriptorOptionGroup(field, VarintField(1, 1))
            : Concat(DescriptorWireTag(field, 3), DescriptorWireTag(field + 1, 4));
        var dependency = CreateDescriptorSetWithInjectedField("file", group,
            fileName: "types.proto", package: "external");
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var origin = new Uri("https://example.test/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = origin,
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(valid
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.Diagnostic).IsNull();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
            await Assert.That(selection.GrpcOperation.ResponseType).IsEqualTo("sample.Response");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.wire");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.wire");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"]))
            .IsTrue();
    }

    [Test]
    [Arguments(7, DocumentValidationStatus.Indeterminate)]
    [Arguments(8, DocumentValidationStatus.Valid)]
    public async Task GrpcDescriptorSetUnknownGroupsRespectTheDepthBudget(
        int maxDepth, DocumentValidationStatus expected)
    {
        var group = VarintField(1, 1);
        for (var index = 0; index < 7; index++)
        {
            group = DescriptorOptionGroup(1000, group);
        }
        var document = CreateDescriptorSetWithInjectedField("set", group);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxDepth = maxDepth });

        await Assert.That(validation.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("limit.depth");
            await Assert.That(validation.Diagnostics.Single().Path).IsEqualTo("$");
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
        }
    }

    [Test]
    public async Task GrpcDescriptorSetUnknownGroupsConsumeNodeAndWorkBudgets()
    {
        var group = DescriptorOptionGroup(1000,
            DescriptorOptionGroup(1001, DescriptorOptionGroup(1002, VarintField(1, 1))));
        var document = CreateDescriptorSetWithInjectedField("set", group);
        var validator = new BuiltInDocumentValidator();
        var nodes = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxNodes = 2 });
        var work = await validator.ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxWork = document.Length + 4 });

        await Assert.That(nodes.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodes.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(nodes.Diagnostics.Single().Path).IsEqualTo("$");
        await Assert.That(work.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(work.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(work.Diagnostics.Single().Path).IsEqualTo("$");

        var nodeLower = 3;
        var nodeUpper = 1000;
        while (nodeLower < nodeUpper)
        {
            var limit = nodeLower + (nodeUpper - nodeLower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxNodes = limit });
            if (result.Status == DocumentValidationStatus.Valid)
            {
                nodeUpper = limit;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
                nodeLower = limit + 1;
            }
        }
        var beforeNodes = await validator.ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxNodes = nodeLower - 1 });
        var atNodes = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxNodes = nodeLower });
        await Assert.That(beforeNodes.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(beforeNodes.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(atNodes.Status).IsEqualTo(DocumentValidationStatus.Valid);

        long workLower = document.Length + 4;
        long workUpper = 100000;
        while (workLower < workUpper)
        {
            var limit = workLower + (workUpper - workLower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = limit });
            if (result.Status == DocumentValidationStatus.Valid)
            {
                workUpper = limit;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                workLower = limit + 1;
            }
        }
        var beforeWork = await validator.ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxWork = workLower - 1 });
        var atWork = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = workLower });
        await Assert.That(beforeWork.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(beforeWork.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(atWork.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    [Arguments("encoded_encoded")]
    [Arguments("uninterpreted_uninterpreted")]
    [Arguments("encoded_uninterpreted")]
    [Arguments("uninterpreted_encoded")]
    public async Task GrpcDescriptorSetChecksRepeatedAndMixedFeatureOptions(string scenario)
    {
        var encoded = LengthDelimitedField(7, LengthDelimitedField(12, []));
        var uninterpreted = LengthDelimitedField(7, DescriptorUninterpretedOption("features", false, "EXPLICIT"));
        byte[][] options = scenario switch
        {
            "encoded_encoded" => [encoded, encoded],
            "uninterpreted_uninterpreted" => [uninterpreted, uninterpreted],
            "encoded_uninterpreted" => [encoded, uninterpreted],
            "uninterpreted_encoded" => [uninterpreted, encoded],
            _ => throw new InvalidOperationException("Unexpected feature-option combination.")
        };
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", options));

        await AssertDescriptorOutcomeAsync(document, false, "protobuf.option");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksRootFeatureOptionsBeforeResolvingDependencies(bool uninterpreted)
    {
        var option = uninterpreted
            ? DescriptorUninterpretedOption("features", false, "EXPLICIT")
            : LengthDelimitedField(12, []);
        var document = CreateDescriptorSet(dependency: "types.proto",
            requestMessage: DescriptorMessage("Request", LengthDelimitedField(7, option)));
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"),
            new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.option");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.option");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetChecksFeaturesInSuppliedFiles(string scope)
    {
        foreach (var uninterpreted in new[] { false, true })
        {
            var options = uninterpreted
                ? DescriptorUninterpretedOption("features", false, "EXPLICIT")
                : LengthDelimitedField(DescriptorFeatureNumber(scope), []);
            var supplied = CreateDescriptorSetWithFeatureOption(scope, "proto2", options,
                fileName: "types.proto", package: "external");
            var document = Concat(CreateDescriptorSet(dependency: "types.proto"), supplied);

            await AssertDescriptorOutcomeAsync(document, false, "protobuf.option");
        }
    }

    [Test]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetChecksFeaturesInUnselectedDeclarations(string scope)
    {
        foreach (var uninterpreted in new[] { false, true })
        {
            var options = uninterpreted
                ? DescriptorUninterpretedOption("features", false, "EXPLICIT")
                : LengthDelimitedField(DescriptorFeatureNumber(scope), []);
            var document = CreateDescriptorSetWithFeatureOption(scope, "proto2", options, unselected: true);
            await AssertDescriptorOutcomeAsync(document, false, "protobuf.option");
        }
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetChecksFeaturesInAuthorizedDependencies(string scope)
    {
        foreach (var uninterpreted in new[] { false, true })
        {
            var options = uninterpreted
                ? DescriptorUninterpretedOption("features", false, "EXPLICIT")
                : LengthDelimitedField(DescriptorFeatureNumber(scope), []);
            var dependency = CreateDescriptorSetWithFeatureOption(scope, "proto2", options,
                fileName: "types.proto", package: "external");
            var calls = new List<string>();
            ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
            }

            var document = CreateDescriptorSet(dependency: "types.proto");
            var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
            {
                DocumentUri = new Uri("https://example.test/api.desc"),
                ResolveReference = Resolve
            });
            var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
                "application/octet-stream", document, Reference("sample.Users", "GetUser"),
                new Uri("https://example.test/api.desc"), Resolve);

            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.option");
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.option");
            await Assert.That(selection.GrpcOperation).IsNull();
            await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"]))
                .IsTrue();
        }
    }

    [Test]
    [Arguments("file")]
    [Arguments("message")]
    [Arguments("field")]
    [Arguments("oneof")]
    [Arguments("enum")]
    [Arguments("enum_value")]
    [Arguments("extension_range")]
    [Arguments("file_extension")]
    [Arguments("message_extension")]
    [Arguments("service")]
    [Arguments("method")]
    public async Task GrpcDescriptorSetLeavesEditionFeaturesUnchecked(string scope)
    {
        foreach (var options in new byte[][]
        {
            LengthDelimitedField(DescriptorFeatureNumber(scope), VarintField(1, 1)),
            DescriptorUninterpretedOption("features", false, "EXPLICIT")
        })
        {
            var document = CreateDescriptorSetWithFeatureOption(scope, "editions", options, edition: 123456);
            await AssertDescriptorUnsupportedAsync(document, "descriptor.edition");
        }
    }

    [Test]
    public async Task GrpcDescriptorSetChecksFeatureWireBeforeReportingUnsupportedEdition()
    {
        var malformed = LengthDelimitedField(12,
            Concat(DescriptorWireTag(1000, 3), DescriptorWireTag(1001, 4)));
        var document = CreateDescriptorSetWithFeatureOption("message", "editions", malformed, edition: 123456);

        await AssertDescriptorOutcomeAsync(document, false, "descriptor.wire");
    }

    [Test]
    [Arguments(5, DocumentValidationStatus.Indeterminate)]
    [Arguments(6, DocumentValidationStatus.Valid)]
    public async Task GrpcDescriptorSetOptionGroupsRespectTheDepthBudget(
        int maxDepth, DocumentValidationStatus expected)
    {
        var group = DescriptorOptionGroup(1000,
            DescriptorOptionGroup(1001, DescriptorOptionGroup(1002, VarintField(1, 1))));
        var document = CreateDescriptorSetWithFeatureOption("file", "proto3", group);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxDepth = maxDepth });

        await Assert.That(validation.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("limit.depth");
            await Assert.That(validation.Diagnostics.Single().Path).IsEqualTo("$/file/options");
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
        }
    }

    [Test]
    [Arguments(125, DocumentValidationStatus.Valid)]
    [Arguments(126, DocumentValidationStatus.Indeterminate)]
    public async Task GrpcDescriptorSetOptionGroupsRespectTheMaximumDepth(
        int groupCount, DocumentValidationStatus expected)
    {
        var group = VarintField(1, 1);
        for (var index = 0; index < groupCount; index++)
        {
            group = DescriptorOptionGroup(1000, group);
        }
        var document = CreateDescriptorSetWithFeatureOption("file", "proto3", group);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxDepth = 128 });

        await Assert.That(validation.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
        }
    }

    [Test]
    public async Task GrpcDescriptorSetOptionGroupsRespectTheInclusiveNodeBudget()
    {
        var group = DescriptorOptionGroup(1000,
            DescriptorOptionGroup(1001, DescriptorOptionGroup(1002, VarintField(1, 1))));
        var document = CreateDescriptorSetWithFeatureOption("file", "proto3", group);
        var validator = new BuiltInDocumentValidator();
        var insideGroup = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxNodes = 13 });
        await Assert.That(insideGroup.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(insideGroup.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(insideGroup.Diagnostics.Single().Path).IsEqualTo("$/file/options");

        var lower = 1;
        var upper = 1000;
        while (lower < upper)
        {
            var nodes = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxNodes = nodes });
            if (result.Status == DocumentValidationStatus.Valid)
            {
                upper = nodes;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
                lower = nodes + 1;
            }
        }

        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxNodes = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxNodes = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(at.Diagnostics).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetFeatureOptionChecksRespectTheInclusiveWorkBudget(bool uninterpreted)
    {
        var options = uninterpreted
            ? DescriptorUninterpretedOption("features", false, "EXPLICIT")
            : LengthDelimitedField(12, []);
        var document = CreateDescriptorSetWithFeatureOption("message", "proto3", options);
        var validator = new BuiltInDocumentValidator();
        var expectedStatus = DocumentValidationStatus.Invalid;
        var expectedCode = "protobuf.option";
        long lower = 1;
        long upper = 200000;
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == expectedStatus)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(expectedCode);
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }
        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo(uninterpreted
            ? "$/file/message_type/options/uninterpreted_option"
            : "$/file/message_type/options/features");
        await Assert.That(at.Status).IsEqualTo(expectedStatus);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo(expectedCode);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetRejectsEnumFeaturesInLegacySyntax(bool nonempty)
    {
        var features = LengthDelimitedField(7, nonempty ? VarintField(2, 1) : []);
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", DescriptorEnumValue("ZERO", 0),
            DescriptorEnumOptions(features)));
        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax,
                requestMessage: DescriptorMessage("Request", declaration));
            await AssertDescriptorOutcomeAsync(document, false, "protobuf.option");
        }
    }

    [Test]
    public async Task GrpcDescriptorSetLeavesEditionEnumSemanticsUnchecked()
    {
        var features = DescriptorEnumOptions(LengthDelimitedField(7, VarintField(2, 1)));
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("VALUE", 1), features));
        var document = CreateDescriptorSet(edition: 123456, syntax: "editions",
            requestMessage: DescriptorMessage("Request", declaration));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastSingularEnumNumber(bool validLast)
    {
        var value = DescriptorEnumValue("OTHER", validLast ? 0 : 1, VarintField(2, validLast ? 1UL : 0UL));
        var declaration = LengthDelimitedField(4,
            DescriptorEnumDeclaration("Status", DescriptorEnumValue("ZERO", 0), value));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, validLast, "protobuf.enum");
    }

    [Test]
    [Arguments("proto2", 0xffffffffUL, true)]
    [Arguments("proto3", 0xffffffffUL, false)]
    [Arguments("proto3", 0x100000000UL, true)]
    [Arguments("proto3", 0x100000001UL, false)]
    [Arguments("proto2", ulong.MaxValue, true)]
    [Arguments("proto3", ulong.MaxValue, false)]
    public async Task GrpcDescriptorSetDecodesEnumNumbersAsSignedInt32(string syntax, ulong encoded, bool valid)
    {
        var value = DescriptorEnumValue("VALUE", null, VarintField(2, encoded));
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", value));
        var document = CreateDescriptorSet(syntax: syntax, requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.enum");
    }

    [Test]
    [Arguments("clear", true)]
    [Arguments("start", false)]
    [Arguments("end", false)]
    [Arguments("after_end", true)]
    [Arguments("minimum", false)]
    [Arguments("after_minimum", true)]
    [Arguments("maximum", false)]
    [Arguments("before_maximum", true)]
    [Arguments("adjacent_ranges", true)]
    [Arguments("overlapping_ranges", false)]
    [Arguments("inverted_range", false)]
    [Arguments("implicit_zero_range", false)]
    [Arguments("negative_range", false)]
    [Arguments("reserved_name", false)]
    [Arguments("other_name", true)]
    [Arguments("duplicate_name", false)]
    [Arguments("empty_name", true)]
    [Arguments("non_identifier_name", true)]
    [Arguments("alias_reserved", false)]
    public async Task GrpcDescriptorSetChecksEnumReservations(string scenario, bool valid)
    {
        var zero = DescriptorEnumValue("ZERO", 0);
        byte[][] members = scenario switch
        {
            "clear" => [zero, DescriptorEnumValue("ONE", 1), DescriptorEnumRange(2, 3)],
            "start" => [zero, DescriptorEnumValue("ONE", 1), DescriptorEnumRange(1, 3)],
            "end" => [zero, DescriptorEnumValue("THREE", 3), DescriptorEnumRange(1, 3)],
            "after_end" => [zero, DescriptorEnumValue("FOUR", 4), DescriptorEnumRange(1, 3)],
            "minimum" => [zero, DescriptorEnumValue("MIN", int.MinValue), DescriptorEnumRange(int.MinValue, int.MinValue)],
            "after_minimum" => [zero, DescriptorEnumValue("MIN", int.MinValue + 1), DescriptorEnumRange(int.MinValue, int.MinValue)],
            "maximum" => [zero, DescriptorEnumValue("MAX", int.MaxValue), DescriptorEnumRange(int.MaxValue, int.MaxValue)],
            "before_maximum" => [zero, DescriptorEnumValue("MAX", int.MaxValue - 1), DescriptorEnumRange(int.MaxValue, int.MaxValue)],
            "adjacent_ranges" => [zero, DescriptorEnumRange(1, 1), DescriptorEnumRange(2, 2)],
            "overlapping_ranges" => [zero, DescriptorEnumRange(1, 2), DescriptorEnumRange(2, 3)],
            "inverted_range" => [zero, DescriptorEnumRange(2, 1)],
            "implicit_zero_range" => [zero, DescriptorEnumRange(null, null)],
            "negative_range" => [zero, DescriptorEnumValue("NEG", -2), DescriptorEnumRange(-5, -1)],
            "reserved_name" => [zero, LengthDelimitedField(5, "ZERO"u8.ToArray())],
            "other_name" => [zero, LengthDelimitedField(5, "OLD"u8.ToArray())],
            "duplicate_name" => [zero, LengthDelimitedField(5, "OLD"u8.ToArray()), LengthDelimitedField(5, "OLD"u8.ToArray())],
            "empty_name" => [zero, LengthDelimitedField(5, [])],
            "non_identifier_name" => [zero, LengthDelimitedField(5, "1invalid"u8.ToArray())],
            "alias_reserved" => [zero, DescriptorEnumValue("OTHER", 0), DescriptorEnumOptions(VarintField(2, 1)),
                DescriptorEnumRange(0, 0)],
            _ => throw new InvalidOperationException("Unexpected enum reservation scenario.")
        };
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", members));
        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax,
                requestMessage: DescriptorMessage("Request", declaration));
            await AssertDescriptorOutcomeAsync(document, valid, "protobuf.reserved");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastSingularEnumRangeBounds(bool reservedLast)
    {
        var range = LengthDelimitedField(4, Concat(
            VarintField(1, reservedLast ? 1UL : 3UL), VarintField(1, reservedLast ? 3UL : 1UL),
            VarintField(2, reservedLast ? 1UL : 3UL), VarintField(2, reservedLast ? 3UL : 1UL)));
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("ZERO", 0), DescriptorEnumValue("THREE", 3), range));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, !reservedLast, "protobuf.reserved");
    }

    [Test]
    public async Task GrpcDescriptorSetKeepsEnumReservationsWithinTheirDeclaration()
    {
        var first = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("ZERO", 0), DescriptorEnumRange(3, 3), LengthDelimitedField(5, "SHARED"u8.ToArray())));
        var second = LengthDelimitedField(4, DescriptorEnumDeclaration("Other",
            DescriptorEnumValue("OTHER_ZERO", 0), DescriptorEnumValue("SHARED", 3)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", first, second));

        await AssertDescriptorOutcomeAsync(document, true, "protobuf.reserved");
    }

    [Test]
    [Arguments("value_number")]
    [Arguments("options")]
    [Arguments("allow_alias")]
    [Arguments("range")]
    [Arguments("range_start")]
    [Arguments("range_end")]
    [Arguments("reserved_name")]
    public async Task GrpcDescriptorSetSkipsUnknownWireTypesForEnumFields(string scenario)
    {
        var zero = DescriptorEnumValue("ZERO", 0);
        byte[][] members = scenario switch
        {
            "value_number" => [DescriptorEnumValue("ZERO", 0, LengthDelimitedField(2, [1]))],
            "options" => [zero, VarintField(3, 1)],
            "allow_alias" => [zero, DescriptorEnumOptions(LengthDelimitedField(2, [1]))],
            "range" => [zero, VarintField(4, 1)],
            "range_start" => [zero, LengthDelimitedField(4, Concat(DescriptorRange(1, 2), LengthDelimitedField(1, [1])))],
            "range_end" => [zero, LengthDelimitedField(4, Concat(DescriptorRange(1, 2), LengthDelimitedField(2, [1])))],
            "reserved_name" => [zero, VarintField(5, 1)],
            _ => throw new InvalidOperationException("Unexpected enum wire scenario.")
        };
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", members));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    public async Task GrpcDescriptorSetKeepsEncodedEnumAliasOptionWhenUnknownTagFollows()
    {
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("ZERO", 0), DescriptorEnumValue("ALIAS", 0),
            DescriptorEnumOptions(VarintField(2, 1), LengthDelimitedField(2, [0xff]))));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsInvalidUtf8InEnumReservedNames()
    {
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status",
            DescriptorEnumValue("ZERO", 0), LengthDelimitedField(5, [0xff])));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));

        await AssertDescriptorOutcomeAsync(document, false, "descriptor.utf8");
    }

    [Test]
    [Arguments("nested")]
    [Arguments("unselected")]
    [Arguments("supplied")]
    public async Task GrpcDescriptorSetChecksEnumsInEverySuppliedMessageAndFile(string location)
    {
        var invalid = DescriptorEnumDeclaration("Status", DescriptorEnumValue("ZERO", 0), DescriptorEnumRange(0, 0));
        var declaration = LengthDelimitedField(4, invalid);
        var document = location switch
        {
            "nested" => CreateDescriptorSet(requestMessage: DescriptorMessage("Request",
                LengthDelimitedField(3, DescriptorMessage("Nested", declaration)))),
            "unselected" => CreateDescriptorSet(additionalMessage: DescriptorMessage("Unused", declaration)),
            "supplied" => Concat(CreateDescriptorSet(), LengthDelimitedField(1,
                DescriptorFile("other.proto", "other", LengthDelimitedField(5, invalid)))),
            _ => throw new InvalidOperationException("Unexpected enum location.")
        };

        await AssertDescriptorOutcomeAsync(document, false, "protobuf.reserved");
    }

    [Test]
    public async Task GrpcDescriptorSetChecksEnumsInAuthorizedDependencies()
    {
        var invalid = DescriptorEnumDeclaration("Status", DescriptorEnumValue("ZERO", 0), DescriptorEnumRange(0, 0));
        var dependency = DescriptorFile("types.proto", "external", LengthDelimitedField(5, invalid));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetEnumReservationChecksRespectTheInclusiveWorkBudget()
    {
        var members = new List<byte[]> { DescriptorEnumValue("ZERO", 0), DescriptorEnumValue("LAST", 226) };
        for (var index = 0; index < 64; index++)
        {
            members.Add(DescriptorEnumRange(100 + index * 2, 100 + index * 2));
        }
        var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", members.ToArray()));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 200000;
        var unlimited = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = upper });
        await Assert.That(unlimited.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(unlimited.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");

        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Invalid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }
        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/enum_type/value/number");
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
    }

    [Test]
    [Arguments("range")]
    [Arguments("value")]
    public async Task GrpcDescriptorSetChargesEachEnumReservationComparison(string kind)
    {
        static byte[] Document(string comparison, bool last)
        {
            var members = new List<byte[]> { DescriptorEnumValue("ZERO", 0) };
            if (comparison == "value")
            {
                members.Add(DescriptorEnumValue("VALUE", last ? 1126 : 1000));
            }
            for (var index = 0; index < 64; index++)
            {
                members.Add(DescriptorEnumRange(1000 + index * 2, 1000 + index * 2));
            }
            if (comparison == "range")
            {
                members.Add(DescriptorEnumRange(last ? 1126 : 1000, last ? 1126 : 1000));
            }
            var declaration = LengthDelimitedField(4, DescriptorEnumDeclaration("Status", members.ToArray()));
            return CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));
        }

        async Task<long> Threshold(byte[] document)
        {
            var validator = new BuiltInDocumentValidator();
            long lower = 1;
            long upper = 200000;
            var unlimited = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = upper });
            await Assert.That(unlimited.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(unlimited.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
            while (lower < upper)
            {
                var work = lower + (upper - lower) / 2;
                var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
                if (result.Status == DocumentValidationStatus.Invalid)
                {
                    await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
                    upper = work;
                }
                else
                {
                    await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                    await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                    lower = work + 1;
                }
            }
            return lower;
        }

        var first = await Threshold(Document(kind, false));
        var last = await Threshold(Document(kind, true));

        await Assert.That(last - first).IsEqualTo(63);
    }

    [Test]
    [Arguments("message", false, false)]
    [Arguments("message", false, true)]
    [Arguments("message", true, false)]
    [Arguments("message", true, true)]
    [Arguments("enum", false, false)]
    [Arguments("enum", false, true)]
    [Arguments("enum", true, false)]
    [Arguments("enum", true, true)]
    [Arguments("enum_value", false, false)]
    [Arguments("enum_value", false, true)]
    [Arguments("enum_value", true, false)]
    [Arguments("enum_value", true, true)]
    [Arguments("oneof", false, false)]
    [Arguments("oneof", false, true)]
    [Arguments("oneof", true, false)]
    [Arguments("oneof", true, true)]
    public async Task GrpcDescriptorSetChecksFieldNameCollisionsWithMessageSymbols(
        string kind, bool collides, bool declarationFirst)
    {
        var symbol = collides ? "Item" : "item";
        var declaration = kind switch
        {
            "message" => LengthDelimitedField(3, DescriptorMessage(symbol)),
            "enum" => LengthDelimitedField(4, DescriptorEnum(symbol, "ZERO")),
            "enum_value" => LengthDelimitedField(4, DescriptorEnum("Status", symbol)),
            "oneof" => LengthDelimitedField(8, DescriptorOneof(symbol)),
            _ => throw new InvalidOperationException("Unexpected declaration kind.")
        };
        var field = DescriptorField("Item", 1);
        var member = kind == "oneof" ? DescriptorOneofField("choice_value", 2, 0) : [];
        var request = DescriptorMessage("Request", declarationFirst ? declaration : field,
            declarationFirst ? field : declaration, member);
        var document = CreateDescriptorSet(requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(collides
            ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(collides
            ? ApiOperationResolutionStatus.Invalid : ApiOperationResolutionStatus.Selected);
        if (collides)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.duplicate");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
    }

    [Test]
    [Arguments("oneof_message")]
    [Arguments("oneof_enum")]
    [Arguments("oneof_enum_value")]
    [Arguments("oneof_oneof")]
    [Arguments("enum_values")]
    [Arguments("same_enum_values")]
    [Arguments("enum_type_value")]
    public async Task GrpcDescriptorSetRejectsOtherCollisionsInMessageScope(string kind)
    {
        var declarations = kind switch
        {
            "oneof_message" => new[] { LengthDelimitedField(8, DescriptorOneof("Item")),
                DescriptorOneofField("choice_value", 1, 0), LengthDelimitedField(3, DescriptorMessage("Item")) },
            "oneof_enum" => new[] { LengthDelimitedField(8, DescriptorOneof("Item")),
                DescriptorOneofField("choice_value", 1, 0), LengthDelimitedField(4, DescriptorEnum("Item", "ZERO")) },
            "oneof_enum_value" => new[] { LengthDelimitedField(8, DescriptorOneof("Item")),
                DescriptorOneofField("choice_value", 1, 0), LengthDelimitedField(4, DescriptorEnum("Status", "Item")) },
            "oneof_oneof" => new[] { LengthDelimitedField(8, DescriptorOneof("Item")),
                LengthDelimitedField(8, DescriptorOneof("Item")),
                DescriptorOneofField("first", 1, 0), DescriptorOneofField("second", 2, 1) },
            "enum_values" => new[] { LengthDelimitedField(4, DescriptorEnum("Status", "Item")),
                LengthDelimitedField(4, DescriptorEnum("Other", "Item")) },
            "same_enum_values" => new[] { LengthDelimitedField(4, DescriptorEnum("Status", "Item", "Item")) },
            "enum_type_value" => new[] { LengthDelimitedField(4, DescriptorEnum("Item", "ZERO")),
                LengthDelimitedField(4, DescriptorEnum("Other", "Item")) },
            _ => throw new InvalidOperationException("Unexpected declaration kinds.")
        };
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declarations));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetAllowsEnumValuesInSeparateMessageScopes()
    {
        var request = DescriptorMessage("Request", LengthDelimitedField(4, DescriptorEnum("Status", "ZERO")));
        var response = DescriptorMessage("Response", LengthDelimitedField(4, DescriptorEnum("Status", "ZERO")));
        var document = CreateDescriptorSet(requestMessage: request, responseMessage: response);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        await Assert.That(selection.GrpcOperation.ResponseType).IsEqualTo("sample.Response");
    }

    [Test]
    [Arguments("field", false)]
    [Arguments("field", true)]
    [Arguments("oneof", false)]
    [Arguments("oneof", true)]
    [Arguments("enum_value", false)]
    [Arguments("enum_value", true)]
    public async Task GrpcDescriptorSetNonTypeMembersDoNotShadowFieldTypeReferences(string kind, bool compound)
    {
        var member = kind switch
        {
            "field" => DescriptorField("Owner", 2),
            "oneof" => Concat(LengthDelimitedField(8, DescriptorOneof("Owner")),
                DescriptorOneofField("choice_value", 2, 0)),
            "enum_value" => LengthDelimitedField(4, DescriptorEnum("Status", "Owner")),
            _ => throw new InvalidOperationException("Unexpected member kind.")
        };
        var request = DescriptorMessage("Request", member,
            DescriptorField("value", 1, type: 11, typeName: compound ? "Owner.Child" : "Owner"));
        var owner = DescriptorMessage("Owner", LengthDelimitedField(3, DescriptorMessage("Child")));
        var document = CreateDescriptorSet(requestMessage: request, additionalMessage: owner);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
    }

    [Test]
    [Arguments("message")]
    [Arguments("enum")]
    [Arguments("service")]
    [Arguments("enum_value")]
    [Arguments("package")]
    public async Task GrpcDescriptorSetRejectsTopLevelEnumValueCollisions(string kind)
    {
        var value = kind switch
        {
            "message" => "Request",
            "enum" => "Role",
            "service" => "Users",
            "enum_value" => "ZERO",
            "package" => "zone",
            _ => throw new InvalidOperationException("Unexpected declaration kind.")
        };
        var extra = LengthDelimitedField(5, DescriptorEnum("Status", value));
        if (kind == "enum") { extra = Concat(extra, LengthDelimitedField(5, DescriptorEnum("Role", "OTHER"))); }
        if (kind == "enum_value") { extra = Concat(extra, LengthDelimitedField(5, DescriptorEnum("Other", "ZERO"))); }
        var other = kind == "package"
            ? LengthDelimitedField(1, DescriptorFile("other.proto", "sample.zone",
                LengthDelimitedField(4, DescriptorMessage("Other"))))
            : [];
        var document = Concat(CreateDescriptorSet(additionalFileField: extra), other);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetRejectsTopLevelEnumValueCollisionsAcrossFiles(bool imported)
    {
        var rootEnum = LengthDelimitedField(5, DescriptorEnum("Status", "ZERO"));
        var other = DescriptorFile("other.proto", "sample",
            LengthDelimitedField(5, DescriptorEnum("Other", "ZERO")));
        var document = Concat(CreateDescriptorSet(dependency: imported ? "other.proto" : null,
                additionalFileField: rootEnum), LengthDelimitedField(1, other));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksSymbolCollisionsInUnselectedAndNestedMessages(bool nested)
    {
        var invalid = DescriptorMessage(nested ? "Nested" : "Unused",
            DescriptorField("Item", 1), LengthDelimitedField(3, DescriptorMessage("Item")));
        var document = nested
            ? CreateDescriptorSet(requestMessage: DescriptorMessage("Request", LengthDelimitedField(3, invalid)))
            : CreateDescriptorSet(additionalMessage: invalid);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetChecksSymbolCollisionsInAuthorizedDependencies()
    {
        var dependency = DescriptorFile("types.proto", "external",
            LengthDelimitedField(4, DescriptorMessage("Unused", DescriptorField("Item", 1),
                LengthDelimitedField(4, DescriptorEnum("Status", "Item")))));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    [Arguments("oneof", "missing", "descriptor.identifier")]
    [Arguments("oneof", "empty", "descriptor.identifier")]
    [Arguments("oneof", "malformed", "descriptor.identifier")]
    [Arguments("oneof", "wire", "descriptor.identifier")]
    [Arguments("oneof", "utf8", "descriptor.utf8")]
    [Arguments("enum_value", "missing", "descriptor.identifier")]
    [Arguments("enum_value", "empty", "descriptor.identifier")]
    [Arguments("enum_value", "malformed", "descriptor.identifier")]
    [Arguments("enum_value", "wire", "descriptor.identifier")]
    [Arguments("enum_value", "utf8", "descriptor.utf8")]
    public async Task GrpcDescriptorSetRejectsMalformedMemberSymbolNames(
        string kind, string error, string expectedCode)
    {
        var name = error switch
        {
            "missing" => [],
            "empty" => LengthDelimitedField(1, []),
            "malformed" => LengthDelimitedField(1, "1invalid"u8.ToArray()),
            "wire" => VarintField(1, 1),
            "utf8" => LengthDelimitedField(1, [0xff]),
            _ => throw new InvalidOperationException("Unexpected name error.")
        };
        var declaration = kind == "oneof"
            ? LengthDelimitedField(8, name)
            : LengthDelimitedField(4, Concat(LengthDelimitedField(1, "Status"u8.ToArray()),
                LengthDelimitedField(2, name)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", declaration));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(expectedCode);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(expectedCode);
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("oneof", false)]
    [Arguments("oneof", true)]
    [Arguments("enum_value", false)]
    [Arguments("enum_value", true)]
    public async Task GrpcDescriptorSetUsesLastSingularMemberSymbolName(string kind, bool collidingLast)
    {
        var name = Concat(LengthDelimitedField(1, Encoding.UTF8.GetBytes(collidingLast ? "other" : "Item")),
            LengthDelimitedField(1, Encoding.UTF8.GetBytes(collidingLast ? "Item" : "other")));
        var declaration = kind == "oneof"
            ? LengthDelimitedField(8, name)
            : LengthDelimitedField(4, Concat(LengthDelimitedField(1, "Status"u8.ToArray()),
                LengthDelimitedField(2, Concat(name, VarintField(2, 0)))));
        var member = kind == "oneof" ? DescriptorOneofField("choice_value", 2, 0) : [];
        var document = CreateDescriptorSet(requestMessage:
            DescriptorMessage("Request", DescriptorField("Item", 1), declaration, member));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);

        await Assert.That(validation.Status).IsEqualTo(collidingLast
            ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Valid);
        if (collidingLast) { await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.duplicate"); }
        else { await Assert.That(validation.Diagnostics).IsEmpty(); }
    }

    [Test]
    [Arguments("oneof", 25088, DocumentValidationStatus.Indeterminate)]
    [Arguments("oneof", 34000, DocumentValidationStatus.Valid)]
    [Arguments("enum_value", 25088, DocumentValidationStatus.Indeterminate)]
    [Arguments("enum_value", 34000, DocumentValidationStatus.Valid)]
    public async Task GrpcDescriptorSetMemberNameRegistrationRespectsTheWorkBudget(
        string kind, long maxWork, DocumentValidationStatus expected)
    {
        var name = new string('a', 8192);
        var declaration = kind == "oneof"
            ? LengthDelimitedField(8, DescriptorOneof(name))
            : LengthDelimitedField(4, DescriptorEnum("Status", name));
        var member = kind == "oneof" ? DescriptorOneofField("choice_value", 1, 0) : [];
        var file = Concat(LengthDelimitedField(1, "api.proto"u8.ToArray()),
            LengthDelimitedField(4, DescriptorMessage("Request", declaration, member)),
            LengthDelimitedField(6, LengthDelimitedField(1, "Users"u8.ToArray())),
            LengthDelimitedField(12, "proto3"u8.ToArray()));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set",
            LengthDelimitedField(1, file), new() { MaxWork = maxWork });

        await Assert.That(validation.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(validation.Diagnostics.Single().Path).IsEqualTo(kind == "oneof"
                ? "$/file/message_type/oneof_decl" : "$/file/message_type/enum_type/value");
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
        }
    }

    [Test]
    [Arguments(80000, DocumentValidationStatus.Indeterminate)]
    [Arguments(400000, DocumentValidationStatus.Valid)]
    public async Task GrpcDescriptorSetNestedScopeRegistrationRespectsTheWorkBudget(
        long maxWork, DocumentValidationStatus expected)
    {
        var nested = DescriptorMessage(new string('a', 128));
        for (var depth = 1; depth < 40; depth++)
        {
            nested = DescriptorMessage(new string('a', 128), LengthDelimitedField(3, nested));
        }
        var document = CreateDescriptorSet(requestMessage:
            DescriptorMessage("Request", LengthDelimitedField(3, nested)));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxWork = maxWork });

        await Assert.That(validation.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(validation.Diagnostics.Single().Path.StartsWith(
                "$/file/message_type/nested_type", StringComparison.Ordinal)).IsTrue();
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
        }
    }

    [Test]
    [Arguments(null, 1, "descriptor.identifier")]
    [Arguments("", 1, "descriptor.identifier")]
    [Arguments("1value", 1, "descriptor.identifier")]
    [Arguments("field-name", 1, "descriptor.identifier")]
    [Arguments("\u00e9", 1, "descriptor.identifier")]
    [Arguments("value", null, "protobuf.tag")]
    public async Task GrpcDescriptorSetRejectsMissingOrMalformedFieldIdentity(
        string? name, int? number, string expectedCode)
    {
        var request = DescriptorMessage("Request", DescriptorField(name, number));
        var document = CreateDescriptorSet(requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(expectedCode);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(expectedCode);
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("proto2", null, DocumentValidationStatus.Valid)]
    [Arguments("proto2", 1, DocumentValidationStatus.Valid)]
    [Arguments("proto2", 2, DocumentValidationStatus.Valid)]
    [Arguments("proto2", 3, DocumentValidationStatus.Valid)]
    [Arguments("", 2, DocumentValidationStatus.Valid)]
    [Arguments("proto3", null, DocumentValidationStatus.Valid)]
    [Arguments("proto3", 1, DocumentValidationStatus.Valid)]
    [Arguments("proto3", 2, DocumentValidationStatus.Invalid)]
    [Arguments("proto3", 3, DocumentValidationStatus.Valid)]
    [Arguments("proto2", 0, DocumentValidationStatus.Unsupported)]
    [Arguments("proto2", -1, DocumentValidationStatus.Unsupported)]
    [Arguments("proto3", 4, DocumentValidationStatus.Unsupported)]
    public async Task GrpcDescriptorSetChecksFieldLabelsBySyntax(
        string syntax, int? label, DocumentValidationStatus expected)
    {
        var document = CreateDescriptorSet(syntax: syntax,
            requestMessage: DescriptorMessage("Request", DescriptorField("value", 1, label: label)));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(expected);
        await Assert.That(selection.Status).IsEqualTo(expected switch
        {
            DocumentValidationStatus.Valid => ApiOperationResolutionStatus.Selected,
            DocumentValidationStatus.Invalid => ApiOperationResolutionStatus.Invalid,
            DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
            _ => throw new InvalidOperationException("Unexpected expected status.")
        });
        if (expected == DocumentValidationStatus.Valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            var code = expected == DocumentValidationStatus.Unsupported ? "descriptor.field_label" : "protobuf.label";
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
            await Assert.That(selection.GrpcOperation).IsNull();
        }
    }

    [Test]
    [Arguments("proto2", null, null, DocumentValidationStatus.Valid)]
    [Arguments("proto3", null, null, DocumentValidationStatus.Valid)]
    [Arguments("proto3", 5, null, DocumentValidationStatus.Valid)]
    [Arguments("proto3", null, ".sample.Response", DocumentValidationStatus.Valid)]
    [Arguments("proto3", null, ".sample.Status", DocumentValidationStatus.Valid)]
    [Arguments("proto3", 11, ".sample.Response", DocumentValidationStatus.Valid)]
    [Arguments("proto3", 14, ".sample.Status", DocumentValidationStatus.Valid)]
    [Arguments("proto2", 10, ".sample.Response", DocumentValidationStatus.Valid)]
    [Arguments("", 10, ".sample.Response", DocumentValidationStatus.Valid)]
    [Arguments("proto3", 10, ".sample.Response", DocumentValidationStatus.Invalid)]
    [Arguments("proto3", 5, ".sample.Response", DocumentValidationStatus.Invalid)]
    [Arguments("proto3", 11, null, DocumentValidationStatus.Invalid)]
    [Arguments("proto3", 14, null, DocumentValidationStatus.Invalid)]
    [Arguments("proto3", 11, ".sample.Status", DocumentValidationStatus.Invalid)]
    [Arguments("proto3", 14, ".sample.Response", DocumentValidationStatus.Invalid)]
    [Arguments("proto3", 11, ".sample.Missing", DocumentValidationStatus.Invalid)]
    [Arguments("proto2", 0, null, DocumentValidationStatus.Unsupported)]
    [Arguments("proto2", -1, null, DocumentValidationStatus.Unsupported)]
    [Arguments("proto3", 19, null, DocumentValidationStatus.Unsupported)]
    public async Task GrpcDescriptorSetChecksFieldTypesAndTypeNames(
        string syntax, int? type, string? typeName, DocumentValidationStatus expected)
    {
        var status = LengthDelimitedField(5, Concat(LengthDelimitedField(1, "Status"u8.ToArray()),
            LengthDelimitedField(2, Concat(LengthDelimitedField(1, "ZERO"u8.ToArray()), VarintField(2, 0)))));
        var document = CreateDescriptorSet(syntax: syntax, additionalFileField: status,
            requestMessage: DescriptorMessage("Request", DescriptorField("value", 1, type: type, typeName: typeName)));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(expected);
        await Assert.That(selection.Status).IsEqualTo(expected switch
        {
            DocumentValidationStatus.Valid => ApiOperationResolutionStatus.Selected,
            DocumentValidationStatus.Invalid => ApiOperationResolutionStatus.Invalid,
            DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
            _ => throw new InvalidOperationException("Unexpected expected status.")
        });
        if (expected == DocumentValidationStatus.Valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            var code = expected == DocumentValidationStatus.Unsupported ? "descriptor.field_type" : "protobuf.type";
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
            await Assert.That(selection.GrpcOperation).IsNull();
        }
    }

    [Test]
    [Arguments("")]
    [Arguments(".sample.Request")]
    public async Task GrpcDescriptorSetRejectsExtendeesOnOrdinaryMessageFields(string extendee)
    {
        var document = CreateDescriptorSet(requestMessage:
            DescriptorMessage("Request", DescriptorField("value", 1, extendee: extendee)));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.extension");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("")]
    [Arguments(".")]
    [Arguments(".sample..Response")]
    [Arguments("1invalid")]
    public async Task GrpcDescriptorSetRejectsMalformedFieldTypeNames(string typeName)
    {
        var document = CreateDescriptorSet(requestMessage:
            DescriptorMessage("Request", DescriptorField("value", 1, type: 11, typeName: typeName)));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.type_name");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.type_name");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(2)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(6)]
    public async Task GrpcDescriptorSetSkipsUnknownWireTypesInFieldSemantics(int fieldNumber)
    {
        var unknown = fieldNumber is 2 or 6
            ? VarintField(fieldNumber, 1)
            : LengthDelimitedField(fieldNumber, [1]);
        var field = DescriptorField("value", 1, extraFields: [unknown]);
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    public async Task GrpcDescriptorSetChecksKnownFieldLabelAfterUnknownTag()
    {
        var field = DescriptorField("value", 1, label: 2, extraFields: [LengthDelimitedField(4, [1])]);
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));

        await AssertDescriptorOutcomeAsync(document, false, "protobuf.label");
    }

    [Test]
    [Arguments(2)]
    [Arguments(6)]
    public async Task GrpcDescriptorSetRejectsInvalidUtf8InFieldTypeNamesAndExtendees(int fieldNumber)
    {
        var field = LengthDelimitedField(2, Concat(LengthDelimitedField(1, "value"u8.ToArray()),
            VarintField(3, 1), LengthDelimitedField(fieldNumber, [0xff])));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.utf8");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.utf8");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetFieldTypesRespectNestedScopeOwners(bool absolute)
    {
        var outer = DescriptorMessage("Owner", LengthDelimitedField(3, DescriptorMessage("Child")));
        var request = DescriptorMessage("Request", LengthDelimitedField(3, DescriptorMessage("Owner")),
            DescriptorField("value", 1, type: 11,
                typeName: absolute ? ".sample.Owner.Child" : "Owner.Child"));
        var document = CreateDescriptorSet(requestMessage: request, additionalMessage: outer);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(absolute
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(absolute
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (absolute)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.type");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.type");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetFieldTypesRequirePublicTransitiveDependencies(bool isPublic)
    {
        var bridge = DescriptorFile("bridge.proto", "",
            LengthDelimitedField(3, "types.proto"u8.ToArray()),
            isPublic ? VarintField(10, 0) : []);
        var types = DescriptorFile("types.proto", "external",
            LengthDelimitedField(4, DescriptorMessage("Thing")));
        var document = Concat(
            CreateDescriptorSet(dependency: "bridge.proto", requestMessage:
                DescriptorMessage("Request", DescriptorField("value", 1, type: 11, typeName: ".external.Thing"))),
            LengthDelimitedField(1, bridge), LengthDelimitedField(1, types));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(isPublic
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(isPublic
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (isPublic)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.type");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.type");
        }
    }

    [Test]
    [Arguments("proto2", "proto2", null, true)]
    [Arguments("proto2", "proto3", 14, true)]
    [Arguments("proto3", "proto3", null, true)]
    [Arguments("proto3", "proto3", 14, true)]
    [Arguments("proto3", "proto2", null, false)]
    [Arguments("proto3", "proto2", 14, false)]
    public async Task GrpcDescriptorSetChecksImportedFieldEnumSyntax(
        string syntax, string enumSyntax, int? type, bool valid)
    {
        var enumeration = LengthDelimitedField(5, Concat(LengthDelimitedField(1, "Status"u8.ToArray()),
            LengthDelimitedField(2, Concat(LengthDelimitedField(1, "ZERO"u8.ToArray()), VarintField(2, 0)))));
        var dependency = Concat(
            LengthDelimitedField(1, "types.proto"u8.ToArray()),
            LengthDelimitedField(2, "external"u8.ToArray()),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes(enumSyntax)), enumeration);
        var document = Concat(CreateDescriptorSet(syntax: syntax, dependency: "types.proto", requestMessage:
                DescriptorMessage("Request", DescriptorField("value", 1, type: type, typeName: ".external.Status"))),
            LengthDelimitedField(1, dependency));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(valid
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.enum_syntax");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.enum_syntax");
        }
    }

    [Test]
    public async Task GrpcDescriptorSetChecksFieldTypesInAuthorizedDependencies()
    {
        var dependency = DescriptorFile("types.proto", "external",
            LengthDelimitedField(4, DescriptorMessage("Unused",
                DescriptorField("value", 1, type: 11, typeName: ".external.Missing"))));
        var dependencySet = LengthDelimitedField(1, dependency);
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependencySet);
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.type");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.type");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksTypeNamesInUnselectedAndNestedMessages(bool nested)
    {
        var invalid = DescriptorMessage(nested ? "Nested" : "Unused",
            DescriptorField("value", 1, type: 11, typeName: ".sample.Missing"));
        var document = nested
            ? CreateDescriptorSet(requestMessage: DescriptorMessage("Request", LengthDelimitedField(3, invalid)))
            : CreateDescriptorSet(additionalMessage: invalid);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.type");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.type");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(4, false)]
    [Arguments(4, true)]
    [Arguments(5, false)]
    [Arguments(5, true)]
    public async Task GrpcDescriptorSetReportsUnknownFieldEnumsEvenWhenKnownValuesArePresent(
        int fieldNumber, bool unknownLast)
    {
        var known = VarintField(fieldNumber, fieldNumber == 4 ? 1UL : 5UL);
        var unknown = VarintField(fieldNumber, ulong.MaxValue);
        var field = LengthDelimitedField(2, Concat(LengthDelimitedField(1, "value"u8.ToArray()),
            VarintField(3, 1), unknownLast ? known : unknown, unknownLast ? unknown : known));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));
        var code = fieldNumber == 4 ? "descriptor.field_label" : "descriptor.field_type";

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastKnownSingularFieldLabel(bool requiredLast)
    {
        var field = LengthDelimitedField(2, Concat(
            LengthDelimitedField(1, "value"u8.ToArray()), VarintField(3, 1),
            VarintField(4, requiredLast ? 1UL : 2UL), VarintField(4, requiredLast ? 2UL : 1UL),
            VarintField(5, 5)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);

        await Assert.That(validation.Status).IsEqualTo(requiredLast
            ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Valid);
        if (requiredLast) { await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.label"); }
        else { await Assert.That(validation.Diagnostics).IsEmpty(); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastKnownSingularFieldType(bool messageLast)
    {
        var field = LengthDelimitedField(2, Concat(
            LengthDelimitedField(1, "value"u8.ToArray()), VarintField(3, 1),
            VarintField(5, messageLast ? 5UL : 11UL), VarintField(5, messageLast ? 11UL : 5UL)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);

        await Assert.That(validation.Status).IsEqualTo(messageLast
            ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Valid);
        if (messageLast) { await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.type"); }
        else { await Assert.That(validation.Diagnostics).IsEmpty(); }
    }

    [Test]
    [Arguments(10000, DocumentValidationStatus.Indeterminate)]
    [Arguments(20000, DocumentValidationStatus.Valid)]
    public async Task GrpcDescriptorSetFieldTypeLookupRespectsTheWorkBudget(
        long maxWork, DocumentValidationStatus expected)
    {
        var package = string.Join(".", Enumerable.Repeat("p", 60));
        var types = DescriptorFile("types.proto", "", LengthDelimitedField(4, DescriptorMessage("Thing")));
        var document = Concat(CreateDescriptorSet(dependency: "types.proto", package: package,
                requestMessage: DescriptorMessage("Request",
                    DescriptorField("value", 1, type: 11, typeName: "Thing")),
                requestType: "." + package + ".Request", responseType: "." + package + ".Response"),
            LengthDelimitedField(1, types));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { MaxWork = maxWork });

        await Assert.That(validation.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(validation.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/field/type_name");
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
        }
    }

    [Test]
    public async Task GrpcDescriptorSetKeepsFieldIdentityScopedToEachMessage()
    {
        var nested = DescriptorMessage("Nested", DescriptorField("value", 1));
        var request = DescriptorMessage("Request", DescriptorField("value", 1),
            DescriptorField("Value", 2), LengthDelimitedField(3, nested));
        var response = DescriptorMessage("Response", DescriptorField("value", 1));
        var document = CreateDescriptorSet(requestMessage: request, responseMessage: response);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.ResponseType).IsEqualTo("sample.Response");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksFieldsInUnselectedAndNestedMessages(bool nested)
    {
        var invalid = DescriptorMessage(nested ? "Nested" : "Unused", DescriptorField("value", 19000));
        var request = nested
            ? DescriptorMessage("Request", LengthDelimitedField(3, invalid))
            : null;
        var document = CreateDescriptorSet(requestMessage: request, additionalMessage: nested ? null : invalid);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.tag");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.tag");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksFieldWireData(bool truncatedNumber)
    {
        var malformed = truncatedNumber
            ? new byte[] { 0x1a, 0x80 }
            : Concat(VarintField(1, 1), VarintField(3, 1));
        var malformedField = LengthDelimitedField(2, malformed);
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", malformedField));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(
            truncatedNumber ? "descriptor.wire" : "descriptor.identifier");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(
            truncatedNumber ? "descriptor.wire" : "descriptor.identifier");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsNegativeFieldNumbers()
    {
        var field = LengthDelimitedField(2, Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("value")),
            VarintField(3, ulong.MaxValue),
            VarintField(4, 1),
            VarintField(5, 5)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.tag");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.tag");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("positive", true)]
    [Arguments("maximum", true)]
    [Arguments("zero", false)]
    [Arguments("reserved", false)]
    [Arguments("negative", false)]
    [Arguments("too_large", false)]
    public async Task GrpcDescriptorSetChecksDecodedInt32FieldNumbers(string scenario, bool valid)
    {
        var number = scenario switch
        {
            "positive" => (1UL << 32) + 1,
            "maximum" => (1UL << 32) + 536870911,
            "zero" => 1UL << 32,
            "reserved" => (1UL << 32) + 19000,
            "negative" => (1UL << 32) + uint.MaxValue,
            "too_large" => (1UL << 32) + 536870912,
            _ => throw new InvalidOperationException("Unexpected field number scenario.")
        };
        var field = DescriptorField("value", null, extraFields: [VarintField(3, number)]);
        foreach (var syntax in new[] { "proto2", "proto3" })
        {
            var document = CreateDescriptorSet(syntax: syntax, requestMessage: DescriptorMessage("Request", field));
            await AssertDescriptorOutcomeAsync(document, valid, "protobuf.tag");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastDecodedInt32FieldNumber(bool invalidLast)
    {
        var numbers = invalidLast ? new[] { 1UL, ulong.MaxValue } : new[] { ulong.MaxValue, 1UL };
        var field = DescriptorField("value", null,
            extraFields: [.. numbers.Select(number => VarintField(3, number))]);
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));

        await AssertDescriptorOutcomeAsync(document, !invalidLast, "protobuf.tag");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task GrpcDescriptorSetChecksDecodedInt32NumbersInDependencies(bool acquired, bool valid)
    {
        var number = valid ? (1UL << 32) + 1 : ulong.MaxValue;
        var field = DescriptorField("value", null, extraFields: [VarintField(3, number)]);
        var dependency = LengthDelimitedField(1, DescriptorFile("types.proto", "external",
            LengthDelimitedField(4, DescriptorMessage("Unused", field))));
        var document = CreateDescriptorSet(dependency: "types.proto");
        if (!acquired)
        {
            await AssertDescriptorOutcomeAsync(Concat(document, dependency), valid, "protobuf.tag");
            return;
        }

        var validationCalls = new List<string>();
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new()
            {
                DocumentUri = new Uri("https://example.test/api.desc"),
                ResolveReference = (uri, _) =>
                {
                    validationCalls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
                }
            });
        var selectionCalls = new List<string>();
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"),
            new Uri("https://example.test/api.desc"), (uri, _) =>
            {
                selectionCalls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
            });

        await Assert.That(validationCalls.SequenceEqual(["https://example.test/types.proto"])).IsTrue();
        await Assert.That(selectionCalls.SequenceEqual(["https://example.test/types.proto"])).IsTrue();
        await Assert.That(validation.Status).IsEqualTo(valid
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.tag");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.tag");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetRejectsReservedFieldIdentity(bool reservedName)
    {
        var reservation = reservedName
            ? DescriptorReservedName("value")
            : DescriptorReservedRange(5, 6);
        var request = DescriptorMessage("Request", DescriptorField("value", 5), reservation);
        var document = CreateDescriptorSet(requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(null, 2)]
    [Arguments(1, null)]
    [Arguments(0, 1)]
    [Arguments(5, 5)]
    [Arguments(6, 5)]
    [Arguments(536870911, 536870913)]
    public async Task GrpcDescriptorSetRejectsInvalidReservedRangeShape(int? start, int? end)
    {
        var request = DescriptorMessage("Request", DescriptorReservedRange(start, end));
        var document = CreateDescriptorSet(requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetRejectsOverlappingReservedRanges(bool reverse)
    {
        var first = DescriptorReservedRange(1, 6);
        var second = DescriptorReservedRange(5, 9);
        var request = DescriptorMessage("Request", reverse ? second : first, reverse ? first : second);
        var document = CreateDescriptorSet(requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsDuplicateReservedNames()
    {
        var request = DescriptorMessage("Request",
            DescriptorReservedName("retired"), DescriptorReservedName("retired"));
        var document = CreateDescriptorSet(requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.reserved");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task GrpcDescriptorSetRejectsExtensionRangeConflicts(bool overlapsReservation, bool reverse)
    {
        var conflicting = overlapsReservation
            ? DescriptorReservedRange(5, 7)
            : DescriptorField("value", 5);
        var extension = DescriptorExtensionRange(4, 6);
        var request = DescriptorMessage("Request", reverse ? extension : conflicting, reverse ? conflicting : extension);
        var document = CreateDescriptorSet(requestMessage: request, syntax: "proto2");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(null, 2)]
    [Arguments(1, null)]
    [Arguments(0, 1)]
    [Arguments(5, 5)]
    [Arguments(6, 5)]
    public async Task GrpcDescriptorSetRejectsInvalidExtensionRangeShape(int? start, int? end)
    {
        var request = DescriptorMessage("Request", DescriptorExtensionRange(start, end));
        var document = CreateDescriptorSet(requestMessage: request, syntax: "proto2");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.extension");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsAnOrdinaryExtensionRangeAboveTheFieldLimit()
    {
        var request = DescriptorMessage("Request", DescriptorExtensionRange(536870912, 536870913));
        var document = CreateDescriptorSet(requestMessage: request, syntax: "proto2");

        await AssertDescriptorOutcomeAsync(document, false, "protobuf.extension");
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsExtensionRangesDeclaredByProtoThreeMessages()
    {
        var request = DescriptorMessage("Request", DescriptorExtensionRange(100, 200));
        var document = CreateDescriptorSet(requestMessage: request, syntax: "proto3");

        await AssertDescriptorOutcomeAsync(document, false, "protobuf.extension");
    }

    [Test]
    [Arguments(100, 200, 199, 201, false, false)]
    [Arguments(199, 201, 100, 200, false, false)]
    [Arguments(100, 200, 100, 200, false, false)]
    [Arguments(100, 300, 150, 200, false, false)]
    [Arguments(100, 200, 200, 300, false, true)]
    [Arguments(200, 300, 100, 200, false, true)]
    [Arguments(100, 101, 102, 103, false, true)]
    [Arguments(536870912, 536870920, 536870919, 536870930, true, false)]
    [Arguments(536870912, 536870920, 536870920, 536870930, true, true)]
    public async Task GrpcDescriptorSetChecksOverlappingExtensionRanges(
        int firstStart, int firstEnd, int secondStart, int secondEnd, bool messageSet, bool valid)
    {
        var members = new List<byte[]>
        {
            DescriptorExtensionRange(firstStart, firstEnd), DescriptorExtensionRange(secondStart, secondEnd)
        };
        if (messageSet) { members.Add(LengthDelimitedField(7, VarintField(1, 1))); }
        var request = DescriptorMessage("Request", members.ToArray());

        foreach (var syntax in new string?[] { "proto2", "", null })
        {
            await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: request, syntax: syntax),
                valid, "protobuf.extension");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksOverlappingExtensionRangesInUnselectedMessages(bool nested)
    {
        var target = DescriptorMessage("Unused",
            DescriptorExtensionRange(100, 200), DescriptorExtensionRange(199, 201));
        if (nested) { target = DescriptorMessage("Owner", LengthDelimitedField(3, target)); }
        var document = CreateDescriptorSet(syntax: "proto2", additionalMessage: target);

        await AssertDescriptorOutcomeAsync(document, false, "protobuf.extension");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksOverlappingExtensionRangesInSuppliedFiles(bool overlaps)
    {
        var target = DescriptorMessage("Unused",
            DescriptorExtensionRange(100, 200), DescriptorExtensionRange(overlaps ? 199 : 200, 201));
        var other = DescriptorProto2File("other.proto", "other", target);
        var document = Concat(CreateDescriptorSet(syntax: "proto3"), LengthDelimitedField(1, other));

        await AssertDescriptorOutcomeAsync(document, !overlaps, "protobuf.extension");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksOverlappingExtensionRangesInAcquiredFiles(bool overlaps)
    {
        var target = DescriptorMessage("Unused",
            DescriptorExtensionRange(100, 200), DescriptorExtensionRange(overlaps ? 199 : 200, 201));
        var dependency = DescriptorProto2File("types.proto", "external", target);
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto", syntax: "proto3");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(overlaps
            ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(overlaps
            ? ApiOperationResolutionStatus.Invalid : ApiOperationResolutionStatus.Selected);
        if (overlaps)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.extension");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsOverlappingRootRangesBeforeAcquiringDependencies()
    {
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var request = DescriptorMessage("Request",
            DescriptorExtensionRange(100, 200), DescriptorExtensionRange(199, 201));
        var document = CreateDescriptorSet(dependency: "types.proto", syntax: "proto2", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.extension");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task GrpcDescriptorSetChargesEachExtensionRangeComparison()
    {
        static byte[] Document(bool last)
        {
            var ranges = Enumerable.Range(0, 64)
                .Select(index => DescriptorExtensionRange(1000 + index * 2, 1001 + index * 2))
                .ToList();
            var start = last ? 1126 : 1000;
            ranges.Add(DescriptorExtensionRange(start, start + 1));
            return CreateDescriptorSet(syntax: "proto2", requestMessage: DescriptorMessage("Request", ranges.ToArray()));
        }

        async Task<long> Threshold(byte[] document)
        {
            var validator = new BuiltInDocumentValidator();
            long lower = 1;
            long upper = 200000;
            var unlimited = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = upper });
            await Assert.That(unlimited.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(unlimited.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
            while (lower < upper)
            {
                var work = lower + (upper - lower) / 2;
                var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
                if (result.Status == DocumentValidationStatus.Invalid)
                {
                    await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
                    upper = work;
                }
                else
                {
                    await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                    await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                    lower = work + 1;
                }
            }
            var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
            await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
            await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/extension_range");
            return lower;
        }

        var first = await Threshold(Document(false));
        var last = await Threshold(Document(true));

        await Assert.That(last - first).IsEqualTo(63);
    }

    [Test]
    public async Task GrpcDescriptorSetKeepsProtoThreeCustomOptionExtensionsSeparateFromRanges()
    {
        var extension = Concat(
            LengthDelimitedField(1, "custom_option"u8.ToArray()),
            LengthDelimitedField(2, ".google.protobuf.MessageOptions"u8.ToArray()),
            VarintField(3, 1000), VarintField(4, 1), VarintField(5, 9));
        var root = CreateDescriptorSet(syntax: "proto3",
            dependency: "google/protobuf/descriptor.proto", additionalFileField: LengthDelimitedField(7, extension));
        var target = DescriptorMessage("MessageOptions", DescriptorExtensionRange(1000, 2000));
        var dependency = DescriptorProto2File("google/protobuf/descriptor.proto", "google.protobuf", target);

        await AssertDescriptorOutcomeAsync(Concat(root, LengthDelimitedField(1, dependency)), true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksProtoThreeExtensionRangesInUnselectedMessages(bool nested)
    {
        var target = DescriptorMessage("Unused", DescriptorExtensionRange(100, 200));
        if (nested) { target = DescriptorMessage("Owner", LengthDelimitedField(3, target)); }
        var document = CreateDescriptorSet(syntax: "proto3", additionalMessage: target);

        await AssertDescriptorOutcomeAsync(document, false, "protobuf.extension");
    }

    [Test]
    [Arguments("proto2", "proto2", true)]
    [Arguments("proto2", "proto3", false)]
    [Arguments("proto3", "proto2", true)]
    [Arguments("proto3", "proto3", false)]
    public async Task GrpcDescriptorSetUsesEachSuppliedFilesSyntaxForExtensionRanges(
        string rootSyntax, string otherSyntax, bool valid)
    {
        var target = DescriptorMessage("Unused", DescriptorExtensionRange(100, 200));
        var other = otherSyntax == "proto2"
            ? DescriptorProto2File("other.proto", "other", target)
            : DescriptorFile("other.proto", "other", LengthDelimitedField(4, target));
        var document = Concat(CreateDescriptorSet(syntax: rootSyntax), LengthDelimitedField(1, other));

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.extension");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GrpcDescriptorSetUsesAcquiredFilesSyntaxForExtensionRanges(bool proto2Dependency)
    {
        var target = DescriptorMessage("Unused", DescriptorExtensionRange(100, 200));
        var dependency = proto2Dependency
            ? DescriptorProto2File("types.proto", "external", target)
            : DescriptorFile("types.proto", "external", LengthDelimitedField(4, target));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto",
            syntax: proto2Dependency ? "proto3" : "proto2");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(proto2Dependency
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(proto2Dependency
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (proto2Dependency)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.extension");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsRootProtoThreeRangesBeforeAcquiringDependencies()
    {
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var request = DescriptorMessage("Request", DescriptorExtensionRange(100, 200));
        var document = CreateDescriptorSet(dependency: "types.proto", syntax: "proto3", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.extension");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(1, 2, false, true)]
    [Arguments(536870911, 536870912, false, true)]
    [Arguments(536870911, 536870913, false, false)]
    [Arguments(536870912, 536870913, false, false)]
    [Arguments(1, int.MaxValue, false, false)]
    [Arguments(536870912, int.MaxValue, true, true)]
    [Arguments(int.MaxValue - 1, int.MaxValue, true, true)]
    public async Task GrpcDescriptorSetChecksExtensionRangeUpperBounds(
        int start, int end, bool messageSet, bool valid)
    {
        var members = new List<byte[]> { DescriptorExtensionRange(start, end) };
        if (messageSet) { members.Add(LengthDelimitedField(7, VarintField(1, 1))); }
        var request = DescriptorMessage("Request", members.ToArray());

        foreach (var syntax in new string?[] { "proto2", "", null })
        {
            await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: syntax, requestMessage: request),
                valid, "protobuf.extension");
        }
    }

    [Test]
    [Arguments(false, true, true)]
    [Arguments(true, false, false)]
    [Arguments(true, true, true)]
    [Arguments(false, false, false)]
    public async Task GrpcDescriptorSetUsesTheLastEncodedMessageSetOption(bool first, bool last, bool valid)
    {
        var firstOption = VarintField(1, first ? 1UL : 0UL);
        var lastOption = VarintField(1, last ? 1UL : 0UL);
        foreach (var split in new[] { false, true })
        {
            byte[][] options = split
                ? [LengthDelimitedField(7, firstOption), LengthDelimitedField(7, lastOption)]
                : [LengthDelimitedField(7, Concat(firstOption, lastOption))];
            var request = DescriptorMessage("Request",
                [DescriptorExtensionRange(536870912, 536870913), .. options]);

            await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
                valid, "protobuf.extension");
        }
    }

    [Test]
    [Arguments("true")]
    [Arguments("false")]
    [Arguments("false_high")]
    [Arguments("invalid")]
    [Arguments("missing_value")]
    [Arguments("numeric_value")]
    [Arguments("duplicate")]
    [Arguments("compound")]
    [Arguments("encoded_true_matches")]
    [Arguments("encoded_false_matches")]
    [Arguments("encoded_true_conflicts")]
    [Arguments("encoded_false_conflicts")]
    public async Task GrpcDescriptorSetInterpretsDirectUninterpretedMessageSetOptions(string scenario)
    {
        var identifier = scenario switch
        {
            "missing_value" or "numeric_value" => null,
            "invalid" => "yes",
            "false" or "false_high" or "encoded_false_matches" or "encoded_true_conflicts" => "false",
            _ => "true"
        };
        var option = DescriptorUninterpretedOption("message_set_wire_format", false, identifier,
            scenario == "compound"
                ? [LengthDelimitedField(2, Concat(LengthDelimitedField(1, "child"u8.ToArray()), VarintField(2, 0)))]
                : scenario == "numeric_value" ? [VarintField(4, 1)] : []);
        var options = new List<byte[]>();
        if (scenario is "encoded_true_matches" or "encoded_true_conflicts") { options.Add(VarintField(1, 1)); }
        if (scenario is "encoded_false_matches" or "encoded_false_conflicts") { options.Add(VarintField(1, 0)); }
        options.Add(option);
        if (scenario == "duplicate") { options.Add(option); }
        var small = scenario is "false" or "encoded_false_matches";
        var request = DescriptorMessage("Request",
            DescriptorExtensionRange(small ? 100 : 536870912, small ? 200 : 536870913),
            LengthDelimitedField(7, Concat(options.ToArray())));

        foreach (var syntax in new string?[] { "proto2", "", null })
        {
            var document = CreateDescriptorSet(syntax: syntax, requestMessage: request);
            if (scenario is "encoded_true_conflicts" or "encoded_false_conflicts")
            {
                await AssertDescriptorUnsupportedAsync(document, "descriptor.message_set_option");
            }
            else if (scenario is "invalid" or "missing_value" or "numeric_value" or "duplicate" or "compound")
            {
                await AssertDescriptorOutcomeAsync(document, false, "protobuf.option");
            }
            else if (scenario == "false_high")
            {
                await AssertDescriptorOutcomeAsync(document, false, "protobuf.extension");
            }
            else
            {
                await AssertDescriptorOutcomeAsync(document, true);
            }
        }
    }

    [Test]
    [Arguments(true, false, false, true)]
    [Arguments(false, true, true, true)]
    [Arguments(true, false, true, false)]
    [Arguments(false, true, false, false)]
    public async Task GrpcDescriptorSetComparesMessageSetOptionWithTheLastEncodedValue(
        bool first, bool last, bool interpreted, bool supported)
    {
        var request = DescriptorMessage("Request",
            DescriptorExtensionRange(100, 200),
            LengthDelimitedField(7, VarintField(1, first ? 1UL : 0UL)),
            LengthDelimitedField(7,
                DescriptorUninterpretedOption("message_set_wire_format", false, interpreted ? "true" : "false")),
            LengthDelimitedField(7, VarintField(1, last ? 1UL : 0UL)));
        var document = CreateDescriptorSet(syntax: "proto2", requestMessage: request);

        if (supported) { await AssertDescriptorOutcomeAsync(document, true); }
        else { await AssertDescriptorUnsupportedAsync(document, "descriptor.message_set_option"); }
    }

    [Test]
    [Arguments("other", false)]
    [Arguments("message_set_wire_format", true)]
    public async Task GrpcDescriptorSetDoesNotTreatOtherOptionsAsMessageSetOptions(string name, bool isExtension)
    {
        var request = DescriptorMessage("Request",
            DescriptorExtensionRange(536870912, 536870913),
            LengthDelimitedField(7, DescriptorUninterpretedOption(name, isExtension, "true")));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            false, "protobuf.extension");
    }

    [Test]
    [Arguments("missing_extension", "descriptor.option")]
    [Arguments("invalid_identifier_utf8", "descriptor.utf8")]
    public async Task GrpcDescriptorSetRejectsMalformedMessageSetOptionWire(string scenario, string code)
    {
        var option = scenario switch
        {
            "missing_extension" => DescriptorUninterpretedOption("message_set_wire_format", null, "true"),
            _ => DescriptorUninterpretedOption("message_set_wire_format", false, null,
                LengthDelimitedField(3, [0xff]))
        };
        var request = DescriptorMessage("Request", LengthDelimitedField(7, option));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request),
            false, code);
    }

    [Test]
    [Arguments("map")]
    [Arguments("message_set")]
    [Arguments("uninterpreted")]
    public async Task GrpcDescriptorSetSkipsUnknownWireTypesInMessageOptions(string scenario)
    {
        var option = scenario switch
        {
            "map" => Concat(VarintField(7, 0), LengthDelimitedField(7, [0xff])),
            "message_set" => Concat(VarintField(1, 0), LengthDelimitedField(1, [0xff])),
            "uninterpreted" => VarintField(999, 1),
            _ => throw new InvalidOperationException("Unexpected option wire scenario.")
        };
        var request = DescriptorMessage("Request", LengthDelimitedField(7, option));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request), true);
    }

    [Test]
    public async Task GrpcDescriptorSetKeepsEncodedMessageSetOptionWhenUnknownTagFollows()
    {
        var request = DescriptorMessage("Request",
            DescriptorExtensionRange(536870912, 536870913),
            LengthDelimitedField(7, Concat(VarintField(1, 1), LengthDelimitedField(1, [1]))));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: "proto2", requestMessage: request), true);
    }

    [Test]
    [Arguments("proto3", false, false)]
    [Arguments("proto3", false, true)]
    [Arguments("proto2", true, false)]
    [Arguments("proto2", true, true)]
    public async Task GrpcDescriptorSetRejectsInvalidMessageSetDeclarations(
        string syntax, bool hasField, bool uninterpreted)
    {
        var option = uninterpreted
            ? DescriptorUninterpretedOption("message_set_wire_format", false, "true")
            : VarintField(1, 1);
        var members = new List<byte[]> { LengthDelimitedField(7, option) };
        if (hasField) { members.Add(DescriptorField("value", 1)); }
        var request = DescriptorMessage("Request", members.ToArray());

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(syntax: syntax, requestMessage: request),
            false, "protobuf.message_set");
    }

    [Test]
    public async Task GrpcDescriptorSetAllowsOrdinaryProtoThreeMessagesWhenMessageSetIsFalse()
    {
        var request = DescriptorMessage("Request", DescriptorField("value", 1),
            LengthDelimitedField(7, VarintField(1, 0)));

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: request), true);
    }

    [Test]
    [Arguments("unselected", true)]
    [Arguments("unselected", false)]
    [Arguments("nested", true)]
    [Arguments("nested", false)]
    [Arguments("supplied", true)]
    [Arguments("supplied", false)]
    public async Task GrpcDescriptorSetChecksExtensionRangesAcrossSuppliedMessages(string location, bool valid)
    {
        var members = new List<byte[]> { DescriptorExtensionRange(536870912, 536870913) };
        if (valid)
        {
            members.Add(LengthDelimitedField(7,
                DescriptorUninterpretedOption("message_set_wire_format", false, "true")));
        }
        var target = DescriptorMessage("Unused", members.ToArray());
        var document = location switch
        {
            "unselected" => CreateDescriptorSet(syntax: "proto2", additionalMessage: target),
            "nested" => CreateDescriptorSet(syntax: "proto2",
                additionalMessage: DescriptorMessage("Owner", LengthDelimitedField(3, target))),
            "supplied" => Concat(CreateDescriptorSet(syntax: "proto2"),
                LengthDelimitedField(1, DescriptorProto2File("other.proto", "other", target))),
            _ => throw new InvalidOperationException("Unexpected extension-range location.")
        };

        await AssertDescriptorOutcomeAsync(document, valid, "protobuf.extension");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GrpcDescriptorSetChecksExtensionRangesInAuthorizedDependencies(bool valid)
    {
        var members = new List<byte[]> { DescriptorExtensionRange(536870912, 536870913) };
        if (valid) { members.Add(LengthDelimitedField(7, VarintField(1, 1))); }
        var dependency = DescriptorProto2File("types.proto", "external", DescriptorMessage("Unused", members.ToArray()));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependency));
        }

        var document = CreateDescriptorSet(dependency: "types.proto", syntax: "proto2");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);

        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.extension");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksRootExtensionRangesBeforeAcquiringDependencies(bool malformedOption)
    {
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var request = DescriptorMessage("Request",
            DescriptorExtensionRange(536870912, 536870913),
            LengthDelimitedField(7, malformedOption
                ? DescriptorUninterpretedOption("message_set_wire_format", false, "yes")
                : []));
        var document = CreateDescriptorSet(dependency: "types.proto", syntax: "proto2", requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"), Resolve);
        var code = malformedOption ? "protobuf.option" : "protobuf.extension";

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("proto2")]
    [Arguments("proto3")]
    public async Task GrpcDescriptorSetExtensionRangesRespectTheInclusiveWorkBudget(string syntax)
    {
        var request = syntax == "proto2"
            ? DescriptorMessage("Request", DescriptorExtensionRange(536870912, 536870913))
            : DescriptorMessage("Request", DescriptorExtensionRange(100, 200));
        var document = CreateDescriptorSet(syntax: syntax, requestMessage: request);
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 200000;
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Invalid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }
        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/extension_range");
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("protobuf.extension");
    }

    [Test]
    public async Task GrpcDescriptorSetDoesNotApplyExtensionRangeRulesToUnsupportedEditions()
    {
        var request = DescriptorMessage("Request", DescriptorExtensionRange(536870912, 536870913));
        var document = CreateDescriptorSet(edition: 123456, syntax: "editions", requestMessage: request);

        await AssertDescriptorUnsupportedAsync(document, "descriptor.edition");
    }

    [Test]
    public async Task GrpcDescriptorSetKeepsReservationsScopedWithExclusiveRangeEnds()
    {
        var nested = DescriptorMessage("Nested", DescriptorField("retired", 2));
        var request = DescriptorMessage("Request",
            DescriptorField("before", 1), DescriptorField("after", 5), DescriptorField("Retired", 6),
            DescriptorReservedRange(2, 4), DescriptorReservedRange(4, 5),
            DescriptorReservedName("retired"), LengthDelimitedField(3, nested));
        var response = DescriptorMessage("Response", DescriptorField("retired", 2));
        var document = CreateDescriptorSet(requestMessage: request, responseMessage: response);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
    }

    [Test]
    [Arguments(19000, 20000)]
    [Arguments(536870911, 536870912)]
    public async Task GrpcDescriptorSetAcceptsValidReservedRangeBoundaries(int start, int end)
    {
        var request = DescriptorMessage("Request", DescriptorField("value", 1), DescriptorReservedRange(start, end));
        var document = CreateDescriptorSet(requestMessage: request);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
    }

    [Test]
    public async Task GrpcDescriptorSetAllowsAdjacentExtensionAndReservedRanges()
    {
        var request = DescriptorMessage("Request",
            DescriptorField("before", 1), DescriptorField("after", 6),
            DescriptorReservedRange(2, 4), DescriptorExtensionRange(4, 6));
        var document = CreateDescriptorSet(requestMessage: request, syntax: "proto2");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
    }

    [Test]
    public async Task GrpcDescriptorSetAcceptsMessageSetExtensionRangesAboveOrdinaryFieldLimits()
    {
        var messageSetOptions = LengthDelimitedField(7, VarintField(1, 1));
        var request = DescriptorMessage("Request", messageSetOptions,
            DescriptorExtensionRange(536870912, int.MaxValue));
        var document = CreateDescriptorSet(requestMessage: request, syntax: "proto2");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
    }

    [Test]
    public async Task GrpcDescriptorSetChecksReservationsInUnselectedMessages()
    {
        var unused = DescriptorMessage("Unused", DescriptorField("value", 1), DescriptorReservedName("value"));
        var document = CreateDescriptorSet(additionalMessage: unused);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.reserved");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksRangeWireData(bool extension)
    {
        var malformed = LengthDelimitedField(extension ? 5 : 9, new byte[] { 0x08, 0x80 });
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", malformed), syntax: "proto2");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.wire");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.wire");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksDecodedInt32RangeEndpoints(bool extension)
    {
        var cases = new (ulong Start, ulong End, bool Valid)[]
        {
            ((1UL << 32) + 2, (2UL << 32) + 3, true),
            (1UL << 32, 3, false),
            (ulong.MaxValue, 3, false),
            (2, (1UL << 32) + 2, false),
            (2, (1UL << 32) + 536870913, false)
        };
        foreach (var (start, end, valid) in cases)
        {
            var range = LengthDelimitedField(extension ? 5 : 9,
                Concat(VarintField(1, start), VarintField(2, end)));
            var document = CreateDescriptorSet(syntax: "proto2",
                requestMessage: DescriptorMessage("Request", range));
            await AssertDescriptorOutcomeAsync(document, valid,
                extension ? "protobuf.extension" : "protobuf.reserved");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastDecodedInt32RangeEndpoint(bool invalidLast)
    {
        var starts = invalidLast ? new[] { 2UL, ulong.MaxValue } : new[] { ulong.MaxValue, 2UL };
        var range = LengthDelimitedField(9,
            Concat([.. starts.Select(start => VarintField(1, start)), VarintField(2, 3)]));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", range));

        await AssertDescriptorOutcomeAsync(document, !invalidLast, "protobuf.reserved");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetRejectsInvalidUtf8InFieldAndReservedNames(bool reserved)
    {
        var invalidName = new byte[] { 0xc0, 0x80 };
        var member = reserved
            ? LengthDelimitedField(10, invalidName)
            : LengthDelimitedField(2, Concat(LengthDelimitedField(1, invalidName), VarintField(3, 1)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", member));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.utf8");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.utf8");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastReservedRangeEndpoint(bool invalidLast)
    {
        var range = LengthDelimitedField(9, Concat(
            VarintField(1, 0), VarintField(2, 0), VarintField(1, invalidLast ? 0UL : 2UL), VarintField(2, 3)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", range));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(invalidLast
            ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(invalidLast
            ? ApiOperationResolutionStatus.Invalid : ApiOperationResolutionStatus.Selected);
        if (invalidLast)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.reserved");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.reserved");
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
    }

    [Test]
    [Arguments(150000, DocumentValidationStatus.Indeterminate)]
    [Arguments(1000000, DocumentValidationStatus.Valid)]
    public async Task GrpcDescriptorSetReservationChecksRespectTheWorkBudget(
        long maxWork, DocumentValidationStatus expected)
    {
        var fields = Enumerable.Range(1, 512).Select(number => DescriptorField("f" + number, number));
        var ranges = Enumerable.Range(10000, 256).Select(number => DescriptorReservedRange(number, number + 1));
        var request = DescriptorMessage("Request", fields.Concat(ranges).ToArray());
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set",
            CreateDescriptorSet(requestMessage: request), new() { MaxWork = maxWork });

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/field/number");
        }
        else
        {
            await Assert.That(result.Diagnostics).IsEmpty();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUsesLastSingularFieldIdentityValue(bool invalidLast)
    {
        var field = LengthDelimitedField(2, Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("1before")),
            VarintField(3, invalidLast ? 1UL : 0UL),
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("after")),
            VarintField(3, invalidLast ? 19000UL : 1UL),
            VarintField(4, 1),
            VarintField(5, 5)));
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(invalidLast
            ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Valid);
        await Assert.That(selection.Status).IsEqualTo(invalidLast
            ? ApiOperationResolutionStatus.Invalid : ApiOperationResolutionStatus.Selected);
        if (invalidLast)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.tag");
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.tag");
        }
        else
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetChecksFieldsInAuthorizedDependencies(bool reserved)
    {
        var unused = reserved
            ? DescriptorMessage("Unused", DescriptorField("value", 1), DescriptorReservedName("value"))
            : DescriptorMessage("Unused", DescriptorField("value", 0));
        var expectedCode = reserved ? "protobuf.reserved" : "protobuf.tag";
        var dependencyFile = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("types.proto")),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes("sample")),
            LengthDelimitedField(3, Encoding.UTF8.GetBytes("nested.proto")),
            LengthDelimitedField(4, DescriptorMessage("Request", DescriptorField("value", 1))),
            LengthDelimitedField(4, DescriptorMessage("Response")),
            LengthDelimitedField(4, unused),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes("proto3")));
        var document = CreateDescriptorSet(dependency: "types.proto", includeMethodTypes: false);
        var validationCalls = new List<string>();
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new()
            {
                DocumentUri = new Uri("https://example.test/api.desc"),
                ResolveReference = (uri, _) =>
                {
                    validationCalls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependencyFile));
                }
            });
        var calls = new List<string>();
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document,
            Reference("sample.Users", "GetUser"), new Uri("https://example.test/api.desc"),
            (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, dependencyFile));
            });

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(expectedCode);
        await Assert.That(validationCalls.SequenceEqual(["https://example.test/types.proto"])).IsTrue();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(expectedCode);
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetLeavesEditionFieldSemanticsUnchecked()
    {
        var request = DescriptorMessage("Request",
            DescriptorField("value", 19000, label: 2, type: 10, typeName: "", extendee: ""),
            LengthDelimitedField(3, DescriptorMessage("value")),
            DescriptorReservedName("value"), DescriptorReservedRange(0, 0));
        var document = CreateDescriptorSet(edition: 123456, requestMessage: request, syntax: "editions");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments("oneof")]
    [Arguments("enum_value")]
    public async Task GrpcDescriptorSetLeavesEditionMemberNamesUnchecked(string kind)
    {
        var declaration = kind == "oneof"
            ? LengthDelimitedField(8, DescriptorOneof("1invalid"))
            : LengthDelimitedField(4, DescriptorEnum("Status", "1invalid"));
        var document = CreateDescriptorSet(edition: 123456, syntax: "editions",
            requestMessage: DescriptorMessage("Request", declaration));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("descriptor.edition");
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(3, DocumentValidationStatus.Indeterminate)]
    [Arguments(4, DocumentValidationStatus.Valid)]
    public async Task GrpcDescriptorSetFieldMessagesRespectTheDepthBudget(
        int maxDepth, DocumentValidationStatus expected)
    {
        var file = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("api.proto")),
            LengthDelimitedField(4, DescriptorMessage("Request", DescriptorField("value", 1))),
            LengthDelimitedField(6, LengthDelimitedField(1, Encoding.UTF8.GetBytes("Users"))),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes("proto3")));
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set",
            LengthDelimitedField(1, file), new() { MaxDepth = maxDepth });

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.depth");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/file/message_type/field");
        }
        else
        {
            await Assert.That(result.Diagnostics).IsEmpty();
        }
    }

    [Test]
    [Arguments(16896, DocumentValidationStatus.Indeterminate, "$/file/message_type/field")]
    [Arguments(25088, DocumentValidationStatus.Indeterminate, "$/file/message_type/field/json_name")]
    [Arguments(59000, DocumentValidationStatus.Valid, null)]
    public async Task GrpcDescriptorSetFieldIdentityChecksRespectTheWorkBudget(
        long maxWork, DocumentValidationStatus expected, string? path)
    {
        var file = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("api.proto")),
            LengthDelimitedField(4, DescriptorMessage("Request", DescriptorField(new string('a', 8192), 1))),
            LengthDelimitedField(6, LengthDelimitedField(1, Encoding.UTF8.GetBytes("Users"))),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes("proto3")));
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set",
            LengthDelimitedField(1, file), new() { MaxWork = maxWork });

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo(path!);
        }
        else
        {
            await Assert.That(result.Diagnostics).IsEmpty();
        }
    }

    [Test]
    public async Task GrpcDescriptorSetValidationUsesTheSameBoundedParser()
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", CreateDescriptorSet());

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsMalformedWireData()
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            new byte[] { 0x0a, 0x02, 0x0a }, ApiOperationReference.Parse(
                "/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("descriptor.wire");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetDoesNotTreatUnrecognizedEditionsAsValidated()
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            CreateDescriptorSet(edition: 123456), ApiOperationReference.Parse(
                "/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("descriptor.edition");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetLeavesWideEncodedEditionsUnsupported()
    {
        foreach (var edition in new[] { 1UL << 32, (1UL << 32) + 1000, ulong.MaxValue })
        {
            var document = CreateDescriptorSet(additionalFileField: VarintField(14, edition));
            await AssertDescriptorUnsupportedAsync(document, "descriptor.edition");
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("proto2")]
    [Arguments("proto3")]
    public async Task GrpcDescriptorSetImportRejectsLegacyOptionDependencies(string? syntax)
    {
        foreach (var optionName in new[] { "", "options.proto" })
        {
            var option = LengthDelimitedField(15, Encoding.UTF8.GetBytes(optionName));
            foreach (var includeTarget in new[] { false, true })
            {
                var document = CreateDescriptorSet(syntax: syntax, additionalFileField: option);
                if (includeTarget)
                {
                    document = Concat(document, LengthDelimitedField(1, DescriptorFile("options.proto", "options")));
                }

                await AssertDescriptorOutcomeAsync(document, false, "descriptor.option_dependency");
            }
        }
    }

    [Test]
    [Arguments(0, 0, false, false)]
    [Arguments(0, 0, true, false)]
    [Arguments(1, 0, false, true)]
    [Arguments(1, 0, true, true)]
    [Arguments(1, 1, false, false)]
    [Arguments(1, 1, true, false)]
    [Arguments(1, -1, false, false)]
    [Arguments(1, -1, true, false)]
    [Arguments(2, 1, false, true)]
    [Arguments(2, 1, true, true)]
    public async Task GrpcDescriptorSetImportChecksWeakDependencyIndexes(
        int dependencyCount, int index, bool packed, bool valid)
    {
        var document = CreateDescriptorSetWithDependencyIndexes(11, dependencyCount, packed, index);

        await AssertDescriptorOutcomeAsync(document, valid, "descriptor.weak_dependency");
    }

    [Test]
    [Arguments(0, 0, false, false)]
    [Arguments(0, 0, true, false)]
    [Arguments(1, 0, false, true)]
    [Arguments(1, 0, true, true)]
    [Arguments(1, 1, false, false)]
    [Arguments(1, 1, true, false)]
    [Arguments(1, -1, false, false)]
    [Arguments(1, -1, true, false)]
    [Arguments(2, 1, false, true)]
    [Arguments(2, 1, true, true)]
    public async Task GrpcDescriptorSetImportChecksPublicDependencyIndexes(
        int dependencyCount, int index, bool packed, bool valid)
    {
        var document = CreateDescriptorSetWithDependencyIndexes(10, dependencyCount, packed, index);

        await AssertDescriptorOutcomeAsync(document, valid, "descriptor.public_dependency");
    }

    [Test]
    [Arguments(10, false)]
    [Arguments(10, true)]
    [Arguments(11, false)]
    [Arguments(11, true)]
    public async Task GrpcDescriptorSetImportAcceptsRepeatedAndInt32TruncatedDependencyIndexes(int field, bool packed)
    {
        var document = CreateDescriptorSetWithDependencyIndexes(field, 1, packed, 0, 0, 0x1_0000_0000L);

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("proto2")]
    [Arguments("proto3")]
    public async Task GrpcDescriptorSetImportAllowsPublicAndWeakIndexesForTheSameDependency(string? syntax)
    {
        var document = Concat(
            CreateDescriptorSet(syntax: syntax, dependency: "types.proto",
                additionalFileField: Concat(VarintField(10, 0), VarintField(11, 0))),
            LengthDelimitedField(1, DescriptorFile("types.proto", "external")));

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetImportLeavesMissingWeakDependenciesIndeterminate(bool packed)
    {
        var weak = packed ? LengthDelimitedField(11, [0]) : VarintField(11, 0);
        var document = CreateDescriptorSet(dependency: "missing.proto", additionalFileField: weak);
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var validator = new BuiltInDocumentValidator();
        var withoutBase = await validator.ValidateAsync("gRPC/descriptor-set", document,
            new() { ResolveReference = Resolve });
        var selectionWithoutBase = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), resolveReference: Resolve);
        await Assert.That(withoutBase.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(withoutBase.Diagnostics.Single().Code).IsEqualTo("dependency.base_uri");
        await Assert.That(selectionWithoutBase.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(selectionWithoutBase.Diagnostic!.Code).IsEqualTo("dependency.base_uri");
        await Assert.That(selectionWithoutBase.GrpcOperation).IsNull();
        await Assert.That(calls).IsEmpty();

        var origin = new Uri("https://example.test/api.desc");
        var unavailable = await validator.ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var selectionUnavailable = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);
        await Assert.That(unavailable.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(unavailable.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(selectionUnavailable.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(selectionUnavailable.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(selectionUnavailable.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/missing.proto", "https://example.test/missing.proto"]))
            .IsTrue();
    }

    [Test]
    [Arguments("types.proto", "https://127.1/api.desc")]
    [Arguments("/types.proto", "https://127.1/api.desc")]
    [Arguments("https://127.1/types.proto", "https://example.test/api.desc")]
    [Arguments("//127.1/types.proto", "https://example.test/api.desc")]
    [Arguments("https://2130706433/types.proto", "https://example.test/api.desc")]
    [Arguments("https://0x7f000001/types.proto", "https://example.test/api.desc")]
    public async Task GrpcDescriptorSetImportsDoNotDispatchReinterpretedNumericHosts(string dependency, string origin)
    {
        var document = CreateDescriptorSet(dependency: dependency);
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var baseUri = new Uri(origin);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = baseUri, ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), baseUri, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("https://example.test/types.proto", "https://example.test/types.proto")]
    [Arguments("//example.test/types.proto", "https://example.test/types.proto")]
    [Arguments("https://127.0.0.1/api.desc", "https://127.0.0.1/api.desc")]
    public async Task GrpcDescriptorSetImportAuthoritiesCanOverrideNumericOrigins(
        string dependency, string expectedUri)
    {
        var document = CreateDescriptorSet(dependency: dependency);
        var supplied = LengthDelimitedField(1, DescriptorFile(dependency, ""));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(supplied);
        }

        var origin = new Uri("https://127.1/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.MethodName).IsEqualTo("GetUser");
        await Assert.That(calls.SequenceEqual([expectedUri, expectedUri])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetUsesIncludedFilesWithoutResolvingNumericOrigins()
    {
        var document = Concat(CreateDescriptorSet(dependency: "types.proto"),
            LengthDelimitedField(1, DescriptorFile("types.proto", "")));
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var origin = new Uri("https://127.1/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.MethodName).IsEqualTo("GetUser");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, "empty")]
    [Arguments(false, "unknown")]
    [Arguments(false, "other")]
    [Arguments(false, "case")]
    [Arguments(true, "empty")]
    [Arguments(true, "unknown")]
    [Arguments(true, "other")]
    [Arguments(true, "case")]
    public async Task GrpcDescriptorSetImportLeavesMismatchedResolvedSetsIndeterminate(bool weak, string supplied)
    {
        var document = CreateDescriptorSet(dependency: "types.proto",
            additionalFileField: weak ? VarintField(11, 0) : Array.Empty<byte>());
        var resolved = supplied switch
        {
            "empty" => Array.Empty<byte>(),
            "unknown" => VarintField(99, 1),
            "other" => LengthDelimitedField(1, DescriptorFile("other.proto", "other")),
            "case" => LengthDelimitedField(1, DescriptorFile("Types.proto", "other")),
            _ => throw new InvalidOperationException("Unexpected descriptor fixture.")
        };
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(resolved);
        }

        var origin = new Uri("https://example.test/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("dependency.unresolved");
        await Assert.That(validation.Diagnostics.Single().Path).IsEqualTo("$/file/dependency");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("dependency.unresolved");
        await Assert.That(selection.Diagnostic!.Path).IsEqualTo("$/file/dependency");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"]))
            .IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetImportLeavesMismatchedTransitiveSetsIndeterminate(bool empty)
    {
        var document = CreateDescriptorSet(dependency: "nested/bridge.proto");
        var bridge = LengthDelimitedField(1, DescriptorFile("nested/bridge.proto", "",
            LengthDelimitedField(3, "types.proto"u8.ToArray())));
        var unresolved = empty ? Array.Empty<byte>() : LengthDelimitedField(1, DescriptorFile("other.proto", "other"));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                uri.EndsWith("/bridge.proto", StringComparison.Ordinal) ? bridge : unresolved);
        }

        var origin = new Uri("https://example.test/api/root.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("dependency.unresolved");
        await Assert.That(validation.Diagnostics.Single().Path).IsEqualTo("$/file/dependency");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("dependency.unresolved");
        await Assert.That(selection.Diagnostic!.Path).IsEqualTo("$/file/dependency");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual([
            "https://example.test/api/nested/bridge.proto",
            "https://example.test/api/nested/types.proto",
            "https://example.test/api/nested/bridge.proto",
            "https://example.test/api/nested/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetImportStillRejectsEmptyRootAndMalformedResolvedSet()
    {
        var validator = new BuiltInDocumentValidator();
        var empty = Array.Empty<byte>();
        var emptyValidation = await validator.ValidateAsync("gRPC/descriptor-set", empty);
        var emptySelection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set",
            "application/octet-stream", empty, Reference("sample.Users", "GetUser"));
        await Assert.That(emptyValidation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(emptyValidation.Diagnostics.Single().Code).IsEqualTo("descriptor.empty");
        await Assert.That(emptySelection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(emptySelection.Diagnostic!.Code).IsEqualTo("descriptor.empty");
        await Assert.That(emptySelection.GrpcOperation).IsNull();

        var document = CreateDescriptorSet(dependency: "types.proto");
        var origin = new Uri("https://example.test/api.desc");
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string reference, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(new byte[] { 0x0a, 0x02, 0x0a });
        var malformedValidation = await validator.ValidateAsync("gRPC/descriptor-set", document,
            new() { DocumentUri = origin, ResolveReference = Resolve });
        var malformedSelection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);
        await Assert.That(malformedValidation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(malformedValidation.Diagnostics.Single().Code).IsEqualTo("descriptor.wire");
        await Assert.That(malformedSelection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(malformedSelection.Diagnostic!.Code).IsEqualTo("descriptor.wire");
        await Assert.That(malformedSelection.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetImportMissingResolvedFileRespectsReferenceLimit()
    {
        var calls = 0;
        var options = new DocumentValidationOptions
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            MaxReferences = 0,
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Array.Empty<byte>());
            }
        };
        var document = CreateDescriptorSet(dependency: "types.proto");
        var validator = new BuiltInDocumentValidator();
        var limited = await validator.ValidateAsync("gRPC/descriptor-set", document, options);
        await Assert.That(limited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(limited.Diagnostics.Single().Code).IsEqualTo("limit.references");
        await Assert.That(calls).IsEqualTo(0);

        var available = await validator.ValidateAsync("gRPC/descriptor-set", document,
            options with { MaxReferences = 1 });
        await Assert.That(available.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(available.Diagnostics.Single().Code).IsEqualTo("dependency.unresolved");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task GrpcDescriptorSetImportMissingResolvedFileChargesTotalBytes()
    {
        var document = CreateDescriptorSet(dependency: "types.proto");
        var supplied = LengthDelimitedField(1, DescriptorFile("other.proto", "other"));
        var calls = 0;
        var options = new DocumentValidationOptions
        {
            DocumentUri = new Uri("https://example.test/api.desc"),
            MaxTotalBytes = document.Length + supplied.Length - 1,
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(supplied);
            }
        };
        var validator = new BuiltInDocumentValidator();
        var limited = await validator.ValidateAsync("gRPC/descriptor-set", document, options);
        await Assert.That(limited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(limited.Diagnostics.Single().Code).IsEqualTo("limit.total_bytes");
        await Assert.That(calls).IsEqualTo(1);

        var available = await validator.ValidateAsync("gRPC/descriptor-set", document,
            options with { MaxTotalBytes = document.Length + supplied.Length });
        await Assert.That(available.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(available.Diagnostics.Single().Code).IsEqualTo("dependency.unresolved");
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    [Arguments(10)]
    [Arguments(11)]
    public async Task GrpcDescriptorSetImportRejectsTruncatedPackedDependencyIndexes(int field)
    {
        var document = CreateDescriptorSet(additionalFileField: LengthDelimitedField(field, [0x80]));

        await AssertDescriptorOutcomeAsync(document, false, "descriptor.wire");
    }

    [Test]
    public async Task GrpcDescriptorSetImportSkipsUnrecognizedImportFieldWireTypes()
    {
        var unknown = Concat(VarintField(15, 1), DescriptorWireTag(10, 5), new byte[4],
            DescriptorWireTag(11, 5), new byte[4]);

        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(additionalFileField: unknown), true);
    }

    [Test]
    [Arguments("option", "descriptor.option_dependency")]
    [Arguments("public", "descriptor.public_dependency")]
    [Arguments("weak", "descriptor.weak_dependency")]
    [Arguments("duplicate", "descriptor.duplicate")]
    public async Task GrpcDescriptorSetImportChecksFieldsInSuppliedFiles(string kind, string code)
    {
        var field = kind switch
        {
            "option" => LengthDelimitedField(15, "options.proto"u8.ToArray()),
            "public" => VarintField(10, 0),
            "weak" => VarintField(11, 0),
            _ => Concat(LengthDelimitedField(3, "missing.proto"u8.ToArray()),
                LengthDelimitedField(3, "missing.proto"u8.ToArray()))
        };
        var extra = DescriptorFile("extra.proto", "external", field);
        var document = Concat(CreateDescriptorSet(), LengthDelimitedField(1, extra));

        await AssertDescriptorOutcomeAsync(document, false, code);
    }

    [Test]
    [Arguments("option", "descriptor.option_dependency")]
    [Arguments("public", "descriptor.public_dependency")]
    [Arguments("weak", "descriptor.weak_dependency")]
    [Arguments("duplicate", "descriptor.duplicate")]
    public async Task GrpcDescriptorSetImportChecksFieldsInAuthorizedDependencies(string kind, string code)
    {
        var field = kind switch
        {
            "option" => LengthDelimitedField(15, "options.proto"u8.ToArray()),
            "public" => VarintField(10, 0),
            "weak" => VarintField(11, 0),
            _ => Concat(LengthDelimitedField(3, "missing.proto"u8.ToArray()),
                LengthDelimitedField(3, "missing.proto"u8.ToArray()))
        };
        var dependency = LengthDelimitedField(1, DescriptorFile("types.proto", "external", field));
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
        }

        var document = CreateDescriptorSet(dependency: "types.proto");
        var origin = new Uri("https://example.test/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = origin,
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto", "https://example.test/types.proto"]))
            .IsTrue();
    }

    [Test]
    [Arguments("option", "descriptor.option_dependency")]
    [Arguments("public", "descriptor.public_dependency")]
    [Arguments("weak", "descriptor.weak_dependency")]
    [Arguments("duplicate", "descriptor.duplicate")]
    public async Task GrpcDescriptorSetImportChecksRootFieldsBeforeResolvingDependencies(string kind, string code)
    {
        var field = kind switch
        {
            "option" => LengthDelimitedField(15, "options.proto"u8.ToArray()),
            "public" => VarintField(10, 1),
            "weak" => VarintField(11, 1),
            _ => LengthDelimitedField(3, "types.proto"u8.ToArray())
        };
        var document = CreateDescriptorSet(dependency: "types.proto", additionalFileField: field);
        var calls = 0;
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string _, CancellationToken __)
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        var origin = new Uri("https://example.test/api.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document, new()
        {
            DocumentUri = origin,
            ResolveReference = Resolve
        });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), origin, Resolve);

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(code);
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task GrpcDescriptorSetImportNamesAreCaseSensitiveAndScopedToEachFile()
    {
        var document = Concat(
            CreateDescriptorSet(dependency: "types.proto",
                additionalFileField: LengthDelimitedField(3, "Types.proto"u8.ToArray())),
            LengthDelimitedField(1, DescriptorFile("types.proto", "first")),
            LengthDelimitedField(1, DescriptorFile("Types.proto", "second")),
            LengthDelimitedField(1, DescriptorFile("other.proto", "third",
                LengthDelimitedField(3, "types.proto"u8.ToArray()))));

        await AssertDescriptorOutcomeAsync(document, true);
    }

    [Test]
    public async Task GrpcDescriptorSetImportPreservesVisibilityWithRepeatedPublicIndexes()
    {
        var bridge = DescriptorFile("bridge.proto", "bridge",
            LengthDelimitedField(3, "types.proto"u8.ToArray()),
            VarintField(10, 0), LengthDelimitedField(10, [0, 0]));
        var types = DescriptorFile("types.proto", "external",
            LengthDelimitedField(4, DescriptorMessage("Thing")));
        var document = Concat(
            CreateDescriptorSet(dependency: "bridge.proto", includeMethodTypes: false,
                requestType: ".external.Thing", responseType: ".external.Thing"),
            LengthDelimitedField(1, bridge), LengthDelimitedField(1, types));

        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("external.Thing");
        await Assert.That(selection.GrpcOperation.ResponseType).IsEqualTo("external.Thing");
    }

    [Test]
    [Arguments("option")]
    [Arguments("public")]
    [Arguments("weak")]
    public async Task GrpcDescriptorSetEdition2024DistinguishesOptionAndRegularImports(string kind)
    {
        var field = kind switch
        {
            "option" => LengthDelimitedField(15, "options.proto"u8.ToArray()),
            "public" => VarintField(10, 0),
            _ => VarintField(11, 0)
        };
        var document = CreateDescriptorSet(edition: 1001, syntax: "editions", additionalFileField: field);

        if (kind == "option")
        {
            await AssertDescriptorOutcomeAsync(document, true);
        }
        else
        {
            await AssertDescriptorOutcomeAsync(document, false, "descriptor." + kind + "_dependency");
        }
    }

    [Test]
    [Arguments("unused", null)]
    [Arguments("type", "protobuf.type")]
    [Arguments("duplicate", "descriptor.duplicate")]
    [Arguments("cycle", "descriptor.dependency_cycle")]
    public async Task GrpcEdition2024OptionImportsDoNotGrantTypeVisibilityOrTriggerAcquisition(string scenario, string? code)
    {
        var option = LengthDelimitedField(15, "options.proto"u8.ToArray());
        var root = CreateDescriptorSet(edition: 1001, syntax: "editions", additionalFileField: option,
            dependency: scenario == "duplicate" ? "options.proto" : null,
            requestType: scenario == "type" ? ".fixture.Foreign" : ".sample.Request");
        var document = scenario is "cycle" or "type"
            ? Concat(root, LengthDelimitedField(1, DescriptorFile("options.proto", "fixture",
                LengthDelimitedField(4, DescriptorMessage("Foreign")),
                scenario == "cycle" ? LengthDelimitedField(3, "api.proto"u8.ToArray()) : [])))
            : root;
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveGrpcDescriptorTreeAsync(document,
            Reference("sample.Users", "GetUser"), (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("An option-only import must not trigger acquisition.");
            });

        await Assert.That(result.Status).IsEqualTo(code is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("weak", "descriptor.weak_dependency", "$/file/weak_dependency")]
    [Arguments("public", "descriptor.public_dependency", "$/file/public_dependency")]
    [Arguments("option", "descriptor.option_dependency", "$/file/option_dependency")]
    [Arguments("duplicate", "descriptor.duplicate", "$/file/dependency")]
    public async Task GrpcDescriptorSetImportChecksRespectTheInclusiveWorkBudget(
        string kind, string code, string path)
    {
        var name = new string('a', 8192);
        var document = kind switch
        {
            "weak" => CreateDescriptorSetWithDependencyIndexes(11, 1, true, Enumerable.Repeat(0L, 32).Append(1L).ToArray()),
            "public" => CreateDescriptorSetWithDependencyIndexes(10, 1, true, Enumerable.Repeat(0L, 32).Append(1L).ToArray()),
            "option" => CreateDescriptorSet(additionalFileField: LengthDelimitedField(15, Encoding.UTF8.GetBytes(name))),
            _ => CreateDescriptorSet(dependency: name,
                additionalFileField: LengthDelimitedField(3, Encoding.UTF8.GetBytes(name)))
        };
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 200000;
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Invalid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }

        var before = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync("gRPC/descriptor-set", document, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo(path);
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    public async Task GrpcDescriptorSetRequiresABaseUriForUnincludedDependencies()
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            CreateDescriptorSet(dependency: "types.proto"), ApiOperationReference.Parse(
                "/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.base_uri");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetUriDoesNotResolveDependenciesWithoutABase()
    {
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", CreateDescriptorSet(dependency: "types.proto"),
            Reference("sample.Users", "GetUser"), resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.base_uri");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsDependencyCycles()
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            CreateDescriptorSet(dependency: "api.proto"), ApiOperationReference.Parse(
                "/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("descriptor.dependency_cycle");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    public async Task GrpcDescriptorSetPreservesStreamingFlags()
    {
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            CreateDescriptorSet(clientStreaming: true, serverStreaming: true), ApiOperationReference.Parse(
                "/apigroups/g/apis/a#services/sample.Users/operations/GetUser"));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.ClientStreaming).IsTrue();
        await Assert.That(result.GrpcOperation.ServerStreaming).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetLoadsAuthorizedDescriptorDependencies()
    {
        var calls = new List<string>();
        var dependencyFile = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("types.proto")),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes("sample")),
            LengthDelimitedField(4, LengthDelimitedField(1, Encoding.UTF8.GetBytes("Request"))),
            LengthDelimitedField(4, LengthDelimitedField(1, Encoding.UTF8.GetBytes("Response"))),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes("proto3")));
        var dependencySet = LengthDelimitedField(1, dependencyFile);
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            CreateDescriptorSet(dependency: "types.proto", includeMethodTypes: false),
            ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"),
            new Uri("https://example.test/apis/root.desc"),
            (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependencySet);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("sample.Response");
        await Assert.That(calls.SequenceEqual(["https://example.test/apis/types.proto"])).IsTrue();
    }

    [Test]
    [Arguments("http://user@[fe80::1%251]/api/root.desc", "http://user@[fe80::1%251]/api/")]
    [Arguments("http://@[fe80::1%251]/api/root.desc", "http://@[fe80::1%251]/api/")]
    [Arguments("http://[fe80::1%251]/api/root.desc#stored", "http://[fe80::1%251]/api/")]
    [Arguments("https://user@example.test/api/root.desc", "https://user@example.test/api/")]
    public async Task GrpcDescriptorSetUriPreservesScopedAuthorityAcrossTransitiveDependencies(
        string root, string directory)
    {
        var bridge = directory + "sub/bridge.proto";
        var types = directory + "sub/types.proto";
        var bridgeSet = LengthDelimitedField(1, DescriptorFile("sub/bridge.proto", "",
            LengthDelimitedField(3, "types.proto"u8.ToArray()), LengthDelimitedField(10, [0])));
        var typesSet = LengthDelimitedField(1, DescriptorFile("types.proto", "sample",
            LengthDelimitedField(4, DescriptorMessage("Request")),
            LengthDelimitedField(4, DescriptorMessage("Response"))));
        var document = CreateDescriptorSet(dependency: "sub/bridge.proto", includeMethodTypes: false);
        var validationCalls = new List<string>();
        var selectionCalls = new List<string>();

        ReadOnlyMemory<byte>? Resolve(string uri, List<string> calls)
        {
            calls.Add(uri);
            return uri == bridge ? bridgeSet : uri == types ? typesSet : null;
        }

        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new()
            {
                DocumentUri = new Uri(root),
                ResolveReference = (uri, _) => ValueTask.FromResult(Resolve(uri, validationCalls))
            });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), new Uri(root),
            (uri, _) => ValueTask.FromResult(Resolve(uri, selectionCalls)));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        await Assert.That(selection.GrpcOperation.ResponseType).IsEqualTo("sample.Response");
        await Assert.That(validationCalls.SequenceEqual([bridge, types])).IsTrue();
        await Assert.That(selectionCalls.SequenceEqual([bridge, types])).IsTrue();
    }

    [Test]
    [Arguments("?rev=new", "http://user@[fe80::1%251]/api/root.desc?rev=new")]
    [Arguments("#part", "http://user@[fe80::1%251]/api/root.desc?rev=old#part")]
    public async Task GrpcDescriptorSetUriPreservesScopedAuthorityForQueryAndFragmentReferences(
        string dependency, string expectedUri)
    {
        var document = CreateDescriptorSet(dependency: dependency);
        var dependencySet = LengthDelimitedField(1, DescriptorFile(dependency, ""));
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"),
            new Uri("http://user@[fe80::1%251]/api/root.desc?rev=old#stored"), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == expectedUri ? dependencySet : null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        await Assert.That(calls.SequenceEqual([expectedUri])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetUriKeepsDistinctScopedAndUnscopedDependencies()
    {
        const string first = "http://[fe80::1%251]/types.proto";
        const string second = "http://[fe80::1%252]/types.proto";
        const string unscoped = "http://[fe80::1]/types.proto";
        var document = CreateDescriptorSet(dependency: first, additionalFileField: Concat(
            LengthDelimitedField(3, Encoding.UTF8.GetBytes(second)),
            LengthDelimitedField(3, Encoding.UTF8.GetBytes(unscoped))));
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"),
            new Uri("https://example.test/root.desc"), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    uri is first or second or unscoped ? LengthDelimitedField(1, DescriptorFile(uri, "")) : null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        await Assert.That(calls.SequenceEqual([first, second, unscoped])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorSetUriReportsUnavailableAndDeniedDependencies(bool denied)
    {
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", CreateDescriptorSet(dependency: "types.proto"),
            Reference("sample.Users", "GetUser"), new Uri("http://user@[fe80::1%251]/api/root.desc"),
            (uri, _) =>
            {
                calls.Add(uri);
                if (denied)
                {
                    throw new UnauthorizedAccessException("Dependency access denied.");
                }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(
            denied ? ApiOperationResolutionStatus.Denied : ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(
            denied ? "dependency.denied" : "reference.unresolved");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["http://user@[fe80::1%251]/api/types.proto"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorTreeRequiresTheExactRequestedFilename(bool wrongCase)
    {
        var requests = new List<string>();
        var origin = new Uri("https://registry.example/revisions/root.bin");
        var root = CreateDescriptorSet(dependency: "sub/bridge.proto");
        var result = await ApiOperationDocumentResolver.ResolveGrpcDescriptorTreeAsync(root,
            Reference("sample.Users", "GetUser"), (name, _) =>
            {
                requests.Add(name);
                var file = name switch
                {
                    "sub/bridge.proto" => DescriptorFile(name, "bridge",
                        LengthDelimitedField(3, "shared/types%20v1.proto"u8.ToArray())),
                    "shared/types%20v1.proto" => DescriptorFile(wrongCase ? "shared/Types%20v1.proto" : name, "types"),
                    _ => throw new InvalidOperationException("Unexpected descriptor dependency.")
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(LengthDelimitedField(1, file));
            }, origin);

        await Assert.That(result.Status)
            .IsEqualTo(wrongCase ? ApiOperationResolutionStatus.Indeterminate : ApiOperationResolutionStatus.Selected);
        await Assert.That(requests.SequenceEqual(["sub/bridge.proto", "shared/types%20v1.proto"])).IsTrue();
        if (wrongCase)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.unresolved");
            await Assert.That(result.GrpcOperation).IsNull();
        }
        else
        {
            await Assert.That(result.DocumentUri).IsEqualTo(origin);
            await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
        }
    }

    [Test]
    [Arguments("../types.proto")]
    [Arguments("https://registry.example/types.proto")]
    public async Task GrpcDescriptorTreeRejectsNonVirtualNamesBeforeAcquisition(string dependency)
    {
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveGrpcDescriptorTreeAsync(
            CreateDescriptorSet(dependency: dependency), Reference("sample.Users", "GetUser"), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("descriptor.dependency");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, 4)]
    [Arguments(false, 5)]
    [Arguments(true, 4)]
    [Arguments(true, 5)]
    public async Task GrpcDescriptorTreeBoundsTheWholeDependencyPath(bool bundled, int maxDepth)
    {
        var calls = new List<string>();
        var root = CreateDescriptorSet(dependency: "deps/1.proto");
        var dependencySets = Enumerable.Range(1, 4).Select(index => LengthDelimitedField(1,
            index == 4 ? DescriptorFile($"deps/{index}.proto", "") :
                DescriptorFile($"deps/{index}.proto", "",
                    LengthDelimitedField(3, Encoding.UTF8.GetBytes($"deps/{index + 1}.proto"))))).ToArray();
        if (bundled) { root = Concat([root, .. Enumerable.Reverse(dependencySets)]); }
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", root, new()
        {
            MaxDepth = maxDepth,
            ResolveProtobufDescriptorSet = (name, _) =>
            {
                calls.Add(name);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependencySets[name[5] - '1']);
            }
        });

        await Assert.That(result.Status).IsEqualTo(maxDepth == 4 ? DocumentValidationStatus.Indeterminate : DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(maxDepth == 4 ? "limit.depth" : null);
        await Assert.That(calls.SequenceEqual(bundled ? [] :
            Enumerable.Range(1, maxDepth - 1).Select(index => $"deps/{index}.proto"))).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcDescriptorEntrySetMustDeclareAServiceBeforeLoadingDependencies(bool bundled)
    {
        var root = LengthDelimitedField(1, DescriptorFile("entry.proto", "",
            LengthDelimitedField(3, "api.proto"u8.ToArray())));
        var service = CreateDescriptorSet();
        if (bundled) { root = Concat(root, service); }
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveGrpcDescriptorTreeAsync(
            root, Reference("sample.Users", "GetUser"), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(service);
            });

        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(result.Status).IsEqualTo(bundled ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(bundled ? null : "grpc.service");
        await Assert.That(result.GrpcOperation?.RequestType).IsEqualTo(bundled ? "sample.Request" : null);
    }

    [Test]
    public async Task GrpcDescriptorTreeValidatorUsesNamedResolverWithoutADocumentUri()
    {
        var requests = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set",
            CreateDescriptorSet(dependency: "types.proto"), new()
            {
                ResolveReference = (_, _) => throw new InvalidOperationException("The URI resolver must not run."),
                ResolveProtobufDescriptorSet = (name, _) =>
                {
                    requests.Add(name);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                        LengthDelimitedField(1, DescriptorFile("types.proto", "types")));
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(requests.SequenceEqual(["types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcDescriptorSetUriRejectsUnresolvableDependencyBeforeCallback()
    {
        var calls = 0;
        var document = CreateDescriptorSet(dependency: "http://[invalid");
        var baseUri = new Uri("http://user@[fe80::1%251]/api/root.desc");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document,
            new()
            {
                DocumentUri = baseUri,
                ResolveReference = (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });
        var selection = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set",
            "application/octet-stream", document, Reference("sample.Users", "GetUser"), baseUri, (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("dependency.uri");
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo("dependency.uri");
        await Assert.That(selection.GrpcOperation).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task GrpcDescriptorSetRejectsDuplicateFilesInAnAcquiredDependencySet()
    {
        var dependencyFile = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("types.proto")),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes("proto3")));
        var dependencySet = Concat(LengthDelimitedField(1, dependencyFile), LengthDelimitedField(1, dependencyFile));
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            CreateDescriptorSet(dependency: "types.proto", includeMethodTypes: false),
            ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"),
            new Uri("https://example.test/apis/root.desc"),
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependencySet));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("descriptor.duplicate");
        await Assert.That(result.GrpcOperation).IsNull();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task GrpcDescriptorSetEnforcesPublicDependencyVisibility(bool isPublic, bool relative)
    {
        var bridgeFields = new List<byte[]>
        {
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("bridge.proto")),
            LengthDelimitedField(3, Encoding.UTF8.GetBytes("types.proto")),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes("proto3"))
        };
        if (isPublic)
        {
            bridgeFields.Add(LengthDelimitedField(10, [0]));
        }
        var bridgeSet = LengthDelimitedField(1, Concat(bridgeFields.ToArray()));
        var typesFile = Concat(
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("types.proto")),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes("sample")),
            LengthDelimitedField(4, LengthDelimitedField(1, Encoding.UTF8.GetBytes("Request"))),
            LengthDelimitedField(4, LengthDelimitedField(1, Encoding.UTF8.GetBytes("Response"))),
            LengthDelimitedField(12, Encoding.UTF8.GetBytes("proto3")));
        var typesSet = LengthDelimitedField(1, typesFile);
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/descriptor-set", "application/octet-stream",
            CreateDescriptorSet(dependency: "bridge.proto", includeMethodTypes: false,
                requestType: relative ? "Request" : ".sample.Request",
                responseType: relative ? "Response" : ".sample.Response"),
            ApiOperationReference.Parse("/apigroups/g/apis/a#services/sample.Users/operations/GetUser"),
            new Uri("https://example.test/apis/root.desc"),
            (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri.EndsWith("bridge.proto", StringComparison.Ordinal)
                    ? bridgeSet
                    : typesSet);
            });

        await Assert.That(result.Status).IsEqualTo(isPublic
            ? ApiOperationResolutionStatus.Selected
            : ApiOperationResolutionStatus.Invalid);
        await Assert.That(calls.SequenceEqual([
            "https://example.test/apis/bridge.proto",
            "https://example.test/apis/types.proto"
        ])).IsTrue();
        if (isPublic)
        {
            await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
            await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("sample.Response");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("protobuf.type");
            await Assert.That(result.GrpcOperation).IsNull();
        }
    }

    private static byte[] CreateDescriptorSet(int? edition = null, string? dependency = null,
        bool includeMethodTypes = true, bool clientStreaming = false, bool serverStreaming = false,
        byte[]? requestMessage = null, byte[]? responseMessage = null, byte[]? additionalMessage = null,
        string? syntax = "proto3", string package = "sample", string requestType = ".sample.Request",
        string responseType = ".sample.Response", byte[]? additionalMethod = null,
        bool additionalMethodFirst = false, byte[]? additionalFileField = null,
        byte[]? additionalSelectedMethodField = null)
    {
        var request = requestMessage ?? DescriptorMessage("Request");
        var response = responseMessage ?? DescriptorMessage("Response");
        var methodFields = new List<byte[]>
        {
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("GetUser")),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(requestType)),
            LengthDelimitedField(3, Encoding.UTF8.GetBytes(responseType))
        };
        if (clientStreaming) { methodFields.Add(VarintField(5, 1)); }
        if (serverStreaming) { methodFields.Add(VarintField(6, 1)); }
        if (additionalSelectedMethodField is not null) { methodFields.Add(additionalSelectedMethodField); }
        var method = Concat(methodFields.ToArray());
        var serviceFields = new List<byte[]> { LengthDelimitedField(1, Encoding.UTF8.GetBytes("Users")) };
        if (additionalMethod is not null && additionalMethodFirst)
        {
            serviceFields.Add(LengthDelimitedField(2, additionalMethod));
        }
        serviceFields.Add(LengthDelimitedField(2, method));
        if (additionalMethod is not null && !additionalMethodFirst)
        {
            serviceFields.Add(LengthDelimitedField(2, additionalMethod));
        }
        var service = Concat(serviceFields.ToArray());
        var fileFields = new List<byte[]>
        {
            LengthDelimitedField(1, Encoding.UTF8.GetBytes("api.proto")),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(package)),
            LengthDelimitedField(6, service)
        };
        if (syntax is not null) { fileFields.Add(LengthDelimitedField(12, Encoding.UTF8.GetBytes(syntax))); }
        if (includeMethodTypes)
        {
            fileFields.Add(LengthDelimitedField(4, request));
            fileFields.Add(LengthDelimitedField(4, response));
        }
        if (additionalMessage is not null)
        {
            fileFields.Add(LengthDelimitedField(4, additionalMessage));
        }
        if (dependency is not null)
        {
            fileFields.Add(LengthDelimitedField(3, Encoding.UTF8.GetBytes(dependency)));
        }
        if (edition is { } value)
        {
            fileFields.Add(VarintField(14, (ulong)value));
        }
        if (additionalFileField is not null)
        {
            fileFields.Add(additionalFileField);
        }
        var file = Concat(fileFields.ToArray());
        return LengthDelimitedField(1, file);
    }

    [Test]
    [Arguments(null, 1, ApiOperationResolutionStatus.Selected, null)]
    [Arguments("STRING_PIECE", 2, ApiOperationResolutionStatus.Selected, null)]
    [Arguments("CORD", -1, ApiOperationResolutionStatus.Selected, null)]
    [Arguments("UNKNOWN", -1, ApiOperationResolutionStatus.Invalid, "protobuf.option")]
    [Arguments(null, 3, ApiOperationResolutionStatus.Unsupported, "descriptor.ctype")]
    [Arguments("CORD", 0, ApiOperationResolutionStatus.Unsupported, "descriptor.ctype_option")]
    public async Task GrpcDescriptorSetChecksEncodedAndDirectCtypeOptions(string? identifier, int encoded,
        ApiOperationResolutionStatus status, string? code)
    {
        var options = Concat(encoded < 0 ? [] : VarintField(1, (ulong)encoded),
            identifier is null ? [] : DescriptorUninterpretedOption("ctype", false, identifier));
        var field = DescriptorField("value", 1, type: 9, extraFields: [LengthDelimitedField(8, options)]);
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream", document,
            Reference("sample.Users", "GetUser"));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(code);
        await Assert.That(result.GrpcOperation?.RequestType).IsEqualTo(status == ApiOperationResolutionStatus.Selected ? "sample.Request" : null);
        await Assert.That(validation.Status).IsEqualTo(status switch
        {
            ApiOperationResolutionStatus.Selected => DocumentValidationStatus.Valid,
            ApiOperationResolutionStatus.Unsupported => DocumentValidationStatus.Unsupported,
            _ => DocumentValidationStatus.Invalid
        });
        await Assert.That(validation.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(5, "JS_NORMAL", -1, false, ApiOperationResolutionStatus.Selected, null)]
    [Arguments(5, "JS_STRING", -1, false, ApiOperationResolutionStatus.Invalid, "protobuf.jstype")]
    [Arguments(3, "JS_STRING", 1, false, ApiOperationResolutionStatus.Selected, null)]
    [Arguments(3, "JS_NUMBER", -1, false, ApiOperationResolutionStatus.Selected, null)]
    [Arguments(3, "JS_UNKNOWN", -1, false, ApiOperationResolutionStatus.Invalid, "protobuf.option")]
    [Arguments(3, "JS_STRING", -1, true, ApiOperationResolutionStatus.Invalid, "protobuf.option")]
    [Arguments(3, "JS_STRING", 2, false, ApiOperationResolutionStatus.Unsupported, "descriptor.jstype_option")]
    public async Task GrpcDescriptorSetInterpretsDirectJsTypeOptions(int type, string identifier, int encoded, bool repeated,
        ApiOperationResolutionStatus status, string? code)
    {
        var option = DescriptorUninterpretedOption("jstype", false, identifier);
        var options = Concat(encoded < 0 ? [] : VarintField(6, (ulong)encoded), option, repeated ? option : []);
        var field = DescriptorField("value", 1, type: type, extraFields: [LengthDelimitedField(8, options)]);
        var document = CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field));
        var result = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream", document,
            Reference("sample.Users", "GetUser"));
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(code);
        await Assert.That(result.GrpcOperation?.RequestType).IsEqualTo(status == ApiOperationResolutionStatus.Selected ? "sample.Request" : null);
        await Assert.That(validation.Status).IsEqualTo(status switch
        {
            ApiOperationResolutionStatus.Selected => DocumentValidationStatus.Valid,
            ApiOperationResolutionStatus.Unsupported => DocumentValidationStatus.Unsupported,
            _ => DocumentValidationStatus.Invalid
        });
        await Assert.That(validation.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(1, 5, true, false, false)]
    [Arguments(1, 5, false, false, true)]
    [Arguments(3, 5, true, false, true)]
    [Arguments(3, 9, true, false, false)]
    [Arguments(3, 12, true, true, false)]
    [Arguments(1, 9, false, true, true)]
    public async Task GrpcDescriptorSetEnforcesPackedTrueOnlyForPackableRepeatedFields(
        int label, int type, bool packed, bool direct, bool valid)
    {
        var option = direct ? DescriptorUninterpretedOption("packed", false, packed ? "true" : "false") :
            VarintField(2, packed ? 1UL : 0UL);
        var field = DescriptorField("value", 1, label: label, type: type, extraFields: [LengthDelimitedField(8, option)]);
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field)),
            valid, "protobuf.packed");
    }

    [Test]
    [Arguments(5, true, false, false, false)]
    [Arguments(15, true, false, false, false)]
    [Arguments(5, false, false, false, true)]
    [Arguments(15, false, true, false, true)]
    [Arguments(5, true, true, false, false)]
    [Arguments(15, true, true, false, false)]
    [Arguments(5, true, false, true, true)]
    [Arguments(15, true, true, true, true)]
    public async Task GrpcDescriptorSetRequiresMessageFieldsForEnabledLazyOptions(int tag, bool value, bool direct,
        bool message, bool valid)
    {
        var option = direct ? DescriptorUninterpretedOption(tag == 5 ? "lazy" : "unverified_lazy", false, value ? "true" : "false") :
            VarintField(tag, value ? 1UL : 0UL);
        var field = DescriptorField("value", 1, type: message ? 11 : 5, typeName: message ? ".sample.Child" : null,
            extraFields: [LengthDelimitedField(8, option)]);
        await AssertDescriptorOutcomeAsync(CreateDescriptorSet(requestMessage: DescriptorMessage("Request", field),
            additionalMessage: message ? DescriptorMessage("Child") : null), valid, "protobuf.lazy");
    }

    private static byte[] DescriptorSetWithJsType(
        string syntax, int fieldType, bool separateOptions, bool unselected, params int[] jsTypes)
    {
        var values = jsTypes.Select(value => VarintField(6, (ulong)value)).ToArray();
        byte[][] options = separateOptions
            ? values.Select(value => LengthDelimitedField(8, value)).ToArray()
            : [LengthDelimitedField(8, Concat(values))];
        var field = DescriptorField("value", 1, type: fieldType, extraFields: options);
        var message = DescriptorMessage(unselected ? "Unused" : "Request", field);
        return unselected
            ? CreateDescriptorSet(syntax: syntax, additionalMessage: message)
            : CreateDescriptorSet(syntax: syntax, requestMessage: message);
    }

    private static byte[] DescriptorDependencyWithJsType(string syntax)
    {
        var field = DescriptorField("value", 1, extraFields: [LengthDelimitedField(8, VarintField(6, 1))]);
        var message = DescriptorMessage("Unused", field);
        return syntax == "proto2"
            ? DescriptorProto2File("types.proto", "external", message)
            : DescriptorFile("types.proto", "external", LengthDelimitedField(4, message));
    }

    private static byte[] DescriptorFile(string name, string package, params byte[][] members) =>
        Concat([LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(package)),
            LengthDelimitedField(12, "proto3"u8.ToArray()), .. members]);

    private static byte[] DescriptorProto2File(string name, string package, byte[] message) =>
        Concat(LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(package)),
            LengthDelimitedField(12, "proto2"u8.ToArray()),
            LengthDelimitedField(4, message));

    private static byte[] DescriptorMethod(string name, string request, string response) =>
        Concat(LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(request)),
            LengthDelimitedField(3, Encoding.UTF8.GetBytes(response)));

    private static byte[] DescriptorMessage(string name, params byte[][] members)
        => Concat([LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)), .. members]);

    private static byte[] DescriptorDigitLeadingMapOwner(string name, string package, int keyType) =>
        DescriptorMapOwner(name, package, "1aEntry", "_1a", keyType);

    private static byte[] DescriptorMapOwner(string name, string package, string entryName, string fieldName, int keyType)
    {
        var entry = DescriptorMessage(entryName,
            DescriptorField("key", 1, type: keyType),
            DescriptorField("value", 2),
            LengthDelimitedField(7, VarintField(7, 1)));
        return DescriptorMessage(name,
            DescriptorField(fieldName, 1, label: 3, type: 11,
                typeName: $".{package}.{name}.{entryName}"),
            LengthDelimitedField(3, entry));
    }

    private static byte[] DescriptorEnum(string name, params string[] values)
    {
        var members = new List<byte[]> { LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)) };
        for (var index = 0; index < values.Length; index++)
        {
            members.Add(LengthDelimitedField(2, Concat(LengthDelimitedField(1, Encoding.UTF8.GetBytes(values[index])),
                VarintField(2, (ulong)index))));
        }
        return Concat(members.ToArray());
    }

    private static byte[] DescriptorEnumDeclaration(string name, params byte[][] members) =>
        Concat([LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)), .. members]);

    private static byte[] DescriptorEnumValue(string name, int? number, params byte[][] extraFields)
    {
        var fields = new List<byte[]> { LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)) };
        if (number is { } value) { fields.Add(VarintField(2, unchecked((ulong)(long)value))); }
        fields.AddRange(extraFields);
        return LengthDelimitedField(2, Concat(fields.ToArray()));
    }

    private static byte[] DescriptorEnumOptions(params byte[][] fields) => LengthDelimitedField(3, Concat(fields));

    private static byte[] DescriptorUninterpretedEnumOption(
        string name, bool? isExtension, string? identifier, params byte[][] extraFields) =>
        DescriptorEnumOptions(DescriptorUninterpretedOption(name, isExtension, identifier, extraFields));

    private static byte[] DescriptorUninterpretedOption(
        string name, bool? isExtension, string? identifier, params byte[][] extraFields)
    {
        var nameFields = new List<byte[]> { LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)) };
        if (isExtension is { } extension) { nameFields.Add(VarintField(2, extension ? 1UL : 0UL)); }
        var fields = new List<byte[]> { LengthDelimitedField(2, Concat(nameFields.ToArray())) };
        if (identifier is not null) { fields.Add(LengthDelimitedField(3, Encoding.UTF8.GetBytes(identifier))); }
        fields.AddRange(extraFields);
        return LengthDelimitedField(999, Concat(fields.ToArray()));
    }

    private static byte[] DescriptorWireTag(int fieldNumber, int wire)
    {
        using var buffer = new MemoryStream();
        WriteVarint(buffer, (ulong)((fieldNumber << 3) | wire));
        return buffer.ToArray();
    }

    private static byte[] DescriptorOptionGroup(int fieldNumber, byte[] contents) =>
        Concat(DescriptorWireTag(fieldNumber, 3), contents, DescriptorWireTag(fieldNumber, 4));

    private static int DescriptorFeatureNumber(string scope) => scope switch
    {
        "file" or "extension_range" => 50,
        "message" => 12,
        "field" or "file_extension" or "message_extension" => 21,
        "oneof" => 1,
        "enum" => 7,
        "enum_value" => 2,
        "service" => 34,
        "method" => 35,
        _ => throw new InvalidOperationException("Unexpected descriptor feature scope.")
    };

    private static bool IsProtoThreeExtensionFeatureFixture(string scope, string? syntax) =>
        syntax == "proto3" && scope is "extension_range" or "file_extension" or "message_extension";

    private static byte[] CreateDescriptorSetWithInjectedField(string scope, byte[] field, bool unselected = false,
        string fileName = "api.proto", string package = "sample")
    {
        if (scope == "set")
        {
            return Concat(field, CreateDescriptorSet(syntax: "proto2"));
        }
        if (scope == "reserved_range")
        {
            var range = LengthDelimitedField(9, Concat(DescriptorRange(100, 200), field));
            return CreateDescriptorSet(syntax: "proto2", requestMessage: DescriptorMessage("Request", range));
        }
        if (scope == "enum_reserved_range")
        {
            var range = LengthDelimitedField(4, Concat(DescriptorRange(100, 200), field));
            var declaration = LengthDelimitedField(4,
                DescriptorEnumDeclaration("Status", DescriptorEnumValue("ZERO", 0), range));
            return CreateDescriptorSet(syntax: "proto2", requestMessage: DescriptorMessage("Request", declaration));
        }
        if (scope is not ("file" or "message" or "field" or "oneof" or "enum" or "enum_value" or
            "extension_range" or "file_extension" or "message_extension" or "service" or "method"))
        {
            throw new InvalidOperationException("Unexpected descriptor field scope.");
        }
        return CreateDescriptorSetWithFeatureOption(scope, "proto2", field, unselected: unselected,
            fileName: fileName, package: package, rawFieldAtScope: true);
    }

    private static byte[] CreateDescriptorSetWithFeatureOption(string scope, string? syntax, byte[] options,
        bool malformedOptionsWire = false, bool unselected = false, int? edition = null,
        string fileName = "api.proto", string package = "sample", bool rawFieldAtScope = false)
    {
        byte[] Option(int number) => rawFieldAtScope
            ? options
            : malformedOptionsWire ? VarintField(number, 1) : LengthDelimitedField(number, options);
        var targetName = unselected ? "Unused" : "Request";
        var targetMembers = new List<byte[]>();
        var fileMembers = new List<byte[]>
        {
            LengthDelimitedField(1, Encoding.UTF8.GetBytes(fileName)),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(package))
        };
        if (syntax is not null) { fileMembers.Add(LengthDelimitedField(12, Encoding.UTF8.GetBytes(syntax))); }
        if (scope == "file") { fileMembers.Add(Option(8)); }
        if (scope == "message") { targetMembers.Add(Option(7)); }
        if (scope == "field")
        {
            targetMembers.Add(DescriptorField("value", 1, extraFields: [Option(8)]));
        }
        if (scope == "oneof")
        {
            targetMembers.Add(DescriptorOneofField("value", 1, 0));
            targetMembers.Add(LengthDelimitedField(8, Concat(DescriptorOneof("choice"), Option(2))));
        }
        if (scope is "enum" or "enum_value")
        {
            var enumValue = scope == "enum_value"
                ? DescriptorEnumValue("ZERO", 0, Option(3))
                : DescriptorEnumValue("ZERO", 0);
            var members = new List<byte[]> { enumValue };
            if (scope == "enum") { members.Add(Option(3)); }
            targetMembers.Add(LengthDelimitedField(4, DescriptorEnumDeclaration("Status", members.ToArray())));
        }
        if (scope == "extension_range")
        {
            targetMembers.Add(LengthDelimitedField(5, Concat(DescriptorRange(100, 200), Option(3))));
        }
        if (scope is "file_extension" or "message_extension")
        {
            targetMembers.Add(DescriptorExtensionRange(100, 200));
            var extension = Concat(
                LengthDelimitedField(1, "extra"u8.ToArray()),
                LengthDelimitedField(2, Encoding.UTF8.GetBytes($".{package}.{targetName}")),
                VarintField(3, 100), VarintField(4, 1), VarintField(5, 5), Option(8));
            if (scope == "file_extension") { fileMembers.Add(LengthDelimitedField(7, extension)); }
            else { targetMembers.Add(LengthDelimitedField(6, extension)); }
        }
        var target = DescriptorMessage(targetName, targetMembers.ToArray());
        fileMembers.Add(LengthDelimitedField(4, unselected ? DescriptorMessage("Request") : target));
        fileMembers.Add(LengthDelimitedField(4, DescriptorMessage("Response")));
        if (unselected) { fileMembers.Add(LengthDelimitedField(4, target)); }

        var requestType = $".{package}.Request";
        var responseType = $".{package}.Response";
        var selectedMethod = DescriptorMethod("GetUser", requestType, responseType);
        if (scope == "method" && !unselected) { selectedMethod = Concat(selectedMethod, Option(4)); }
        var serviceMembers = new List<byte[]>
        {
            LengthDelimitedField(1, "Users"u8.ToArray()),
            LengthDelimitedField(2, selectedMethod)
        };
        if (scope == "method" && unselected)
        {
            serviceMembers.Add(LengthDelimitedField(2,
                Concat(DescriptorMethod("Other", requestType, responseType), Option(4))));
        }
        if (scope == "service" && !unselected) { serviceMembers.Add(Option(3)); }
        fileMembers.Add(LengthDelimitedField(6, Concat(serviceMembers.ToArray())));
        if (scope == "service" && unselected)
        {
            fileMembers.Add(LengthDelimitedField(6,
                Concat(LengthDelimitedField(1, "OtherUsers"u8.ToArray()), Option(3))));
        }
        if (edition is { } editionNumber) { fileMembers.Add(VarintField(14, (ulong)editionNumber)); }
        return LengthDelimitedField(1, Concat(fileMembers.ToArray()));
    }

    private static byte[] DescriptorEnumRange(int? start, int? end)
    {
        var fields = new List<byte[]>();
        if (start is { } first) { fields.Add(VarintField(1, unchecked((ulong)(long)first))); }
        if (end is { } last) { fields.Add(VarintField(2, unchecked((ulong)(long)last))); }
        return LengthDelimitedField(4, Concat(fields.ToArray()));
    }

    private static byte[] DescriptorOneof(string name) =>
        LengthDelimitedField(1, Encoding.UTF8.GetBytes(name));

    private static byte[] DescriptorOneofField(string name, int number, int? oneofIndex,
        int? label = 1, bool? proto3Optional = null, params byte[][] extraFields)
    {
        var members = new List<byte[]>
        {
            LengthDelimitedField(1, Encoding.UTF8.GetBytes(name)), VarintField(3, (ulong)number), VarintField(5, 5)
        };
        if (label is { } fieldLabel) { members.Add(VarintField(4, (ulong)fieldLabel)); }
        if (oneofIndex is { } index) { members.Add(VarintField(9, unchecked((ulong)(long)index))); }
        if (proto3Optional is { } optional) { members.Add(VarintField(17, optional ? 1UL : 0UL)); }
        members.AddRange(extraFields);
        return LengthDelimitedField(2, Concat(members.ToArray()));
    }

    [Test]
    [Arguments("sample", false)]
    [Arguments("other", true)]
    public async Task GrpcDescriptorSetRequiresUniqueQualifiedServicesAcrossFiles(string otherPackage, bool valid)
    {
        var otherFile = LengthDelimitedField(1, Concat(
            LengthDelimitedField(1, "other.proto"u8.ToArray()),
            LengthDelimitedField(2, Encoding.UTF8.GetBytes(otherPackage)),
            LengthDelimitedField(6, LengthDelimitedField(1, "Users"u8.ToArray())),
            LengthDelimitedField(12, "proto3"u8.ToArray())));
        await AssertDescriptorOutcomeAsync(Concat(CreateDescriptorSet(), otherFile), valid, "descriptor.duplicate");
    }

    private static async Task AssertDescriptorOutcomeAsync(byte[] document, bool valid,
        string diagnosticCode = "protobuf.oneof")
    {
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(valid
            ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (valid)
        {
            await Assert.That(validation.Diagnostics).IsEmpty();
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("sample.Request");
            await Assert.That(selection.GrpcOperation.ResponseType).IsEqualTo("sample.Response");
        }
        else
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(diagnosticCode);
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo(diagnosticCode);
            await Assert.That(selection.GrpcOperation).IsNull();
        }
    }

    private static async Task AssertDescriptorUnsupportedAsync(byte[] document, string diagnosticCode)
    {
        var validation = await new BuiltInDocumentValidator().ValidateAsync("gRPC/descriptor-set", document);
        var selection = ApiOperationDocumentResolver.Resolve("gRPC/descriptor-set", "application/octet-stream",
            document, Reference("sample.Users", "GetUser"));

        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(diagnosticCode);
        await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(selection.Diagnostic!.Code).IsEqualTo(diagnosticCode);
        await Assert.That(selection.GrpcOperation).IsNull();
    }

    private static byte[] DescriptorField(string? name, int? number, int? label = 1, int? type = 5,
        string? typeName = null, string? extendee = null, string? defaultValue = null,
        params byte[][] extraFields)
    {
        var members = new List<byte[]>();
        if (name is not null) { members.Add(LengthDelimitedField(1, Encoding.UTF8.GetBytes(name))); }
        if (number is not null) { members.Add(VarintField(3, (ulong)number.Value)); }
        if (label is not null) { members.Add(VarintField(4, (ulong)label.Value)); }
        if (type is not null) { members.Add(VarintField(5, (ulong)type.Value)); }
        if (typeName is not null) { members.Add(LengthDelimitedField(6, Encoding.UTF8.GetBytes(typeName))); }
        if (extendee is not null) { members.Add(LengthDelimitedField(2, Encoding.UTF8.GetBytes(extendee))); }
        if (defaultValue is not null) { members.Add(LengthDelimitedField(7, Encoding.UTF8.GetBytes(defaultValue))); }
        members.AddRange(extraFields);
        return LengthDelimitedField(2, Concat(members.ToArray()));
    }

    private static byte[] DescriptorReservedName(string name) =>
        LengthDelimitedField(10, Encoding.UTF8.GetBytes(name));

    private static byte[] DescriptorReservedRange(int? start, int? end) =>
        LengthDelimitedField(9, DescriptorRange(start, end));

    private static byte[] DescriptorExtensionRange(int? start, int? end) =>
        LengthDelimitedField(5, DescriptorRange(start, end));

    private static byte[] DescriptorRange(int? start, int? end)
    {
        var fields = new List<byte[]>();
        if (start is not null) { fields.Add(VarintField(1, (ulong)start.Value)); }
        if (end is not null) { fields.Add(VarintField(2, (ulong)end.Value)); }
        return Concat(fields.ToArray());
    }

    private static byte[] VarintField(int fieldNumber, ulong value)
    {
        using var field = new MemoryStream();
        WriteVarint(field, (ulong)(fieldNumber << 3));
        WriteVarint(field, value);
        return field.ToArray();
    }

    private static byte[] CreateDescriptorSetWithDependencyIndexes(int field, int dependencyCount, bool packed,
        params long[] indexes)
    {
        var names = Enumerable.Range(1, dependencyCount).Select(index => $"dependency{index}.proto").ToArray();
        var dependencyIndexes = packed
            ? LengthDelimitedField(field, DescriptorPackedIndexes(indexes))
            : Concat(indexes.Select(index => VarintField(field, unchecked((ulong)index))).ToArray());
        var extra = Concat([.. names.Skip(1).Select(name => LengthDelimitedField(3, Encoding.UTF8.GetBytes(name))),
            dependencyIndexes]);
        var root = CreateDescriptorSet(dependency: names.FirstOrDefault(), additionalFileField: extra);
        return Concat([root, .. names.Select(name => LengthDelimitedField(1, DescriptorFile(name, "external")))]);
    }

    private static byte[] DescriptorPackedIndexes(IEnumerable<long> indexes)
    {
        using var buffer = new MemoryStream();
        foreach (var index in indexes)
        {
            WriteVarint(buffer, unchecked((ulong)index));
        }
        return buffer.ToArray();
    }

    private static byte[] LengthDelimitedField(int fieldNumber, byte[] value)
    {
        using var field = new MemoryStream();
        WriteVarint(field, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(field, (ulong)value.Length);
        field.Write(value);
        return field.ToArray();
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
    }

    private static byte[] Concat(params byte[][] values)
    {
        using var result = new MemoryStream();
        foreach (var value in values)
        {
            result.Write(value);
        }

        return result.ToArray();
    }
}
