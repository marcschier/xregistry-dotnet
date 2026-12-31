// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class SchemaRegistryDomainTests
{
    [Test]
    public async Task SchemaMetaCanNameAReplacementWithoutChangingTheDefaultVersion()
    {
        var engine = SchemaEngine();
        const string path = "/schemagroups/g/schemas/s";
        await Send(engine, RegistryAction.Replace, path + "$details",
            """{"format":"JsonSchema/draft-07","schema":{"type":"string"}}""");
        await Send(engine, RegistryAction.Patch, path + "/meta",
            """{"deprecated":{"alternative":"https://registry.example/catalog/schemagroups/g/schemas/next"}}""");
        var meta = (await Send(engine, RegistryAction.Read, path + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("deprecated").GetProperty("alternative").GetString())
            .IsEqualTo("https://registry.example/catalog/schemagroups/g/schemas/next");
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("1");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SchemaFormatIsRequiredOnCreationAndCannotBeRemovedFromAnExistingVersion(bool exactVersion)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = SchemaEngine(persistence);
        var path = "/schemagroups/g/schemas/s" + (exactVersion ? "/versions/1" : "") + "$details";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path,
            """{"schema":{"type":"string"}}"""), "required_attribute_missing");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
            .GetProperty("schemagroupscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, path,
            """{"format":"JsonSchema/draft-07","schema":{"type":"string"}}""");
        using var before = await persistence.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path,
            """{"format":null}"""), "invalid_attribute");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("format").GetString()).IsEqualTo("JsonSchema/draft-07");
        await Assert.That(retained.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        var stored = await Send(engine, RegistryAction.Read, path[..^8]);
        using var content = stored.Document!.OpenRead();
        using var reader = new StreamReader(content, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("""{"type":"string"}""");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    public async Task SchemaCustomFormatNamesRemainAuthoredAndUncheckedWithoutAnInventedPolicy()
    {
        var engine = SchemaEngine();
        const string document = "caller-owned custom schema text";
        var created = await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/custom$details", """
            {"format":"VendorSchema/2026","contenttype":"text/plain","schema":"caller-owned custom schema text"}
            """);
        await Assert.That(created.Metadata!.RootElement.GetProperty("format").GetString()).IsEqualTo("VendorSchema/2026");
        await Assert.That(created.Metadata.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(created.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!)
            .Contains("format.unsupported");
        var stored = await Send(engine, RegistryAction.Read, "/schemagroups/g/schemas/custom/versions/1");
        using var content = stored.Document!.OpenRead();
        using var reader = new StreamReader(content, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(document);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    public async Task PackagedSchemaGroupUsesTheDeclaredNamesAndOnlyAcceptsStringFormats()
    {
        var engine = SchemaEngine();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/schemagroups/invalid",
            """{"format":42}"""), "invalid_attribute");
        var created = await Send(engine, RegistryAction.Replace, "/schemagroups/group",
            """{"format":"JsonSchema/draft-07"}""");
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        var groups = (await Send(engine, RegistryAction.Read, "/schemagroups")).Metadata!.RootElement;
        var group = groups.GetProperty("group");
        await Assert.That(group.GetProperty("schemagroupid").GetString()).IsEqualTo("group");
        await Assert.That(group.GetProperty("format").GetString()).IsEqualTo("JsonSchema/draft-07");
        await Assert.That(groups.EnumerateObject().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task PackagedSchemaModelAllowsDifferentFormatsWithinAnUnconstrainedGroup()
    {
        var engine = SchemaEngine();
        var json = await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/json$details",
            """{"format":"JsonSchema/draft-07","schema":{"type":"string"}}""");
        const string proto = "syntax = \"proto3\"; message Event { string name = 1; }";
        var protobuf = await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/proto$details",
            """{"format":"Protobuf/3","contenttype":"text/plain","schema":"syntax = \"proto3\"; message Event { string name = 1; }"}""");
        await Assert.That(json.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(protobuf.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        var group = (await Send(engine, RegistryAction.Read, "/schemagroups/g")).Metadata!.RootElement;
        await Assert.That(group.GetProperty("schemascount").GetInt32()).IsEqualTo(2);
        await Assert.That(group.TryGetProperty("format", out _)).IsFalse();
        var document = await Send(engine, RegistryAction.Read, "/schemagroups/g/schemas/proto");
        using var content = document.Document!.OpenRead();
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy);
        await Assert.That(Encoding.UTF8.GetString(copy.ToArray())).IsEqualTo(proto);
        await Assert.That(document.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
    }

    [Test]
    public async Task PackagedSchemaModelRejectsAnOrphanSchemaWithoutPublishingIt()
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = SchemaEngine(persistence);
        const string schema = """{"format":"JsonSchema/draft-07","schema":{"type":"string"}}""";
        using var before = await persistence.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/schemas/s", schema), "unknown_group_type");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/schemas/s"), "unknown_group_type");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);

        const string nested = "/schemagroups/g/schemas/s";
        await Send(engine, RegistryAction.Replace, nested + "$details", schema);
        var stored = await Send(engine, RegistryAction.Read, nested + "$details");
        await Assert.That(stored.Metadata!.RootElement.GetProperty("xid").GetString()).IsEqualTo(nested);
    }

    [Test]
    public async Task SchemaGroupFormatAndInstanceDefaultConstrainEverySchemaWithoutPartialPublication()
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = SchemaEngine(persistence);
        await Send(engine, RegistryAction.Replace, "/schemagroups/g", """
            {"format":"JsonSchema/draft-07","constraints":{"schemas.format":{"default":"JsonSchema/draft-07"}}}
            """);
        var created = await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/s$details",
            """{"schema":{"type":"string"}}""");
        await Assert.That(created.Metadata!.RootElement.GetProperty("format").GetString()).IsEqualTo("JsonSchema/draft-07");
        await Assert.That(created.Metadata.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var before = await persistence.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/schemagroups/g/schemas/s$details",
            """{"format":"Avro/1.11.0","schema":"string"}"""), "constraint_failure");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/schemagroups/g",
            """{"format":"Avro/1.11.0"}"""), "constraint_failure");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var schema = (await Send(engine, RegistryAction.Read, "/schemagroups/g/schemas/s$details")).Metadata!.RootElement;
        await Assert.That(schema.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(schema.GetProperty("format").GetString()).IsEqualTo("JsonSchema/draft-07");
        await Assert.That((await Send(engine, RegistryAction.Read, "/schemagroups/g")).Metadata!.RootElement
            .GetProperty("format").GetString()).IsEqualTo("JsonSchema/draft-07");
    }

    [Test]
    public async Task SchemaVersionsUseTheDefaultMonotonicAlgorithmAcrossTheDecimalWidthBoundary()
    {
        var engine = SchemaEngine();
        for (var number = 1; number <= 11; number++)
        {
            var result = await Send(engine, number == 1 ? RegistryAction.Replace : RegistryAction.Post,
                "/schemagroups/g/schemas/com.example.event.v1$details",
                """{"format":"Avro/1.11.0","schema":"string"}""");
            await Assert.That(result.Metadata!.RootElement.GetProperty("versionid").GetString())
                .IsEqualTo(number.ToString(CultureInfo.InvariantCulture));
            await Assert.That(result.Metadata.RootElement.GetProperty("ancestorid").GetString())
                .IsEqualTo(Math.Max(1, number - 1).ToString(CultureInfo.InvariantCulture));
        }
        var current = (await Send(engine, RegistryAction.Read, "/schemagroups/g/schemas/com.example.event.v1$details")).Metadata!.RootElement;
        await Assert.That(current.GetProperty("versionid").GetString()).IsEqualTo("11");
        await Assert.That(current.GetProperty("versionscount").GetInt32()).IsEqualTo(11);
        await Send(engine, RegistryAction.Delete, "/schemagroups/g/schemas/com.example.event.v1/versions/11");
        var retained = (await Send(engine, RegistryAction.Read, "/schemagroups/g/schemas/com.example.event.v1$details")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("versionid").GetString()).IsEqualTo("10");
        var next = await Send(engine, RegistryAction.Post, "/schemagroups/g/schemas/com.example.event.v1$details",
            """{"format":"Avro/1.11.0","schema":"string"}""");
        await Assert.That(next.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("12");
    }

    [Test]
    public async Task DisabledSchemaExtensionsRejectTheWholeWriteWithoutInspectingOpaqueValues()
    {
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "schema-domain",
            PublicRoot = new("https://registry.example/schema"),
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.Schema),
            IsExtensionDisabled = static (_, pointer) => pointer == "/disabledfeature"
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        const string group = "/schemagroups/g";
        const string schema = group + "/schemas/s$details";
        await Send(engine, RegistryAction.Replace, group, """
            {"vendor":{"disabledfeature":false},"schemas":{"s":{"format":"JsonSchema/draft-07",
             "schema":{"type":"string"},"vendor":{"disabledfeature":7}}}}
            """);
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, group,
            """{"disabledfeature":true,"schemas":{"s":{"description":"changed"}}}"""), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, schema,
            """{"disabledfeature":false,"description":"changed"}"""), "invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var reopened = new RegistryEngine(options, store, new PermitPolicy());
        var parent = (await Send(reopened, RegistryAction.Read, group)).Metadata!.RootElement;
        var child = (await Send(reopened, RegistryAction.Read, schema)).Metadata!.RootElement;
        await Assert.That(parent.GetProperty("vendor").GetProperty("disabledfeature").GetBoolean()).IsFalse();
        await Assert.That(child.GetProperty("vendor").GetProperty("disabledfeature").GetInt32()).IsEqualTo(7);
        await Assert.That(child.TryGetProperty("description", out _)).IsFalse();
        await Assert.That((await reopened.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    public async Task SchemaWildcardExtensionsRoundTripWithoutRewritingExactValuesOrDocumentBytes()
    {
        var engine = SchemaEngine();
        await Send(engine, RegistryAction.Replace, "/schemagroups/g",
            """{"vendor":{"sequence":184467440737095516160001,"enabled":false}}""");
        await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/s$details", """
            {"format":"JsonSchema/draft-07","schema":{"type":"string"},
             "vendor":{"sequence":184467440737095516160001,"values":[false,"",{"name":"preserved"}]}}
            """);
        await Send(engine, RegistryAction.Patch, "/schemagroups/g/schemas/s$details", """{"description":"metadata only"}""");
        var metadata = (await Send(engine, RegistryAction.Read, "/schemagroups/g/schemas/s$details")).Metadata!.RootElement;
        await Assert.That(metadata.GetProperty("vendor").GetProperty("sequence").GetRawText()).IsEqualTo("184467440737095516160001");
        await Assert.That(metadata.GetProperty("vendor").GetProperty("values")[0].GetBoolean()).IsFalse();
        await Assert.That(metadata.GetProperty("vendor").GetProperty("values")[1].GetString()).IsEqualTo("");
        await Assert.That(metadata.GetProperty("vendor").GetProperty("values")[2].GetProperty("name").GetString()).IsEqualTo("preserved");
        var group = (await Send(engine, RegistryAction.Read, "/schemagroups/g")).Metadata!.RootElement
            .GetProperty("vendor");
        await Assert.That(group.GetProperty("sequence").GetRawText()).IsEqualTo("184467440737095516160001");
        await Assert.That(group.GetProperty("enabled").GetBoolean()).IsFalse();
        var document = await Send(engine, RegistryAction.Read, "/schemagroups/g/schemas/s");
        using var content = document.Document!.OpenRead();
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy);
        await Assert.That(Encoding.UTF8.GetString(copy.ToArray())).IsEqualTo("""{"type":"string"}""");
    }

    [Test]
    public async Task BreakingSchemaEvolutionRequiresADifferentResourceUnderTheDeclaredPolicy()
    {
        var engine = SchemaEngine();
        await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/event.v1$details", """
            {"format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"forward"}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/schemagroups/g/schemas/event.v1$details",
            """{"format":"Avro/1.11.0","schema":"long"}"""), "compatibility_violation");
        var replacement = await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/event.v2$details", """
            {"format":"Avro/1.11.0","schema":"long","meta":{"compatibility":"forward"}}
            """);
        await Assert.That(replacement.Metadata!.RootElement.GetProperty("schemaid").GetString()).IsEqualTo("event.v2");
        await Assert.That(replacement.Metadata.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(replacement.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var original = (await Send(engine, RegistryAction.Read, "/schemagroups/g/schemas/event.v1$details")).Metadata!.RootElement;
        await Assert.That(original.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(original.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That((await Send(engine, RegistryAction.Read, "/schemagroups/g")).Metadata!.RootElement
            .GetProperty("schemascount").GetInt32()).IsEqualTo(2);
    }

    private static RegistryEngine SchemaEngine(IRegistryPersistence? persistence = null) => new(new()
    {
        RegistryId = "schema-domain",
        PublicRoot = new Uri("https://registry.example/schema"),
        Model = BuiltInRegistryModels.Compile(RegistryModelKind.Schema),
        ResourceValidator = new BuiltInRegistryResourceValidator()
    }, persistence ?? new InMemoryRegistryPersistence(), new PermitPolicy());
}
