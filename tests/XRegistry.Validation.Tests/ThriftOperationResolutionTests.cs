// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public sealed class ThriftOperationResolutionTests
{
    private const string Source = """
        namespace java example.services
        service Child extends Parent { oneway void Notify(1: string name) }
        exception Missing { 1: string detail }
        service Parent {
          /* Native declaration */ list<i32> Get(1: string name) throws (7: Missing missing); // trailing comment
        }
        """;

    [Test]
    public async Task SelectsInheritedMethodByEntryServiceAndPreservesDeclaredException()
    {
        var uri = new Uri("https://registry.example/apis/service");
        var result = await ApiOperationDocumentResolver.ResolveAsync("thrift", "text/plain; charset=utf-8",
            Encoding.UTF8.GetBytes(Source), Reference("Child", "Get"), uri);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(uri);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        var method = result.ThriftOperation!;
        await Assert.That(method.Service).IsEqualTo("Child");
        await Assert.That(method.DeclaringService).IsEqualTo("Parent");
        await Assert.That(method.ReturnType).IsEqualTo("list<i32>");
        await Assert.That(method.IsOneway).IsFalse();
        await Assert.That(method.Exceptions.Single()).IsEqualTo(new ThriftExceptionField(7, "missing", "Missing"));
        await Assert.That(method.Declaration).IsEqualTo("list<i32> Get(1: string name) throws (7: Missing missing)");
    }

    [Test]
    [Arguments("oneway")]
    [Arguments("async")]
    public async Task SelectsOnewayMethodWithoutInventingExceptionsOrAResponseType(string keyword)
    {
        var result = Resolve(Source.Replace("oneway", keyword, StringComparison.Ordinal), "Child", "Notify");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var method = result.ThriftOperation!;
        await Assert.That(method.IsOneway).IsTrue();
        await Assert.That(method.ReturnType).IsEqualTo("void");
        await Assert.That(method.Exceptions.Count).IsEqualTo(0);
        await Assert.That(method.Declaration).IsEqualTo($"{keyword} void Notify(1: string name)");
    }

    [Test]
    public async Task ThriftIncludeSearchDenialDoesNotExposeCallerDetails()
    {
        var result = await ApiOperationDocumentResolver.ResolveThriftSourceAsync("text/plain",
            "include 'base.thrift' service Child extends base.Parent {}"u8.ToArray(), Reference("Child", "Get"),
            new Uri("file:///idl/entry.thrift"), (_, _, _) => throw new UnauthorizedAccessException("Internal policy detail."));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Denied);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.denied");
        await Assert.That(result.Diagnostic.Detail).IsEqualTo("Caller policy denied a Thrift dependency.");
        await Assert.That(result.ThriftOperation).IsNull();
    }

    [Test]
    [Arguments("actual.v2", ApiOperationResolutionStatus.Selected)]
    [Arguments("link", ApiOperationResolutionStatus.Invalid)]
    public async Task ThriftIncludeSearchUsesTheResolvedFileProgramNameForQualification(string qualifier,
        ApiOperationResolutionStatus expected)
    {
        var source = Encoding.UTF8.GetBytes($$"""
            include 'link.thrift'
            service Child extends {{qualifier}}.Parent {}
            """);
        var result = await ApiOperationDocumentResolver.ResolveThriftSourceAsync("text/plain",
            source, Reference("Child", "Get"), new Uri("file:///idl/entry.thrift"), (_, _, _) =>
            ValueTask.FromResult<ApiOperationDependencyDocument?>(new(
                "service Parent { i32 Get() }"u8.ToArray(), "text/plain")
            {
                EffectiveUri = "file:///idl/real/actual.v2.thrift"
            }));

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.ThriftOperation!.DeclaringDocumentUri)
                .IsEqualTo(new Uri("file:///idl/real/actual.v2.thrift"));
            await Assert.That(result.ThriftOperation.Declaration).IsEqualTo("i32 Get()");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.extends");
            await Assert.That(result.ThriftOperation).IsNull();
        }
    }

    [Test]
    [Arguments("../vendor sources/shared.v2.idl", "shared.v2")]
    [Arguments("/catalog/shared", "shared")]
    [Arguments("quoted\\\"directory/shared.idl", "shared")]
    public async Task ThriftIncludeSearchAcceptsNativeSlashPathsAndNonThriftFilenames(string literal, string alias)
    {
        var source = Encoding.UTF8.GetBytes($"include \"{literal}\" service Child extends {alias}.Parent {{}}");
        var paths = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveThriftSourceAsync("text/plain", source,
            Reference("Child", "Get"), new Uri("file:///idl/app/entry.thrift"), (_, path, _) =>
            {
                paths.Add(path);
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(
                    "service Parent { i32 Get() }"u8.ToArray(), "text/plain")
                {
                    EffectiveUri = "file:///idl/search/" + (alias == "shared.v2" ? "shared.v2.idl" : "shared")
                });
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.ThriftOperation!.DeclaringService).IsEqualTo("Parent");
        await Assert.That(paths.Single()).IsEqualTo(literal.Replace("\\\"", "\"", StringComparison.Ordinal));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ThriftIncludeSearchUsesAuthoredPathsAndRequiresEffectiveDocumentIdentity(bool missingIdentity)
    {
        var entry = new Uri("file:///idl/app/entry.thrift");
        var baseUri = new Uri("file:///idl/search/base.thrift");
        var calls = new List<(Uri, string)>();
        var result = await ApiOperationDocumentResolver.ResolveThriftSourceAsync("text/plain",
            """
            include 'base.thrift'
            /** Service endpoint: https://service.example.test/thrift */
            service Child extends base.Parent {}
            """u8.ToArray(), Reference("Child", "Get"),
            entry, (origin, path, _) =>
            {
                calls.Add((origin, path));
                var document = path switch
                {
                    "base.thrift" => new ApiOperationDependencyDocument(
                        """
                        include 'local/counter.thrift'
                        service Parent {
                          /** Method endpoint: https://service.example.test/thrift/Get */
                          counter.Counter Get()
                        }
                        """u8.ToArray(), "text/plain")
                    {
                        EffectiveUri = missingIdentity ? null : baseUri.AbsoluteUri
                    },
                    "local/counter.thrift" => new ApiOperationDependencyDocument("typedef i32 Counter"u8.ToArray(), "text/plain")
                    {
                        EffectiveUri = "file:///idl/search/local/counter.thrift"
                    },
                    _ => throw new InvalidOperationException("Unexpected include.")
                };
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(document);
            });

        await Assert.That(calls.SequenceEqual(missingIdentity ? [(entry, "base.thrift")] :
            [(entry, "base.thrift"), (baseUri, "local/counter.thrift")])).IsTrue();
        if (missingIdentity)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.effective_uri");
            await Assert.That(result.ThriftOperation).IsNull();
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(result.ThriftOperation!.DeclaringDocumentUri).IsEqualTo(baseUri);
            await Assert.That(result.ThriftOperation.ReturnType).IsEqualTo("counter.Counter");
        }
    }

    [Test]
    [Arguments("selected", ApiOperationResolutionStatus.Selected, null)]
    [Arguments("media", ApiOperationResolutionStatus.Unsupported, "contenttype.unsupported")]
    [Arguments("cycle", ApiOperationResolutionStatus.Invalid, "thrift.include_cycle")]
    [Arguments("fragment", ApiOperationResolutionStatus.Invalid, "dependency.effective_uri")]
    public async Task ThriftContentAwareIncludesUseEffectiveSourceIdentity(
        string scenario, ApiOperationResolutionStatus expected, string? diagnostic)
    {
        const string entry = "https://registry.example/idl/entry.thrift";
        const string requested = "https://registry.example/idl/base.thrift";
        const string effective = "https://registry.example/moved/base.thrift";
        const string nested = "https://registry.example/moved/common.thrift";
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("Thrift", "text/plain",
            "include 'base.thrift' service Child extends base.Parent {}"u8.ToArray(), Reference("Child", "Get"),
            new Uri(entry), (uri, _) =>
            {
                calls.Add(uri);
                var document = uri switch
                {
                    requested => new ApiOperationDependencyDocument(
                        "include 'common.thrift' service Parent { common.Counter Get() }"u8.ToArray(),
                        scenario == "media" ? "application/json" : "text/plain")
                    {
                        EffectiveUri = scenario switch { "cycle" => entry, "fragment" => effective + "#part", _ => effective }
                    },
                    nested => new ApiOperationDependencyDocument("typedef i32 Counter"u8.ToArray(), "text/plain"),
                    _ => throw new UnauthorizedAccessException("Unexpected include URI.")
                };
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(document);
            });
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(diagnostic);
        await Assert.That(calls.SequenceEqual(scenario == "selected" ? [requested, nested] : [requested])).IsTrue();
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.ThriftOperation!.DeclaringDocumentUri).IsEqualTo(new Uri(effective));
            await Assert.That(result.ThriftOperation.ReturnType).IsEqualTo("common.Counter");
        }
    }

    [Test]
    [Arguments("identical")]
    [Arguments("bytes")]
    [Arguments("encoding")]
    public async Task ThriftContentAwareIncludesCompareCompetingRoutesToTheSameEffectiveDocument(string scenario)
    {
        const string effective = "https://registry.example/shared/base.thrift";
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("Thrift", "text/plain",
            "include 'first.thrift' include 'second.thrift' service Child extends first.Parent {}"u8.ToArray(),
            Reference("Child", "Get"), new Uri("https://registry.example/idl/entry.thrift"), (uri, _) =>
            {
                calls.Add(uri);
                var first = uri.EndsWith("/first.thrift", StringComparison.Ordinal);
                var bytes = scenario != "bytes" || first
                    ? "service Parent { void Get() }"u8.ToArray()
                    : "service Parent { string Get() }"u8.ToArray();
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(
                    new(bytes, !first && scenario == "encoding" ? "text/plain; charset=utf-16le" : "text/plain")
                    { EffectiveUri = effective });
            });
        var identical = scenario == "identical";
        await Assert.That(result.Status).IsEqualTo(identical
            ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        if (identical)
        {
            await Assert.That(result.ThriftOperation!.DeclaringDocumentUri!.AbsoluteUri).IsEqualTo(effective);
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.include_identity");
        }
        await Assert.That(calls.SequenceEqual(["https://registry.example/idl/first.thrift",
            "https://registry.example/idl/second.thrift"])).IsTrue();
    }

    [Test]
    [Arguments("example.services.Child", "Get")]
    [Arguments("child", "Get")]
    [Arguments("Child", "get")]
    [Arguments("Parent", "Notify")]
    public async Task DoesNotMatchTargetLanguageNamespacesCaseVariantsOrDescendantMethods(string service, string operation)
    {
        var result = Resolve(Source, service, operation);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(result.ThriftOperation).IsNull();
    }

    [Test]
    [Arguments("service Child { void Get(), void Get() }", "thrift.ambiguous")]
    [Arguments("service Child extends Parent { void Get() } service Parent { void Get() }", "thrift.ambiguous")]
    [Arguments("service Child extends Parent {} service Parent extends Child {}", "thrift.extends")]
    [Arguments("service Child extends Missing {}", "thrift.extends")]
    [Arguments("service Child extends false { void Get() }", "thrift.syntax")]
    [Arguments("service Child { oneway i32 Get() }", "thrift.oneway")]
    [Arguments("service Child { async i32 Get() }", "thrift.oneway")]
    [Arguments("exception E {} service Child { async void Get() throws (1: E fault) }", "thrift.oneway")]
    [Arguments("service Child { void Get() throws (1: i32 wrong) }", "thrift.type")]
    [Arguments("exception E {} struct Record { 1: E fault } service Child { void Get() }", "thrift.exception_type")]
    [Arguments("exception E {} typedef E Alias service Child { Alias Get() }", "thrift.exception_type")]
    [Arguments("exception E {} typedef E Alias service Child { void Get(1: Alias fault) }", "thrift.exception_type")]
    [Arguments("service Child { void Get() } /* unclosed", "thrift.syntax")]
    [Arguments("service async {} service Child { void Get() }", "thrift.syntax")]
    [Arguments("service Child { void Get(), void oneway() }", "thrift.syntax")]
    [Arguments("service Child { void Get(), void true() }", "thrift.syntax")]
    [Arguments("const i32 true = 1 service Child { void Get() }", "thrift.syntax")]
    [Arguments("typedef i32 async service Child { void Get() }", "thrift.syntax")]
    [Arguments("struct oneway {} service Child { void Get() }", "thrift.syntax")]
    [Arguments("enum E { false = 0 } service Child { void Get() }", "thrift.syntax")]
    [Arguments("service Child { void Get() (optional='1') }", "thrift.syntax")]
    public async Task RejectsAmbiguousInvalidOrIncompleteEntryDocuments(string source, string diagnostic)
    {
        var result = Resolve(source, "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation).IsNull();
    }

    [Test]
    [Arguments("oneway", true)]
    [Arguments("required", true)]
    [Arguments("true", false)]
    [Arguments("false", false)]
    [Arguments("cpp_type", false)]
    [Arguments("xsd_all", false)]
    [Arguments("xsd_optional", false)]
    [Arguments("xsd_nillable", false)]
    [Arguments("xsd_attrs", false)]
    public async Task ThriftMethodAndFieldNamesUseDifferentKeywordRules(string name, bool allowed)
    {
        var source = $"service Child {{ void Get(1: string {name}) }}";
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        if (allowed)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(result.ThriftOperation!.Parameters.Single().Name).IsEqualTo(name);
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.syntax");
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        }
    }

    [Test]
    [Arguments("const Count Number = 1.5;", "thrift.constant_type")]
    [Arguments("const string Label = 1;", "thrift.constant_type")]
    [Arguments("const list<i32> Values = {1: 2};", "thrift.constant_type")]
    [Arguments("const map<string,list<Count>> Values = {'key': [1, 'two']};", "thrift.constant_type")]
    [Arguments("const map<Count,string> Values = {'key': 'value'};", "thrift.constant_type")]
    [Arguments("const set<Count> Values = [1, [2]];", "thrift.constant_type")]
    [Arguments("const Count Number = 9223372036854775808;", "thrift.constant_range")]
    [Arguments("struct Row { 1: Count number = 'one' }", "thrift.constant_type")]
    public async Task RejectsIncompatibleLiteralShapesAndOutOfRangeDecimalTokens(string declaration, string diagnostic)
    {
        var result = Resolve("typedef i64 Count; " + declaration + " service Child { void Get() }", "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation).IsNull();
    }

    [Test]
    [Arguments("byte", "127", true)]
    [Arguments("byte", "128", false)]
    [Arguments("i8", "-128", true)]
    [Arguments("i8", "-129", false)]
    [Arguments("i16", "32767", true)]
    [Arguments("i16", "32768", false)]
    [Arguments("i16", "-32768", true)]
    [Arguments("i16", "-32769", false)]
    [Arguments("i32", "2147483647", true)]
    [Arguments("i32", "2147483648", false)]
    [Arguments("i32", "-2147483648", true)]
    [Arguments("i32", "-2147483649", false)]
    public async Task ThriftChecksTheResolvedSignedWidthOfNestedAndReferencedConstants(string type, string literal, bool valid)
    {
        var source = "typedef " + type + " Element const i64 Wide = " + literal +
            " struct Row { 1: list<Element> values = [Wide] } service Child { void Get() }";
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.constant_range");
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("thrift.constant_range");
        }
    }

    [Test]
    [Arguments("{'number': 7}", null)]
    [Arguments("{'text': 'seven'}", null)]
    [Arguments("{}", "thrift.constant_union")]
    [Arguments("{'number': 7, 'text': 'seven'}", "thrift.constant_union")]
    [Arguments("{'number': 7, 'number': 8}", "thrift.constant_union")]
    [Arguments("{'unknown': 7}", "thrift.constant_field")]
    [Arguments("{'number': 'seven'}", "thrift.constant_type")]
    public async Task ThriftUnionInitializersSelectExactlyOneDeclaredMember(string literal, string? error)
    {
        var source = "union Choice { 1: i32 number; 2: string text } typedef Choice Selected " +
            "const Selected Value = " + literal + " struct Row { 1: list<Selected> items = [Value] } service Child { void Get() }";
        var resolution = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        if (error is null)
        {
            await Assert.That(resolution.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
            return;
        }
        await Assert.That(resolution.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(resolution.Diagnostic!.Code).IsEqualTo(error);
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(error);
    }

    [Test]
    [Arguments("+1.7976931348623157e308", true)]
    [Arguments("-1.7976931348623157e308", true)]
    [Arguments("1.7976931348623159e308", false)]
    [Arguments("-1.7976931348623159e308", false)]
    [Arguments("5e-324", true)]
    public async Task ThriftRejectsFloatingPointLiteralsThatOverflowToInfinity(string literal, bool valid)
    {
        var source = "typedef double Value service Child { void Get(1: list<Value> values = [" + literal + "]) }";
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.constant_range");
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("thrift.constant_range");
        }
    }

    [Test]
    [Arguments("00112233-4455-6677-8899-AABBCCDDEEFF", true)]
    [Arguments("00000000-0000-0000-0000-000000000000", true)]
    [Arguments("{00112233-4455-6677-8899-AABBCCDDEEFF}", true)]
    [Arguments("{00112233445566778899aabbccddeeff}", false)]
    [Arguments("{00112233-4455-6677-8899-aabbccddeeff)", false)]
    [Arguments("00112233445566778899aabbccddeeff", false)]
    [Arguments("00112233-4455-6677-8899-aabbccddeezz", false)]
    [Arguments("urn:uuid:00112233-4455-6677-8899-aabbccddeeff", false)]
    [Arguments(" 00112233-4455-6677-8899-aabbccddeeff", false)]
    public async Task ThriftUuidDefaultsRequireHyphenatedHexadecimalValues(string literal, bool valid)
    {
        var source = "typedef uuid Key const string Authored = '" + literal +
            "' service Child { void Get(1: list<Key> keys = [Authored]) }";
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.constant_uuid");
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("thrift.constant_uuid");
        }
    }

    [Test]
    [Arguments("union Choice { 1: i32 number; 2: string text }", null)]
    [Arguments("union Choice { 1: i32 number; 2: string text = 'seven' }", null)]
    [Arguments("union Choice { 1: i32 number = 0; 2: string text = '' }", "thrift.union_default")]
    [Arguments("union Choice { 1: i32 number = 'seven'; 2: string text }", "thrift.constant_type")]
    [Arguments("struct Choice { 1: i32 number = 0; 2: string text = '' }", null)]
    public async Task ThriftAllowsAtMostOneDefaultPerUnionDeclaration(string declaration, string? error)
    {
        var source = declaration + " service Child { void Get(1: Choice choice) }";
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(error is null ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(validation.Status).IsEqualTo(error is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (error is not null)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo(error);
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo(error);
        }
    }

    [Test]
    [Arguments("MIN = -2147483648, NEXT", "NEXT", true)]
    [Arguments("LAST = 2147483647, MIN = -2147483648, NEXT", "-2147483647", true)]
    [Arguments("BELOW = -2147483649", "BELOW", false)]
    [Arguments("ABOVE = 2147483648", "ABOVE", false)]
    [Arguments("LAST = 2147483647, NEXT", "NEXT", false)]
    [Arguments("Off = false, On = true, Next", "0", true)]
    [Arguments("Off = false, On = true, Next", "2", true)]
    public async Task ThriftEnumValuesUseSignedInt32AndCheckImplicitOverflow(string members, string initializer, bool valid)
    {
        var source = "enum Reading { " + members + " } const Reading Value = " +
            (initializer[0] == '-' || char.IsAsciiDigit(initializer[0]) ? initializer : "Reading." + initializer) +
            " service Child { Reading Get() }";
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (!valid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.enum");
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("thrift.enum");
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("field")]
    [Arguments("enum")]
    [Arguments("constant")]
    public async Task ThriftHexIntegersUseTheSameRangeAndIdentityRulesAsDecimal(string? invalid)
    {
        var source = "enum Reading { START = -0x2, NEXT } const Reading First = -0x1 " +
            "const i64 Wide = " + (invalid == "constant" ? "0x8000000000000000" : "+0x7e") +
            (invalid == "enum" ? " enum Bad { TooLarge = 0x80000000 }" : "") +
            " service Child { void Get(0xE: i8 mode = Wide" +
            (invalid == "field" ? ", 14: i32 duplicate" : "") + ") }";
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        if (invalid is null)
        {
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(result.ThriftOperation!.Parameters.Single().Id).IsEqualTo((short?)14);
            return;
        }
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(invalid switch
        {
            "field" => "thrift.field_id",
            "enum" => "thrift.enum",
            _ => "thrift.constant_range"
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ThriftFieldIdsRecognizeIntegerAliasesAndDetectNumericDuplicates(bool duplicate)
    {
        var source = "exception Failure {} service Child { void Get(true: string label, " +
            (duplicate ? "1" : "2") + ": i32 count) throws (true: Failure fault) }";
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        if (duplicate)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.field_id");
            await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("thrift.field_id");
            return;
        }
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        var method = result.ThriftOperation!;
        await Assert.That(method.Parameters[0].Id).IsEqualTo((short?)1);
        await Assert.That(method.Exceptions.Single().Id).IsEqualTo((short?)1);
        await Assert.That(method.Declaration).IsEqualTo("void Get(true: string label, 2: i32 count) throws (true: Failure fault)");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ThriftPreservesNativeFieldReferenceMarkersInSelectedMethods(bool misplaced)
    {
        var source = "struct Request { 1: string &name } exception Failure {} " +
            "service Child { void Get(1: Request " + (misplaced ? "request&" : "&request") +
            ", 2: string label) throws (1: Failure &failure) }";
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", Encoding.UTF8.GetBytes(source));
        var result = Resolve(source, "Child", "Get");
        if (misplaced)
        {
            await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            return;
        }
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var method = result.ThriftOperation!;
        await Assert.That(method.Parameters[0]).IsEqualTo(new ThriftParameter(1, "request", "Request", null, null) { IsReference = true });
        await Assert.That(method.Parameters[1].IsReference).IsFalse();
        await Assert.That(method.Exceptions.Single()).IsEqualTo(new ThriftExceptionField(1, "failure", "Failure") { IsReference = true });
        await Assert.That(method.Declaration).Contains("Request &request");
    }

    [Test]
    [Arguments("namespace py catalog.v2", true)]
    [Arguments("namespace py catalog.2", true)]
    [Arguments("namespace py catalog.async", true)]
    [Arguments("namespace * catalog.default", true)]
    [Arguments("namespace async catalog.v2", false)]
    [Arguments("namespace py false", false)]
    [Arguments("namespace * oneway", false)]
    [Arguments("namespace py catalog..v2", false)]
    [Arguments("namespace py catalog.", false)]
    public async Task ThriftQualifiedNamesRequireNonemptySegments(string header, bool valid)
    {
        var source = header + "\nservice Child { void Get() }";
        var bytes = Encoding.UTF8.GetBytes(source);
        var result = Resolve(source, "Child", "Get");
        var validation = await new BuiltInDocumentValidator().ValidateAsync("Thrift", bytes);
        await Assert.That(result.Status).IsEqualTo(valid ? ApiOperationResolutionStatus.Selected : ApiOperationResolutionStatus.Invalid);
        await Assert.That(validation.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        if (valid) { await Assert.That(result.ThriftOperation!.Service).IsEqualTo("Child"); }
        else { await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.syntax"); }
    }

    [Test]
    public async Task AcceptsCompatibleLiteralShapesThroughAliases()
    {
        var result = Resolve("""
            typedef i64 Count
            typedef list<Count> Counts
            const Count Minimum = -9223372036854775808
            const Count Maximum = +9223372036854775807
            const bool Enabled = true
            const double Scale = 1e-2
            const Counts Values = [Minimum, Maximum]
            service Child { void Get(1: double limit = 2, 2: bool enabled = false) }
            """, "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.ThriftOperation!.Name).IsEqualTo("Get");
    }

    [Test]
    [Arguments("Shared", ApiOperationResolutionStatus.Selected, null)]
    [Arguments("shared.Count", ApiOperationResolutionStatus.Invalid, "thrift.constant_type")]
    [Arguments("NotDeclared", ApiOperationResolutionStatus.Invalid, "thrift.constant_reference")]
    public async Task ResolvesNamedValuesFromTheValueDocumentNotTheTypeDocument(string value,
        ApiOperationResolutionStatus expected, string? diagnostic)
    {
        var source = "include 'shared.thrift' const string Shared = 'local' " +
            "service Child { void Get(1: shared.Result value = {'label': " + value + "}) }";
        var result = await ApiOperationDocumentResolver.ResolveAsync("Thrift", "text/plain", Encoding.UTF8.GetBytes(source),
            Reference("Child", "Get"), new Uri("https://registry.example/idl/child.thrift"),
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>( """
                const i32 Shared = 7
                const i32 Count = Shared
                struct Result { 1: string label }
                """u8.ToArray()));
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation?.Name).IsEqualTo(diagnostic is null ? "Get" : null);
    }

    [Test]
    [Arguments("const list<i32> First = [Second] const i32 Second = Second", "thrift.constant_cycle")]
    [Arguments("const i32 First = Second const i32 Second = First", "thrift.constant_cycle")]
    [Arguments("enum Mode { Live } const Mode Value = Mode.Unknown", "thrift.constant_reference")]
    [Arguments("enum Mode { Live } const Mode Value = 9", "thrift.constant_type")]
    [Arguments("enum Mode { Live } enum Other { Live } const Mode Value = Other.Live", "thrift.constant_type")]
    public async Task RejectsCyclicOrInvalidNamedConstantsAndEnumValues(string source, string diagnostic)
    {
        var result = Resolve(source + " service Child { void Get() }", "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation).IsNull();
    }

    [Test]
    public async Task AcceptsExactEnumMembersAndNamedLiteralChains()
    {
        var result = Resolve("""
            enum Mode { Live = 3, Staged }
            const Mode Selected = Mode.Live
            const Mode Default = Selected
            const Mode Alternate = 4
            const i32 Numeric = Mode.Live
            service Child { void Get(1: Mode mode = Default, 2: Mode other = Staged) }
            """, "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.ThriftOperation!.Name).IsEqualTo("Get");
    }

    [Test]
    [Arguments("{'entries': [{'count': 7}]}", null)]
    [Arguments("{Entries: [{'count': 7}]}", null)]
    [Arguments("{Entries: [], 'entries': []}", "thrift.constant_field")]
    [Arguments("{Missing: []}", "thrift.constant_reference")]
    [Arguments("{'entries': [{'count': 'seven'}]}", "thrift.constant_type")]
    [Arguments("{'entries': [{'Count': 7}]}", "thrift.constant_field")]
    [Arguments("{'entries': [{'count': 7, \"count\": 8}]}", "thrift.constant_field")]
    [Arguments("{1: []}", "thrift.constant_field")]
    public async Task ValidatesExactRecordLiteralMembersInTheDeclaringInclude(string literal, string? diagnostic)
    {
        var source = "include 'common.thrift' typedef string Count const string Entries = 'entries' " +
            "service Child { void Get(1: common.Result options = " + literal + ") }";
        var result = await ApiOperationDocumentResolver.ResolveAsync("Thrift", "text/plain", Encoding.UTF8.GetBytes(source),
            Reference("Child", "Get"), new Uri("https://registry.example/idl/child.thrift"),
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>( """
                typedef i64 Count
                struct Entry { 1: Count count }
                struct Result { 1: list<Entry> entries }
                """u8.ToArray()));
        await Assert.That(result.Status).IsEqualTo(diagnostic is null ? ApiOperationResolutionStatus.Selected :
            ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic?.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation?.Name).IsEqualTo(diagnostic is null ? "Get" : null);
    }

    [Test]
    [Arguments("7", ApiOperationResolutionStatus.Selected)]
    [Arguments("'seven'", ApiOperationResolutionStatus.Invalid)]
    public async Task ValidatesNestedAliasElementsInTheDeclaringIncludeScope(string literal, ApiOperationResolutionStatus expected)
    {
        var source = "include 'common.thrift' typedef string Count " +
            "const common.Values Samples = {'first': [" + literal + "]} service Child { void Get() }";
        var result = await ApiOperationDocumentResolver.ResolveAsync("Thrift", "text/plain", Encoding.UTF8.GetBytes(source),
            Reference("Child", "Get"), new Uri("https://registry.example/idl/child.thrift"),
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                "typedef i64 Count typedef map<string,list<Count>> Values"u8.ToArray()));
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == ApiOperationResolutionStatus.Invalid)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("thrift.constant_type");
            await Assert.That(result.ThriftOperation).IsNull();
        }
        else
        {
            await Assert.That(result.ThriftOperation!.Name).IsEqualTo("Get");
        }
    }

    [Test]
    public async Task AcceptsConstantsAndAnnotationsAndPreservesAnnotatedMethodText()
    {
        const string declaration = "list cpp_type 'NativeList' <i32> Get(1: i32 offset = Default (field.flag)) (method.name='get')";
        var source = """
            namespace java example.services (namespace.flag)
            const i32 Default = 2;
            const map<string,list<i32>> Defaults = {'samples': [1, 2]}
            enum Mode { Live (enum.label='Live') } (enum.flag)
            struct Record xsd_all { 1: i32 offset xsd_optional xsd_attrs { 1: string label } }
            """ + "\nservice Child { " + declaration + "; } (service.flag)";
        var result = Resolve(source, "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.ThriftOperation!.ReturnType).IsEqualTo("list<i32>");
        await Assert.That(result.ThriftOperation!.Declaration).IsEqualTo(declaration);
    }

    [Test]
    [Arguments("const i32 Number = ; service Child { void Get() }", "thrift.syntax")]
    [Arguments("const Unknown Number = 1; service Child { void Get() }", "thrift.type")]
    [Arguments("const i32 Number = 1; const i32 Number = 2; service Child { void Get() }", "thrift.duplicate_constant")]
    [Arguments("service Child { void Get() (method.flag = 1) }", "thrift.syntax")]
    [Arguments("service Child { list cpp_type NativeList<i32> Get() }", "thrift.syntax")]
    public async Task RejectsMalformedConstantsAndAnnotationsBeforeSelecting(string source, string diagnostic)
    {
        var result = Resolve(source, "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation).IsNull();
    }

    [Test]
    [Arguments("service A extends B {} service B extends A {}", "thrift.extends")]
    [Arguments("service A { void Other() } service B extends A { void Other() }", "thrift.ambiguous")]
    public async Task RejectsInvalidInheritanceInUnselectedIncludedServices(string dependency, string diagnostic)
    {
        var result = await ApiOperationDocumentResolver.ResolveAsync("Thrift", "text/plain",
            "include 'helper.thrift' service Child { void Get() }"u8.ToArray(),
            Reference("Child", "Get"), new Uri("https://registry.example/idl/child.thrift"),
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(dependency)));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation).IsNull();
    }

    [Test]
    public async Task SiblingServicesMayDeclareTheSameMethodIndependently()
    {
        var result = Resolve("service Base { void Read() } service Child extends Base { i32 Get() } " +
            "service Sibling extends Base { string Get() }", "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.ThriftOperation!.DeclaringService).IsEqualTo("Child");
        await Assert.That(result.ThriftOperation!.ReturnType).IsEqualTo("i32");
    }

    [Test]
    public async Task ResolvesTypedefChainsAcrossIncludesWithoutReplacingAuthoredSignature()
    {
        var uri = new Uri("https://registry.example/idl/child.thrift");
        var bytes = """
            include 'shared.thrift'
            typedef shared.ErrorAlias LocalError
            typedef list<shared.Record> Result
            service Child { Result Get() throws (1: LocalError missing) }
            """u8.ToArray();
        var result = await ApiOperationDocumentResolver.ResolveAsync("Thrift", "text/plain", bytes,
            Reference("Child", "Get"), uri, (target, _) =>
            {
                if (target != "https://registry.example/idl/shared.thrift") { throw new InvalidOperationException(target); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    "struct Record {} exception Missing {} typedef Missing ErrorAlias"u8.ToArray());
            });
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.ThriftOperation!.ReturnType).IsEqualTo("Result");
        await Assert.That(result.ThriftOperation!.Exceptions.Single().Type).IsEqualTo("LocalError");
        await Assert.That(result.ThriftOperation!.Declaration).IsEqualTo("Result Get() throws (1: LocalError missing)");
    }

    [Test]
    [Arguments("typedef B A typedef A B", "thrift.typedef_cycle")]
    [Arguments("typedef list<A> A", "thrift.typedef_cycle")]
    [Arguments("typedef map<string,B> A typedef list<A> B", "thrift.typedef_cycle")]
    [Arguments("typedef list<Unknown> A", "thrift.type")]
    [Arguments("typedef i32 A typedef i64 A", "thrift.duplicate_declaration")]
    [Arguments("typedef i32 A service Child { void Get() throws (1: A error) }", "thrift.type")]
    public async Task RejectsInvalidAliasesEvenWhenNotPartOfSelectedSignature(string source, string diagnostic)
    {
        var result = Resolve(source.Contains("service", StringComparison.Ordinal) ? source : source + " service Child { void Get() }",
            "Child", "Get");
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation).IsNull();
    }

    [Test]
    public async Task ResolvesNestedIncludesByDeclaringDocumentWithoutPromotingIncludedServices()
    {
        var uri = new Uri("https://registry.example/idl/child.thrift");
        const string parent = "https://registry.example/idl/shared/parent.thrift";
        const string ancestor = "https://registry.example/idl/ancestor.thrift";
        var requests = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Dependency(string target, CancellationToken _)
        {
            requests.Add(target);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(target switch
            {
                parent => "include '../ancestor.thrift' service Parent extends ancestor.Parent {}"u8.ToArray(),
                ancestor => """
                    exception Missing {}
                    typedef i64 Count
                    service Parent {
                      void Get(1: optional list<Count> values = [1, /* kept */ 2],
                               string note, 4: required string key = 'x') throws (1: Missing missing)
                    }
                    """u8.ToArray(),
                _ => throw new InvalidOperationException(target)
            });
        }
        var bytes = "include 'shared/parent.thrift' service Child extends parent.Parent {}"u8.ToArray();
        var result = await ApiOperationDocumentResolver.ResolveAsync("Thrift", "text/plain", bytes,
            Reference("Child", "Get"), uri, Dependency);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(uri);
        await Assert.That(result.ThriftOperation!.DeclaringDocumentUri!.AbsoluteUri).IsEqualTo(ancestor);
        await Assert.That(result.ThriftOperation!.DeclaringService).IsEqualTo("Parent");
        await Assert.That(result.ThriftOperation!.Exceptions.Single().Type).IsEqualTo("Missing");
        var parameters = result.ThriftOperation.Parameters;
        await Assert.That(string.Join(",", parameters.Select(static parameter => parameter.Name))).IsEqualTo("values,note,key");
        await Assert.That(parameters[0]).IsEqualTo(new ThriftParameter(1, "values", "list<Count>", "optional", "[1, /* kept */ 2]"));
        await Assert.That(parameters[1]).IsEqualTo(new ThriftParameter(null, "note", "string", null, null));
        await Assert.That(parameters[2]).IsEqualTo(new ThriftParameter(4, "key", "string", "required", "'x'"));
        await Assert.That(string.Join(",", requests)).IsEqualTo($"{parent},{ancestor}");
        foreach (var service in new[] { "Parent", "parent.Parent" })
        {
            var omitted = await ApiOperationDocumentResolver.ResolveAsync("Thrift", "text/plain", bytes,
                Reference(service, "Get"), uri, Dependency);
            await Assert.That(omitted.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        }
    }

    [Test]
    [Arguments("missing", ApiOperationResolutionStatus.Indeterminate, "reference.unresolved")]
    [Arguments("unknown-base-uri", ApiOperationResolutionStatus.Indeterminate, "dependency.base_uri")]
    [Arguments("normalizing-host", ApiOperationResolutionStatus.Indeterminate, "dependency.host")]
    [Arguments("denied", ApiOperationResolutionStatus.Denied, "dependency.denied")]
    [Arguments("cycle", ApiOperationResolutionStatus.Invalid, "thrift.include_cycle")]
    [Arguments("ambiguous", ApiOperationResolutionStatus.Invalid, "thrift.ambiguous")]
    [Arguments("absolute-path", ApiOperationResolutionStatus.Unsupported, "thrift.include_path")]
    public async Task IncludeFailuresDoNotSelectMethods(string scenario, ApiOperationResolutionStatus expected, string diagnostic)
    {
        var requests = 0;
        ValueTask<ReadOnlyMemory<byte>?> Dependency(string target, CancellationToken _)
        {
            requests++;
            if (target != "https://registry.example/idl/parent.thrift") { throw new InvalidOperationException(target); }
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(scenario switch
            {
                "denied" => throw new UnauthorizedAccessException("No read grant."),
                "cycle" => "include 'child.thrift' service Parent {}"u8.ToArray(),
                "ambiguous" => "service Parent { void Get() }"u8.ToArray(),
                _ => (ReadOnlyMemory<byte>?)null
            });
        }
        var result = await ApiOperationDocumentResolver.ResolveAsync("Thrift", "text/plain",
            Encoding.UTF8.GetBytes(scenario == "absolute-path"
                ? "include 'https://other.example/parent.thrift' service Child { void Get() }"
                : "include 'parent.thrift' service Child extends parent.Parent { void Get() }"),
            Reference("Child", "Get"), scenario switch
            {
                "unknown-base-uri" => null,
                "normalizing-host" => new Uri("https://127.1/idl/child.thrift"),
                _ => new Uri("https://registry.example/idl/child.thrift")
            },
            Dependency);
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(diagnostic);
        await Assert.That(result.ThriftOperation).IsNull();
        await Assert.That(requests).IsEqualTo(scenario is "unknown-base-uri" or "normalizing-host" or "absolute-path" ? 0 : 1);
    }

    private static ApiOperationResolutionResult Resolve(string source, string service, string operation) =>
        ApiOperationDocumentResolver.Resolve("Thrift", "text/plain", Encoding.UTF8.GetBytes(source), Reference(service, operation));

    private static ApiOperationReference Reference(string service, string operation) =>
        ApiOperationReference.Parse($"/apigroups/g/apis/a#services/{service}/operations/{operation}");
}
