// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Publication;
using XRegistry.Publication.Server;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public class CapturedMediaAssociationTests
{
    [Test]
    [Arguments("messages", "message", "SRT", false, false, false)]
    [Arguments("messages", "message", "SRT", true, true, false)]
    [Arguments("messages", "message", "sRt", false, true, false)]
    [Arguments("messages", "message", "sRt", true, false, false)]
    [Arguments("notices", "notice", "SRT", false, true, false)]
    [Arguments("notices", "notice", "sRt", true, false, false)]
    [Arguments("messages", "message", "SRT", false, true, true)]
    [Arguments("messages", "message", "sRt", true, false, true)]
    [Arguments("notices", "notice", "SRT", false, false, true)]
    [Arguments("notices", "notice", "sRt", true, true, true)]
    public async Task PublicationRejectsMediaMessageCollectionsWithOrWithoutCounts(
        string plural, string singular, string protocol, bool includeCount, bool existing, bool alias)
    {
        var access = StorageAccess();
        var valid = Capture(protocol, includeCount, hasMessage: false, plural, singular, alias: false)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        var invalid = Capture(protocol, includeCount, hasMessage: true, plural, singular, alias)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        CapturedRegistryReadSource? validated = null;
        var store = new PublicationChannelStore(persistence, access, candidateValidator: async (snapshot, token) =>
        {
            validated = await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
        });
        const string channel = "/publications/team/channels/media";
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await store.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), 0);
        }

        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, invalid.Manifest.GetExactBytes(), Stored(invalid), existing ? 1 : 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Media association failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Message-association diagnostic.");
        await Assert.That(cause.Diagnostic.Path.Contains("/" + plural, StringComparison.Ordinal)).IsTrue();
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation);
            var invalidKey = "publication/v1/objects/" +
                PublicationReferenceComparer.GetReferenceIdentityKey(invalid.Manifest.Registry.Reference);
            await Assert.That(after.Find(invalidKey)).IsNull();
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var retained = await store.OpenChannelAsync(channel);
            await Assert.That(retained.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(retained.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }

        var accepted = await store.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid),
            existing ? 1 : 0);
        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(accepted.Snapshot.Digest);
        var messages = await validated!.ReadAsync(new(FederationOperation.Collection, "/endpoints/e/" + plural));
        var notes = await validated.ReadAsync(new(FederationOperation.Collection, "/endpoints/e/notes"));
        await Assert.That(messages.Metadata.GetProperty("entities").EnumerateObject().Any()).IsFalse();
        await Assert.That(notes.Metadata.GetProperty("entities").EnumerateObject().Count()).IsEqualTo(1);
    }

    [Test]
    [Arguments("messages", "message", false, false)]
    [Arguments("messages", "message", true, true)]
    [Arguments("notices", "notice", false, true)]
    [Arguments("notices", "notice", true, false)]
    public async Task SharedHttpMessagingKeepsItsMessageCollection(
        string plural, string singular, bool includeCount, bool alias)
    {
        var access = StorageAccess();
        var candidate = Capture("HTTP", includeCount, hasMessage: true, plural, singular, alias)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        CapturedRegistryReadSource? validated = null;
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                validated = await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });

        await store.PublishAsync("/publications/team/channels/media", candidate.Manifest.GetExactBytes(),
            Stored(candidate), 0);

        var messages = await validated!.ReadAsync(new(FederationOperation.Collection, "/endpoints/e/" + plural));
        await Assert.That(messages.Metadata.GetProperty("entities").EnumerateObject().Count()).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task MediaPublicationRetainsUnannotatedResources(bool includeCount, bool alias)
    {
        var access = StorageAccess();
        var capture = Capture("SRT", includeCount, hasMessage: true, "notices", "notice", alias,
            includeUrl: true, messageCompatible: false);
        var candidate = capture.PrepareOffline("urn:example:media", access, "/publications/team/objects");
        CapturedRegistryReadSource? validated = null;
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                validated = await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });

        await store.PublishAsync("/publications/team/channels/media", candidate.Manifest.GetExactBytes(),
            Stored(candidate), 0);

        var resources = await validated!.ReadAsync(new(FederationOperation.Collection, "/endpoints/e/notices"));
        await Assert.That(resources.Metadata.GetProperty("entities").EnumerateObject().Count()).IsEqualTo(1);
        await Assert.That(resources.Metadata.GetProperty("entities").GetProperty("m").GetProperty("noticeid").GetString())
            .IsEqualTo("m");
        await Assert.That(validated.GetExactRegistryBytes().SequenceEqual(capture.GetExactRegistryBytes())).IsTrue();
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, false)]
    [Arguments(false, true, true)]
    [Arguments(true, false, false)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    [Arguments(true, true, true)]
    public async Task ConventionalMessagesAreRejectedWithoutResourceAnnotation(
        bool includeCount, bool alias, bool includeUrl)
    {
        var access = StorageAccess();
        var candidate = Capture("SRT", includeCount, hasMessage: true, "messages", "message", alias,
            includeUrl, messageCompatible: false)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = ValidatingStore(persistence, access, new FederationReadBudget());

        var failure = await Assert.That(async () =>
                await store.PublishAsync("/publications/team/channels/media", candidate.Manifest.GetExactBytes(),
                    Stored(candidate), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Media association failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Message-association diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/messages");
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
    }

    [Test]
    [Arguments("messages", "message", false)]
    [Arguments("messages", "message", true)]
    [Arguments("notices", "notice", false)]
    [Arguments("notices", "notice", true)]
    public async Task EmptyCapturedMediaMessagesPermitDiscoveryUrlWithOptionalCount(
        string plural, string singular, bool includeCount)
    {
        var access = StorageAccess();
        var capture = Capture("SRT", includeCount, hasMessage: false, plural, singular, alias: false, includeUrl: true);
        var candidate = capture.PrepareOffline("urn:example:media", access, "/publications/team/objects");
        CapturedRegistryReadSource? validated = null;
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                validated = await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/media";

        var published = await store.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(published.Snapshot.Digest);
        await Assert.That(validated!.GetExactRegistryBytes().SequenceEqual(capture.GetExactRegistryBytes())).IsTrue();
        var messages = await validated.ReadAsync(new(FederationOperation.Collection, "/endpoints/e/" + plural));
        var notes = await validated.ReadAsync(new(FederationOperation.Collection, "/endpoints/e/notes"));
        await Assert.That(messages.Metadata.GetProperty("entities").EnumerateObject().Any()).IsFalse();
        await Assert.That(notes.Metadata.GetProperty("entities").EnumerateObject().Count()).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EmptyMultipleMessageCollectionsPermitDiscoveryUrls(bool includeCount)
    {
        var access = StorageAccess();
        var capture = Capture("SRT", includeCount, hasMessage: false, "notices", "notice", alias: false,
            includeUrl: true, additionalMessages: true);
        var candidate = capture.PrepareOffline("urn:example:media", access, "/publications/team/objects");
        CapturedRegistryReadSource? validated = null;
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                validated = await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });

        await store.PublishAsync("/publications/team/channels/media", candidate.Manifest.GetExactBytes(),
            Stored(candidate), 0);

        var messages = await validated!.ReadAsync(new(FederationOperation.Collection, "/endpoints/e/messages"));
        var notices = await validated.ReadAsync(new(FederationOperation.Collection, "/endpoints/e/notices"));
        await Assert.That(messages.Metadata.GetProperty("entities").EnumerateObject().Any()).IsFalse();
        await Assert.That(notices.Metadata.GetProperty("entities").EnumerateObject().Any()).IsFalse();
        await Assert.That(validated.GetExactRegistryBytes().SequenceEqual(capture.GetExactRegistryBytes())).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task EmptyMessagesCollectionDoesNotHideAnotherMessageType(bool includeCount, bool alias)
    {
        var access = StorageAccess();
        var candidate = Capture("SRT", includeCount, hasMessage: true, "notices", "notice", alias,
            includeUrl: true, additionalMessages: true)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = ValidatingStore(persistence, access, new FederationReadBudget());

        var failure = await Assert.That(async () =>
                await store.PublishAsync("/publications/team/channels/media", candidate.Manifest.GetExactBytes(),
                    Stored(candidate), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Media association failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Message-association diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/notices");
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
    }

    [Test]
    [Arguments("messages", "message", false)]
    [Arguments("messages", "message", true)]
    [Arguments("notices", "notice", false)]
    [Arguments("notices", "notice", true)]
    public async Task CapturedDiscoveryUrlDoesNotPermitMediaMessageAssociations(
        string plural, string singular, bool alias)
    {
        var access = StorageAccess();
        var candidate = Capture("SRT", includeCount: false, hasMessage: true, plural, singular, alias, includeUrl: true)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = ValidatingStore(persistence, access, new FederationReadBudget());
        const string channel = "/publications/team/channels/media";

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Media association failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Message-association diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/" + plural);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task EmptyMediaMessageCollectionUsesAnInclusiveWorkBudget(int delta)
    {
        var access = StorageAccess();
        var candidate = Capture("SRT", includeCount: false, hasMessage: false, "notices", "notice", alias: false)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        const string channel = "/publications/team/channels/media";
        var baselineBudget = new FederationReadBudget();
        var baselineStore = ValidatingStore(new InMemoryRegistryPersistence(), access, baselineBudget);
        await baselineStore.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0);

        var persistence = new InMemoryRegistryPersistence();
        var budget = new FederationReadBudget(new(maxWork: baselineBudget.Work + delta));
        var store = ValidatingStore(persistence, access, budget);
        if (delta < 0)
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a work limit.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.Generation).IsEqualTo(0L);
            await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var published = await store.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0);
            await Assert.That(budget.Work).IsEqualTo(baselineBudget.Work);
            await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(published.Snapshot.Digest);
        }
    }

    [Test]
    [Arguments("messages", "message", true, false, -1)]
    [Arguments("messages", "message", true, false, 0)]
    [Arguments("messages", "message", true, false, 1)]
    [Arguments("notices", "notice", false, true, -1)]
    [Arguments("notices", "notice", false, true, 0)]
    [Arguments("notices", "notice", false, true, 1)]
    public async Task RejectedMediaMessageAssociationUsesAnInclusiveWorkBudget(
        string plural, string singular, bool includeCount, bool alias, int delta)
    {
        var access = StorageAccess();
        var candidate = Capture("SRT", includeCount, hasMessage: true, plural, singular, alias)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        const string channel = "/publications/team/channels/media";
        var baselineBudget = new FederationReadBudget();
        var baselineStore = ValidatingStore(new InMemoryRegistryPersistence(), access, baselineBudget);
        var baselineFailure = await Assert.That(async () =>
                await baselineStore.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Media association failure.");
        await Assert.That(baselineFailure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(baselineFailure.Diagnostic).IsEqualTo("invalid_attribute");
        var baselineCause = baselineFailure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Message-association diagnostic.");
        await Assert.That(baselineCause.Diagnostic.Path.Contains("/" + plural, StringComparison.Ordinal)).IsTrue();

        var persistence = new InMemoryRegistryPersistence();
        var budget = new FederationReadBudget(new(maxWork: baselineBudget.Work + delta));
        var store = ValidatingStore(persistence, access, budget);
        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected candidate rejection.");
        if (delta < 0)
        {
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
            var cause = failure.InnerException as RegistryException
                ?? throw new InvalidOperationException("Expected a Message-association diagnostic.");
            await Assert.That(cause.Diagnostic.Path).IsEqualTo(baselineCause.Diagnostic.Path);
            await Assert.That(budget.Work).IsEqualTo(baselineBudget.Work);
        }
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments("messages", "message", false)]
    [Arguments("notices", "notice", false)]
    [Arguments("notices", "notice", true)]
    public async Task MediaAssociationTraversalReservesItsCompleteWorkBeforeRejecting(
        string plural, string singular, bool alias)
    {
        var access = StorageAccess();
        var candidate = Capture("SRT", includeCount: false, hasMessage: true, plural, singular, alias)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        const string channel = "/publications/team/channels/media";
        var baselineBudget = new FederationReadBudget();
        var baselineStore = ValidatingStore(new InMemoryRegistryPersistence(), access, baselineBudget);
        var baselineFailure = await Assert.That(async () =>
                await baselineStore.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Media association failure.");
        await Assert.That(baselineFailure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var baselineCause = baselineFailure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Message-association diagnostic.");
        await Assert.That(baselineCause.Diagnostic.Path).IsEqualTo("/" + plural);

        var traversalWork = 1L + "/endpoints/e".Length + plural.Length;
        var beforeTraversal = baselineBudget.Work - traversalWork;
        await Assert.That(beforeTraversal > 0).IsTrue();
        foreach (var available in new[] { 0L, traversalWork - 1, traversalWork, traversalWork + 1 })
        {
            var persistence = new InMemoryRegistryPersistence();
            var budget = new FederationReadBudget(new(maxWork: beforeTraversal + available));
            var store = ValidatingStore(persistence, access, budget);
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(channel, candidate.Manifest.GetExactBytes(), Stored(candidate), 0))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected candidate rejection.");

            if (available < traversalWork)
            {
                await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
                await Assert.That(budget.Work).IsEqualTo(beforeTraversal);
            }
            else
            {
                await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
                var cause = failure.InnerException as RegistryException
                    ?? throw new InvalidOperationException("Expected a Message-association diagnostic.");
                await Assert.That(cause.Diagnostic.Path).IsEqualTo(baselineCause.Diagnostic.Path);
                await Assert.That(budget.Work).IsEqualTo(baselineBudget.Work);
            }
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.Generation).IsEqualTo(0L);
            await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancellationBeforeMediaGraphValidationPreservesThePublicationHead(bool existing)
    {
        var access = StorageAccess();
        var valid = Capture("SRT", includeCount: false, hasMessage: false, "notices", "notice", alias: false)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        var invalid = Capture("SRT", includeCount: false, hasMessage: true, "notices", "notice", alias: true)
            .PrepareOffline("urn:example:media", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        const string channel = "/publications/team/channels/media";
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await ValidatingStore(persistence, access, new FederationReadBudget())
                .PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), 0);
        }

        long generation;
        using (var snapshot = await persistence.ReadSnapshotAsync())
        {
            generation = snapshot.Generation;
        }
        using var cancellation = new CancellationTokenSource();
        var budget = new FederationReadBudget();
        var entered = false;
        var store = new PublicationChannelStore(persistence, access, candidateValidator: async (snapshot, token) =>
        {
            entered = true;
            cancellation.Cancel();
            await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: budget, cancellationToken: token);
        });
        await Assert.That(async () => await store.PublishAsync(channel, invalid.Manifest.GetExactBytes(), Stored(invalid),
            existing ? 1 : 0, cancellation.Token)).Throws<OperationCanceledException>();

        await Assert.That(entered).IsTrue();
        await Assert.That(budget.BytesRead).IsEqualTo(0L);
        await Assert.That(budget.ObjectsRead).IsEqualTo(0L);
        await Assert.That(budget.Work).IsEqualTo(0L);
        using (var snapshot = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(generation);
            var invalidKey = "publication/v1/objects/" +
                PublicationReferenceComparer.GetReferenceIdentityKey(invalid.Manifest.Registry.Reference);
            await Assert.That(snapshot.Find(invalidKey)).IsNull();
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var retained = await store.OpenChannelAsync(channel);
            await Assert.That(retained.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(retained.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }
    }

    private static ProducerPublicationCapture Capture(
        string protocol, bool includeCount, bool hasMessage, string plural, string singular, bool alias,
        bool includeUrl = false, bool messageCompatible = true, bool additionalMessages = false)
    {
        var model = JsonNode.Parse("""
            {"groups":{"endpoints":{"singular":"endpoint","attributes":{
              "usage":{"type":"array","item":{"type":"string"}},"protocol":{"type":"string"}},
              "resources":{"notes":{"singular":"note","hasdocument":false}}}}}
            """)!;
        var groupType = model["groups"]!["endpoints"]!;
        groupType["modelcompatiblewith"] = RegistryDomainRules.EndpointModelUri;
        groupType["resources"]![plural] = new JsonObject
        {
            ["singular"] = singular,
            ["hasdocument"] = false
        };
        if (messageCompatible)
        {
            groupType["resources"]![plural]!["modelcompatiblewith"] = RegistryDomainRules.MessageModelUri;
        }
        if (additionalMessages)
        {
            groupType["resources"]!["messages"] = new JsonObject
            {
                ["singular"] = "message",
                ["hasdocument"] = false,
                ["modelcompatiblewith"] = RegistryDomainRules.MessageModelUri
            };
        }

        var group = new JsonObject
        {
            ["endpointid"] = "e",
            ["xid"] = "/endpoints/e",
            ["self"] = "#/endpoints/e",
            ["epoch"] = 1,
            ["createdat"] = Timestamp,
            ["modifiedat"] = Timestamp,
            ["usage"] = new JsonArray("consumer"),
            ["protocol"] = protocol,
            ["notes"] = new JsonObject { ["n"] = Resource("e", "notes", "note", "n") }
        };
        group[plural] = hasMessage
            ? new JsonObject { ["m"] = alias ? Alias(plural, singular) : Resource("e", plural, singular, "m") }
            : new JsonObject();
        if (includeCount)
        {
            group[plural + "count"] = hasMessage ? 1 : 0;
        }
        if (includeUrl)
        {
            group[plural + "url"] = "#/endpoints/e/" + plural;
        }
        if (additionalMessages)
        {
            group["messages"] = new JsonObject();
            if (includeCount) { group["messagescount"] = 0; }
            if (includeUrl) { group["messagesurl"] = "#/endpoints/e/messages"; }
        }
        var endpoints = new JsonObject { ["e"] = group };
        if (hasMessage && alias)
        {
            var target = new JsonObject
            {
                ["endpointid"] = "target",
                ["xid"] = "/endpoints/target",
                ["self"] = "#/endpoints/target",
                ["epoch"] = 1,
                ["createdat"] = Timestamp,
                ["modifiedat"] = Timestamp,
                ["usage"] = new JsonArray("consumer"),
                ["protocol"] = "HTTP",
                ["notes"] = new JsonObject(),
                [plural] = new JsonObject { ["m"] = Resource("target", plural, singular, "m") }
            };
            if (includeCount) { target[plural + "count"] = 1; }
            if (includeUrl) { target[plural + "url"] = "#/endpoints/target/" + plural; }
            if (additionalMessages)
            {
                target["messages"] = new JsonObject();
                if (includeCount) { target["messagescount"] = 0; }
                if (includeUrl) { target["messagesurl"] = "#/endpoints/target/messages"; }
            }
            endpoints["target"] = target;
        }
        var root = new JsonObject
        {
            ["registryid"] = "captured",
            ["specversion"] = "1.0-rc4",
            ["xid"] = "/",
            ["self"] = "#",
            ["epoch"] = 1,
            ["createdat"] = Timestamp,
            ["modifiedat"] = Timestamp,
            ["modelsource"] = model,
            ["capabilities"] = JsonNode.Parse("""
                {"available":{"entities":{"mutable":false},"model":{"mutable":false},"capabilities":{"mutable":false}},
                 "federation":{"resolution":"producer"}}
                """),
            ["endpoints"] = endpoints
        };
        return new ProducerPublicationCapture(Encoding.UTF8.GetBytes(root.ToJsonString()), [], [], []);
    }

    private const string Timestamp = "2025-01-02T03:04:05Z";

    private static JsonObject Alias(string plural, string singular)
    {
        var path = "/endpoints/e/" + plural + "/m";
        var idName = singular + "id";
        return new JsonObject
        {
            [idName] = "m",
            ["xid"] = path,
            ["self"] = "#" + path,
            ["metaurl"] = "#" + path + "/meta",
            ["meta"] = new JsonObject
            {
                [idName] = "m",
                ["xid"] = path + "/meta",
                ["self"] = "#" + path + "/meta",
                ["xref"] = "/endpoints/target/" + plural + "/m"
            }
        };
    }

    private static JsonObject Resource(string group, string plural, string singular, string id)
    {
        var path = "/endpoints/" + group + "/" + plural + "/" + id;
        var version = path + "/versions/v1";
        var idName = singular + "id";
        return new JsonObject
        {
            [idName] = id,
            ["xid"] = path,
            ["self"] = "#" + path,
            ["metaurl"] = "#" + path + "/meta",
            ["meta"] = new JsonObject
            {
                [idName] = id,
                ["xid"] = path + "/meta",
                ["self"] = "#" + path + "/meta",
                ["epoch"] = 1,
                ["createdat"] = Timestamp,
                ["modifiedat"] = Timestamp,
                ["readonly"] = false,
                ["defaultversionid"] = "v1",
                ["defaultversionurl"] = "#" + version
            },
            ["versions"] = new JsonObject
            {
                ["v1"] = new JsonObject
                {
                    [idName] = id,
                    ["versionid"] = "v1",
                    ["xid"] = version,
                    ["self"] = "#" + version,
                    ["isdefault"] = true,
                    ["ancestorid"] = "v1",
                    ["epoch"] = 1,
                    ["createdat"] = Timestamp,
                    ["modifiedat"] = Timestamp
                }
            }
        };
    }

    private static PublicationRegistryAccess StorageAccess() =>
        new("http", "https://publication.test/registry", new Dictionary<string, string>(StringComparer.Ordinal));

    private static PublicationChannelStore ValidatingStore(
        InMemoryRegistryPersistence persistence, PublicationRegistryAccess access, FederationReadBudget budget) =>
        new(persistence, access, candidateValidator: async (snapshot, token) =>
        {
            await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: budget, cancellationToken: token);
        });

    private static PublicationStoredObject[] Stored(ProducerPreparedPublication prepared) =>
        prepared.Objects.Select(item => new PublicationStoredObject(item.Descriptor, item.GetExactBytes())).ToArray();
}
