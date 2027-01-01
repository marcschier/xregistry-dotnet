// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class RegistryCapabilityTests
{
    [Test]
    public async Task CapabilityReadsIncludeDefaultAndEmptySettingsInBothRepresentations()
    {
        var engine = MutableEngine();
        var standalone = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        var root = (await Send(engine, RegistryAction.Read, "/", null,
            new KeyValuePair<string, string?>("inline", "capabilities"))).Metadata!.RootElement;

        await Assert.That(standalone.EnumerateObject().Select(static item => item.Name))
            .IsEquivalentTo(["available", "compatibilities", "events", "flags", "formats", "ignores", "mutable",
                "pagination", "shortself", "specversions", "versionmodes"], StringComparer.Ordinal);
        await Assert.That(standalone.GetProperty("compatibilities").EnumerateObject()).IsEmpty();
        await Assert.That(standalone.GetProperty("events").EnumerateObject()).IsEmpty();
        await Assert.That(standalone.GetProperty("formats").EnumerateArray()).IsEmpty();
        await Assert.That(standalone.GetProperty("mutable").EnumerateArray()).IsEmpty();
        await Assert.That(standalone.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That(standalone.GetProperty("shortself").GetBoolean()).IsFalse();
        await Assert.That(root.GetProperty("capabilities").GetRawText()).IsEqualTo(standalone.GetRawText());
        var available = standalone.GetProperty("available");
        await Assert.That(available.EnumerateObject().Any()).IsTrue();
        foreach (var feature in available.EnumerateObject())
        {
            await Assert.That(feature.Value.EnumerateObject().Select(static member => member.Name))
                .IsEquivalentTo(["mutable"], StringComparer.Ordinal);
            await Assert.That(feature.Value.GetProperty("mutable").ValueKind is
                System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False).IsTrue();
        }
        foreach (var name in new[] { "flags", "formats", "ignores", "mutable", "specversions", "versionmodes" })
        {
            await Assert.That(standalone.GetProperty(name).EnumerateArray()
                .All(static item => item.ValueKind == System.Text.Json.JsonValueKind.String)).IsTrue();
        }
        await Assert.That(available.GetProperty("capabilities").GetProperty("mutable").ValueKind)
            .IsEqualTo(System.Text.Json.JsonValueKind.True);
        await Assert.That(available.GetProperty("model").GetProperty("mutable").GetBoolean()).IsFalse();
        var model = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement;
        await Assert.That(model.GetProperty("groups").TryGetProperty("teams", out _)).IsTrue();
    }

    [Test]
    public async Task CapabilityArraysAcceptMixedCaseIncludingAHostProvidedFormat()
    {
        var options = WildcardCompatibilityOptions();
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        var changed = await Send(engine, RegistryAction.Patch, "/capabilities", """
            {"flags":["fIlTeR"],"formats":["AbC"],"compatibilities":{"aBc":["fOrWaRd"]},
             "ignores":["EpOcH"],"specversions":["1.0-RC4"],"versionmodes":["MaNuAl"]}
            """);

        var reopened = new RegistryEngine(options, store, new PermitPolicy());
        var capabilities = (await Send(reopened, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(capabilities.GetRawText()).IsEqualTo(changed.Metadata!.RootElement.GetRawText());
        await Assert.That(capabilities.GetProperty("flags").GetRawText()).IsEqualTo("""["filter"]""");
        await Assert.That(capabilities.GetProperty("formats").GetRawText()).IsEqualTo("""["abc"]""");
        await Assert.That(capabilities.GetProperty("compatibilities").GetProperty("abc").GetRawText())
            .IsEqualTo("""["forward"]""");
        await Assert.That(capabilities.GetProperty("ignores").GetRawText()).IsEqualTo("""["epoch"]""");
        await Assert.That(capabilities.GetProperty("specversions").GetRawText()).IsEqualTo("""["1.0-rc4"]""");
        await Assert.That(capabilities.GetProperty("versionmodes").GetRawText()).IsEqualTo("""["manual"]""");
    }

    [Test]
    public async Task CapabilityChangesArePersistedAndDrivePaginationRatherThanOnlyAdvertisingIt()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MutableEngine(store);
        var initial = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(initial.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That(initial.GetProperty("flags").EnumerateArray().Select(static item => item.GetString()!))
            .DoesNotContain("limit", StringComparer.Ordinal);
        await Send(engine, RegistryAction.Post, "/teams", """{"a":{},"b":{}}""");
        var changed = await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");
        await Assert.That(changed.Metadata!.RootElement.GetProperty("pagination").GetBoolean()).IsTrue();
        await Assert.That(changed.Metadata.RootElement.GetProperty("flags").EnumerateArray()
            .Select(static item => item.GetString()!)).Contains("limit", StringComparer.Ordinal);
        var first = await Send(engine, RegistryAction.Read, "/teams", null, new KeyValuePair<string, string?>("limit", "1"));
        await Assert.That(first.Metadata!.RootElement.EnumerateObject().Count()).IsEqualTo(1);
        await Assert.That(first.Page!.TotalCount).IsEqualTo(2UL);
        var restarted = MutableEngine(store);
        var restoredCapabilities = (await Send(restarted, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(restoredCapabilities.GetProperty("pagination").GetBoolean()).IsTrue();
        await Assert.That(restoredCapabilities.GetProperty("flags").EnumerateArray()
            .Select(static item => item.GetString()!)).Contains("limit", StringComparer.Ordinal);
        var disabled = await Send(restarted, RegistryAction.Patch, "/capabilities", """{"pagination":false}""");
        await Assert.That(disabled.Metadata!.RootElement.GetProperty("flags").EnumerateArray()
            .Select(static item => item.GetString()!)).DoesNotContain("limit", StringComparer.Ordinal);
        var all = await Send(restarted, RegistryAction.Read, "/teams", null, new KeyValuePair<string, string?>("limit", "1"));
        await Assert.That(all.Metadata!.RootElement.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(all.Page).IsNull();
    }

    [Test]
    public async Task BuiltInCapabilityCatalogCanBePatchedAndReloadedWithTheDefaultBudget()
    {
        var persistence = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "built-in-capabilities",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
            AllowCapabilityUpdates = true,
            ResourceValidator = new BuiltInRegistryResourceValidator()
        };
        var engine = new RegistryEngine(options, persistence, new PermitPolicy());
        var original = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement
            .GetProperty("compatibilities").GetRawText();

        var changed = await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        await Assert.That(changed.Metadata!.RootElement.GetProperty("shortself").GetBoolean()).IsTrue();
        var reopened = new RegistryEngine(options, persistence, new PermitPolicy());
        var retained = (await Send(reopened, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("shortself").GetBoolean()).IsTrue();
        await Assert.That(retained.GetProperty("compatibilities").GetRawText()).IsEqualTo(original);
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"formats":[]}""")]
    public async Task ReplacementUsesCoreDefaultsInsteadOfOfferedCatalog(string body)
    {
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "replacement",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
            AllowCapabilityUpdates = true,
            ResourceValidator = new BuiltInRegistryResourceValidator()
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        var before = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(before.GetProperty("formats").GetArrayLength()).IsGreaterThan(0);
        await Send(engine, RegistryAction.Replace, "/capabilities", body);
        var reopened = new RegistryEngine(options, store, new PermitPolicy());
        var caps = (await Send(reopened, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        var available = caps.GetProperty("available");
        await Assert.That(available.EnumerateObject().Select(p => p.Name))
            .IsEquivalentTo(["capabilities", "entities", "model"], StringComparer.Ordinal);
        await Assert.That(available.GetProperty("capabilities").GetProperty("mutable").GetBoolean()).IsFalse();
        await Assert.That(available.GetProperty("entities").GetProperty("mutable").GetBoolean()).IsTrue();
        await Assert.That(available.GetProperty("model").GetProperty("mutable").GetBoolean()).IsFalse();
        foreach (var name in new[] { "flags", "formats", "ignores" })
        {
            await Assert.That(caps.GetProperty(name).GetArrayLength()).IsEqualTo(0);
        }
        await Assert.That(caps.GetProperty("compatibilities").EnumerateObject()).IsEmpty();
        await ExpectCode(() => Send(reopened, RegistryAction.Patch, "/capabilities", "{}"), "readonly");
        await ExpectCode(() => Send(reopened, RegistryAction.Read, "/modelsource"), "not_available");
    }

    [Test]
    public async Task CapabilityPatchReplacesWholeMembersAndPutResetsOmittedDefaults()
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"flags":["filter"],"pagination":false}""");
        var caps = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(string.Join(',', caps.GetProperty("flags").EnumerateArray().Select(static item => item.GetString()))).IsEqualTo("filter");
        await Send(engine, RegistryAction.Replace, "/capabilities", """{"flags":["*"]}""");
        caps = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(caps.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That(caps.GetProperty("specversions").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["1.0-rc4"], StringComparer.Ordinal);
        await Assert.That(caps.GetProperty("flags").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["binary", "collections", "epoch", "filter", "ignore", "inline",
                "setdefaultversionid", "sort", "specversion"], StringComparer.Ordinal);
    }

    [Test]
    public async Task PaginationValueNormalizesTheLimitFlagAcrossCapabilityUpdates()
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"flags":["filter"],"pagination":true}""");
        var enabled = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(enabled.GetProperty("pagination").GetBoolean()).IsTrue();
        await Assert.That(enabled.GetProperty("flags").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["filter", "limit"], StringComparer.Ordinal);

        await Send(engine, RegistryAction.Patch, "/capabilities", """{"flags":["limit"],"pagination":false}""");
        var disabled = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(disabled.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That(disabled.GetProperty("flags").EnumerateArray()).IsEmpty();

        await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");
        var restored = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(restored.GetProperty("flags").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["limit"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments("1.0-RC4")]
    [Arguments("1.0.7-rC4")]
    public async Task SpecVersionFlagIsCaseInsensitiveAndIgnoresPatch(string requested)
    {
        var engine = MutableEngine();
        var current = await Send(engine, RegistryAction.Read, "/capabilities");
        var selected = await Send(engine, RegistryAction.Read, "/capabilities", null,
            new KeyValuePair<string, string?>("specversion", requested));

        await Assert.That(selected.Metadata!.RootElement.GetRawText())
            .IsEqualTo(current.Metadata!.RootElement.GetRawText());
    }

    [Test]
    [Arguments("1.0-rc3")]
    [Arguments("1.1-rc4")]
    [Arguments("1.0.7-rc5")]
    [Arguments("1.0.7")]
    public async Task SpecVersionFlagRejectsUnsupportedMajorMinorOrSuffix(string requested)
    {
        var engine = MutableEngine();
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/capabilities", null,
            new KeyValuePair<string, string?>("specversion", requested)), "unsupported_specversion");
    }

    [Test]
    public async Task UnspecifiedSpecVersionUsesTheNewestSupportedVersion()
    {
        var engine = MutableEngine();
        var defaultResponse = await Send(engine, RegistryAction.Read, "/capabilities");
        var latestResponse = await Send(engine, RegistryAction.Read, "/capabilities", null,
            new KeyValuePair<string, string?>("specversion", "1.0-rc4"));

        await Assert.That(defaultResponse.Metadata!.RootElement.GetProperty("specversions").EnumerateArray()
                .Select(static version => version.GetString()!))
            .IsEquivalentTo(["1.0-rc4"], StringComparer.Ordinal);
        await Assert.That(defaultResponse.Metadata.RootElement.GetRawText())
            .IsEqualTo(latestResponse.Metadata!.RootElement.GetRawText());
    }

    [Test]
    [Arguments("""{"flags":["filter","*"]}""", "capability_wildcard")]
    [Arguments("""{"flags":["invented"]}""", "capability_value")]
    [Arguments("""{"formats":["unoffered/1"]}""", "capability_error")]
    [Arguments("""{"formats":[2]}""", "capability_value")]
    [Arguments("""{"flags":["filter","FILTER"]}""", "capability_value")]
    [Arguments("""{"flags":["ſort"]}""", "capability_value")]
    [Arguments("""{"versionmodes":["manual","ſemver"]}""", "capability_value")]
    [Arguments("""{"ignores":["defaultversionsticKy"]}""", "capability_value")]
    [Arguments("""{"pagination":"false"}""", "capability_value")]
    [Arguments("""{"events":true}""", "capability_value")]
    [Arguments("""{"events":{"delivery":"http"}}""", "capability_value")]
    [Arguments("""{"available":{"entities":{"mutable":true},"model":{"mutable":false}}}""", "capability_missing_value")]
    [Arguments("""{"available":{"capabilities":{"mutable":true},"model":{"mutable":false}}}""", "capability_missing_value")]
    [Arguments("""{"available":{"capabilities":{"mutable":true},"entities":{"mutable":true}}}""", "capability_missing_value")]
    [Arguments("""{"specversions":[]}""", "capability_missing_value")]
    [Arguments("""{"versionmodes":["semver"]}""", "capability_missing_value")]
    [Arguments("""{"authentication":false}""", "capability_unknown")]
    public async Task InvalidCapabilityChangesDoNotPublishConfigurationOrEvents(string body, string code)
    {
        var engine = MutableEngine();
        var before = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities", body), code);
        var after = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        await Assert.That(after).IsEqualTo(before);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    public async Task RootCapabilityAndNestedEntityChangesRollBackTogetherAndEmitOneInteraction()
    {
        var engine = MutableEngine();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """
            {"capabilities":{"pagination":false},"teams":{"a":{},"b":{"notdefined":1}}}
            """), "unknown_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
        var accepted = await Send(engine, RegistryAction.Patch, "/", """{"capabilities":{"pagination":true},"teams":{"a":{}}}""");
        var events = (await engine.ReadEventBatchesAsync(Writer())).Single().Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Count(static item => item.GetProperty("type").GetString() == "io.xregistry.capabilities.updated")).IsEqualTo(1);
        await Assert.That(events.Count(static item => item.GetProperty("type").GetString() == "io.xregistry.registry.updated")).IsEqualTo(1);
        await Assert.That(events.All(item => item.GetProperty("xregtxid").GetString() == accepted.CorrelationId)).IsTrue();
        await Assert.That(events.Single(static item => item.GetProperty("type").GetString() == "io.xregistry.capabilities.updated")
            .GetProperty("data").GetProperty("changed").EnumerateArray().Select(static item => item.GetString()!).ToArray())
            .IsEquivalentTo(["flags", "pagination"], StringComparer.Ordinal);
        await Assert.That(events.Single(static item => item.GetProperty("type").GetString() == "io.xregistry.registry.updated")
            .GetProperty("data").GetProperty("changed").EnumerateArray().Select(static item => item.GetString()!).ToArray())
            .IsEquivalentTo(["epoch", "modifiedat", "capabilities", "teams", "teamscount"], StringComparer.Ordinal);
    }

    [Test]
    public async Task DisabledFlagsAreIgnoredAndUnavailableMetadataRejectsAllRetrievalForms()
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Post, "/teams", """{"a":{},"b":{}}""");
        await Send(engine, RegistryAction.Patch, "/capabilities", """
            {"flags":["inline"],"available":{
              "capabilities":{"mutable":true},"capabilitiesoffered":{"mutable":false},"entities":{"mutable":true},
              "model":{"mutable":false},"modelsource":{"mutable":true}
            }}
            """);
        var all = await Send(engine, RegistryAction.Read, "/teams", null, new("filter", "invalid-filter!="), new("sort", "invalid-sort"));
        await Assert.That(all.Metadata!.RootElement.EnumerateObject().Count()).IsEqualTo(2);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/export"), "not_available");
        await Send(engine, RegistryAction.Patch, "/capabilities", """
            {"available":{"capabilities":{"mutable":true},"entities":{"mutable":true},"model":{"mutable":false}}}
            """);
        foreach (var unavailable in new[] { "/modelsource", "/capabilitiesoffered", "/export" })
        {
            foreach (var action in new[] { RegistryAction.Read, RegistryAction.Head, RegistryAction.Options })
            {
                await ExpectCode(() => Send(engine, action, unavailable), "not_available");
            }
        }
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/", null, new KeyValuePair<string, string?>("inline", "modelsource")), "not_available");
    }

    [Test]
    public async Task OfferedCapabilitySchemaIncludesFixedChoicesAndNestedItemTypes()
    {
        var options = WildcardCompatibilityOptions() with { PublicRoot = new Uri("https://registry.example/root$mount") };
        var engine = new RegistryEngine(options, new InMemoryRegistryPersistence(), new PermitPolicy());
        var enabled = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        var offered = (await Send(engine, RegistryAction.Read, "/capabilitiesoffered")).Metadata!.RootElement;
        await Assert.That(offered.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(enabled.EnumerateObject().Select(static member => member.Name), StringComparer.Ordinal);
        await Assert.That(offered.GetProperty("shortself").GetRawText())
            .IsEqualTo("""{"type":"boolean","enum":[false]}""");
        await Assert.That(offered.GetProperty("events").GetRawText())
            .IsEqualTo("""{"type":"object","attributes":{}}""");
        await Assert.That(offered.GetProperty("specversions").GetRawText())
            .IsEqualTo("""{"type":"array","item":{"type":"string"},"enum":["1.0-rc4"]}""");
        await Assert.That(offered.GetProperty("compatibilities").GetRawText()).IsEqualTo(
            """{"type":"object","attributes":{"A*C":{"type":"array","item":{"type":"string"},"enum":["Backward"]},"ABC":{"type":"array","item":{"type":"string"},"enum":["BACKWARD","forward"]}}}""");
        await Assert.That(offered.GetProperty("available").GetProperty("attributes").GetProperty("model")
            .GetRawText()).IsEqualTo("""{"type":"object","attributes":{"mutable":{"type":"boolean","enum":[false]}}}""");
    }

    [Test]
    public async Task OfferedChoicesPreserveImmutableModelAndHostControlledCapabilityMutability()
    {
        var engine = MutableEngine();
        var offered = (await Send(engine, RegistryAction.Read, "/capabilitiesoffered")).Metadata!.RootElement;
        await Assert.That(offered.GetProperty("pagination").GetProperty("enum").GetArrayLength()).IsEqualTo(2);
        await Assert.That(offered.GetProperty("flags").GetProperty("enum").EnumerateArray()
            .Select(static item => item.GetString()!)).Contains("limit", StringComparer.Ordinal);
        await Assert.That(offered.GetProperty("shortself").GetProperty("enum").GetArrayLength()).IsEqualTo(2);
        await Assert.That(offered.GetProperty("available").GetProperty("attributes").GetProperty("model")
            .GetProperty("attributes").GetProperty("mutable").GetProperty("enum")[0].GetBoolean()).IsFalse();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities", """
            {"available":{"capabilities":{"mutable":true},"entities":{"mutable":true},"model":{"mutable":true}}}
            """), "capability_error");
        await Send(engine, RegistryAction.Patch, "/capabilities", """
            {"available":{"capabilities":{"mutable":false},"entities":{"mutable":true},"model":{"mutable":false}}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities", "{}"), "readonly");
    }

    [Test]
    public async Task CapabilityMutabilityRestrictsWritesButCannotDisableHostAuthentication()
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Patch, "/capabilities", """
            {"available":{"capabilities":{"mutable":true},"entities":{"mutable":false},"model":{"mutable":false},"modelsource":{"mutable":false}}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/g", "{}"), "readonly");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", "{}"), "readonly");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """{"name":"forbidden"}"""), "readonly");
        await ExpectCode(() => engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"pagination":false}""")
        }, Reader()), "unauthorized");
        await Send(engine, RegistryAction.Patch, "/", """{"capabilities":{"pagination":false}}""");
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task NewCapabilityValuesControlNestedDataButModelWritePermissionUsesPreviousState()
    {
        var engine = MutableEngine();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """
            {"capabilities":{"available":{"capabilities":{"mutable":true},"entities":{"mutable":false},"model":{"mutable":false}}},
             "teams":{"g":{}}}
            """), "readonly");
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetProperty("available")
            .GetProperty("entities").GetProperty("mutable").GetBoolean()).IsTrue();
        await Send(engine, RegistryAction.Patch, "/", """
            {"capabilities":{"available":{"capabilities":{"mutable":true},"entities":{"mutable":true},"model":{"mutable":false},"modelsource":{"mutable":false}}},
             "modelsource":{}}
            """);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText()).IsEqualTo("{}");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", Model), "readonly");
    }

    [Test]
    public async Task RootWriteUsesPreviousIgnorePermissionAndNewFormatsForNestedDocuments()
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "root-capability-timing",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{
                  "schemas":{"singular":"schema","validateformat":true}
                }}}}
                """)),
            AllowCapabilityUpdates = true,
            ResourceValidator = new BuiltInRegistryResourceValidator()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var ignore = new KeyValuePair<string, string?>("ignore", "capabilities");
        await Send(engine, RegistryAction.Patch, "/capabilities",
            """{"formats":[],"compatibilities":{},"ignores":["capabilities"]}""");

        await Send(engine, RegistryAction.Patch, "/", """
            {
              "capabilities":{"formats":["*"],"ignores":[]},
              "sets":{"old":{"schemas":{"item":{"format":"Avro/1.11.0","schema":"int"}}}}
            }
            """, ignore);
        var ignored = (await Send(engine, RegistryAction.Read, "/sets/old/schemas/item$details")).Metadata!.RootElement;
        await Assert.That(ignored.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement
            .GetProperty("ignores")[0].GetString()).IsEqualTo("capabilities");

        await Send(engine, RegistryAction.Patch, "/capabilities", """{"ignores":[]}""");
        const string enable = """
            {
              "sets":{"new":{"schemas":{"item":{"format":"Avro/1.11.0","schema":"int"}}}},
              "capabilities":{"formats":["*"],"ignores":["capabilities"]}
            }
            """;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", enable, ignore), "bad_ignore");
        var unchanged = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(unchanged.GetProperty("ignores").GetArrayLength()).IsEqualTo(0);
        await Assert.That(unchanged.GetProperty("formats").GetArrayLength()).IsEqualTo(0);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/sets/new"), "not_found");

        await Send(engine, RegistryAction.Patch, "/", enable);
        var applied = (await Send(engine, RegistryAction.Read, "/sets/new/schemas/item$details")).Metadata!.RootElement;
        await Assert.That(applied.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement
            .GetProperty("ignores")[0].GetString()).IsEqualTo("capabilities");
    }

    [Test]
    public async Task DisabledFormatsAndCompatibilityModesDoNotBecomeSuccessfulValidation()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema","validateformat":true,"validatecompatibility":true}}}}}
            """));
        var engine = new RegistryEngine(new()
        {
            RegistryId = "format-capabilities",
            PublicRoot = new Uri("https://registry.example"),
            Model = model,
            AllowCapabilityUpdates = true,
            ResourceValidator = new BuiltInRegistryResourceValidator()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"formats":[],"compatibilities":{}}""");
        var uncheckedDocument = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            """{"format":"Avro/1.11.0","schema":{}}""");
        await Assert.That(uncheckedDocument.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(uncheckedDocument.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!).Contains("not enabled");
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"formats":["*"],"compatibilities":{}}""");
        var checkedDocument = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            """{"format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"forward"}}""");
        await Assert.That(checkedDocument.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(checkedDocument.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"compatibilities":{"Avro/*":["forward"]}}""");
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
            """{"format":"Avro/1.11.0","schema":"long"}"""), "compatibility_violation");
    }

    [Test]
    public async Task CompatibilityPatternsTreatQuestionMarksAsLiteralFormatCharacters()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"sets":{"singular":"set","resources":{"things":{"singular":"thing",
              "hasdocument":false,"validateformat":true,"validatecompatibility":true}}}}}
            """));
        var options = new RegistryEngineOptions
        {
            RegistryId = "format-patterns",
            PublicRoot = new Uri("https://registry.example"),
            Model = model,
            AllowCapabilityUpdates = true,
            ResourceValidator = new PatternValidator()
        };
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(options, persistence, new PermitPolicy());
        var capabilities = await Send(engine, RegistryAction.Patch, "/capabilities",
            """{"compatibilities":{"a?c":["backward"]}}""");
        var enabled = capabilities.Metadata!.RootElement.GetProperty("compatibilities");
        await Assert.That(enabled.TryGetProperty("a?c", out _)).IsTrue();
        await Assert.That(enabled.TryGetProperty("abc", out _)).IsFalse();

        engine = new RegistryEngine(options, persistence, new PermitPolicy());
        enabled = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement
            .GetProperty("compatibilities");
        await Assert.That(enabled.TryGetProperty("a?c", out _)).IsTrue();
        await Assert.That(enabled.TryGetProperty("abc", out _)).IsFalse();
        var created = await Send(engine, RegistryAction.Replace, "/sets/g/things/a",
            """{"format":"abc","meta":{"compatibility":"backward"}}""");
        await Assert.That(created.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(created.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()!)
            .Contains("not enabled");
        var exact = await Send(engine, RegistryAction.Replace, "/sets/g/things/b",
            """{"format":"a?c","meta":{"compatibility":"backward"}}""");
        await Assert.That(exact.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();

        capabilities = await Send(engine, RegistryAction.Patch, "/capabilities",
            """{"compatibilities":{"a*c":["backward"]}}""");
        enabled = capabilities.Metadata!.RootElement.GetProperty("compatibilities");
        await Assert.That(enabled.TryGetProperty("a?c", out _)).IsTrue();
        await Assert.That(enabled.TryGetProperty("abc", out _)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WildcardOfferedCompatibilityCombinesMatchingRulesAndSurvivesRestart(bool exactFirst)
    {
        var store = new InMemoryRegistryPersistence();
        var options = WildcardCompatibilityOptions();
        var engine = new RegistryEngine(options, store, new PermitPolicy());

        var input = exactFirst
            ? """{"compatibilities":{"abc":["FORWARD"],"A*C":["BACKWARD"]}}"""
            : """{"compatibilities":{"A*C":["BACKWARD"],"abc":["FORWARD"]}}""";
        var changed = await Send(engine, RegistryAction.Patch, "/capabilities", input);
        var enabled = changed.Metadata!.RootElement.GetProperty("compatibilities");
        await Assert.That(enabled.GetProperty("a?c").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["backward"], StringComparer.OrdinalIgnoreCase);
        await Assert.That(enabled.GetProperty("abc").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["backward", "forward"], StringComparer.OrdinalIgnoreCase);
        await Assert.That(enabled.GetProperty("ac").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["backward"], StringComparer.OrdinalIgnoreCase);

        engine = new RegistryEngine(options, store, new PermitPolicy());
        enabled = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement
            .GetProperty("compatibilities");
        await Assert.That(enabled.GetProperty("a?c").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["backward"], StringComparer.OrdinalIgnoreCase);
        await Assert.That(enabled.GetProperty("abc").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["backward", "forward"], StringComparer.OrdinalIgnoreCase);
        await Assert.That(enabled.GetProperty("ac").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["backward"], StringComparer.OrdinalIgnoreCase);

        var accepted = await Send(engine, RegistryAction.Replace, "/sets/g/things/accepted",
            """{"format":"abc","meta":{"compatibility":"forward"}}""");
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var emptyWildcard = await Send(engine, RegistryAction.Replace, "/sets/g/things/empty",
            """{"format":"ac","meta":{"compatibility":"backward"}}""");
        await Assert.That(emptyWildcard.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var disabled = await Send(engine, RegistryAction.Replace, "/sets/g/things/disabled",
            """{"format":"a?c","meta":{"compatibility":"forward"}}""");
        await Assert.That(disabled.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(disabled.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()!)
            .Contains("not enabled");
    }

    [Test]
    public async Task UnrelatedCapabilityPatchRetainsWildcardOfferedCompatibility()
    {
        var engine = new RegistryEngine(WildcardCompatibilityOptions(), new InMemoryRegistryPersistence(), new PermitPolicy());

        var changed = await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");

        await Assert.That(changed.Metadata!.RootElement.GetProperty("pagination").GetBoolean()).IsTrue();
        var enabled = changed.Metadata.RootElement.GetProperty("compatibilities");
        await Assert.That(enabled.GetProperty("a?c").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["backward"], StringComparer.OrdinalIgnoreCase);
        await Assert.That(enabled.GetProperty("abc").EnumerateArray().Select(static item => item.GetString()!))
            .IsEquivalentTo(["backward", "forward"], StringComparer.OrdinalIgnoreCase);
    }

    [Test]
    public async Task CompatibilityWildcardExpandsAllMatchingOfferedRulesOnce()
    {
        var engine = new RegistryEngine(WildcardCompatibilityOptions(), new InMemoryRegistryPersistence(), new PermitPolicy());

        var changed = await Send(engine, RegistryAction.Patch, "/capabilities",
            """{"compatibilities":{"abc":["*"]}}""");

        var enabled = changed.Metadata!.RootElement.GetProperty("compatibilities");
        await Assert.That(enabled.EnumerateObject().Count()).IsEqualTo(1);
        var modes = enabled.GetProperty("abc").EnumerateArray().Select(static item => item.GetString()!).ToArray();
        await Assert.That(modes.Length).IsEqualTo(2);
        await Assert.That(modes)
            .IsEquivalentTo(["backward", "forward"], StringComparer.OrdinalIgnoreCase);
    }

    [Test]
    [Arguments("""{"compatibilities":{"z*":["backward"]}}""")]
    [Arguments("""{"compatibilities":{"a?c":["forward"]}}""")]
    [Arguments("""{"compatibilities":{"abc":["full"]}}""")]
    [Arguments("""{"compatibilities":{"abc":["bacKward"]}}""")]
    [Arguments("""{"compatibilities":{"xyz":["backward"]}}""")]
    public async Task UnsupportedOfferedCompatibilityCombinationsRejectWithoutChangingTheProfile(string body)
    {
        var engine = new RegistryEngine(WildcardCompatibilityOptions(), new InMemoryRegistryPersistence(), new PermitPolicy());
        var before = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities", body), "capability_error");

        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    public async Task OfferedCompatibilityPatternWorkLimitPreservesTheExistingProfile()
    {
        var validator = new PatternBudgetValidator(1021);
        var options = PatternBudgetOptions(validator) with { AllowCapabilityUpdates = true };
        var engine = new RegistryEngine(options, new InMemoryRegistryPersistence(), new PermitPolicy());
        var before = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities",
            """{"compatibilities":{"abc":["backward"]}}"""), "operation_limit");

        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That(validator.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(1010, true, false)]
    [Arguments(1011, true, false)]
    [Arguments(1012, false, false)]
    [Arguments(1010, true, true)]
    [Arguments(1011, true, true)]
    [Arguments(1012, false, true)]
    public async Task CompatibilityEnforcementChargesAnInclusivePatternBudget(
        int patternLength, bool fits, bool strict)
    {
        var validator = new PatternBudgetValidator(patternLength);
        var engine = new RegistryEngine(PatternBudgetOptions(validator, strict), new InMemoryRegistryPersistence(),
            new PermitPolicy());
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        const string input = """{"format":"abc","meta":{"compatibility":"backward"}}""";

        if (fits)
        {
            var created = await Send(engine, RegistryAction.Replace, "/sets/g/things/a", input);
            await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(created.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 1);
        }
        else
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/things/a", input), "operation_limit");
            await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
                .GetProperty("setscount").GetInt32()).IsEqualTo(0);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }

        await Assert.That(validator.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task CompatibilityEnforcementReusesCaseInsensitiveDecisionsAcrossResources()
    {
        var validator = new PatternBudgetValidator(1011);
        var engine = new RegistryEngine(PatternBudgetOptions(validator), new InMemoryRegistryPersistence(),
            new PermitPolicy());

        await Send(engine, RegistryAction.Replace, "/", """
            {"sets":{"g":{"things":{
              "a":{"format":"abc","meta":{"compatibility":"backward"}},
              "b":{"format":"ABC","meta":{"compatibility":"BACKWARD"}}
            }}}}
            """);

        foreach (var id in new[] { "a", "b" })
        {
            var metadata = (await Send(engine, RegistryAction.Read, "/sets/g/things/" + id)).Metadata!.RootElement;
            await Assert.That(metadata.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(metadata.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        }
        await Assert.That(validator.Calls).IsEqualTo(2);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisabledCompatibilityDoesNotSpendThePatternWorkBudget(bool strict)
    {
        var validator = new PatternBudgetValidator(1012);
        var engine = new RegistryEngine(PatternBudgetOptions(validator, strict, validateCompatibility: false),
            new InMemoryRegistryPersistence(), new PermitPolicy());

        var created = await Send(engine, RegistryAction.Replace, "/sets/g/things/a",
            """{"format":"abc","meta":{"compatibility":"backward"}}""");

        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(created.Metadata.RootElement.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        await Assert.That(validator.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task InvalidFormatTakesPrecedenceOverCompatibilityPatternWork()
    {
        var validator = new PatternBudgetValidator(1012, RegistryValidationStatus.Invalid);
        var engine = new RegistryEngine(PatternBudgetOptions(validator), new InMemoryRegistryPersistence(),
            new PermitPolicy());
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/things/a",
            """{"format":"abc","meta":{"compatibility":"backward"}}"""), "format_violation");

        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
            .GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    public async Task CapabilityAuthorizationFailureHasNoConfigurationEffects()
    {
        var engine = MutableEngine(authorization: new DenyCapabilities());
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """{"capabilities":{"pagination":false},"name":"not written"}"""), "forbidden");
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task VersionModeRestrictionsValidateTheCompleteCombinedModelCandidate()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,"versionmode":"semver","singleversionroot":true}}}}}
            """));
        var engine = MutableEngine(model: model);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities", """{"versionmodes":["manual"]}"""), "capability_error");
        await Send(engine, RegistryAction.Patch, "/", """
            {"capabilities":{"versionmodes":["manual"]},"modelsource":{
              "groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false}}}}
            }}
            """);
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetProperty("versionmodes").GetArrayLength()).IsEqualTo(1);
        var created = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        await Assert.That(created.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
    }

    [Test]
    public async Task RootWriteAppliesCapabilitiesThenModelBeforeRootAttributesAndNewGroups()
    {
        var initial = RegistryModel.Compile(RegistryJson.Parse(
            """{"attributes":{"name":{"type":"string","enum":["before"]}}}"""));
        var engine = MutableEngine(model: initial);
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"versionmodes":["manual"]}""");

        await Send(engine, RegistryAction.Patch, "/", """
            {
              "catalogs":{"new":{"notes":{"entry":{"versions":{"1.2.3":{"name":"first"}}}}}},
              "name":"after",
              "modelsource":{
                "attributes":{"name":{"type":"string","enum":["after"]}},
                "groups":{"catalogs":{"singular":"catalog","resources":{
                  "notes":{"singular":"note","hasdocument":false,"versionmode":"semver","singleversionroot":true}
                }}}
              },
              "capabilities":{"versionmodes":["manual","semver"]}
            }
            """);

        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("after");
        await Assert.That(root.GetProperty("catalogscount").GetInt32()).IsEqualTo(1);
        var version = (await Send(engine, RegistryAction.Read, "/catalogs/new/notes/entry/versions/1.2.3"))
            .Metadata!.RootElement;
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("1.2.3");
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("first");
    }

    [Test]
    public async Task CapabilityValidationWorkExhaustionRejectsWithoutPersistingConfiguration()
    {
        var engine = MutableEngine(limits: new() { MaxEntityOperations = 50 });
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":false}"""), "operation_limit");
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer(), limit: 1)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task CompatibilityPatternWorkExhaustionPreservesTheExistingProfile()
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "format-pattern-limit",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
            AllowCapabilityUpdates = true,
            ResourceValidator = new PatternValidator(),
            Limits = new() { MaxEntityOperations = 10_000 }
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var before = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var pattern = new string('*', 10_001);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities",
            $$$"""{"compatibilities":{"{{{pattern}}}":["backward"]}}"""), "operation_limit");
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    internal static RegistryEngine MutableEngine(IRegistryPersistence? persistence = null, RegistryModel? model = null,
        IRegistryAuthorizationPolicy? authorization = null, RegistryLimits? limits = null) => new(new()
        {
            RegistryId = "mutable",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = model ?? RegistryModel.Compile(RegistryJson.Parse(Model)),
            AllowCapabilityUpdates = true,
            Limits = limits ?? new()
        }, persistence ?? new InMemoryRegistryPersistence(), authorization ?? new PermitPolicy());

    private static RegistryEngineOptions WildcardCompatibilityOptions() => new()
    {
        RegistryId = "offered-compatibility-patterns",
        PublicRoot = new Uri("https://registry.example"),
        Model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"sets":{"singular":"set","resources":{"things":{"singular":"thing",
              "hasdocument":false,"validateformat":true,"validatecompatibility":true}}}}}
            """)),
        AllowCapabilityUpdates = true,
        ResourceValidator = new WildcardOfferedValidator()
    };

    private static RegistryEngineOptions PatternBudgetOptions(PatternBudgetValidator validator, bool strict = false,
        bool validateCompatibility = true)
    {
        var model = """
            {"groups":{"sets":{"singular":"set","resources":{"things":{"singular":"thing",
              "hasdocument":false,"validateformat":true,"validatecompatibility":true,"strictvalidation":false}}}}}
            """;
        if (strict)
        {
            model = model.Replace("\"strictvalidation\":false", "\"strictvalidation\":true", StringComparison.Ordinal);
        }
        if (!validateCompatibility)
        {
            model = model.Replace("\"validatecompatibility\":true", "\"validatecompatibility\":false", StringComparison.Ordinal);
        }

        return new()
        {
            RegistryId = "compatibility-pattern-budget",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model)),
            ResourceValidator = validator,
            Limits = new RegistryLimits { MaxEntityOperations = 1024 }
        };
    }

    private sealed class DenyCapabilities : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(access != RegistryAccess.UpdateCapabilities);
    }

    private sealed class PatternValidator : IRegistryResourceValidator
    {
        public IReadOnlyList<string> Formats => ["a?c", "abc"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["a?c"] = ["backward"],
                ["abc"] = ["backward"]
            };

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(
                context.Versions.ToDictionary(static version => version.VersionId,
                    static _ => new RegistryVersionValidation(RegistryValidationStatus.Valid, RegistryValidationStatus.Valid),
                    StringComparer.Ordinal));
        }
    }

    private sealed class WildcardOfferedValidator : IRegistryResourceValidator
    {
        public IReadOnlyList<string> Formats => ["a?c", "abc", "ac", "xyz"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["A*C"] = ["Backward"],
                ["ABC"] = ["BACKWARD", "forward"]
            };

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(
                context.Versions.ToDictionary(static version => version.VersionId,
                    static _ => new RegistryVersionValidation(RegistryValidationStatus.Valid, RegistryValidationStatus.Valid),
                    StringComparer.Ordinal));
        }
    }

    private sealed class PatternBudgetValidator(int patternLength,
        RegistryValidationStatus format = RegistryValidationStatus.Valid) : IRegistryResourceValidator
    {
        internal int Calls { get; private set; }
        public IReadOnlyList<string> Formats => ["abc"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                [new string('*', patternLength)] = ["backward"]
            };

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(
                context.Versions.ToDictionary(static version => version.VersionId,
                    _ => new RegistryVersionValidation(format, RegistryValidationStatus.Valid,
                        format == RegistryValidationStatus.Valid ? null : "candidate.invalid"),
                    StringComparer.Ordinal));
        }
    }
}
