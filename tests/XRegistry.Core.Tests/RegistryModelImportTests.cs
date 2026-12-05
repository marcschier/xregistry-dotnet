// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Core.Tests;

public class RegistryModelImportTests
{
    [Test]
    [Arguments("false", "model_error")]
    [Arguments("\"external.json#/%7E2\"", "invalid_json_pointer")]
    [Arguments("\"bad%XY.json\"", "model_error")]
    public async Task MalformedLaterIncludeEntryDoesNotAcquireEarlierSibling(string entry, string code)
    {
        var source = RegistryJson.Parse($$"""{"$includes":["first.json",{{entry}}]}""");
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://example.test/models/first.json"] = "{}"
        });
        var failure = TestErrors.Capture(() => RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://example.test/models/root.json"),
            Resolver = resolver
        }));

        await Assert.That(failure.Code).IsEqualTo(code);
        await Assert.That(failure.Path).IsEqualTo("/$includes/1");
        await Assert.That(resolver.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("#/missing/~2")]
    [Arguments("external.json#/missing/%7E2")]
    [Arguments("external.json#/last~")]
    public async Task InvalidIncludePointerSyntaxIsRejectedBeforeLookupOrAcquisition(string reference)
    {
        var source = RegistryJson.Parse($$$"""{"$include":"{{{JsonEncodedText.Encode(reference)}}}"}""");
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://example.test/models/external.json"] = "{}"
        });
        var failure = TestErrors.Capture(() => RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://example.test/models/root.json"),
            Resolver = resolver
        }));

        await Assert.That(failure.Code).IsEqualTo("invalid_json_pointer");
        await Assert.That(failure.Path).IsEqualTo("/$include");
        await Assert.That(resolver.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("bad%XY.json")]
    [Arguments("bad name.json")]
    [Arguments("https://cdn.example.test/bad%XY.json")]
    [Arguments("//cdn.example.test/bad name.json")]
    public async Task MalformedUrlIncludesAreRejectedBeforeCallingTheResolver(string reference)
    {
        var source = RegistryJson.Parse($$$"""{"$include":"{{{JsonEncodedText.Encode(reference)}}}"}""");
        var resolver = new Documents(new(StringComparer.Ordinal));
        var failure = TestErrors.Capture(() => RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://example.test/models/root.json"),
            Resolver = resolver
        }));

        await Assert.That(failure.Code).IsEqualTo("model_error");
        await Assert.That(failure.Path).IsEqualTo("/$include");
        await Assert.That(resolver.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(@".\external model.json", "file:///C:/models/root.json", "file:///C:/models/external%20model.json")]
    [Arguments(@"\\files.example.test\share\external model.json", "file://files.example.test/share/root.json",
        "file://files.example.test/share/external%20model.json")]
    [Arguments(@".\external model.json", "file:///opt/models/root.json", null)]
    [Arguments(@"\\127.1\share\external model.json", "file://files.example.test/share/root.json", null)]
    public async Task LiveFileIncludesUseTheSameNativePathPolicyAsCapture(string reference, string origin, string? target)
    {
        var source = RegistryJson.Parse($$$"""{"$include":"{{{JsonEncodedText.Encode(reference)}}}"}""");
        var supplied = new Dictionary<string, string>(StringComparer.Ordinal);
        if (target is not null) { supplied.Add(target, """{"attributes":{"answer":"integer"}}"""); }
        var resolver = new Documents(supplied);
        var options = new RegistryModelCompilationOptions { SourceUri = new Uri(origin), Resolver = resolver };
        if (target is null)
        {
            var failure = TestErrors.Capture(() => RegistryModel.Compile(source, options));
            await Assert.That(failure.Code).IsEqualTo("model_error");
            await Assert.That(failure.Path).IsEqualTo("/$include");
            await Assert.That(resolver.Calls).IsEqualTo(0);
        }
        else
        {
            var compiled = RegistryModel.Compile(source, options);
            await Assert.That(compiled.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
            await Assert.That(resolver.Calls).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ResolvesIncludesWithLocalAndEarlierPrecedence()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"$includes":["first.json#/attributes","second.json#/attributes"],
             "local":{"type":"string","description":"local wins"}}}
            """);
        var resolver = new Documents(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["https://example.test/models/first.json"] =
                """{"attributes":{"local":{"type":"boolean"},"a":{"type":"integer","description":"first wins"}}}""",
            ["https://example.test/models/second.json"] =
                """{"attributes":{"a":{"type":"string"},"b":{"type":"boolean"}}}"""
        });
        var model = RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://example.test/models/root.json"),
            Resolver = resolver
        });
        await Assert.That(model.Attributes["local"].Type).IsEqualTo(RegistryValueType.String);
        await Assert.That(model.Attributes["a"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(model.Attributes["a"].Description).IsEqualTo("first wins");
        await Assert.That(model.Attributes["b"].Type).IsEqualTo(RegistryValueType.Boolean);
        await Assert.That(model.Source.RootElement.GetProperty("attributes").GetProperty("$includes").GetArrayLength()).IsEqualTo(2);
        await Assert.That(model.EffectiveModel.RootElement.GetProperty("attributes").TryGetProperty("$includes", out _)).IsFalse();
    }

    [Test]
    public async Task ResolvesRelativeIncludesAgainstTheirOwnDocument()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""{"$include":"parts/first.json"}"""), new()
        {
            SourceUri = new Uri("https://example.test/root.json"),
            Resolver = new Documents(new(StringComparer.Ordinal)
            {
                ["https://example.test/parts/first.json"] = """{"attributes":{"$include":"../common.json#/a~1b~0c"}}""",
                ["https://example.test/common.json"] = """{"a/b~c":{"answer":"integer"}}"""
            })
        });
        await Assert.That(model.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
    }

    [Test]
    [Arguments("/shared/model.json", "https://example.test/shared/model.json")]
    [Arguments("//cdn.example.test/shared/model.json", "https://cdn.example.test/shared/model.json")]
    public async Task ResolvesRootAndNetworkPathIncludesAgainstSourceUri(string reference, string target)
    {
        var source = RegistryJson.Parse($$"""{"$include":"{{reference}}"}""");
        var model = RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://example.test/models/root.json"),
            Resolver = new Documents(new(StringComparer.Ordinal)
            {
                [target] = """{"attributes":{"answer":"integer"}}"""
            })
        });

        await Assert.That(model.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
    }

    [Test]
    [Arguments("https://127.1/model.json")]
    [Arguments("https://2130706433/model.json")]
    [Arguments("https://0x7f000001/model.json")]
    [Arguments("https://0177.0.0.1/model.json")]
    [Arguments("//127.1/model.json")]
    [Arguments("//0x7f000001/model.json")]
    public async Task NumericRegisteredNameIncludesNeverAliasAnIpv4SourceOrReachTheResolver(string reference)
    {
        var source = RegistryJson.Parse($$"""{"$include":"{{reference}}"}""");
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://127.0.0.1/model.json"] = """{"attributes":{"answer":"integer"}}"""
        });
        var error = TestErrors.Capture(() => RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://127.0.0.1/model.json"),
            Resolver = resolver
        }));

        await Assert.That(error.Code).IsEqualTo("model_resolution_failed");
        await Assert.That(error.Path).IsEqualTo("/$include");
        await Assert.That(resolver.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("dependency.json")]
    [Arguments("/model.json")]
    [Arguments("?view=other")]
    public async Task RelativeIncludesDoNotInheritAnAmbiguousNumericAuthority(string reference)
    {
        var source = RegistryJson.Parse($$"""{"$include":"{{reference}}"}""");
        var resolver = new Documents(new(StringComparer.Ordinal));
        var error = TestErrors.Capture(() => RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://127.1/model.json"),
            Resolver = resolver
        }));

        await Assert.That(error.Code).IsEqualTo("model_resolution_failed");
        await Assert.That(error.Path).IsEqualTo("/$include");
        await Assert.That(resolver.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://127.0.0.1/model.json")]
    [Arguments("//127.0.0.1/model.json")]
    public async Task ExplicitCanonicalAuthorityDoesNotReuseAnAmbiguousAuthoredRoot(string reference)
    {
        var source = RegistryJson.Parse($$"""{"$include":"{{reference}}"}""");
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://127.0.0.1/model.json"] = """{"attributes":{"answer":"integer"}}"""
        });
        var model = RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://127.1/model.json"),
            Resolver = resolver
        });

        await Assert.That(model.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("https://127.0.0.1/model.json", "https://127.0.0.1/model.json")]
    [Arguments("//127.0.0.1/model.json", "https://127.0.0.1/model.json")]
    [Arguments("https://127.1.example/model.json", "https://127.1.example/model.json")]
    public async Task CanonicalIpv4AndOrdinaryRegisteredNameIncludesRemainAvailable(string reference, string target)
    {
        var source = RegistryJson.Parse($$"""{"$include":"{{reference}}"}""");
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            [target] = """{"attributes":{"answer":"integer"}}"""
        });
        var model = RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://root.example/base/root.json"),
            Resolver = resolver
        });

        await Assert.That(model.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("/shared/model.json", "https://example.test/shared/model.json")]
    [Arguments("//cdn.example.test/shared/model.json", "https://cdn.example.test/shared/model.json")]
    public async Task ResolvesRootAndNetworkPathIncludesAgainstAnExternalDocumentWithoutSourceUri(
        string reference, string target)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""{"$include":"https://example.test/models/root.json"}"""), new()
        {
            Resolver = new Documents(new(StringComparer.Ordinal)
            {
                ["https://example.test/models/root.json"] = $$"""{"$include":"{{reference}}"}""",
                [target] = """{"attributes":{"answer":"integer"}}"""
            })
        });

        await Assert.That(model.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
    }

    [Test]
    public async Task UnknownSourceDoesNotReserveAnExternalDocumentUri()
    {
        var source = RegistryJson.Parse("""{"$include":"https://xregistry.invalid/__modelsource"}""");
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://xregistry.invalid/__modelsource"] = """{"$include":"nested.json"}""",
            ["https://xregistry.invalid/nested.json"] = """{"attributes":{"answer":"integer"}}"""
        });
        var model = RegistryModel.Compile(source, new() { Resolver = resolver, MaxIncludeDocuments = 2 });
        var replayed = RegistryModel.CompileCaptured(model.Source, model.ResolvedSource);

        await Assert.That(model.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(replayed.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(2);
        await Assert.That(model.Source.RootElement.GetProperty("$include").GetString())
            .IsEqualTo("https://xregistry.invalid/__modelsource");
    }

    [Test]
    public async Task UnknownSourceRejectsExternalIncludesWhenDocumentBudgetIsZero()
    {
        var source = RegistryJson.Parse("""{"$include":"https://xregistry.invalid/__modelsource"}""");
        var resolver = new Documents(new(StringComparer.Ordinal));

        var error = TestErrors.Capture(() => RegistryModel.Compile(source, new()
        {
            Resolver = resolver,
            MaxIncludeDocuments = 0
        }));

        await Assert.That(error.Code).IsEqualTo("model_expansion_limit");
        await Assert.That(error.Path).IsEqualTo("/$include");
        await Assert.That(resolver.Calls).IsEqualTo(0);
    }

    [Test]
    public async Task KnownSourceUriStillUsesTheCachedDocument()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"original":{"type":"string"},"copy":{
              "$include":"https://xregistry.invalid/__modelsource#/attributes/original"}}}
            """);
        var model = RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://xregistry.invalid/__modelsource"),
            MaxIncludeDocuments = 0
        });

        await Assert.That(model.Attributes["copy"].Type).IsEqualTo(RegistryValueType.String);
    }

    [Test]
    [Arguments("https://first@example.test/model.json", "https://second@example.test/model.json")]
    [Arguments("https://first@example.test/model.json", "https://example.test/model.json")]
    [Arguments("https://@example.test/model.json", "https://example.test/model.json")]
    public async Task IncludesWithDistinctUserInfoUseSeparateDocumentsAndBudgetEntries(string first, string second)
    {
        var source = RegistryJson.Parse(
            $$$"""{"attributes":{"$includes":["{{{first}}}#/attributes","{{{second}}}#/attributes"]}}""");
        var documents = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [first] = """{"attributes":{"first":"string"}}""",
            [second] = """{"attributes":{"second":"integer"}}"""
        };
        var resolver = new Documents(documents);
        var model = RegistryModel.Compile(source, new() { Resolver = resolver, MaxIncludeDocuments = 2 });

        await Assert.That(model.Attributes["first"].Type).IsEqualTo(RegistryValueType.String);
        await Assert.That(model.Attributes["second"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(2);

        var limitedResolver = new Documents(documents);
        var error = TestErrors.Capture(() => RegistryModel.Compile(source,
            new() { Resolver = limitedResolver, MaxIncludeDocuments = 1 }));
        await Assert.That(error.Code).IsEqualTo("model_expansion_limit");
        await Assert.That(error.Path).IsEqualTo("/attributes/$includes/1");
        await Assert.That(limitedResolver.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task IncludesWithDistinctIpv6ZonesUseSeparateDocumentsAndBudgetEntries()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"$includes":["http://[fe80::1%251]/model.json#/attributes",
              "http://[fe80::1%252]/model.json#/attributes"]}}
            """);
        var documents = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fe80::1%251"] = """{"attributes":{"first":"string"}}""",
            ["fe80::1%252"] = """{"attributes":{"second":"integer"}}"""
        };
        var resolver = new ScopedDocuments(documents);
        var model = RegistryModel.Compile(source, new() { Resolver = resolver, MaxIncludeDocuments = 2 });

        await Assert.That(model.Attributes["first"].Type).IsEqualTo(RegistryValueType.String);
        await Assert.That(model.Attributes["second"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(2);

        var limitedResolver = new ScopedDocuments(documents);
        var error = TestErrors.Capture(() => RegistryModel.Compile(source,
            new() { Resolver = limitedResolver, MaxIncludeDocuments = 1 }));
        await Assert.That(error.Code).IsEqualTo("model_expansion_limit");
        await Assert.That(error.Path).IsEqualTo("/attributes/$includes/1");
        await Assert.That(limitedResolver.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task SourceUriWithDifferentUserInfoDoesNotAliasAnExternalInclude()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"original":{"type":"string"},"copy":{
              "$include":"https://second@example.test/model.json#/attributes/original"}}}
            """);
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://second@example.test/model.json"] =
                """{"attributes":{"original":{"type":"integer"}}}"""
        });
        var origin = new Uri("https://first@example.test/model.json");
        var model = RegistryModel.Compile(source, new() { SourceUri = origin, Resolver = resolver });
        var replayed = RegistryModel.CompileCaptured(source, model.ResolvedSource, new() { SourceUri = origin });

        await Assert.That(model.Attributes["copy"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(replayed.Attributes["copy"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task DifferentUserInfoDoesNotCauseAFalseCycleButReturningToTheSourceDoes()
    {
        var source = RegistryJson.Parse("""{"$include":"https://second@example.test/model.json"}""");
        var origin = new Uri("https://first@example.test/model.json");
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://second@example.test/model.json"] = """{"attributes":{"answer":"integer"}}"""
        });
        var model = RegistryModel.Compile(source, new() { SourceUri = origin, Resolver = resolver });

        await Assert.That(model.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(1);

        var cycleResolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://second@example.test/model.json"] = """{"$include":"https://first@example.test/model.json"}"""
        });
        var error = TestErrors.Capture(() => RegistryModel.Compile(source,
            new() { SourceUri = origin, Resolver = cycleResolver }));
        await Assert.That(error.Code).IsEqualTo("model_include_cycle");
        await Assert.That(cycleResolver.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task DifferentIpv6ZonesDoNotCauseAFalseCycleButReturningToTheSourceDoes()
    {
        var source = RegistryJson.Parse("""{"$include":"http://[fe80::1%252]/model.json"}""");
        var origin = new Uri("http://[fe80::1%251]/model.json");
        var resolver = new ScopedDocuments(new(StringComparer.Ordinal)
        {
            ["fe80::1%252"] = """{"attributes":{"answer":"integer"}}"""
        });
        var model = RegistryModel.Compile(source, new() { SourceUri = origin, Resolver = resolver });

        await Assert.That(model.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(1);

        var cycleResolver = new ScopedDocuments(new(StringComparer.Ordinal)
        {
            ["fe80::1%252"] = """{"$include":"http://[fe80::1%251]/model.json"}"""
        });
        var error = TestErrors.Capture(() => RegistryModel.Compile(source,
            new() { SourceUri = origin, Resolver = cycleResolver }));
        await Assert.That(error.Code).IsEqualTo("model_include_cycle");
        await Assert.That(cycleResolver.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task ScopedQueryIncludeOfSourceUsesCachedDocumentAndDetectsCycles()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"original":{"type":"string"},"copy":{
              "$include":"?rev=old#/attributes/original"}}}
            """);
        var options = new RegistryModelCompilationOptions
        {
            SourceUri = new Uri("http://user@[fe80::1%251]/model.json?rev=old"),
            MaxIncludeDocuments = 0
        };
        var model = RegistryModel.Compile(source, options);
        var replayed = RegistryModel.CompileCaptured(source, model.ResolvedSource, options);

        await Assert.That(model.Attributes["copy"].Type).IsEqualTo(RegistryValueType.String);
        await Assert.That(replayed.Attributes["copy"].Type).IsEqualTo(RegistryValueType.String);
        var cycle = TestErrors.Capture(() => RegistryModel.Compile(
            RegistryJson.Parse("""{"$include":"?rev=old"}"""), options));
        await Assert.That(cycle.Code).IsEqualTo("model_include_cycle");
        await Assert.That(cycle.Path).IsEqualTo("/$include");
    }

    [Test]
    public async Task ScopedQueryIncludesRetainAuthorityAndReuseExternalDocument()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"$includes":["?rev=new#/first","?rev=new#/second"]}}
            """);
        var resolver = new ScopedDocuments(new(StringComparer.Ordinal)
        {
            ["fe80::1%251"] = """{"first":{"one":"string"},"second":{"two":"integer"}}"""
        });
        var model = RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("http://user@[fe80::1%251]/model.json?rev=old"),
            Resolver = resolver,
            MaxIncludeDocuments = 1
        });

        await Assert.That(model.Attributes["one"].Type).IsEqualTo(RegistryValueType.String);
        await Assert.That(model.Attributes["two"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(1);
        await Assert.That(resolver.RequestedUris[0].IdnHost).IsEqualTo("fe80::1%251");
        await Assert.That(resolver.RequestedUris[0].UserInfo).IsEqualTo("user");
        await Assert.That(resolver.RequestedUris[0].Query).IsEqualTo("?rev=new");
    }

    [Test]
    public async Task EquivalentUrisWithTheSameUserInfoReuseTheSource()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"original":{"type":"string"},"copy":{
              "$include":"https://first@example.test/model.json#/attributes/original"}}}
            """);
        var model = RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://first@EXAMPLE.test:443/model.json"),
            MaxIncludeDocuments = 0
        });

        await Assert.That(model.Attributes["copy"].Type).IsEqualTo(RegistryValueType.String);
    }

    [Test]
    public async Task EquivalentExternalUrisWithTheSameUserInfoReuseOneDocument()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"$includes":["https://first@example.test/model.json#/first",
              "https://first@EXAMPLE.test:443/model.json#/second"]}}
            """);
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://first@example.test/model.json"] =
                """{"first":{"one":"string"},"second":{"two":"integer"}}"""
        });
        var model = RegistryModel.Compile(source, new() { Resolver = resolver, MaxIncludeDocuments = 1 });

        await Assert.That(model.Attributes["one"].Type).IsEqualTo(RegistryValueType.String);
        await Assert.That(model.Attributes["two"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(resolver.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("/models/root.json#/attributes/original")]
    [Arguments("//example.test/models/root.json#/attributes/original")]
    public async Task RootAndNetworkPathIncludesOfSourceUseTheCachedDocument(string reference)
    {
        var source = RegistryJson.Parse(
            $$$$"""{"attributes":{"original":{"type":"string"},"copy":{"$include":"{{{{reference}}}}"}}}""");
        var model = RegistryModel.Compile(source, new() { SourceUri = new Uri("https://example.test/models/root.json") });

        await Assert.That(model.Attributes["copy"].Type).IsEqualTo(RegistryValueType.String);
    }

    [Test]
    [Arguments("#/parts/0")]
    [Arguments("#/parts/%30")]
    public async Task IncludePointerSelectsAnObjectFromAnArrayInTheReferencedDocument(string fragment)
    {
        var source = RegistryJson.Parse(
            $$$"""{"attributes":{"$include":"parts.json{{{fragment}}}"}}""");
        var resolver = new Documents(new(StringComparer.Ordinal)
        {
            ["https://example.test/models/parts.json"] = """{"parts":[{"included":"integer"},{"ignored":"string"}]}"""
        });
        var model = RegistryModel.Compile(source, new()
        {
            SourceUri = new Uri("https://example.test/models/root.json"),
            Resolver = resolver
        });

        await Assert.That(model.Attributes["included"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(model.Attributes.ContainsKey("ignored")).IsFalse();
        await Assert.That(resolver.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task ResolvesInDocumentIncludesWithoutAResolver()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"as":{"singular":"a","resources":{"docs":{"singular":"doc"}}},
              "bs":{"singular":"b","resources":{"docs":{"$include":"#/groups/as/resources/docs"}}}}}
            """));
        await Assert.That(model.Groups["bs"].Resources["docs"].Singular).IsEqualTo("doc");
        await Assert.That(model.Groups["bs"].Resources["docs"].HasDocument).IsTrue();
    }

    [Test]
    [Arguments("""{"$include":"https://example.test/model.json"}""", "model_resolution_required", "/$include")]
    [Arguments("""{"$include":"https://xregistry.invalid/__modelsource"}""", "model_resolution_required", "/$include")]
    [Arguments("""{"$include":"other.json"}""", "model_base_uri_required", "/$include")]
    [Arguments("""{"$include":"#"}""", "model_include_cycle", "/$include")]
    [Arguments("""{"$include":"#groups"}""", "invalid_json_pointer", "/$include")]
    [Arguments("""{"$include":"#/%ff"}""", "invalid_json_pointer", "/$include")]
    [Arguments("""{"$include":"#/a~2b"}""", "invalid_json_pointer", "/$include")]
    [Arguments("""{"$include":"#/missing"}""", "model_reference_not_found", "/$include")]
    [Arguments("""{"$include":"#/description","description":"text"}""", "model_error", "/$include")]
    [Arguments("""{"$include":1}""", "model_error", "/$include")]
    [Arguments("""{"$includes":"x"}""", "model_error", "/$includes")]
    [Arguments("""{"$include":"x","$includes":[]}""", "model_error", "")]
    public async Task RejectsUnresolvedOrInvalidIncludeConstructs(string source, string code, string path)
    {
        var diagnostic = TestErrors.Capture(() => RegistryModel.Compile(RegistryJson.Parse(source)));
        await Assert.That(diagnostic.Code).IsEqualTo(code);
        await Assert.That(diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task RejectsIncludeCyclesAndBudgets()
    {
        var options = new RegistryModelCompilationOptions
        {
            SourceUri = new Uri("https://example.test/root.json"),
            Resolver = new Documents(new(StringComparer.Ordinal)
            {
                ["https://example.test/first.json"] = """{"$include":"second.json"}""",
                ["https://example.test/second.json"] = """{"attributes":{"answer":"integer"}}"""
            }),
            MaxIncludeDocuments = 2,
            MaxIncludeDepth = 2
        };
        var source = RegistryJson.Parse("""{"$include":"first.json"}""");
        await Assert.That(RegistryModel.Compile(source, options).Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(TestErrors.Capture(() => RegistryModel.Compile(source, options with { MaxIncludeDocuments = 1 })).Code)
            .IsEqualTo("model_expansion_limit");
        await Assert.That(TestErrors.Capture(() => RegistryModel.Compile(source, options with { MaxIncludeDepth = 1 })).Code)
            .IsEqualTo("model_expansion_limit");
        await Assert.That(RegistryModel.Compile(RegistryJson.Parse("{}"), new() { MaxExpandedNodes = 1 }).Groups.Count).IsEqualTo(0);
        await Assert.That(TestErrors.Capture(() => RegistryModel.Compile(RegistryJson.Parse("""{"groups":{}}"""),
            new() { MaxExpandedNodes = 1 })).Code).IsEqualTo("model_expansion_limit");
        var cycle = options with
        {
            Resolver = new Documents(new(StringComparer.Ordinal)
            {
                ["https://example.test/first.json"] = """{"$include":"second.json"}""",
                ["https://example.test/second.json"] = """{"$include":"first.json"}"""
            })
        };
        await Assert.That(TestErrors.Capture(() => RegistryModel.Compile(source, cycle)).Code).IsEqualTo("model_include_cycle");
    }

    [Test]
    public async Task ImportsTransitiveResourcesWithoutChangingSource()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{
              "first":{"singular":"one","resources":{"docs":{"singular":"doc","hasdocument":false}}},
              "second":{"singular":"two","ximportresources":["/first/docs"]},
              "third":{"singular":"three","ximportresources":["/second/docs"]},
              "local":{"singular":"localgroup","resources":{"notes":{"singular":"note"}},"ximportresources":[]}
            }}
            """));
        await Assert.That(model.Groups["third"].Resources["docs"].HasDocument).IsFalse();
        await Assert.That(model.Groups["third"].Attributes["docscount"].Type).IsEqualTo(RegistryValueType.UInteger);
        await Assert.That(model.Source.RootElement.GetProperty("groups").GetProperty("third")
            .GetProperty("ximportresources")[0].GetString()).IsEqualTo("/second/docs");
        var groups = model.EffectiveModel.RootElement.GetProperty("groups");
        var imported = groups.GetProperty("third");
        await Assert.That(imported.TryGetProperty("ximportresources", out _)).IsFalse();
        await Assert.That(imported.GetProperty("resources").GetProperty("docs").GetProperty("singular").GetString())
            .IsEqualTo("doc");
        await Assert.That(model.Groups["local"].Resources.Keys.Single()).IsEqualTo("notes");
        await Assert.That(groups.GetProperty("local").TryGetProperty("ximportresources", out _)).IsFalse();
    }

    [Test]
    public async Task CrossGroupImportsOfLocallyDefinedTypesAreNotACircularDefinition()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{
              "as":{"singular":"a","resources":{"xs":{"singular":"item"}},"ximportresources":["/bs/ys"]},
              "bs":{"singular":"b","resources":{"ys":{"singular":"other"}},"ximportresources":["/as/xs"]}
            }}
            """));

        await Assert.That(model.Groups["as"].Resources.Count).IsEqualTo(2);
        await Assert.That(ReferenceEquals(model.Groups["as"].Resources["ys"], model.Groups["bs"].Resources["ys"])).IsTrue();
        await Assert.That(ReferenceEquals(model.Groups["as"].Resources["xs"], model.Groups["bs"].Resources["xs"])).IsTrue();
    }

    [Test]
    [Arguments("""{"as":{"singular":"a","ximportresources":["/as/xs"]}}""", "model_error")]
    [Arguments("""{"as":{"singular":"a","ximportresources":["/missing/xs"]}}""", "model_reference_not_found")]
    [Arguments("""{"as":{"singular":"a","ximportresources":["/bs/xs"]},"bs":{"singular":"b","ximportresources":["/as/xs"]}}""", "model_import_cycle")]
    [Arguments("""{"as":{"singular":"a","ximportresources":["/bs/xs","/bs/xs"]},"bs":{"singular":"b","resources":{"xs":{"singular":"item"}}}}""", "model_error")]
    [Arguments("""{"as":{"singular":"a","resources":{"xs":{"singular":"item"}},"ximportresources":["/bs/xs"]},"bs":{"singular":"b","resources":{"xs":{"singular":"item"}}}}""", "model_error")]
    [Arguments("""{"as":{"singular":"a","resources":{"xs":{"singular":"same"}},"ximportresources":["/bs/ys"]},"bs":{"singular":"b","resources":{"ys":{"singular":"same"}}}}""", "model_error")]
    [Arguments("""{"as":{"singular":"a","ximportresources":[1]}}""", "model_error")]
    [Arguments("""{"as":{"singular":"a","ximportresources":["/bs/xs/versions"]},"bs":{"singular":"b","resources":{"xs":{"singular":"item"}}}}""", "model_error")]
    [Arguments("""{"as":{"singular":"a","ximportresources":"/bs/xs"}}""", "model_error")]
    public async Task InvalidImportGraphsHaveExplicitFailures(string groups, string code)
    {
        var source = RegistryJson.Parse("{\"groups\":" + groups + "}");
        await Assert.That(TestErrors.Capture(() => RegistryModel.Compile(source)).Code).IsEqualTo(code);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CachedResourceImportsDoNotShortenTheDepthOfLaterChains(bool shallowFirst)
    {
        const string longest = """ "as":{"singular":"a","ximportresources":["/bs/xs"]} """;
        const string shorter = """ "bs":{"singular":"b","ximportresources":["/cs/xs"]} """;
        var source = RegistryJson.Parse("{\"groups\":{" +
            (shallowFirst ? shorter + "," + longest : longest + "," + shorter) +
            ""","cs":{"singular":"c","ximportresources":["/ds/xs"]},"ds":{"singular":"d","resources":{"xs":{"singular":"item"}}}}}""");

        var failure = TestErrors.Capture(() => RegistryModel.Compile(source, new() { MaxResourceImportDepth = 2 }));
        await Assert.That(failure.Code).IsEqualTo("model_expansion_limit");
        var model = RegistryModel.Compile(source, new() { MaxResourceImportDepth = 3 });
        await Assert.That(ReferenceEquals(model.Groups["as"].Resources["xs"], model.Groups["ds"].Resources["xs"])).IsTrue();
    }

    [Test]
    public async Task ResourceImportDepthIsIndependentlyBounded()
    {
        var source = RegistryJson.Parse("""
            {"groups":{
              "as":{"singular":"a","ximportresources":["/bs/xs"]},
              "bs":{"singular":"b","ximportresources":["/cs/xs"]},
              "cs":{"singular":"c","resources":{"xs":{"singular":"item"}}}
            }}
            """);
        await Assert.That(RegistryModel.Compile(source, new() { MaxResourceImportDepth = 2 })
            .Groups["as"].Resources["xs"].Singular).IsEqualTo("item");
        await Assert.That(TestErrors.Capture(() => RegistryModel.Compile(source,
            new() { MaxResourceImportDepth = 1 })).Code).IsEqualTo("model_expansion_limit");
    }

    internal sealed class Documents(Dictionary<string, string> documents) : IRegistryModelResolver
    {
        internal int Calls { get; private set; }

        public RegistryJson Resolve(Uri documentUri)
        {
            Calls++;
            return RegistryJson.Parse(documents[documentUri.AbsoluteUri]);
        }
    }

    private sealed class ScopedDocuments(Dictionary<string, string> documents) : IRegistryModelResolver
    {
        internal int Calls { get; private set; }
        internal List<Uri> RequestedUris { get; } = [];

        public RegistryJson Resolve(Uri documentUri)
        {
            Calls++;
            RequestedUris.Add(documentUri);
            return RegistryJson.Parse(documents[documentUri.IdnHost]);
        }
    }
}
