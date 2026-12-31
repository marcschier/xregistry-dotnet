// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class RegistryConditionalPatchTests
{
    [Test]
    public async Task PatchUsesRetainedDiscriminatorForConditionalSibling()
    {
        var engine = Create("""
            {"groups":{"gs":{"singular":"g","attributes":{
              "kind":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":{"type":"integer"}}}}}
            }}}}
            """);
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":1}""");

        var patched = await Send(engine, RegistryAction.Patch, "/gs/g", """{"extra":2}""");
        await Assert.That(patched.Metadata!.RootElement.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(patched.Metadata.RootElement.GetProperty("extra").GetInt32()).IsEqualTo(2);

        var stored = await Send(engine, RegistryAction.Read, "/gs/g");
        await Assert.That(stored.Metadata!.RootElement.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(stored.Metadata.RootElement.GetProperty("extra").GetInt32()).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ActivatingBothConditionalDefinitionsRejectsTheWriteWithoutChangingState(bool reverse)
    {
        var engine = Create("""
            {"groups":{"gs":{"singular":"g","attributes":{
              "first":{"type":"string","ifvalues":{"on":{"siblingattributes":{"reading":"integer"}}}},
              "second":{"type":"string","ifvalues":{"on":{"siblingattributes":{"reading":"integer"}}}}
            }}}}
            """);
        const string path = "/gs/g";
        await Send(engine, RegistryAction.Replace, path,
            reverse ? """{"second":"on","reading":1}""" : """{"first":"on","reading":1}""");
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path,
            reverse ? """{"first":"on","reading":2}""" : """{"second":"on","reading":2}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
    }

    [Test]
    public async Task PatchResolvesChainedConditionalSiblingsFromRetainedDiscriminators()
    {
        var engine = Create("""
            {
              "groups":{"gs":{"singular":"g","attributes":{
                "kind":{"type":"string","ifvalues":{"on":{"siblingattributes":{
                  "phase":{"type":"string","ifvalues":{"ready":{"siblingattributes":{"extra":"integer"}}}}
                }}}}
              }}}
            }
            """);
        const string path = "/gs/g";
        await Send(engine, RegistryAction.Replace, path, """{"kind":"on","phase":"ready","extra":1}""");

        await Send(engine, RegistryAction.Patch, path, """{"extra":2}""");
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(before.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(before.GetProperty("phase").GetString()).IsEqualTo("ready");
        await Assert.That(before.GetProperty("extra").GetInt32()).IsEqualTo(2);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path, """{"extra":"invalid"}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before.GetRawText());
    }

    [Test]
    [Arguments("null")]
    [Arguments("\"not an integer\"")]
    [Arguments("""{"malformed":true}""")]
    public async Task PatchIgnoresMalformedRetainedConditionalReadonlySibling(string value)
    {
        var engine = ConditionalGroup("""{"type":"integer","readonly":true,"required":true,"default":1}""");
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on"}""");

        await Send(engine, RegistryAction.Patch, "/gs/g", "{\"extra\":" + value + "}");

        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(stored.GetProperty("extra").GetInt32()).IsEqualTo(1);
    }

    [Test]
    [Arguments("\"off\"")]
    [Arguments("null")]
    [Arguments("""{"malformed":true}""")]
    public async Task ReadonlyDiscriminatorUsesServerValueInsteadOfSubmittedValue(string value)
    {
        var engine = Create("""
            {"groups":{"gs":{"singular":"g","attributes":{
              "kind":{"type":"string","readonly":true,"required":true,"default":"on","ifvalues":{
                "on":{"siblingattributes":{"extra":{"type":"integer","required":true,"default":1}}}
              }}
            }}}}
            """);
        await Send(engine, RegistryAction.Replace, "/gs/g", "{}");

        await Send(engine, RegistryAction.Patch, "/gs/g", "{\"kind\":" + value + ",\"extra\":2}");

        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(stored.GetProperty("extra").GetInt32()).IsEqualTo(2);
    }

    [Test]
    public async Task ConditionalDefaultPreservesOmittedValueAndResetsExplicitNull()
    {
        var engine = ConditionalGroup("""{"type":"integer","required":true,"default":5}""");
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":9}""");

        var omitted = await Send(engine, RegistryAction.Patch, "/gs/g", "{}");
        await Assert.That(omitted.Metadata!.RootElement.GetProperty("extra").GetInt32()).IsEqualTo(9);
        await Send(engine, RegistryAction.Patch, "/gs/g", """{"extra":null}""");
        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(stored.GetProperty("extra").GetInt32()).IsEqualTo(5);
    }

    [Test]
    public async Task OptionalConditionalNullDeletesWhileOmissionPreservesTheStoredValue()
    {
        var engine = ConditionalGroup("""{"type":"integer"}""");
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":1}""");

        var omitted = await Send(engine, RegistryAction.Patch, "/gs/g", "{}");
        await Assert.That(omitted.Metadata!.RootElement.GetProperty("extra").GetInt32()).IsEqualTo(1);
        var deleted = await Send(engine, RegistryAction.Patch, "/gs/g", """{"extra":null}""");
        await Assert.That(deleted.Metadata!.RootElement.TryGetProperty("extra", out _)).IsFalse();

        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(stored.TryGetProperty("extra", out _)).IsFalse();
    }

    [Test]
    public async Task ExplicitNullDeletionOfRequiredConditionalValueRemainsInvalidAttribute()
    {
        var engine = ConditionalGroup("""{"type":"integer","required":true}""");
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":1}""");

        await RejectPatch(engine, """{"extra":null}""", "invalid_attribute");
    }

    [Test]
    public async Task ActivatingConditionalRequiredValueStillRequiresCompleteValidation()
    {
        var engine = ConditionalGroup("""{"type":"integer","required":true}""");
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"off"}""");

        await RejectPatch(engine, """{"kind":"on"}""", "required_attribute_missing");
    }

    [Test]
    public async Task DeactivatingBranchStillValidatesTheRetainedSiblingBeforePublication()
    {
        var engine = ConditionalGroup("""{"type":"integer"}""");
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":1}""");

        await RejectPatch(engine, """{"kind":"off"}""", "unknown_attribute");
    }

    [Test]
    public async Task ChangedDiscriminatorSelectsSubmittedBranchInsteadOfRetainedBranch()
    {
        var engine = TwoBranchGroup();
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":1}""");

        await RejectPatch(engine, """{"kind":"off","extra":2}""", "invalid_attribute");
        await Send(engine, RegistryAction.Patch, "/gs/g", """{"kind":"off","extra":"changed"}""");

        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("kind").GetString()).IsEqualTo("off");
        await Assert.That(stored.GetProperty("extra").GetString()).IsEqualTo("changed");
    }

    [Test]
    public async Task NullDiscriminatorUsesItsDefaultInsteadOfItsRetainedValue()
    {
        var engine = TwoBranchGroup();
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"off","extra":"old"}""");

        await Send(engine, RegistryAction.Patch, "/gs/g", """{"kind":null,"extra":2}""");

        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(stored.GetProperty("extra").GetInt32()).IsEqualTo(2);
    }

    [Test]
    public async Task NullDiscriminatorWithoutDefaultDoesNotActivateRetainedBranch()
    {
        var engine = ConditionalGroup("""{"type":"integer"}""");
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":1}""");

        await RejectPatch(engine, """{"kind":null,"extra":2}""", "unknown_attribute");
    }

    [Test]
    public async Task SubmittedNestedObjectReplacesRatherThanBorrowsRetainedDiscriminator()
    {
        var engine = ConditionalGroup("""
            {"type":"object","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"value":{"type":"integer"}}}}}
            }}
            """);
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":{"mode":"on","value":1}}""");

        await RejectPatch(engine, """{"extra":{"value":2}}""", "unknown_attribute");
        await Send(engine, RegistryAction.Patch, "/gs/g", """{"extra":{"mode":"off"}}""");

        var stored = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(stored.GetProperty("extra").GetProperty("mode").GetString()).IsEqualTo("off");
        await Assert.That(stored.GetProperty("extra").TryGetProperty("value", out _)).IsFalse();
    }

    [Test]
    [Arguments("""{"other":2}""", "unknown_attribute")]
    [Arguments("""{"extra":"wrong type"}""", "invalid_attribute")]
    [Arguments("""{"epoch":999,"extra":2}""", "mismatched_epoch")]
    [Arguments("""{"gid":"other","extra":2}""", "mismatched_id")]
    public async Task RetainedContextDoesNotBypassModelOrIdentityGuards(string patch, string code)
    {
        var engine = ConditionalGroup("""{"type":"integer"}""");
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":1}""");

        await RejectPatch(engine, patch, code);
    }

    [Test]
    [Arguments(RegistryAction.Replace)]
    [Arguments(RegistryAction.Patch)]
    public async Task ImmutableAssignmentsAreIgnoredBeforeTypeAndTimestampValidation(RegistryAction action)
    {
        var engine = Create("""
            {"groups":{"gs":{"singular":"g","attributes":{"name":{"immutable":true},"createdat":{"immutable":true}}}}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/gs/g", """{"name":42}"""), "invalid_attribute");
        var original = await Send(engine, RegistryAction.Replace, "/gs/g", """{"name":"kept","createdat":"2024-01-01T00:00:00Z"}""");
        var updated = await Send(engine, action, "/gs/g", """{"name":{},"createdat":false,"description":"new"}""");
        var entity = updated.Metadata!.RootElement;
        await Assert.That(entity.GetProperty("name").GetString()).IsEqualTo("kept");
        await Assert.That(entity.GetProperty("createdat").GetString()).IsEqualTo("2024-01-01T00:00:00Z");
        await Assert.That(entity.GetProperty("description").GetString()).IsEqualTo("new");
        await Assert.That(entity.GetProperty("epoch").GetInt32()).IsEqualTo(original.Metadata!.RootElement.GetProperty("epoch").GetInt32() + 1);
    }

    [Test]
    public async Task ImmutableValuesIgnorePatchAndReplaceChangesAfterTheyAreSet()
    {
        var engine = Create("""
            {"groups":{"gs":{"singular":"g","attributes":{
              "name":{"immutable":true},
              "kind":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":{"type":"integer"}}}}}
            }}}}
            """);
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"name":"original","kind":"on","extra":1}""");

        var patched = await Send(engine, RegistryAction.Patch, "/gs/g", """{"name":"changed","extra":2}""");
        await Assert.That(patched.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("original");
        await Assert.That(patched.Metadata.RootElement.GetProperty("extra").GetInt32()).IsEqualTo(2);

        var replaced = await Send(engine, RegistryAction.Replace, "/gs/g", """{"kind":"on","extra":3}""");
        await Assert.That(replaced.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("original");
        await Assert.That(replaced.Metadata.RootElement.GetProperty("extra").GetInt32()).IsEqualTo(3);

        var deleted = await Send(engine, RegistryAction.Patch, "/gs/g", """{"name":null,"extra":4}""");
        await Assert.That(deleted.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("original");
        await Assert.That(deleted.Metadata.RootElement.GetProperty("extra").GetInt32()).IsEqualTo(4);
    }

    private static RegistryEngine ConditionalGroup(string extra) => Create(
        "{\"groups\":{\"gs\":{\"singular\":\"g\",\"attributes\":{\"kind\":{\"type\":\"string\",\"ifvalues\":" +
        "{\"on\":{\"siblingattributes\":{\"extra\":" + extra + "}}}}}}}}");

    private static RegistryEngine TwoBranchGroup() => Create("""
        {"groups":{"gs":{"singular":"g","attributes":{
          "kind":{"type":"string","required":true,"default":"on","ifvalues":{
            "on":{"siblingattributes":{"extra":{"type":"integer"}}},
            "off":{"siblingattributes":{"extra":{"type":"string"}}}
          }}
        }}}}
        """);

    private static async Task RejectPatch(RegistryEngine engine, string patch, string code)
    {
        var before = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/gs/g", patch), code);

        await Assert.That((await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }
}
