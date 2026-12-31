// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using TUnit.Core.Enums;
using XRegistry.Publication;
using XRegistry.Publication.Server;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace XRegistry.Publication.Server.Tests;

public class PublicationChannelLifecycleTests
{
    private const string Channel = "/publications/team/channels/stable";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvalidCompositionCannotAdvanceAMaterializedChannel(bool required)
    {
        var fixture = CreateFixture();
        var original = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var manifest = JsonNode.Parse(fixture.Manifest)!.AsObject();
        byte[] bytes = "{}"u8.ToArray();
        const string version = "/publications/team/objects/composition/versions/content";
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var extension = manifest["registry"]!.DeepClone().AsObject();
        extension["reference"]!["version"] = version;
        extension["digest"] = digest;
        extension["size"] = bytes.Length;
        manifest["extensions"] = new JsonObject { [PublicationComposition.ExtensionUri] = extension };
        if (required)
        {
            manifest["requiredExtensions"] = new JsonArray(PublicationComposition.ExtensionUri);
        }
        var validator = new RecordingExtensionValidator(PublicationComposition.ExtensionUri);
        var store = new PublicationChannelStore(fixture.Persistence, StoreRegistry, extensionValidators: [validator]);
        var descriptor = new PublicationByteDescriptor(new(StoreRegistry, version), digest, bytes.Length);
        var objects = fixture.Objects.Append(new PublicationStoredObject(descriptor, bytes)).ToArray();
        var error = await Assert.That(async () => await store.PublishAsync(Channel,
                Encoding.UTF8.GetBytes(manifest.ToJsonString()), objects, original.Channel!.Epoch))
            .Throws<PublicationException>();
        await Assert.That(error!.Path).IsEqualTo(required ? "/requiredExtensions" : "/format");
        await Assert.That(validator.Invocations).IsEqualTo(0);
        var current = await store.OpenChannelAsync(Channel);
        await Assert.That(current.Snapshot.Digest).IsEqualTo(original.Snapshot.Digest);
        await Assert.That(current.Channel!.Epoch).IsEqualTo(original.Channel!.Epoch);
    }
    private const string OtherCase = "/publications/team/channels/Stable";
    private static readonly PublicationRegistryAccess StoreRegistry = new("http",
        "https://publisher.example.test", new Dictionary<string, string>(StringComparer.Ordinal));

