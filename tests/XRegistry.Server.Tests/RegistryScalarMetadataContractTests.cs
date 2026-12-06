// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class RegistryScalarMetadataContractTests
{
    [Test]
    [Arguments("self", "", 0)]
    [Arguments("self", "", 1)]
    [Arguments("gsurl", "/gs", 0)]
    [Arguments("gsurl", "/gs", 1)]
    public async Task GeneratedNavigationSharesTheInclusiveScalarLimitWithItsAttributeName(
        string attribute, string suffix, int extraBytes)
    {
        const string prefix = "https://registry.example/";
        var root = prefix + new string('a', 4096 - attribute.Length - prefix.Length - suffix.Length + extraBytes);
        var engine = new RegistryEngine(new()
        {
            RegistryId = "scalar-limit",
            PublicRoot = new Uri(prefix),
            Model = RegistryModel.Compile(RegistryJson.Parse(suffix.Length == 0 ? "{}" : ContractModel)),
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var context = new RegistryOperationContext(Writer().Caller)
        {
            EncodeReadNavigation = path => root + (path.Kind == RegistryPathKind.Registry ? "" : path.EscapedPath)
        };
        ValueTask<RegistryResult> Read() => engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/")), context);

        if (extraBytes == 0)
        {
            var read = await Read();
            await Assert.That(read.Metadata!.RootElement.GetProperty(attribute).GetString()).IsEqualTo(root + suffix);
        }
        else
        {
            var failure = await Assert.That(async () => await Read())
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("too_large");
            await Assert.That(failure.Diagnostic.Message).Contains("generated navigation");
        }
        var flags = suffix.Length == 0 ? new KeyValuePair<string, string?>[] { new("doc", null) } :
            [new("doc", null), new("inline", "gs")];
        var doc = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/")) { Parameters = flags }, context);
        await Assert.That(doc.Metadata!.RootElement.GetProperty(attribute).GetString()).IsEqualTo("#" + suffix);
    }

    private const string ContractModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}
        """;

    private const string XidTypeModel = """
        {"attributes":{"reference":"xidtype",
          "references":{"type":"array","item":{"type":"xidtype"}},
          "referencebyname":{"type":"map","item":{"type":"xidtype"}}},
         "groups":{"gs":{"singular":"g","attributes":{"reference":"xidtype"},
          "resources":{"rs":{"singular":"r","hasdocument":false,"attributes":{"reference":"xidtype"}}}}}}
        """;

    [Test]
    [Arguments("/", "/")]
    [Arguments("/", "/gs/rs/versions")]
    [Arguments("/gs/g", "/gs")]
    [Arguments("/gs/g/rs/r/versions/v1", "/gs/rs")]
    [Arguments("/gs/g/rs/r/versions/v1", "/gs/rs/versions")]
    public async Task XidTypeAttributesAcceptDefinedPluralModelPathsAcrossEntityPlanes(string path, string typePath)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(XidTypeModel, store);
        await Send(engine, RegistryAction.Replace, path, Text("reference", typePath));

        var stored = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("reference").GetString()).IsEqualTo(typePath);
        var restarted = Create(XidTypeModel, store);
        var retained = (await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("reference").GetString()).IsEqualTo(typePath);
    }

    [Test]
    [Arguments("/unknown")]
    [Arguments("/gs/unknown")]
    [Arguments("/g")]
    [Arguments("/gs/r")]
    [Arguments("/gs/g")]
    [Arguments("/GS")]
    [Arguments("/gs/rs[/versions]")]
    [Arguments("/gs/rs/versions/v1")]
    [Arguments("https://example.test/gs")]
    public async Task XidTypeAttributesRejectUndefinedOrNonModelPathsWithoutChangingState(string typePath)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(XidTypeModel, store);
        await Send(engine, RegistryAction.Patch, "/", """{"reference":"/gs"}""");
        var before = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText();
        var eventCount = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var snapshot = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", Text("reference", typePath)), "invalid_attribute");

        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(snapshot.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(eventCount);
        var restarted = Create(XidTypeModel, store);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
    }

    [Test]
    [Arguments("references", """["/","/gs/rs","/gs/rs/versions"]""", """["/gs","/gs/unknown"]""")]
    [Arguments("referencebyname", """{"root":"/","resource":"/gs/rs"}""", """{"ok":"/gs","bad":"/gs/r"}""")]
    public async Task XidTypeCollectionItemsUseTheEffectiveModelAndRejectInvalidUpdates(
        string attribute, string valid, string invalid)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(XidTypeModel, store);
        await Send(engine, RegistryAction.Patch, "/", new JsonObject { [attribute] = JsonNode.Parse(valid) }.ToJsonString());
        var before = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText();
        using var snapshot = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/",
            new JsonObject { [attribute] = JsonNode.Parse(invalid) }.ToJsonString()), "invalid_attribute");

        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(snapshot.Generation);
        var stored = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText();
        await Assert.That(stored).IsEqualTo(before);
    }

    [Test]
    [Arguments("/gs/g", "name")]
    [Arguments("/gs/g", "documentation")]
    [Arguments("/gs/g", "icon")]
    [Arguments("/gs/g/rs/r", "format")]
    public async Task ReplaceRejectsEmptySystemFieldsWithoutPublication(string path, string name)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(ContractModel, store);
        var before = (await Send(engine, RegistryAction.Read, "/")).Metadata!;
        using var beforeSnapshot = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, "{\"" + name + "\":\"\"}"),
            "invalid_attribute");

        var after = (await Send(engine, RegistryAction.Read, "/")).Metadata!;
        await Assert.That(after.RootElement.GetRawText()).IsEqualTo(before.RootElement.GetRawText());
        await Assert.That(after.RootElement.GetProperty("gscount").GetInt32()).IsEqualTo(0);
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
        await ExpectCode(() => Send(engine, RegistryAction.Read, path), "not_found");
    }

    [Test]
    [Arguments(4085, true)]
    [Arguments(4086, false)]
    [Arguments(4096, false)]
    public async Task ReplaceEnforcesTheInclusiveScalarLimitBeforePublication(int length, bool accepted)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(ContractModel, store);
        var before = (await Send(engine, RegistryAction.Read, "/")).Metadata!;
        using var beforeSnapshot = await store.ReadSnapshotAsync();
        var text = new string('x', length);
        var input = "{\"description\":\"" + text + "\"}";

        if (accepted)
        {
            var created = await Send(engine, RegistryAction.Replace, "/gs/g", input);
            await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
            await Assert.That(created.Metadata!.RootElement.GetProperty("description").GetString()).IsEqualTo(text);
            var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!;
            await Assert.That(stored.RootElement.GetProperty("description").GetString()).IsEqualTo(text);
        }
        else
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/gs/g", input), "invalid_attribute");
            var after = (await Send(engine, RegistryAction.Read, "/")).Metadata!;
            await Assert.That(after.RootElement.GetRawText()).IsEqualTo(before.RootElement.GetRawText());
            await ExpectCode(() => Send(engine, RegistryAction.Read, "/gs/g"), "not_found");
        }

        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation + (accepted ? 1 : 0));
    }

    [Test]
    [Arguments("/", "name")]
    [Arguments("/gs/g", "icon")]
    [Arguments("/gs/g/rs/r", "documentation")]
    [Arguments("/gs/g/rs/r/versions/v1", "format")]
    public async Task PatchRejectsEmptySystemFieldsAcrossEntityEndpointsWithoutChangingState(string path, string name)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(ContractModel, store);
        await Send(engine, RegistryAction.Replace, path, Text(name, "before"));
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!;
        using var beforeSnapshot = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Text(name, "")), "invalid_attribute");

        var after = (await Send(engine, RegistryAction.Read, path)).Metadata!;
        await Assert.That(after.RootElement.GetRawText()).IsEqualTo(before.RootElement.GetRawText());
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    [Arguments("/gs/g", "name")]
    [Arguments("/gs/g/rs/r", "format")]
    public async Task PatchPreservesLegalEmptyDescriptionAndExplicitSystemNullDeletion(string path, string name)
    {
        var engine = Create(ContractModel);
        await Send(engine, RegistryAction.Replace, path, Text(name, "before"));
        var patched = await Send(engine, RegistryAction.Patch, path,
            "{\"description\":\"\",\"" + name + "\":null}");

        await Assert.That(patched.Metadata!.RootElement.GetProperty("description").GetString()).IsEqualTo("");
        await Assert.That(patched.Metadata.GetPresence(name)).IsEqualTo(JsonPresence.Absent);
        var stored = (await Send(engine, RegistryAction.Read, path)).Metadata!;
        await Assert.That(stored.RootElement.GetProperty("description").GetString()).IsEqualTo("");
        await Assert.That(stored.GetPresence(name)).IsEqualTo(JsonPresence.Absent);
    }

    [Test]
    public async Task ReadonlySystemInputIsIgnoredBeforeNonemptyAndSizeChecks()
    {
        var engine = Create("""
            {"groups":{"gs":{"singular":"g","attributes":{
              "name":{"type":"string","readonly":true,"required":true,"default":"server"},
              "kind":{"type":"string","readonly":true,"required":true,"default":"on","ifvalues":{
                "on":{"siblingattributes":{"extra":{"type":"string","readonly":true,"required":true,"default":"kept"}}}
              }}}}}}
            """);
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"description":""}""");
        var patched = await Send(engine, RegistryAction.Patch, "/gs/g", new JsonObject
        {
            ["name"] = "",
            ["kind"] = new string('x', 8192),
            ["extra"] = new string('x', 8192),
            ["description"] = ""
        }.ToJsonString());

        await Assert.That(patched.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("server");
        await Assert.That(patched.Metadata.RootElement.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(patched.Metadata.RootElement.GetProperty("extra").GetString()).IsEqualTo("kept");
        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!;
        await Assert.That(stored.RootElement.GetProperty("description").GetString()).IsEqualTo("");
        await Assert.That(stored.RootElement.GetProperty("extra").GetString()).IsEqualTo("kept");
    }

    [Test]
    public async Task SameNamedCustomFieldsAndLongMapItemsRetainTheirOwnContracts()
    {
        var engine = Create("""
            {"documentation":"","groups":{"gs":{"singular":"g","attributes":{
              "format":"string","body":{"type":"object","attributes":{
                "name":"string","format":"string","documentation":"url","icon":"url"}}}}}}
            """);
        var text = new string('x', 8192);
        var metadata = new JsonObject
        {
            ["description"] = "",
            ["format"] = "",
            ["labels"] = new JsonObject { ["name"] = "", ["long.value"] = text },
            ["body"] = new JsonObject { ["name"] = "", ["format"] = "", ["documentation"] = "", ["icon"] = "" }
        };
        await Send(engine, RegistryAction.Replace, "/gs/g", metadata.ToJsonString());
        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;

        await Assert.That(stored.GetProperty("description").GetString()).IsEqualTo("");
        await Assert.That(stored.GetProperty("format").GetString()).IsEqualTo("");
        await Assert.That(stored.GetProperty("labels").GetProperty("name").GetString()).IsEqualTo("");
        await Assert.That(stored.GetProperty("labels").GetProperty("long.value").GetString()).IsEqualTo(text);
        foreach (var name in new[] { "name", "format", "documentation", "icon" })
        {
            await Assert.That(stored.GetProperty("body").GetProperty(name).GetString()).IsEqualTo("");
        }
    }

    [Test]
    [Arguments("name", 0)]
    [Arguments("description", 4086)]
    public async Task InvalidRuntimeDefaultsRejectWithoutPublishingGeneratedEntities(string name, int length)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create("{\"groups\":{\"gs\":{\"singular\":\"g\",\"attributes\":{\"" + name +
            "\":{\"type\":\"string\",\"required\":true,\"default\":\"" + new string('x', length) + "\"}}}}}", store);
        var before = (await Send(engine, RegistryAction.Read, "/")).Metadata!;
        using var beforeSnapshot = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/gs/g", "{}"), "invalid_attribute");

        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before.RootElement.GetRawText());
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    public async Task RetainedConditionalPatchAppliesTheScalarLimitWithoutLosingContext()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create("""
            {"groups":{"gs":{"singular":"g","attributes":{
              "kind":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}}
            }}}}
            """, store);
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":"before"}""");
        var text = new string('x', 4091);
        var accepted = await Send(engine, RegistryAction.Patch, "/gs/g", Text("extra", text));
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("extra").GetString()).IsEqualTo(text);
        using var beforeSnapshot = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/gs/g", Text("extra", text + "x")), "invalid_attribute");

        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!;
        await Assert.That(stored.RootElement.GetRawText()).IsEqualTo(accepted.Metadata.RootElement.GetRawText());
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    public async Task InvalidNestedScalarRollsBackAllSiblingCollectionWrites()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(ContractModel, store);
        var before = (await Send(engine, RegistryAction.Read, "/")).Metadata!;
        using var beforeSnapshot = await store.ReadSnapshotAsync();
        var input = "{\"gs\":{\"good\":{\"description\":\"valid\"},\"bad\":{\"description\":\"" +
            new string('x', 4086) + "\"}}}";

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/", input), "invalid_attribute");

        var after = (await Send(engine, RegistryAction.Read, "/")).Metadata!;
        await Assert.That(after.RootElement.GetRawText()).IsEqualTo(before.RootElement.GetRawText());
        await Assert.That(after.RootElement.GetProperty("gscount").GetInt32()).IsEqualTo(0);
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    private static string Text(string name, string text) => new JsonObject { [name] = text }.ToJsonString();
}
