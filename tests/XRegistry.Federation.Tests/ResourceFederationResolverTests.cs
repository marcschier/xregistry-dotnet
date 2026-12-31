// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class ResourceFederationResolverTests
{
    private const string Resource = "/groups/main/resources/item";

    [Test]
    public async Task MissingLocalVersionNeverFallsThroughToARemoteResource()
    {
        var local = new Source("local", request => request.Target == Resource
            ? Entity(Resource) : throw Missing());
        var remote = new Source("remote", _ => Entity(Resource + "/versions/v2")) { Group = null };
        var resolver = new ResourceFederationResolver(local, [remote], static (_, _) => true);
        await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Entity, Resource + "/versions/v2")))
            .Throws<FederationException>();
        await Assert.That(local.Reads).IsEqualTo(2);
        await Assert.That(remote.Reads).IsEqualTo(0);
    }

    [Test]
    public async Task FirstFoundRemoteRetainsItsOriginForTheRequestedVersion()
    {
        var local = new Source("local", _ => throw Missing()) { Group = null };
        var first = new Source("first", request => Entity(request.Target));
        var last = new Source("last", _ => throw new InvalidOperationException("Later entities must not be read.")) { Group = null };
        var resolver = new ResourceFederationResolver(local, [first, last], static (_, _) => true);
        var result = await resolver.ReadAsync(new(FederationOperation.Entity, Resource + "/versions/v3"));
        await Assert.That(result.Selected!.Context.Source).IsEqualTo("urn:test:first");
        await Assert.That(result.Selected.SelectedXid).IsEqualTo(Resource + "/versions/v3");
        await Assert.That(first.Reads).IsEqualTo(2);
        await Assert.That(last.Reads).IsEqualTo(0);
        await Assert.That(last.GroupChecks).IsEqualTo(1);
    }

    [Test]
    [Arguments("main", "ITEM", Resource, FederationErrorCode.Ambiguous)]
    [Arguments("main", "ITEM", Resource + "/versions/missing", FederationErrorCode.Ambiguous)]
    [Arguments("MAIN", "other", Resource, FederationErrorCode.Ambiguous)]
    [Arguments("MAIN", "other", "/groups/main/resources/absent", FederationErrorCode.Ambiguous)]
    [Arguments("main", "ITEM", "/groups/main/resources/Item", FederationErrorCode.NotFound)]
    [Arguments("main", "ITEM", Resource + "/meta", FederationErrorCode.Ambiguous)]
    public async Task ExactReadsCheckOnlyExposedSpellingsAndTheirAncestors(string group, string id, string target, FederationErrorCode code)
    {
        var local = new Source("local", r => r.Target == Resource ? Entity(Resource) : throw Missing());
        var remote = new Source("remote", r => r.Operation == FederationOperation.Collection
            ? Collection($$$"""{"{{{id}}}":{"xid":"/groups/main/resources/{{{id}}}"}}""")
            : throw Missing())
        { Group = group };
        var resolver = new ResourceFederationResolver(local, [remote], static (_, _) => true);
        await Check.Error(() => resolver.ReadAsync(new(FederationOperation.Entity, target)).AsTask(), code);
        await Assert.That(local.Reads).IsEqualTo(1);
        await Assert.That(remote.GroupChecks).IsEqualTo(1);
    }

    [Test]
    public async Task SiblingCheckFailuresAreNotAbsenceAndProjectionFailuresAreNotInvalidPackages()
    {
        var local = new Source("local", _ => Entity(Resource));
        var denied = new Source("denied", _ => throw new FederationException(FederationErrorCode.PolicyDenied, "Denied"));
        var resolver = new ResourceFederationResolver(local, [denied], static (_, _) => true);
        await Check.Error(() => resolver.ReadAsync(new(FederationOperation.Document, Resource)).AsTask(), FederationErrorCode.PolicyDenied);
        await Assert.That(local.Reads).IsEqualTo(1);
        var missing = new Source("missing", _ => throw Missing());
        var incompatible = new ResourceFederationResolver(missing, [local, denied], static (_, _) => false);
        await Check.Error(() => incompatible.ReadAsync(new(FederationOperation.Entity, Resource)).AsTask(), FederationErrorCode.UnsupportedOperation);
        await Assert.That(denied.Reads).IsEqualTo(1);
    }

    [Test]
    public async Task GroupSelectionUsesTheMetadataWinnerAndPreservesMemberOrigins()
    {
        var local = new Source("first", r => Entity(r.Target));
        var other = new Source("other", r => Entity(r.Target)) { Group = "next" };
        var resolver = new ResourceFederationResolver(local, [other], static (_, _) => true);
        var groups = await resolver.ReadAsync(new(FederationOperation.Collection, "/groups"));
        await Assert.That(groups.Members.Select(m => m.Context.Source)).IsEquivalentTo(["urn:test:first", "urn:test:other"], StringComparer.Ordinal);
        var group = await resolver.ReadAsync(new(FederationOperation.Entity, "/groups/main"));
        await Assert.That(group.Selected!.Context).IsEqualTo(local.Context);
    }

    [Test]
    public async Task ProducerCannotReturnPartialMembershipOrFallBackToAnotherSource()
    {
        var producer = new Source("producer", _ => RegistryJson.Parse("""
            {"kind":"collection","xid":"/groups/main/resources","complete":false,"entities":{}}
            """).RootElement)
        {
            Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement
        };
        var other = new Source("other", _ => Collection("{}"));
        var resolver = new ResourceFederationResolver(producer, [other], static (_, _) => true);
        await Check.Error(() => resolver.ReadAsync(new(FederationOperation.Collection, "/groups/main/resources"))
            .AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(producer.Reads).IsEqualTo(1);
        await Assert.That(other.GroupChecks).IsZero();
        await Assert.That(other.Reads).IsZero();
    }

    [Test]
    public async Task ProducerCollectionsAndLabelMissNeverConsultTheCatalog()
    {
        const string collection = "/groups/main/resources";
        var producer = new Source("producer", request => request.Selector is null
            ? Collection("""{"item":{"xid":"/groups/main/resources/item"}}""") : throw Missing())
        {
            Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement
        };
        var remote = new Source("remote", _ => throw new InvalidOperationException("Unexpected catalog traversal."));
        var resolver = new ResourceFederationResolver(producer, [remote], static (_, _) => false);
        var listed = await resolver.ReadAsync(new(FederationOperation.Collection, collection));
        await Assert.That(listed.Selected).IsNull();
        await Assert.That(listed.Members.Single().SelectedXid).IsEqualTo(Resource);
        await Assert.That(listed.Members.Single().Context).IsEqualTo(producer.Context);
        await Check.Error(() => resolver.ReadAsync(new(FederationOperation.Collection, collection,
            new FederationLabelSelector("stage", "production"))).AsTask(), FederationErrorCode.NotFound);
        await Assert.That(producer.Reads).IsEqualTo(2);
        await Assert.That(producer.GroupChecks).IsZero();
        await Assert.That(remote.Reads).IsZero();
        await Assert.That(remote.GroupChecks).IsZero();
    }

    [Test]
    [Arguments("/groups/main", false)]
    [Arguments(Resource, false)]
    [Arguments("/groups/main", true)]
    [Arguments(Resource, true)]
    public async Task MissingSourceOrChangedContextCannotBeTreatedAsTargetAbsence(string path, bool change)
    {
        var first = new Source("first", _ => throw Missing()) { Group = null };
        Source? selected = null;
        selected = new Source("selected", _ =>
        {
            if (change) { selected!.Context = new("test", "urn:test:replacement"); }
            throw new FederationException(FederationErrorCode.NotFound, "Missing") { IsSourceLookupFailure = !change };
        });
        var later = new Source("later", request => Entity(request.Target));
        var resolver = new ResourceFederationResolver(first, [selected, later], static (_, _) => true);
        var error = await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Entity, path)))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(change ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.NotFound);
        await Assert.That(error.IsSourceLookupFailure).IsEqualTo(!change);
        await Assert.That(later.Reads).IsZero();
        await Assert.That(later.GroupChecks).IsZero();
    }

    [Test]
    public async Task ProducerViewIsReadExactlyOnceWithoutProbingSources()
    {
        var local = new Source("producer", request => Entity(request.Target))
        {
            Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement
        };
        var remote = new Source("remote", _ => throw new InvalidOperationException("Producer catalog must not be traversed."));
        var resolver = new ResourceFederationResolver(local, [remote], static (_, _) => true);
        var result = await resolver.ReadAsync(new(FederationOperation.Entity, Resource + "/versions/v1"));
        await Assert.That(result.Selected!.SelectedXid).IsEqualTo(Resource + "/versions/v1");
        await Assert.That(local.Reads).IsEqualTo(1);
        await Assert.That(remote.Reads).IsEqualTo(0);
    }

    [Test]
    public async Task PolicyDenialIsNotAResourceMiss()
    {
        var local = new Source("local", _ => throw Missing());
        var denied = new Source("denied", _ => throw new FederationException(FederationErrorCode.PolicyDenied, "Denied"));
        var other = new Source("other", _ => Entity(Resource));
        var resolver = new ResourceFederationResolver(local, [denied, other], static (_, _) => true);
        var error = await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Entity, Resource)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected denial.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(other.Reads).IsEqualTo(0);
    }

    [Test]
    public async Task CollectionShadowingPrecedesLabelsAndLaterSourcesStillAffectUniqueness()
    {
        const string collection = "/groups/main/resources";
        var local = new Source("local", _ => Collection("""
            {"item":{"xid":"/groups/main/resources/item","labels":{"stage":"development"}}}
            """));
        var first = new Source("first", _ => Collection("""
            {"item":{"xid":"/groups/main/resources/item","labels":{"stage":"production"}},
             "other":{"xid":"/groups/main/resources/other","labels":{"stage":"production"}}}
            """));
        var request = new FederationReadRequest(FederationOperation.Collection, collection,
            new FederationLabelSelector("stage", "production"));
        var resolver = new ResourceFederationResolver(local, [first], static (_, _) => true);
        var result = await resolver.ReadAsync(request);
        await Assert.That(result.Selected!.SelectedXid).IsEqualTo(collection + "/other");
        await Assert.That(result.Selected.Context.Source).IsEqualTo("urn:test:first");

        var later = new Source("later", _ => Collection("""
            {"third":{"xid":"/groups/main/resources/third","labels":{"stage":"production"}}}
            """));
        var ambiguous = new ResourceFederationResolver(local, [first, later], static (_, _) => true);
        var error = await Assert.That(async () => await ambiguous.ReadAsync(request))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected complete-view ambiguity.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(later.Reads).IsEqualTo(1);
    }

    [Test]
    public async Task CollectionCompositionChargesWorkForVisibleLabelComparisons()
    {
        const string collection = "/groups/main/resources";
        var local = new Source("local", _ => Collection("""
            {"item":{"xid":"/groups/main/resources/item","labels":{"stage":"production"}}}
            """));
        var resolver = new ResourceFederationResolver(local, [], static (_, _) => true, budget: new(new(maxWork: 100)));
        var request = new FederationReadRequest(FederationOperation.Collection, collection,
            new FederationLabelSelector("stage", new string('x', 101)));
        var failure = await Assert.That(async () => await resolver.ReadAsync(request)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ProducerMissCannotFallBackAndIncompleteCollectionsCannotClaimUniqueness()
    {
        var producer = new Source("producer", _ => throw Missing())
        {
            Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement
        };
        var remote = new Source("remote", _ => Entity(Resource));
        var resolver = new ResourceFederationResolver(producer, [remote], static (_, _) => true);
        var missing = await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Entity, Resource)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected producer miss.");
        await Assert.That(missing.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(remote.Reads).IsEqualTo(0);

        var incomplete = new Source("incomplete", _ => RegistryJson.Parse("""
            {"kind":"collection","xid":"/groups/main/resources","complete":false,"entities":{}}
            """).RootElement);
        var collection = new ResourceFederationResolver(incomplete, [], static (_, _) => true);
        var failure = await Assert.That(async () => await collection.ReadAsync(
            new(FederationOperation.Collection, "/groups/main/resources")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected incomplete source rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ContextMutationIsNotAcceptedAsTheSelectedSnapshot()
    {
        Source? source = null;
        source = new Source("before", request =>
        {
            source!.Context = new NativeRegistryContext("test", "urn:test:after");
            return Entity(request.Target);
        });
        var resolver = new ResourceFederationResolver(source, [], static (_, _) => true);
        var error = await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Entity, Resource)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected context mutation rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task CaseCollidingOriginsCannotFormAValidConsumerCollection()
    {
        var local = new Source("local", _ => Collection("""{"item":{"xid":"/groups/main/resources/item"}}"""));
        var other = new Source("other", _ => Collection("""{"ITEM":{"xid":"/groups/main/resources/ITEM"}}"""));
        var resolver = new ResourceFederationResolver(local, [other], static (_, _) => true);
        var error = await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Collection,
            "/groups/main/resources"))).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a case-colliding visible view to fail.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    public async Task AReadSourceCannotReturnACollectionForAnotherTypedPath()
    {
        var local = new Source("local", _ => RegistryJson.Parse(
            """{"kind":"collection","xid":"/other/g/things","complete":true,"entities":{}}""").RootElement);
        var resolver = new ResourceFederationResolver(local, [], static (_, _) => true);
        var error = await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Collection,
            "/groups/main/resources"))).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected wrong collection identity to fail.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ShadowingCannotTurnConsumedMalformedSourceMetadataIntoSuccess()
    {
        var local = new Source("local", _ => Collection("""{"item":{"xid":"/groups/main/resources/item"}}"""));
        var other = new Source("other", _ => Collection("""{"item":{"xid":"/groups/main/resources/wrong"}}"""));
        var resolver = new ResourceFederationResolver(local, [other], static (_, _) => true);
        var error = await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Collection,
            "/groups/main/resources"))).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected consumed invalid metadata to fail.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task CancellationAfterAReadCannotAcceptAnUncooperativeSourcesResult()
    {
        using var cancellation = new CancellationTokenSource();
        var local = new Source("local", request =>
        {
            cancellation.Cancel();
            return Entity(request.Target);
        });
        var other = new Source("other", _ => throw new InvalidOperationException("Cancellation must not traverse another source."));
        var resolver = new ResourceFederationResolver(local, [other], static (_, _) => true);
        await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Entity, Resource), cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(other.Reads).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task SelectedOriginCannotChangeBetweenAResourceProbeAndItsVersionRead(bool changeOwner, bool version)
    {
        var local = new Source("local", _ => throw Missing());
        var selected = new Source("selected", request => Entity(request.Target));
        var later = new Source("later", _ => throw new InvalidOperationException("No selected-origin fallback is permitted."));
        var resolver = new ResourceFederationResolver(local, [selected, later], (_, _) =>
        {
            if (changeOwner)
            {
                selected.Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement;
            }
            else
            {
                selected.Context = new NativeRegistryContext("test", "urn:test:another-revision");
            }
            return true;
        });

        var error = await Assert.That(async () => await resolver.ReadAsync(
            new(FederationOperation.Entity, Resource + (version ? "/versions/v1" : "")))).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected the source capture to remain fixed across reads.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(selected.Reads).IsEqualTo(1);
        await Assert.That(later.Reads).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ACompleteCollectionCannotMixAnEarlierSourceWhoseCaptureChanged(bool select)
    {
        var local = new Source("local", _ => Collection("""{}"""));
        var remote = new Source("remote", _ =>
        {
            local.Context = new NativeRegistryContext("test", "urn:test:changed-local");
            return Collection("""{"item":{"xid":"/groups/main/resources/item","labels":{"stage":"production"}}}""");
        });
        var resolver = new ResourceFederationResolver(local, [remote], static (_, _) => true);
        var error = await Assert.That(async () => await resolver.ReadAsync(new(FederationOperation.Collection,
            "/groups/main/resources", select ? new("stage", "production") : null))).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a complete collection to retain every consumed source capture.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(local.Reads).IsEqualTo(1);
        await Assert.That(remote.Reads).IsEqualTo(1);
    }

    private static JsonElement Entity(string xid) => RegistryJson.Parse("{\"xid\":\"" + xid + "\"}").RootElement;
    private static JsonElement Collection(string entities) => RegistryJson.Parse(
        """{"kind":"collection","xid":"/groups/main/resources","complete":true,"entities":""" + entities + "}").RootElement;
    private static FederationException Missing() => new(FederationErrorCode.NotFound, "Absent");

    private sealed class Source(string name, Func<FederationReadRequest, JsonElement> read) : IFederationReadSource
    {
        public NativeRegistryContext Context { get; set; } = new("test", "urn:test:" + name);
        public JsonElement Capabilities { get; set; } = RegistryJson.Parse("{}").RootElement;
        internal int Reads { get; private set; }
        internal string? Group { get; init; } = "main";
        internal int GroupChecks { get; private set; }

        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Target == "/groups")
            {
                GroupChecks++;
                var members = Group is null ? "{}" : $$$"""{"{{{Group}}}":{"xid":"/groups/{{{Group}}}"}}""";
                var groups = RegistryJson.Parse("""{"kind":"collection","xid":"/groups","complete":true,"entities":""" + members + "}");
                return ValueTask.FromResult(FederationReadResult.FromMetadata(request.Target, Context, groups.RootElement));
            }
            Reads++;
            return ValueTask.FromResult(FederationReadResult.FromMetadata(request.Target, Context, read(request)));
        }
    }
}
