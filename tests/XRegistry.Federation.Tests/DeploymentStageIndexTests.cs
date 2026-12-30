// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace XRegistry.Federation.Tests;

public sealed class DeploymentStageIndexTests
{
    private static readonly DeploymentStageOwner s_owner = new("registry", "https-deploy/1:entry", "caller", "grant", "one");
    private static readonly DeploymentDescriptor s_descriptor = new(3,
        "sha256:" + Convert.ToHexString(SHA256.HashData("abc"u8)).ToLowerInvariant(), null);
    private static readonly DeploymentRequest.Begin s_request = new(RegistryPath.Parse("/gs/g/rs/r/versions/v"),
        DeploymentMode.Create, s_descriptor);

    [Test]
    public async Task ReopenedIndexRetainsExclusiveOwnerProgressAndOriginalExpiry()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-index-");
        try
        {
            var clock = new StageClock();
            var stages = new DeploymentStageIndex(clock, TimeSpan.FromMinutes(1), 2, 1, 6, 3);
            DeploymentStage created;
            using (var store = LocalFileStore.Initialize(directory.FullName))
            using (var persistence = new LocalRegistryPersistence(store))
            using (var initial = await persistence.ReadSnapshotAsync())
            {
                var begin = stages.Begin(initial, s_owner, s_request, CancellationToken.None);
                created = begin.Stage;
                await Apply(persistence, initial, begin.Changes);
                using var live = await persistence.ReadSnapshotAsync();
                await Apply(persistence, live, [stages.Advance(live, s_owner, created.Id, 0, 3, CancellationToken.None)]);
            }
            clock.Advance(TimeSpan.FromSeconds(15));
            using var reopened = LocalFileStore.Open(directory.FullName);
            using var persisted = new LocalRegistryPersistence(reopened);
            using var snapshot = await persisted.ReadSnapshotAsync();
            var same = stages.Begin(snapshot, s_owner, s_request, CancellationToken.None);
            await Assert.That(same.Changes.Count).IsEqualTo(0);
            await Assert.That(same.Stage.Id).IsEqualTo(created.Id);
            await Assert.That(same.Stage.Expires).IsEqualTo(created.Expires);
            await Assert.That(same.Stage.NextOffset).IsEqualTo(3UL);
            await Assert.That(stages.Find(snapshot, s_owner with { Principal = "other" }, created.Id, CancellationToken.None))
                .IsNull();
            await Assert.That(stages.Find(snapshot, s_owner with { GrantGeneration = "two" }, created.Id, CancellationToken.None))
                .IsNull();
            var otherTarget = RegistryPath.Parse("/gs/g/rs/r/versions/other");
            await Assert.That(stages.Abort(snapshot, s_owner, new(otherTarget, created.Id), CancellationToken.None)).IsNull();
            await Apply(persisted, snapshot, [stages.Consume(snapshot, s_owner, same.Stage.Id, CancellationToken.None)]);
            using var consumed = await persisted.ReadSnapshotAsync();
            await Assert.That(stages.Inspect(consumed, s_owner, s_request.Target, created.Id, CancellationToken.None)).IsNull();
            var duplicate = await Assert.That(() => stages.Consume(consumed, s_owner, created.Id, CancellationToken.None))
                .Throws<RegistryException>();
            await Assert.That(duplicate!.Diagnostic.Code).IsEqualTo("stage_not_found");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReservationsAreIdempotentBoundedAndReleasedAtExpiryOrGrantRotation()
    {
        var persistence = new InMemoryRegistryPersistence();
        var clock = new StageClock();
        var stages = new DeploymentStageIndex(clock, TimeSpan.FromSeconds(30), 3, 2, 5, 3);
        using var initial = await persistence.ReadSnapshotAsync();
        var first = stages.Begin(initial, s_owner, s_request, CancellationToken.None);
        await Apply(persistence, initial, first.Changes);
        using (var live = await persistence.ReadSnapshotAsync())
        {
            var different = await Assert.That(() => stages.Begin(live, s_owner,
                s_request with { Mode = DeploymentMode.Replace }, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(different!.Diagnostic.Code).IsEqualTo("conflict");
            var perGrant = await Assert.That(() => stages.Begin(live, s_owner,
                s_request with { Target = RegistryPath.Parse("/gs/g/rs/r/versions/other") },
                CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(perGrant!.Diagnostic.Code).IsEqualTo("limit_exceeded");
            var global = await Assert.That(() => stages.Begin(live, s_owner with { GrantId = "other-grant" },
                s_request, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(global!.Diagnostic.Code).IsEqualTo("limit_exceeded");

            var rotated = stages.Begin(live, s_owner with { GrantGeneration = "two" }, s_request, CancellationToken.None);
            await Assert.That(rotated.RetiredStageIds.SequenceEqual([first.Stage.Id])).IsTrue();
            await Assert.That(rotated.Stage.Id).IsNotEqualTo(first.Stage.Id);
            await Apply(persistence, live, rotated.Changes);
        }
        clock.Advance(TimeSpan.FromSeconds(30));
        using var expired = await persistence.ReadSnapshotAsync();
        var replacement = stages.Begin(expired, s_owner with { GrantId = "other-grant" }, s_request, CancellationToken.None);
        await Assert.That(replacement.RetiredStageIds.Count).IsEqualTo(1);
        await Assert.That(replacement.Stage.Id).IsNotEqualTo(first.Stage.Id);
    }

    [Test]
    public async Task CompetingEligibleAllocationsCannotBothPublish()
    {
        var persistence = new InMemoryRegistryPersistence();
        var index = new DeploymentStageIndex(new StageClock(), TimeSpan.FromMinutes(1), 1, 1, 3, 3);
        using var snapshot = await persistence.ReadSnapshotAsync();
        var first = index.Begin(snapshot, s_owner, s_request, CancellationToken.None);
        var rival = index.Begin(snapshot, s_owner, s_request, CancellationToken.None);
        using var prepared = await persistence.PrepareAsync(snapshot.Generation, rival.Changes);
        await Apply(persistence, snapshot, first.Changes);
        _ = await Assert.That(async () => await prepared.CommitAsync()).Throws<RegistryConcurrencyException>();
        using var published = await persistence.ReadSnapshotAsync();
        var live = index.Inspect(published, s_owner, s_request.Target, null, CancellationToken.None);
        await Assert.That(live!.Id).IsEqualTo(first.Stage.Id);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CoreCommitPublishesVersionAndConsumesStageInOneGeneration(bool wouldEvict)
    {
        var persistence = new InMemoryRegistryPersistence();
        var clock = new StageClock();
        var stages = new DeploymentStageIndex(clock, TimeSpan.FromMinutes(1), 2, 1, 6, 3);
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, s_owner.Principal)], "test"));
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false,"maxversions":1}}}}}"""));
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = s_owner.Registry,
            PublicRoot = new Uri("https://registry.example.test"),
            Model = model
        }, persistence, new AllowPolicy());
        const string seed = "/gs/g/rs/r/versions/old";
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g"))
        {
            Metadata = RegistryJson.Parse("""{"name":"existing"}""")
        }, new(caller));

        var scope = new DeploymentGrantScope(s_owner.Registry, s_owner.Binding, s_owner.Principal, RegistryPath.Parse("/gs/g"),
            "rs", new HashSet<string> { "r" }, new HashSet<DeploymentMode> { DeploymentMode.Create, DeploymentMode.Replace },
            new HashSet<string> { "name", "description" }, 0);
        async ValueTask<DeploymentStageOwner> Provision()
        {
            using var initial = await persistence.ReadSnapshotAsync();
            var provisioned = DeploymentGrants.Provision(initial, model, scope, CancellationToken.None);
            await Apply(persistence, initial, [provisioned.Change]);
            return provisioned.Grant.Owner;
        }
        var grantOwner = await Provision();
        using (var provisioned = await persistence.ReadSnapshotAsync())
        {
            var authorized = DeploymentGrants.Authorize(provisioned, model, grantOwner.Registry, grantOwner.Binding,
                grantOwner.Principal, s_request.Target, DeploymentMode.Create, CancellationToken.None);
            await Assert.That(authorized.Owner).IsEqualTo(grantOwner);
            var collision = await Assert.That(() => DeploymentGrants.Provision(provisioned, model,
                scope with { ResourceIds = new HashSet<string> { "R" }, Principal = "other", Binding = "another-binding" },
                CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(collision!.Diagnostic.Code).IsEqualTo("conflict");
            var wrongCase = await Assert.That(() => DeploymentGrants.Authorize(provisioned, model, grantOwner.Registry,
                grantOwner.Binding, grantOwner.Principal, RegistryPath.Parse("/gs/g/rs/R/versions/v"),
                DeploymentMode.Create, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(wrongCase!.Diagnostic.Code).IsEqualTo("policy_denied");
        }
        async ValueTask<string> Allocate(DeploymentStageOwner owner, RegistryPath target, DeploymentMode mode)
        {
            using var initial = await persistence.ReadSnapshotAsync();
            var allocation = stages.Begin(initial, owner, new(target, mode, null), CancellationToken.None);
            await Apply(persistence, initial, allocation.Changes);
            return allocation.Stage.Id;
        }
        var input = RegistryJson.Parse("""{"name":"deployed"}""");
        if (wouldEvict)
        {
            var oldId = await Allocate(grantOwner, RegistryPath.Parse(seed), DeploymentMode.Create);
            using var oldStage = await persistence.ReadSnapshotAsync();
            _ = await stages.CommitAuthorizedAsync(oldStage, grantOwner, oldId, engine, new(caller), input, null, CancellationToken.None);
        }
        var id = await Allocate(grantOwner, s_request.Target, DeploymentMode.Create);
        using var live = await persistence.ReadSnapshotAsync();
        var xid = s_request.Target.ToXid();
        var unlisted = await Assert.That(async () => await stages.CommitAuthorizedAsync(live, grantOwner, id, engine, new(caller),
            RegistryJson.Parse("""{"epoch":4}"""), content: null, CancellationToken.None)).Throws<RegistryException>();
        await Assert.That(unlisted!.Diagnostic.Code).IsEqualTo("validation_error");
        ValueTask<RegistryResult> Commit(RegistryOperationContext context) => stages.CommitAuthorizedAsync(live,
            grantOwner, id, engine, context, input, content: null, CancellationToken.None);
        if (wouldEvict)
        {
            var rejected = await Assert.That(async () => await Commit(new(caller))).Throws<RegistryException>();
            await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("validation_error");
            using var retained = await persistence.ReadSnapshotAsync();
            await Assert.That(retained.Generation).IsEqualTo(live.Generation);
            await Assert.That(retained.Find(seed)).IsNotNull();
            await Assert.That(retained.Find(xid)).IsNull();
            await Assert.That(stages.Find(retained, grantOwner, id, CancellationToken.None)).IsNotNull();
            return;
        }
        _ = await Assert.That(async () => await Commit(new(caller)
        {
            PrepareResponseAsync = (_, _) => ValueTask.FromException(new InvalidOperationException("reply could not be prepared"))
        })).Throws<InvalidOperationException>();
        using (var unchanged = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(unchanged.Generation).IsEqualTo(live.Generation);
            await Assert.That(unchanged.Find(xid)).IsNull();
            await Assert.That(stages.Find(unchanged, grantOwner, id, CancellationToken.None)).IsNotNull();
        }

        var result = await Commit(new(caller));
        await Assert.That(result.Kind).IsEqualTo(RegistryResultKind.Created);
        using var committed = await persistence.ReadSnapshotAsync();
        await Assert.That(committed.Generation).IsEqualTo(live.Generation + 1);
        await Assert.That(committed.Find(xid)!.Metadata.RootElement.GetProperty("attributes").GetProperty("name").GetString())
            .IsEqualTo("deployed");
        await Assert.That(stages.Find(committed, grantOwner, id, CancellationToken.None)).IsNull();
        const string resourceXid = "/gs/g/rs/r";
        var resourceOwner = committed.Find(resourceXid)!.Metadata.RootElement.GetProperty("deployment");
        var versionOwner = committed.Find(xid)!.Metadata.RootElement.GetProperty("deployment");
        await Assert.That(resourceOwner.GetProperty("grant").GetString()).IsEqualTo(grantOwner.GrantId);
        await Assert.That(versionOwner.GetProperty("grant").GetString()).IsEqualTo(grantOwner.GrantId);
        await Assert.That(resourceOwner.GetProperty("incarnation").GetString())
            .IsNotEqualTo(versionOwner.GetProperty("incarnation").GetString());
        await Assert.That(result.Metadata!.RootElement.TryGetProperty("deployment", out _)).IsFalse();

        await engine.ExecuteAsync(new(RegistryAction.Patch, s_request.Target) { Metadata = input }, new(caller));
        using (var modified = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(modified.Find(xid)!.Metadata.RootElement.GetProperty("deployment").GetRawText())
                .IsEqualTo(versionOwner.GetRawText());
        }
        var replaceId = await Allocate(grantOwner, s_request.Target, DeploymentMode.Replace);
        using (var replace = await persistence.ReadSnapshotAsync())
        {
            var replaced = await stages.CommitAuthorizedAsync(replace, grantOwner, replaceId, engine, new(caller),
                RegistryJson.Parse("""{"description":"replacement"}"""), null, CancellationToken.None);
            await Assert.That(replaced.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("deployed");
        }
        var revokedStage = await Allocate(grantOwner, s_request.Target, DeploymentMode.Replace);
        using (var revoking = await persistence.ReadSnapshotAsync())
        {
            var revoke = DeploymentGrants.Revoke(revoking, grantOwner, CancellationToken.None)!;
            await Assert.That(revoke.RetiredStageIds.SequenceEqual([revokedStage])).IsTrue();
            var before = revoking.Find(xid)!.Metadata.RootElement.GetRawText();
            var revocationContext = new RegistryOperationContext(caller)
            {
                PrepareResponseAsync = (_, _) => Apply(persistence, revoking, revoke.Changes)
            };
            _ = await Assert.That(async () => await stages.CommitAuthorizedAsync(revoking, grantOwner, revokedStage,
                engine, revocationContext, RegistryJson.Parse("""{"name":"must-not-commit"}"""), null, CancellationToken.None))
                .Throws<RegistryConcurrencyException>();
            using var afterRevocation = await persistence.ReadSnapshotAsync();
            await Assert.That(afterRevocation.Find(xid)!.Metadata.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That(stages.Find(afterRevocation, grantOwner, revokedStage, CancellationToken.None)).IsNull();
            var denied = await Assert.That(() => DeploymentGrants.RequireActive(afterRevocation, grantOwner, s_request.Target,
                DeploymentMode.Replace, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(denied!.Diagnostic.Code).IsEqualTo("policy_denied");
        }
        var other = await Provision();
        await Assert.That(other.GrantId).IsNotEqualTo(grantOwner.GrantId);
        var unrelatedId = await Allocate(other, s_request.Target, DeploymentMode.Replace);
        using (var collision = await persistence.ReadSnapshotAsync())
        {
            var denied = await Assert.That(async () => await stages.CommitAuthorizedAsync(collision, other,
                unrelatedId, engine, new(caller), input, null, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(denied!.Diagnostic.Code).IsEqualTo("validation_error");
        }

        await engine.ExecuteAsync(new(RegistryAction.Delete, RegistryPath.Parse(resourceXid)), new(caller));
        await engine.ExecuteAsync(new(RegistryAction.Replace, s_request.Target) { Metadata = input }, new(caller));
        using var recreated = await persistence.ReadSnapshotAsync();
        await Assert.That(recreated.Find(resourceXid)!.Metadata.RootElement.TryGetProperty("deployment", out _)).IsFalse();
        await Assert.That(recreated.Find(xid)!.Metadata.RootElement.TryGetProperty("deployment", out _)).IsFalse();
        var unmanaged = await Assert.That(async () => await stages.CommitAuthorizedAsync(recreated, other, unrelatedId,
            engine, new(caller), input, null, CancellationToken.None)).Throws<RegistryException>();
        await Assert.That(unmanaged!.Diagnostic.Code).IsEqualTo("validation_error");
    }

    [Test]
    public async Task TargetPreconditionsIgnoreStageProgressButDetectTargetAndGroupRecreation()
    {
        var persistence = new InMemoryRegistryPersistence();
        var clock = new StageClock();
        var stages = new DeploymentStageIndex(clock, TimeSpan.FromMinutes(2), 2, 1, 6, 3);
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""));
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = s_owner.Registry,
            PublicRoot = new Uri("https://registry.example.test"),
            TimeProvider = clock,
            Model = model
        }, persistence, new AllowPolicy());
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, s_owner.Principal)], "test"));
        var context = new RegistryOperationContext(caller);
        var group = RegistryPath.Parse("/gs/g");
        var empty = RegistryJson.Parse("{}");
        await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = empty }, context);
        var scope = new DeploymentGrantScope(s_owner.Registry, s_owner.Binding, s_owner.Principal, group,
            "rs", new HashSet<string> { "r" }, new HashSet<DeploymentMode> { DeploymentMode.Create },
            new HashSet<string> { "name" }, 0);
        using (var snapshot = await persistence.ReadSnapshotAsync())
        {
            var provisioned = DeploymentGrants.Provision(snapshot, model, scope, CancellationToken.None);
            await Apply(persistence, snapshot, [provisioned.Change]);
        }

        var inspections = new DeploymentTargetPreconditions(engine, new(clock), TimeSpan.FromMinutes(1));
        ValueTask<DeploymentTargetObservation> Inspect(IRegistrySnapshot snapshot) =>
            inspections.InspectAsync(snapshot, scope.Registry, scope.Binding, scope.Principal, s_request.Target,
                context, CancellationToken.None);
        using var initial = await persistence.ReadSnapshotAsync();
        var before = await Inspect(initial);
        await Assert.That(before.State).IsEqualTo("resource_absent");
        await Assert.That(before.Mode).IsEqualTo(DeploymentMode.Create);
        var allocated = stages.Begin(initial, before.Grant.Owner, s_request with { Descriptor = null }, CancellationToken.None);
        await Apply(persistence, initial, allocated.Changes);
        using (var afterBegin = await persistence.ReadSnapshotAsync())
        {
            var continued = await Inspect(afterBegin);
            await Assert.That(continued.Precondition!.StateMarker).IsEqualTo(before.Precondition!.StateMarker);
            await inspections.CheckAsync(afterBegin, allocated.Stage, before.Precondition.Token, context, CancellationToken.None);
        }

        await engine.ExecuteAsync(new(RegistryAction.Replace, s_request.Target) { Metadata = empty }, context);
        using (var collision = await persistence.ReadSnapshotAsync())
        {
            var rejected = await Assert.That(async () => await inspections.CheckAsync(collision, allocated.Stage,
                before.Precondition!.Token, context, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("stale_precondition");
        }
        await engine.ExecuteAsync(new(RegistryAction.Delete, RegistryPath.Parse("/gs/g/rs/r")), context);
        using (var deleted = await persistence.ReadSnapshotAsync())
        {
            var absentAgain = await Inspect(deleted);
            await Assert.That(absentAgain.State).IsEqualTo("resource_absent");
            await Assert.That(absentAgain.Precondition!.StateMarker).IsNotEqualTo(before.Precondition!.StateMarker);
            var rejected = await Assert.That(async () => await inspections.CheckAsync(deleted, allocated.Stage,
                before.Precondition.Token, context, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("stale_precondition");
            await Assert.That(stages.Find(deleted, before.Grant.Owner, allocated.Stage.Id, CancellationToken.None)).IsNotNull();
        }
        await engine.ExecuteAsync(new(RegistryAction.Delete, group), context);
        using (var removedGroup = await persistence.ReadSnapshotAsync())
        {
            var absent = await Assert.That(async () => await Inspect(removedGroup)).Throws<RegistryException>();
            await Assert.That(absent!.Diagnostic.Code).IsEqualTo("not_found");
            var stale = await Assert.That(async () => await inspections.CheckAsync(removedGroup, allocated.Stage,
                before.Precondition!.Token, context, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(stale!.Diagnostic.Code).IsEqualTo("stale_precondition");
        }
        await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = empty }, context);
        using var recreated = await persistence.ReadSnapshotAsync();
        await Assert.That(recreated.Find("/gs/g")!.Metadata.RootElement.GetProperty("attributes").GetRawText())
            .IsEqualTo(initial.Find("/gs/g")!.Metadata.RootElement.GetProperty("attributes").GetRawText());
        var afterRecreation = await Inspect(recreated);
        await Assert.That(afterRecreation.Precondition!.StateMarker).IsNotEqualTo(before.Precondition!.StateMarker);
        var expiresDuringPreparation = new RegistryOperationContext(caller)
        {
            PrepareResponseAsync = (_, _) =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return ValueTask.CompletedTask;
            }
        };
        var metadata = RegistryJson.Parse("""{"name":"deployed"}""");
        var expiry = await Assert.That(async () => await inspections.CommitAsync(recreated, stages, before.Grant.Owner,
            allocated.Stage.Id, afterRecreation.Precondition.Token, expiresDuringPreparation, metadata, null,
            CancellationToken.None)).Throws<RegistryException>();
        await Assert.That(expiry!.Diagnostic.Code).IsEqualTo("stale_precondition");
        using var retained = await persistence.ReadSnapshotAsync();
        await Assert.That(retained.Find(s_request.Target.ToXid())).IsNull();
        await Assert.That(stages.Find(retained, before.Grant.Owner, allocated.Stage.Id, CancellationToken.None)).IsNotNull();
        var fresh = await Inspect(retained);
        var published = await inspections.CommitAsync(retained, stages, before.Grant.Owner, allocated.Stage.Id,
            fresh.Precondition!.Token, context, metadata, null, CancellationToken.None);
        await Assert.That(published.Kind).IsEqualTo(RegistryResultKind.Created);
        using var afterCommit = await persistence.ReadSnapshotAsync();
        await Assert.That(stages.Find(afterCommit, before.Grant.Owner, allocated.Stage.Id, CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task InspectionDescribesExactManagedBytesAndOnlyGrantedFields()
    {
        var persistence = new InMemoryRegistryPersistence();
        var clock = new StageClock();
        var stages = new DeploymentStageIndex(clock, TimeSpan.FromMinutes(2), 2, 1, 16, 8);
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""));
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = s_owner.Registry,
            PublicRoot = new Uri("https://registry.example.test"),
            TimeProvider = clock,
            Model = model,
            DocumentReferencePolicy = new AllowReferences()
        }, persistence, new AllowPolicy());
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, s_owner.Principal)], "test"));
        var context = new RegistryOperationContext(caller);
        var group = RegistryPath.Parse("/gs/g");
        var target = s_request.Target;
        await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, context);
        var scope = new DeploymentGrantScope(s_owner.Registry, s_owner.Binding, s_owner.Principal, group,
            "rs", new HashSet<string> { "r" }, new HashSet<DeploymentMode> { DeploymentMode.Create, DeploymentMode.Replace },
            new HashSet<string> { "name", "createdat", "contenttype" }, 8)
        {
            ReadableFields = new HashSet<string> { "name", "description", "epoch" }
        };
        using (var snapshot = await persistence.ReadSnapshotAsync())
        {
            await Apply(persistence, snapshot, [DeploymentGrants.Provision(snapshot, model, scope, CancellationToken.None).Change]);
        }

        var targets = new DeploymentTargetPreconditions(engine, new(clock), TimeSpan.FromMinutes(1));
        var request = new DeploymentRequest.InspectTarget(target, ["name", "description", "epoch", "createdat", "contenttype", "self"]);
        ValueTask<HttpsDeploymentReply.Inspection> Inspect(IRegistrySnapshot snapshot) =>
            targets.InspectDetailsAsync(snapshot, scope.Registry, scope.Binding, scope.Principal, request, context, CancellationToken.None);
        var bytes = new byte[] { 0xff, 0x00, 0x0a };
        var descriptor = new DeploymentDescriptor(3, "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            "application/octet-stream");
        DeploymentStage stage;
        string token;
        using (var initial = await persistence.ReadSnapshotAsync())
        {
            var absent = await Inspect(initial);
            await Assert.That(absent.WritableFields.SequenceEqual(["name"])).IsTrue();
            await Assert.That(absent.Fields).IsNull();
            token = absent.Token!;
            var grant = DeploymentGrants.Authorize(initial, model, scope.Registry, scope.Binding, scope.Principal,
                target, DeploymentMode.Create, CancellationToken.None);
            var allocation = stages.Begin(initial, grant.Owner, new(target, DeploymentMode.Create, descriptor), CancellationToken.None);
            stage = allocation.Stage;
            await Apply(persistence, initial, allocation.Changes);
        }
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-inspect-");
        try
        {
            await using var file = new FileStream(Path.Combine(directory.FullName, "stage"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 4096, useAsync: true);
            var added = await DeploymentStageContent.AppendAsync(file, descriptor, 0, 0, bytes, 8, CancellationToken.None);
            using (var uploading = await persistence.ReadSnapshotAsync())
            {
                await Apply(persistence, uploading, [stages.Advance(uploading, stage.Owner, stage.Id, 0, added.NextOffset, CancellationToken.None)]);
            }
            using var completed = await persistence.ReadSnapshotAsync();
            var forbidden = await Assert.That(async () => await targets.CommitAsync(completed, stages, stage.Owner,
                stage.Id, token, context, RegistryJson.Parse("""{"contenttype":"text/plain"}"""), file, CancellationToken.None))
                .Throws<RegistryException>();
            await Assert.That(forbidden!.Diagnostic.Code).IsEqualTo("validation_error");
            _ = await targets.CommitAsync(completed, stages, stage.Owner,
                stage.Id, token, context, RegistryJson.Parse("""{"name":"selected"}"""), file, CancellationToken.None);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
        using (var committed = await persistence.ReadSnapshotAsync())
        {
            var observed = await Inspect(committed);
            await Assert.That(observed.Descriptor).IsEqualTo(descriptor);
            await Assert.That(observed.Mode).IsEqualTo(DeploymentMode.Replace);
            await Assert.That(observed.ReadableFields.Order(StringComparer.Ordinal)
                .SequenceEqual(["description", "epoch", "name"])).IsTrue();
            await Assert.That(observed.WritableFields.SequenceEqual(["name"])).IsTrue();
            await Assert.That(observed.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("selected");
            await Assert.That(observed.Fields!["description"].GetProperty("present").GetBoolean()).IsFalse();
            await Assert.That(observed.Fields!.ContainsKey("self")).IsFalse();
        }
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(target.ToXid() + "$details"))
        {
            Metadata = RegistryJson.Parse("""{"rurl":"https://documents.example.test/not-fetched"}""")
        }, context);
        using var remote = await persistence.ReadSnapshotAsync();
        var unavailable = await Inspect(remote);
        await Assert.That(unavailable.ComparisonUnavailable).IsTrue();
        await Assert.That(unavailable.Descriptor).IsNull();
        await Assert.That(unavailable.Mode).IsNull();
        await Assert.That(unavailable.Token).IsNull();
    }

    private static async ValueTask Apply(IRegistryPersistence persistence, IRegistrySnapshot snapshot,
        IReadOnlyList<RegistryMutation> changes)
    {
        using var prepared = await persistence.PrepareAsync(snapshot.Generation, changes);
        _ = await prepared.CommitAsync();
    }

    private sealed class StageClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan value) => _now += value;
    }

    private sealed class AllowPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class AllowReferences : IRegistryDocumentReferencePolicy
    {
        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }
}
