// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Validation;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class BuiltInValidationAdapterTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EnabledAvroIdlRequiresAProtocolEvenForAdvisoryValidation(bool strict)
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "validated",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"apis":{"singular":"api",
                  "validateformat":true,"strictvalidation":STRICT}}}}}
                """.Replace("STRICT", strict ? "true" : "false", StringComparison.Ordinal))),
            ResourceValidator = new BuiltInRegistryResourceValidator(null, null, null, enableAvroIdl: true)
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        const string path = "/sets/g/apis/a$details";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, """
            {"format":"AvroIDL/1.12.0","contenttype":"text/plain","api":"record Standalone { string value; }"}
            """), "format_violation");
        await ExpectCode(() => Send(engine, RegistryAction.Read, path), "not_found");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var accepted = await Send(engine, RegistryAction.Replace, path, """
            {"format":"AvroIDL/1.12.0","contenttype":"text/plain","api":"protocol Service { string Get(); }"}
            """);
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task CompatibilityPatternUsesOnlyAsteriskAsAWildcard()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
              "validateformat":true,"validatecompatibility":true}}}}}
            """));
        var group = model.Groups["sets"];
        var version = new RegistryVersionCandidate("v1",
            RegistryJson.Parse("""{"format":"Avro/1.11.0","ancestorid":"v1"}"""),
            new RegistryDocument(Encoding.UTF8.GetBytes("\"int\"")), null);
        var context = new RegistryResourceValidationContext(group.Resources["schemas"], group,
            RegistryJson.Parse("{}"), RegistryJson.Parse("""{"compatibility":"backward"}"""),
            [version], new RegistryLimits())
        {
            EnabledFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Avro/1.11.0" },
            EnabledCompatibilities = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Avro?1.11.0"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "backward" }
            }
        };
        var validator = new BuiltInRegistryResourceValidator();
        var disabled = (await validator.ValidateAsync(context))["v1"];
        await Assert.That(disabled.Format).IsEqualTo(RegistryValidationStatus.Valid);
        await Assert.That(disabled.Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(disabled.CompatibilityReason!).Contains("compatibility.disabled");

        var enabled = (await validator.ValidateAsync(context with
        {
            EnabledCompatibilities = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Avro/*"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "backward" }
            }
        }))["v1"];
        await Assert.That(enabled.Compatibility).IsEqualTo(RegistryValidationStatus.Valid);
    }

    [Test]
    public async Task WordBoundaryAndControlPatternsPublishAndQuantifiedAssertionsRejectAtomically()
    {
        const string schema = """{"type":"string","pattern":"\\b\\cA\u002B\\B"}""";
        var engine = ValidatingEngine(strict: true, validateCompatibility: false);
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"JsonSchema/draft-07","schema":{{{schema}}}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(schema);
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"JsonSchema/draft-07","schema":{"pattern":"\\b+"}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    public async Task EscapedCharacterClassPatternsPublishExactlyAndReversedRangesRejectAtomically()
    {
        const string schema = """{"type":"string","pattern":"[\\x41-\\u005a]"}""";
        var engine = ValidatingEngine(strict: true, validateCompatibility: false);
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"JsonSchema/draft-07","schema":{{{schema}}}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(schema);
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"JsonSchema/draft-07","schema":{"pattern":"[\\x5a-\\u0041]"}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    public async Task DraftSevenNamedAndNestedIdsPublishWithExactBytesAndAmbiguityRejectsAtomically()
    {
        const string schema = """{"$id":"https://schemas.test/root","allOf":[{"$ref":"nested/#node"}],"definitions":{"Nested":{"$id":"nested/","definitions":{"Value":{"$id":"#node","type":"string"}}}}}""";
        var engine = ValidatingEngine(strict: true, validateCompatibility: false,
            validationOptions: new() { MaxReferences = 0 });
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"JsonSchema/draft-07","schema":{{{schema}}}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(schema);
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"JsonSchema/draft-07","schema":{
              "definitions":{"A":{"$id":"#node"},"B":{"$id":"#node"}}}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EmbeddedSchemaResourcesPublishWithExactBytesAndDuplicateIdsRejectAtomically(string format)
    {
        const string schema = """{"$id":"https://schemas.test/root","$ref":"child#node","$defs":{"Child":{"$id":"child#","$anchor":"node","type":"string"}}}""";
        var calls = 0;
        var engine = ValidatingEngine(strict: true, validateCompatibility: false, validationOptions: new()
        {
            MaxReferences = 0,
            ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
        });
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"{{{format}}}","schema":{{{schema}}}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(schema);
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        const string invalid = """{"$id":"https://schemas.test/root","$defs":{"A":{"$id":"child"},"B":{"$id":"child#"}}}""";
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v2","format":"{{{format}}}","schema":{{{invalid}}}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task CanonicalRootIdAliasesPublishWithoutAcquisitionAndInvalidIdsRejectAtomically(string format)
    {
        const string schema = """{"$id":"https://schemas.test/canonical#","$ref":"https://schemas.test/canonical","type":"string"}""";
        var calls = 0;
        var engine = ValidatingEngine(strict: true, validateCompatibility: false, validationOptions: new()
        {
            MaxReferences = 0,
            ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
        });
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"{{{format}}}","schema":{{{schema}}}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(schema);
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v2","format":"{{{format}}}","schema":{"$id":"https://schemas.test/invalid#node"}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task OrdinaryVocabularyDeclarationsPublishWithoutCustomMetaSchemaActivation(string format)
    {
        const string schema = """{"$vocabulary":{"https://unknown.test/vocabulary":true},"type":"string"}""";
        var engine = ValidatingEngine(strict: true, validateCompatibility: false);
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"{{{format}}}","schema":{{{schema}}}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(schema);
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", $$$$$$"""
            {"versionid":"v2","format":"{{{{{{format}}}}}}","schema":{"properties":{"value":{"$vocabulary":{}}}}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments("JsonSchema/draft/2019-09", "a:z", "_node")]
    [Arguments("JsonSchema/draft/2020-12", "_node", "a:z")]
    public async Task DialectSpecificAnchorsPublishAndInvalidRevisionsLeaveStateUnchanged(
        string format, string valid, string invalid)
    {
        var engine = ValidatingEngine(strict: true, validateCompatibility: false);
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"{{{format}}}","schema":{"$anchor":"{{{valid}}}","$ref":"#{{{valid}}}"}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo($$"""{"$anchor":"{{valid}}","$ref":"#{{valid}}"}""");
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v2","format":"{{{format}}}","schema":{"$anchor":"{{{invalid}}}"}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments("JsonSchema/draft-07", """{"$defs":{"ignored":{"type":"invalid","$ref":"never"}},"deprecated":null}""", """{"definitions":null}""")]
    [Arguments("JsonSchema/draft/2019-09", """{"prefixItems":[{"$ref":"never"}],"$dynamicRef":null}""", """{"items":null}""")]
    [Arguments("JsonSchema/draft/2020-12", """{"additionalItems":{"type":"invalid","$ref":"never"}}""", """{"prefixItems":null}""")]
    public async Task UnknownDialectKeywordsPublishWithAuthoredBytesWhileKnownKeywordFailuresRemainAtomic(
        string format, string schema, string invalid)
    {
        var calls = 0;
        var engine = ValidatingEngine(strict: true, validateCompatibility: false, validationOptions: new()
        {
            ResolveReference = (_, _) => { calls++; throw new UnauthorizedAccessException(); }
        });
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"{{{format}}}","schema":{{{schema}}}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(schema);
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v2","format":"{{{format}}}","schema":{{{invalid}}}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task DraftSevenIgnoredReferenceSiblingsPublishWithoutChangingAuthoredDocumentBytes()
    {
        const string schema = """{"$ref":"https://schemas.test/target","type":"invalid","$id":42,"properties":{"ignored":{"$ref":"https://never.test/"}}}""";
        var calls = new List<string>();
        var engine = ValidatingEngine(strict: true, validateCompatibility: false, validationOptions: new()
        {
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(reference == "https://schemas.test/target"
                    ? """{"type":"string"}"""u8.ToArray() : null);
            }
        });
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$$"""
            {"versionid":"v1","format":"JsonSchema/draft-07","schema":{{{schema}}}}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(calls.SequenceEqual(["https://schemas.test/target"])).IsTrue();
        using var bytes = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(schema);
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"JsonSchema/draft-07","schema":{"$ref":42,"type":"string"}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That(calls.SequenceEqual(["https://schemas.test/target", "https://schemas.test/target"])).IsTrue();
    }

    private const string ValidatedModel = """
        {"groups":{"sets":{"singular":"set","resources":{"schemas":{
          "singular":"schema","validateformat":true,"validatecompatibility":true,"strictvalidation":false
        }}}}}
        """;

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, true)]
    public async Task DisabledCompatibilityAvoidsDependencyRechecksWhileFormatValidationRemainsEnabled(
        bool validateCompatibility, bool strict, bool omitted)
    {
        const string reference = "https://schemas.example/item";
        var calls = 0;
        var model = omitted
            ? ValidatedModel.Replace("\"validatecompatibility\":true,", "", StringComparison.Ordinal)
            : ValidatedModel.Replace("\"validatecompatibility\":true", "\"validatecompatibility\":" +
                (validateCompatibility ? "true" : "false"), StringComparison.Ordinal);
        var compiled = RegistryModel.Compile(RegistryJson.Parse(model));
        await Assert.That(compiled.Groups["sets"].Resources["schemas"].ValidateFormat).IsTrue();
        await Assert.That(compiled.Groups["sets"].Resources["schemas"].ValidateCompatibility).IsEqualTo(validateCompatibility);
        var engine = ValidatingEngine(strict: strict, validateCompatibility: omitted ? null : validateCompatibility, validationOptions: new()
        {
            ResolveReference = (uri, _) =>
            {
                if (uri != reference) { throw new InvalidOperationException("An unexpected dependency was requested."); }
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""{"type":"string"}"""));
            }
        });
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"JsonSchema/draft-07","schema":{"$ref":"https://schemas.example/item"},
             "meta":{"compatibility":"full"}}
            """);
        await Assert.That(calls).IsEqualTo(validateCompatibility ? 2 : 1);
        if (strict && validateCompatibility)
        {
            var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
            var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
            await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
                {"versionid":"v2","format":"JsonSchema/draft-07","schema":{"$ref":"https://schemas.example/item"}}
                """), "compatibility_unknown");
            await Assert.That(calls).IsEqualTo(6);
            await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
            return;
        }

        await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"JsonSchema/draft-07","schema":{"$ref":"https://schemas.example/item"}}
            """);
        await Assert.That(calls).IsEqualTo(validateCompatibility ? 6 : 3);
        await Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/versions/v1$details", """
            {"schema":{"$ref":"https://schemas.example/item"}}
            """);
        await Assert.That(calls).IsEqualTo(validateCompatibility ? 10 : 5);
        foreach (var version in new[] { "v1", "v2" })
        {
            var result = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + version + "$details");
            await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(result.Metadata.RootElement.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
            await Assert.That(result.Metadata.RootElement.TryGetProperty("compatibilityvalidated", out var flag))
                .IsEqualTo(validateCompatibility);
            var uncheckedComparison = validateCompatibility && version == "v2";
            if (validateCompatibility) { await Assert.That(flag.GetBoolean()).IsEqualTo(!uncheckedComparison); }
            await Assert.That(result.Metadata.RootElement.TryGetProperty("compatibilityvalidatedreason", out var reason))
                .IsEqualTo(uncheckedComparison);
            if (uncheckedComparison) { await Assert.That(reason.GetString()!).Contains("compatibility.dependencies"); }
            var stored = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + version);
            using var bytes = stored.Document!.OpenRead();
            using var reader = new StreamReader(bytes, Encoding.UTF8);
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("""{"$ref":"https://schemas.example/item"}""");
        }
        var meta = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/meta");
        await Assert.That(meta.Metadata!.RootElement.GetProperty("compatibility").GetString()).IsEqualTo("full");
        await Assert.That(calls).IsEqualTo(validateCompatibility ? 10 : 5);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AbsentCompatibilityModeSkipsRechecksAndRemovingItClearsPriorResults(bool strict)
    {
        var calls = 0;
        var engine = ValidatingEngine(strict: strict, validationOptions: new()
        {
            ResolveReference = (reference, _) =>
            {
                if (reference != "https://schemas.example/item") { throw new InvalidOperationException("An unexpected dependency was requested."); }
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes("""{"type":"string"}"""));
            }
        });
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"JsonSchema/draft-07","schema":{"$ref":"https://schemas.example/item"}}
            """);
        await Assert.That(calls).IsEqualTo(1);
        await AssertVersionsAsync(false, "v1");
        await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"JsonSchema/draft-07","schema":{"$ref":"https://schemas.example/item"}}
            """);
        await Assert.That(calls).IsEqualTo(3);
        await AssertVersionsAsync(false, "v1", "v2");
        if (strict)
        {
            var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
            await ExpectCode(() => Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta",
                """{"compatibility":"full"}"""), "compatibility_unknown");
            await Assert.That(calls).IsEqualTo(7);
            await AssertVersionsAsync(false, "v1", "v2");
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
            return;
        }

        await Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta", """{"compatibility":"full"}""");
        await Assert.That(calls).IsEqualTo(7);
        await AssertVersionsAsync(true, "v1", "v2");
        await Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta", """{"compatibility":null}""");
        await Assert.That(calls).IsEqualTo(9);
        await AssertVersionsAsync(false, "v1", "v2");
        await Assert.That(calls).IsEqualTo(9);

        async Task AssertVersionsAsync(bool compatibilityRequested, params string[] versions)
        {
            var meta = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/meta");
            await Assert.That(meta.Metadata!.RootElement.TryGetProperty("compatibility", out var mode))
                .IsEqualTo(compatibilityRequested);
            if (compatibilityRequested) { await Assert.That(mode.GetString()).IsEqualTo("full"); }
            foreach (var version in versions)
            {
                var result = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + version + "$details");
                await Assert.That(result.Metadata!.RootElement.GetProperty("format").GetString()).IsEqualTo("JsonSchema/draft-07");
                await Assert.That(result.Metadata.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
                await Assert.That(result.Metadata.RootElement.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
                await Assert.That(result.Metadata.RootElement.TryGetProperty("compatibilityvalidated", out var flag))
                    .IsEqualTo(compatibilityRequested);
                var uncheckedComparison = compatibilityRequested && version == "v2";
                if (compatibilityRequested) { await Assert.That(flag.GetBoolean()).IsEqualTo(!uncheckedComparison); }
                await Assert.That(result.Metadata.RootElement.TryGetProperty("compatibilityvalidatedreason", out var reason))
                    .IsEqualTo(uncheckedComparison);
                if (uncheckedComparison) { await Assert.That(reason.GetString()!).Contains("compatibility.dependencies"); }
                var stored = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + version);
                using var bytes = stored.Document!.OpenRead();
                using var reader = new StreamReader(bytes, Encoding.UTF8);
                await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("""{"$ref":"https://schemas.example/item"}""");
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisabledCompatibilityAdmitsModelModesWithoutAnEnabledChecker(bool strict)
    {
        var engine = ValidatingEngine(strict: strict, validateCompatibility: false, allowCapabilityUpdates: true);
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"compatibilities":{}}""");
        var capabilities = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(capabilities.GetProperty("compatibilities").EnumerateObject().Count()).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"backward"}}
            """);
        await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"Avro/1.11.0","schema":"long"}
            """);
        await Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta", """{"compatibility":"forward"}""");
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/meta")).Metadata!.RootElement.GetRawText();
        await Assert.That(RegistryJson.Parse(before).RootElement.GetProperty("compatibility").GetString()).IsEqualTo("forward");
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta",
            """{"compatibility":"not-a-model-mode"}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        foreach (var id in new[] { "v1", "v2" })
        {
            var version = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + id + "$details"))
                .Metadata!.RootElement;
            await Assert.That(version.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(version.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
            await Assert.That(version.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
            var document = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + id);
            using var stream = document.Document!.OpenRead();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(id == "v1" ? "\"int\"" : "\"long\"");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompatibilityViolationRollsBackEveryVersionRegardlessOfStrictValidation(bool strict)
    {
        var engine = ValidatingEngine(strict: strict);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"backward"}}
            """);
        await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"Avro/1.11.0","schema":"long"}
            """);
        var paths = new[] { "/sets/g/schemas/s/meta", "/sets/g/schemas/s/versions/v1$details", "/sets/g/schemas/s/versions/v2$details" };
        var before = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            before[path] = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        }
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta",
            """{"compatibility":"forward"}"""), "compatibility_violation");
        foreach (var path in paths)
        {
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before[path]);
        }
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnsupportedCompatibilityModeIsUnknownRatherThanAnEstablishedViolation(bool strict)
    {
        var engine = ValidatingEngine(strict: strict, allowCapabilityUpdates: true);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"full"}}
            """);
        await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"Avro/1.11.0","schema":"int"}
            """);
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"compatibilities":{"Avro/1.11.0":["full"]}}""");
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/meta")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        if (strict)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta",
                """{"compatibility":"backward"}"""), "compatibility_unknown");
        }
        else
        {
            await Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta", """{"compatibility":"backward"}""");
        }
        var meta = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/meta");
        await Assert.That(meta.Metadata!.RootElement.GetProperty("compatibility").GetString())
            .IsEqualTo(strict ? "full" : "backward");
        if (strict)
        {
            await Assert.That(meta.Metadata.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        foreach (var id in new[] { "v1", "v2" })
        {
            var details = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + id + "$details");
            await Assert.That(details.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(details.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsEqualTo(strict);
            await Assert.That(details.Metadata.RootElement.TryGetProperty("compatibilityvalidatedreason", out var reason)).IsEqualTo(!strict);
            if (!strict) { await Assert.That(reason.GetString()).IsNotNullOrEmpty(); }
            var stored = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + id);
            using var bytes = stored.Document!.OpenRead();
            using var reader = new StreamReader(bytes, Encoding.UTF8);
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("\"int\"");
        }
    }

    [Test]
    [Arguments("valid", false)]
    [Arguments("valid", true)]
    [Arguments("unsupported", false)]
    [Arguments("unsupported", true)]
    [Arguments("absent", false)]
    [Arguments("absent", true)]
    public async Task ClientValidationOverridesCannotChangeAuthoritativeResults(string state, bool exactVersion)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = ValidatingEngine(persistence: store);
        var format = state switch
        {
            "valid" => ",\"format\":\"Avro/1.11.0\"",
            "unsupported" => ",\"format\":\"unknown/v1\"",
            _ => ""
        };
        var path = "/sets/g/schemas/s" + (exactVersion ? "/versions/v1" : "") + "$details";
        await Send(engine, RegistryAction.Replace, path,
            "{\"versionid\":\"v1\",\"schema\":\"int\"" + (exactVersion ? "" : ",\"meta\":{\"compatibility\":\"full\"}") + format + """
            ,"formatvalidated":{"forged":true},"compatibilityvalidated":"forged",
            "formatvalidatedreason":false,"compatibilityvalidatedreason":[]}
            """);
        if (exactVersion)
        {
            var created = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
            await Assert.That(created.TryGetProperty("formatvalidated", out var formatFlag)).IsEqualTo(state != "absent");
            await Assert.That(created.TryGetProperty("formatvalidatedreason", out var formatReason)).IsEqualTo(state == "unsupported");
            if (state != "absent") { await Assert.That(formatFlag.GetBoolean()).IsEqualTo(state == "valid"); }
            if (state == "unsupported") { await Assert.That(formatReason.GetString()).IsNotNullOrEmpty(); }
            await Assert.That(created.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
            await Assert.That(created.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
            await Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta", """{"compatibility":"full"}""");
        }
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1$details")).Metadata!.RootElement;
        foreach (var aspect in new[] { "format", "compatibility" })
        {
            await Assert.That(before.TryGetProperty(aspect + "validated", out var flag)).IsEqualTo(state != "absent");
            await Assert.That(before.TryGetProperty(aspect + "validatedreason", out var reason)).IsEqualTo(state == "unsupported");
            if (state != "absent") { await Assert.That(flag.GetBoolean()).IsEqualTo(state == "valid"); }
            if (state == "unsupported") { await Assert.That(reason.GetString()).IsNotNullOrEmpty(); }
        }
        var fields = new[] { "formatvalidated", "compatibilityvalidated", "formatvalidatedreason", "compatibilityvalidatedreason" };
        foreach (var field in fields)
        {
            foreach (var forged in new[] { "null", """{"forged":true}""", field.EndsWith("reason", StringComparison.Ordinal) ? "\"forged\"" : state == "valid" ? "false" : "true" })
            {
                await Send(engine, RegistryAction.Patch, path, "{\"" + field + "\":" + forged + "}");
                var result = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1$details")).Metadata!.RootElement;
                foreach (var output in fields)
                {
                    var present = before.TryGetProperty(output, out var original);
                    await Assert.That(result.TryGetProperty(output, out var current)).IsEqualTo(present);
                    if (present) { await Assert.That(current.GetRawText()).IsEqualTo(original.GetRawText()); }
                }
            }
        }
        var restarted = ValidatingEngine(persistence: store);
        var persisted = (await Send(restarted, RegistryAction.Read, "/sets/g/schemas/s/versions/v1$details")).Metadata!.RootElement;
        foreach (var field in fields)
        {
            var present = before.TryGetProperty(field, out var original);
            await Assert.That(persisted.TryGetProperty(field, out var current)).IsEqualTo(present);
            if (present) { await Assert.That(current.GetRawText()).IsEqualTo(original.GetRawText()); }
        }
        var stored = await Send(restarted, RegistryAction.Read, "/sets/g/schemas/s/versions/v1");
        using var bytes = stored.Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("\"int\"");
    }

    [Test]
    [Arguments("Protobuf/2", 2)]
    [Arguments("Protobuf/3", 3)]
    [Arguments("gRPC/proto3", 3)]
    public async Task MapEntryCollisionsRejectPublicationAtomically(string format, int syntax)
    {
        var engine = ValidatingEngine();
        var source = "syntax='proto" + syntax + "'; message Row{map<string,int32> foo=1;message FooEntry{}} " +
            "service S{rpc Get(Row)returns(Row);}";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            "{\"format\":\"" + format + "\",\"contenttype\":\"text/plain\",\"schemabase64\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes(source)) + "\"}"),
            "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("Protobuf/3")]
    [Arguments("gRPC/proto3")]
    public async Task DerivedJsonNameCollisionsRejectPublicationAtomically(string format)
    {
        var engine = ValidatingEngine();
        var source = "syntax='proto3'; message Row{string foo_bar=1;string fooBar=2;} " +
            "service S{rpc Get(Row)returns(Row);}";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            "{\"format\":\"" + format + "\",\"contenttype\":\"text/plain\",\"schemabase64\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes(source)) + "\"}"),
            "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvalidSyntaxRejectsPublicationInsteadOfBecomingAValidationFlag(bool strict)
    {
        var engine = ValidatingEngine(strict: strict);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"format":"JsonSchema/draft-07","schema":{"type":"not-a-type"}}
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var accepted = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"format":"JsonSchema/draft-07","schema":{"type":"string"}}
            """);
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(accepted.Metadata.RootElement.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/sets/g/schemas/s$details", """
            {"schema":{"type":7}}
            """), "format_violation");
        var unchanged = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details", null,
            new KeyValuePair<string, string?>("inline", "schema"));
        await Assert.That(unchanged.Metadata!.RootElement.GetProperty("schema").GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(unchanged.Metadata.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That(unchanged.Metadata.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(unchanged.Metadata.RootElement.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);

        const string versions = "/sets/g/schemas/s/versions";
        var before = (await Send(engine, RegistryAction.Read, versions)).Metadata!.RootElement.GetRawText();
        await ExpectCode(() => Send(engine, RegistryAction.Post, versions, """
            {
              "valid":{"format":"JsonSchema/draft-07","schema":{"type":"number"}},
              "invalid":{"format":"JsonSchema/draft-07","schema":{"type":7}}
            }
            """), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, versions)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("backward", "\"int\"", "\"long\"")]
    [Arguments("backward_transitive", "\"int\"", "\"long\"")]
    [Arguments("forward", "\"long\"", "\"int\"")]
    [Arguments("forward_transitive", "\"long\"", "\"int\"")]
    [Arguments("full", "\"string\"", "\"bytes\"")]
    [Arguments("full_transitive", "\"string\"", "\"bytes\"")]
    public async Task AvroCompatibilityUsesTheDeclaredDirectionAndAncestry(string mode, string ancestor, string candidate)
    {
        var engine = ValidatingEngine(strict: true);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            "{\"versionid\":\"v1\",\"format\":\"Avro/1.11.0\",\"schema\":" + ancestor +
            ",\"meta\":{\"compatibility\":\"" + mode + "\"}}");
        var accepted = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
            "{\"versionid\":\"v2\",\"format\":\"Avro/1.11.0\",\"schema\":" + candidate + "}");
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(accepted.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        await Assert.That(accepted.Metadata.RootElement.GetProperty("ancestorid").GetString()).IsEqualTo("v1");
        await Assert.That(accepted.Metadata.RootElement.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IncompatibleAvroRejectsWithoutAddingVersionsEvenWhenStrictValidationIsFalse(bool strict)
    {
        var engine = ValidatingEngine(strict: strict);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"forward"}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"Avro/1.11.0","schema":"long"}
            """), "compatibility_violation");
        var resource = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement;
        await Assert.That(resource.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(resource.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(resource.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        await Assert.That(resource.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        var stored = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1");
        using var bytes = stored.Document!.OpenRead();
        using var reader = new StreamReader(bytes, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("\"int\"");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, "candidate")]
    [Arguments(true, "candidate")]
    [Arguments(false, "ancestor")]
    [Arguments(true, "ancestor")]
    [Arguments(false, "policy")]
    [Arguments(true, "policy")]
    [Arguments(false, "ancestry")]
    [Arguments(true, "ancestry")]
    public async Task IncompatibleAvroMutationsPreserveAllVersionsAndPolicy(bool strict, string mutation)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = ValidatingEngine(strict: strict, persistence: persistence);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"backward"}}
            """);
        await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"Avro/1.11.0","schema":"long"}
            """);
        var independentRoot = mutation is "ancestry" or "policy";
        if (independentRoot)
        {
            await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
                {"versionid":"v3","ancestorid":"v3","format":"Avro/1.11.0","schema":"string"}
                """);
        }
        var versions = independentRoot ? new[] { "v1", "v2", "v3" } : new[] { "v1", "v2" };
        var originalMeta = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/meta")).Metadata!.RootElement.GetRawText();
        var snapshots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var version in versions)
        {
            var details = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + version + "$details");
            await Assert.That(details.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(details.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
            await Assert.That(details.Metadata.RootElement.GetProperty("ancestorid").GetString())
                .IsEqualTo(version == "v2" ? "v1" : version);
            snapshots.Add(version, details.Metadata.RootElement.GetRawText());
        }
        var path = mutation == "policy" ? "/sets/g/schemas/s/meta" :
            "/sets/g/schemas/s/versions/" + (mutation == "ancestor" ? "v1" : "v2") + "$details";
        var update = mutation switch
        {
            "policy" => """{"compatibility":"forward"}""",
            "ancestry" => """{"ancestorid":"v3"}""",
            _ => """{"schema":"string"}"""
        };
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path, update), "compatibility_violation");
        await AssertRetainedAsync(engine);
        await AssertRetainedAsync(ValidatingEngine(strict: strict, persistence: persistence));

        async Task AssertRetainedAsync(RegistryEngine current)
        {
            var meta = await Send(current, RegistryAction.Read, "/sets/g/schemas/s/meta");
            await Assert.That(meta.Metadata!.RootElement.GetRawText()).IsEqualTo(originalMeta);
            var resource = await Send(current, RegistryAction.Read, "/sets/g/schemas/s$details");
            await Assert.That(resource.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo(versions[^1]);
            await Assert.That(resource.Metadata.RootElement.GetProperty("versionscount").GetInt32()).IsEqualTo(versions.Length);
            foreach (var version in versions)
            {
                var details = await Send(current, RegistryAction.Read, "/sets/g/schemas/s/versions/" + version + "$details");
                await Assert.That(details.Metadata!.RootElement.GetRawText()).IsEqualTo(snapshots[version]);
                var stored = await Send(current, RegistryAction.Read, "/sets/g/schemas/s/versions/" + version);
                using var bytes = stored.Document!.OpenRead();
                using var reader = new StreamReader(bytes, Encoding.UTF8);
                await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(version switch
                {
                    "v1" => "\"int\"",
                    "v2" => "\"long\"",
                    _ => "\"string\""
                });
            }
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(versions.Length);
        }
    }

    [Test]
    public async Task RetentionCannotEraseAnAncestorBeforeCompatibilityIsChecked()
    {
        var engine = ValidatingEngine(maxVersions: 1);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"forward"}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"format":"Avro/1.11.0","schema":"long"}
            """), "compatibility_violation");
        var retained = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(retained.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        var next = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"format":"Avro/1.11.0","schema":"int"}
            """);
        await Assert.That(next.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(next.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/1$details"), "not_found");
    }

    [Test]
    [Arguments("JsonSchema/draft-07", """{"type":"string"}""")]
    [Arguments("JsonSchema/draft/2019-09", """{"type":"string"}""")]
    [Arguments("JsonSchema/draft/2020-12", """{"type":"string"}""")]
    [Arguments("XSD/1.0", """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="name" type="xs:string"/></xs:schema>""")]
    [Arguments("Avro/1.8.2", "\"int\"")]
    [Arguments("Avro/1.11.0", "\"int\"")]
    [Arguments("Protobuf/2", """syntax = "proto2"; message Row { optional int32 id = 1; }""")]
    [Arguments("Protobuf/3", """syntax = "proto3"; message Row { int32 id = 1; }""")]
    [Arguments("gRPC/proto3", """syntax = "proto3"; message Row {} service S { rpc Get(Row) returns(Row); }""")]
    [Arguments("JsonStructure", """{"$schema":"https://json-structure.org/meta/core/v0/#","$id":"urn:test:row","name":"Row","type":"string"}""")]
    [Arguments("JsonStructure/draft-04", """{"$schema":"https://json-structure.org/meta/core/v0/#","$id":"urn:test:row","name":"Row","type":"string"}""")]
    public async Task AllQualifiedSyntaxFamiliesProduceValidatedMetadata(string format, string document)
    {
        var engine = ValidatingEngine(strict: true);
        var media = format == "gRPC/proto3" ? ",\"contenttype\":\"text/plain\"" : "";
        var result = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            "{\"format\":\"" + format + "\"" + media + ",\"schemabase64\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes(document)) + "\"}");
        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(result.Metadata.RootElement.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That(result.Metadata.RootElement.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
    }

    [Test]
    public async Task GrpcPublicationDoesNotValidateSourceDeclaredAsBinary()
    {
        var engine = ValidatingEngine();
        var bytes = Convert.ToBase64String("syntax='proto3'; service Catalog {}"u8);
        var result = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", $$"""
            {"format":"gRPC/proto3","contenttype":"application/octet-stream","schemabase64":"{{bytes}}"}
            """);

        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(result.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!)
            .Contains("contenttype.unsupported");
    }

    [Test]
    public async Task GrpcSourceValidationIsAdvertisedByTheOptInAdapter()
    {
        var adapter = new BuiltInRegistryResourceValidator();
        await Assert.That(adapter.Formats.Contains("gRPC/proto3")).IsTrue();
        await Assert.That(adapter.Compatibilities.ContainsKey("gRPC/proto3")).IsTrue();
        await Assert.That(adapter.Compatibilities["gRPC/proto3"].Contains("full")).IsTrue();
        await Assert.That(adapter.Formats.Contains("gRPC/descriptor-set")).IsFalse();
        await Assert.That(adapter.Formats.Contains("gRPC/proto2")).IsFalse();
        await Assert.That(adapter.Formats.Contains("gRPC/editions")).IsFalse();
    }

    [Test]
    public async Task GrpcPublicationUsesTheConfiguredSourceBaseForAuthorizedImports()
    {
        var calls = new List<string>();
        var engine = ValidatingEngine(strict: true, validationOptions: new()
        {
            DocumentUri = new Uri("https://example.test/apis/root.proto"),
            ResolveReference = (name, _) =>
            {
                calls.Add(name);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(name == "https://example.test/apis/types.proto"
                    ? Encoding.UTF8.GetBytes("syntax='proto3'; package p; message Row {}") : null);
            }
        });
        var metadata = "{\"format\":\"gRPC/proto3\",\"contenttype\":\"text/plain\",\"schemabase64\":\"" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "syntax='proto3'; import 'types.proto'; service S { rpc Get(p.Row) returns(p.Row); }")) + "\"}";
        var result = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata);
        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(result.Metadata.RootElement.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That(calls.SequenceEqual(["https://example.test/apis/types.proto"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcImportCyclesRemainUncheckedOrRejectStrictPublication(bool strict)
    {
        var engine = ValidatingEngine(strict: strict, validationOptions: new()
        {
            ResolveReference = (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                Encoding.UTF8.GetBytes("syntax='proto3'; import 'root.proto';"))
        });
        var metadata = "{\"format\":\"gRPC/proto3\",\"contenttype\":\"text/plain\",\"schemabase64\":\"" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes("syntax='proto3'; import 'child.proto'; service S {}")) + "\"}";
        if (strict)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata),
                "format_unknown");
            await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
                .GetProperty("setscount").GetInt32()).IsEqualTo(0);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        }
        else
        {
            var result = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata);
            await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
            await Assert.That(result.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!)
                .Contains("dependency.cycle");
        }
    }

    [Test]
    [Arguments("""syntax='proto3'; message Row {}""")]
    [Arguments("""syntax='proto2'; service S {}""")]
    [Arguments("""syntax='proto3'; service S { rpc Get(Missing) returns(Missing); }""")]
    public async Task InvalidGrpcSourceRejectsWithoutPublishingMetadataOrEvents(string document)
    {
        foreach (var strict in new[] { false, true })
        {
            var engine = ValidatingEngine(strict: strict);
            var metadata = "{\"format\":\"gRPC/proto3\",\"contenttype\":\"text/plain\",\"schemabase64\":\"" +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(document)) + "\"}";
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata),
                "format_violation");
            await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
                .GetProperty("setscount").GetInt32()).IsEqualTo(0);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcCompatibilityProvesOnlyExactBytesAndPreservesFailedPublication(bool strict)
    {
        const string original = "syntax='proto3'; service S {}";
        const string changed = "syntax='proto3'; service S { }";
        var engine = ValidatingEngine(strict: strict);
        string Metadata(string version, string source, bool meta = false) =>
            "{\"versionid\":\"" + version + "\",\"format\":\"gRPC/proto3\",\"contenttype\":\"text/plain\",\"schemabase64\":\"" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(source)) + "\"" +
            (meta ? ",\"meta\":{\"compatibility\":\"full\"}" : "") + "}";
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", Metadata("v1", original, true));
        var same = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", Metadata("v2", original));
        await Assert.That(same.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(same.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        if (strict)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
                Metadata("v3", changed)), "compatibility_unknown");
            var retained = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement;
            await Assert.That(retained.GetProperty("versionid").GetString()).IsEqualTo("v2");
            await Assert.That(retained.GetProperty("versionscount").GetInt32()).IsEqualTo(2);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(2);
        }
        else
        {
            var accepted = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", Metadata("v3", changed));
            await Assert.That(accepted.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(accepted.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
            await Assert.That(accepted.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()!)
                .Contains("compatibility.policy");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcImportsCannotEstablishCompatibilityFromIdenticalRoots(bool strict)
    {
        const string source = "syntax='proto3'; import 'types.proto'; service S { rpc Get(p.Row) returns(p.Row); }";
        const string original = "syntax='proto3'; package p; message Row { string value = 1; }";
        const string changed = "syntax='proto3'; package p; message Row { int32 value = 1; }";
        var dependency = original;
        var engine = ValidatingEngine(strict: strict, validationOptions: new()
        {
            DocumentUri = new Uri("https://schemas.example/api.proto"),
            ResolveReference = (reference, _) =>
            {
                if (reference != "https://schemas.example/types.proto")
                {
                    throw new InvalidOperationException("Unexpected dependency identity.");
                }

                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(dependency));
            }
        });
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(source));
        string Metadata(string version, bool first) =>
            "{\"versionid\":\"" + version + "\",\"format\":\"gRPC/proto3\",\"contenttype\":\"text/plain\",\"schemabase64\":\"" +
            encoded + "\"" + (first ? ",\"meta\":{\"compatibility\":\"full\"}" : "") + "}";

        var first = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", Metadata("v1", true));
        await Assert.That(first.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var before = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        dependency = changed;
        if (strict)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
                Metadata("v2", false)), "compatibility_unknown");
            await Assert.That((await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        else
        {
            var next = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", Metadata("v2", false));
            await Assert.That(next.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(next.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
            await Assert.That(next.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()!)
                .Contains("compatibility.dependencies");
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 1);
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-04", "{}")]
    [Arguments("Avro/1.9", "\"int\"")]
    [Arguments("XSD/1.1", "<schema/>")]
    public async Task UnsupportedVariantsRemainUncheckedWithReasonsAndStrictModeRejects(string format, string document)
    {
        var metadata = "{\"format\":\"" + format + "\",\"schemabase64\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes(document)) +
            "\",\"meta\":{\"compatibility\":\"full\"}}";
        var accepted = await Send(ValidatingEngine(), RegistryAction.Replace, "/sets/g/schemas/s$details", metadata);
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(accepted.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!).Contains("format.unsupported");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(accepted.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()).IsNotNullOrEmpty();
        var strict = ValidatingEngine(strict: true);
        await ExpectCode(() => Send(strict, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata), "format_unknown");
        await Assert.That((await Send(strict, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await strict.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    public async Task TransitiveCompatibilityFollowsActualAncestorsAndRejectsAnOlderAliasMismatch()
    {
        var engine = ValidatingEngine(strict: true);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"z-old","format":"Avro/1.11.0","schema":{"type":"record","name":"Old","fields":[]},"meta":{"compatibility":"backward"}}
            """);
        await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"a-mid","format":"Avro/1.11.0","schema":{"type":"record","name":"Mid","aliases":["Old"],"fields":[]}}
            """);
        var latest = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"m-new","format":"Avro/1.11.0","schema":{"type":"record","name":"New","aliases":["Mid"],"fields":[]}}
            """);
        await Assert.That(latest.Metadata!.RootElement.GetProperty("ancestorid").GetString()).IsEqualTo("a-mid");
        await Assert.That(latest.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/sets/g/schemas/s/meta",
            """{"compatibility":"backward_transitive"}"""), "compatibility_violation");
        var meta = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("compatibility").GetString()).IsEqualTo("backward");
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("m-new");
    }

    [Test]
    public async Task NonAvroCompatibilityEstablishesOnlyValidatedByteIdentity()
    {
        var engine = ValidatingEngine();
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"JsonSchema/draft-07","schemabase64":"eyJ0eXBlIjoic3RyaW5nIn0=","meta":{"compatibility":"full"}}
            """);
        var same = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v2","format":"JsonSchema/draft-07","schemabase64":"eyJ0eXBlIjoic3RyaW5nIn0="}
            """);
        await Assert.That(same.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var reformatted = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"versionid":"v3","format":"JsonSchema/draft-07","schemabase64":"eyJ0eXBlIjogInN0cmluZyJ9"}
            """);
        await Assert.That(reformatted.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(reformatted.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(reformatted.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()!).Contains("compatibility.policy");
    }

    [Test]
    public async Task StrictNonAvroChangesAreUnsupportedRatherThanReportedAsCompatible()
    {
        var engine = ValidatingEngine(strict: true);
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"format":"JsonSchema/draft-07","schema":{"type":"string"},"meta":{"compatibility":"full"}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"format":"JsonSchema/draft-07","schema":{"type":"integer"}}
            """), "compatibility_unknown");
        var existing = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s$details")).Metadata!.RootElement;
        await Assert.That(existing.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(existing.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        await Assert.That(existing.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task RequiredHistoryIsNeverSilentlyTruncatedAtTheConfiguredLimit()
    {
        var engine = ValidatingEngine(validationOptions: new() { MaxHistory = 1 });
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"backward_transitive"}}
            """);
        var atLimit = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"format":"Avro/1.11.0","schema":"long"}
            """);
        await Assert.That(atLimit.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var beyondLimit = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", """
            {"format":"Avro/1.11.0","schema":"double"}
            """);
        await Assert.That(beyondLimit.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(beyondLimit.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(beyondLimit.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()!).Contains("limit.history");
    }

    [Test]
    public async Task MissingSchemaReferencesRemainUncheckedWithoutAnyAutomaticAcquisition()
    {
        var engine = ValidatingEngine();
        var result = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"format":"JsonSchema/draft-07","schema":{"$ref":"https://schemas.invalid/unavailable"}}
            """);
        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(result.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!).Contains("reference.unresolved");
    }

    [Test]
    public async Task AbsoluteSelfReferencesUseTheDocumentUrlRatherThanTheMetadataUrl()
    {
        var engine = ValidatingEngine(strict: true);
        var result = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"format":"JsonSchema/draft-07","schema":{
              "$ref":"https://registry.example/sets/g/schemas/s/versions/1#/definitions/item",
              "definitions":{"item":{"type":"string"}}
            }}
            """);
        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(result.Metadata.RootElement.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
    }

    [Test]
    public async Task CancelingExplicitSchemaReferenceResolutionLeavesNoPublishedEntities()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var engine = ValidatingEngine(validationOptions: new()
        {
            ResolveReference = async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return null;
            }
        });
        var operation = engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/sets/g/schemas/s$details"))
        {
            Metadata = RegistryJson.Parse("""
                {"format":"JsonSchema/draft-07","schema":{"$ref":"https://schemas.invalid/explicit-callback"}}
                """)
        }, Writer(), cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        await Assert.That(async () => await operation).Throws<OperationCanceledException>();
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task MissingEmptyAndMetadataOnlyDocumentsUseTheSameSyntaxSemantics(bool hasDocument, bool explicitEmpty)
    {
        var engine = ValidatingEngine(hasDocument: hasDocument);
        var input = explicitEmpty
            ? """{"format":"Avro/1.11.0","schemabase64":""}"""
            : """{"format":"Avro/1.11.0"}""";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", input), "format_violation");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("setscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    [Arguments(16, false)]
    [Arguments(17, true)]
    public async Task SyntaxByteBudgetIsInclusiveAndNeverMisreportedAsValid(int limit, bool expected)
    {
        var engine = ValidatingEngine(validationOptions: new() { MaxDocumentBytes = limit });
        var result = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"format":"JsonSchema/draft-07","schema":{"type":"string"}}
            """);
        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsEqualTo(expected);
        if (!expected)
        {
            await Assert.That(result.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!).Contains("limit.bytes");
        }
    }

    [Test]
    public async Task EngineSchemaWorkBudgetIsSharedAcrossResourcesInOneNestedWrite()
    {
        var limits = new RegistryLimits { MaxSchemaSteps = 6 };
        var single = await Send(ValidatingEngine(limits: limits), RegistryAction.Replace, "/sets/g/schemas/s$details",
            """{"format":"Avro/1.11.0","schema":"int"}""");
        await Assert.That(single.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        var engine = ValidatingEngine(limits: limits);
        await Send(engine, RegistryAction.Replace, "/", """
            {"sets":{"g":{"schemas":{
              "a":{"format":"Avro/1.11.0","schema":"int"},
              "b":{"format":"Avro/1.11.0","schema":"int"}
            }}}}
            """);
        foreach (var id in new[] { "a", "b" })
        {
            var resource = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/" + id + "$details")).Metadata!.RootElement;
            await Assert.That(resource.GetProperty("formatvalidated").GetBoolean()).IsFalse();
            await Assert.That(resource.GetProperty("formatvalidatedreason").GetString()!).Contains("limit.work");
        }
    }

    internal static RegistryEngine ValidatingEngine(bool strict = false, RegistryLimits? limits = null,
        DocumentValidationOptions? validationOptions = null, IRegistryPersistence? persistence = null,
        bool hasDocument = true, int maxVersions = 0, bool? validateCompatibility = true, bool allowCapabilityUpdates = false)
    {
        var model = strict ? ValidatedModel.Replace("\"strictvalidation\":false", "\"strictvalidation\":true", StringComparison.Ordinal) : ValidatedModel;
        if (validateCompatibility is null)
        {
            model = model.Replace("\"validatecompatibility\":true,", "", StringComparison.Ordinal);
        }
        else if (!validateCompatibility.Value)
        {
            model = model.Replace("\"validatecompatibility\":true", "\"validatecompatibility\":false", StringComparison.Ordinal);
        }

        if (!hasDocument)
        {
            model = model.Replace("\"singular\":\"schema\"", "\"singular\":\"schema\",\"hasdocument\":false", StringComparison.Ordinal);
        }

        if (maxVersions != 0)
        {
            model = model.Replace("\"singular\":\"schema\"", "\"singular\":\"schema\",\"maxversions\":" +
                maxVersions.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        return new(new()
        {
            RegistryId = "validated",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model)),
            ResourceValidator = new BuiltInRegistryResourceValidator(validationOptions),
            AllowCapabilityUpdates = allowCapabilityUpdates,
            Limits = limits ?? new()
        }, persistence ?? new InMemoryRegistryPersistence(), new PermitPolicy());
    }
}
