// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Publication;
using XRegistry.Publication.Server;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace XRegistry.Publication.Server.Tests;

public class PublicationChannelStoreTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WotContractAssignmentsDoNotReuseARevisionAcrossConcurrentContracts(bool sameContract)
    {
        var persistence = new InMemoryRegistryPersistence();
        var barrier = new SnapshotBarrierPersistence(persistence, 2);
        var firstStore = new WotPayloadContractRevisionStore(barrier);
        var secondStore = new WotPayloadContractRevisionStore(barrier);
        var first = RegistryJson.Parse("""{"meaning":"absolute pressure"}""");
        var second = sameContract ? first : RegistryJson.Parse("""{"meaning":"relative pressure"}""");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var results = await Task.WhenAll(firstStore.AssignAsync("example.pressure", first, timeout.Token).AsTask(),
            secondStore.AssignAsync("example.pressure", second, timeout.Token).AsTask());
        await Assert.That(results.Count(result => result.IsNew)).IsEqualTo(sameContract ? 1 : 2);
        await Assert.That(results.Min(result => result.Revision)).IsEqualTo(1);
        await Assert.That(results.Max(result => result.Revision)).IsEqualTo(sameContract ? 1 : 2);
        var reader = new WotPayloadContractRevisionStore(persistence);
        await Assert.That(await reader.AssignAsync("example.pressure", first, timeout.Token)).IsEqualTo(results[0] with { IsNew = false });
        await Assert.That(await reader.AssignAsync("example.pressure", second, timeout.Token)).IsEqualTo(results[1] with { IsNew = false });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WotContractAssignmentsSurviveFileStoreReopenWithoutRenumbering(bool loseAcknowledgment)
    {
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-wot-contract-" + Guid.NewGuid().ToString("N"));
        var first = RegistryJson.Parse("""{"type":"number"}""");
        var second = RegistryJson.Parse("""{"type":"integer"}""");
        const string family = "example.pressure";
        Directory.CreateDirectory(directory);
        try
        {
            using (var files = LocalFileStore.Initialize(directory))
            using (var persistence = new LocalRegistryPersistence(files))
            {
                if (loseAcknowledgment)
                {
                    var unknown = new UnknownOutcomePersistence(persistence);
                    var store = new WotPayloadContractRevisionStore(unknown);
                    await Assert.That(async () => await store.AssignAsync(family, first))
                        .Throws<RegistryCommitOutcomeUnknownException>();
                    await Assert.That(unknown.PrepareCount).IsEqualTo(1);
                }
                else
                {
                    var original = await new WotPayloadContractRevisionStore(persistence).AssignAsync(family, first);
                    await Assert.That(original.Type).IsEqualTo("example.pressure.v1");
                    await Assert.That(original.IsNew).IsTrue();
                }
            }

            using var reopenedFiles = LocalFileStore.Open(directory);
            using var reopenedPersistence = new LocalRegistryPersistence(reopenedFiles);
            var reopened = new WotPayloadContractRevisionStore(reopenedPersistence);
            var retained = await reopened.AssignAsync(family, first);
            await Assert.That(retained.Type).IsEqualTo("example.pressure.v1");
            await Assert.That(retained.IsNew).IsFalse();
            var changed = await reopened.AssignAsync(family, second);
            await Assert.That(changed.Type).IsEqualTo("example.pressure.v2");
            await Assert.That(changed.IsNew).IsTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task WotContractHistoryAtCapacityRemainsReadableInTheDefaultFileStore()
    {
        const string prefix = "publication/wot-contracts/v1/";
        var family = new string('a', 1024 - prefix.Length);
        var directory = Directory.CreateTempSubdirectory("xregistry-wot-contract-capacity-");
        try
        {
            using var files = LocalFileStore.Initialize(directory.FullName);
            using var persistence = new LocalRegistryPersistence(files);
            var seed = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("revisions");
                for (var index = 0; index < 2047; index++)
                {
                    writer.WriteStringValue("sha256:" + index.ToString("x64", System.Globalization.CultureInfo.InvariantCulture));
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
            using (var snapshot = await persistence.ReadSnapshotAsync())
            using (var commit = await persistence.PrepareAsync(snapshot.Generation,
                [RegistryMutation.PutWithoutDocument(prefix + family, seed)]))
            {
                await commit.CommitAsync();
            }
            var store = new WotPayloadContractRevisionStore(persistence);
            var last = RegistryJson.Parse("""{"type":"last"}""");
            var assigned = await store.AssignAsync(family, last);
            await Assert.That(assigned.Revision).IsEqualTo(2048);
            await Assert.That(assigned.IsNew).IsTrue();
            await Assert.That(async () => await store.AssignAsync(family, RegistryJson.Parse("""{"type":"new"}""")))
                .Throws<InvalidOperationException>();
            await Assert.That(await store.AssignAsync(family, last)).IsEqualTo(assigned with { IsNew = false });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private const string Channel = "/publications/team/channels/stable";
    private static readonly PublicationRegistryAccess StoreRegistry = new("http",
        "https://publisher.example.test", new Dictionary<string, string>(StringComparer.Ordinal));

    [Test]
    [Arguments("http-parameter", false)]
    [Arguments("http-parameter", true)]
    [Arguments("relative-endpoint", false)]
    [Arguments("relative-endpoint", true)]
    [Arguments("unpinned-git", false)]
    [Arguments("unpinned-git", true)]
    [Arguments("opcua-root", false)]
    [Arguments("opcua-root", true)]
    public async Task InvalidStorageAccessCannotCommitAChannel(string problem, bool existing)
    {
        var fixture = CreateFixture(includeDocument: true);
        var persistence = new InMemoryRegistryPersistence();
        var validStore = new PublicationChannelStore(persistence, StoreRegistry);
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await validStore.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        }

        var (access, expectedCode) = problem switch
        {
            "http-parameter" => (new PublicationRegistryAccess("http", "https://publisher.example.test",
                new Dictionary<string, string> { ["unexpected"] = "value" }), "unsupported_operation"),
            "relative-endpoint" => (new PublicationRegistryAccess("http", "relative/path",
                new Dictionary<string, string>()), "invalid_uri"),
            "unpinned-git" => (new PublicationRegistryAccess("git", "https://publisher.example.test/repo.git",
                new Dictionary<string, string> { ["revision"] = "main" }), "unpinned_reference"),
            "opcua-root" => (new PublicationRegistryAccess("opcua", "opc.tcp://publisher.example.test:4840",
                new Dictionary<string, string>()), "invalid_binding"),
            _ => throw new InvalidOperationException("Unknown test access problem.")
        };
        var invalidStore = new PublicationChannelStore(persistence, access);
        var before = await CapturePersistenceAsync(persistence);
        var error = await Assert.That(async () =>
                await invalidStore.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, existing ? 1 : 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid storage access.");

        await Assert.That(error.Code).IsEqualTo(expectedCode);
        await AssertPersistenceUnchangedAsync(persistence, before);
        if (previous is null)
        {
            await Assert.That(async () => await validStore.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            await AssertRetainedPublicationAsync(validStore, persistence, fixture, previous, before);
        }
    }

    [Test]
    public async Task StoreSnapshotsItsCallerSuppliedAccessParameters()
    {
        var fixture = CreateFixture();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test", parameters);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, access);
        parameters.Add("unexpected", "later change");

        var published = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var opened = await store.OpenChannelAsync(Channel);

        await Assert.That(published.Snapshot.Reference.Registry.Parameters.Count).IsEqualTo(0);
        await Assert.That(published.Channel!.Registry.Parameters.Count).IsEqualTo(0);
        await Assert.That(opened.Snapshot.Reference.Registry.Parameters.Count).IsEqualTo(0);
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(published.Snapshot.Digest);
    }

    [Test]
    public async Task StoredObjectsSnapshotTheirCallerSuppliedDescriptorParameters()
    {
        var fixture = CreateFixture();
        var source = fixture.Objects.Single();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var reference = source.Descriptor.Reference with
        {
            Registry = source.Descriptor.Reference.Registry with { Parameters = parameters }
        };
        var retained = new PublicationStoredObject(source.Descriptor with { Reference = reference }, source.GetExactBytes());
        parameters.Add("unexpected", "later change");
        var exposed = (IDictionary<string, string>)retained.Descriptor.Reference.Registry.Parameters;

        await Assert.That(retained.Descriptor.Reference.Registry.Parameters.Count).IsEqualTo(0);
        await Assert.That(() => exposed.Add("another", "change")).Throws<NotSupportedException>();
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var published = await store.PublishAsync(Channel, fixture.ManifestBytes, [retained], 0);
        var bundle = await store.ReplayOfflineBundleAsync(Channel);
        await Assert.That(published.Channel!.Epoch).IsEqualTo(System.Numerics.BigInteger.One);
        await Assert.That(bundle.Objects.Single().GetExactBytes().SequenceEqual(source.GetExactBytes())).IsTrue();
    }

    [Test]
    public async Task StoreReadBindingRetainsPinnedDocumentsAfterChannelMovementAndDeletion()
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var reader = StoreReader(store);

        var opened = await reader.OpenChannelAsync(StoreRegistry, Channel);
        await Assert.That(opened.OpenRecord.Channel!.Epoch).IsEqualTo(first.Channel!.Epoch);
        await Assert.That(opened.OpenRecord.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(
            fixture.Objects.Single(item => item.Descriptor.Reference.Version.Contains("/registry/", StringComparison.Ordinal))
                .GetExactBytes())).IsTrue();

        var second = await store.PublishAsync(Channel, replacement.ManifestBytes, replacement.Objects, first.Channel.Epoch);
        await store.DeleteChannelAsync(Channel, second.Channel!.Epoch);
        var document = await opened.ReadDocumentAsync("/sets/manual/documents/intro/versions/7");
        var reopened = await reader.OpenRecordAsync(opened.OpenRecord);

        await Assert.That(Encoding.UTF8.GetString(document)).IsEqualTo("captured document bytes");
        await Assert.That(reopened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That((await reopened.ReadDocumentAsync("/sets/manual/documents/intro/versions/7"))
            .SequenceEqual(document)).IsTrue();
        await Assert.That(async () => await reader.OpenChannelAsync(StoreRegistry, Channel))
            .Throws<KeyNotFoundException>();
    }

    [Test]
    public async Task StoreReplaysExactDocumentBytesAcrossReadBufferBoundaries()
    {
        var bytes = new byte[40_003];
        for (var index = 0; index < bytes.Length; index++) { bytes[index] = (byte)(index % 251); }
        var fixture = CreateFixture(includeDocument: true, documentBytes: bytes);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var open = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var bundle = await store.ReplayOfflineBundleAsync(open);
        var descriptor = fixture.Manifest.Documents.Single().Content;
        var document = bundle.Objects.Single(item => PublicationReferenceComparer.DescriptorsEqual(item.Descriptor, descriptor));
        await Assert.That(document.GetExactBytes().SequenceEqual(bytes)).IsTrue();
        var exportedDocument = document.GetExactBytes();
        exportedDocument[0] ^= 0xff;
        var exportedManifest = bundle.GetExactManifestBytes();
        exportedManifest[0] ^= 0xff;
        await Assert.That(document.GetExactBytes().SequenceEqual(bytes)).IsTrue();
        await Assert.That(bundle.Manifest.GetExactBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    public async Task StoreChecksManifestByteLimitBeforeParsingAndAcceptsAnExactFit()
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry, maxDocumentBytes: fixture.ManifestBytes.Length);
        var oversized = new byte[fixture.ManifestBytes.Length + 1];
        var failure = await Assert.That(async () => await store.PublishAsync(Channel, oversized, fixture.Objects, 0))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("object_limit");

        var selected = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        await Assert.That(selected.Snapshot.Digest)
            .IsEqualTo("sha256:" + Convert.ToHexString(SHA256.HashData(fixture.ManifestBytes)).ToLowerInvariant());
    }

    [Test]
    public async Task StorePublishesOnlyTheVerifiedOwnedCopyOfSuppliedBytes()
    {
        var fixture = CreateFixture();
        var original = fixture.Objects.Single();
        var input = original.GetExactBytes();
        var retained = new PublicationStoredObject(original.Descriptor, input);
        input[0] ^= 0xff;
        var failure = await Assert.That(() => new PublicationStoredObject(original.Descriptor, input))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("digest_mismatch");
        var exported = retained.GetExactBytes();
        exported[0] ^= 0xff;

        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var selected = await store.PublishAsync(Channel, fixture.ManifestBytes, [retained], 0);
        var bundle = await store.ReplayOfflineBundleAsync(selected);
        await Assert.That(bundle.Objects.Single().GetExactBytes().SequenceEqual(original.GetExactBytes())).IsTrue();
    }

    [Test]
    public async Task StoreReadBindingRequiresAnExactVersionAndLeavesReturnedStreamsOwnedByTheCaller()
    {
        var fixture = CreateFixture();
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var binding = store.OpenReadBinding();
        var version = fixture.Manifest.Registry.Reference.Version;
        using var stream = await binding.OpenVersionDocumentAsync(
            version.Replace("/team/", "/%74eam/", StringComparison.Ordinal));

        var wrongCase = await Assert.That(async () =>
                await binding.OpenVersionDocumentAsync(version.Replace("/team/", "/Team/", StringComparison.Ordinal)))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected an unavailable Version.");
        await Assert.That(wrongCase.Code).IsEqualTo("object_not_found");
        var resource = await Assert.That(async () =>
                await binding.OpenVersionDocumentAsync("/publications/team/objects/registry"))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected an exact Version requirement.");
        await Assert.That(resource.Code).IsEqualTo("invalid_version");

        await binding.DisposeAsync();
        await binding.DisposeAsync();
        using var copied = new MemoryStream();
        await stream.CopyToAsync(copied);
        await Assert.That(copied.ToArray().SequenceEqual(fixture.Objects.Single().GetExactBytes())).IsTrue();
        await Assert.That(stream.CanWrite).IsFalse();
        await Assert.That(async () => await binding.OpenVersionDocumentAsync(version)).Throws<ObjectDisposedException>();
        await Assert.That(async () => await binding.ReadChannelMetadataAsync(Channel)).Throws<ObjectDisposedException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoreReadBindingRechecksRevocationOnAlreadyOpenedVersionStreams(bool asynchronous)
    {
        var fixture = CreateFixture();
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var version = fixture.Manifest.Registry.Reference.Version;
        var allowed = true;
        var seen = new List<string>();
        await using var binding = store.OpenReadBinding(reference =>
        {
            seen.Add(reference.Version);
            return allowed;
        });
        await using var stream = await binding.OpenVersionDocumentAsync(
            version.Replace("/team/", "/%74eam/", StringComparison.Ordinal));
        var bytes = new byte[1];
        await Assert.That(await ReadAsync()).IsEqualTo(1);
        await Assert.That(bytes[0]).IsEqualTo(fixture.Objects.Single().GetExactBytes()[0]);
        allowed = false;
        bytes[0] = 0xff;
        var denied = await Assert.That(async () => await ReadAsync()).Throws<PublicationException>();
        await Assert.That(denied!.Code).IsEqualTo("policy_denied");
        await Assert.That(bytes[0]).IsEqualTo((byte)0xff);
        await Assert.That(stream.Position).IsEqualTo(1L);
        var reopenDenied = await Assert.That(async () => await binding.OpenVersionDocumentAsync(version))
            .Throws<PublicationException>();
        await Assert.That(reopenDenied!.Code).IsEqualTo("policy_denied");
        await Assert.That(seen.Count).IsGreaterThanOrEqualTo(4);
        await Assert.That(seen.All(selected => selected == version)).IsTrue();

        ValueTask<int> ReadAsync() => asynchronous
            ? stream.ReadAsync(bytes.AsMemory()) : ValueTask.FromResult(stream.Read(bytes.AsSpan()));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoreBindingDoesNotReportChannelHeadWhenItsManifestPolicyDeniesAccess(bool initiallyAllowed)
    {
        var fixture = CreateFixture();
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var published = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var checkedReferences = new List<string>();
        await using var binding = store.OpenReadBinding(reference =>
        {
            checkedReferences.Add(reference.Version);
            return initiallyAllowed && checkedReferences.Count == 1;
        });
        var denied = await Assert.That(async () => await binding.ReadChannelMetadataAsync(Channel)).Throws<PublicationException>();
        await Assert.That(denied!.Code).IsEqualTo("policy_denied");
        await Assert.That(checkedReferences.Count).IsEqualTo(initiallyAllowed ? 2 : 1);
        await Assert.That(checkedReferences.All(version => version == published.Snapshot.Reference.Version)).IsTrue();
        var current = await store.OpenChannelAsync(Channel);
        await Assert.That(current.Snapshot.Digest).IsEqualTo(published.Snapshot.Digest);
    }

    [Test]
    public async Task StoreBindingDoesNotReportChannelHeadWhenItsManifestIsRevokedDuringBuffering()
    {
        var fixture = CreateFixture();
        var manifest = new byte[40_003 + fixture.ManifestBytes.Length];
        manifest.AsSpan(0, 40_003).Fill((byte)' ');
        fixture.ManifestBytes.CopyTo(manifest.AsSpan(40_003));
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var published = await store.PublishAsync(Channel, manifest, fixture.Objects, 0);
        var version = published.Snapshot.Reference.Version;
        var checks = 0;
        await using var binding = store.OpenReadBinding(reference => reference.Version == version && ++checks < 3);

        var denied = await Assert.That(async () => await binding.ReadChannelMetadataAsync(Channel)).Throws<PublicationException>();
        await Assert.That(denied!.Code).IsEqualTo("policy_denied");
        await Assert.That(checks).IsEqualTo(3);
        var current = await store.OpenChannelAsync(Channel);
        await Assert.That(current.Snapshot.Digest).IsEqualTo(published.Snapshot.Digest);
    }

    [Test]
    [Arguments(null)]
    [Arguments("document")]
    [Arguments("document-during-read")]
    [Arguments("registry-after-document")]
    public async Task OfflineBundleReplayDoesNotReturnObjectsRevokedBeforeDelivery(string? revoked)
    {
        var fixture = CreateFixture(includeDocument: true, documentBytes: new byte[40_003]);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var published = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        await store.DeleteChannelAsync(Channel, published.Channel!.Epoch);
        var registry = fixture.Manifest.Registry.Reference.Version;
        var document = fixture.Manifest.Documents.Single().Content.Reference.Version;
        var checkedVersions = new List<string>();
        var documentChecks = 0;
        ValueTask<PublicationBundle> ReplayAsync() => store.ReplayOfflineBundleAsync(published, reference =>
        {
            checkedVersions.Add(reference.Version);
            if (reference.Version == document)
            {
                documentChecks++;
                return revoked != "document" && (revoked != "document-during-read" || documentChecks < 3);
            }
            return revoked != "registry-after-document" || reference.Version != registry || documentChecks == 0;
        });
        if (revoked is not null)
        {
            var failure = await Assert.That(async () => await ReplayAsync()).Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("policy_denied");
            await Assert.That(checkedVersions[^1]).IsEqualTo(revoked.StartsWith("document", StringComparison.Ordinal) ? document : registry);
            if (revoked == "document-during-read") { await Assert.That(documentChecks).IsEqualTo(3); }
            return;
        }
        var bundle = await ReplayAsync();
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(bundle.Objects.Count).IsEqualTo(fixture.Objects.Count);
        await Assert.That(checkedVersions.Count(version => version == published.Snapshot.Reference.Version)).IsGreaterThan(2);
        await Assert.That(checkedVersions.Count(version => version == registry)).IsGreaterThan(2);
        await Assert.That(documentChecks).IsGreaterThan(3);
    }

    [Test]
    public async Task StoreReadBindingDoesNotOpenAStreamWhenAccessIsRevokedDuringBuffering()
    {
        var fixture = CreateFixture(includeDocument: true, documentBytes: new byte[40_003]);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var version = fixture.Manifest.Documents.Single().Content.Reference.Version;
        var checks = 0;
        await using var binding = store.OpenReadBinding(reference => reference.Version == version && ++checks < 3);

        var failure = await Assert.That(async () =>
        {
            using var stream = await binding.OpenVersionDocumentAsync(version);
        }).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(checks).IsEqualTo(3);
    }

    [Test]
    public async Task PublicationClientRejectsTheEntireReadWhenTheStoreRevokesBeforeEndOfStream()
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var pinned = fixture.Manifest.Documents.Single();
        var checks = 0;
        var openedBindings = 0;
        var reader = new PublicationReadClient((_, _) =>
        {
            openedBindings++;
            return ValueTask.FromResult(store.OpenReadBinding(reference =>
                reference.Version != pinned.Content.Reference.Version || ++checks < 6));
        });
        var opened = await reader.OpenChannelAsync(StoreRegistry, Channel);
        var next = await store.PublishAsync(Channel, replacement.ManifestBytes, replacement.Objects, first.Channel!.Epoch);
        await Assert.That(next.Snapshot.Digest).IsNotEqualTo(opened.OpenRecord.Snapshot.Digest);
        var beforeRead = openedBindings;
        var failure = await Assert.That(async () => await opened.ReadDocumentAsync(pinned.ViewVersion)).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(checks).IsEqualTo(6);
        await Assert.That(openedBindings).IsEqualTo(beforeRead + 1);
        var unguarded = await StoreReader(store).OpenRecordAsync(opened.OpenRecord);
        var bytes = await unguarded.ReadDocumentAsync(pinned.ViewVersion);
        await Assert.That(Encoding.UTF8.GetString(bytes)).IsEqualTo("captured document bytes");
    }

    [Test]
    public async Task StoreReadBindingDoesNotServeReferencesFromAnotherRegistry()
    {
        var fixture = CreateFixture();
        var foreign = new PublicationRegistryAccess("http", "https://other.example.test", new Dictionary<string, string>());
        var original = fixture.Objects.Single();
        var foreignDescriptor = original.Descriptor with
        {
            Reference = original.Descriptor.Reference with { Registry = foreign }
        };
        var manifest = JsonNode.Parse(fixture.ManifestBytes)!.AsObject();
        manifest["registry"] = DescriptorJson(foreignDescriptor);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        await store.PublishAsync(Channel, Encoding.UTF8.GetBytes(manifest.ToJsonString()),
            [new PublicationStoredObject(foreignDescriptor, original.GetExactBytes())], 0);

        await using var binding = store.OpenReadBinding();
        var missing = await Assert.That(async () =>
                await binding.OpenVersionDocumentAsync(foreignDescriptor.Reference.Version))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected another Registry to be unavailable.");
        await Assert.That(missing.Code).IsEqualTo("object_not_found");
        var mismatch = await Assert.That(async () => await StoreReader(store).OpenChannelAsync(StoreRegistry, Channel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a binding mismatch.");
        await Assert.That(mismatch.Code).IsEqualTo("binding_mismatch");
    }

    [Test]
    [Arguments("short", "stored_object_truncated")]
    [Arguments("long", "stored_object_oversized")]
    [Arguments("changed", "digest_mismatch")]
    [Arguments("wrong-reference", "stored_object_mismatch")]
    [Arguments("missing-document", "stored_object_mismatch")]
    public async Task StoreReadBindingRejectsCorruptRetainedObjects(string corruption, string expectedCode)
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var version = fixture.Manifest.Registry.Reference.Version;
        var key = "publication/v1/objects/" +
            PublicationReferenceComparer.GetReferenceIdentityKey(fixture.Manifest.Registry.Reference);
        using (var snapshot = await persistence.ReadSnapshotAsync())
        {
            var record = snapshot.Find(key) ?? throw new InvalidOperationException("Expected the retained Registry object.");
            var metadata = record.Metadata;
            var bytes = fixture.Objects.Single().GetExactBytes();
            switch (corruption)
            {
                case "short": bytes = bytes[..^1]; break;
                case "long": bytes = [.. bytes, 0]; break;
                case "changed": bytes[0] ^= 0xff; break;
                case "wrong-reference":
                    var changed = JsonNode.Parse(metadata.RootElement.GetRawText())!.AsObject();
                    changed["descriptor"]!["reference"]!["version"] = "/publications/team/objects/other/versions/content";
                    metadata = RegistryJson.Parse(changed.ToJsonString());
                    break;
            }
            using var document = new MemoryStream(bytes, writable: false);
            var mutation = corruption == "missing-document"
                ? RegistryMutation.PutWithoutDocument(key, metadata)
                : RegistryMutation.PutDocument(key, metadata, document);
            using var candidate = await persistence.PrepareAsync(snapshot.Generation, [mutation]);
            await candidate.CommitAsync();
        }

        await using var binding = store.OpenReadBinding();
        var failure = await Assert.That(async () => await binding.OpenVersionDocumentAsync(version))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected retained object corruption.");
        await Assert.That(failure.Code).IsEqualTo(expectedCode);
        if (corruption is "short" or "long" or "changed")
        {
            var replayed = await Assert.That(async () =>
                    await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 1))
                .Throws<PublicationException>();
            await Assert.That(replayed!.Code).IsEqualTo(expectedCode);
        }
    }

    [Test]
    public async Task RetainedAdapterChecksStorageModelBeforeReadingEvenWhenExactBytesExist()
    {
        var fixture = CreateFixture();
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var record = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var storageModel = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"publications":{"singular":"publication","resources":{
                "snapshots":{"singular":"snapshot"},"objects":{"singular":"object"}}}}}
            """));
        var unrelatedModel = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"publications":{"singular":"publication","resources":{"snapshots":{"singular":"snapshot"}}}}}
            """));
        var selected = unrelatedModel;
        var reader = new PublicationReadClient((_, _) =>
            ValueTask.FromResult(store.OpenReadBinding(reference =>
            {
                if (reference.Registry.Endpoint != StoreRegistry.Endpoint) { return false; }
                reference.ValidateAgainstModel(selected);
                return true;
            })));
        var failure = await Assert.That(async () => await reader.OpenRecordAsync(record)).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("invalid_version_xid");
        selected = storageModel;
        var opened = await reader.OpenRecordAsync(record);
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.Objects.Single().GetExactBytes())).IsTrue();
    }

    [Test]
    public async Task StoreReadBindingHonorsCancellationBeforeChannelOrVersionReads()
    {
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        await using var binding = store.OpenReadBinding();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.That(async () => await binding.ReadChannelMetadataAsync(Channel, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(async () => await binding.OpenVersionDocumentAsync(
            "/publications/team/objects/registry/versions/content", cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task StoreReadBindingReopensPinnedDocumentsFromDurablePersistence()
    {
        var fixture = CreateFixture(includeDocument: true);
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-binding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            PublicationOpenRecord selected;
            PublicationOpenRecord pinned;
            using (var files = LocalFileStore.Initialize(directory))
            using (var persistence = new LocalRegistryPersistence(files))
            {
                var store = new PublicationChannelStore(persistence, StoreRegistry);
                selected = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
                pinned = (await StoreReader(store).OpenChannelAsync(StoreRegistry, Channel)).OpenRecord;
            }

            using var reopenedFiles = LocalFileStore.Open(directory);
            using var reopenedPersistence = new LocalRegistryPersistence(reopenedFiles);
            var reopenedStore = new PublicationChannelStore(reopenedPersistence, StoreRegistry);
            var reader = StoreReader(reopenedStore);
            var opened = await reader.OpenChannelAsync(StoreRegistry, Channel);
            await reopenedStore.DeleteChannelAsync(Channel, selected.Channel!.Epoch);
            var retained = await reader.OpenRecordAsync(pinned);

            await Assert.That(opened.OpenRecord.Snapshot.Digest).IsEqualTo(pinned.Snapshot.Digest);
            await Assert.That(retained.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
            await Assert.That(Encoding.UTF8.GetString(
                await retained.ReadDocumentAsync("/sets/manual/documents/intro/versions/7")))
                .IsEqualTo("captured document bytes");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments("/groups/team")]
    [Arguments("/publications/team")]
    public async Task PublishRejectsAGroupInsteadOfTreatingItAsAChannel(string path)
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        using var before = await persistence.ReadSnapshotAsync();

        var error = await Assert.That(async () =>
                await store.PublishAsync(path, fixture.ManifestBytes, fixture.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected Group rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_channel_resource");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
    }

    [Test]
    public async Task OpenChannelRejectsASnapshotResourceInsteadOfTreatingItAsAChannel()
    {
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);

        var error = await Assert.That(async () =>
                await store.OpenChannelAsync("/publications/team/snapshots/snapshot"))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected non-channel rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_channel_resource");
    }

    [Test]
    [Arguments("/publications/team/channels/stable")]
    [Arguments("/publications/%74eam/channels/stable")]
    [Arguments("/publications/team/channels/%73table")]
    [Arguments("/publications/%74eam/channels/%73table")]
    public async Task ChannelReadsAndUpdatesAcceptExactAndPercentEquivalentIds(string requested)
    {
        var fixture = CreateFixture(includeDocument: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);

        var opened = await store.OpenChannelAsync(requested);
        await Assert.That(opened.Channel!.Resource).IsEqualTo(Channel);
        await Assert.That(opened.Channel.Epoch).IsEqualTo(first.Channel!.Epoch);
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);

        var second = await store.PublishAsync(requested, fixture.ManifestBytes, fixture.Objects, first.Channel.Epoch);
        await Assert.That(second.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(2));
        var exact = await store.OpenChannelAsync(Channel);
        await Assert.That(exact.Channel!.Resource).IsEqualTo(requested);
        await Assert.That(exact.Channel.Epoch).IsEqualTo(new System.Numerics.BigInteger(2));
        var bundle = await store.ReplayOfflineBundleAsync(Channel);
        await AssertBundleMatchesFixtureAsync(bundle, fixture);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.GetChildren("publication/v1/groups").Count()).IsEqualTo(1);
        await Assert.That(snapshot.GetChildren("publication/v1/channels").Count()).IsEqualTo(1);
    }

    [Test]
    public async Task UppercaseGroupAndChannelIdsRemainAccessibleOnlyByTheirExactDecodedSpelling()
    {
        const string upperChannel = "/publications/Team/channels/Stable";
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var published = await store.PublishAsync(upperChannel, fixture.ManifestBytes, fixture.Objects, 0);
        var before = await CapturePersistenceAsync(persistence);

        var encoded = await store.OpenChannelAsync("/publications/%54eam/channels/%53table");
        await Assert.That(encoded.Channel!.Resource).IsEqualTo(upperChannel);
        await Assert.That(encoded.Channel.Epoch).IsEqualTo(System.Numerics.BigInteger.One);
        await Assert.That(encoded.Snapshot.Digest).IsEqualTo(published.Snapshot.Digest);
        await Assert.That(async () => await store.OpenChannelAsync("/publications/team/channels/Stable"))
            .Throws<KeyNotFoundException>();
        await Assert.That(async () => await store.OpenChannelAsync("/publications/Team/channels/stable"))
            .Throws<KeyNotFoundException>();
        var conflict = await Assert.That(async () =>
                await store.PublishAsync("/publications/Team/channels/stable",
                    replacement.ManifestBytes, replacement.Objects, published.Channel!.Epoch))
            .Throws<PublicationChannelConflictException>()
            ?? throw new InvalidOperationException("Expected a non-disclosing epoch conflict.");
        await Assert.That(conflict.Diagnostic.Code).IsEqualTo("mismatched_epoch");
        await Assert.That(conflict.ActualEpoch).IsNull();
        var bundle = await store.ReplayOfflineBundleAsync(upperChannel);
        await AssertBundleMatchesFixtureAsync(bundle, fixture);
        await Assert.That(bundle.Context.Channel!.Epoch).IsEqualTo(System.Numerics.BigInteger.One);
        await AssertPersistenceUnchangedAsync(persistence, before);
    }

    [Test]
    [Arguments("/publications/Team/channels/stable", true)]
    [Arguments("/publications/%54eam/channels/stable", true)]
    [Arguments("/publications/team/channels/Stable", false)]
    [Arguments("/publications/team/channels/%53table", false)]
    public async Task WrongCaseChannelPathsCannotDiscloseOrOverwriteTheExistingChannel(
        string requested, bool groupCaseDiffers)
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var before = await CapturePersistenceAsync(persistence);
        await Assert.That(first.Channel!.Epoch).IsEqualTo(System.Numerics.BigInteger.One);
        await Assert.That(fixture.ManifestBytes.SequenceEqual(replacement.ManifestBytes)).IsFalse();

        await Assert.That(async () => await store.OpenChannelAsync(requested)).Throws<KeyNotFoundException>();
        if (groupCaseDiffers)
        {
            await Assert.That(async () =>
                    await store.PublishAsync(requested, replacement.ManifestBytes, replacement.Objects, first.Channel.Epoch))
                .Throws<KeyNotFoundException>();
        }
        else
        {
            var error = await Assert.That(async () =>
                    await store.PublishAsync(requested, replacement.ManifestBytes, replacement.Objects, first.Channel.Epoch))
                .Throws<PublicationChannelConflictException>()
                ?? throw new InvalidOperationException("Expected a non-disclosing epoch conflict.");
            await Assert.That(error.Diagnostic.Code).IsEqualTo("mismatched_epoch");
            await Assert.That(error.Diagnostic.Path).IsEqualTo(requested);
            await Assert.That(error.ExpectedEpoch).IsEqualTo(System.Numerics.BigInteger.One);
            await Assert.That(error.ActualEpoch).IsNull();
            var arguments = (IReadOnlyDictionary<string, string>)error.Data["xregistry.args"]!;
            await Assert.That(arguments["bad_epoch"]).IsEqualTo("1");
            await Assert.That(arguments["epoch"]).IsEqualTo("0");
        }

        await AssertRetainedPublicationAsync(store, persistence, fixture, first, before);
    }

    [Test]
    [Arguments("/publications/team/channels/Stable", "Stable")]
    [Arguments("/publications/team/channels/STABLE", "STABLE")]
    [Arguments("/publications/team/channels/%53table", "Stable")]
    public async Task CaseInsensitiveSiblingChannelCollisionsDoNotChangeTheExistingChannel(
        string requested, string invalidId)
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var before = await CapturePersistenceAsync(persistence);

        var error = await Assert.That(async () =>
                await store.PublishAsync(requested, replacement.ManifestBytes, replacement.Objects, 0))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected sibling collision.");
        await Assert.That(error.Diagnostic.Code).IsEqualTo("mismatched_id");
        var arguments = (IReadOnlyDictionary<string, string>)error.Data["xregistry.args"]!;
        await Assert.That(arguments["singular"]).IsEqualTo("channel");
        await Assert.That(arguments["invalid_id"]).IsEqualTo(invalidId);
        await Assert.That(arguments["expected_id"]).IsEqualTo("stable");
        await Assert.That(async () => await store.OpenChannelAsync(requested)).Throws<KeyNotFoundException>();

        await AssertRetainedPublicationAsync(store, persistence, fixture, first, before);
    }

    [Test]
    [Arguments("/publications/TEAM/channels/candidate")]
    [Arguments("/publications/%54EAM/channels/candidate")]
    public async Task CaseVariedParentGroupCannotCreateADifferentChildChannel(string requested)
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var before = await CapturePersistenceAsync(persistence);

        await Assert.That(async () =>
                await store.PublishAsync(requested, replacement.ManifestBytes, replacement.Objects, 0))
            .Throws<KeyNotFoundException>();
        await Assert.That(async () => await store.OpenChannelAsync(requested)).Throws<KeyNotFoundException>();
        await Assert.That(async () => await store.OpenChannelAsync("/publications/team/channels/candidate"))
            .Throws<KeyNotFoundException>();
        await AssertRetainedPublicationAsync(store, persistence, fixture, first, before);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.GetChildren("publication/v1/groups").Count()).IsEqualTo(1);
        await Assert.That(snapshot.GetChildren("publication/v1/channels").Count()).IsEqualTo(1);
    }

    [Test]
    public async Task ChannelDetailsRequestPathsCannotReadOrChangeAPublication()
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var before = await CapturePersistenceAsync(persistence);
        var requested = Channel + "$details";

        var openError = await Assert.That(async () => await store.OpenChannelAsync(requested))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected details path rejection.");
        var publishError = await Assert.That(async () =>
                await store.PublishAsync(requested, replacement.ManifestBytes, replacement.Objects, first.Channel!.Epoch))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected details path rejection.");
        await Assert.That(openError.Code).IsEqualTo("invalid_channel_resource");
        await Assert.That(publishError.Code).IsEqualTo("invalid_channel_resource");
        await Assert.That(openError.Path).IsEqualTo("/channel/reference/resource");
        await Assert.That(publishError.Path).IsEqualTo("/channel/reference/resource");
        await AssertRetainedPublicationAsync(store, persistence, fixture, first, before);
    }

    [Test]
    [Arguments(false, false, 1)]
    [Arguments(false, true, 1)]
    [Arguments(true, false, 1)]
    [Arguments(true, true, 1)]
    [Arguments(false, false, 8)]
    [Arguments(false, true, 8)]
    [Arguments(true, false, 8)]
    [Arguments(true, true, 8)]
    public async Task GenerationRetriesRecheckCompetingSiblingAndParentCaseVariants(
        bool parentCollision, bool conflictAtCommit, int conflictCount)
    {
        var winnerFixture = CreateFixture(includeDocument: true);
        var loserFixture = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var competingStore = new PublicationChannelStore(persistence, StoreRegistry);
        PublicationOpenRecord? winner = null;
        PersistenceImage? winnerImage = null;
        var contention = new RepeatedGenerationConflictPersistence(persistence, conflictAtCommit, async attempt =>
        {
            if (attempt == conflictCount)
            {
                winner = await competingStore.PublishAsync(Channel, winnerFixture.ManifestBytes, winnerFixture.Objects, 0);
                winnerImage = await CapturePersistenceAsync(persistence);
            }
        }, conflictsToInject: conflictCount);
        var losingStore = new PublicationChannelStore(contention, StoreRegistry);
        var loserChannel = parentCollision
            ? "/publications/TEAM/channels/candidate"
            : "/publications/team/channels/Stable";
        await Assert.That(winnerFixture.ManifestBytes.SequenceEqual(loserFixture.ManifestBytes)).IsFalse();

        if (parentCollision)
        {
            await Assert.That(async () =>
                    await losingStore.PublishAsync(loserChannel, loserFixture.ManifestBytes, loserFixture.Objects, 0))
                .Throws<KeyNotFoundException>();
        }
        else
        {
            var error = await Assert.That(async () =>
                    await losingStore.PublishAsync(loserChannel, loserFixture.ManifestBytes, loserFixture.Objects, 0))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected sibling collision.");
            await Assert.That(error.Diagnostic.Code).IsEqualTo("mismatched_id");
            var arguments = (IReadOnlyDictionary<string, string>)error.Data["xregistry.args"]!;
            await Assert.That(arguments["invalid_id"]).IsEqualTo("Stable");
            await Assert.That(arguments["expected_id"]).IsEqualTo("stable");
        }

        await Assert.That(contention.PrepareCount).IsEqualTo(conflictCount);
        var committed = winner ?? throw new InvalidOperationException("The competing publication did not commit.");
        var committedImage = winnerImage ?? throw new InvalidOperationException("The winning state was not captured.");
        await Assert.That(committed.Channel!.Epoch).IsEqualTo(System.Numerics.BigInteger.One);
        await Assert.That(committedImage.Generation).IsEqualTo((long)conflictCount + 1);
        await Assert.That(async () => await competingStore.OpenChannelAsync(loserChannel)).Throws<KeyNotFoundException>();
        await AssertRetainedPublicationAsync(competingStore, persistence, winnerFixture, committed, committedImage);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.GetChildren("publication/v1/groups").Count()).IsEqualTo(1);
        await Assert.That(snapshot.GetChildren("publication/v1/channels").Count()).IsEqualTo(1);
        await Assert.That(snapshot.GetChildren("publication/v1/objects").Count())
            .IsEqualTo(winnerFixture.Objects.Count + 1);
    }

    [Test]
    [Arguments("non-object")]
    [Arguments("missing-format")]
    [Arguments("format-number")]
    [Arguments("wrong-format")]
    [Arguments("missing-type")]
    [Arguments("type-number")]
    [Arguments("wrong-type")]
    [Arguments("missing-id")]
    [Arguments("id-number")]
    [Arguments("invalid-id")]
    [Arguments("unrelated-id")]
    [Arguments("unexpected-document")]
    [Arguments("missing-group")]
    public async Task MalformedGroupIndexRecordsBlockExistingChannelReadsAndUpdates(string corruption)
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var original = await CapturePersistenceAsync(persistence);
        var groupKey = await CorruptIdentityRecordAsync(persistence, group: true, corruption);
        var corrupted = await CapturePersistenceAsync(persistence);
        await AssertCorruptionPreservedOtherRecordsAsync(original, corrupted, groupKey, first, fixture);
        if (corruption == "unexpected-document")
        {
            var beforeGroup = original.Records.Single(record => record.Key == groupKey);
            var afterGroup = corrupted.Records.Single(record => record.Key == groupKey);
            await Assert.That(beforeGroup.DocumentBase64).IsNull();
            await Assert.That(afterGroup.Metadata).IsEqualTo(beforeGroup.Metadata);
            await Assert.That(afterGroup.DocumentBase64)
                .IsEqualTo(Convert.ToBase64String("unexpected index document"u8));
        }

        var openError = await Assert.That(async () => await store.OpenChannelAsync(Channel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid Group record.");
        var replayError = await Assert.That(async () => await store.ReplayOfflineBundleAsync(Channel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid Group record.");
        var publishError = await Assert.That(async () =>
                await store.PublishAsync(Channel, replacement.ManifestBytes, replacement.Objects, first.Channel!.Epoch))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid Group record.");
        await Assert.That(openError.Code).IsEqualTo("invalid_group_record");
        await Assert.That(replayError.Code).IsEqualTo("invalid_group_record");
        await Assert.That(publishError.Code).IsEqualTo("invalid_group_record");
        await Assert.That(openError.Path).IsEqualTo("");
        await Assert.That(publishError.Path).IsEqualTo("");
        await AssertPersistenceUnchangedAsync(persistence, corrupted);
    }

    [Test]
    public async Task CaseVariedGroupIdentityMetadataCannotAuthorizeEitherChannelSpelling()
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var original = await CapturePersistenceAsync(persistence);
        var groupKey = await CorruptIdentityRecordAsync(persistence, group: true, "id-case");
        var corrupted = await CapturePersistenceAsync(persistence);
        await AssertCorruptionPreservedOtherRecordsAsync(original, corrupted, groupKey, first, fixture);

        await Assert.That(async () => await store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        await Assert.That(async () =>
                await store.PublishAsync(Channel, replacement.ManifestBytes, replacement.Objects, first.Channel!.Epoch))
            .Throws<KeyNotFoundException>();
        const string alteredGroup = "/publications/TEAM/channels/stable";
        var openError = await Assert.That(async () => await store.OpenChannelAsync(alteredGroup))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected inconsistent channel identity.");
        var publishError = await Assert.That(async () =>
                await store.PublishAsync(alteredGroup, replacement.ManifestBytes, replacement.Objects, first.Channel!.Epoch))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected inconsistent channel identity.");
        await Assert.That(openError.Code).IsEqualTo("invalid_channel_record");
        await Assert.That(publishError.Code).IsEqualTo("invalid_channel_record");
        await AssertPersistenceUnchangedAsync(persistence, corrupted);
    }

    [Test]
    [Arguments("missing-resource")]
    [Arguments("resource-number")]
    [Arguments("resource-other-group")]
    [Arguments("resource-other-channel")]
    [Arguments("resource-group-case")]
    [Arguments("unexpected-document")]
    public async Task CorruptChannelIdentityMetadataBlocksExistingChannelReadsAndUpdates(string corruption)
    {
        var fixture = CreateFixture(includeDocument: true);
        var replacement = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var original = await CapturePersistenceAsync(persistence);
        var channelKey = await CorruptIdentityRecordAsync(persistence, group: false, corruption);
        var corrupted = await CapturePersistenceAsync(persistence);
        await AssertCorruptionPreservedOtherRecordsAsync(original, corrupted, channelKey, first, fixture);

        var openError = await Assert.That(async () => await store.OpenChannelAsync(Channel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid channel record.");
        var replayError = await Assert.That(async () => await store.ReplayOfflineBundleAsync(Channel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid channel record.");
        var publishError = await Assert.That(async () =>
                await store.PublishAsync(Channel, replacement.ManifestBytes, replacement.Objects, first.Channel!.Epoch))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid channel record.");
        await Assert.That(openError.Code).IsEqualTo("invalid_channel_record");
        await Assert.That(replayError.Code).IsEqualTo("invalid_channel_record");
        await Assert.That(publishError.Code).IsEqualTo("invalid_channel_record");
        await AssertPersistenceUnchangedAsync(persistence, corrupted);
    }

    [Test]
    public async Task SourceSnapshotWithoutMandatoryProvenanceCannotChangeAPublishedChannelOrPersistence()
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var before = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        using var baseline = await persistence.ReadSnapshotAsync();
        var json = JsonNode.Parse(fixture.ManifestBytes)!.AsObject();
        json["capture"] = "source-snapshot";
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());

        var error = await Assert.That(async () =>
                await store.PublishAsync(Channel, bytes, fixture.Objects, before.Channel!.Epoch))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected capture provenance rejection.");

        await Assert.That(error.Code).IsEqualTo("missing_capture_provenance");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions");
        var after = await store.OpenChannelAsync(Channel);
        await Assert.That(after.Channel!.Epoch).IsEqualTo(before.Channel!.Epoch);
        await Assert.That(after.Snapshot.Digest).IsEqualTo(before.Snapshot.Digest);
        using var current = await persistence.ReadSnapshotAsync();
        await Assert.That(current.Generation).IsEqualTo(baseline.Generation);
    }

    [Test]
    public async Task PublishRetainsExactBytesAndAdvancesTheChannelEpoch()
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        await Assert.That(first.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(1));
        first.ValidateAgainstManifest(fixture.Manifest);
        first.ValidateSelectedHead(first.Snapshot);

        var opened = await new PublicationChannelStore(persistence, StoreRegistry).OpenChannelAsync(Channel);
        await Assert.That(opened.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(1));
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
    }

    [Test]
    public async Task ReadOnlyPersistenceCanOpenTheHeadButCannotPublishOrDeleteIt()
    {
        var fixture = CreateFixture();
        var proposed = CreateFixture(includeDocument: true);
        var persistence = new InMemoryRegistryPersistence();
        var published = await new PublicationChannelStore(persistence, StoreRegistry)
            .PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var store = new PublicationChannelStore(new ReadOnlyPublicationPersistence(persistence), StoreRegistry);
        var epoch = published.Channel!.Epoch;

        var publishError = await Assert.That(async () =>
                await store.PublishAsync(Channel, proposed.ManifestBytes, proposed.Objects, epoch))
            .Throws<InvalidOperationException>();
        var deleteError = await Assert.That(async () => await store.DeleteChannelAsync(Channel, epoch))
            .Throws<InvalidOperationException>();
        await Assert.That(publishError!.Message).IsEqualTo("The publication store requires writable registry persistence.");
        await Assert.That(deleteError!.Message).IsEqualTo(publishError.Message);

        var reopened = await store.OpenChannelAsync(Channel);
        await Assert.That(reopened.Channel!.Epoch).IsEqualTo(epoch);
        await Assert.That(reopened.Snapshot.Digest).IsEqualTo(published.Snapshot.Digest);
    }

    [Test]
    public async Task ChannelWritePolicyRejectsUnauthorizedAndRevokedChangesWithoutRetainingObjects()
    {
        var persistence = new InMemoryRegistryPersistence();
        var initial = CreateFixture();
        var next = CreateFixture(includeDocument: true);
        var allowed = RegistryAccess.Read;
        var validating = false;
        var store = new PublicationChannelStore(persistence, StoreRegistry,
            canWriteChannel: (path, access) => path.ToXid() == Channel && access == allowed,
            candidateValidator: (_, _) =>
            {
                validating = true;
                allowed = RegistryAccess.Read;
                return ValueTask.CompletedTask;
            });
        var denied = await Assert.That(async () =>
            await store.PublishAsync(Channel, initial.ManifestBytes, initial.Objects, 0)).Throws<PublicationException>();
        await Assert.That(denied!.Code).IsEqualTo("policy_denied");
        await Assert.That(validating).IsFalse();
        var authorized = new PublicationChannelStore(persistence, StoreRegistry,
            canWriteChannel: (path, access) => path.ToXid() == Channel && access == RegistryAccess.Create);
        var selected = await authorized.PublishAsync(Channel, initial.ManifestBytes, initial.Objects, 0);
        using var before = await persistence.ReadSnapshotAsync();
        allowed = RegistryAccess.Update;
        var revoked = await Assert.That(async () =>
            await store.PublishAsync(Channel, next.ManifestBytes, next.Objects, selected.Channel!.Epoch))
            .Throws<PublicationException>();
        await Assert.That(revoked!.Code).IsEqualTo("policy_denied");
        await Assert.That(validating).IsTrue();
        var deletion = await Assert.That(async () =>
            await authorized.DeleteChannelAsync(Channel, selected.Channel!.Epoch)).Throws<PublicationException>();
        await Assert.That(deletion!.Code).IsEqualTo("policy_denied");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var reopened = await store.OpenChannelAsync(Channel);
        await Assert.That(reopened.Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        await Assert.That(reopened.Channel!.Epoch).IsEqualTo(selected.Channel!.Epoch);
    }

    [Test]
    public async Task PublisherRetainsPrePreparationEpochEvenWhenTheWinnerReselectsTheSameManifest()
    {
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var original = CreateFixture();
        await store.PublishAsync(Channel, original.ManifestBytes, original.Objects, 0);
        var observed = await store.OpenChannelAsync(Channel);
        var prepared = CreateFixture(observed.Scope, includeDocument: true, includeParent: true);
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(prepared.Manifest.Parent!, observed.Snapshot)).IsTrue();

        var competitor = new PublicationChannelStore(persistence, StoreRegistry);
        var winner = await competitor.PublishAsync(Channel, original.ManifestBytes, original.Objects, observed.Channel!.Epoch);
        await Assert.That(winner.Snapshot.Digest).IsEqualTo(observed.Snapshot.Digest);
        using var before = await persistence.ReadSnapshotAsync();
        var conflict = await Assert.That(async () =>
            await store.PublishAsync(Channel, prepared.ManifestBytes, prepared.Objects, observed.Channel.Epoch))
            .Throws<PublicationChannelConflictException>();
        await Assert.That(conflict!.ExpectedEpoch).IsEqualTo(observed.Channel.Epoch);
        await Assert.That(conflict.ActualEpoch).IsEqualTo(winner.Channel!.Epoch);
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = await store.OpenChannelAsync(Channel);
        await Assert.That(retained.Channel!.Epoch).IsEqualTo(winner.Channel.Epoch);
        await Assert.That(retained.Snapshot.Digest).IsEqualTo(winner.Snapshot.Digest);
    }

    [Test]
    public async Task StaleEpochIsRejectedWithoutMovingTheChannelHead()
    {
        var fixture = CreateFixture();
        var proposed = CreateFixture(includeDocument: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        await Assert.That(proposed.Manifest.SnapshotId).IsNotEqualTo(fixture.Manifest.SnapshotId);

        var conflict = await Assert.That(async () =>
            {
                await store.PublishAsync(Channel, proposed.ManifestBytes, proposed.Objects, 0);
            })
            .Throws<PublicationChannelConflictException>()
            ?? throw new InvalidOperationException("Expected an epoch conflict.");
        await Assert.That(conflict.Diagnostic.Code).IsEqualTo("mismatched_epoch");
        await Assert.That(conflict.Diagnostic.Path).IsEqualTo(Channel);
        await Assert.That(conflict.ExpectedEpoch).IsEqualTo(new System.Numerics.BigInteger(0));
        await Assert.That(conflict.ActualEpoch).IsEqualTo(new System.Numerics.BigInteger(1));
        var errorArguments = conflict.Data["xregistry.args"] as IReadOnlyDictionary<string, string>;
        await Assert.That(errorArguments).IsNotNull();
        var arguments = errorArguments ?? throw new InvalidOperationException("Expected Core mismatch arguments.");
        await Assert.That(arguments["bad_epoch"]).IsEqualTo("0");
        await Assert.That(arguments["epoch"]).IsEqualTo("1");

        var opened = await store.OpenChannelAsync(Channel);
        await Assert.That(opened.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(1));
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
    }

    [Test]
    public async Task NonzeroEpochForAnUncreatedChannelMismatchesAgainstEpochZero()
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        var conflict = await Assert.That(async () =>
                await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 1))
            .Throws<PublicationChannelConflictException>()
            ?? throw new InvalidOperationException("Expected an epoch conflict.");

        await Assert.That(conflict.Diagnostic.Code).IsEqualTo("mismatched_epoch");
        await Assert.That(conflict.ActualEpoch).IsNull();
        var errorArguments = conflict.Data["xregistry.args"] as IReadOnlyDictionary<string, string>;
        var arguments = errorArguments ?? throw new InvalidOperationException("Expected Core mismatch arguments.");
        await Assert.That(arguments["bad_epoch"]).IsEqualTo("1");
        await Assert.That(arguments["epoch"]).IsEqualTo("0");
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ConcurrentPublishersWithTheSameEpochProduceOneUpdateAndOneCoreMismatch(
        bool existingChannel, bool conflictAtCommit)
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var initialStore = new PublicationChannelStore(persistence, StoreRegistry);
        var firstEpoch = System.Numerics.BigInteger.Zero;
        if (existingChannel)
        {
            var first = await initialStore.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
            firstEpoch = first.Channel!.Epoch;
        }
        var barrier = new SnapshotBarrierPersistence(persistence, 2, conflictAtCommit);
        var concurrentStore = new PublicationChannelStore(barrier, StoreRegistry);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task<PublicationChannelConflictException?> TryPublishAsync()
        {
            try
            {
                await concurrentStore.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects,
                    firstEpoch, deadline.Token);
                return null;
            }
            catch (PublicationChannelConflictException conflict)
            {
                return conflict;
            }
        }

        var outcomes = await Task.WhenAll(TryPublishAsync(), TryPublishAsync());

        await Assert.That(outcomes.Count(static conflict => conflict is null)).IsEqualTo(1);
        var conflict = outcomes.SingleOrDefault(static conflict => conflict is not null)
            ?? throw new InvalidOperationException("Expected one concurrent epoch conflict.");
        await Assert.That(conflict.Diagnostic.Code).IsEqualTo("mismatched_epoch");
        await Assert.That(conflict.ExpectedEpoch).IsEqualTo(firstEpoch);
        await Assert.That(conflict.ActualEpoch).IsEqualTo(firstEpoch + 1);
        var opened = await initialStore.OpenChannelAsync(Channel);
        await Assert.That(opened.Channel!.Epoch).IsEqualTo(firstEpoch + 1);
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(fixture.ManifestBytes)).ToLowerInvariant());
        await Assert.That(barrier.PreparedStreams.All(static stream => !stream.CanRead)).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ConcurrentIndependentChannelsDoNotProduceFalseEpochConflicts(
        bool existingChannels, bool conflictAtCommit)
    {
        const string otherChannel = "/publications/team/channels/candidate";
        var fixture = CreateFixture(includeDocument: true);
        var persistence = new InMemoryRegistryPersistence();
        var initial = new PublicationChannelStore(persistence, StoreRegistry);
        var expectedEpoch = System.Numerics.BigInteger.Zero;
        if (existingChannels)
        {
            await initial.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
            await initial.PublishAsync(otherChannel, fixture.ManifestBytes, fixture.Objects, 0);
            expectedEpoch = System.Numerics.BigInteger.One;
        }

        var barrier = new SnapshotBarrierPersistence(persistence, 2, conflictAtCommit);
        var concurrent = new PublicationChannelStore(barrier, StoreRegistry);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var results = await Task.WhenAll(
            concurrent.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, expectedEpoch, deadline.Token).AsTask(),
            concurrent.PublishAsync(otherChannel, fixture.ManifestBytes, fixture.Objects, expectedEpoch, deadline.Token).AsTask());

        await Assert.That(barrier.PrepareCount).IsEqualTo(3);
        if (!existingChannels) await Assert.That(barrier.PreparedStreams.Length).IsGreaterThan(0);
        await Assert.That(barrier.PreparedStreams.All(static stream => !stream.CanRead)).IsTrue();
        foreach (var result in results)
        {
            await Assert.That(result.Channel!.Epoch).IsEqualTo(expectedEpoch + 1);
            await Assert.That(result.Snapshot.Digest).IsEqualTo(results[0].Snapshot.Digest);
        }
        var stable = await initial.OpenChannelAsync(Channel);
        var candidate = await initial.OpenChannelAsync(otherChannel);
        await Assert.That(stable.Channel!.Epoch).IsEqualTo(expectedEpoch + 1);
        await Assert.That(candidate.Channel!.Epoch).IsEqualTo(expectedEpoch + 1);
        var bundle = await initial.ReplayOfflineBundleAsync(otherChannel);
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(bundle.Objects.Count).IsEqualTo(fixture.Objects.Count);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetryRevalidatesObjectsWrittenByAConcurrentChannel(bool conflictAtCommit)
    {
        const string otherChannel = "/publications/team/channels/candidate";
        var fixtures = new[]
        {
            CreateFixture(registryBytes: "{\"registry\":1}"u8.ToArray()),
            CreateFixture(registryBytes: "{\"registry\":2}"u8.ToArray())
        };
        var persistence = new InMemoryRegistryPersistence();
        var barrier = new SnapshotBarrierPersistence(persistence, 2, conflictAtCommit);
        var store = new PublicationChannelStore(barrier, StoreRegistry);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task<PublicationException?> TryPublishAsync(string channel, Fixture fixture)
        {
            try
            {
                await store.PublishAsync(channel, fixture.ManifestBytes, fixture.Objects, 0, deadline.Token);
                return null;
            }
            catch (PublicationException error)
            {
                return error;
            }
        }

        var results = await Task.WhenAll(TryPublishAsync(Channel, fixtures[0]),
            TryPublishAsync(otherChannel, fixtures[1]));

        await Assert.That(results.Count(static result => result is null)).IsEqualTo(1);
        var failure = results.Single(static result => result is not null)!;
        await Assert.That(failure.Code).IsEqualTo("immutable_object_conflict");
        var winner = results[0] is null ? 0 : 1;
        var retained = new PublicationChannelStore(persistence, StoreRegistry);
        var bundle = await retained.ReplayOfflineBundleAsync(winner == 0 ? Channel : otherChannel);
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixtures[winner].ManifestBytes)).IsTrue();
        await Assert.That(async () => await retained.OpenChannelAsync(winner == 0 ? otherChannel : Channel))
            .Throws<KeyNotFoundException>();
        await Assert.That(barrier.PreparedStreams.All(static stream => !stream.CanRead)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PersistentUnrelatedGenerationChangesReturnConcurrencyInsteadOfEpochMismatch(bool conflictAtCommit)
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var contention = new RepeatedGenerationConflictPersistence(persistence, conflictAtCommit);
        var store = new PublicationChannelStore(contention, StoreRegistry);

        await Assert.That(async () =>
                await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0))
            .Throws<RegistryConcurrencyException>();

        await Assert.That(contention.PrepareCount).IsEqualTo(8);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(8);
        await Assert.That(async () => await store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TransientGenerationConflictsCanSucceedOnTheLastAttempt(bool conflictAtCommit)
    {
        var fixture = CreateFixture(includeDocument: true);
        var persistence = new InMemoryRegistryPersistence();
        var contention = new RepeatedGenerationConflictPersistence(persistence, conflictAtCommit,
            conflictsToInject: 7);
        var store = new PublicationChannelStore(contention, StoreRegistry);

        var published = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);

        await Assert.That(contention.PrepareCount).IsEqualTo(8);
        await Assert.That(published.Channel!.Epoch).IsEqualTo(System.Numerics.BigInteger.One);
        var bundle = await store.ReplayOfflineBundleAsync(Channel);
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(8);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancellationAfterAnUnrelatedGenerationConflictDoesNotRetry(bool conflictAtCommit)
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        using var cancellation = new CancellationTokenSource();
        var contention = new RepeatedGenerationConflictPersistence(persistence, conflictAtCommit, _ =>
        {
            cancellation.Cancel();
            return ValueTask.CompletedTask;
        });
        var store = new PublicationChannelStore(contention, StoreRegistry);

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0, cancellation.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(contention.PrepareCount).IsEqualTo(1);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(1);
        await Assert.That(async () => await store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LastGenerationConflictReportsAChangedChannelEpoch(bool conflictAtCommit)
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var competingStore = new PublicationChannelStore(persistence, StoreRegistry);
        var contention = new RepeatedGenerationConflictPersistence(persistence, conflictAtCommit, async attempt =>
        {
            if (attempt == 8)
            {
                await competingStore.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
            }
        });
        var store = new PublicationChannelStore(contention, StoreRegistry);

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0))
            .Throws<PublicationChannelConflictException>();

        await Assert.That(contention.PrepareCount).IsEqualTo(8);
        await Assert.That(failure!.ExpectedEpoch).IsEqualTo(System.Numerics.BigInteger.Zero);
        await Assert.That(failure.ActualEpoch).IsEqualTo(System.Numerics.BigInteger.One);
        var opened = await competingStore.OpenChannelAsync(Channel);
        await Assert.That(opened.Channel!.Epoch).IsEqualTo(System.Numerics.BigInteger.One);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(9);
    }

    [Test]
    public async Task UnknownCommitOutcomeIsNotRetried()
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var unknown = new UnknownOutcomePersistence(persistence);
        var store = new PublicationChannelStore(unknown, StoreRegistry);

        await Assert.That(async () =>
                await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0))
            .Throws<RegistryCommitOutcomeUnknownException>();

        await Assert.That(unknown.PrepareCount).IsEqualTo(1);
        var retained = await new PublicationChannelStore(persistence, StoreRegistry).OpenChannelAsync(Channel);
        await Assert.That(retained.Channel!.Epoch).IsEqualTo(System.Numerics.BigInteger.One);
        await Assert.That(retained.Snapshot.Digest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(fixture.ManifestBytes)).ToLowerInvariant());
    }

    [Test]
    public async Task MissingEpochCannotReplaceAnExistingHead()
    {
        var fixture = CreateFixture();
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var failure = await Assert.That(async () => await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Path).IsEqualTo("/epoch");
        var retained = await store.OpenChannelAsync(Channel);
        await Assert.That(retained.Channel!.Epoch).IsEqualTo(first.Channel!.Epoch);
        await Assert.That(retained.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
    }

    [Test]
    public async Task ScopeCannotChangeAfterChannelCreation()
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);

        var changed = CreateFixture("urn:example:other");
        var error = await Assert.That(async () =>
            {
                await store.PublishAsync(Channel, changed.ManifestBytes, changed.Objects, 1);
            })
            .Throws<PublicationException>()
            ?? throw new InvalidOperationException("Expected immutable-scope rejection.");
        await Assert.That(error.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Path).IsEqualTo("/head");

        var opened = await store.OpenChannelAsync(Channel);
        await Assert.That(opened.Scope).IsEqualTo("urn:example:release");
        await Assert.That(opened.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(1));
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);

        const string sibling = "/publications/team/channels/other";
        var differentChannel = await store.PublishAsync(sibling, changed.ManifestBytes, changed.Objects, 0);
        await Assert.That((await store.OpenChannelAsync(sibling)).Scope).IsEqualTo("urn:example:other");
        await Assert.That((await store.OpenChannelAsync(Channel)).Scope).IsEqualTo("urn:example:release");
        await Assert.That(differentChannel.Snapshot.Digest).IsNotEqualTo(first.Snapshot.Digest);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AReferenceCannotBeReboundToDifferentBytes(bool retireOriginalChannel)
    {
        var fixture = CreateFixture();
        var changed = CreateFixture(registryBytes: "{\"registry\":false}"u8.ToArray());
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        const string replacement = "/publications/team/channels/replacement";
        if (retireOriginalChannel)
        {
            await store.DeleteChannelAsync(Channel, first.Channel!.Epoch);
            store = new PublicationChannelStore(persistence, StoreRegistry);
        }

        var error = await Assert.That(async () =>
            {
                await store.PublishAsync(retireOriginalChannel ? replacement : Channel,
                    changed.ManifestBytes, changed.Objects, retireOriginalChannel ? 0 : first.Channel!.Epoch);
            })
            .Throws<PublicationException>()
            ?? throw new InvalidOperationException("Expected immutable object conflict.");
        await Assert.That(error.Code).IsEqualTo("immutable_object_conflict");

        if (retireOriginalChannel)
        {
            await Assert.That(async () => await store.OpenChannelAsync(replacement)).Throws<KeyNotFoundException>();
        }
        else
        {
            var opened = await store.OpenChannelAsync(Channel);
            await Assert.That(opened.Channel!.Epoch).IsEqualTo(first.Channel!.Epoch);
            await Assert.That(opened.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
        }

        var bundle = await store.ReplayOfflineBundleAsync(first);
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        var version = fixture.Manifest.Registry.Reference.Version;
        var retained = bundle.Objects.Single(item => item.Descriptor.Reference.Version == version);
        var original = fixture.Objects.Single(item => item.Descriptor.Reference.Version == version);
        await Assert.That(retained.GetExactBytes().SequenceEqual(original.GetExactBytes())).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ADocumentVersionCannotBeReboundToDifferentBytes(bool retireOriginalChannel)
    {
        var fixture = CreateFixture(includeDocument: true);
        var changed = CreateFixture(includeDocument: true, documentBytes: "changed document bytes"u8.ToArray());
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        const string replacement = "/publications/team/channels/replacement";
        if (retireOriginalChannel)
        {
            await store.DeleteChannelAsync(Channel, first.Channel!.Epoch);
        }

        var error = await Assert.That(async () =>
                await store.PublishAsync(retireOriginalChannel ? replacement : Channel, changed.ManifestBytes,
                    changed.Objects, retireOriginalChannel ? 0 : first.Channel!.Epoch))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected immutable document rejection.");

        await Assert.That(error.Code).IsEqualTo("immutable_object_conflict");
        if (retireOriginalChannel)
        {
            await Assert.That(async () => await store.OpenChannelAsync(replacement)).Throws<KeyNotFoundException>();
        }
        else
        {
            var opened = await store.OpenChannelAsync(Channel);
            await Assert.That(opened.Channel!.Epoch).IsEqualTo(first.Channel!.Epoch);
            await Assert.That(opened.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
        }
        var bundle = await store.ReplayOfflineBundleAsync(first);
        var document = fixture.Manifest.Documents.Single().Content.Reference.Version;
        var retained = bundle.Objects.Single(item => item.Descriptor.Reference.Version == document);
        var original = fixture.Objects.Single(item => item.Descriptor.Reference.Version == document);
        await Assert.That(retained.GetExactBytes().SequenceEqual(original.GetExactBytes())).IsTrue();
    }

    [Test]
    public async Task PublishAllowsReusingAnExistingVersionWhenItsBytesMatch()
    {
        var fixture = CreateFixture();
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var first = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);

        var second = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, first.Channel!.Epoch);

        await Assert.That(second.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(2));
        var bundle = await store.ReplayOfflineBundleAsync(Channel);
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    public async Task RollingBackToAPreviouslySelectedManifestAdvancesTheCurrentEpoch()
    {
        var original = CreateFixture();
        var later = CreateFixture(includeDocument: true);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);

        var first = await store.PublishAsync(Channel, original.ManifestBytes, original.Objects, 0);
        var second = await store.PublishAsync(Channel, later.ManifestBytes, later.Objects, first.Channel!.Epoch);
        var rollback = await store.PublishAsync(Channel, original.ManifestBytes, original.Objects,
            second.Channel!.Epoch);

        await Assert.That(first.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(1));
        await Assert.That(second.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(2));
        await Assert.That(rollback.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(3));
        await Assert.That(rollback.Snapshot.Digest).IsEqualTo(first.Snapshot.Digest);
    }

    [Test]
    public async Task OfflineReplayReturnsEveryReferencedObjectByteForByte()
    {
        var fixture = CreateFixture(includeDocument: true, documentBytes: new byte[150_003]);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);

        var bundle = await store.ReplayOfflineBundleAsync(Channel);
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(bundle.Objects.Count).IsEqualTo(fixture.Objects.Count);
        foreach (var expected in fixture.Objects)
        {
            var actual = bundle.Objects.Single(item =>
                PublicationReferenceComparer.ReferencesEqual(item.Descriptor.Reference, expected.Descriptor.Reference));
            var exported = actual.GetExactBytes();
            await Assert.That(exported.SequenceEqual(expected.GetExactBytes())).IsTrue();
            exported[0] ^= 0xff;
        }

        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-package-" + Guid.NewGuid().ToString("N"));
        try
        {
            await bundle.WritePackageAsync(directory);
            var opened = await PublicationPackage.OpenDirectoryAsync(directory);
            var document = await opened.ReadDocumentAsync("/sets/manual/documents/intro/versions/7");
            await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
            await Assert.That(document.SequenceEqual(fixture.Objects[^1].GetExactBytes())).IsTrue();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Test]
    public async Task CompetingPackageExportsCannotBothWriteTheSameDestination()
    {
        var fixture = CreateFixture(includeDocument: true, documentBytes: new byte[150_003]);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        var pin = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var bundle = await store.ReplayOfflineBundleAsync(pin);
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-package-" + Guid.NewGuid().ToString("N"));
        try
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = ExportAsync();
            var second = ExportAsync();
            start.SetResult();
            var outcomes = await Task.WhenAll(first, second);
            await Assert.That(outcomes.Count(static succeeded => succeeded)).IsEqualTo(1);
            await Assert.That(Path.GetFileName(Directory.EnumerateFiles(directory).Single()))
                .IsEqualTo("publication-package.json");
            var reopened = await PublicationPackage.OpenDirectoryAsync(directory);
            await Assert.That(reopened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();

            async Task<bool> ExportAsync()
            {
                await start.Task;
                try
                {
                    await bundle.WritePackageAsync(directory);
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
            }
        }
        finally
        {
            if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); }
        }
    }

    [Test]
    public async Task PackageWriterDoesNotOverwriteANonEmptyDestination()
    {
        var fixture = CreateFixture(includeDocument: true);
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), StoreRegistry);
        await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var bundle = await store.ReplayOfflineBundleAsync(Channel);
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var sentinel = Path.Combine(directory, "sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "preserve");
        try
        {
            await Assert.That(async () => await bundle.WritePackageAsync(directory)).Throws<IOException>();
            await Assert.That(await File.ReadAllTextAsync(sentinel)).IsEqualTo("preserve");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task OfflineReplayDoesNotRequireOrReturnParentManifestBytes()
    {
        var fixture = CreateFixture(includeDocument: true, includeParent: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);

        await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var bundle = await store.ReplayOfflineBundleAsync(Channel);

        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(bundle.Objects.Count).IsEqualTo(fixture.Objects.Count);
        await Assert.That(bundle.Objects.Any(item =>
            PublicationReferenceComparer.ReferencesEqual(item.Descriptor.Reference,
                fixture.Manifest.Parent!.Reference))).IsFalse();
    }

    [Test]
    public async Task OfflineCompletePublicationRequiresAllReferencedBytesBeforeCommit()
    {
        var fixture = CreateFixture(includeDocument: true);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var onlyRegistry = fixture.Objects.Where(item =>
            PublicationReferenceComparer.ReferencesEqual(item.Descriptor.Reference,
                fixture.Manifest.Registry.Reference)).ToArray();

        var error = await Assert.That(async () =>
            {
                await store.PublishAsync(Channel, fixture.ManifestBytes, onlyRegistry, 0);
            })
            .Throws<PublicationException>()
            ?? throw new InvalidOperationException("Expected missing offline content rejection.");
        await Assert.That(error.Code).IsEqualTo("bundle_object_missing");
        var missingChannel = await Assert.That(async () =>
            {
                await store.OpenChannelAsync(Channel);
            })
            .Throws<KeyNotFoundException>();
        await Assert.That(missingChannel).IsNotNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LinkedPublicationCannotContradictAnAlreadyRetainedDocument(bool sameBytes)
    {
        var initial = CreateFixture(includeDocument: true);
        var bytes = initial.Objects[1].GetExactBytes();
        if (!sameBytes) { bytes[0] ^= 1; }
        var next = CreateFixture(completeness: "linked", includeDocument: true,
            documentBytes: bytes);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var previous = await store.PublishAsync(Channel, initial.ManifestBytes, initial.Objects, 0);

        if (sameBytes)
        {
            var updated = await store.PublishAsync(Channel, next.ManifestBytes, [next.Objects[0]], 1);
            await Assert.That(updated.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(2));
        }
        else
        {
            var error = await Assert.That(async () => await store.PublishAsync(Channel, next.ManifestBytes, [next.Objects[0]], 1))
                .Throws<PublicationException>();
            await Assert.That(error!.Code).IsEqualTo("immutable_object_conflict");
            var current = await store.OpenChannelAsync(Channel);
            await Assert.That(current.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
            await Assert.That(current.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
        }
    }

    [Test]
    [Arguments("matching")]
    [Arguments("wrong-digest")]
    [Arguments("replace-before-commit")]
    [Arguments("delete-before-commit")]
    public async Task LinkedPublicationVerifiesAndProtectsOrdinaryCoreDocuments(string scenario)
    {
        const string xid = "/sets/manual/documents/intro/versions/7";
        var fixture = CreateFixture(completeness: "linked");
        var options = new RegistryEngineOptions
        {
            RegistryId = "publication-test",
            PublicRoot = new Uri(StoreRegistry.Endpoint),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"sets":{"singular":"set","resources":{"documents":{"singular":"artifact","maxversions":1}}}}}"""))
        };
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "publisher")], "test")));
        byte[] retained = [0, 0xff];
        var descriptor = Descriptor(xid, scenario == "wrong-digest" ? [0, 0xfe] : retained, StoreRegistry);
        var manifest = PublicationManifest.Create(fixture.Manifest.Scope, "assembled", "linked", fixture.Manifest.Registry,
            [new(xid, "urn:example:origin", xid, "https://author.example.test/intro", descriptor)]);
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-retained-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var files = LocalFileStore.Initialize(directory))
            using (var persistence = new LocalRegistryPersistence(files))
            {
                var engine = new RegistryEngine(options, persistence, new AllowCorePolicy());
                using var stream = new MemoryStream(retained, writable: false);
                await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(xid)) { Document = stream }, context);

                var store = scenario is "replace-before-commit" or "delete-before-commit"
                    ? new PublicationChannelStore(new RepeatedGenerationConflictPersistence(persistence, conflictAtCommit: true,
                        afterConflict: async _ =>
                        {
                            using var changed = new MemoryStream([0, 0xfe]);
                            var operation = scenario == "replace-before-commit"
                                ? new RegistryOperation(RegistryAction.Replace, RegistryPath.Parse(xid)) { Document = changed }
                                : new RegistryOperation(RegistryAction.Delete, RegistryPath.Parse(xid));
                            await engine.ExecuteAsync(operation, context);
                        }, conflictsToInject: 1), StoreRegistry)
                    : new PublicationChannelStore(persistence, StoreRegistry);
                if (scenario != "matching")
                {
                    var failure = await Assert.That(async () =>
                            await store.PublishAsync(Channel, manifest.GetExactBytes(), fixture.Objects, 0))
                        .Throws<PublicationException>();
                    await Assert.That(failure!.Code).IsEqualTo(scenario == "delete-before-commit" ? "object_not_found" : "digest_mismatch");
                    await Assert.That(async () => await store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
                    return;
                }

                var open = await store.PublishAsync(Channel, manifest.GetExactBytes(), fixture.Objects, 0);
                await CheckProtectionAsync(engine);
                var stillSelected = await store.OpenChannelAsync(Channel);
                await Assert.That(stillSelected.Snapshot.Digest).IsEqualTo(open.Snapshot.Digest);
                await Assert.That(stillSelected.Channel!.Epoch).IsEqualTo(open.Channel!.Epoch);
                await store.DeleteChannelAsync(Channel, open.Channel!.Epoch);
            }

            using var reopenedFiles = LocalFileStore.Open(directory);
            using var reopenedPersistence = new LocalRegistryPersistence(reopenedFiles);
            await CheckProtectionAsync(new RegistryEngine(options, reopenedPersistence, new AllowCorePolicy()));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        async Task CheckProtectionAsync(RegistryEngine engine)
        {
            var metadata = await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(xid + "$details"))
            {
                Metadata = RegistryJson.Parse("""{"name":"Retained"}""")
            }, context);
            await Assert.That(metadata.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("Retained");
            var denied = await Assert.That(async () => await engine.ExecuteAsync(
                new(RegistryAction.Delete, RegistryPath.Parse("/sets/manual/documents/intro")), context)).Throws<RegistryException>();
            await Assert.That(denied!.Diagnostic.Code).IsEqualTo("policy_denied");
            using var replacement = new MemoryStream([1, 2]);
            var refused = await Assert.That(async () => await engine.ExecuteAsync(
                new(RegistryAction.Replace, RegistryPath.Parse(xid)) { Document = replacement }, context)).Throws<RegistryException>();
            await Assert.That(refused!.Diagnostic.Code).IsEqualTo("policy_denied");

            var next = RegistryPath.Parse("/sets/manual/documents/intro/versions/8");
            using var nextBytes = new MemoryStream([3, 4]);
            var pruneRefused = await Assert.That(async () => await engine.ExecuteAsync(
                new(RegistryAction.Replace, next) { Document = nextBytes }, context)).Throws<RegistryException>();
            await Assert.That(pruneRefused!.Diagnostic.Code).IsEqualTo("policy_denied");
            var notCreated = await Assert.That(async () => await engine.ExecuteAsync(
                new(RegistryAction.Read, next), context)).Throws<RegistryException>();
            await Assert.That(notCreated!.Diagnostic.Code).IsEqualTo("not_found");

            var read = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(xid)), context);
            using var document = read.Document!.OpenRead();
            using var bytes = new MemoryStream();
            await document.CopyToAsync(bytes);
            await Assert.That(bytes.ToArray().SequenceEqual(retained)).IsTrue();
        }
    }

    private sealed class AllowCorePolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    [Test]
    public async Task LinkedPublicationCannotAdvanceTheHeadIfRetainedBytesDisappearBeforeCommit()
    {
        var fixture = CreateFixture(includeDocument: true);
        var retained = fixture.Objects[1];
        var next = CreateFixture(completeness: "linked", includeDocument: true, documentBytes: retained.GetExactBytes());
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var previous = await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
        var key = "publication/v1/objects/" + PublicationReferenceComparer.GetReferenceIdentityKey(retained.Descriptor.Reference);
        var conflicting = new RepeatedGenerationConflictPersistence(persistence, conflictAtCommit: true,
            afterConflict: async _ =>
            {
                using var snapshot = await persistence.ReadSnapshotAsync();
                using var removal = await persistence.PrepareAsync(snapshot.Generation, [RegistryMutation.Delete(key)]);
                await removal.CommitAsync();
            }, conflictsToInject: 1);
        var publishing = new PublicationChannelStore(conflicting, StoreRegistry);

        var failure = await Assert.That(async () =>
                await publishing.PublishAsync(Channel, next.ManifestBytes, [next.Objects[0]], 1))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("object_not_found");
        var current = await store.OpenChannelAsync(Channel);
        await Assert.That(current.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        await Assert.That(current.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
    }

    [Test]
    public async Task LinkedPublicationCannotAdvanceTheHeadWithCorruptRetainedBytes()
    {
        var initial = CreateFixture(includeDocument: true);
        var storedDocument = initial.Objects[1];
        var bytes = storedDocument.GetExactBytes();
        var next = CreateFixture(completeness: "linked", includeDocument: true, documentBytes: bytes);
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        var previous = await store.PublishAsync(Channel, initial.ManifestBytes, initial.Objects, 0);

        var key = "publication/v1/objects/" +
            PublicationReferenceComparer.GetReferenceIdentityKey(storedDocument.Descriptor.Reference);
        using (var snapshot = await persistence.ReadSnapshotAsync())
        {
            var retained = snapshot.Find(key) ?? throw new InvalidOperationException("Expected a retained document.");
            bytes[0] ^= 1;
            using var corrupt = new MemoryStream(bytes, writable: false);
            using var candidate = await persistence.PrepareAsync(snapshot.Generation,
                [RegistryMutation.PutDocument(key, retained.Metadata, corrupt)]);
            await candidate.CommitAsync();
        }

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, next.ManifestBytes, [next.Objects[0]], 1))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("digest_mismatch");
        var current = await store.OpenChannelAsync(Channel);
        await Assert.That(current.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        await Assert.That(current.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
    }

    [Test]
    public async Task LinkedPublicationCannotBeReplayedAsAnOfflineBundle()
    {
        var fixture = CreateFixture("urn:example:release", "linked");
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, StoreRegistry);
        await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);

        var error = await Assert.That(async () =>
            {
                await store.ReplayOfflineBundleAsync(Channel);
            })
            .Throws<PublicationException>()
            ?? throw new InvalidOperationException("Expected linked bundle rejection.");
        await Assert.That(error.Code).IsEqualTo("bundle_incomplete");
    }

    [Test]
    public async Task DurablePersistenceReopensTheChannelAndRetainedObjects()
    {
        var fixture = CreateFixture(includeDocument: true);
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var fileStore = LocalFileStore.Initialize(directory))
            using (var persistence = new LocalRegistryPersistence(fileStore))
            {
                var store = new PublicationChannelStore(persistence, StoreRegistry);
                await store.PublishAsync(Channel, fixture.ManifestBytes, fixture.Objects, 0);
            }

            using var reopenedFileStore = LocalFileStore.Open(directory);
            using var reopenedPersistence = new LocalRegistryPersistence(reopenedFileStore);
            var bundle = await new PublicationChannelStore(reopenedPersistence, StoreRegistry)
                .ReplayOfflineBundleAsync(Channel);
            await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
            await Assert.That(bundle.Objects.Count).IsEqualTo(fixture.Objects.Count);
            foreach (var expected in fixture.Objects)
            {
                var actual = bundle.Objects.Single(item =>
                    PublicationReferenceComparer.ReferencesEqual(item.Descriptor.Reference, expected.Descriptor.Reference));
                await Assert.That(actual.GetExactBytes().SequenceEqual(expected.GetExactBytes())).IsTrue();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<PersistenceImage> CapturePersistenceAsync(IRegistryPersistence persistence)
    {
        using var snapshot = await persistence.ReadSnapshotAsync();
        var records = new List<PersistedRecord>();
        foreach (var record in snapshot.EnumerateRecords().OrderBy(static item => item.Key, StringComparer.Ordinal))
        {
            string? document = null;
            if (record.HasDocument)
            {
                using var stream = snapshot.OpenDocument(record.Key);
                using var bytes = new MemoryStream();
                await stream.CopyToAsync(bytes);
                document = Convert.ToBase64String(bytes.ToArray());
            }
            records.Add(new PersistedRecord(record.Key, record.Metadata.RootElement.GetRawText(), document));
        }

        return new PersistenceImage(snapshot.Generation, records);
    }

    private static async Task AssertPersistenceUnchangedAsync(IRegistryPersistence persistence, PersistenceImage before)
    {
        var after = await CapturePersistenceAsync(persistence);
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(after.Records.Count).IsEqualTo(before.Records.Count);
        await Assert.That(after.Records.SequenceEqual(before.Records)).IsTrue();
    }

    private static async Task AssertRetainedPublicationAsync(PublicationChannelStore store,
        IRegistryPersistence persistence, Fixture fixture, PublicationOpenRecord expected, PersistenceImage before)
    {
        var opened = await store.OpenChannelAsync(Channel);
        await Assert.That(opened.Channel!.Resource).IsEqualTo(Channel);
        await Assert.That(opened.Channel.Epoch).IsEqualTo(expected.Channel!.Epoch);
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(expected.Snapshot.Digest);
        await Assert.That(opened.Snapshot.Reference.Version).IsEqualTo(expected.Snapshot.Reference.Version);
        var bundle = await store.ReplayOfflineBundleAsync(Channel);
        await AssertBundleMatchesFixtureAsync(bundle, fixture);
        await AssertPersistenceUnchangedAsync(persistence, before);
    }

    private static async Task AssertBundleMatchesFixtureAsync(PublicationBundle bundle, Fixture fixture)
    {
        await Assert.That(bundle.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(bundle.Objects.Count).IsEqualTo(fixture.Objects.Count);
        foreach (var expectedObject in fixture.Objects)
        {
            var actual = bundle.Objects.Single(item =>
                PublicationReferenceComparer.ReferencesEqual(item.Descriptor.Reference, expectedObject.Descriptor.Reference));
            await Assert.That(actual.GetExactBytes().SequenceEqual(expectedObject.GetExactBytes())).IsTrue();
        }
    }

    private static async Task<string> CorruptIdentityRecordAsync(
        InMemoryRegistryPersistence persistence, bool group, string corruption)
    {
        using var snapshot = await persistence.ReadSnapshotAsync();
        var collection = group ? "publication/v1/groups" : "publication/v1/channels";
        var record = snapshot.GetChildren(collection).Single();
        var json = JsonNode.Parse(record.Metadata.RootElement.GetRawText())!.AsObject();
        using var unexpectedDocument = new MemoryStream("unexpected index document"u8.ToArray(), writable: false);
        RegistryMutation mutation;
        if (corruption == "missing-group")
        {
            mutation = RegistryMutation.Delete(record.Key);
        }
        else if (corruption == "unexpected-document")
        {
            mutation = RegistryMutation.PutDocument(record.Key, record.Metadata, unexpectedDocument);
        }
        else if (corruption == "non-object")
        {
            mutation = RegistryMutation.PutWithoutDocument(record.Key, RegistryJson.Parse("[]"));
        }
        else
        {
            switch (corruption)
            {
                case "missing-format": json.Remove("format"); break;
                case "format-number": json["format"] = 1; break;
                case "wrong-format": json["format"] = "xregistry-publication-group/2"; break;
                case "missing-type": json.Remove("type"); break;
                case "type-number": json["type"] = 1; break;
                case "wrong-type": json["type"] = "othergroups"; break;
                case "missing-id": json.Remove("id"); break;
                case "id-number": json["id"] = 1; break;
                case "invalid-id": json["id"] = ""; break;
                case "unrelated-id": json["id"] = "other"; break;
                case "id-case": json["id"] = "TEAM"; break;
                case "missing-resource": json.Remove("resource"); break;
                case "resource-number": json["resource"] = 1; break;
                case "resource-other-group": json["resource"] = "/publications/other/channels/stable"; break;
                case "resource-other-channel": json["resource"] = "/publications/team/channels/other"; break;
                case "resource-group-case": json["resource"] = "/publications/TEAM/channels/stable"; break;
                default: throw new InvalidOperationException("Unknown test corruption: " + corruption);
            }
            mutation = RegistryMutation.PutWithoutDocument(record.Key, RegistryJson.Parse(json.ToJsonString()));
        }

        using var candidate = await persistence.PrepareAsync(snapshot.Generation, [mutation]);
        await candidate.CommitAsync();
        return record.Key;
    }

    private static async Task AssertCorruptionPreservedOtherRecordsAsync(PersistenceImage original,
        PersistenceImage corrupted, string changedKey, PublicationOpenRecord expected, Fixture fixture)
    {
        await Assert.That(corrupted.Generation).IsEqualTo(original.Generation + 1);
        await Assert.That(original.Records.Where(record => record.Key != changedKey)
            .SequenceEqual(corrupted.Records.Where(record => record.Key != changedKey))).IsTrue();
        var channel = corrupted.Records.Single(static record =>
            record.Key.StartsWith("publication/v1/channels/", StringComparison.Ordinal));
        using var metadata = System.Text.Json.JsonDocument.Parse(channel.Metadata);
        await Assert.That(metadata.RootElement.GetProperty("epoch").GetInt64())
            .IsEqualTo((long)expected.Channel!.Epoch);
        await Assert.That(metadata.RootElement.GetProperty("snapshot").GetProperty("digest").GetString())
            .IsEqualTo(expected.Snapshot.Digest);
        await Assert.That(corrupted.Records.Any(record =>
            record.DocumentBase64 == Convert.ToBase64String(fixture.ManifestBytes))).IsTrue();
        foreach (var item in fixture.Objects)
        {
            var exact = Convert.ToBase64String(item.GetExactBytes());
            await Assert.That(corrupted.Records.Any(record => record.DocumentBase64 == exact)).IsTrue();
        }
    }

    private sealed record PersistedRecord(string Key, string Metadata, string? DocumentBase64);

    private sealed record PersistenceImage(long Generation, IReadOnlyList<PersistedRecord> Records);

    private static Fixture CreateFixture(string scope = "urn:example:release",
        string completeness = "offline-complete", bool includeDocument = false, byte[]? registryBytes = null,
        bool includeParent = false, byte[]? documentBytes = null)
    {
        registryBytes ??= "{\"registry\":true}"u8.ToArray();
        var registryDescriptor = Descriptor("/publications/team/objects/registry/versions/content", registryBytes,
            StoreRegistry);
        var objects = new List<PublicationStoredObject>
        {
            new(registryDescriptor, registryBytes)
        };
        var root = new JsonObject
        {
            ["format"] = "xregistry-publication/1",
            ["scope"] = scope,
            ["capture"] = "assembled",
            ["completeness"] = completeness,
            ["registry"] = DescriptorJson(registryDescriptor),
            ["documents"] = new JsonArray()
        };

        if (includeParent)
        {
            var parentManifest = new JsonObject
            {
                ["format"] = "xregistry-publication/1",
                ["scope"] = scope,
                ["capture"] = "assembled",
                ["completeness"] = "offline-complete",
                ["registry"] = DescriptorJson(registryDescriptor),
                ["documents"] = new JsonArray()
            };
            var parentBytes = Encoding.UTF8.GetBytes(parentManifest.ToJsonString());
            var parentId = Convert.ToHexString(SHA256.HashData(parentBytes)).ToLowerInvariant();
            root["parent"] = DescriptorJson(Descriptor(
                $"/publications/team/snapshots/{parentId}/versions/manifest", parentBytes, StoreRegistry));
        }

        if (includeDocument)
        {
            documentBytes ??= "captured document bytes"u8.ToArray();
            var documentDescriptor = Descriptor("/publications/team/objects/documents/versions/intro",
                documentBytes, StoreRegistry);
            objects.Add(new(documentDescriptor, documentBytes));
            root["documents"]!.AsArray().Add((JsonNode)new JsonObject
            {
                ["viewVersion"] = "/sets/manual/documents/intro/versions/7",
                ["originRegistry"] = "https://author.example.test/registry",
                ["originVersion"] = "/sets/manual/documents/intro/versions/7",
                ["base"] = "https://author.example.test/manual/intro.txt",
                ["content"] = DescriptorJson(documentDescriptor)
            });
        }

        var manifestBytes = Encoding.UTF8.GetBytes(root.ToJsonString());
        var manifest = PublicationManifest.Parse(manifestBytes);
        return new(manifestBytes, manifest, objects);
    }

    private static PublicationByteDescriptor Descriptor(string version, byte[] bytes,
        PublicationRegistryAccess registry) =>
        new(new PublicationVersionReference(registry, version),
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);

    private static PublicationReadClient StoreReader(PublicationChannelStore store) =>
        new((_, _) => ValueTask.FromResult(store.OpenReadBinding()));

    private static JsonObject DescriptorJson(PublicationByteDescriptor descriptor)
    {
        var parameters = new JsonObject();
        foreach (var pair in descriptor.Reference.Registry.Parameters)
        {
            parameters[pair.Key] = pair.Value;
        }

        var registry = new JsonObject
        {
            ["binding"] = descriptor.Reference.Registry.Binding,
            ["endpoint"] = descriptor.Reference.Registry.Endpoint
        };
        if (parameters.Count != 0)
        {
            registry["parameters"] = parameters;
        }

        return new JsonObject
        {
            ["reference"] = new JsonObject
            {
                ["registry"] = registry,
                ["version"] = descriptor.Reference.Version
            },
            ["digest"] = descriptor.Digest,
            ["size"] = checked((long)descriptor.Size)
        };
    }

    private sealed record Fixture(byte[] ManifestBytes, PublicationManifest Manifest,
        IReadOnlyList<PublicationStoredObject> Objects);

    private sealed class SnapshotBarrierPersistence(
        IRegistryPersistence inner, int synchronizedReads, bool synchronizePrepares = false)
        : IRegistryPersistence
    {
        private readonly TaskCompletionSource<bool> _snapshotsCaptured =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _candidatesPrepared =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Collections.Concurrent.ConcurrentBag<Stream> _preparedStreams = [];
        private int _readCount;
        private int _prepareCount;

        public bool IsReadOnly => inner.IsReadOnly;

        public int PrepareCount => Volatile.Read(ref _prepareCount);
        public Stream[] PreparedStreams => _preparedStreams.ToArray();

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.ReadSnapshotAsync(cancellationToken);
            var readNumber = Interlocked.Increment(ref _readCount);
            if (readNumber <= synchronizedReads)
            {
                if (readNumber == synchronizedReads)
                {
                    _snapshotsCaptured.TrySetResult(true);
                }

                try
                {
                    await _snapshotsCaptured.Task.WaitAsync(cancellationToken);
                }
                catch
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
            var number = Interlocked.Increment(ref _prepareCount);
            foreach (var mutation in mutations)
            {
                if (mutation.Document is { } stream) _preparedStreams.Add(stream);
            }
            var candidate = await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            if (synchronizePrepares && number <= synchronizedReads)
            {
                if (number == synchronizedReads) _candidatesPrepared.TrySetResult(true);
                try
                {
                    await _candidatesPrepared.Task.WaitAsync(cancellationToken);
                }
                catch
                {
                    candidate.Dispose();
                    throw;
                }
            }
            return candidate;
        }
    }

    private sealed class ReadOnlyPublicationPersistence(IRegistryPersistence inner) : IRegistryPersistence
    {
        public bool IsReadOnly => true;

        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Read-only publication persistence does not prepare mutations.");
    }

    private sealed class RepeatedGenerationConflictPersistence(
        IRegistryPersistence inner, bool conflictAtCommit, Func<int, ValueTask>? afterConflict = null,
        int conflictsToInject = int.MaxValue)
        : IRegistryPersistence
    {
        private int _prepareCount;

        public bool IsReadOnly => inner.IsReadOnly;
        public int PrepareCount => Volatile.Read(ref _prepareCount);
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _prepareCount);
            if (attempt > conflictsToInject)
            {
                return await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            }
            if (!conflictAtCommit) await AdvanceUnrelatedGenerationAsync(cancellationToken);
            try
            {
                var candidate = await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
                return conflictAtCommit ? new ConflictingCommit(this, candidate) : candidate;
            }
            catch (RegistryConcurrencyException)
            {
                await NotifyConflictAsync();
                throw;
            }
        }

        private async ValueTask AdvanceUnrelatedGenerationAsync(CancellationToken cancellationToken)
        {
            using var snapshot = await inner.ReadSnapshotAsync(cancellationToken);
            using var candidate = await inner.PrepareAsync(snapshot.Generation,
                [RegistryMutation.PutWithoutDocument("tests/unrelated", RegistryJson.Parse("{}"))], cancellationToken);
            await candidate.CommitAsync(cancellationToken);
        }

        private ValueTask NotifyConflictAsync() =>
            afterConflict?.Invoke(PrepareCount) ?? ValueTask.CompletedTask;

        private sealed class ConflictingCommit(
            RepeatedGenerationConflictPersistence owner, IRegistryCommit candidate) : IRegistryCommit
        {
            public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
            {
                await owner.AdvanceUnrelatedGenerationAsync(cancellationToken);
                try
                {
                    return await candidate.CommitAsync(cancellationToken);
                }
                catch (RegistryConcurrencyException)
                {
                    await owner.NotifyConflictAsync();
                    throw;
                }
            }

            public void Dispose() => candidate.Dispose();
        }
    }

    private sealed class UnknownOutcomePersistence(IRegistryPersistence inner) : IRegistryPersistence
    {
        public bool IsReadOnly => inner.IsReadOnly;
        public int PrepareCount { get; private set; }
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            PrepareCount++;
            return new UnknownCommit(await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken));
        }

        private sealed class UnknownCommit(IRegistryCommit candidate) : IRegistryCommit
        {
            public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
            {
                await candidate.CommitAsync(cancellationToken);
                throw new RegistryCommitOutcomeUnknownException("The acknowledgement was lost.");
            }

            public void Dispose() => candidate.Dispose();
        }
    }
}