    [Test]
    public async Task DeletingAChannelRetainsObjectsAndPreventsIdentityReuse()
    {
        var fixture = CreateFixture();
        var published = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var bundle = await fixture.Store.ReplayOfflineBundleAsync(Channel);
        var before = await ReadStoredObjectsAsync(fixture.Persistence);
        await Assert.That(before.Count).IsEqualTo(2);
        await Assert.That(before.Values.Any(bytes => bytes.SequenceEqual(fixture.Manifest))).IsTrue();
        await Assert.That(before.Values.Any(bytes => bytes.SequenceEqual(fixture.RegistryBytes))).IsTrue();

        await fixture.Store.DeleteChannelAsync("/publications/%74eam/channels/sta%62le", 1);

        await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(bundle.Context.Snapshot.Digest).IsEqualTo(published.Snapshot.Digest);
        var after = await ReadStoredObjectsAsync(fixture.Persistence);
        await Assert.That(after.Count).IsEqualTo(before.Count);
        foreach (var (key, bytes) in before)
        {
            await Assert.That(after.ContainsKey(key)).IsTrue();
            await Assert.That(after[key].SequenceEqual(bytes)).IsTrue();
        }

        var reopened = new PublicationChannelStore(fixture.Persistence, StoreRegistry);
        var failure = await Assert.That(async () =>
                await reopened.PublishAsync("/publications/team/channels/%73table", fixture.Manifest, fixture.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a retired identity rejection.");
        await Assert.That(failure.Code).IsEqualTo("channel_identity_retired");
        await Assert.That(async () => await reopened.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    public async Task DeletedIdentityAndObjectsSurviveDurableStoreReopen()
    {
        var fixture = CreateFixture();
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-retired-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            PublicationOpenRecord selected;
            using (var fileStore = LocalFileStore.Initialize(directory))
            using (var persistence = new LocalRegistryPersistence(fileStore))
            {
                var store = new PublicationChannelStore(persistence, StoreRegistry);
                selected = await store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
                await store.DeleteChannelAsync(Channel, 1);
            }

            using var reopenedFileStore = LocalFileStore.Open(directory);
            using var reopenedPersistence = new LocalRegistryPersistence(reopenedFileStore);
            var reopened = new PublicationChannelStore(reopenedPersistence, StoreRegistry);
            var replay = await reopened.ReplayOfflineBundleAsync(selected);
            await Assert.That(replay.Context.GetExactBytes().SequenceEqual(selected.GetExactBytes())).IsTrue();
            await Assert.That(replay.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
            await Assert.That(replay.Objects.Single().GetExactBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            var retained = await ReadStoredObjectsAsync(reopenedPersistence);
            await Assert.That(retained.Count).IsEqualTo(2);
            await Assert.That(retained.Values.Any(bytes => bytes.SequenceEqual(fixture.Manifest))).IsTrue();
            await Assert.That(retained.Values.Any(bytes => bytes.SequenceEqual(fixture.RegistryBytes))).IsTrue();
            var failure = await Assert.That(async () =>
                    await reopened.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a retained identity history.");
            await Assert.That(failure.Code).IsEqualTo("channel_identity_retired");
            var distinct = await reopened.PublishAsync(OtherCase, fixture.Manifest, fixture.Objects, 0);
            await Assert.That(distinct.Channel!.Resource).IsEqualTo(OtherCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task PinnedOfflineReplaySurvivesChannelUpdateAndDeletion()
    {
        var fixture = CreateFixture();
        var first = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var updatedJson = JsonNode.Parse(Encoding.UTF8.GetString(fixture.Manifest))!.AsObject();
        updatedJson["capture"] = "live-observation";
        var updatedManifest = Encoding.UTF8.GetBytes(updatedJson.ToJsonString());
        var second = await fixture.Store.PublishAsync(Channel, updatedManifest, fixture.Objects, 1);
        await Assert.That(second.Snapshot.Digest).IsNotEqualTo(first.Snapshot.Digest);

        var beforeDeletion = await fixture.Store.ReplayOfflineBundleAsync(first);
        await Assert.That(beforeDeletion.Context.Channel!.Epoch).IsEqualTo(BigInteger.One);
        await Assert.That(beforeDeletion.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(beforeDeletion.Objects.Single().GetExactBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();

        await fixture.Store.DeleteChannelAsync(Channel, 2);
        var firstReplay = await fixture.Store.ReplayOfflineBundleAsync(first);
        var secondReplay = await fixture.Store.ReplayOfflineBundleAsync(second);
        await Assert.That(firstReplay.Context.GetExactBytes().SequenceEqual(first.GetExactBytes())).IsTrue();
        await Assert.That(firstReplay.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(secondReplay.Context.GetExactBytes().SequenceEqual(second.GetExactBytes())).IsTrue();
        await Assert.That(secondReplay.GetExactManifestBytes().SequenceEqual(updatedManifest)).IsTrue();
        await Assert.That(secondReplay.Objects.Single().GetExactBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChannelReplayKeepsItsSelectionWhenTheChannelChangesDuringReplay(bool delete)
    {
        var fixture = CreateFixture();
        var first = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var updatedJson = JsonNode.Parse(Encoding.UTF8.GetString(fixture.Manifest))!.AsObject();
        updatedJson["capture"] = "live-observation";
        var updatedManifest = Encoding.UTF8.GetBytes(updatedJson.ToJsonString());
        var persistence = new InterveningSnapshotPersistence(fixture.Persistence, async () =>
        {
            if (delete)
            {
                await fixture.Store.DeleteChannelAsync(Channel, 1);
            }
            else
            {
                await fixture.Store.PublishAsync(Channel, updatedManifest, fixture.Objects, 1);
            }
        });
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var replay = await store.ReplayOfflineBundleAsync(Channel);

        await Assert.That(persistence.Intervened).IsTrue();
        await Assert.That(replay.Context.Channel!.Epoch).IsEqualTo(BigInteger.One);
        await Assert.That(replay.Context.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
        await Assert.That(replay.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(replay.Objects.Single().GetExactBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        if (delete)
        {
            await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var current = await fixture.Store.OpenChannelAsync(Channel);
            await Assert.That(current.Channel!.Epoch).IsEqualTo(new BigInteger(2));
            await Assert.That(current.Snapshot.Digest).IsNotEqualTo(first.Snapshot.Digest);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoreReadBindingKeepsItsSelectionWhenTheChannelChangesDuringOpen(bool delete)
    {
        var fixture = CreateFixture();
        var first = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var updatedJson = JsonNode.Parse(Encoding.UTF8.GetString(fixture.Manifest))!.AsObject();
        updatedJson["capture"] = "live-observation";
        var updatedManifest = Encoding.UTF8.GetBytes(updatedJson.ToJsonString());
        var persistence = new InterveningSnapshotPersistence(fixture.Persistence, async () =>
        {
            if (delete)
            {
                await fixture.Store.DeleteChannelAsync(Channel, 1);
            }
            else
            {
                await fixture.Store.PublishAsync(Channel, updatedManifest, fixture.Objects, 1);
            }
        });
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var reader = new PublicationReadClient((_, _) => ValueTask.FromResult(store.OpenReadBinding()));

        var opened = await reader.OpenChannelAsync(StoreRegistry, Channel);

        await Assert.That(persistence.Intervened).IsTrue();
        await Assert.That(opened.OpenRecord.Channel!.Epoch).IsEqualTo(BigInteger.One);
        await Assert.That(opened.OpenRecord.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        if (delete)
        {
            await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var current = await fixture.Store.OpenChannelAsync(Channel);
            await Assert.That(current.Channel!.Epoch).IsEqualTo(new BigInteger(2));
            await Assert.That(current.Snapshot.Digest).IsNotEqualTo(first.Snapshot.Digest);
        }
    }

    [Test]
    [Arguments("scope", "inconsistent_snapshot")]
    [Arguments("registry", "inconsistent_snapshot")]
    [Arguments("completeness", "inconsistent_snapshot")]
    [Arguments("snapshot-digest", "stored_object_mismatch")]
    [Arguments("snapshot-identity", "snapshot_missing")]
    public async Task PinnedOfflineReplayRejectsMismatchedContextWithoutSubstitution(
        string changedField, string expectedCode)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var wrongDigest = "sha256:" + new string('0', 64);
        var scope = changedField == "scope" ? "urn:publication:other" : selected.Scope;
        var registry = changedField == "registry"
            ? selected.Registry with { Digest = wrongDigest }
            : selected.Registry;
        var completeness = changedField == "completeness" ? "linked" : selected.Completeness;
        var snapshot = changedField switch
        {
            "snapshot-digest" => selected.Snapshot with { Digest = wrongDigest },
            "snapshot-identity" => selected.Snapshot with
            {
                Reference = selected.Snapshot.Reference with
                {
                    Version = selected.Snapshot.Reference.Version.Replace("/team/", "/Team/", StringComparison.Ordinal)
                }
            },
            _ => selected.Snapshot
        };
        var changed = PublicationOpenRecord.Create(scope, snapshot, registry, completeness, selected.Channel);
        await fixture.Store.DeleteChannelAsync(Channel, 1);

        var failure = await Assert.That(async () => await fixture.Store.ReplayOfflineBundleAsync(changed))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a pinned replay rejection.");
        await Assert.That(failure.Code).IsEqualTo(expectedCode);
        var original = await fixture.Store.ReplayOfflineBundleAsync(selected);
        await Assert.That(original.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
    }

    [Test]
    public async Task PinnedOfflineReplayRejectsMissingObjectsAndConstituentSources()
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var wire = JsonNode.Parse(selected.GetExactBytes())!;
        wire["sources"] = new JsonArray(new JsonObject
        {
            ["registry"] = wire["channel"]!["reference"]!["registry"]!.DeepClone(),
            ["snapshot"] = wire["snapshot"]!.DeepClone()
        });
        var withSources = PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(wire.ToJsonString()));
        var unsupported = await Assert.That(async () => await fixture.Store.ReplayOfflineBundleAsync(withSources))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected constituent sources to be rejected.");
        await Assert.That(unsupported.Code).IsEqualTo("bundle_incomplete");
        await Assert.That(unsupported.Path).IsEqualTo("/sources");

        var objects = await ReadStoredObjectsAsync(fixture.Persistence);
        var registryKey = objects.Single(item => item.Value.SequenceEqual(fixture.RegistryBytes)).Key;
        await fixture.Store.DeleteChannelAsync(Channel, 1);
        using (var snapshot = await fixture.Persistence.ReadSnapshotAsync())
        using (var candidate = await fixture.Persistence.PrepareAsync(snapshot.Generation,
            [RegistryMutation.Delete(registryKey)]))
        {
            await candidate.CommitAsync();
        }

        var missing = await Assert.That(async () => await fixture.Store.ReplayOfflineBundleAsync(selected))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected the missing object to be rejected.");
        await Assert.That(missing.Code).IsEqualTo("bundle_object_missing");
    }

    [Test]
    public async Task PinnedOfflineReplayRejectsLinkedAndCanceledSelections()
    {
        var fixture = CreateFixture();
        var linkedJson = JsonNode.Parse(Encoding.UTF8.GetString(fixture.Manifest))!.AsObject();
        linkedJson["completeness"] = "linked";
        var linked = await fixture.Store.PublishAsync(Channel, Encoding.UTF8.GetBytes(linkedJson.ToJsonString()),
            fixture.Objects, 0);
        var incomplete = await Assert.That(async () => await fixture.Store.ReplayOfflineBundleAsync(linked))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected linked replay to be rejected.");
        await Assert.That(incomplete.Code).IsEqualTo("bundle_incomplete");
        await Assert.That(incomplete.Path).IsEqualTo("/completeness");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () => await fixture.Store.ReplayOfflineBundleAsync(linked, cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task PinnedOfflineReplayObservesCancellationAfterTheLastObjectRead()
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var objects = await ReadStoredObjectsAsync(fixture.Persistence);
        var registryKey = objects.Single(item => item.Value.SequenceEqual(fixture.RegistryBytes)).Key;
        using var cancellation = new CancellationTokenSource();
        var persistence = new CancelAtObjectEofPersistence(fixture.Persistence, registryKey, cancellation);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        await Assert.That(async () => await store.ReplayOfflineBundleAsync(selected, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        var replay = await fixture.Store.ReplayOfflineBundleAsync(selected);
        await Assert.That(replay.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoreReadBindingObservesCancellationAfterTheLastRetainedRead(bool channel)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var reference = channel ? selected.Snapshot.Reference : selected.Registry.Reference;
        var key = "publication/v1/objects/" + PublicationReferenceComparer.GetReferenceIdentityKey(reference);
        using var cancellation = new CancellationTokenSource();
        var persistence = new CancelAtObjectEofPersistence(fixture.Persistence, key, cancellation);
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        await using var binding = store.OpenReadBinding();

        if (channel)
        {
            await Assert.That(async () => await binding.ReadChannelMetadataAsync(Channel, cancellation.Token))
                .Throws<OperationCanceledException>();
        }
        else
        {
            await Assert.That(async () => await binding.OpenVersionDocumentAsync(
                selected.Registry.Reference.Version, cancellation.Token)).Throws<OperationCanceledException>();
        }
        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Snapshot.Digest)
            .IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    public async Task DirectChannelOpenObservesCancellationAfterTheLastManifestRead()
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var key = "publication/v1/objects/" + PublicationReferenceComparer.GetReferenceIdentityKey(
            selected.Snapshot.Reference);
        using var cancellation = new CancellationTokenSource();
        var persistence = new CancelAtObjectEofPersistence(fixture.Persistence, key, cancellation);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var error = await Assert.That(async () => await store.OpenChannelAsync(Channel, cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Snapshot.Digest)
            .IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    [Arguments("channel")]
    [Arguments("binding-channel")]
    [Arguments("binding-version")]
    [Arguments("replay")]
    public async Task RetainedReadsStopAfterCancellationDuringSnapshotAcquisition(string operation)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        using var cancellation = new CancellationTokenSource();
        var persistence = new CancelAfterSnapshotPersistence(fixture.Persistence, cancellation);
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        await using var binding = store.OpenReadBinding();

        var error = await Assert.That(async () =>
        {
            switch (operation)
            {
                case "channel":
                    await store.OpenChannelAsync(Channel, cancellation.Token);
                    break;
                case "binding-channel":
                    await binding.ReadChannelMetadataAsync(Channel, cancellation.Token);
                    break;
                case "binding-version":
                    await binding.OpenVersionDocumentAsync(selected.Registry.Reference.Version, cancellation.Token);
                    break;
                case "replay":
                    await store.ReplayOfflineBundleAsync(selected, cancellation.Token);
                    break;
            }
        }).Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(persistence.RecordReads).IsZero();
        await Assert.That(persistence.SnapshotDisposed).IsTrue();
    }

    [Test]
    [Arguments("channel")]
    [Arguments("binding-channel")]
    [Arguments("binding-version")]
    [Arguments("replay")]
    public async Task RetainedReadsObserveCancellationDuringSnapshotDisposal(string operation)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        using var cancellation = new CancellationTokenSource();
        var persistence = new CancelAfterSnapshotPersistence(fixture.Persistence, cancellation, cancelOnDispose: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        await using var binding = store.OpenReadBinding();

        var error = await Assert.That(async () =>
        {
            switch (operation)
            {
                case "channel":
                    await store.OpenChannelAsync(Channel, cancellation.Token);
                    break;
                case "binding-channel":
                    await binding.ReadChannelMetadataAsync(Channel, cancellation.Token);
                    break;
                case "binding-version":
                    await binding.OpenVersionDocumentAsync(selected.Registry.Reference.Version, cancellation.Token);
                    break;
                case "replay":
                    await store.ReplayOfflineBundleAsync(selected, cancellation.Token);
                    break;
            }
        }).Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(persistence.RecordReads).IsGreaterThan(0);
        await Assert.That(persistence.SnapshotDisposed).IsTrue();
    }

    [Test]
    [Arguments("channel")]
    [Arguments("binding-channel")]
    [Arguments("binding-version")]
    [Arguments("replay")]
    public async Task RetainedReadPreservesReadAndBothCleanupFailures(string operation)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new FaultingCleanupPersistence(fixture.Persistence, failRead: true,
            failStreamDispose: true, failSnapshotDispose: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await Assert.That(async () => await ReadRetainedAsync(store, selected, operation))
            .Throws<IOException>() ?? throw new InvalidOperationException("Expected the retained read to fail.");

        await Assert.That(ReferenceEquals(failure, persistence.ReadFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.StreamDisposeFailure"],
            persistence.StreamDisposeFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.StreamDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Snapshot.Digest)
            .IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    [Arguments("channel")]
    [Arguments("binding-channel")]
    [Arguments("binding-version")]
    [Arguments("replay")]
    public async Task RetainedReadPreservesTruncationAndBothCleanupFailures(string operation)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new FaultingCleanupPersistence(fixture.Persistence, truncate: true,
            failStreamDispose: true, failSnapshotDispose: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await Assert.That(async () => await ReadRetainedAsync(store, selected, operation))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a truncated read.");

        await Assert.That(failure.Code).IsEqualTo("stored_object_truncated");
        await Assert.That(ReferenceEquals(failure.Data["Publication.StreamDisposeFailure"],
            persistence.StreamDisposeFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.StreamDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
    }

    [Test]
    [Arguments("channel", "snapshot_missing")]
    [Arguments("binding-channel", "snapshot_missing")]
    [Arguments("binding-version", "object_not_found")]
    [Arguments("replay", "snapshot_missing")]
    public async Task RetainedReadPreservesMissingObjectAndSnapshotCleanupFailure(string operation, string code)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new FaultingCleanupPersistence(fixture.Persistence, hideObjects: true,
            failSnapshotDispose: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await Assert.That(async () => await ReadRetainedAsync(store, selected, operation))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a missing object.");

        await Assert.That(failure.Code).IsEqualTo(code);
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.StreamDisposals).IsZero();
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
    }

    [Test]
    [Arguments("channel", "stream")]
    [Arguments("channel", "snapshot")]
    [Arguments("channel", "both")]
    [Arguments("binding-channel", "stream")]
    [Arguments("binding-channel", "snapshot")]
    [Arguments("binding-channel", "both")]
    [Arguments("binding-version", "stream")]
    [Arguments("binding-version", "snapshot")]
    [Arguments("binding-version", "both")]
    [Arguments("replay", "stream")]
    [Arguments("replay", "snapshot")]
    [Arguments("replay", "both")]
    public async Task RetainedReadReportsCleanupFailureAfterSuccessfulContentRead(string operation, string cleanup)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new FaultingCleanupPersistence(fixture.Persistence,
            failStreamDispose: cleanup is "stream" or "both",
            failSnapshotDispose: cleanup is "snapshot" or "both");
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await Assert.That(async () => await ReadRetainedAsync(store, selected, operation))
            .Throws<IOException>() ?? throw new InvalidOperationException("Expected cleanup to fail.");

        var expected = cleanup == "snapshot" ? persistence.SnapshotDisposeFailure : persistence.StreamDisposeFailure;
        await Assert.That(ReferenceEquals(failure, expected)).IsTrue();
        await Assert.That(persistence.StreamDisposals)
            .IsEqualTo(operation == "replay" && cleanup == "snapshot" ? 2 : 1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        if (cleanup == "both")
        {
            await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
                persistence.SnapshotDisposeFailure)).IsTrue();
        }
    }

    [Test]
    [Arguments("channel")]
    [Arguments("binding-channel")]
    [Arguments("binding-version")]
    [Arguments("replay")]
    public async Task RetainedReadPreservesCancellationAndBothCleanupFailures(string operation)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        using var cancellation = new CancellationTokenSource();
        var persistence = new FaultingCleanupPersistence(fixture.Persistence, failStreamDispose: true,
            failSnapshotDispose: true, cancelOnRead: cancellation);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await Assert.That(async () =>
                await ReadRetainedAsync(store, selected, operation, cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(failure.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(ReferenceEquals(failure.Data["Publication.StreamDisposeFailure"],
            persistence.StreamDisposeFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.StreamDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
    }

    [Test]
    [Arguments("channel")]
    [Arguments("binding-channel")]
    [Arguments("binding-version")]
    [Arguments("replay")]
    public async Task RetainedReadPreservesCancellationAndCleanupFailureAfterSnapshotAcquisition(string operation)
    {
        var fixture = CreateFixture();
        var selected = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        using var cancellation = new CancellationTokenSource();
        var canceled = new CancelAfterSnapshotPersistence(fixture.Persistence, cancellation);
        var persistence = new FaultingCleanupPersistence(canceled, failSnapshotDispose: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await Assert.That(async () =>
                await ReadRetainedAsync(store, selected, operation, cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(failure.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(canceled.RecordReads).IsZero();
        await Assert.That(canceled.SnapshotDisposed).IsTrue();
        await Assert.That(persistence.StreamDisposals).IsZero();
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
    }

    [Test]
    public async Task PinnedOfflinePackageRequiresRegisteredExtensionValidation()
    {
        const string extensionUri = "urn:publication:test-extension";
        const string extensionVersion = "/publications/team/objects/extension/versions/content";
        const string viewVersion = "/publications/team/documents/manual/versions/v1";
        const string documentVersion = "/publications/team/objects/manual/versions/content";
        var fixture = CreateFixture();
        var extensionBytes = Encoding.UTF8.GetBytes("""{"extension":"retained"}""");
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(extensionBytes)).ToLowerInvariant();
        var extensionDescriptor = new PublicationByteDescriptor(
            new PublicationVersionReference(StoreRegistry, extensionVersion), digest, extensionBytes.Length);
        var documentBytes = Encoding.UTF8.GetBytes("retained document bytes");
        var documentDigest = "sha256:" + Convert.ToHexString(SHA256.HashData(documentBytes)).ToLowerInvariant();
        var documentDescriptor = new PublicationByteDescriptor(
            new PublicationVersionReference(StoreRegistry, documentVersion), documentDigest, documentBytes.Length);
        var manifest = JsonNode.Parse(Encoding.UTF8.GetString(fixture.Manifest))!.AsObject();
        var extension = manifest["registry"]!.DeepClone().AsObject();
        extension["reference"]!["version"] = extensionVersion;
        extension["digest"] = digest;
        extension["size"] = extensionBytes.Length;
        var document = manifest["registry"]!.DeepClone().AsObject();
        document["reference"]!["version"] = documentVersion;
        document["digest"] = documentDigest;
        document["size"] = documentBytes.Length;
        manifest["documents"] = new JsonArray(new JsonObject
        {
            ["viewVersion"] = viewVersion,
            ["originRegistry"] = "https://origin.example.test",
            ["originVersion"] = viewVersion,
            ["base"] = "https://origin.example.test/documents/manual/",
            ["content"] = document
        });
        manifest["extensions"] = new JsonObject { [extensionUri] = extension };
        manifest["requiredExtensions"] = new JsonArray(extensionUri);
        var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        var objects = fixture.Objects
            .Append(new PublicationStoredObject(extensionDescriptor, extensionBytes))
            .Append(new PublicationStoredObject(documentDescriptor, documentBytes)).ToArray();
        var writerValidator = new RecordingExtensionValidator(extensionUri);
        var writer = new PublicationChannelStore(fixture.Persistence, StoreRegistry,
            extensionValidators: [writerValidator]);
        var selected = await writer.PublishAsync(Channel, manifestBytes, objects, 0);
        await Assert.That(writerValidator.Invocations).IsEqualTo(1);
        await Assert.That(writerValidator.Received!.SequenceEqual(extensionBytes)).IsTrue();
        await Assert.That(writerValidator.SnapshotDigest).IsEqualTo(selected.Snapshot.Digest);
        await fixture.Store.DeleteChannelAsync(Channel, 1);
        await using (var binding = fixture.Store.OpenReadBinding())
        {
            foreach (var (version, expected) in new[]
            {
                (selected.Snapshot.Reference.Version, manifestBytes),
                (selected.Registry.Reference.Version, fixture.RegistryBytes),
                (documentVersion, documentBytes),
                (extensionVersion, extensionBytes)
            })
            {
                await using var stream = await binding.OpenVersionDocumentAsync(version);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                await Assert.That(buffer.ToArray().SequenceEqual(expected)).IsTrue();
            }
        }
        var bundle = await fixture.Store.ReplayOfflineBundleAsync(selected);
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-package-" + Guid.NewGuid().ToString("N"));
        try
        {
            await bundle.WritePackageAsync(directory);
            var unsupported = await Assert.That(async () => await PublicationPackage.OpenDirectoryAsync(directory))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected an unsupported extension.");
            await Assert.That(unsupported.Code).IsEqualTo("unsupported_required_extension");

            var validator = new RecordingExtensionValidator(extensionUri);
            var opened = await PublicationPackage.OpenDirectoryAsync(directory, extensionValidators: [validator]);
            await Assert.That(validator.Invocations).IsEqualTo(1);
            await Assert.That(validator.Received!.SequenceEqual(extensionBytes)).IsTrue();
            await Assert.That(validator.SnapshotDigest).IsEqualTo(selected.Snapshot.Digest);
            await Assert.That(opened.GetExactManifestBytes().SequenceEqual(manifestBytes)).IsTrue();
            await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            await Assert.That((await opened.ReadDocumentAsync(viewVersion)).SequenceEqual(documentBytes)).IsTrue();
        }
        finally
        {
            if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); }
        }
    }

    [Test]
    public async Task DeletedCaseVariantIsDistinctAndCannotDeleteTheCurrentChannel()
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        await fixture.Store.DeleteChannelAsync(Channel, 1);

        var replacement = await fixture.Store.PublishAsync(OtherCase, fixture.Manifest, fixture.Objects, 0);
        await Assert.That(replacement.Channel!.Resource).IsEqualTo(OtherCase);
        var conflict = await Assert.That(async () => await fixture.Store.DeleteChannelAsync(Channel, 1))
            .Throws<PublicationChannelConflictException>() ?? throw new InvalidOperationException("Expected an epoch conflict.");
        await Assert.That(conflict.ActualEpoch is null).IsTrue();
        await Assert.That((await fixture.Store.OpenChannelAsync(OtherCase)).Channel!.Epoch).IsEqualTo(BigInteger.One);
        await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();

        await fixture.Store.DeleteChannelAsync(OtherCase, 1);
        var retired = await Assert.That(async () =>
                await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected the original identity to remain retired.");
        await Assert.That(retired.Code).IsEqualTo("channel_identity_retired");
    }

    [Test]
    public async Task StaleDeletePreservesTheCurrentHeadAndDoesNotRetireTheChannel()
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var current = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 1);

        var conflict = await Assert.That(async () => await fixture.Store.DeleteChannelAsync(Channel, 1))
            .Throws<PublicationChannelConflictException>() ?? throw new InvalidOperationException("Expected an epoch conflict.");

        await Assert.That(conflict.ExpectedEpoch).IsEqualTo(BigInteger.One);
        await Assert.That(conflict.ActualEpoch == new BigInteger(2)).IsTrue();
        var retained = await fixture.Store.OpenChannelAsync(Channel);
        await Assert.That(retained.Channel!.Epoch).IsEqualTo(new BigInteger(2));
        await Assert.That(retained.Snapshot.Digest).IsEqualTo(current.Snapshot.Digest);
        var next = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 2);
        await Assert.That(next.Channel!.Epoch).IsEqualTo(new BigInteger(3));
    }

    [Test]
    [Arguments(1)]
    [Arguments(8)]
    public async Task DeleteRetriesUnrelatedGenerationChangesWithoutInventingAnEpochConflict(int conflicts)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new GenerationConflictPersistence(fixture.Persistence, conflicts);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        if (conflicts == 8)
        {
            await Assert.That(async () => await store.DeleteChannelAsync(Channel, 1))
                .Throws<RegistryConcurrencyException>();
            await Assert.That(persistence.Attempts).IsEqualTo(8);
            await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
            var next = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 1);
            await Assert.That(next.Channel!.Epoch).IsEqualTo(new BigInteger(2));
        }
        else
        {
            await store.DeleteChannelAsync(Channel, 1);
            await Assert.That(persistence.Attempts).IsEqualTo(2);
            await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
            var retired = await Assert.That(async () =>
                    await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a retired identity.");
            await Assert.That(retired.Code).IsEqualTo("channel_identity_retired");
        }
    }

    [Test]
    public async Task DeleteDoesNotRetryAnUnknownCommitOutcome()
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new UnknownOutcomePersistence(fixture.Persistence);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        await Assert.That(async () => await store.DeleteChannelAsync(Channel, 1))
            .Throws<RegistryCommitOutcomeUnknownException>();

        await Assert.That(persistence.Attempts).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    public async Task CanceledDeleteLeavesTheChannelAvailable()
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.That(async () => await fixture.Store.DeleteChannelAsync(Channel, 1, cancellation.Token))
            .Throws<OperationCanceledException>();

        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
        await fixture.Store.DeleteChannelAsync(Channel, 1);
        await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments("publish", "candidate")]
    [Arguments("publish", "snapshot")]
    [Arguments("publish", "both")]
    [Arguments("delete", "candidate")]
    [Arguments("delete", "snapshot")]
    [Arguments("delete", "both")]
    public async Task CommittedMutationReportsCleanupFailureWithoutRetry(string operation, string cleanup)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new MutationCleanupPersistence(fixture.Persistence,
            failCandidateDispose: cleanup is "candidate" or "both",
            failSnapshotDispose: cleanup is "snapshot" or "both");
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await Assert.That(async () => await ApplyMutationAsync(store, fixture, operation))
            .Throws<PublicationChannelCommittedCleanupException>()
            ?? throw new InvalidOperationException("Expected a committed cleanup failure.");

        await Assert.That(failure.ChannelResource).IsEqualTo(Channel);
        var expected = cleanup == "snapshot"
            ? (Exception)persistence.SnapshotDisposeFailure : persistence.CandidateDisposeFailure;
        await Assert.That(ReferenceEquals(failure.InnerException, expected)).IsTrue();
        if (cleanup is "candidate" or "both")
        {
            await Assert.That(ReferenceEquals(failure.Data["Publication.CommitDisposeFailure"],
                persistence.CandidateDisposeFailure)).IsTrue();
        }
        if (cleanup is "snapshot" or "both")
        {
            await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
                persistence.SnapshotDisposeFailure)).IsTrue();
        }
        await Assert.That(persistence.SnapshotReads).IsEqualTo(1);
        await Assert.That(persistence.PrepareCalls).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        if (operation == "publish")
        {
            await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch)
                .IsEqualTo(new BigInteger(2));
        }
        else
        {
            await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
    }

    [Test]
    [Arguments("publish", "conflict")]
    [Arguments("publish", "unknown")]
    [Arguments("delete", "conflict")]
    [Arguments("delete", "unknown")]
    public async Task FailedMutationPreservesCommitAndCleanupFailuresWithoutRetry(string operation, string outcome)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        Exception commitFailure = outcome == "conflict"
            ? new RegistryConcurrencyException()
            : new RegistryCommitOutcomeUnknownException("The test commit outcome is unknown.");
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failCandidateDispose: true,
            failSnapshotDispose: true, commitFailure: commitFailure);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));

        await Assert.That(ReferenceEquals(failure, commitFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.CommitDisposeFailure"],
            persistence.CandidateDisposeFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.SnapshotReads).IsEqualTo(1);
        await Assert.That(persistence.PrepareCalls).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [Arguments("publish")]
    [Arguments("delete")]
    public async Task UnknownOutcomeAfterCommitIsNotRetriedOrReportedAsKnown(string operation)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var unknown = new RegistryCommitOutcomeUnknownException("The response was lost after the commit.");
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failCandidateDispose: true,
            failSnapshotDispose: true, commitFailure: unknown, throwAfterCommit: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));

        await Assert.That(ReferenceEquals(failure, unknown)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.CommitDisposeFailure"],
            persistence.CandidateDisposeFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.SnapshotReads).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        if (operation == "publish")
        {
            await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch)
                .IsEqualTo(new BigInteger(2));
        }
        else
        {
            await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task UnknownPublishOutcomeCanBeReconciledByReadingBackHeadAndEpoch(bool committed, bool competingPublisher)
    {
        var fixture = CreateFixture();
        var initial = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var proposed = JsonNode.Parse(fixture.Manifest)!.AsObject();
        proposed["capture"] = "live-observation";
        var proposedBytes = Encoding.UTF8.GetBytes(proposed.ToJsonString());
        var expectedDigest = "sha256:" + Convert.ToHexString(SHA256.HashData(proposedBytes)).ToLowerInvariant();
        var unknown = new RegistryCommitOutcomeUnknownException("The update outcome could not be confirmed.");
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failCandidateDispose: false,
            failSnapshotDispose: false, commitFailure: unknown, throwAfterCommit: committed);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(async () =>
            await store.PublishAsync(Channel, proposedBytes, fixture.Objects, initial.Channel!.Epoch));
        await Assert.That(ReferenceEquals(failure, unknown)).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);

        var readBack = await fixture.Store.OpenChannelAsync(Channel);
        await Assert.That(readBack.Snapshot.Digest).IsEqualTo(committed ? expectedDigest : initial.Snapshot.Digest);
        await Assert.That(readBack.Channel!.Epoch).IsEqualTo(committed ? new BigInteger(2) : BigInteger.One);
        if (readBack.Snapshot.Digest != expectedDigest)
        {
            if (competingPublisher)
            {
                byte[] competingBytes = [.. fixture.Manifest, (byte)'\n'];
                var winner = await fixture.Store.PublishAsync(Channel, competingBytes, fixture.Objects, readBack.Channel.Epoch);
                await Assert.That(winner.Snapshot.Digest).IsNotEqualTo(expectedDigest);
                await Assert.That(winner.Snapshot.Digest).IsNotEqualTo(initial.Snapshot.Digest);
                await Assert.That(async () =>
                    await fixture.Store.PublishAsync(Channel, proposedBytes, fixture.Objects, readBack.Channel.Epoch))
                    .Throws<PublicationChannelConflictException>();
                var retained = await fixture.Store.OpenChannelAsync(Channel);
                await Assert.That(retained.Snapshot.Digest).IsEqualTo(winner.Snapshot.Digest);
                await Assert.That(retained.Channel!.Epoch).IsEqualTo(winner.Channel!.Epoch);
                return;
            }
            var retried = await fixture.Store.PublishAsync(Channel, proposedBytes, fixture.Objects, readBack.Channel.Epoch);
            await Assert.That(retried.Snapshot.Digest).IsEqualTo(expectedDigest);
            await Assert.That(retried.Channel!.Epoch).IsEqualTo(new BigInteger(2));
        }
    }

    [Test]
    [Arguments("publish")]
    [Arguments("delete")]
    public async Task PersistenceReportedCommittedCleanupFailureKeepsTheChannelOutcome(string operation)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var committed = new RegistryCommittedCleanupException(new IOException("Persistence cleanup failed."));
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failCandidateDispose: true,
            failSnapshotDispose: true, commitFailure: committed, throwAfterCommit: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await Assert.That(async () => await ApplyMutationAsync(store, fixture, operation))
            .Throws<PublicationChannelCommittedCleanupException>()
            ?? throw new InvalidOperationException("Expected a channel cleanup failure.");

        await Assert.That(failure is RegistryCommittedCleanupException).IsTrue();
        await Assert.That(failure.ChannelResource).IsEqualTo(Channel);
        await Assert.That(ReferenceEquals(failure.InnerException, committed)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.CommitDisposeFailure"],
            persistence.CandidateDisposeFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        if (operation == "publish")
        {
            await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch)
                .IsEqualTo(new BigInteger(2));
        }
        else
        {
            await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
    }

    [Test]
    [Arguments("publish")]
    [Arguments("delete")]
    public async Task ConflictDoesNotRetryWhenSnapshotCleanupFails(string operation)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var conflict = new RegistryConcurrencyException();
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failSnapshotDispose: true,
            commitFailure: conflict);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));

        await Assert.That(ReferenceEquals(failure, conflict)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.SnapshotReads).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [Arguments("publish", "prepare", "Registry.PersistenceCleanupFailure")]
    [Arguments("publish", "commit", "Registry.PersistenceCleanupFailure")]
    [Arguments("delete", "prepare", "Registry.PersistenceCleanupFailure")]
    [Arguments("delete", "commit", "Registry.PersistenceCleanupFailure")]
    [Arguments("publish", "prepare", "Registry.CommitDisposeFailure")]
    [Arguments("publish", "commit", "Registry.RequestDisposeFailure")]
    [Arguments("delete", "prepare", "Registry.SnapshotDisposeFailure")]
    [Arguments("delete", "commit", "Registry.CommitDisposeFailure")]
    public async Task PersistenceConflictWithCleanupFailureIsNotRetried(string operation, string phase, string cleanupKey)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var cleanupFailure = new IOException("Persistence cleanup failed.");
        var conflict = new RegistryConcurrencyException();
        conflict.Data[cleanupKey] = cleanupFailure;
        var persistence = new MutationCleanupPersistence(fixture.Persistence,
            prepareFailure: phase == "prepare" ? conflict : null,
            commitFailure: phase == "commit" ? conflict : null);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));

        await Assert.That(ReferenceEquals(failure, conflict)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data[cleanupKey], cleanupFailure)).IsTrue();
        await Assert.That(persistence.SnapshotReads).IsEqualTo(1);
        await Assert.That(persistence.PrepareCalls).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsEqualTo(phase == "commit" ? 1 : 0);
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(phase == "commit" ? 1 : 0);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [RunOn(OS.Windows)]
    [Arguments("publish", "prepare")]
    [Arguments("publish", "commit")]
    [Arguments("delete", "prepare")]
    [Arguments("delete", "commit")]
    public async Task FilePersistenceConflictWithCleanupFailureIsNotRetried(string operation, string phase)
    {
        var fixture = CreateFixture();
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var fileStore = LocalFileStore.Initialize(directory);
            using var persistence = new LocalRegistryPersistence(fileStore);
            using var seedBody = new MemoryStream([9]);
            using (var seed = await fileStore.PrepareAsync(0,
                [StorageMutation.Put("/seed", "{}"u8.ToArray(), seedBody)]))
            {
                fileStore.Commit(seed);
            }
            var original = new PublicationChannelStore(persistence, StoreRegistry);
            await original.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);

            using var concurrent = new InterleavingCleanupPersistence(persistence, fileStore, directory, phase);
            var store = new PublicationChannelStore(concurrent, StoreRegistry);
            var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));
            concurrent.ReleaseLockedFile();

            await Assert.That(concurrent.CompetingCommitFailure?.Failure).IsEqualTo(StorageFailure.CommitCleanupFailed);
            var conflict = failure as RegistryConcurrencyException
                ?? throw new InvalidOperationException("Expected a generation conflict.", failure);
            var storageFailure = conflict.InnerException as StorageException
                ?? throw new InvalidOperationException("Expected the storage conflict as the cause.", conflict);
            await Assert.That(storageFailure.Failure).IsEqualTo(StorageFailure.GenerationMismatch);
            await Assert.That(storageFailure.Data["Storage.OperationDisposeFailure"] is IOException).IsTrue();
            await Assert.That(ReferenceEquals(
                conflict.Data[RegistryConcurrencyException.PersistenceCleanupFailureDataKey], storageFailure)).IsTrue();
            await Assert.That(concurrent.SnapshotReads).IsEqualTo(1);
            await Assert.That(concurrent.PrepareCalls).IsEqualTo(1);
            await Assert.That(concurrent.CommitCalls).IsEqualTo(phase == "commit" ? 1 : 0);
            await Assert.That((await original.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.Find("/unrelated") is not null).IsTrue();
            await Assert.That(Directory.GetFiles(Path.Combine(directory, "staging")).Length).IsZero();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments("publish", "prepare")]
    [Arguments("publish", "commit")]
    [Arguments("delete", "prepare")]
    [Arguments("delete", "commit")]
    public async Task FilePersistenceRetriesAnOrdinaryConflict(string operation, string phase)
    {
        var fixture = CreateFixture();
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var fileStore = LocalFileStore.Initialize(directory);
            using var persistence = new LocalRegistryPersistence(fileStore);
            using var seedBody = new MemoryStream([9]);
            using (var seed = await fileStore.PrepareAsync(0,
                [StorageMutation.Put("/seed", "{}"u8.ToArray(), seedBody)]))
            {
                fileStore.Commit(seed);
            }
            var original = new PublicationChannelStore(persistence, StoreRegistry);
            await original.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);

            using var concurrent = new InterleavingCleanupPersistence(persistence, fileStore, directory, phase,
                failCleanup: false);
            var store = new PublicationChannelStore(concurrent, StoreRegistry);
            await ApplyMutationAsync(store, fixture, operation);

            await Assert.That(concurrent.CompetingCommitFailure).IsNull();
            await Assert.That(concurrent.SnapshotReads).IsEqualTo(2);
            await Assert.That(concurrent.PrepareCalls).IsEqualTo(2);
            await Assert.That(concurrent.CommitCalls).IsEqualTo(phase == "commit" ? 2 : 1);
            if (operation == "publish")
            {
                await Assert.That((await original.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(new BigInteger(2));
            }
            else
            {
                await Assert.That(async () => await original.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
            }
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.Find("/unrelated") is not null).IsTrue();
            await Assert.That(Directory.GetFiles(Path.Combine(directory, "staging")).Length).IsZero();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments("publish", "conflict")]
    [Arguments("publish", "failure")]
    [Arguments("delete", "conflict")]
    [Arguments("delete", "failure")]
    public async Task PrepareFailurePreservesSnapshotCleanupAndStops(string operation, string kind)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        Exception prepareFailure = kind == "conflict"
            ? new RegistryConcurrencyException() : new IOException("Preparation failed.");
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failSnapshotDispose: true,
            prepareFailure: prepareFailure);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));

        await Assert.That(ReferenceEquals(failure, prepareFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.SnapshotReads).IsEqualTo(1);
        await Assert.That(persistence.PrepareCalls).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsZero();
        await Assert.That(persistence.CandidateDisposals).IsZero();
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [Arguments("publish")]
    [Arguments("delete")]
    public async Task PrepareConflictsRetryEightTimesWhenCleanupSucceeds(string operation)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var conflict = new RegistryConcurrencyException();
        var persistence = new MutationCleanupPersistence(fixture.Persistence, prepareFailure: conflict);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));

        await Assert.That(ReferenceEquals(failure, conflict)).IsTrue();
        await Assert.That(persistence.SnapshotReads).IsEqualTo(9);
        await Assert.That(persistence.PrepareCalls).IsEqualTo(8);
        await Assert.That(persistence.CommitCalls).IsZero();
        await Assert.That(persistence.CandidateDisposals).IsZero();
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(9);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [Arguments("publish", "snapshot")]
    [Arguments("publish", "candidate")]
    [Arguments("delete", "snapshot")]
    [Arguments("delete", "candidate")]
    public async Task MutationRejectsMissingPersistenceResults(string operation, string missing)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new MutationCleanupPersistence(fixture.Persistence,
            failSnapshotDispose: missing == "candidate", returnNullSnapshot: missing == "snapshot",
            returnNullCandidate: missing == "candidate");
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));

        await Assert.That(failure is InvalidOperationException).IsTrue();
        await Assert.That(failure.Message).IsEqualTo(missing == "snapshot"
            ? "The publication persistence returned no snapshot."
            : "The publication persistence returned no commit candidate.");
        await Assert.That(persistence.SnapshotReads).IsEqualTo(1);
        await Assert.That(persistence.PrepareCalls).IsEqualTo(missing == "candidate" ? 1 : 0);
        await Assert.That(persistence.CommitCalls).IsZero();
        if (missing == "candidate")
        {
            await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
                persistence.SnapshotDisposeFailure)).IsTrue();
            await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        }
        else
        {
            await Assert.That(persistence.SnapshotDisposals).IsZero();
        }
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [Arguments("publish", false)]
    [Arguments("publish", true)]
    [Arguments("delete", false)]
    [Arguments("delete", true)]
    public async Task FinalConflictRereadPreservesBothSnapshotCleanupFailures(string operation, bool failRead)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var conflict = new RegistryConcurrencyException();
        var readFailure = new IOException("The conflict reread failed.");
        var retrySnapshotFailure = new IOException("The retry snapshot disposal failed.");
        var latestSnapshotFailure = new IOException("The conflict reread snapshot disposal failed.");
        var persistence = new MutationCleanupPersistence(fixture.Persistence, commitFailure: conflict,
            snapshotDisposeFailureAt: index => index switch
            {
                8 => retrySnapshotFailure,
                9 => latestSnapshotFailure,
                _ => null
            },
            snapshotReadFailureAt: index => failRead && index == 9 ? readFailure : null);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation));

        await Assert.That(ReferenceEquals(failure, failRead ? readFailure : latestSnapshotFailure)).IsTrue();
        if (failRead)
        {
            await Assert.That(ReferenceEquals(failure.Data["Publication.ConflictSnapshotDisposeFailure"],
                latestSnapshotFailure)).IsTrue();
        }
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            retrySnapshotFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.PreviousConcurrencyConflict"], conflict)).IsTrue();
        await Assert.That(persistence.SnapshotReads).IsEqualTo(9);
        await Assert.That(persistence.PrepareCalls).IsEqualTo(8);
        await Assert.That(persistence.CommitCalls).IsEqualTo(8);
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(8);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(9);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    public async Task PublishPreservesReadAndBothCleanupFailuresBeforeCommit()
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var persistence = new FaultingCleanupPersistence(fixture.Persistence, failRead: true,
            failStreamDispose: true, failSnapshotDispose: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, "publish"));

        await Assert.That(ReferenceEquals(failure, persistence.ReadFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.StreamDisposeFailure"],
            persistence.StreamDisposeFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.StreamDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [Arguments("publish")]
    [Arguments("delete")]
    public async Task MutationCancellationAfterPrepareAbandonsCandidateBeforeCommit(string operation)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        using var cancellation = new CancellationTokenSource();
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failCandidateDispose: true,
            failSnapshotDispose: true, cancelAfterPrepare: cancellation);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation, cancellation.Token));

        await Assert.That(failure is OperationCanceledException).IsTrue();
        await Assert.That(((OperationCanceledException)failure).CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(ReferenceEquals(failure.Data["Publication.CommitDisposeFailure"],
            persistence.CandidateDisposeFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(persistence.PrepareCalls).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsZero();
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [Arguments("publish")]
    [Arguments("delete")]
    public async Task MutationCancellationAfterSnapshotAcquisitionStopsBeforeRecordReads(string operation)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        using var cancellation = new CancellationTokenSource();
        var canceled = new CancelAfterSnapshotPersistence(fixture.Persistence, cancellation);
        var persistence = new FaultingCleanupPersistence(canceled, failSnapshotDispose: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var failure = await CaptureFailureAsync(() => ApplyMutationAsync(store, fixture, operation, cancellation.Token));

        await Assert.That(failure is OperationCanceledException).IsTrue();
        await Assert.That(((OperationCanceledException)failure).CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
            persistence.SnapshotDisposeFailure)).IsTrue();
        await Assert.That(canceled.RecordReads).IsZero();
        await Assert.That(canceled.SnapshotDisposed).IsTrue();
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(BigInteger.One);
    }

    [Test]
    [Arguments("publish", false)]
    [Arguments("publish", true)]
    [Arguments("delete", false)]
    [Arguments("delete", true)]
    public async Task CancellationAfterCommitDoesNotReportAnUncommittedMutation(string operation, bool failCleanup)
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        using var cancellation = new CancellationTokenSource();
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failCandidateDispose: failCleanup,
            cancelAfterCommit: cancellation);
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        if (failCleanup)
        {
            var failure = await Assert.That(async () =>
                    await ApplyMutationAsync(store, fixture, operation, cancellation.Token))
                .Throws<PublicationChannelCommittedCleanupException>()
                ?? throw new InvalidOperationException("Expected a committed cleanup failure.");
            await Assert.That(ReferenceEquals(failure.InnerException, persistence.CandidateDisposeFailure)).IsTrue();
        }
        else
        {
            await ApplyMutationAsync(store, fixture, operation, cancellation.Token);
        }

        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        if (operation == "publish")
        {
            await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Channel!.Epoch)
                .IsEqualTo(new BigInteger(2));
        }
        else
        {
            await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
    }

    [Test]
    public async Task StalePublishEpochTakesPrecedenceOverAnImmutableScopeChange()
    {
        var fixture = CreateFixture();
        var differentScope = CreateFixture("urn:publication:other");
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var current = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 1);

        var conflict = await Assert.That(async () =>
                await fixture.Store.PublishAsync(Channel, differentScope.Manifest, differentScope.Objects, 1))
            .Throws<PublicationChannelConflictException>() ?? throw new InvalidOperationException("Expected an epoch conflict.");
        await Assert.That(conflict.ExpectedEpoch).IsEqualTo(BigInteger.One);
        await Assert.That(conflict.ActualEpoch == new BigInteger(2)).IsTrue();

        var scopeFailure = await Assert.That(async () =>
                await fixture.Store.PublishAsync(Channel, differentScope.Manifest, differentScope.Objects, 2))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected the scope change to be rejected.");
        await Assert.That(scopeFailure.Code).IsEqualTo("invalid_attribute");
        var retained = await fixture.Store.OpenChannelAsync(Channel);
        await Assert.That(retained.Channel!.Epoch).IsEqualTo(new BigInteger(2));
        await Assert.That(retained.Snapshot.Digest).IsEqualTo(current.Snapshot.Digest);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequiredExtensionPreflightPreservesConflictAndSnapshotCleanupFailure(bool stale)
    {
        const string extensionUri = "urn:example:preflight";
        var fixture = CreateFixture();
        var previous = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var candidate = RequiredExtensionManifest(fixture, extensionUri);
        var validator = new RecordingExtensionValidator(extensionUri);
        var persistence = new MutationCleanupPersistence(fixture.Persistence, failSnapshotDispose: true);
        var store = new PublicationChannelStore(persistence, StoreRegistry, extensionValidators: [validator]);
        var before = await ReadStoredObjectsAsync(fixture.Persistence);

        if (stale)
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(Channel, candidate, fixture.Objects, 0))
                .Throws<PublicationChannelConflictException>()
                ?? throw new InvalidOperationException("Expected an epoch conflict.");
            await Assert.That(failure.ActualEpoch).IsEqualTo(BigInteger.One);
            await Assert.That(ReferenceEquals(failure.Data["Publication.SnapshotDisposeFailure"],
                persistence.SnapshotDisposeFailure)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(Channel, candidate, fixture.Objects, 1))
                .Throws<IOException>() ?? throw new InvalidOperationException("Expected a snapshot cleanup failure.");
            await Assert.That(ReferenceEquals(failure, persistence.SnapshotDisposeFailure)).IsTrue();
        }

        await Assert.That(persistence.SnapshotReads).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await Assert.That(persistence.PrepareCalls).IsZero();
        await Assert.That(validator.Invocations).IsZero();
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Snapshot.Digest)
            .IsEqualTo(previous.Snapshot.Digest);
        var after = await ReadStoredObjectsAsync(fixture.Persistence);
        await Assert.That(after.Count).IsEqualTo(before.Count);
        foreach (var (key, bytes) in before)
        {
            await Assert.That(after[key].SequenceEqual(bytes)).IsTrue();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequiredExtensionPreflightStopsOnSnapshotCancellation(bool cancelOnDispose)
    {
        const string extensionUri = "urn:example:preflight";
        var fixture = CreateFixture();
        var previous = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var candidate = RequiredExtensionManifest(fixture, extensionUri);
        var validator = new RecordingExtensionValidator(extensionUri);
        using var cancellation = new CancellationTokenSource();
        var persistence = new CancelAfterSnapshotPersistence(fixture.Persistence, cancellation, cancelOnDispose);
        var store = new PublicationChannelStore(persistence, StoreRegistry, extensionValidators: [validator]);
        using var before = await fixture.Persistence.ReadSnapshotAsync();
        var generation = before.Generation;

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate, fixture.Objects, 1, cancellation.Token))
            .Throws<OperationCanceledException>()
            ?? throw new InvalidOperationException("Expected cancellation during preflight.");

        await Assert.That(failure.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(persistence.SnapshotDisposed).IsTrue();
        await Assert.That(validator.Invocations).IsZero();
        await Assert.That((await fixture.Store.OpenChannelAsync(Channel)).Snapshot.Digest)
            .IsEqualTo(previous.Snapshot.Digest);
        using var after = await fixture.Persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(generation);
    }

    [Test]
    public async Task InvalidRetiredIdentityMetadataCannotBeReplaced()
    {
        var fixture = CreateFixture();
        await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        await fixture.Store.DeleteChannelAsync(Channel, 1);

        string key;
        using (var snapshot = await fixture.Persistence.ReadSnapshotAsync())
        {
            key = snapshot.EnumerateRecords().Single(static record =>
                record.Key.StartsWith("publication/v1/retired-channels/", StringComparison.Ordinal)).Key;
            using var candidate = await fixture.Persistence.PrepareAsync(snapshot.Generation,
                [RegistryMutation.PutWithoutDocument(key, RegistryJson.Parse(
                    """{"format":"xregistry-publication-retired-channel/1","identity":"different"}"""))]);
            await candidate.CommitAsync();
        }

        using var corrupted = await fixture.Persistence.ReadSnapshotAsync();
        var generation = corrupted.Generation;
        var failure = await Assert.That(async () =>
                await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid retirement metadata.");
        await Assert.That(failure.Code).IsEqualTo("invalid_retired_channel_record");
        using var after = await fixture.Persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(generation);
        await Assert.That(after.Find(key)!.Metadata.RootElement.GetProperty("identity").GetString()).IsEqualTo("different");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConcurrentDeleteAndPublishHaveOneWinner(bool deleteWins)
    {
        var fixture = CreateFixture();
        var original = await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0);
        var barrier = new SnapshotBarrierPersistence(fixture.Persistence, deleteWins);
        var store = new PublicationChannelStore(barrier, StoreRegistry);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        async Task<bool> DeleteAsync()
        {
            try
            {
                await store.DeleteChannelAsync(Channel, 1, cancellation.Token);
                return true;
            }
            catch (PublicationChannelConflictException conflict)
            {
                await Assert.That(conflict.Diagnostic.Code).IsEqualTo("mismatched_epoch");
                return false;
            }
        }

        async Task<bool> PublishAsync()
        {
            try
            {
                await store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 1, cancellation.Token);
                return true;
            }
            catch (PublicationChannelConflictException conflict)
            {
                await Assert.That(conflict.Diagnostic.Code).IsEqualTo("mismatched_epoch");
                return false;
            }
        }

        var outcomes = await Task.WhenAll(DeleteAsync(), PublishAsync());
        await Assert.That(outcomes[0]).IsEqualTo(deleteWins);
        await Assert.That(outcomes[1]).IsEqualTo(!deleteWins);
        if (outcomes[0])
        {
            await Assert.That(async () => await fixture.Store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
            var retired = await Assert.That(async () =>
                    await fixture.Store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 0))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a retired identity.");
            await Assert.That(retired.Code).IsEqualTo("channel_identity_retired");
        }
        else
        {
            var current = await fixture.Store.OpenChannelAsync(Channel);
            await Assert.That(current.Channel!.Epoch).IsEqualTo(new BigInteger(2));
            await Assert.That(current.Snapshot.Digest).IsEqualTo(original.Snapshot.Digest);
        }
    }

    private static Fixture CreateFixture(string scope = "urn:publication:test")
    {
        var registryBytes = Encoding.UTF8.GetBytes("""{"xid":"/"}""");
        var registryReference = new PublicationVersionReference(StoreRegistry,
            "/publications/team/objects/registry/versions/content");
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(registryBytes)).ToLowerInvariant();
        var registryDescriptor = new PublicationByteDescriptor(registryReference, digest, registryBytes.Length);
        var manifest = new JsonObject
        {
            ["format"] = "xregistry-publication/1",
            ["scope"] = scope,
            ["capture"] = "assembled",
            ["completeness"] = "offline-complete",
            ["registry"] = new JsonObject
            {
                ["reference"] = new JsonObject
                {
                    ["registry"] = new JsonObject
                    {
                        ["binding"] = StoreRegistry.Binding,
                        ["endpoint"] = StoreRegistry.Endpoint
                    },
                    ["version"] = registryReference.Version
                },
                ["digest"] = digest,
                ["size"] = registryBytes.Length
            },
            ["documents"] = new JsonArray()
        };
        var persistence = new InMemoryRegistryPersistence();
        return new(persistence, new PublicationChannelStore(persistence, StoreRegistry),
            Encoding.UTF8.GetBytes(manifest.ToJsonString()), registryBytes,
            [new PublicationStoredObject(registryDescriptor, registryBytes)]);
    }

    private static byte[] RequiredExtensionManifest(Fixture fixture, string extensionUri)
    {
        var source = PublicationManifest.Parse(fixture.Manifest);
        return PublicationManifest.Create(source.Scope, "assembled", "offline-complete", source.Registry, [],
            extensions: new Dictionary<string, PublicationByteDescriptor> { [extensionUri] = source.Registry },
            requiredExtensions: [extensionUri]).GetExactBytes();
    }

    private static async Task<Dictionary<string, byte[]>> ReadStoredObjectsAsync(IRegistryPersistence persistence)
    {
        using var snapshot = await persistence.ReadSnapshotAsync();
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var record in snapshot.EnumerateRecords()
            .Where(static record => record.Key.StartsWith("publication/v1/objects/", StringComparison.Ordinal)))
        {
            using var source = snapshot.OpenDocument(record.Key);
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer);
            result.Add(record.Key, buffer.ToArray());
        }
        return result;
    }

    private static async Task ReadRetainedAsync(PublicationChannelStore store, PublicationOpenRecord selected,
        string operation, CancellationToken cancellationToken = default)
    {
        await using var binding = store.OpenReadBinding();
        switch (operation)
        {
            case "channel":
                await store.OpenChannelAsync(Channel, cancellationToken);
                break;
            case "binding-channel":
                await binding.ReadChannelMetadataAsync(Channel, cancellationToken);
                break;
            case "binding-version":
                await using (await binding.OpenVersionDocumentAsync(selected.Registry.Reference.Version, cancellationToken)) { }
                break;
            case "replay":
                await store.ReplayOfflineBundleAsync(selected, cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static async Task ApplyMutationAsync(PublicationChannelStore store, Fixture fixture, string operation,
        CancellationToken cancellationToken = default)
    {
        switch (operation)
        {
            case "publish":
                await store.PublishAsync(Channel, fixture.Manifest, fixture.Objects, 1, cancellationToken);
                break;
            case "delete":
                await store.DeleteChannelAsync(Channel, 1, cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static async Task<Exception> CaptureFailureAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception failure) { return failure; }
        throw new InvalidOperationException("Expected the operation to fail.");
    }

    private sealed record Fixture(InMemoryRegistryPersistence Persistence, PublicationChannelStore Store,
        byte[] Manifest, byte[] RegistryBytes, PublicationStoredObject[] Objects);

    private sealed class InterleavingCleanupPersistence(
        IRegistryPersistence inner, LocalFileStore store, string directory, string phase, bool failCleanup = true)
        : IRegistryPersistence, IDisposable
    {
        private FileStream? _held;
        private StorageCandidate? _rival;
        private bool _interfered;
        public bool IsReadOnly => inner.IsReadOnly;
        public int SnapshotReads { get; private set; }
        public int PrepareCalls { get; private set; }
        public int CommitCalls { get; private set; }
        public StorageException? CompetingCommitFailure { get; private set; }

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            SnapshotReads++;
            return await inner.ReadSnapshotAsync(cancellationToken);
        }

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            PrepareCalls++;
            if (!_interfered && phase == "prepare")
            {
                await CommitCompetingChangeAsync(expectedGeneration, cancellationToken);
            }
            var candidate = await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            try
            {
                if (!_interfered && phase == "commit")
                {
                    await CommitCompetingChangeAsync(expectedGeneration, cancellationToken);
                }
                return new CountedCommit(candidate, this);
            }
            catch
            {
                candidate.Dispose();
                throw;
            }
        }

        private async Task CommitCompetingChangeAsync(long generation, CancellationToken cancellationToken)
        {
            _interfered = true;
            using var body = new MemoryStream([9]);
            _rival = await store.PrepareAsync(generation,
                [StorageMutation.Put("/unrelated", "{}"u8.ToArray(), body)], cancellationToken);
            if (!failCleanup)
            {
                store.Commit(_rival, cancellationToken);
                return;
            }
            var stagedFile = Directory.GetFiles(Path.Combine(directory, "staging")).Single();
            _held = System.IO.File.Open(stagedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                store.Commit(_rival, cancellationToken);
                throw new InvalidOperationException("The competing commit did not report a cleanup failure.");
            }
            catch (StorageException failure) when (failure.Failure == StorageFailure.CommitCleanupFailed)
            {
                CompetingCommitFailure = failure;
            }
        }

        public void ReleaseLockedFile()
        {
            _held?.Dispose();
            _held = null;
        }

        public void Dispose()
        {
            ReleaseLockedFile();
            _rival?.Dispose();
        }

        private sealed class CountedCommit(IRegistryCommit inner, InterleavingCleanupPersistence owner) : IRegistryCommit
        {
            public ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
            {
                owner.CommitCalls++;
                return inner.CommitAsync(cancellationToken);
            }

            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class RecordingExtensionValidator(string extensionUri) : IPublicationExtensionValidator
    {
        public string ExtensionUri => extensionUri;
        public int Invocations { get; private set; }
        public byte[]? Received { get; private set; }
        public string? SnapshotDigest { get; private set; }

        public ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot, ReadOnlyMemory<byte> exactExtensionBytes,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations++;
            Received = exactExtensionBytes.ToArray();
            SnapshotDigest = snapshot.OpenRecord.Snapshot.Digest;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CancelAtObjectEofPersistence(IRegistryPersistence inner, string key,
        CancellationTokenSource cancellation) : IRegistryPersistence
    {
        public bool IsReadOnly => inner.IsReadOnly;

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            new CancelAtObjectEofSnapshot(await inner.ReadSnapshotAsync(cancellationToken), key, cancellation);

        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default) =>
            inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
    }

    private sealed class FaultingCleanupPersistence(IRegistryPersistence inner, bool failRead = false,
        bool failStreamDispose = false, bool failSnapshotDispose = false, CancellationTokenSource? cancelOnRead = null,
        bool truncate = false, bool hideObjects = false)
        : IRegistryPersistence
    {
        public bool IsReadOnly => inner.IsReadOnly;
        public IOException ReadFailure { get; } = new("The retained read failed.");
        public IOException StreamDisposeFailure { get; } = new("The retained stream disposal failed.");
        public IOException SnapshotDisposeFailure { get; } = new("The retained snapshot disposal failed.");
        public int StreamDisposals { get; private set; }
        public int SnapshotDisposals { get; private set; }
        private bool FailRead => failRead;
        private bool FailStreamDispose => failStreamDispose;
        private bool FailSnapshotDispose => failSnapshotDispose;
        private CancellationTokenSource? CancelOnRead => cancelOnRead;
        private bool Truncate => truncate;
        private bool HideObjects => hideObjects;

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            new FaultingSnapshot(await inner.ReadSnapshotAsync(cancellationToken), this);

        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default) =>
            inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);

        private sealed class FaultingSnapshot(IRegistrySnapshot inner, FaultingCleanupPersistence owner) : IRegistrySnapshot
        {
            public long Generation => inner.Generation;
            public RegistryRecord? Find(string key) =>
                owner.HideObjects && key.StartsWith("publication/v1/objects/", StringComparison.Ordinal)
                    ? null : inner.Find(key);
            public IEnumerable<RegistryRecord> GetChildren(string key) => inner.GetChildren(key);
            public IEnumerable<RegistryRecord> EnumerateRecords() => inner.EnumerateRecords();
            public Stream OpenDocument(string key, CancellationToken cancellationToken = default)
            {
                using var source = inner.OpenDocument(key, cancellationToken);
                using var buffer = new MemoryStream();
                source.CopyTo(buffer);
                return new FaultingStream(owner.Truncate ? [] : buffer.ToArray(), owner);
            }

            public void Dispose()
            {
                inner.Dispose();
                owner.SnapshotDisposals++;
                if (owner.FailSnapshotDispose) { throw owner.SnapshotDisposeFailure; }
            }
        }

        private sealed class FaultingStream(byte[] bytes, FaultingCleanupPersistence owner)
            : MemoryStream(bytes, writable: false)
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (owner.FailRead) { return ValueTask.FromException<int>(owner.ReadFailure); }
                owner.CancelOnRead?.Cancel();
                return base.ReadAsync(buffer, CancellationToken.None);
            }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing)
                {
                    owner.StreamDisposals++;
                    if (owner.FailStreamDispose) { throw owner.StreamDisposeFailure; }
                }
            }
        }
    }

    private sealed class MutationCleanupPersistence(IRegistryPersistence inner, bool failCandidateDispose = false,
        bool failSnapshotDispose = false, Exception? commitFailure = null, CancellationTokenSource? cancelAfterPrepare = null,
        CancellationTokenSource? cancelAfterCommit = null, Func<int, Exception?>? snapshotDisposeFailureAt = null,
        Func<int, Exception?>? snapshotReadFailureAt = null, bool throwAfterCommit = false,
        Exception? prepareFailure = null, bool returnNullSnapshot = false, bool returnNullCandidate = false)
        : IRegistryPersistence
    {
        public bool IsReadOnly => inner.IsReadOnly;
        public RegistryConcurrencyException CandidateDisposeFailure { get; } = new();
        public IOException SnapshotDisposeFailure { get; } = new("The mutation snapshot disposal failed.");
        public int SnapshotReads { get; private set; }
        public int PrepareCalls { get; private set; }
        public int CommitCalls { get; private set; }
        public int CandidateDisposals { get; private set; }
        public int SnapshotDisposals { get; private set; }
        private bool FailCandidateDispose => failCandidateDispose;
        private bool FailSnapshotDispose => failSnapshotDispose;
        private Exception? CommitFailure => commitFailure;
        private CancellationTokenSource? CancelAfterPrepare => cancelAfterPrepare;
        private CancellationTokenSource? CancelAfterCommit => cancelAfterCommit;
        private Func<int, Exception?>? SnapshotDisposeFailureAt => snapshotDisposeFailureAt;
        private Func<int, Exception?>? SnapshotReadFailureAt => snapshotReadFailureAt;
        private bool ThrowAfterCommit => throwAfterCommit;
        private Exception? PrepareFailure => prepareFailure;
        private bool ReturnNullSnapshot => returnNullSnapshot;
        private bool ReturnNullCandidate => returnNullCandidate;

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            SnapshotReads++;
            if (ReturnNullSnapshot) { return null!; }
            return new MutationSnapshot(await inner.ReadSnapshotAsync(cancellationToken), this, SnapshotReads);
        }

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            PrepareCalls++;
            if (PrepareFailure is { } failure) { throw failure; }
            if (ReturnNullCandidate) { return null!; }
            var candidate = await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            CancelAfterPrepare?.Cancel();
            return new MutationCommit(candidate, this);
        }

        private sealed class MutationSnapshot(IRegistrySnapshot inner, MutationCleanupPersistence owner, int index)
            : IRegistrySnapshot
        {
            public long Generation => inner.Generation;
            public RegistryRecord? Find(string key)
            {
                if (owner.SnapshotReadFailureAt?.Invoke(index) is { } failure) { throw failure; }
                return inner.Find(key);
            }
            public IEnumerable<RegistryRecord> GetChildren(string key) => inner.GetChildren(key);
            public IEnumerable<RegistryRecord> EnumerateRecords() => inner.EnumerateRecords();
            public Stream OpenDocument(string key, CancellationToken cancellationToken = default) =>
                inner.OpenDocument(key, cancellationToken);
            public void Dispose()
            {
                inner.Dispose();
                owner.SnapshotDisposals++;
                var failure = owner.SnapshotDisposeFailureAt?.Invoke(index)
                    ?? (owner.FailSnapshotDispose ? owner.SnapshotDisposeFailure : null);
                if (failure is not null) { throw failure; }
            }
        }

        private sealed class MutationCommit(IRegistryCommit inner, MutationCleanupPersistence owner) : IRegistryCommit
        {
            public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
            {
                owner.CommitCalls++;
                if (!owner.ThrowAfterCommit && owner.CommitFailure is { } failure) { throw failure; }
                var generation = await inner.CommitAsync(CancellationToken.None);
                owner.CancelAfterCommit?.Cancel();
                if (owner.CommitFailure is { } afterCommitFailure) { throw afterCommitFailure; }
                return generation;
            }

            public void Dispose()
            {
                inner.Dispose();
                owner.CandidateDisposals++;
                if (owner.FailCandidateDispose) { throw owner.CandidateDisposeFailure; }
            }
        }
    }

    private sealed class CancelAfterSnapshotPersistence(IRegistryPersistence inner, CancellationTokenSource cancellation,
        bool cancelOnDispose = false)
        : IRegistryPersistence
    {
        public bool IsReadOnly => inner.IsReadOnly;
        public int RecordReads { get; private set; }
        public bool SnapshotDisposed { get; private set; }

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.ReadSnapshotAsync(CancellationToken.None);
            if (!cancelOnDispose) { cancellation.Cancel(); }
            return new ObservingSnapshot(snapshot, this);
        }

        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default) =>
            inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);

        private void CompleteSnapshotDisposal()
        {
            SnapshotDisposed = true;
            if (cancelOnDispose) { cancellation.Cancel(); }
        }

        private sealed class ObservingSnapshot(IRegistrySnapshot inner, CancelAfterSnapshotPersistence owner)
            : IRegistrySnapshot
        {
            public long Generation => inner.Generation;
            public RegistryRecord? Find(string key) { owner.RecordReads++; return inner.Find(key); }
            public IEnumerable<RegistryRecord> GetChildren(string key)
            {
                owner.RecordReads++;
                return inner.GetChildren(key);
            }
            public IEnumerable<RegistryRecord> EnumerateRecords()
            {
                owner.RecordReads++;
                return inner.EnumerateRecords();
            }
            public Stream OpenDocument(string key, CancellationToken cancellationToken = default)
            {
                owner.RecordReads++;
                return inner.OpenDocument(key, cancellationToken);
            }
            public void Dispose()
            {
                inner.Dispose();
                owner.CompleteSnapshotDisposal();
            }
        }
    }

    private sealed class InterveningSnapshotPersistence(IRegistryPersistence inner, Func<Task> onSecondRead)
        : IRegistryPersistence
    {
        private int _reads;
        public bool IsReadOnly => inner.IsReadOnly;
        public bool Intervened { get; private set; }

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            if (++_reads == 2)
            {
                await onSecondRead();
                Intervened = true;
            }
            return await inner.ReadSnapshotAsync(cancellationToken);
        }

        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default) =>
            inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
    }

    private sealed class CancelAtObjectEofSnapshot(IRegistrySnapshot inner, string key,
        CancellationTokenSource cancellation) : IRegistrySnapshot
    {
        public long Generation => inner.Generation;
        public RegistryRecord? Find(string recordKey) => inner.Find(recordKey);
        public IEnumerable<RegistryRecord> GetChildren(string collectionKey) => inner.GetChildren(collectionKey);
        public IEnumerable<RegistryRecord> EnumerateRecords() => inner.EnumerateRecords();

        public Stream OpenDocument(string recordKey, CancellationToken cancellationToken = default)
        {
            var source = inner.OpenDocument(recordKey, cancellationToken);
            if (!string.Equals(recordKey, key, StringComparison.Ordinal))
            {
                return source;
            }

            using (source)
            using (var buffer = new MemoryStream())
            {
                source.CopyTo(buffer);
                return new CancelAtEofStream(buffer.ToArray(), cancellation);
            }
        }

        public void Dispose() => inner.Dispose();
    }

    private sealed class CancelAtEofStream(byte[] bytes, CancellationTokenSource cancellation)
        : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span);
            if (read == 0) { cancellation.Cancel(); }
            return ValueTask.FromResult(read);
        }
    }

    private sealed class GenerationConflictPersistence(InMemoryRegistryPersistence inner, int conflicts) : IRegistryPersistence
    {
        public bool IsReadOnly => inner.IsReadOnly;
        public int Attempts { get; private set; }

        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (Attempts <= conflicts)
            {
                using var snapshot = await inner.ReadSnapshotAsync(cancellationToken);
                using var unrelated = await inner.PrepareAsync(snapshot.Generation,
                    [RegistryMutation.PutWithoutDocument("publication/test-unrelated", RegistryJson.Parse("{}"))],
                    cancellationToken);
                await unrelated.CommitAsync(cancellationToken);
            }
            return await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
        }
    }

    private sealed class UnknownOutcomePersistence(InMemoryRegistryPersistence inner) : IRegistryPersistence
    {
        public bool IsReadOnly => inner.IsReadOnly;
        public int Attempts { get; private set; }

        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            Attempts++;
            return new UnknownCommit(await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken));
        }
    }

    private sealed class UnknownCommit(IRegistryCommit inner) : IRegistryCommit
    {
        public ValueTask<long> CommitAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromException<long>(new RegistryCommitOutcomeUnknownException("The test commit outcome is unknown."));

        public void Dispose() => inner.Dispose();
    }

    private sealed class SnapshotBarrierPersistence(InMemoryRegistryPersistence inner, bool deleteWins) : IRegistryPersistence
    {
        private readonly TaskCompletionSource<bool> _captured = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _firstCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;
        private int _prepares;

        public bool IsReadOnly => inner.IsReadOnly;

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.ReadSnapshotAsync(cancellationToken);
            var count = Interlocked.Increment(ref _reads);
            if (count <= 2)
            {
                if (count == 2) { _captured.TrySetResult(true); }
                try
                {
                    await _captured.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    snapshot.Dispose();
                    throw;
                }
            }
            return snapshot;
        }

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            var candidate = await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            var count = Interlocked.Increment(ref _prepares);
            if (count > 2) { return candidate; }
            if (count == 2) { _prepared.TrySetResult(true); }
            try
            {
                await _prepared.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                candidate.Dispose();
                throw;
            }
            return new OrderedCommit(candidate, mutations.Any(static mutation => mutation.IsDelete) == deleteWins,
                _firstCommitted);
        }
    }

    private sealed class OrderedCommit(IRegistryCommit inner, bool first,
        TaskCompletionSource<bool> firstCommitted) : IRegistryCommit
    {
        public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
        {
            if (!first) { await firstCommitted.Task.WaitAsync(cancellationToken); }
            try
            {
                return await inner.CommitAsync(cancellationToken);
            }
            finally
            {
                if (first) { firstCommitted.TrySetResult(true); }
            }
        }

        public void Dispose() => inner.Dispose();
    }
}
