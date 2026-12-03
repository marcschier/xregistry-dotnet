// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class AvroValidationTests
{
    [Test]
    [Arguments("AvroProtocol/1.12.0", "application/json; charset=utf-8", true)]
    [Arguments("AvroProtocol/1.12.0", "text/plain", false)]
    [Arguments("AvroProtocol/1.12.0", "application/json; charset=iso-8859-1", false)]
    [Arguments("AvroIDL/1.12.0", "text/plain; charset=utf-8", true)]
    [Arguments("AvroIDL/1.12.0", "application/json", false)]
    [Arguments("AvroIDL/1.12.0", "text/plain; charset=utf-16", false)]
    public async Task BuiltInAvroApiValidationHonorsTheDeclaredRepresentation(
        string format, string mediaType, bool valid)
    {
        var source = format == "AvroProtocol/1.12.0"
            ? """{"protocol":"Receipts","messages":{"Get":{"request":[],"response":"null"}}}"""
            : "protocol Receipts { void Get(); }";
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(source),
            new() { DocumentContentType = mediaType });

        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(valid ? null : "contenttype.unsupported");
    }

    [Test]
    [Arguments("\"Failure\"", true)]
    [Arguments("""{"type":"error","name":"InlineFailure","fields":[]}""", false)]
    [Arguments("""{"type":"Failure"}""", false)]
    public async Task AvroProtocolErrorsMustReferenceDeclaredTypesByName(string error, bool valid)
    {
        var source = """
            {"protocol":"Receipts","types":[{"type":"error","name":"Failure","fields":[]}],
             "messages":{"Get":{"request":[],"response":"null","errors":[ERROR]}}}
            """.Replace("ERROR", error, StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(source);
        var validation = await new BuiltInDocumentValidator().ValidateAsync("AvroProtocol/1.12.0", bytes);
        var selection = ApiOperationDocumentResolver.Resolve("AvroProtocol/1.12.0", "application/json",
            bytes, ApiOperationReference.Parse("/apigroups/g/apis/receipts#operations/Get"));

        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(selection.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (!valid)
        {
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("avro.error");
            await Assert.That(selection.Diagnostic!.Path).IsEqualTo("$/messages/Get/errors/0");
        }
    }

    [Test]
    [Arguments("AvroProtocol/1.12.0", "Receipt", true)]
    [Arguments("avroprotocol/1.12.0", "Receipt", true)]
    [Arguments("AvroProtocol/1.12.0", "Missing", false)]
    public async Task BuiltInAvroProtocolValidationChecksNativeTypesWithoutVendorNamespacePolicy(
        string format, string response, bool valid)
    {
        var source = $$$$"""
            {"protocol":"Receipts","namespace":"io.xregistry.example",
             "types":[{"type":"record","name":"Receipt","fields":[]}],
             "messages":{"Get":{"request":[],"response":"{{{{response}}}}"}}}
            """;
        var bytes = Encoding.UTF8.GetBytes(source);
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, bytes);

        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (valid)
        {
            var vendor = BuiltInDocumentValidator.ValidateVendorAvroProtocol(bytes);
            await Assert.That(vendor.Diagnostics.Single().Code).IsEqualTo("avro.vendor_namespace");
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/messages/Get/response");
        }
    }

    [Test]
    [Arguments("""{"type":"record","name":"R","namespace":"io.xregistry","fields":[]}""", "$/name")]
    [Arguments("""{"type":"fixed","name":"io.xregistry.vendor.F","namespace":"vendor","size":1}""", "$/name")]
    [Arguments("""
        {"type":"record","name":"vendor.Parent","fields":[
          {"name":"nested","type":{"type":"array","items":{"type":"enum","name":"E","namespace":"io.xregistry.a","symbols":["A"]}}}]}
        """, "$/fields/0/type/items/name")]
    [Arguments("""{"type":"record","name":"vendor.R","namespace":"io.xregistry","fields":[]}""", null)]
    [Arguments("""{"type":"fixed","name":"F","namespace":"io.xregistry_vendor","size":1}""", null)]
    [Arguments("""{"type":"fixed","name":"io.xregistry","size":1}""", null)]
    [Arguments("""{"type":"enum","name":"E","namespace":"io.XRegistry","symbols":["A"]}""", null)]
    public async Task VendorNamespacePolicyUsesEffectiveDeclarationNamesWithoutChangingGenericAvro(string schema,
        string? rejectedPath)
    {
        var validator = new BuiltInDocumentValidator();
        var bytes = Encoding.UTF8.GetBytes(schema);
        foreach (var format in new[] { "Avro/1.8.2", "Avro/1.11.0" })
        {
            await Assert.That((await validator.ValidateAsync(format, bytes)).Status)
                .IsEqualTo(DocumentValidationStatus.Valid);
            var result = BuiltInDocumentValidator.ValidateVendorAvroSchema(format, bytes);
            if (rejectedPath is null)
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.vendor_namespace");
                await Assert.That(result.Diagnostics.Single().Path).IsEqualTo(rejectedPath);
            }
        }
    }

    [Test]
    [Arguments("""{"protocol":"P","namespace":"io.xregistry","types":[{"type":"error","name":"Fault","fields":[]}]}""", "$/types/0/name")]
    [Arguments("""{"protocol":"io.xregistry.sub.P","namespace":"vendor","types":[{"type":"fixed","name":"F","size":1}]}""", "$/types/0/name")]
    [Arguments("""{"protocol":"io.xregistry.P","types":[{"type":"enum","name":"vendor.E","symbols":["A"]}]}""", null)]
    [Arguments("""{"protocol":"P","namespace":"io.xregistry_vendor","types":[{"type":"enum","name":"E","symbols":["A"]}]}""", null)]
    [Arguments("""
        {"protocol":"vendor.P","messages":{"call":{"request":[{"name":"arg","type":
          {"type":"record","name":"io.xregistry.Arg","fields":[]}}],"response":"null"}}}
        """, "$/messages/call/request/0/type/name")]
    public async Task VendorNamespacePolicyChecksEffectiveProtocolTypeDeclarations(string protocol, string? rejectedPath)
    {
        var result = BuiltInDocumentValidator.ValidateVendorAvroProtocol(Encoding.UTF8.GetBytes(protocol));
        if (rejectedPath is null)
        {
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.vendor_namespace");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo(rejectedPath);
        }
    }

    [Test]
    [Arguments("direct")]
    [Arguments("hidden")]
    [Arguments("schema-only")]
    public async Task VendorNamespacePolicyChecksImportedAndHiddenAvroIdlTypeDeclarations(string route)
    {
        const string imported = "https://schemas.example/wrapper.avdl";
        const string nested = "https://schemas.example/nested.avdl";
        const string child = "https://schemas.example/types.avpr";
        var root = route == "direct"
            ? """protocol Root { import protocol "https://schemas.example/types.avpr"; string Get(); }"""
            : """protocol Root { import idl "https://schemas.example/wrapper.avdl"; string Get(); }""";
        var bytes = Encoding.UTF8.GetBytes(root);
        foreach (var ns in new[] { "vendor.example", "io.xregistry.vendor" })
        {
            var calls = new List<string>();
            var options = new DocumentValidationOptions
            {
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    var source = uri switch
                    {
                        imported when route == "schema-only" => """import protocol "types.avpr";""",
                        imported => """import idl "nested.avdl";""",
                        nested => """protocol Nested { import protocol "types.avpr"; }""",
                        child => $$$$"""
                            {"protocol":"Imported","namespace":"{{{{ns}}}}","messages":{"Call":{
                              "request":[{"name":"arg","type":{"type":"record","name":"Arg","fields":[]}}],
                              "response":"null"}}}
                            """,
                        _ => throw new InvalidOperationException(uri)
                    };
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(source));
                }
            };
            await Assert.That((await new BuiltInDocumentValidator().ValidateAsync("AvroIDL/1.12.0", bytes, options)).Status)
                .IsEqualTo(DocumentValidationStatus.Valid);
            calls.Clear();
            var result = await BuiltInDocumentValidator.ValidateVendorAvroIdlAsync(bytes, options);
            var valid = ns == "vendor.example";
            await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
            if (!valid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.vendor_namespace");
                await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/messages/Call/request/0/type/name");
            }
            string[] expectedImports = route switch
            {
                "direct" => [child],
                "schema-only" => [imported, child],
                _ => [imported, nested, child]
            };
            await Assert.That(calls.SequenceEqual(expectedImports)).IsTrue();
        }
    }

    [Test]
    [Arguments(false, "io.xregistry", false)]
    [Arguments(true, "io.xregistry.vendor", false)]
    [Arguments(true, "io.xregistry_vendor", true)]
    public async Task VendorNamespacePolicyChecksRootAndImportedSchemaTypesInAvroIdl(bool importSchema, string ns, bool valid)
    {
        var root = importSchema
            ? """protocol Root { import schema "https://schemas.example/row.avsc"; string Get(); }"""
            : $$"""@namespace("{{ns}}") protocol Root { record Row {} string Get(); }""";
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) => uri == "https://schemas.example/row.avsc"
                ? ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                    $$"""{"type":"record","name":"Row","namespace":"{{ns}}","fields":[]}"""))
                : throw new InvalidOperationException(uri)
        };
        var result = await BuiltInDocumentValidator.ValidateVendorAvroIdlAsync(Encoding.UTF8.GetBytes(root), options);
        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.vendor_namespace");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/types/0/name");
        }
    }

    [Test]
    public async Task VendorNamespacePolicyRetainsSchemaErrorsAndRejectsUnsupportedFormats()
    {
        var invalid = BuiltInDocumentValidator.ValidateVendorAvroSchema("Avro/1.11.0",
            """{"type":"fixed","name":"io.xregistry.F","size":-1}"""u8.ToArray());
        await Assert.That(invalid.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(invalid.Diagnostics.Single().Code).IsEqualTo("avro.fixed_size");
        var unsupported = BuiltInDocumentValidator.ValidateVendorAvroSchema("AvroIDL/1.12.0", ReadOnlyMemory<byte>.Empty);
        await Assert.That(unsupported.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(unsupported.Diagnostics.Single().Code).IsEqualTo("format.unsupported");
    }

    [Test]
    [Arguments("""{"type":"int","logicalType":"date"}""")]
    [Arguments("""{"type":"int","logicalType":"time-millis"}""")]
    [Arguments("""{"type":"long","logicalType":"time-micros"}""")]
    [Arguments("""{"type":"long","logicalType":"timestamp-millis"}""")]
    [Arguments("""{"type":"long","logicalType":"timestamp-micros"}""")]
    [Arguments("""{"type":"long","logicalType":"local-timestamp-millis"}""")]
    [Arguments("""{"type":"long","logicalType":"local-timestamp-micros"}""")]
    [Arguments("""{"type":"string","logicalType":"uuid"}""")]
    [Arguments("""{"type":"fixed","name":"Duration","size":12,"logicalType":"duration"}""")]
    [Arguments("""{"type":"fixed","name":"Duration","size":11,"logicalType":"duration"}""")]
    [Arguments("""{"type":"int","logicalType":"uuid"}""")]
    [Arguments("""{"type":"string","logicalType":"future-type","precision":{"extension":true}}""")]
    [Arguments("""{"type":"bytes","logicalType":"Decimal","precision":4,"scale":2}""")]
    [Arguments("""{"type":"string","logicalType":""}""")]
    [Arguments("""{"type":"array","items":{"type":"long","logicalType":"timestamp-micros"},"logicalType":"future-array"}""")]
    [Arguments("""{"type":"record","name":"R","logicalType":"future-record","fields":[{"name":"next","type":["null","R"],"default":null}]}""")]
    public async Task NonDecimalLogicalAnnotationsUseTheirUnderlyingWireSchemaInBothDataProfiles(string schema)
    {
        foreach (var format in new[] { "Avro/1.8.2", "Avro/1.11.0" })
        {
            var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(schema));
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments("""{"type":"Missing","logicalType":"future"}""", "avro.unknown_name", "$/type")]
    [Arguments("""{"type":"string","logicalType":3}""", "schema.string", "$/logicalType")]
    [Arguments("""{"type":"fixed","name":"F","size":-1,"logicalType":"duration"}""", "avro.fixed_size", "$/size")]
    [Arguments("""{"type":"array","logicalType":"future"}""", "schema.required", "$/items")]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"v","type":{"type":"int","logicalType":"date"},"default":2147483648}]}""",
        "avro.default", "$/fields/0/default")]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"v","type":{"type":"string","logicalType":"uuid"},"default":0}]}""",
        "avro.default", "$/fields/0/default")]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"v","type":{"type":"fixed","name":"D","size":12,"logicalType":"duration"},"default":"short"}]}""",
        "avro.default", "$/fields/0/default")]
    public async Task LogicalAnnotationsNeverBypassUnderlyingTypeAndDefaultChecks(string schema, string code, string path)
    {
        foreach (var format in new[] { "Avro/1.8.2", "Avro/1.11.0" })
        {
            var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(schema));
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo(path);
        }
    }

    [Test]
    [Arguments("""{"type":"bytes","logicalType":"decimal","precision":4,"scale":2}""")]
    [Arguments("""{"type":"bytes","logicalType":"decimal","precision":4,"scale":5}""")]
    [Arguments("""{"type":"fixed","name":"D","size":2,"logicalType":"decimal","precision":4}""")]
    public async Task DecimalAnnotationsUseUnderlyingWireSchemasWithoutConvertingValues(string schema)
    {
        foreach (var format in new[] { "Avro/1.8.2", "Avro/1.11.0" })
        {
            var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(schema));
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(1000)]
    [Arguments(int.MaxValue)]
    public async Task FixedDecimalCapacityCannotReachUnreservedIntegerExpansion(int size)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("Avro/1.11.0",
            Encoding.UTF8.GetBytes($$"""{"type":"fixed","name":"D","size":{{size}},"logicalType":"decimal","precision":1}"""));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
    }

    [Test]
    public async Task DecimalDefaultsRemainUnderlyingBytesRatherThanHostDecimalValues()
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("Avro/1.11.0", """
            {"type":"record","name":"R","fields":[
              {"name":"amount","type":{"type":"bytes","logicalType":"decimal","precision":1000,"scale":999},"default":"\u00ff"},
              {"name":"fixed","type":{"type":"fixed","name":"D","size":2,"logicalType":"decimal","precision":4},"default":"\u0000\u0001"}]}
            """u8.ToArray());
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate)]
    [Arguments(0, DocumentValidationStatus.Valid)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    public async Task FixedDecimalIntegerReservationsHonorTheExactCumulativeWorkBoundary(
        int delta, DocumentValidationStatus status)
    {
        var bytes = """{"type":"fixed","name":"D","size":2,"logicalType":"decimal","precision":4}"""u8.ToArray();
        var result = await new BuiltInDocumentValidator().ValidateAsync("Avro/1.11.0", bytes,
            new() { MaxWork = bytes.Length + 1 + 4 + 9 + 25 + delta });
        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Valid) { await Assert.That(result.Diagnostics.Count).IsEqualTo(0); }
        else { await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work"); }
    }

    [Test]
    [Arguments("\"long\"", DocumentValidationStatus.Valid)]
    [Arguments("""{"type":"record","name":"events.Order","fields":[{"name":"id","type":"long"},{"name":"next","type":["null","events.Order"],"default":null}]}""", DocumentValidationStatus.Valid)]
    [Arguments("""[{"type":"record","name":"First","fields":[]},{"type":"record","name":"Second","fields":[]}]""", DocumentValidationStatus.Valid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"a","type":{"type":"array","items":"int"},"default":[1,2]},{"name":"m","type":{"type":"map","values":"boolean"},"default":{"k":true}}]}""", DocumentValidationStatus.Valid)]
    [Arguments("""{"type":"fixed","name":"Digest","size":16}""", DocumentValidationStatus.Valid)]
    [Arguments("""{"type":"enum","name":"State","symbols":["OPEN","CLOSED"],"default":"OPEN"}""", DocumentValidationStatus.Valid)]
    [Arguments("""{"type":"record","name":"9bad","fields":[]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"record","name":"R","namespace":"bad..namespace","fields":[]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"x","type":"int"},{"name":"x","type":"string"}]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"x","type":"Missing"}]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""["int","int"]""", DocumentValidationStatus.Invalid)]
    [Arguments("""["null",["int","string"]]""", DocumentValidationStatus.Invalid)]
    [Arguments("""[{"type":"array","items":"int"},{"type":"array","items":"string"}]""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"x","type":["null","string"],"default":"wrong-first-branch"}]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"x","type":"int","default":2147483647}]}""", DocumentValidationStatus.Valid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"x","type":"int","default":2147483648}]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"x","type":"long","default":9223372036854775807}]}""", DocumentValidationStatus.Valid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"x","type":"long","default":9223372036854775808}]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"enum","name":"State","symbols":["OPEN","OPEN"]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"enum","name":"State","symbols":["OPEN"],"default":"MISSING"}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"fixed","name":"Bad","size":-1}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"array"}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"map","values":42}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"x","type":"bytes","default":"\u0100"}]}""", DocumentValidationStatus.Invalid)]
    [Arguments("""{"type":"bytes","logicalType":"decimal","precision":10,"scale":2}""", DocumentValidationStatus.Valid)]
    public async Task AvroSchemaGrammarNamesUnionsAndDefaultsAreChecked(string schema, DocumentValidationStatus expected)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("Avro/1.11.0", Encoding.UTF8.GetBytes(schema));
        await Assert.That(result.Status).IsEqualTo(expected);
    }

    [Test]
    public async Task Release182DoesNotInventEnumDefaultResolution()
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("avro/1.8.2",
            Encoding.UTF8.GetBytes("""{"type":"record","name":"R","fields":[{"name":"id","type":"long"}]}"""));
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("Avro/1.8.2")]
    [Arguments("Avro/1.11.0")]
    public async Task OlderDataSchemaProfilesRetainFirstBranchUnionDefaultValidation(string format)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, """
            {"type":"record","name":"R","fields":[
              {"name":"id","type":["null","string"],"default":"later-branch"}]}
            """u8.ToArray());
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("avro.default");
    }

    [Test]
    [Arguments("Avro/1.8.2")]
    [Arguments("Avro/1.11.0")]
    public async Task ProtocolErrorDefinitionsDoNotBecomeDataSchemaTypes(string format)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(format,
            """{"type":"error","name":"Denied","fields":[]}"""u8.ToArray());
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("avro.unknown_name");
    }

    [Test]
    public async Task AvroIdlValidatorAcceptsValidProtocol()
    {
        const string protocol = """
            protocol Greeter {
              string Get(string name);
            }
            """;

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("AvroIDL/1.11.0")]
    [Arguments("AvroIDL/1.12.1")]
    [Arguments("AvroID/1.12.0")]
    public async Task AvroIdlValidatorRejectsUnsupportedProfiles(string format)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            format, "protocol Greeter { string Get(); }"u8.ToArray());

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("format.unsupported");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$");
    }

    [Test]
    [Arguments("protocol Broken { string Get(")]
    [Arguments("protocol Invalid { Missing Get(); }")]
    [Arguments("protocol Invalid { record Value { void field; } Value Get(); }")]
    [Arguments("protocol Invalid { record Value { int count = \"wrong\"; } Value Get(); }")]
    public async Task AvroIdlValidatorReportsInvalidSyntaxTypesAndDefaults(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Count).IsGreaterThan(0);
        await Assert.That(result.Diagnostics[0].Code).IsNotEqualTo("");
        await Assert.That(result.Diagnostics[0].Path).IsNotEqualTo("");
        await Assert.That(result.Diagnostics[0].Detail.Length).IsGreaterThan(0);
    }

    [Test]
    [Arguments("""protocol Example { fixed Digest(16) string Get(); }""")]
    [Arguments("""protocol Example { enum State { READY } = READY string Get(); }""")]
    [Arguments("""protocol Example { enum State { READY, } State Get(); }""")]
    [Arguments("""protocol Example { record Item {}; string Get(); }""")]
    [Arguments("""protocol Example { string Get(); };""")]
    public async Task AvroIdlValidatorRejectsIncorrectDeclarationTerminators(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments("""namespace example; protocol Example { string Get(); }""")]
    [Arguments("""schema string; protocol Example { string Get(); }""")]
    [Arguments("""record Item {} protocol Example { string Get(); }""")]
    [Arguments("""protocol Example { string Get(); } record Item {}""")]
    [Arguments("""schema string; namespace example;""")]
    [Arguments("""record Item {} namespace example;""")]
    [Arguments("""record Item {} schema string;""")]
    [Arguments("""namespace example; record Item {} schema string;""")]
    public async Task AvroIdlValidatorRejectsOutOfOrderRootDeclarations(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments("""import idl "https://schemas.example/empty.avdl"; protocol Example { string Get(); }""")]
    [Arguments("""import idl "https://schemas.example/empty.avdl"; namespace example;""")]
    [Arguments("""import idl "https://schemas.example/empty.avdl"; schema string;""")]
    public async Task AvroIdlValidatorRejectsDeclarationsAfterTopLevelImport(string protocol)
    {
        var calls = 0;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Item {}"u8.ToArray());
            }
        };
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("protocol Example { string Get(); }\u001a")]
    [Arguments("protocol Example { string Get(); }\u001a @broken(\"")]
    [Arguments("protocol Example { // \u001a comment\n string Get(string value = \"before\u001aafter\"); }")]
    [Arguments("protocol\tExample\f{\r\n string Get(); }")]
    public async Task AvroIdlValidatorAcceptsEndOfFileMarkerAndGrammarWhitespace(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("protocol Example { string Get(); \u001a }")]
    [Arguments("protocol\u00a0Example { string Get(); }")]
    [Arguments("protocol Example {\vstring Get(); }")]
    public async Task AvroIdlValidatorRejectsIncompleteDocumentsAndNonGrammarWhitespace(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments("""protocol example . Example { string Get(); }""")]
    [Arguments("""protocol example. Example { string Get(); }""")]
    [Arguments("""protocol example/* comment */.Example { string Get(); }""")]
    [Arguments("""protocol example./* comment */Example { string Get(); }""")]
    [Arguments("""@example . note(1) protocol Example { string Get(); }""")]
    [Arguments("""@example. note(1) protocol Example { string Get(); }""")]
    [Arguments("""@example - note(1) protocol Example { string Get(); }""")]
    [Arguments("""@example- note(1) protocol Example { string Get(); }""")]
    public async Task AvroIdlValidatorRejectsTriviaInsideIdentifiers(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments("protocol Example { @\u03b1-\U00010400(1) string Get(); }")]
    [Arguments("protocol Example { @`\U00010400\u0301`(1) string Get(); }")]
    [Arguments("protocol Example { string Get(string _value); }")]
    [Arguments("protocol Example { @a\u0301(1) string Get(); }")]
    public async Task AvroIdlValidatorAcceptsUnicodePropertiesAndLeadingUnderscores(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("\u0301item")]
    [Arguments("\u037aitem")]
    [Arguments("\U0001f600item")]
    [Arguments("\U0002ebf0item")]
    public async Task AvroIdlValidatorRejectsNonXidAndLaterUnicodeIdentifiers(string name)
    {
        var protocol = $"protocol Example {{ @{name}(1) string Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AvroIdlUnicodeIdentifierTraversalRespectsTheWorkBudget(bool escaped)
    {
        var name = new string('\u03b1', 1_000);
        if (escaped) { name = "`" + name + "`"; }
        var protocol = $"protocol Example {{ @{name}(1) string Get() }}";
        var bytes = Encoding.UTF8.GetBytes(protocol);
        var options = new DocumentValidationOptions { MaxWork = bytes.Length + 100 };

        var bounded = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes, options);
        await Assert.That(bounded.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(bounded.Diagnostics.Single().Code).IsEqualTo("limit.work");

        var unrestricted = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes);
        await Assert.That(unrestricted.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(unrestricted.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    public async Task AvroIdlUnicodeIdentifierPartObservesCancellation()
    {
        var value = string.Concat(Enumerable.Repeat("\U00010400", 2_000));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await Task.Yield();
            AvroIdlIdentifier.IsPart(value, cancellation.Token);
        });
    }

    [Test]
    [Arguments("""protocol Broken { string Get(string value = "\uD800"); }""")]
    [Arguments("""protocol Broken { string Get(string value = "\uDC00"); }""")]
    [Arguments("""protocol Broken { string Get(string value = "\uD800A"); }""")]
    [Arguments("""protocol Broken { string Get(string value = "\uD800\u0041"); }""")]
    [Arguments("""protocol Broken { string Get(map<string> value = {"\uD800":"x"}); }""")]
    [Arguments("""protocol Broken { @label("\uDC00") string Get(); }""")]
    [Arguments("""protocol Broken { import idl "\uD800"; string Get(); }""")]
    public async Task AvroIdlValidatorReportsInvalidSurrogateEscapes(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$");
    }

    [Test]
    [Arguments("""protocol Example { void Get(@custom(1) union { null, string } value); }""")]
    [Arguments("""protocol Example { record Item { @custom(1) union { null, string } value; } Item Get(); }""")]
    [Arguments("""protocol Example { void Get(array<@custom(1) union { null, string }> values); }""")]
    public async Task AvroIdlValidatorReportsUnsupportedUnionAnnotations(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.union_annotation");
    }

    [Test]
    [Arguments("""protocol Example { void Get(string /** Name. */ @aliases(["old"]) name); }""")]
    [Arguments("""protocol Example { void Get(string value = "\uD83D\uDE80", double number = -1.25e+2); }""")]
    public async Task AvroIdlValidatorAcceptsParameterDocumentationAndJsonLiterals(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("protocol Example { fixed Digest(0x10); decimal(0x10, 010) Get(Digest input); }")]
    [Arguments("protocol Example { long Get(long value = -0x8000000000000000L); }")]
    [Arguments("protocol Example { double Get(double value = 0x1.8p2); }")]
    [Arguments("protocol Example { double Get(double value = +.5f); }")]
    [Arguments("protocol Example { @number(0x10000000000000000) double Get(double value = 9223372036854775808); }")]
    public async Task AvroIdlValidatorAcceptsRepresentableNumericLiteralForms(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("1.0")]
    [Arguments("1e0")]
    [Arguments("1f")]
    [Arguments("0x1p0")]
    public async Task AvroIdlValidatorRejectsFloatingLiteralForIntegerDefaults(string literal)
    {
        var protocol = $"protocol Example {{ string Get(int value = {literal}); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.default");
    }

    [Test]
    [Arguments("""protocol Example { string Get(union { null, string } value = "later"); }""")]
    [Arguments("""protocol Example { record Item { union { int, double } value = 1.0; } string Get(); }""")]
    public async Task AvroIdlValidatorRequiresFirstUnionBranchForDefaults(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.default");
    }

    [Test]
    [Arguments("""protocol Example { string Get(@precision(4.0) decimal(4) value); }""")]
    [Arguments("""protocol Example { string Get(@scale(-0.0) decimal(4) value); }""")]
    public async Task AvroIdlValidatorReportsFloatingIntrinsicAnnotationConflicts(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.annotation_conflict");
    }

    [Test]
    [Arguments("""protocol Example { string Get(string value = "\377\400"); }""")]
    [Arguments("""protocol Example { @label("it\'s") string Get(); }""")]
    public async Task AvroIdlValidatorAcceptsJavaStringEscapes(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AvroIdlStringTraversalRespectsTheWorkBudgetBeforeLaterSyntax()
    {
        var protocol = "protocol Example { string Get(string value = \"" + new string('a', 1_000) + "\") }";
        var bytes = Encoding.UTF8.GetBytes(protocol);
        var options = new DocumentValidationOptions { MaxWork = bytes.Length + 100 };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes, options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");

        var unrestricted = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes);
        await Assert.That(unrestricted.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(unrestricted.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments("08", "avroidl.syntax", DocumentValidationStatus.Invalid)]
    [Arguments("NaN", "avroidl.nonfinite", DocumentValidationStatus.Unsupported)]
    [Arguments("-Infinity", "avroidl.nonfinite", DocumentValidationStatus.Unsupported)]
    [Arguments("0x1p1024", "avroidl.nonfinite", DocumentValidationStatus.Unsupported)]
    public async Task AvroIdlValidatorReportsInvalidAndNonFiniteNumericLiterals(
        string literal, string code, DocumentValidationStatus status)
    {
        var protocol = $"protocol Example {{ double Get(double value = {literal}); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(1023, DocumentValidationStatus.Valid)]
    [Arguments(1024, DocumentValidationStatus.Valid)]
    [Arguments(1025, DocumentValidationStatus.Indeterminate)]
    public async Task AvroIdlValidatorBoundsGeneratedDecimalIntegerTokens(
        int digits, DocumentValidationStatus status)
    {
        var protocol = $"protocol Example {{ @number({new string('9', digits)}) string Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Valid) { await Assert.That(result.Diagnostics.Count).IsEqualTo(0); }
        else { await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.number"); }
    }

    [Test]
    [Arguments(1023, DocumentValidationStatus.Valid)]
    [Arguments(1024, DocumentValidationStatus.Indeterminate)]
    public async Task AvroIdlValidatorCountsNegativeSignsInGeneratedIntegerTokens(
        int digits, DocumentValidationStatus status)
    {
        var protocol = $"protocol Example {{ @number(-{new string('9', digits)}) string Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Valid) { await Assert.That(result.Diagnostics.Count).IsEqualTo(0); }
        else { await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.number"); }
    }

    [Test]
    [Arguments(850, DocumentValidationStatus.Valid)]
    [Arguments(851, DocumentValidationStatus.Indeterminate)]
    public async Task AvroIdlValidatorBoundsConvertedHexadecimalIntegerTokens(
        int digits, DocumentValidationStatus status)
    {
        var protocol = $"protocol Example {{ @number(0x{new string('f', digits)}) string Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol), new() { MaxWork = 2_000_000 });

        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Valid) { await Assert.That(result.Diagnostics.Count).IsEqualTo(0); }
        else { await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.number"); }
    }

    [Test]
    public async Task AvroIdlValidatorCountsNegativeSignsInConvertedIntegerTokens()
    {
        var protocol = $"protocol Example {{ @number(-0x{new string('f', 850)}) string Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol), new() { MaxWork = 2_000_000 });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.number");
    }

    [Test]
    [Arguments("0x1")]
    [Arguments("01")]
    public async Task AvroIdlLargeIntegerConversionRespectsTheWorkBudget(string prefix)
    {
        var literal = prefix + new string('0', 400);
        var protocol = $"protocol Example {{ @number({literal}) string Get(); }}";
        var bytes = Encoding.UTF8.GetBytes(protocol);
        var limited = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes, new() { MaxWork = bytes.Length * 3L });

        await Assert.That(limited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(limited.Diagnostics.Single().Code).IsEqualTo("limit.work");

        var unrestricted = await new BuiltInDocumentValidator().ValidateAsync("AvroIDL/1.12.0", bytes);
        await Assert.That(unrestricted.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(unrestricted.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("0x", 'f')]
    [Arguments("0", '7')]
    public async Task AvroIdlRejectsObviouslyOversizedRadixNumbersBeforeConversion(string prefix, char digit)
    {
        var protocol = $"protocol Example {{ @number({prefix}{new string(digit, 2_049)}) string Get(); }}";
        var bytes = Encoding.UTF8.GetBytes(protocol);
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes, new() { MaxWork = bytes.Length * 3L });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.number");
    }

    [Test]
    public async Task AvroIdlLeadingZeroesDoNotExceedTheGeneratedNumberLimit()
    {
        var protocol = $"protocol Example {{ @number(0x{new string('0', 2_049)}1) string Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("float", 39)]
    [Arguments("double", 309)]
    public async Task AvroIdlRejectsIntegerDefaultsOutsideFloatingTypeRange(string type, int zeroes)
    {
        var literal = "1" + new string('0', zeroes);
        var protocol = $"protocol Example {{ string Get({type} value = {literal}); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.default");
    }

    [Test]
    public async Task AvroIdlLargeIntegerValidationObservesCancellation()
    {
        var protocol = $"protocol Example {{ @number(0x1{new string('f', 400)}) string Get(); }}";
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol), cancellationToken: cancellation.Token));
    }

    [Test]
    public async Task AvroIdlHexadecimalFloatConversionRespectsTheWorkBudget()
    {
        var literal = "0x1." + new string('0', 4_000) + "1p0";
        var protocol = $"protocol Example {{ double Get(double value = {literal}); }}";
        var bytes = Encoding.UTF8.GetBytes(protocol);
        var options = new DocumentValidationOptions { MaxWork = bytes.Length * 3L };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes, options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");

        var unrestricted = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes);
        await Assert.That(unrestricted.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(unrestricted.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("protocol Invalid { array<string>? Get(); }", "avroidl.syntax")]
    [Arguments("protocol Invalid { map<string>? Get(); }", "avroidl.syntax")]
    [Arguments("protocol Invalid { union { null, string }? Get(); }", "avroidl.syntax")]
    [Arguments("protocol Invalid { union { string?, int } Get(); }", "avro.union")]
    public async Task AvroIdlValidatorRejectsNullableComplexTypesAndNestedUnions(
        string protocol, string expectedCode)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo(expectedCode);
    }

    [Test]
    [Arguments("protocol Invalid { @custom() void Ping(); }")]
    [Arguments("protocol Invalid { @custom(1, 2) void Ping(); }")]
    [Arguments("protocol Invalid { enum State { @custom() READY } string Get(); }")]
    public async Task AvroIdlValidatorRequiresOneJsonValuePerAnnotation(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics[0].Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments("""@messages({}) protocol Example { string Get(); }""")]
    [Arguments("""protocol Example { @name("Changed") record Item {} string Get(); }""")]
    [Arguments("""protocol Example { @response("long") string Get(); }""")]
    [Arguments("""protocol Example { string Get(string @default("changed") value); }""")]
    [Arguments("""protocol Example { string Get(@type("long") int value); }""")]
    public async Task AvroIdlValidatorReportsStructuralAnnotationsAsUnsupported(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.reserved_property");
    }

    [Test]
    public async Task AvroIdlValidatorReportsEnumSymbolAnnotationsAsUnsupported()
    {
        const string protocol = """protocol Example { enum State { @label("ready") READY } State Get(); }""";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.enum_symbol_annotation");
    }

    [Test]
    public async Task AvroIdlValidatorAllowsNonStructuralProtocolMetadata()
    {
        const string protocol = """@errors(["metadata"]) @doc("Protocol") protocol Example { string Get(); }""";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    [Arguments("protocol Invalid { decimal(0) Get(); }", "avroidl.decimal")]
    [Arguments("protocol Invalid { decimal(3, 4) Get(); }", "avroidl.decimal")]
    [Arguments("protocol Invalid { record Value {} record Container { @custom(1) Value item; } string Get(); }",
        "avroidl.type_annotation")]
    [Arguments("protocol Invalid { string Ping() oneway; }", "avro.one_way")]
    [Arguments("protocol Invalid { error Failure {} void Ping() throws Failure oneway; }", "avro.one_way")]
    public async Task AvroIdlValidatorRejectsInvalidTypeAndMessageSemantics(string protocol, string code)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("array<", ">")]
    [Arguments("map<", ">")]
    [Arguments("union { array<", "> }")]
    public async Task AvroIdlValidatorBoundsTypeNestingBeforeExhaustingWork(string prefix, string suffix)
    {
        var type = string.Concat(Enumerable.Repeat(prefix, 1_000)) + "int" +
            string.Concat(Enumerable.Repeat(suffix, 1_000));
        var bytes = Encoding.UTF8.GetBytes($"protocol Deep {{ {type} Get(); }}");
        var options = new DocumentValidationOptions
        {
            MaxDepth = 8,
            MaxWork = bytes.Length + 256
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync("AvroIDL/1.12.0", bytes, options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.depth");

        var shallow = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", "protocol Shallow { array<array<int>> Get(); }"u8.ToArray(),
            new DocumentValidationOptions { MaxDepth = 16 });
        await Assert.That(shallow.Status).IsEqualTo(DocumentValidationStatus.Valid);
    }

    [Test]
    public async Task AvroIdlValidatorBoundsGeneratedProtocolNesting()
    {
        const string protocol = "protocol Deep { array<array<array<array<array<int>>>>> Get(); }";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol),
            new DocumentValidationOptions { MaxDepth = 8 });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.depth");
    }

    [Test]
    [Arguments(128, 0, DocumentValidationStatus.Indeterminate)]
    [Arguments(129, 1, DocumentValidationStatus.Indeterminate)]
    [Arguments(512, 1, DocumentValidationStatus.Valid)]
    public async Task AvroIdlValidatorBoundsExpandedFieldTypesBeforeImport(
        int maxNodes, int expectedCalls, DocumentValidationStatus expected)
    {
        var metadata = string.Join(",", Enumerable.Repeat("0", 40));
        var protocol = $$"""
            protocol Root {
              record Payload { @meta([{{metadata}}]) string first, second, third; }
              import idl "https://schemas.example/late.avdl";
              Payload Get();
            }
            """;
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol), new()
            {
                MaxNodes = maxNodes,
                ResolveReference = (uri, _) =>
                {
                    if (uri != "https://schemas.example/late.avdl") { throw new InvalidOperationException(uri); }
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Imported {}"u8.ToArray());
                }
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        }
        else
        {
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
        await Assert.That(calls).IsEqualTo(expectedCalls);
    }

    [Test]
    [Arguments(171, 1, DocumentValidationStatus.Indeterminate)]
    [Arguments(172, 2, DocumentValidationStatus.Indeterminate)]
    [Arguments(512, 2, DocumentValidationStatus.Valid)]
    public async Task AvroIdlValidatorSharesExpandedFieldTypeBudgetAcrossImports(
        int maxNodes, int expectedCalls, DocumentValidationStatus expected)
    {
        var metadata = string.Join(",", Enumerable.Repeat("0", 40));
        var protocol = $$"""
            protocol Root {
              import idl "https://schemas.example/first.avdl";
              record Payload { @meta([{{metadata}}]) string first, second; }
              import idl "https://schemas.example/late.avdl";
              Payload Get();
            }
            """;
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol), new()
            {
                MaxNodes = maxNodes,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    var content = uri switch
                    {
                        "https://schemas.example/first.avdl" =>
                            $$"""record Imported { @meta([{{metadata}}]) string one, two; }""",
                        "https://schemas.example/late.avdl" => "record Late {}",
                        _ => throw new InvalidOperationException(uri)
                    };
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
                }
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        }
        else
        {
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
        await Assert.That(calls.Count).IsEqualTo(expectedCalls);
        await Assert.That(string.Join("|", calls)).IsEqualTo(expectedCalls == 1
            ? "https://schemas.example/first.avdl"
            : "https://schemas.example/first.avdl|https://schemas.example/late.avdl");
    }

    [Test]
    public async Task AvroIdlValidatorChargesExpandedFieldTypeWorkBeforeImport()
    {
        var metadata = string.Join(",", Enumerable.Repeat("0", 40));
        var fields = string.Join(", ", Enumerable.Range(0, 30).Select(index => $"field{index}"));
        var protocol = $$"""
            protocol Root {
              record Payload { @meta([{{metadata}}]) string {{fields}}; }
              import idl "https://schemas.example/late.avdl";
              Payload Get();
            }
            """;
        var bytes = Encoding.UTF8.GetBytes(protocol);
        var calls = 0;

        async Task<DocumentValidationResult> Validate(long maxWork)
        {
            calls = 0;
            return await new BuiltInDocumentValidator().ValidateAsync("AvroIDL/1.12.0", bytes, new()
            {
                MaxNodes = 4_096,
                MaxWork = maxWork,
                ResolveReference = (uri, _) =>
                {
                    if (uri != "https://schemas.example/late.avdl") { throw new InvalidOperationException(uri); }
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Imported {}"u8.ToArray());
                }
            });
        }

        var limited = await Validate(bytes.Length + 700L);
        await Assert.That(limited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(limited.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(calls).IsEqualTo(0);

        var unrestricted = await Validate(100_000);
        await Assert.That(unrestricted.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(unrestricted.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("protocol Example { /**/ string Get(); }")]
    [Arguments("protocol Example { string Get(); /** trailing */ }")]
    [Arguments("protocol Example { record Value { string id; /** trailing */ } Value Get(); }")]
    [Arguments("protocol Example { enum State { READY /** trailing */ } State Get(); }")]
    [Arguments("protocol Example { string Get(); } /** trailing */")]
    public async Task AvroIdlValidatorAcceptsEmptyAndTrailingDocumentationComments(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""protocol /** comment */ Example { string Get(); }""")]
    [Arguments("""protocol Example /** comment */ { record /** comment */ Item /** comment */ { string id; } Item Get(); }""")]
    [Arguments("""protocol Example { array /** comment */ < /** comment */ string /** comment */ > Get(); }""")]
    [Arguments("""protocol Example { fixed Digest /** comment */ ( /** comment */ 16 /** comment */ ) /** comment */ ; Digest Get(); }""")]
    [Arguments("""protocol Example { enum State { READY } /** comment */ = /** comment */ READY /** comment */ ; State Get(); }""")]
    [Arguments("""protocol Example { error Failure {} void Get() /** comment */ throws /** comment */ Failure /** comment */ ; }""")]
    [Arguments("""protocol Example { void Get(string value /** comment */ = /** comment */ "one" /** comment */ ) /** comment */ ; }""")]
    [Arguments("""protocol Example { @/** comment */ example(/** comment */ {"a" /** comment */ : /** comment */ [1 /** comment */ , /** comment */ 2]} /** comment */) string Get(); }""")]
    public async Task AvroIdlValidatorAcceptsInterspersedDocumentationComments(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""protocol NaN { string Get(); }""")]
    [Arguments("""protocol Example { record Infinity {} string Get(); }""")]
    [Arguments("""protocol Example { enum State { READY, NaN } string Get(); }""")]
    [Arguments("""protocol Example { record Item { string Infinity; } string Get(); }""")]
    [Arguments("""protocol Example { string Get(string NaN); }""")]
    [Arguments("""protocol Example { string Infinity(); }""")]
    [Arguments("""protocol Example { @NaN(1) string Get(); }""")]
    [Arguments("""protocol Example { enum State { `NaN` } = NaN; string Get(); }""")]
    [Arguments("""protocol Example { record `Infinity` {} Infinity Get(); }""")]
    [Arguments("""protocol Example { record `NaN` {} NaN Get(); }""")]
    [Arguments("""protocol Example { @NaN .tags(1) string Get(); }""")]
    [Arguments("""protocol Example { @NaN/**/.tags(1) string Get(); }""")]
    [Arguments("""protocol Example { @NaN./**/tags(1) string Get(); }""")]
    public async Task AvroIdlValidatorRejectsBareNonFiniteLiteralIdentifiers(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments("""protocol `NaN` { record `Infinity` {} `Infinity` Get(string `NaN`); }""")]
    [Arguments("""protocol NaN.Protocol { record NaN.Infinity {} NaN.Infinity Get(); }""")]
    [Arguments("""protocol Example { @NaN.tags(1) @metrics.Infinity(2) @Infinity-NaN(3) string Get(); }""")]
    [Arguments("""protocol Example { enum State { `NaN` } = `NaN`; State Get(); }""")]
    [Arguments("""protocol NaNValue { @InfinityCount(1) string Get(); }""")]
    [Arguments("""protocol Example { @NaN.`label`(1) @NaNΩ(2) string Get(); }""")]
    public async Task AvroIdlValidatorAcceptsEscapedAndJoinedNonFiniteLiteralIdentifiers(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("NaN.foo")]
    [Arguments("Infinity-NaN")]
    [Arguments("NaN.`label`")]
    [Arguments("Infinity.Ω")]
    public async Task AvroIdlValidatorRejectsJoinedNonFiniteIdentifiersAsJsonValues(string identifier)
    {
        var protocol = $"protocol Example {{ @note({identifier}) string Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.syntax");
    }

    [Test]
    [Arguments("record", false)]
    [Arguments("record", true)]
    [Arguments("error", false)]
    [Arguments("error", true)]
    [Arguments("enum", false)]
    [Arguments("enum", true)]
    [Arguments("fixed", false)]
    [Arguments("fixed", true)]
    [Arguments("import", false)]
    [Arguments("import", true)]
    public async Task AvroIdlValidatorAcceptsDeclarationKeywordsAsResponseTypes(string keyword, bool nullable)
    {
        var type = nullable ? keyword + "?" : keyword;
        var protocol = $"protocol Example {{ record {keyword} {{}} {type} Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("record")]
    [Arguments("error")]
    [Arguments("enum")]
    [Arguments("fixed")]
    [Arguments("import")]
    public async Task AvroIdlValidatorAcceptsDeclarationKeywordsAsNamespaceParts(string keyword)
    {
        var protocol = $"protocol Example {{ record {keyword}.Item {{}} {keyword}.Item Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""protocol Example { fixed fixed(0x10); fixed Get(); }""")]
    [Arguments("""protocol Example { record fixed {} fixed Get(null value); }""")]
    [Arguments("""protocol Example { record record {} @tag("message") record /** comment */ Get(); }""")]
    public async Task AvroIdlValidatorDistinguishesKeywordTypesFromDeclarations(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("idl")]
    [Arguments("protocol")]
    [Arguments("schema")]
    public async Task AvroIdlValidatorDistinguishesImportStatementsFromKeywordTypeMessages(string message)
    {
        var protocol = $$"""
            protocol Example {
              import schema "https://schemas.example/types.avsc";
              import {{message}}();
            }
            """;
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol), new()
            {
                ResolveReference = (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                        """{"type":"record","name":"import","fields":[]}"""u8.ToArray());
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task AvroIdlValidatorRejectsEscapedImportKindBeforeReadingItsInvalidReference()
    {
        const string protocol = """protocol Example { import `schema` "\uD800"; string Get(); }""";
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol), new()
            {
                ResolveReference = (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.import_kind");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("record")]
    [Arguments("error")]
    [Arguments("enum")]
    [Arguments("fixed")]
    [Arguments("import")]
    public async Task AvroIdlValidatorReportsUnknownDeclarationKeywordResponseTypes(string keyword)
    {
        var protocol = $"protocol Example {{ {keyword} Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.unknown_name");
    }

    [Test]
    [Arguments("""protocol Example { record void {} record Wrapper { void value; array<void> values; } Wrapper Get(void input); }""")]
    [Arguments("""protocol Example { record void {} void? Get(); }""")]
    [Arguments("""protocol Example { record void {} void Get(void value); }""")]
    public async Task AvroIdlValidatorDistinguishesVoidResponseAliasFromNamedTypes(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("array", false)]
    [Arguments("array", true)]
    [Arguments("map", false)]
    [Arguments("map", true)]
    [Arguments("union", false)]
    [Arguments("union", true)]
    [Arguments("decimal", false)]
    [Arguments("decimal", true)]
    public async Task AvroIdlValidatorDistinguishesTypeConstructorsFromNamedTypes(string keyword, bool namespaced)
    {
        var prefix = namespaced ? "catalog." : "";
        var source = $$"""
            protocol {{prefix}}Example {
              record {{keyword}} { string id; }
              record Wrapper { {{keyword}} item; {{keyword}}? maybe = null; }
              {{keyword}}? Get(array<{{keyword}}> values, map<{{keyword}}> lookup,
                  union { null, {{keyword}} } choice, decimal(6, 2) price);
            }
            """;
        var bytes = Encoding.UTF8.GetBytes(source);
        var result = await new BuiltInDocumentValidator().ValidateAsync("AvroIDL/1.12.0", bytes);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);

        var parser = new AvroIdlSyntax(new ValidationContext(new(), CancellationToken.None));
        using var protocol = await parser.ReadProtocolAsync(bytes, null);
        var fields = protocol.RootElement.GetProperty("types")[1].GetProperty("fields");
        await Assert.That(fields[0].GetProperty("type").GetString()).IsEqualTo(prefix + keyword);
        await Assert.That(fields[1].GetProperty("type")[0].GetString()).IsEqualTo("null");
        await Assert.That(fields[1].GetProperty("type")[1].GetString()).IsEqualTo(prefix + keyword);
    }

    [Test]
    [Arguments("array")]
    [Arguments("map")]
    [Arguments("union")]
    [Arguments("decimal")]
    public async Task AvroIdlValidatorReportsUnknownTypeConstructorKeywordNames(string keyword)
    {
        var source = $"protocol Example {{ {keyword} Missing(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.unknown_name");
    }

    [Test]
    [Arguments("""@namespace("bad-namespace") protocol actual.Service { record Local {} Local Get(); }""")]
    [Arguments("""protocol Example { @namespace("bad-namespace") record actual.Item { Item? parent = null; } actual.Item Get(); }""")]
    [Arguments("""protocol Example { @namespace("bad-namespace") error actual.Fault {} void Get() throws actual.Fault; }""")]
    [Arguments("""protocol Example { @namespace("bad-namespace") enum actual.State { READY } actual.State Get(); }""")]
    [Arguments("""protocol Example { @namespace("bad-namespace") fixed actual.Digest(16); actual.Digest Get(); }""")]
    public async Task AvroIdlValidatorIgnoresOverriddenNamespaceOnFullnames(string source)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""@namespace("bad-namespace") protocol Example { string Get(); }""")]
    [Arguments("""@namespace(42) protocol actual.Example { string Get(); }""")]
    [Arguments("""protocol Example { @namespace("bad-namespace") record Item {} string Get(); }""")]
    [Arguments("""protocol Example { @namespace(42) record actual.Item {} string Get(); }""")]
    public async Task AvroIdlValidatorRejectsInvalidEffectiveOrNonStringNamespace(string source)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.namespace");
    }

    [Test]
    [Arguments("""@namespace("bad-namespace") protocol Ω.Service { string Get(); }""", "avro.protocol")]
    [Arguments("""protocol Example { @namespace("bad-namespace") record Ω.Item {} string Get(); }""", "avro.name")]
    public async Task AvroIdlValidatorChecksFullnamesAfterIgnoringNamespace(string source, string code)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    public async Task AvroIdlValidatorKeepsFullnameNamespacesAcrossIdlImports()
    {
        const string root = """
            protocol client.Entry {
              import idl "https://schemas.example/qualified.avdl";
              actual.Item Get();
            }
            """;
        const string imported = """
            @namespace("bad-protocol-namespace")
            protocol actual.Service {
              @namespace("bad-type-namespace") record actual.Item { Item? parent = null; }
              Item Read();
            }
            """;
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), new()
            {
                ResolveReference = (reference, _) =>
                {
                    if (reference != "https://schemas.example/qualified.avdl")
                    {
                        throw new InvalidOperationException(reference);
                    }
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported));
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("protocol Ω { string Imported(); }", false)]
    [Arguments("protocol Ω.Service { string Imported(); }", false)]
    [Arguments("""protocol Ω { import idl "unexpected.avdl"; string Imported(); }""", false)]
    [Arguments("protocol Ω { string Imported(); }", true)]
    [Arguments("protocol Ω.Service { string Imported(); }", true)]
    [Arguments("""protocol Ω { import idl "unexpected.avdl"; string Imported(); }""", true)]
    public async Task AvroIdlValidatorRejectsInvalidImportedProtocolFullnames(
        string imported, bool throughSchemaOnly)
    {
        var first = throughSchemaOnly ? "wrapper.avdl" : "invalid.avdl";
        var root = $$"""
            protocol Root { import idl "https://schemas.example/{{first}}"; string Get(); }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/wrapper.avdl" => """import idl "invalid.avdl";""",
                    "https://schemas.example/invalid.avdl" => imported,
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.protocol");
        await Assert.That(calls.Count).IsEqualTo(throughSchemaOnly ? 2 : 1);
    }

    [Test]
    [Arguments("null")]
    [Arguments("42")]
    [Arguments("false")]
    [Arguments("[]")]
    [Arguments("{}")]
    public async Task AvroIdlValidatorRejectsNonStringRootProtocolDocumentation(string value)
    {
        var root = $"@doc({value}) protocol Root {{ string Get(); }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.string");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/doc");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AvroIdlValidatorChecksImportedProtocolDocumentation(bool throughSchemaOnly, bool hasMessage)
    {
        var target = throughSchemaOnly ? "wrapper.avdl" : "shared.avdl";
        var root = $"protocol Root {{ import idl \"https://schemas.example/{target}\"; string Get(); }}";
        var calls = new List<string>();
        var imported = "";
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/wrapper.avdl" => """import idl "shared.avdl";""",
                    "https://schemas.example/shared.avdl" => imported,
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };
        var expectedCalls = throughSchemaOnly
            ? "https://schemas.example/wrapper.avdl|https://schemas.example/shared.avdl"
            : "https://schemas.example/shared.avdl";
        var messages = hasMessage ? "string Imported();" : "";

        foreach (var value in new[] { "null", "42", "false", "[]", "{}" })
        {
            calls.Clear();
            imported = $"@doc({value}) protocol Shared {{ {messages} }}";
            var result = await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.string");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/doc");
            await Assert.That(string.Join("|", calls)).IsEqualTo(expectedCalls);
        }

        foreach (var annotation in new[] { "", """@doc("")""", """@doc("Protocol documentation")""" })
        {
            calls.Clear();
            imported = $"{annotation} protocol Shared {{ {messages} }}";
            var result = await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
            await Assert.That(string.Join("|", calls)).IsEqualTo(expectedCalls);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AvroIdlValidatorRejectsImportedProtocolDocumentationBeforeNestedImports(bool throughSchemaOnly)
    {
        var target = throughSchemaOnly ? "wrapper.avdl" : "shared.avdl";
        var root = $"protocol Root {{ import idl \"https://schemas.example/{target}\"; string Get(); }}";
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/wrapper.avdl" => """import idl "shared.avdl";""",
                    "https://schemas.example/shared.avdl" =>
                        """@doc(false) protocol Shared { import idl "late.avdl"; string Imported(); }""",
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.string");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/doc");
        await Assert.That(string.Join("|", calls)).IsEqualTo(throughSchemaOnly
            ? "https://schemas.example/wrapper.avdl|https://schemas.example/shared.avdl"
            : "https://schemas.example/shared.avdl");
    }

    [Test]
    [Arguments("protocol Shared { Missing Bad(); }", "avro.unknown_name")]
    [Arguments("protocol Shared { string Bad() oneway; }", "avro.one_way")]
    [Arguments("""protocol Shared { void Bad(int value = "wrong"); }""", "avro.default")]
    [Arguments("protocol Shared { void Bad(union { null, int } value = 1); }", "avro.default")]
    [Arguments("protocol Shared { record Problem {} void Bad() throws Problem; }", "avro.error")]
    [Arguments("protocol Shared { string Ω(); }", "avro.message")]
    public async Task AvroIdlValidatorChecksMessagesHiddenBySchemaOnlyImports(string imported, string code)
    {
        const string root = """
            protocol Root {
              import idl "https://schemas.example/wrapper.avdl";
              string Bad();
              string Get();
            }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/wrapper.avdl" => """import idl "shared.avdl";""",
                    "https://schemas.example/shared.avdl" => imported,
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(string.Join("|", calls)).IsEqualTo(
            "https://schemas.example/wrapper.avdl|https://schemas.example/shared.avdl");
    }

    [Test]
    public async Task AvroIdlValidatorChecksHiddenProtocolMessagesInSeparateScopes()
    {
        const string root = """
            protocol Root {
              record Request { string rootValue; }
              import idl "https://schemas.example/wrapper.avdl";
              string Get();
            }
            """;
        const string inline = """
            {"protocol":"Inline","messages":{"Inside":{"request":[{"name":"value","type":{
              "type":"record","name":"Request","fields":[
                {"name":"optional","type":["null","int"],"default":1}]}}],"response":"null"}}}
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/wrapper.avdl" =>
                        """import idl "first.avdl"; import idl "second.avdl";""",
                    "https://schemas.example/first.avdl" =>
                        """protocol First { import protocol "first.avpr"; Request Echo(Request value); }""",
                    "https://schemas.example/second.avdl" =>
                        """protocol Second { import protocol "second.avpr"; Request Echo(Request value); }""",
                    "https://schemas.example/first.avpr" or "https://schemas.example/second.avpr" => inline,
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls.Count).IsEqualTo(5);
    }

    [Test]
    public async Task AvroIdlValidatorChecksHiddenProtocolDefaultsAgainstImportedTypes()
    {
        const string root = """
            protocol Root {
              record Shared { int value = 7; }
              import idl "https://schemas.example/wrapper.avdl";
              string Get();
            }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/wrapper.avdl" => """import idl "hidden.avdl";""",
                    "https://schemas.example/hidden.avdl" =>
                        """protocol Hidden { record Own { Shared item = {}; } void Use(Own input = {}); }""",
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments("1", DocumentValidationStatus.Valid)]
    [Arguments("\"wrong\"", DocumentValidationStatus.Invalid)]
    public async Task AvroIdlValidatorUsesHiddenMessageNamespace(string count, DocumentValidationStatus expected)
    {
        const string root = """
            protocol client.Root {
              record Item { string count; }
              import idl "https://schemas.example/wrapper.avdl";
              string Get();
            }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/wrapper.avdl" => """import idl "hidden.avdl";""",
                    "https://schemas.example/hidden.avdl" =>
                        $$"""protocol vendor.Hidden { record Item { int count; } void Use(Item value = {"count": {{count}}}); }""",
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Invalid)
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.default");
        }
        else
        {
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
        await Assert.That(calls.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AvroIdlValidatorDeduplicatesHiddenProtocolDiamond(bool importDirectly)
    {
        var directImport = importDirectly ? """import idl "https://schemas.example/shared.avdl";""" : "";
        var root = $$"""
            protocol Root {
              import idl "https://schemas.example/left.avdl";
              import idl "https://schemas.example/right.avdl";
              {{directImport}}
              string Get();
            }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/left.avdl" or "https://schemas.example/right.avdl" =>
                        """import idl "shared.avdl";""",
                    "https://schemas.example/shared.avdl" => "protocol Shared { void Hidden(int value = 2); }",
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(string.Join("|", calls)).IsEqualTo(
            "https://schemas.example/left.avdl|https://schemas.example/shared.avdl|https://schemas.example/right.avdl");
    }

    [Test]
    public async Task AvroIdlValidatorChecksPartiallyVisibleHiddenProtocol()
    {
        const string root = """
            protocol Root {
              import idl "https://schemas.example/visible.avdl";
              import idl "https://schemas.example/wrapper.avdl";
              string Get();
            }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/visible.avdl" => "protocol Visible { string Already(); }",
                    "https://schemas.example/wrapper.avdl" => """import idl "hidden.avdl";""",
                    "https://schemas.example/hidden.avdl" =>
                        """protocol Hidden { import idl "visible.avdl"; Missing Bad(); }""",
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.unknown_name");
        await Assert.That(string.Join("|", calls)).IsEqualTo(
            "https://schemas.example/visible.avdl|https://schemas.example/wrapper.avdl|https://schemas.example/hidden.avdl");
    }

    [Test]
    [Arguments(13, DocumentValidationStatus.Indeterminate, "limit.nodes")]
    [Arguments(14, DocumentValidationStatus.Invalid, "avro.default")]
    public async Task AvroIdlValidatorChargesHiddenMessagesToNodeBudget(
        int maxNodes, DocumentValidationStatus expected, string code)
    {
        const string root = """
            protocol Root { import idl "https://schemas.example/wrapper.avdl"; string Get(); }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            MaxNodes = maxNodes,
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/wrapper.avdl" => """import idl "hidden.avdl";""",
                    "https://schemas.example/hidden.avdl" =>
                        """protocol Hidden { void Bad(int value = "wrong"); }""",
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
        await Assert.That(calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task AvroIdlValidatorChargesHiddenDefaultsToWorkBudget()
    {
        const string root = """
            protocol Root { import idl "https://schemas.example/wrapper.avdl"; string Get(); }
            """;
        var calls = 0;
        async Task<DocumentValidationResult> Validate(long maxWork)
        {
            calls = 0;
            return await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), new()
                {
                    MaxWork = maxWork,
                    ResolveReference = (uri, _) =>
                    {
                        calls++;
                        var content = uri switch
                        {
                            "https://schemas.example/wrapper.avdl" => """import idl "hidden.avdl";""",
                            "https://schemas.example/hidden.avdl" =>
                                """protocol Hidden { void Bad(int value = "wrong"); }""",
                            _ => throw new InvalidOperationException(uri)
                        };
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
                    }
                });
        }

        long lower = 1;
        long upper = 8_192;
        var unrestricted = await Validate(upper);
        await Assert.That(unrestricted.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(unrestricted.Diagnostics.Single().Code).IsEqualTo("avro.default");
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            var result = await Validate(middle);
            if (result.Status == DocumentValidationStatus.Indeterminate)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = middle + 1;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avro.default");
                upper = middle;
            }
        }

        var insufficient = await Validate(lower - 1);
        await Assert.That(insufficient.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(insufficient.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(insufficient.Diagnostics.Single().Path).IsEqualTo("$/messages/Bad/request/0/default");
        await Assert.That(calls).IsEqualTo(2);

        var sufficient = await Validate(lower);
        await Assert.That(sufficient.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(sufficient.Diagnostics.Single().Code).IsEqualTo("avro.default");
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task AvroIdlKeywordLookaheadChargesWorkBeforeImport()
    {
        var messageName = new string('M', 1_000);
        var protocol = $"protocol Example {{ record {messageName}(); import schema \"https://schemas.example/types.avsc\"; }}";
        var bytes = Encoding.UTF8.GetBytes(protocol);
        var calls = 0;
        DocumentReferenceResolver resolver = (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                """{"type":"record","name":"record","fields":[]}"""u8.ToArray());
        };

        var limited = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes, new()
            {
                MaxWork = bytes.Length + messageName.Length + 100,
                ResolveReference = resolver
            });

        await Assert.That(limited.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(limited.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(calls).IsEqualTo(0);

        var unrestricted = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", bytes, new() { ResolveReference = resolver });

        await Assert.That(unrestricted.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(unrestricted.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("""
        protocol Named {
          record User { string id; }
          error Failure { string reason; }
          enum State { READY, DONE }
          fixed Digest(16);
          User Get(State state, Digest digest) throws Failure;
        }
        """)]
    [Arguments("""
        protocol Types {
          record Temporal {
            @logicalType("date") int day;
            @logicalType("timestamp-millis") long instant;
            @logicalType("uuid") string id;
          }
          string Exchange(boolean enabled, int count, long total, float ratio,
            double score, bytes payload, string label);
          Temporal GetTemporal(Temporal value);
        }
        """)]
    [Arguments("""
        protocol Collections {
          array<int> Batch(array<int> values);
          map<string> Labels(map<string> labels);
          union { null, string } Maybe(union { null, string } value);
          union { int, string } Either(union { int, string } value);
        }
        """)]
    [Arguments("""
        @namespace("ignored.default")
        protocol alt.root.Service {
          record alt.model.Address { string city; }
          record alt.model.Person { Address address; }
          record Item { string id; }
          alt.model.Person Read(Item value);
        }
        """)]
    [Arguments("""
        protocol NullableCollections {
          array<string?> Echo(array<int?> values, map<long?> mapped);
        }
        """)]
    [Arguments("""
        protocol SharedFields {
          record Value {
            /** Shared documentation. */
            int first,
              /** Overrides shared documentation. */
              @aliases(["legacy"]) second = 1;
            decimal(12) amount;
          }
          Value Read();
        }
        """)]
    [Arguments("""
        @namespace("example.types")
        /** Documented protocol. */
        protocol Metadata {
          // A field with an explicit default.
          record Defaulted { /** documented field */ int count = 7; }
          /* A field with no default. */
          record Omitted { int count; }
          Defaulted GetDefaulted(Defaulted value);
          Omitted GetOmitted(Omitted value);
        }
        """)]
    [Arguments("""
        protocol Escaped {
          record `record` { string `type`; }
          `record` Read(`record` input);
        }
        """)]
    public async Task AvroIdlValidatorAcceptsSupportedIdlDeclarationsAndTypeForms(string protocol)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(protocol));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AvroIdlValidatorResolvesReferencesFromSuppliedOptions()
    {
        const string root = """
            protocol Root {
              import schema "https://schemas.example/SchemaRecord.avsc";
              import protocol "https://protocols.example/Shared.avpr";
              import idl "https://idl.example/ImportedTypes.avdl";
              SchemaRecord Get(IdlRecord request);
            }
            """;
        const string schema = """{"type":"record","name":"SchemaRecord","fields":[{"name":"id","type":"string"}]}""";
        const string protocol = """
            {"protocol":"Imported","messages":{"ImportedOnly":{"request":[],"response":"null"}}}
            """;
        const string idl = "record IdlRecord { string value; }";
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            DocumentUri = new Uri("https://registry.example/apis/root.avdl"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/SchemaRecord.avsc" => schema,
                    "https://protocols.example/Shared.avpr" => protocol,
                    "https://idl.example/ImportedTypes.avdl" => idl,
                    _ => throw new InvalidOperationException($"Unexpected import URI: {uri}")
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(string.Join("|", calls)).IsEqualTo(
            "https://schemas.example/SchemaRecord.avsc|https://protocols.example/Shared.avpr|https://idl.example/ImportedTypes.avdl");
    }

    [Test]
    [Arguments("\"string\"", "string")]
    [Arguments(
        """{"type":"array","items":{"type":"record","name":"catalog.Widget","fields":[]}}""",
        "catalog.Widget")]
    [Arguments(
        """{"type":"map","values":{"type":"enum","name":"catalog.State","symbols":["READY"]}}""",
        "catalog.State")]
    [Arguments(
        """{"type":"record","name":"catalog.Holder","fields":[{"name":"value","type":["null","string"],"default":null}]}""",
        "catalog.Holder")]
    [Arguments(
        """["null",{"type":"record","name":"catalog.Parent","fields":[{"name":"child","type":{"type":"record","name":"Child","fields":[]}}]},{"type":"fixed","name":"catalog.Token","size":2}]""",
        "catalog.Child")]
    [Arguments(
        """[{"type":"record","name":"catalog.Early","fields":[]},{"type":"array","items":{"type":"record","name":"catalog.Later","fields":[{"name":"early","type":"catalog.Early"}]}}]""",
        "catalog.Later")]
    public async Task AvroIdlValidatorImportsNamedTypesFromSchemaGraphs(string schema, string type)
    {
        var root = """
            protocol Root { import schema "https://schemas.example/types.avsc"; TYPE Get(TYPE value); }
            """.Replace("TYPE", type, StringComparison.Ordinal);
        var calls = 0;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls++;
                if (uri != "https://schemas.example/types.avsc") { throw new InvalidOperationException(uri); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(schema));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task AvroIdlProducesNamedProtocolTypesFromAnImportedSchemaGraph()
    {
        const string root = """
            @namespace("client")
            protocol Root {
              import schema "https://schemas.example/types.avsc";
              catalog.Child Get();
            }
            """;
        const string imported = """
            ["null",{"type":"record","name":"catalog.Parent","fields":[
              {"name":"child","type":{"type":"record","name":"Child","fields":[]}}]},
             {"type":"array","items":{"type":"fixed","name":"catalog.Token","size":2}}]
            """;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported))
        };
        var context = new ValidationContext(options, CancellationToken.None);
        var idl = new AvroIdlSyntax(context);
        using var protocol = await idl.ReadProtocolAsync(Encoding.UTF8.GetBytes(root), null);
        using var sourceSchemas = idl.ReadValidationTypeSchemas();

        var types = protocol.RootElement.GetProperty("types");
        await Assert.That(types.GetArrayLength()).IsEqualTo(2);
        await Assert.That(types[0].GetProperty("type").GetString()).IsEqualTo("record");
        await Assert.That(types[0].GetProperty("name").GetString()).IsEqualTo("catalog.Parent");
        var child = types[0].GetProperty("fields")[0].GetProperty("type");
        await Assert.That(child.GetProperty("name").GetString()).IsEqualTo("Child");
        await Assert.That(child.GetProperty("namespace").GetString()).IsEqualTo("catalog");
        await Assert.That(types[1].GetProperty("type").GetString()).IsEqualTo("fixed");
        await Assert.That(types[1].GetProperty("name").GetString()).IsEqualTo("catalog.Token");
        await Assert.That(sourceSchemas!.RootElement.GetArrayLength()).IsEqualTo(1);
        await Assert.That(sourceSchemas.RootElement[0].GetArrayLength()).IsEqualTo(3);

        new AvroSyntax("AvroProtocol/1.12.0", context).ReadProtocol(protocol.RootElement);
    }

    [Test]
    [Arguments("""["null","null"]""", "avro.union")]
    [Arguments("""{"type":"array","items":"Missing"}""", "avro.unknown_name")]
    [Arguments("""{"type":"map","values":{"type":"record","name":"bad-name","fields":[]}}""", "avro.name")]
    [Arguments("""["catalog.Later",{"type":"record","name":"catalog.Later","fields":[]}]""", "avro.unknown_name")]
    [Arguments(
        """[{"type":"record","name":"catalog.R","fields":[]},{"type":"array","items":{"type":"record","name":"catalog.R","fields":[]}}]""",
        "avro.duplicate_name")]
    [Arguments("""{"type":"record","name":"R","namespace":null,"fields":[]}""", "schema.string")]
    public async Task AvroIdlValidatorRejectsInvalidImportedSchemaGraphs(string schema, string code)
    {
        const string root = """
            protocol Root { import schema "https://schemas.example/types.avsc"; string Get(); }
            """;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(schema))
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    public async Task AvroIdlValidatorUsesImportedSchemaNamespaceForReferences()
    {
        const string root = """
            @namespace("client")
            protocol Root {
              import idl "https://schemas.example/common.avdl";
              import schema "https://schemas.example/uses.avsc";
              string Get();
            }
            """;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                uri switch
                {
                    "https://schemas.example/common.avdl" => "record Global {}",
                    "https://schemas.example/uses.avsc" => """{"type":"array","items":"Global"}""",
                    _ => throw new InvalidOperationException(uri)
                }))
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AvroIdlValidatorPreservesImportedMessageNullNamespace()
    {
        const string root = """
            @namespace("client")
            protocol Root {
              import protocol "https://schemas.example/shared.avpr";
              record Global { string id; }
            }
            """;
        const string imported = """
            {"protocol":"Shared",
             "types":[{"type":"record","name":"Global","fields":[{"name":"id","type":"int"}]}],
             "messages":{"GetGlobal":{"request":[{"name":"value","type":"Global","default":{"id":7}}],
               "response":"Global"}}}
            """;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported))
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AvroIdlImportedGlobalMessageRequiresItsDefiningNamespace()
    {
        const string root = """
            @namespace("client")
            protocol Root {
              import protocol "https://schemas.example/shared.avpr";
              record Global { string id; }
            }
            """;
        const string imported = """
            {"protocol":"Shared",
             "types":[{"type":"record","name":"Global","fields":[{"name":"id","type":"int"}]}],
             "messages":{"GetGlobal":{"request":[{"name":"value","type":"Global","default":{"id":7}}],
               "response":"Global"}}}
            """;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported))
        };
        var idl = new AvroIdlSyntax(new ValidationContext(options, CancellationToken.None));
        using var protocol = await idl.ReadProtocolAsync(Encoding.UTF8.GetBytes(root), null);

        ValidationFailure? withoutSourceNamespace = null;
        try
        {
            new AvroSyntax("AvroProtocol/1.12.0", new ValidationContext(new(), CancellationToken.None))
                .ReadProtocol(protocol.RootElement);
        }
        catch (ValidationFailure failure)
        {
            withoutSourceNamespace = failure;
        }

        await Assert.That(withoutSourceNamespace).IsNotNull();
        await Assert.That(withoutSourceNamespace!.Diagnostic.Code).IsEqualTo("avro.default");
        await Assert.That(idl.MessageNamespaces["GetGlobal"]).IsEqualTo("");
        new AvroSyntax("AvroProtocol/1.12.0", new ValidationContext(new(), CancellationToken.None))
            .ReadProtocol(protocol.RootElement, messageNamespaces: idl.MessageNamespaces);
    }

    [Test]
    public async Task AvroIdlValidatorDeduplicatesAnonymousSchemaGraphInDiamondImports()
    {
        const string root = """
            protocol Root {
              import idl "https://schemas.example/left.avdl";
              import idl "https://schemas.example/right.avdl";
              Shared Get();
            }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var content = uri switch
                {
                    "https://schemas.example/left.avdl" => """import schema "shared.avsc";""",
                    "https://schemas.example/right.avdl" => """import schema "shared.avsc";""",
                    "https://schemas.example/shared.avsc" =>
                        """{"type":"array","items":{"type":"record","name":"Shared","fields":[]}}""",
                    _ => throw new InvalidOperationException(uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(content));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(string.Join("|", calls)).IsEqualTo(
            "https://schemas.example/left.avdl|https://schemas.example/shared.avsc|https://schemas.example/right.avdl");
    }

    [Test]
    public async Task AvroIdlValidatorAcceptsImportedProtocolInlineUnionTypes()
    {
        const string root = """
            @namespace("client")
            protocol Root { import protocol "https://schemas.example/shared.avpr"; }
            """;
        const string imported = """
            {"protocol":"Shared","namespace":"vendor.types","messages":{
              "Get":{"request":[{"name":"value","type":["null",
                {"type":"record","name":"Request","fields":[
                  {"name":"id","type":["null","string"],"default":null}]}]}],
                "response":["null",{"type":"array","items":"Request"}]}
            }}
            """;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported))
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("schema array<string>;", DocumentValidationStatus.Valid, "")]
    [Arguments("schema map<Unknown>;", DocumentValidationStatus.Invalid, "avro.unknown_name")]
    public async Task AvroIdlValidatorChecksImportedMainSchemas(
        string imported, DocumentValidationStatus status, string code)
    {
        const string root = """
            protocol Root { import idl "https://schemas.example/standalone.avdl"; string Get(); }
            """;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                uri == "https://schemas.example/standalone.avdl" ? Encoding.UTF8.GetBytes(imported) : null)
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(status);
        if (code.Length == 0)
        {
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
        }
    }

    [Test]
    [Arguments("""{"protocol":"Bad Name","messages":{}}""", "avro.protocol")]
    [Arguments("""{"protocol":"Shared","namespace":42}""", "schema.string")]
    [Arguments("""{"protocol":"Shared","types":["string"]}""", "avro.type_declaration")]
    [Arguments("""{"protocol":"Shared","messages":{"Broken":{"response":"null"}}}""", "schema.required")]
    [Arguments("""{"protocol":"Shared","messages":{"Broken":{"request":[]}}}""", "schema.required")]
    [Arguments("""{"protocol":"Shared","messages":{"Broken":{"request":[],"response":"null","errors":{}}}}""",
        "schema.array")]
    [Arguments("""{"protocol":"Shared","messages":{"Broken":{"request":[],"response":"string","one-way":true}}}""",
        "avro.one_way")]
    [Arguments("""{"protocol":"Shared","messages":{"Broken":{"request":[],"response":"Missing"}}}""",
        "avro.unknown_name")]
    public async Task AvroIdlValidatorRejectsMalformedImportedProtocols(string imported, string code)
    {
        const string root = """
            protocol Root { import protocol "https://schemas.example/shared.avpr"; string Get(); }
            """;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                uri == "https://schemas.example/shared.avpr" ? Encoding.UTF8.GetBytes(imported) : null)
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code);
    }

    [Test]
    public async Task AvroIdlValidatorReportsUnresolvedReferences()
    {
        const string root = """
            protocol Root { import idl "https://private.example/Types.avdl"; string Get(); }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            DocumentUri = new Uri("https://registry.example/apis/root.avdl"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(result.Diagnostics.Single().Path).IsNotEqualTo("");
        await Assert.That(string.Join("|", calls)).IsEqualTo("https://private.example/Types.avdl");
    }

    [Test]
    [Arguments("`idl`", "")]
    [Arguments("`protocol`", """{"protocol":"Dependency"}""")]
    [Arguments("`schema`", "\"string\"")]
    public async Task AvroIdlValidatorRejectsEscapedImportKindsBeforeResolution(string kind, string dependency)
    {
        var root = $"protocol Root {{ import {kind} \"https://schemas.example/Dependency\"; string Get(); }}";
        var calls = 0;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(dependency));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("avroidl.import_kind");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task AvroIdlValidatorAcceptsInterspersedDocumentationCommentsInImports()
    {
        const string root = """
            protocol Root {
              import /** comment */ schema /** comment */ "https://schemas.example/known.avsc" /** comment */ ;
              Known Get();
            }
            """;
        const string dependency = """{"type":"record","name":"Known","fields":[]}""";
        var calls = 0;
        var options = new DocumentValidationOptions
        {
            ResolveReference = (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(dependency));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task AvroIdlValidatorPropagatesDeniedReferenceExceptions()
    {
        const string root = """
            protocol Root { import idl "https://private.example/Types.avdl"; string Get(); }
            """;
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            DocumentUri = new Uri("https://registry.example/apis/root.avdl"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                throw new UnauthorizedAccessException("caller policy denied the import");
            }
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options));

        await Assert.That(string.Join("|", calls)).IsEqualTo("https://private.example/Types.avdl");
    }

    [Test]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    public async Task AvroIdlValidatorObservesReferenceCancellation(bool cancelBeforeValidation, int expectedCalls)
    {
        const string root = """
            protocol Root { import schema "https://schemas.example/First.avsc"; import schema "https://schemas.example/Second.avsc"; string Get(); }
            """;
        using var cancellation = new CancellationTokenSource();
        if (cancelBeforeValidation) { cancellation.Cancel(); }
        var calls = new List<string>();
        var callbackCancelled = false;
        var options = new DocumentValidationOptions
        {
            DocumentUri = new Uri("https://registry.example/apis/root.avdl"),
            ResolveReference = (uri, token) =>
            {
                calls.Add(uri);
                if (!callbackCancelled)
                {
                    callbackCancelled = true;
                    cancellation.Cancel();
                }
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            }
        };

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options, cancellation.Token));

        await Assert.That(calls.Count).IsEqualTo(expectedCalls);
        if (expectedCalls == 1)
        {
            await Assert.That(calls[0]).IsEqualTo("https://schemas.example/First.avsc");
        }
    }

    [Test]
    public async Task AvroIdlValidatorEnforcesReferenceAndResourceBudgets()
    {
        const string root = """
            protocol Root { import schema "https://schemas.example/Nested.avsc"; Nested Get(Nested request); }
            """;
        const string dependency =
            """{"type":"record","name":"Nested","fields":[{"name":"child","type":{"type":"record","name":"Child","fields":[{"name":"value","type":"string"}]}},{"name":"a","type":"string"},{"name":"b","type":"string"},{"name":"c","type":"string"},{"name":"d","type":"string"},{"name":"e","type":"string"},{"name":"f","type":"string"},{"name":"g","type":"string"},{"name":"h","type":"string"},{"name":"i","type":"string"},{"name":"j","type":"string"}]}""";
        var rootBytes = Encoding.UTF8.GetBytes(root);
        var dependencyBytes = Encoding.UTF8.GetBytes(dependency);
        var documentUri = new Uri("https://registry.example/apis/root.avdl");
        var calls = new List<string>();

        async Task<DocumentValidationResult> Validate(
            DocumentValidationOptions overrides, CancellationToken token = default)
        {
            calls.Clear();
            var options = overrides with
            {
                DocumentUri = documentUri,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    if (uri != "https://schemas.example/Nested.avsc")
                    {
                        throw new InvalidOperationException($"Unexpected import URI: {uri}");
                    }
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependencyBytes);
                }
            };
            return await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", rootBytes, options, token);
        }

        var byteBoundary = await Validate(new()
        {
            MaxDocumentBytes = 4096,
            MaxTotalBytes = rootBytes.Length + dependencyBytes.Length,
            MaxWork = 1_000_000
        });
        await Assert.That(byteBoundary.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(byteBoundary.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(string.Join("|", calls)).IsEqualTo("https://schemas.example/Nested.avsc");

        var documentOver = await Validate(new()
        {
            MaxDocumentBytes = dependencyBytes.Length - 1,
            MaxTotalBytes = rootBytes.Length + dependencyBytes.Length,
            MaxWork = 1_000_000
        });
        await Assert.That(documentOver.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(documentOver.Diagnostics.Single().Code).IsEqualTo("limit.bytes");
        await Assert.That(calls.Count).IsEqualTo(1);

        var totalOver = await Validate(new()
        {
            MaxDocumentBytes = 4096,
            MaxTotalBytes = rootBytes.Length + dependencyBytes.Length - 1,
            MaxWork = 1_000_000
        });
        await Assert.That(totalOver.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(totalOver.Diagnostics.Single().Code).IsEqualTo("limit.total_bytes");
        await Assert.That(calls.Count).IsEqualTo(1);

        var oneReference = await Validate(new()
        {
            MaxReferences = 1,
            MaxWork = 1_000_000
        });
        await Assert.That(oneReference.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(calls.Count).IsEqualTo(1);

        var noReferences = await Validate(new()
        {
            MaxReferences = 0,
            MaxWork = 1_000_000
        });
        await Assert.That(noReferences.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(noReferences.Diagnostics.Single().Code).IsEqualTo("limit.references");
        await Assert.That(calls.Count).IsEqualTo(0);

        var workOver = await Validate(new()
        {
            MaxWork = 1
        });
        await Assert.That(workOver.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(workOver.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(calls.Count).IsEqualTo(0);

        var depthOver = await Validate(new()
        {
            MaxDepth = 4,
            MaxWork = 1_000_000
        });
        await Assert.That(depthOver.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(depthOver.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        await Assert.That(calls.Count).IsEqualTo(1);

        var nodesOver = await Validate(new()
        {
            MaxNodes = 32,
            MaxWork = 1_000_000
        });
        await Assert.That(nodesOver.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(nodesOver.Diagnostics.Single().Code).IsEqualTo("limit.nodes");
        await Assert.That(calls.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task AvroIdlAnonymousSchemaGraphBudgetsAreInclusive(int delta)
    {
        const string reference = "https://schemas.example/Graph.avsc";
        const string root = """
            protocol Root { import schema "https://schemas.example/Graph.avsc"; string Get(); }
            """;
        const string imported =
            """[{"type":"record","name":"First","fields":[]},{"type":"array","items":"First"}]""";
        const string expectedProtocol =
            """{"protocol":"Root","types":[{"type":"record","name":"First","fields":[],"namespace":""}],"messages":{"Get":{"request":[],"response":"string"}}}""";
        const string expectedGraph =
            """[[{"type":"record","name":"First","fields":[],"namespace":""},{"type":"array","items":"First"}]]""";
        var rootBytes = Encoding.UTF8.GetBytes(root);
        var importedBytes = Encoding.UTF8.GetBytes(imported);
        var protocolBytes = Encoding.UTF8.GetByteCount(expectedProtocol);
        var graphBytes = Encoding.UTF8.GetByteCount(expectedGraph);
        var resolver = new DocumentReferenceResolver((uri, _) =>
        {
            if (uri != reference) { throw new InvalidOperationException(uri); }
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(importedBytes);
        });

        var idl = new AvroIdlSyntax(new ValidationContext(new() { ResolveReference = resolver }, CancellationToken.None));
        using var protocol = await idl.ReadProtocolAsync(rootBytes, null);
        using var graph = idl.ReadValidationTypeSchemas();
        await Assert.That(protocol.RootElement.GetRawText()).IsEqualTo(expectedProtocol);
        await Assert.That(graph!.RootElement.GetRawText()).IsEqualTo(expectedGraph);

        using var sourceJson = JsonDocument.Parse(imported);
        var nodes = CountNodes(sourceJson.RootElement) + CountNodes(protocol.RootElement) + CountNodes(graph.RootElement);
        var depth = Math.Max(JsonDepth(sourceJson.RootElement),
            Math.Max(JsonDepth(protocol.RootElement), JsonDepth(graph.RootElement)));
        var documentBytes = Math.Max(Math.Max(rootBytes.Length, importedBytes.Length),
            Math.Max(protocolBytes, graphBytes));
        var totalBytes = rootBytes.Length + importedBytes.Length;
        var work = totalBytes + protocolBytes + graphBytes
            + importedBytes.Length // Materializing the imported schema.
            + (reference.Length * 4 + 1) + 1 + 1 // Import URI, resolution and merge.
            + (reference.Length * 2 + 1) // IDL string decoding and Unicode validation.
            + 13 // IDL token advances.
            + ("protocol".Length + "Root".Length + "import".Length + "schema".Length
                + "string".Length + "Get".Length + 6) // IDL identifier traversal.
            + ("schema".Length + 3) // Import-kind and delimiter lookahead.
            + ("Get".Length + 1) // Message-name validation.
            + 4 + 4 + 5 // Namespace normalization, graph traversal and schema reads.
            + ("First".Length + 1) // Named-type registration.
            + CountNodes(protocol.RootElement) + CountNodes(graph.RootElement);

        await Check(new() { MaxDocumentBytes = documentBytes + delta }, "limit.bytes");
        await Check(new() { MaxTotalBytes = totalBytes + delta }, "limit.total_bytes");
        await Check(new() { MaxNodes = nodes + delta }, "limit.nodes");
        await Check(new() { MaxDepth = depth + delta }, "limit.depth");
        await Check(new() { MaxWork = work + delta }, "limit.work");

        async Task Check(DocumentValidationOptions options, string code)
        {
            var result = await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", rootBytes, options with { ResolveReference = resolver });
            await Assert.That(result.Status).IsEqualTo(
                delta < 0 ? DocumentValidationStatus.Indeterminate : DocumentValidationStatus.Valid);
            if (delta < 0) { await Assert.That(result.Diagnostics.Single().Code).IsEqualTo(code); }
            else { await Assert.That(result.Diagnostics.Count).IsEqualTo(0); }
        }

        static int CountNodes(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => 1 + value.EnumerateObject().Sum(static property => CountNodes(property.Value)),
            JsonValueKind.Array => 1 + value.EnumerateArray().Sum(static item => CountNodes(item)),
            _ => 1
        };

        static int JsonDepth(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => 1 + value.EnumerateObject()
                .Select(static property => JsonDepth(property.Value)).DefaultIfEmpty(0).Max(),
            JsonValueKind.Array => 1 + value.EnumerateArray()
                .Select(static item => JsonDepth(item)).DefaultIfEmpty(0).Max(),
            _ => 1
        };
    }

    [Test]
    [Arguments(4, DocumentValidationStatus.Indeterminate)]
    [Arguments(5, DocumentValidationStatus.Valid)]
    public async Task AvroIdlAnonymousSchemaGraphChecksItsOwnTransformedDepth(
        int maxDepth, DocumentValidationStatus expected)
    {
        const string root = """
            protocol Root { import schema "https://schemas.example/Graph.avsc"; string Get(); }
            """;
        const string imported = """
            {"type":"array","items":{"type":"array","items":
              {"type":"record","name":"First","fields":[]}}}
            """;
        var options = new DocumentValidationOptions
        {
            MaxDepth = maxDepth,
            ResolveReference = (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported))
        };
        var idl = new AvroIdlSyntax(new ValidationContext(options, CancellationToken.None));
        using var protocol = await idl.ReadProtocolAsync(Encoding.UTF8.GetBytes(root), null);
        await Assert.That(protocol.RootElement.GetProperty("types")[0].GetProperty("name").GetString())
            .IsEqualTo("First");

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        }
    }

    [Test]
    [Arguments("schema")]
    [Arguments("protocolType")]
    [Arguments("protocolMessage")]
    public async Task AvroIdlImportsHonorConfiguredDepthAboveTheDefaultJsonLimit(string kind)
    {
        var arrays = string.Concat(Enumerable.Repeat("""{"type":"array","items":""", 65));
        var endings = new string('}', 65);
        var nestedLong = arrays + "\"long\"" + endings;
        var imported = kind switch
        {
            "schema" => arrays + """{"type":"record","name":"First","fields":[]}""" + endings,
            "protocolType" => """
                {"protocol":"Imported","types":[{"type":"record","name":"First","fields":[
                  {"name":"value","type":SCHEMA}]}],"messages":{}}
                """.Replace("SCHEMA", nestedLong, StringComparison.Ordinal),
            "protocolMessage" => """
                {"protocol":"Imported","messages":{"Deep":{"request":[],"response":SCHEMA}}}
                """.Replace("SCHEMA", nestedLong, StringComparison.Ordinal),
            _ => throw new InvalidOperationException(kind)
        };
        var importKind = kind == "schema" ? "schema" : "protocol";
        var root = $$"""
            protocol Root { import {{importKind}} "https://schemas.example/Deep"; string Get(); }
            """;
        var calls = 0;
        var options = new DocumentValidationOptions
        {
            MaxDepth = 80,
            ResolveReference = (uri, _) =>
            {
                calls++;
                if (uri != "https://schemas.example/Deep") { throw new InvalidOperationException(uri); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported));
            }
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(64, DocumentValidationStatus.Indeterminate)]
    [Arguments(68, DocumentValidationStatus.Indeterminate)]
    [Arguments(69, DocumentValidationStatus.Valid)]
    public async Task AvroIdlDeepAnonymousGraphUsesTheConfiguredInclusiveDepth(
        int maxDepth, DocumentValidationStatus expected)
    {
        const string root = """
            protocol Root { import schema "https://schemas.example/Graph.avsc"; string Get(); }
            """;
        var imported = string.Concat(Enumerable.Repeat("""{"type":"array","items":""", 66))
            + """{"type":"record","name":"First","fields":[]}"""
            + new string('}', 66);
        var options = new DocumentValidationOptions
        {
            MaxDepth = maxDepth,
            ResolveReference = (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported))
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        }
    }

    [Test]
    [Arguments(125, DocumentValidationStatus.Valid)]
    [Arguments(126, DocumentValidationStatus.Indeterminate)]
    public async Task AvroIdlAnonymousGraphEnforcesTheMaximumSupportedDepth(
        int arrays, DocumentValidationStatus expected)
    {
        const string root = """
            protocol Root { import schema "https://schemas.example/Graph.avsc"; string Get(); }
            """;
        var imported = string.Concat(Enumerable.Repeat("""{"type":"array","items":""", arrays))
            + """{"type":"record","name":"First","fields":[]}"""
            + new string('}', arrays);
        var options = new DocumentValidationOptions
        {
            MaxDepth = 128,
            ResolveReference = (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported))
        };

        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options);

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.depth");
        }
    }

    [Test]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    public async Task AvroIdlAnonymousSchemaGraphObservesCancellation(bool cancelBeforeValidation, int expectedCalls)
    {
        const string root = """
            protocol Root {
              import schema "https://schemas.example/First.avsc";
              import schema "https://schemas.example/Second.avsc";
              string Get();
            }
            """;
        const string imported =
            """[{"type":"record","name":"First","fields":[]},{"type":"array","items":"First"}]""";
        using var cancellation = new CancellationTokenSource();
        if (cancelBeforeValidation) { cancellation.Cancel(); }
        var calls = new List<string>();
        var options = new DocumentValidationOptions
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                cancellation.Cancel();
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(imported));
            }
        };

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await new BuiltInDocumentValidator().ValidateAsync(
                "AvroIDL/1.12.0", Encoding.UTF8.GetBytes(root), options, cancellation.Token));
        await Assert.That(calls.Count).IsEqualTo(expectedCalls);
        if (expectedCalls == 1) { await Assert.That(calls[0]).IsEqualTo("https://schemas.example/First.avsc"); }
    }
}
