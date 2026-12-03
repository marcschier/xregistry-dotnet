// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class ConstraintIntegrationTests
{
    private const string ConstrainedModel = """
        {"groups":{"teams":{"singular":"team","attributes":{"color":"string"},
          "constraints":{"notes.color":{"equals":"color"}},
          "resources":{"notes":{"singular":"note","hasdocument":false,"attributes":{
            "color":{"type":"string","enum":["red","blue"]},
            "shared":{"type":"integer","matchversions":true},
            "settings":{"type":"object","attributes":{"enabled":{"type":"boolean","required":true,"default":true}}},
            "*":{"type":"string"}
          }}}}}}
        """;

    [Test]
    public async Task ConstraintsAndMatchVersionsAreEnforcedAcrossAllVersions()
    {
        var engine = Create(ConstrainedModel);
        await Send(engine, RegistryAction.Replace, "/teams/g", """{"color":"red"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"color":"red","shared":1,"other":"allowed"}""");
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"color":"blue","shared":1}"""), "constraint_failure");
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"color":"red","shared":2}"""), "mismatched_version_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"color":"red"}"""), "mismatched_version_attribute");
        var second = await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"color":"red","shared":1.0}""");
        await Assert.That(second.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");

        const string absent = "/teams/g/notes/absent";
        await Send(engine, RegistryAction.Replace, absent, """{"color":"red"}""");
        await Send(engine, RegistryAction.Post, absent, """{"color":"red"}""");
        var versions = absent + "/versions";
        var before = (await Send(engine, RegistryAction.Read, versions)).Metadata!.RootElement;
        await Assert.That(before.EnumerateObject().Count()).IsEqualTo(2);
        foreach (var member in before.EnumerateObject())
        {
            await Assert.That(member.Value.TryGetProperty("shared", out _)).IsFalse();
        }
        await ExpectCode(() => Send(engine, RegistryAction.Patch, versions + "/2", """{"shared":1}"""),
            "mismatched_version_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, versions)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before.GetRawText());

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g", """{"color":"blue"}"""), "constraint_failure");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetProperty("color").GetString()).IsEqualTo("red");
    }

    [Test]
    [Arguments("""{"default":"blue"}""", "blue")]
    [Arguments("""{"enum":[]}""", "red")]
    public async Task GroupTypeDefaultsApplyToEveryInstanceAndEmptyEnumsPreserveAttributeLimits(
        string constraint, string defaultColor)
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","constraints":{"notes.color":CONSTRAINT},
              "resources":{"notes":{"singular":"note","hasdocument":false,"attributes":{
                "color":{"type":"string","enum":["red","blue"],"strict":true,"required":true,"default":"red"}
              }}}}}}
            """.Replace("CONSTRAINT", constraint, StringComparison.Ordinal));
        foreach (var group in new[] { "a", "b" })
        {
            var path = $"/teams/{group}/notes/n";
            var created = await Send(engine, RegistryAction.Replace, path, "{}");
            await Assert.That(created.Metadata!.RootElement.GetProperty("color").GetString()).IsEqualTo(defaultColor);
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, """{"color":"green"}"""), "invalid_attribute");
        }
    }

    [Test]
    public async Task GroupEnumRestrictsAnOtherwiseOpenAttributeEnum()
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","constraints":{"notes.color":{"enum":["green"]}},
              "resources":{"notes":{"singular":"note","hasdocument":false,"attributes":{
                "color":{"type":"string","enum":["red","blue"],"strict":false}
              }}}}}}
            """);
        const string path = "/teams/g/notes/n";
        var created = await Send(engine, RegistryAction.Replace, path, """{"color":"green"}""");
        await Assert.That(created.Metadata!.RootElement.GetProperty("color").GetString()).IsEqualTo("green");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path, """{"color":"red"}"""), "constraint_failure");
        var retained = await Send(engine, RegistryAction.Read, path);
        await Assert.That(retained.Metadata!.RootElement.GetProperty("color").GetString()).IsEqualTo("green");
    }

    [Test]
    public async Task GroupInstanceConstraintsApplyDefaultsAndCannotWidenTheModel()
    {
        var engine = Create(ConstrainedModel);
        await Send(engine, RegistryAction.Replace, "/teams/g", """
            {"color":"red","constraints":{"notes.color":{"enum":["red"],"default":"red"}}}
            """);
        var result = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        await Assert.That(result.Metadata!.RootElement.GetProperty("color").GetString()).IsEqualTo("red");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g", """
            {"constraints":{"notes.color":{"enum":["not-in-model"]}}}
            """), "invalid_attribute");
        var group = await Send(engine, RegistryAction.Read, "/teams/g");
        await Assert.That(group.Metadata!.RootElement.GetProperty("constraints").GetProperty("notes.color").GetProperty("enum")[0].GetString()).IsEqualTo("red");
    }
}
