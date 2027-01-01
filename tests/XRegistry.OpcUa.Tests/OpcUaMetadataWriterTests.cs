// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa.Server;
using XRegistry.Server;

namespace XRegistry.OpcUa.Tests;

public class OpcUaMetadataWriterTests
{
    private const string Group = "/teams/g";
    private const string Note = Group + "/notes/a";

    [Test]
    public async Task MetadataImportRejectsUnprojectableLabelsAndKeepsTypedExtensionsSeparate()
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, """
            {"labels":{"k":""},"payload":{"count":1,"enabled":false},
             "vendor":{"sequence":[null,false,12345678901234567890.123456789],"empty":{}}}
            """);
        var changed = await fixture.ChangeAsync(Group,
            [new([new("labels"), new("other")], false, RegistryJson.Parse("\"text\""))]);
        await Assert.That(changed.StatusCode).IsEqualTo(StatusCodes.Good);
        foreach (var key in new[] { "", "control\u0080", new string('x', 513) })
        {
            var labels = new System.Text.Json.Nodes.JsonObject { [key] = "value" };
            await fixture.RejectAsync(Group, """{"notes":{"a":{"labels":""" + labels.ToJsonString() + "}}}",
                StatusCodes.BadInvalidArgument);
        }
        await fixture.RejectAsync(Group, """{"labels":{"k":1}}""", StatusCodes.BadInvalidArgument);
        var stored = await fixture.ReadAsync(Group);
        var labelsAfter = stored.GetProperty("labels");
        await Assert.That(labelsAfter.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(labelsAfter.GetProperty("k").GetString()).IsEqualTo("");
        await Assert.That(labelsAfter.GetProperty("other").GetString()).IsEqualTo("text");
        var vendor = stored.GetProperty("vendor");
        await Assert.That(vendor.GetProperty("sequence").GetRawText()).IsEqualTo("[null,false,12345678901234567890.123456789]");
        await Assert.That(vendor.GetProperty("empty").EnumerateObject()).IsEmpty();
        await Assert.That(stored.GetProperty("payload").GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(stored.GetProperty("payload").GetProperty("count").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task ChangesCannotCreateAnAbsentTargetOrReplaceMetadataSubtrees()
    {
        var fixture = new Fixture();
        await Assert.That((await fixture.ChangeAsync(Note, [])).StatusCode).IsEqualTo(StatusCodes.BadNodeIdUnknown);
        await fixture.WriteAsync(Note, "{}");
        await fixture.RejectAsync(Note, """{"meta":{"name":"changed"}}""", StatusCodes.BadInvalidArgument);
        await fixture.RejectAsync(Note, """{"versions":{"two":{}}}""", StatusCodes.BadInvalidArgument);
        await Assert.That(await fixture.EpochAsync(Note)).IsZero();
    }

    [Test]
    [Arguments(Group)]
    [Arguments(Note)]
    public async Task OrderedChangesKeepExactNumbersNullsAndArrayPositionsAndAdvanceOnce(string path)
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(path, """{"payload":{"items":[1,2,3],"enabled":false}}""");
        var result = await fixture.ChangeAsync(path, [
            new([new("payload"), new("items"), new(Index: 0)], true),
            new([new("payload"), new("items"), new(Index: 1)], false, RegistryJson.Parse("12345678901234567890.123456789")),
            new([new("payload"), new("nullable")], false, RegistryJson.Parse("null")),
            new([new("payload"), new("empty")], false, RegistryJson.Parse("[]"))
        ]);
        await Assert.That(result.StatusCode).IsEqualTo(StatusCodes.Good);
        var payload = (await fixture.ReadAsync(path)).GetProperty("payload");
        await Assert.That(payload.GetProperty("items").GetArrayLength()).IsEqualTo(2);
        await Assert.That(payload.GetProperty("items")[0].GetInt32()).IsEqualTo(2);
        await Assert.That(payload.GetProperty("items")[1].GetRawText()).IsEqualTo("12345678901234567890.123456789");
        await Assert.That(payload.GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(payload.GetProperty("nullable").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(payload.GetProperty("empty").GetArrayLength()).IsZero();
        await Assert.That(await fixture.EpochAsync(path)).IsEqualTo(1u);
        await Assert.That((await fixture.ChangeAsync(path, [], 2)).StatusCode).IsEqualTo(StatusCodes.BadInvalidState);
        await Assert.That((await fixture.ChangeAsync(path, [], 1)).StatusCode).IsEqualTo(StatusCodes.Good);
        await Assert.That(await fixture.EpochAsync(path)).IsEqualTo(2u);
    }

    [Test]
    public async Task BadChangeRejectsEarlierEditsWithoutInventingParentsOrAdvancingCounters()
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, """{"name":"before","payload":{"items":[1]}}""");
        var generation = await fixture.GenerationAsync();
        var count = await fixture.EventsAsync();
        var one = RegistryJson.Parse("1");
        foreach (var invalid in new OpcUaMetadataChange[]
        {
            new([new("epoch")], false, one),
            new([new("epoch")], true),
            new([new("name")], true, one),
            new([new("missing")], true),
            new([new("payload"), new("missing"), new("child")], false, one),
            new([new("payload"), new("items"), new(Index: -1)], true),
            new([new("payload"), new("items"), new(Index: 1)], false, one),
            new([new("payload"), new("items"), new("0")], true),
            new([new("notes")], false, RegistryJson.Parse("""{"new":{}}""")),
            new([new("name")], false, one)
        })
        {
            var result = await fixture.ChangeAsync(Group, [new([new("name")], false, RegistryJson.Parse("\"after\"")), invalid]);
            await Assert.That(result.StatusCode).IsEqualTo(StatusCodes.BadInvalidArgument);
            await Assert.That(result.Issues.Single()).IsEqualTo(StatusCodes.BadInvalidArgument);
            await Assert.That(await fixture.GenerationAsync()).IsEqualTo(generation);
        }
        await Assert.That((await fixture.ReadAsync(Group)).GetProperty("name").GetString()).IsEqualTo("before");
        await Assert.That(await fixture.EventsAsync()).IsEqualTo(count);
    }

    [Test]
    public async Task RegistryCollectionOperationRejectsOwnerAttributesAndCommitsSiblingsOnce()
    {
        var fixture = new Fixture();
        var before = await fixture.EpochAsync("/");
        await fixture.RejectAsync("/", """{"name":"owner","teams":{"g":{}}}""", StatusCodes.BadInvalidArgument, nested: true);
        await fixture.WriteAsync("/", """{"teams":{"g":{},"h":{}}}""", nested: true);
        var root = await fixture.ReadAsync("/");
        await Assert.That(root.GetProperty("epoch").GetUInt32()).IsEqualTo(before + 1);
        await Assert.That(root.GetProperty("teamscount").GetUInt32()).IsEqualTo(2u);
        await fixture.WriteAsync("/", """{"teams":{"g":{"name":"member"}}}""", nested: true);
        await Assert.That(await fixture.EpochAsync("/")).IsEqualTo(before + 1);
        await Assert.That((await fixture.ReadAsync(Group)).GetProperty("name").GetString()).IsEqualTo("member");
        await fixture.RejectAsync("/", "{}", StatusCodes.BadInvalidArgument);
    }

    [Test]
    public async Task InitialHierarchyRequiresCompleteMetadataAndPublishesAllRolesTogether()
    {
        var fixture = new Fixture();
        await fixture.RejectAsync(Group, """{"docs":{"item":{"versionid":"one","doc":"bytes"}}}""",
            StatusCodes.BadInvalidArgument);
        await fixture.RejectAsync(Group, """
            {"docs":{"item":{"versionid":"one","title":"required","format":"AvroIDL/1.12.0","contenttype":"text/plain","doc":""}}}
            """, StatusCodes.BadInvalidArgument);
        await Assert.That((await fixture.ReadAsync("/")).GetProperty("teamscount").GetUInt32()).IsZero();
        await fixture.WriteAsync(Group, """
            {"docs":{"item":{"versionid":"one","title":"required","format":"AvroIDL/1.12.0","contenttype":"text/plain","doc":"protocol Service { string Get(); }"}}}
            """);
        await Assert.That((await fixture.ReadAsync(Group + "/docs/item$details")).GetProperty("formatvalidated").GetBoolean()).IsTrue();
        foreach (var (target, id, expected) in new[]
        {
            (Group, "teamid", "g"),
            (Group + "/docs/item/meta", "docid", "item"),
            (Group + "/docs/item/versions/one", "versionid", "one")
        })
        {
            var entity = await fixture.ReadAsync(target.EndsWith("/one", StringComparison.Ordinal) ? target + "$details" : target);
            await Assert.That(entity.GetProperty("xid").GetString()).IsEqualTo(target);
            await Assert.That(entity.GetProperty(id).GetString()).IsEqualTo(expected);
            await Assert.That(entity.GetProperty("epoch").GetUInt32()).IsZero();
            await Assert.That(entity.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
            await Assert.That(entity.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
        }
        await fixture.RejectAsync(Group + "/docs/item", "{}", StatusCodes.BadNotSupported);
    }

    [Test]
    public async Task EmptyVersionsMapInResourceDoesNotMeanEmptyCollectionPost()
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, """{"docs":{"item":{"versionid":"first","title":"title","versions":{}}}}""");
        var created = await fixture.ReadAsync(Group + "/docs/item/versions/first$details");
        await Assert.That(created.GetProperty("title").GetString()).IsEqualTo("title");
        await Assert.That(created.GetProperty("epoch").GetUInt32()).IsZero();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VersionsCollectionAndExactUpdatesMaintainIndependentCounters(bool sticky)
    {
        const string resource = Group + "/docs/item";
        const string versions = resource + "/versions";
        const string first = versions + "/first";
        const string second = versions + "/second";
        const string meta = resource + "/meta";
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, "{}");
        await fixture.RejectAsync(versions, "{}", StatusCodes.BadInvalidArgument, nested: true);
        await fixture.RejectAsync(versions, """{"first":{"title":"one"},"second":{}}""",
            StatusCodes.BadInvalidArgument, nested: true);
        await Assert.That((await fixture.ReadAsync(Group)).GetProperty("docscount").GetInt32()).IsZero();
        await fixture.WriteAsync(versions, """{"first":{"title":"one","name":"retained","doc":"first"}}""", nested: true);
        if (sticky)
        {
            var selected = await fixture.ChangeAsync(meta, [new([new("defaultversionid")], false, RegistryJson.Parse("\"first\""))]);
            await Assert.That(selected.StatusCode).IsEqualTo(StatusCodes.Good);
        }
        var initial = await fixture.ReadAsync(meta);
        var original = await fixture.ReadAsync(first + "$details");
        fixture.Now = fixture.Now.AddMinutes(1);
        await fixture.WriteAsync(versions, """{"second":{"title":"two","doc":"second"}}""", nested: true);
        var added = await fixture.ReadAsync(meta);
        await Assert.That(added.GetProperty("epoch").GetUInt32()).IsEqualTo(initial.GetProperty("epoch").GetUInt32() + 1);
        await Assert.That(added.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
        await Assert.That(added.GetProperty("defaultversionid").GetString()).IsEqualTo(sticky ? "first" : "second");
        await Assert.That((await fixture.ReadAsync(first + "$details")).GetProperty("epoch").GetUInt32())
            .IsEqualTo(original.GetProperty("epoch").GetUInt32());
        fixture.Now = fixture.Now.AddMinutes(1);
        var change = await fixture.ChangeAsync(first, [new([new("title")], false, RegistryJson.Parse("\"changed\""))]);
        await Assert.That(change.StatusCode).IsEqualTo(StatusCodes.Good);
        var updated = await fixture.ReadAsync(first + "$details");
        await Assert.That(updated.GetProperty("name").GetString()).IsEqualTo("retained");
        await Assert.That(updated.GetProperty("title").GetString()).IsEqualTo("changed");
        await Assert.That(updated.GetProperty("epoch").GetUInt32()).IsEqualTo(original.GetProperty("epoch").GetUInt32() + 1);
        await Assert.That(updated.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
        await fixture.RejectAsync(first, """{"title":"stale"}""", StatusCodes.BadInvalidState, expected: 99);
        await fixture.WriteAsync(first, """{"title":"replaced"}""", expected: updated.GetProperty("epoch").GetUInt32());
        var replaced = await fixture.ReadAsync(first + "$details");
        await Assert.That(replaced.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(replaced.GetProperty("title").GetString()).IsEqualTo("replaced");
        var final = await fixture.ReadAsync(meta);
        await Assert.That(final.GetProperty("epoch").GetUInt32()).IsEqualTo(added.GetProperty("epoch").GetUInt32());
        await Assert.That(final.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(added.GetProperty("modifiedat").GetDateTimeOffset());
        await Assert.That((await fixture.ReadAsync(second + "$details")).GetProperty("epoch").GetUInt32()).IsZero();
        var forbidden = await fixture.ChangeAsync(meta, [new([new("readonly")], false, RegistryJson.Parse("true"))]);
        await Assert.That(forbidden.StatusCode).IsEqualTo(StatusCodes.BadInvalidArgument);
        fixture.Now = fixture.Now.AddMinutes(1);
        var next = sticky ? "second" : "first";
        var switched = await fixture.ChangeAsync(meta, [new([new("defaultversionid")], false, RegistryJson.Parse($"\"{next}\""))],
            final.GetProperty("epoch").GetUInt32());
        await Assert.That(switched.StatusCode).IsEqualTo(StatusCodes.Good);
        var after = await fixture.ReadAsync(meta);
        await Assert.That(after.GetProperty("epoch").GetUInt32()).IsEqualTo(final.GetProperty("epoch").GetUInt32() + 1);
        await Assert.That(after.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
        await Assert.That(after.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        var delegated = await fixture.ReadAsync(resource + "$details");
        await Assert.That(delegated.GetProperty("versionid").GetString()).IsEqualTo(next);
        await Assert.That(delegated.GetProperty("xid").GetString()).IsEqualTo(resource);
        await Assert.That((await fixture.ReadAsync(first + "$details")).GetProperty("epoch").GetUInt32())
            .IsEqualTo(replaced.GetProperty("epoch").GetUInt32());
        await Assert.That((await fixture.ReadAsync(second + "$details")).GetProperty("epoch").GetUInt32()).IsZero();
    }

    [Test]
    public async Task AnOverflowingSiblingRejectsTheEntireWriteWithoutUndoingEarlierCommits()
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, """{"notes":{"a":{"name":"original"},"b":{}}}""");
        await fixture.SetEpochAsync(Group + "/notes/b/versions/1", uint.MaxValue);
        await fixture.RejectAsync(Group, """{"notes":{"a":{"name":"lost"},"b":{}}}""", StatusCodes.BadOutOfRange, nested: true);
        await Assert.That((await fixture.ReadAsync(Note)).GetProperty("name").GetString()).IsEqualTo("original");
        await Assert.That(await fixture.EpochAsync(Note)).IsZero();
        await Assert.That(await fixture.EpochAsync(Group + "/notes/b")).IsEqualTo(uint.MaxValue);
        await fixture.SetEpochAsync(Group, uint.MaxValue - 1);
        await fixture.WriteAsync(Group, "{}", expected: uint.MaxValue - 1);
        await Assert.That(await fixture.EpochAsync(Group)).IsEqualTo(uint.MaxValue);
        await fixture.RejectAsync(Group, "{}", StatusCodes.BadOutOfRange, expected: uint.MaxValue);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DomainIgnoreDistinguishesDisabledOptionFromUnsupportedValue(bool enabled)
    {
        var fixture = new Fixture(allowCapabilityUpdates: true);
        await fixture.WriteAsync(Group, """{"name":"original"}""");
        await fixture.ConfigureAsync(enabled ? """{"flags":["ignore"],"ignores":["id"]}""" : """{"flags":["inline"]}""");
        await fixture.RejectAsync(Group, """{"epoch":99,"name":"changed"}""",
            enabled ? StatusCodes.BadInvalidArgument : StatusCodes.BadNotSupported, ignore: true);
        await Assert.That((await fixture.ReadAsync(Group)).GetProperty("name").GetString()).IsEqualTo("original");
        await Assert.That(await fixture.EpochAsync(Group)).IsZero();
    }

    [Test]
    public async Task StandardChangesCannotSilentlyDropAnIgnoredEpoch()
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, """{"name":"original"}""");
        var generation = await fixture.GenerationAsync();
        var result = await fixture.InvokeAsync(new OpcUaMetadataWrite(RegistryPath.Parse(Group), null, 0,
            IgnoreDocumentEpoch: true, Changes: [new([new("name")], true)]));
        await Assert.That(result.StatusCode).IsEqualTo(StatusCodes.BadNotSupported);
        await Assert.That(result.Issues.Single()).IsEqualTo(result.StatusCode);
        await Assert.That(result.Metadata).IsNull();
        await Assert.That(await fixture.GenerationAsync()).IsEqualTo(generation);
        await Assert.That((await fixture.ReadAsync(Group)).GetProperty("name").GetString()).IsEqualTo("original");
    }

    [Test]
    [Arguments(Group)]
    [Arguments(Note)]
    public async Task WriteChecksMethodAndExactDocumentEpochIndependently(string path)
    {
        var fixture = new Fixture();
        await fixture.RejectAsync(path, "{}", StatusCodes.BadInvalidState, expected: 1);
        await fixture.WriteAsync(path, """{"epoch":"ignored on creation","name":"initial"}""");
        await Assert.That(await fixture.EpochAsync(path)).IsZero();
        await fixture.WriteAsync(path, """{"epoch":0}""");
        await fixture.RejectAsync(path, """{"epoch":0}""", StatusCodes.BadInvalidState);
        await fixture.RejectAsync(path, """{"epoch":1.0000000000000000001}""", StatusCodes.BadInvalidArgument);
        await fixture.RejectAsync(path, """{"epoch":4294967296}""", StatusCodes.BadOutOfRange);
        await fixture.RejectAsync(path, """{"epoch":-1}""", StatusCodes.BadInvalidArgument);
        await fixture.RejectAsync(path, """{"epoch":1}""", StatusCodes.BadInvalidState, expected: 2);
        await fixture.RejectAsync(path, """{"epoch":{}}""", StatusCodes.BadInvalidState, expected: 2, ignore: true);
        await fixture.RejectAsync(path, """{"epoch":{},"name":42}""", StatusCodes.BadInvalidArgument, ignore: true);
        await fixture.WriteAsync(path, """{"epoch":1.0}""", expected: 1);
        await fixture.WriteAsync(path, """{"epoch":2e0}""", expected: 2);
        await fixture.WriteAsync(path, """{"epoch":null}""");
        await fixture.WriteAsync(path, """{"epoch":{"opaque":true}}""", expected: 4, ignore: true);
        await Assert.That(await fixture.EpochAsync(path)).IsEqualTo(5u);
    }

    [Test]
    public async Task FailedResultEncodingRaisesCallFailureWithoutPublishingOrInventingSuccess()
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, """{"name":"original"}""");
        var generation = await fixture.GenerationAsync();
        var events = await fixture.EventsAsync();
        var attempts = new List<OpcUaMetadataResult>();
        var failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
            await fixture.Writer.ExecuteAsync(new(RegistryPath.Parse(Group), RegistryJson.Parse("""{"name":42}"""), 0),
                fixture.Caller, result =>
                {
                    attempts.Add(result);
                    return default;
                }, default));
        await Assert.That(failure!.StatusCode).IsEqualTo(StatusCodes.BadEncodingError);
        var rejected = attempts.Single();
        await Assert.That(rejected.StatusCode).IsEqualTo(StatusCodes.BadInvalidArgument);
        await Assert.That(rejected.Issues.Single()).IsEqualTo(rejected.StatusCode);
        await Assert.That(rejected.CoreErrorCode).IsEqualTo("invalid_attribute");
        await Assert.That(rejected.TransactionId).IsNull();
        await Assert.That(rejected.Metadata).IsNull();
        await Assert.That(await fixture.GenerationAsync()).IsEqualTo(generation);
        await Assert.That(await fixture.EventsAsync()).IsEqualTo(events);
    }

    [Test]
    [Arguments(Group)]
    [Arguments(Note)]
    public async Task EncodingFailureCannotPublishPreparedMetadataOrEvents(string path)
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(path, """{"name":"committed"}""");
        var generation = await fixture.GenerationAsync();
        var count = await fixture.EventsAsync();
        var failure = await Assert.ThrowsAsync<RegistryException>(async () =>
            await fixture.Writer.ExecuteAsync(new(RegistryPath.Parse(path), RegistryJson.Parse("""{"name":"lost"}"""), 0),
                fixture.Caller, result => throw new RegistryException(new("byte_limit", path,
                    result.Metadata!.RootElement.GetProperty("name").GetString()!)), default));
        await Assert.That(failure!.Diagnostic.Message).IsEqualTo("lost");
        await Assert.That(await fixture.GenerationAsync()).IsEqualTo(generation);
        await Assert.That(await fixture.EventsAsync()).IsEqualTo(count);
        await Assert.That((await fixture.ReadAsync(path)).GetProperty("name").GetString()).IsEqualTo("committed");
    }

    [Test]
    public async Task NestedWritesTouchTheOwnerOnceOnlyForMembershipAndRejectOwnerEdits()
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, """{"name":"owner"}""");
        fixture.Now = fixture.Now.AddMinutes(1);
        await fixture.WriteAsync(Group, """{"notes":{"a":{},"b":{}}}""", nested: true);
        var parent = await fixture.ReadAsync(Group);
        await Assert.That(parent.GetProperty("epoch").GetUInt32()).IsEqualTo(1u);
        await Assert.That(parent.GetProperty("notescount").GetUInt32()).IsEqualTo(2u);
        await Assert.That(parent.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
        foreach (var child in new[] { Note, Group + "/notes/b" })
        {
            var value = await fixture.ReadAsync(child);
            await Assert.That(value.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
            await Assert.That(value.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
        }
        fixture.Now = fixture.Now.AddMinutes(1);
        await fixture.WriteAsync(Group, """{"notes":{"a":{"name":"updated"}}}""", nested: true);
        await Assert.That(await fixture.EpochAsync(Note)).IsEqualTo(1u);
        await Assert.That(await fixture.EpochAsync(Group)).IsEqualTo(1u);
        await fixture.RejectAsync(Group, """{"name":"other","notes":{"c":{}}}""", StatusCodes.BadInvalidArgument, nested: true);
        await fixture.RejectAsync(Group, """{"notes":{"c":{},"d":{"name":5}}}""", StatusCodes.BadInvalidArgument, nested: true);
        await Assert.That((await fixture.ReadAsync(Group)).GetProperty("name").GetString()).IsEqualTo("owner");
        await fixture.WriteAsync(Group, """{"name":"changed","notes":{"c":{},"d":{}}}""");
        await Assert.That(await fixture.EpochAsync(Group)).IsEqualTo(2u);
        await Assert.That((await fixture.ReadAsync(Group)).GetProperty("notescount").GetUInt32()).IsEqualTo(4u);
    }

    [Test]
    public async Task TimestampsMustRoundTripExactlyButNeedNotBeMonotonic()
    {
        var fixture = new Fixture();
        await fixture.RejectAsync(Group, """{"createdat":"1601-01-01T00:00:00Z"}""", StatusCodes.BadOutOfRange);
        await fixture.RejectAsync(Group, """{"modifiedat":"2020-02-01T00:00:00.12345678Z"}""", StatusCodes.BadOutOfRange);
        await fixture.WriteAsync(Group, """{"createdat":"2030-01-01T00:00:00.0000001Z","modifiedat":"2029-01-01T00:00:00Z"}""");
        var group = await fixture.ReadAsync(Group);
        await Assert.That(group.GetProperty("createdat").GetDateTime().Ticks % TimeSpan.TicksPerSecond).IsEqualTo(1L);
        await Assert.That(group.GetProperty("modifiedat").GetDateTime().Year).IsEqualTo(2029);
        await fixture.WriteAsync(Group, "{}");
        await Assert.That((await fixture.ReadAsync(Group)).GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(fixture.Now);
    }

    [Test]
    public async Task UnreadableTargetsDoNotExposeWhetherTheGuardMatches()
    {
        var fixture = new Fixture();
        await fixture.WriteAsync(Group, "{}");
        fixture.DenyRead = true;
        await fixture.RejectAsync(Group, "{}", StatusCodes.BadUserAccessDenied, expected: 1);
        await fixture.RejectAsync("/teams/missing", "{}", StatusCodes.BadUserAccessDenied, expected: 1);
    }

    private sealed class Fixture : TimeProvider, IRegistryAuthorizationPolicy
    {
        private readonly InMemoryRegistryPersistence _store = new();
        private readonly RegistryEngine _engine;
        internal OpcUaMetadataWriter Writer { get; }
        internal ClaimsPrincipal Caller { get; } = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(56);
        internal bool DenyRead { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;

        internal Fixture(bool allowCapabilityUpdates = false)
        {
            _engine = new RegistryEngine(new()
            {
                RegistryId = "test",
                AllowCapabilityUpdates = allowCapabilityUpdates,
                TimeProvider = this,
                PublicRoot = new("https://registry.example.test"),
                ResourceValidator = new BuiltInRegistryResourceValidator(null, null, null, enableAvroIdl: true),
                Model = RegistryModel.Compile(RegistryJson.Parse("""
                    {"groups":{"teams":{"singular":"team","attributes":{"payload":{"type":"any"},"*":{"type":"any"}},"resources":{
                        "notes":{"singular":"note","hasdocument":false,"maxversions":1,"attributes":{"payload":{"type":"any"}}},
                        "docs":{"singular":"doc","validateformat":true,"strictvalidation":true,
                            "attributes":{"title":{"type":"string","required":true}}}
                    }}}}
                    """))
            }, _store, this);
            Writer = new(_engine, (_, _) => throw new InvalidOperationException("No Session was supplied."));
        }

        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(ReferenceEquals(caller, Caller) &&
                (!DenyRead || access != RegistryAccess.Read));

        internal async Task<JsonElement> ReadAsync(string path) =>
            (await _engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(path)), new(Caller))).Metadata!.RootElement;
        internal async Task ConfigureAsync(string capabilities) =>
            await _engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
                { Metadata = RegistryJson.Parse(capabilities) }, new(Caller));
        internal async Task<uint> EpochAsync(string path) => (await ReadAsync(path)).GetProperty("epoch").GetUInt32();
        internal async Task<int> EventsAsync() => (await _engine.ReadEventBatchesAsync(new(Caller))).Count;
        internal async Task<long> GenerationAsync()
        {
            using var snapshot = await _store.ReadSnapshotAsync();
            return snapshot.Generation;
        }

        internal Task SetEpochAsync(string key, uint value) => OpcUaTestEpoch.SetAsync(_store, key, value);

        internal async Task WriteAsync(string path, string json, uint expected = 0, bool ignore = false, bool nested = false)
        {
            var result = await InvokeAsync(path, json, expected, ignore, nested);
            await Assert.That(result.StatusCode).IsEqualTo(StatusCodes.Good);
            await Assert.That(result.Issues).IsEmpty();
        }

        internal async Task RejectAsync(string path, string json, StatusCode status, uint expected = 0,
            bool ignore = false, bool nested = false)
        {
            var generation = await GenerationAsync();
            var count = await EventsAsync();
            var result = await InvokeAsync(path, json, expected, ignore, nested);
            await Assert.That(result.StatusCode).IsEqualTo(status);
            await Assert.That(result.Issues.Single()).IsEqualTo(status);
            await Assert.That(result.Metadata).IsNull();
            await Assert.That(await GenerationAsync()).IsEqualTo(generation);
            await Assert.That(await EventsAsync()).IsEqualTo(count);
        }

        internal Task<OpcUaMetadataResult> ChangeAsync(string path, IReadOnlyList<OpcUaMetadataChange> changes,
            uint expected = 0) => InvokeAsync(new OpcUaMetadataWrite(RegistryPath.Parse(path), null, expected, Changes: changes));

        private Task<OpcUaMetadataResult> InvokeAsync(string path, string json, uint expected, bool ignore, bool nested) =>
            InvokeAsync(new OpcUaMetadataWrite(RegistryPath.Parse(path), RegistryJson.Parse(json), expected, ignore, nested));

        internal async Task<OpcUaMetadataResult> InvokeAsync(OpcUaMetadataWrite request)
        {
            OpcUaMetadataResult? observed = null;
            var encoded = await Writer.ExecuteAsync(request, Caller, result =>
                {
                    observed = result;
                    return new Variant(result.StatusCode);
                }, default);
            await Assert.That(encoded).IsEqualTo(new Variant(observed!.StatusCode));
            return observed;
        }
    }
}
