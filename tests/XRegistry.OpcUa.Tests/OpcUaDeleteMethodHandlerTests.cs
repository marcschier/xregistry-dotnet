// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa.Server;
using XRegistry.Server;

namespace XRegistry.OpcUa.Tests;

public class OpcUaDeleteMethodHandlerTests
{
    private const string Group = "/teams/a";
    private const string Resource = Group + "/docs/item";
    private const string Version = Resource + "/versions/v1";
    private const string Second = Resource + "/versions/v2";
    private const string Note = Group + "/notes/n";

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task VersionRemovalUpdatesMetaTimeOnceWithOrWithoutDefaultSwitch(bool removeDefault)
    {
        var clock = new TestClock();
        var fixture = new Fixture(clock);
        await fixture.PutAsync(Version);
        await fixture.PutAsync(Second);
        if (!removeDefault)
        {
            await fixture.PatchAsync(Resource + "/meta", """{"defaultversionid":"v1","defaultversionsticky":true}""");
        }
        var meta = await fixture.ReadAsync(Resource + "/meta");
        var root = await fixture.ReadAsync(Version);
        clock.Now = clock.Now.AddMinutes(3);
        await Assert.That(await fixture.DeleteAsync(Second, 0)).IsEqualTo(StatusCodes.Good);
        var after = await fixture.ReadAsync(Resource + "/meta");
        await Assert.That(after.GetProperty("epoch").GetUInt32()).IsEqualTo(meta.GetProperty("epoch").GetUInt32() + 1);
        await Assert.That(after.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Now);
        await Assert.That(after.GetProperty("defaultversionid").GetString()).IsEqualTo("v1");
        await Assert.That(after.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(!removeDefault);
        var retained = await fixture.ReadAsync(Version);
        await Assert.That(retained.GetProperty("epoch").GetUInt32()).IsEqualTo(root.GetProperty("epoch").GetUInt32());
        await Assert.That(retained.GetProperty("modifiedat").GetString()).IsEqualTo(root.GetProperty("modifiedat").GetString());
    }

    [Test]
    [Arguments(Group)]
    [Arguments(Resource)]
    [Arguments(Version)]
    [Arguments(Note)]
    public async Task DeleteUsesTheTargetCounterAndRejectsStaleCallsWithoutEvents(string target)
    {
        var fixture = new Fixture();
        await fixture.PutAsync(Version);
        await fixture.PutAsync(Second);
        await fixture.PutAsync(Version);
        await fixture.PutAsync(Version);
        if (target == Resource)
        {
            await fixture.PutAsync(Second);
            await fixture.PutAsync(Second);
            await Assert.That((await fixture.ReadAsync(Resource)).GetProperty("versionid").GetString()).IsEqualTo("v2");
        }
        await fixture.PutAsync(Note);
        await fixture.PutAsync(Note);
        var counter = target == Resource ? Resource + "/meta" : target;
        var expected = await fixture.EpochAsync(counter);
        await Assert.That(expected).IsGreaterThan(0u);
        var wrong = target switch
        {
            Resource => await fixture.EpochAsync(Resource),
            Version => await fixture.EpochAsync(Resource + "/meta"),
            _ => expected + 1
        };
        await Assert.That(wrong).IsNotEqualTo(expected);
        await Assert.That(wrong).IsGreaterThan(0u);
        await fixture.RejectAsync(target, wrong);
        var parent = target switch { Group => "/", Version => Resource + "/meta", _ => Group };
        var before = await fixture.EpochAsync(parent);
        await Assert.That(await fixture.DeleteAsync(target, expected)).IsEqualTo(StatusCodes.Good);
        await Assert.That(await fixture.EpochAsync(parent)).IsEqualTo(before + 1);
        await fixture.AssertMissingAsync(target);
        if (target is Group or Resource)
        {
            await fixture.AssertMissingAsync(Version);
            await fixture.AssertMissingAsync(Second);
            await fixture.AssertNoStoredVersionsAsync();
        }
        if (target == Group) { await fixture.AssertMissingAsync(Note); }
        if (target == Version)
        {
            var survivor = await fixture.ReadAsync(Second);
            await Assert.That(survivor.GetProperty("ancestorid").GetString()).IsEqualTo("v2");
            await Assert.That(survivor.GetProperty("epoch").GetUInt32()).IsEqualTo(1u);
        }
    }

    [Test]
    [Arguments(Group)]
    [Arguments(Resource)]
    public async Task UnconditionalDeleteStillHonorsDescendantRemovalPromises(string target)
    {
        var fixture = new Fixture();
        await fixture.PutAsync(Version);
        await fixture.PutAsync(Second);
        await fixture.PatchAsync(Resource + "/meta", """{"deprecated":{"removal":"9999-01-01T00:00:00Z"}}""");
        await fixture.RejectAsync(target, 0);
        await Assert.That(await fixture.EpochAsync(Second)).IsZero();
        await fixture.PatchAsync(Resource + "/meta", """{"deprecated":null}""");
        await Assert.That(await fixture.DeleteAsync(target, 0)).IsEqualTo(StatusCodes.Good);
        await fixture.AssertMissingAsync(Version);
        await fixture.AssertMissingAsync(Second);
    }

    [Test]
    public async Task RemovingTheOrdinaryDefaultDoesNotUpdateTheSurvivingRootVersion()
    {
        var fixture = new Fixture();
        await fixture.PutAsync(Version);
        await fixture.PutAsync(Second);
        var before = await fixture.ReadAsync(Resource + "/meta");
        await Assert.That(before.GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        await Assert.That(before.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
        await Assert.That(await fixture.DeleteAsync(Second, 0)).IsEqualTo(StatusCodes.Good);
        var after = await fixture.ReadAsync(Resource + "/meta");
        await Assert.That(after.GetProperty("defaultversionid").GetString()).IsEqualTo("v1");
        await Assert.That(after.GetProperty("epoch").GetUInt32()).IsEqualTo(before.GetProperty("epoch").GetUInt32() + 1);
        await Assert.That(await fixture.EpochAsync(Version)).IsZero();
        await fixture.AssertMissingAsync(Second);
    }

    [Test]
    public async Task DeleteRefusesTheLastVersionAndReplacesAStickyDefaultInOneCommit()
    {
        var fixture = new Fixture();
        await fixture.PutAsync(Version);
        await fixture.RejectAsync(Version, 0);
        await fixture.PutAsync(Second);
        await fixture.PatchAsync(Resource + "/meta", """{"defaultversionid":"v1","defaultversionsticky":true}""");
        var before = await fixture.ReadAsync(Resource + "/meta");
        await Assert.That(before.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        await Assert.That(before.GetProperty("defaultversionid").GetString()).IsEqualTo("v1");
        await Assert.That(await fixture.DeleteAsync(Version, 0)).IsEqualTo(StatusCodes.Good);
        var after = await fixture.ReadAsync(Resource + "/meta");
        await Assert.That(after.GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        await Assert.That(after.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
        await Assert.That(after.GetProperty("epoch").GetUInt32()).IsEqualTo(before.GetProperty("epoch").GetUInt32() + 1);
        var survivor = await fixture.ReadAsync(Second);
        await Assert.That(survivor.GetProperty("ancestorid").GetString()).IsEqualTo("v2");
        await Assert.That(survivor.GetProperty("epoch").GetUInt32()).IsEqualTo(1u);
        await fixture.RejectAsync(Second, 0);
    }

    [Test]
    [Arguments(Group, "/")]
    [Arguments(Resource, Group)]
    [Arguments(Version, Resource)]
    [Arguments(Version, Second)]
    public async Task DeleteRollsBackOnParentOrAncestryEpochOverflow(string target, string counter)
    {
        var fixture = new Fixture();
        await fixture.PutAsync(Version);
        await fixture.PutAsync(Second);
        await fixture.SetEpochAsync(counter, uint.MaxValue);
        await fixture.RejectAsync(target, 0, StatusCodes.BadOutOfRange);
        await Assert.That(await fixture.EpochAsync(Version)).IsZero();
        await Assert.That((await fixture.ReadAsync(Second)).GetProperty("ancestorid").GetString()).IsEqualTo("v1");
        await fixture.SetEpochAsync(counter, uint.MaxValue - 1);
        await Assert.That(await fixture.DeleteAsync(target, 0)).IsEqualTo(StatusCodes.Good);
        await Assert.That(await fixture.EpochAsync(counter == Resource ? Resource + "/meta" : counter))
            .IsEqualTo(uint.MaxValue);
    }

    [Test]
    public async Task DeleteRequiresAnAuthorizedSessionAndOneUInt32()
    {
        var fixture = new Fixture();
        await fixture.PutAsync(Version);
        var path = RegistryPath.Parse(Group);
        var method = new MethodState(null) { BrowseName = new QualifiedName("Delete", 1) };
        var owner = new NodeId("team", 1);
        fixture.Handler.Bind(owner, path, method);
        var context = new SystemContext(DefaultTelemetry.Create(static _ => { }))
        {
            NamespaceUris = new NamespaceTable([Namespaces.OpcUa, "http://opcfoundation.org/UA/xRegistry/"])
        };
        var outputs = new List<Variant> { new(1u) };
        var call = method.OnCallMethod2Async!;
        await Assert.That((await call(context, method, owner, [new Variant(0u)], outputs, default)).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(outputs).IsEmpty();
        await Assert.That((await fixture.Handler.ExecuteAsync(path, [], fixture.Caller, default)).StatusCode)
            .IsEqualTo(StatusCodes.BadArgumentsMissing);
        await Assert.That((await fixture.Handler.ExecuteAsync(path, [new Variant(0)], fixture.Caller, default)).StatusCode)
            .IsEqualTo(StatusCodes.BadInvalidArgument);
        await Assert.That((await fixture.Handler.ExecuteAsync(path, [new Variant(0u), new Variant(0u)], fixture.Caller, default)).StatusCode)
            .IsEqualTo(StatusCodes.BadTooManyArguments);
        await Assert.That((await fixture.Handler.ExecuteAsync(path, [new Variant(0u)], new ClaimsPrincipal(), default)).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(await fixture.EpochAsync(Version)).IsZero();
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(56);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture : IRegistryAuthorizationPolicy
    {
        private readonly InMemoryRegistryPersistence _store = new();
        private readonly RegistryEngine _engine;
        internal ClaimsPrincipal Caller { get; } = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        internal OpcUaDeleteMethodHandler Handler { get; }

        internal Fixture(TimeProvider? timeProvider = null)
        {
            _engine = new RegistryEngine(new()
            {
                RegistryId = "test",
                TimeProvider = timeProvider ?? TimeProvider.System,
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse("""
                    {"groups":{"teams":{"singular":"team","resources":{"docs":{"singular":"doc"},
                    "notes":{"singular":"note","hasdocument":false,"maxversions":1}}}}}
                    """))
            }, _store, this);
            Handler = new(_engine, (_, _) => throw new InvalidOperationException("No Session was supplied."));
        }

        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(ReferenceEquals(caller, Caller));

        internal async Task PutAsync(string path)
        {
            using var bytes = new MemoryStream([1, 2]);
            await _engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path))
            {
                Document = path == Note ? null : bytes,
                Metadata = path == Note ? RegistryJson.Parse("{}") : null
            }, new(Caller));
        }

        internal async Task PatchAsync(string path, string metadata) =>
            await _engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(path))
                { Metadata = RegistryJson.Parse(metadata) }, new(Caller));

        internal async Task<JsonElement> ReadAsync(string path) =>
            (await _engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(
                path is Version or Second or Resource ? path + "$details" : path)), new(Caller))).Metadata!.RootElement;

        internal async Task<uint> EpochAsync(string path) => (await ReadAsync(path)).GetProperty("epoch").GetUInt32();

        internal async Task<StatusCode> DeleteAsync(string path, uint epoch) =>
            (await Handler.ExecuteAsync(RegistryPath.Parse(path), [new Variant(epoch)], Caller, default)).StatusCode;

        internal async Task SetEpochAsync(string key, uint value)
        {
            using var snapshot = await _store.ReadSnapshotAsync();
            var record = JsonNode.Parse(snapshot.Find(key)!.Metadata.RootElement.GetRawText())!;
            record["attributes"]!["epoch"] = value;
            using var commit = await _store.PrepareAsync(snapshot.Generation,
                [RegistryMutation.Put(key, RegistryJson.Parse(record.ToJsonString()))]);
            await commit.CommitAsync();
        }

        internal async Task RejectAsync(string target, uint epoch, StatusCode? expected = null)
        {
            using var before = await _store.ReadSnapshotAsync();
            var count = (await _engine.ReadEventBatchesAsync(new(Caller))).Count;
            await Assert.That(await DeleteAsync(target, epoch)).IsEqualTo(expected ?? StatusCodes.BadInvalidState);
            using var after = await _store.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
            await Assert.That((await _engine.ReadEventBatchesAsync(new(Caller))).Count).IsEqualTo(count);
        }

        internal async Task AssertNoStoredVersionsAsync()
        {
            using var snapshot = await _store.ReadSnapshotAsync();
            await Assert.That(snapshot.GetChildren(Resource + "/versions")).IsEmpty();
            await Assert.That(snapshot.EnumerateRecords().Any(record => record.Key.StartsWith(Group + "/docs/",
                StringComparison.Ordinal))).IsFalse();
        }

        internal async Task AssertMissingAsync(string path)
        {
            var failure = await Assert.ThrowsAsync<RegistryException>(async () => await ReadAsync(path));
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("not_found");
        }
    }
}
