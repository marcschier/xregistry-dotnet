// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Publication;
using XRegistry.Publication.Server;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace XRegistry.Publication.Server.Tests;

public class PublicationRequiredExtensionTests
{
    private const string Channel = "/publications/team/channels/stable";
    private const string ExtensionUri = "urn:example:required";
    private const string OptionalExtensionUri = "urn:example:optional";
    private const string ViewVersion = "/sets/manual/documents/intro/versions/v1";
    private static readonly PublicationRegistryAccess Storage = new("http",
        "https://publisher.example.test", new Dictionary<string, string>(StringComparer.Ordinal));

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnsupportedRequiredExtensionCannotAdvanceAChannel(bool existing)
    {
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, Storage);
        var plain = CreateCandidate(required: false);
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await store.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
        }

        var candidate = CreateCandidate(required: true);
        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, existing ? 1 : 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unsupported extension rejection.");

        await Assert.That(failure.Code).IsEqualTo("unsupported_required_extension");
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation);
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var opened = await store.OpenChannelAsync(Channel);
            await Assert.That(opened.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(opened.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaleEpochIsReportedBeforeExtensionValidation(bool existing)
    {
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, Storage);
        var plain = CreateCandidate(required: false);
        if (existing)
        {
            await store.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
        }
        var before = await PersistenceImageAsync(persistence);
        var candidate = CreateCandidate(required: true);

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, existing ? 0 : 1))
            .Throws<PublicationChannelConflictException>()
            ?? throw new InvalidOperationException("Expected an epoch mismatch.");

        await Assert.That(failure.ActualEpoch).IsEqualTo(
            existing ? new System.Numerics.BigInteger(1) : (System.Numerics.BigInteger?)null);
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task StaleEpochPrecedesCandidateStorageAccessValidation(bool required, bool existing)
    {
        var persistence = new InMemoryRegistryPersistence();
        var valid = new PublicationChannelStore(persistence, Storage);
        var plain = CreateCandidate(required: false);
        if (existing)
        {
            await valid.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
        }

        var invalidAccess = new PublicationRegistryAccess("http", "relative/path",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var validator = new DelegateValidator(ExtensionUri);
        var invalid = new PublicationChannelStore(persistence, invalidAccess, extensionValidators: [validator]);
        var candidate = CreateCandidate(required);
        var before = await PersistenceImageAsync(persistence);

        var conflict = await Assert.That(async () =>
                await invalid.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects,
                    existing ? 0 : 1))
            .Throws<PublicationChannelConflictException>()
            ?? throw new InvalidOperationException("Expected an epoch mismatch.");

        await Assert.That(conflict.ActualEpoch).IsEqualTo(
            existing ? new System.Numerics.BigInteger(1) : (System.Numerics.BigInteger?)null);
        await Assert.That(validator.Invocations).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);

        var invalidCandidate = await Assert.That(async () =>
                await invalid.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects,
                    existing ? 1 : 0))
            .Throws<PublicationException>()
            ?? throw new InvalidOperationException("Expected invalid storage access.");

        await Assert.That(invalidCandidate.Code).IsEqualTo("invalid_uri");
        await Assert.That(validator.Invocations).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    [Arguments("offline-complete")]
    [Arguments("linked")]
    public async Task RequiredValidatorReadsPinnedCandidateBeforeTheHeadMoves(string completeness)
    {
        var persistence = new InMemoryRegistryPersistence();
        PublicationChannelStore? store = null;
        string? observedPreviousHead = null;
        System.Numerics.BigInteger? observedChannelEpoch = null;
        byte[]? observedManifest = null;
        byte[]? observedRegistry = null;
        byte[]? observedExtension = null;
        byte[]? observedDocument = null;
        var validator = new DelegateValidator(ExtensionUri, async (snapshot, extensionBytes, token) =>
        {
            var oldHead = await store!.OpenChannelAsync(Channel, token);
            observedPreviousHead = oldHead.Snapshot.Digest;
            observedChannelEpoch = snapshot.OpenRecord.Channel!.Epoch;
            observedManifest = snapshot.GetExactManifestBytes();
            observedRegistry = snapshot.GetExactRegistryBytes();
            observedExtension = extensionBytes.ToArray();
            observedDocument = await snapshot.ReadDocumentAsync(ViewVersion, token);
        });
        var optional = new DelegateValidator(OptionalExtensionUri);
        store = new PublicationChannelStore(persistence, Storage, extensionValidators: [validator, optional]);
        var plain = CreateCandidate(required: false);
        var previous = await store.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
        var candidate = CreateCandidate(required: true, completeness: completeness, includeDocument: true,
            includeOptional: true);

        var selected = await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 1);

        await Assert.That(validator.Invocations).IsEqualTo(1);
        await Assert.That(optional.Invocations).IsZero();
        await Assert.That(observedPreviousHead).IsEqualTo(previous.Snapshot.Digest);
        await Assert.That(observedChannelEpoch).IsEqualTo(new System.Numerics.BigInteger(2));
        await Assert.That(observedManifest!.SequenceEqual(candidate.Manifest.GetExactBytes())).IsTrue();
        await Assert.That(observedRegistry!.SequenceEqual(candidate.RegistryBytes)).IsTrue();
        await Assert.That(observedExtension!.SequenceEqual(candidate.ExtensionBytes!)).IsTrue();
        await Assert.That(observedDocument!.SequenceEqual(candidate.DocumentBytes!)).IsTrue();
        await Assert.That(selected.Snapshot.Digest).IsNotEqualTo(previous.Snapshot.Digest);
        await Assert.That((await store.OpenChannelAsync(Channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CandidateValidatorRunsAfterRequiredExtensionsBeforeHeadMovement(bool required)
    {
        var persistence = new InMemoryRegistryPersistence();
        var bootstrap = new PublicationChannelStore(persistence, Storage);
        var plain = CreateCandidate(required: false);
        var previous = await bootstrap.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
        var candidate = CreateCandidate(required, includeDocument: required);
        var calls = new List<string>();
        byte[]? manifest = null;
        byte[]? registry = null;
        byte[]? document = null;
        string? visibleHead = null;
        System.Numerics.BigInteger? candidateEpoch = null;
        PublicationChannelStore? store = null;
        var extension = new DelegateValidator(ExtensionUri, (_, _, _) =>
        {
            calls.Add("extension");
            return ValueTask.CompletedTask;
        });
        store = new PublicationChannelStore(persistence, Storage, extensionValidators: [extension],
            candidateValidator: async (snapshot, token) =>
            {
                calls.Add("candidate");
                visibleHead = (await store!.OpenChannelAsync(Channel, token)).Snapshot.Digest;
                candidateEpoch = snapshot.OpenRecord.Channel!.Epoch;
                manifest = snapshot.GetExactManifestBytes();
                registry = snapshot.GetExactRegistryBytes();
                if (required)
                {
                    document = await snapshot.ReadDocumentAsync(ViewVersion, token);
                }
            });

        var selected = await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 1);

        await Assert.That(calls.SequenceEqual(required ? ["extension", "candidate"] : ["candidate"])).IsTrue();
        await Assert.That(visibleHead).IsEqualTo(previous.Snapshot.Digest);
        await Assert.That(candidateEpoch).IsEqualTo(new System.Numerics.BigInteger(2));
        await Assert.That(manifest!.SequenceEqual(candidate.Manifest.GetExactBytes())).IsTrue();
        await Assert.That(registry!.SequenceEqual(candidate.RegistryBytes)).IsTrue();
        if (required)
        {
            await Assert.That(document!.SequenceEqual(candidate.DocumentBytes!)).IsTrue();
        }
        var reopened = await store.OpenChannelAsync(Channel);
        await Assert.That(reopened.Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        await Assert.That(reopened.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(2));
        var published = await store.ReplayOfflineBundleAsync(reopened);
        await Assert.That(published.GetExactManifestBytes().SequenceEqual(candidate.Manifest.GetExactBytes())).IsTrue();
        await Assert.That(published.Objects.Count).IsEqualTo(candidate.Objects.Count);
        foreach (var expected in candidate.Objects)
        {
            var actual = published.Objects.Single(item =>
                PublicationReferenceComparer.DescriptorsEqual(item.Descriptor, expected.Descriptor));
            await Assert.That(actual.GetExactBytes().SequenceEqual(expected.GetExactBytes())).IsTrue();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task CandidateValidatorFailureOrCancellationLeavesStateUnchanged(bool existing, bool cancel)
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: false);
        if (existing)
        {
            var bootstrap = new PublicationChannelStore(persistence, Storage);
            await bootstrap.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);
        }
        var before = await PersistenceImageAsync(persistence);
        using var cancellation = new CancellationTokenSource();
        var rejection = new InvalidOperationException("The candidate validator rejected the capture.");
        var calls = 0;
        var store = new PublicationChannelStore(persistence, Storage, candidateValidator: (_, _) =>
        {
            calls++;
            if (cancel)
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            }
            throw rejection;
        });

        if (cancel)
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects,
                        existing ? 1 : 0, cancellation.Token))
                .Throws<OperationCanceledException>();
            await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects,
                        existing ? 1 : 0))
                .Throws<InvalidOperationException>();
            await Assert.That(ReferenceEquals(failure, rejection)).IsTrue();
        }

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaleEpochPreventsCandidateValidator(bool existing)
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: false);
        if (existing)
        {
            var bootstrap = new PublicationChannelStore(persistence, Storage);
            await bootstrap.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);
        }
        var before = await PersistenceImageAsync(persistence);
        var calls = 0;
        var store = new PublicationChannelStore(persistence, Storage, candidateValidator: (_, _) =>
        {
            calls++;
            return ValueTask.CompletedTask;
        });

        var conflict = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects,
                    existing ? 0 : 1))
            .Throws<PublicationChannelConflictException>()
            ?? throw new InvalidOperationException("Expected an epoch mismatch.");

        await Assert.That(conflict.ActualEpoch).IsEqualTo(
            existing ? new System.Numerics.BigInteger(1) : (System.Numerics.BigInteger?)null);
        await Assert.That(calls).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    public async Task CandidateValidatorIsNotInvokedBeforeRequiredExtensionSupport()
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: true);
        var before = await PersistenceImageAsync(persistence);
        var calls = 0;
        var store = new PublicationChannelStore(persistence, Storage, candidateValidator: (_, _) =>
        {
            calls++;
            return ValueTask.CompletedTask;
        });

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unsupported extension.");

        await Assert.That(failure.Code).IsEqualTo("unsupported_required_extension");
        await Assert.That(calls).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    public async Task CandidateValidatorCannotReplaceRequiredSourceSnapshotProvenance()
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: true, capture: "source-snapshot");
        var before = await PersistenceImageAsync(persistence);
        var extension = new DelegateValidator(ExtensionUri);
        var calls = 0;
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [extension],
            candidateValidator: (_, _) =>
            {
                calls++;
                return ValueTask.CompletedTask;
            });

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing provenance validator.");

        await Assert.That(failure.Code).IsEqualTo("atomic_capture_provenance_unsupported");
        await Assert.That(extension.Invocations).IsZero();
        await Assert.That(calls).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    [Arguments("reads", -1)]
    [Arguments("reads", 0)]
    [Arguments("bytes", -1)]
    [Arguments("bytes", 0)]
    public async Task CandidateValidatorSharesExtensionReadLimits(string limit, int difference)
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: true, includeDocument: true);
        var before = await PersistenceImageAsync(persistence);
        var extension = new DelegateValidator(ExtensionUri, async (snapshot, _, token) =>
        {
            await snapshot.ReadDocumentAsync(ViewVersion, token);
        });
        var caught = false;
        var calls = 0;
        var expectedBytes = candidate.Manifest.GetExactBytes().Length + candidate.RegistryBytes.Length +
            candidate.ExtensionBytes!.Length + 3 * candidate.DocumentBytes!.Length;
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [extension],
            maxValidationReads: limit == "reads" ? 6 + difference : 4096,
            maxValidationBytes: limit == "bytes" ? expectedBytes + difference : 64 * 1024 * 1024,
            candidateValidator: async (snapshot, token) =>
            {
                calls++;
                await snapshot.ReadDocumentAsync(ViewVersion, token);
                try
                {
                    await snapshot.ReadDocumentAsync(ViewVersion, token);
                }
                catch (PublicationException exception) when (exception.Code == "candidate_validation_limit")
                {
                    caught = true;
                }
            });

        if (difference < 0)
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected validation limit.");
            await Assert.That(failure.Code).IsEqualTo("candidate_validation_limit");
            await Assert.That(failure.Path).IsEmpty();
            await Assert.That(caught).IsTrue();
            await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
        }
        else
        {
            var selected = await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);
            await Assert.That(caught).IsFalse();
            await Assert.That((await store.OpenChannelAsync(Channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        }
        await Assert.That(extension.Invocations).IsEqualTo(1);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task CandidateValidatorDoesNotRunAfterAnExtensionSuppressesABudgetFailure()
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: true, includeDocument: true);
        var before = await PersistenceImageAsync(persistence);
        var caught = false;
        var extension = new DelegateValidator(ExtensionUri, async (snapshot, _, token) =>
        {
            try
            {
                await snapshot.ReadDocumentAsync(ViewVersion, token);
            }
            catch (PublicationException exception) when (exception.Code == "candidate_validation_limit")
            {
                caught = true;
            }
        });
        var calls = 0;
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [extension],
            maxValidationReads: 3, candidateValidator: (_, _) =>
            {
                calls++;
                return ValueTask.CompletedTask;
            });

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected validation limit.");

        await Assert.That(failure.Code).IsEqualTo("candidate_validation_limit");
        await Assert.That(caught).IsTrue();
        await Assert.That(calls).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    public async Task ConcurrentCandidateReadsShareOneLatchedLimit()
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: true, includeDocument: true);
        var before = await PersistenceImageAsync(persistence);
        var successful = 0;
        var failed = 0;
        var store = new PublicationChannelStore(persistence, Storage,
            extensionValidators: [new DelegateValidator(ExtensionUri)], maxValidationReads: 10,
            candidateValidator: async (snapshot, token) =>
            {
                var reads = Enumerable.Range(0, 8).Select(async _ =>
                {
                    await Task.Yield();
                    try
                    {
                        await snapshot.ReadDocumentAsync(ViewVersion, token);
                        Interlocked.Increment(ref successful);
                    }
                    catch (PublicationException exception) when (exception.Code == "candidate_validation_limit")
                    {
                        Interlocked.Increment(ref failed);
                    }
                });
                await Task.WhenAll(reads);
            });

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected validation limit.");

        await Assert.That(failure.Code).IsEqualTo("candidate_validation_limit");
        await Assert.That(successful).IsEqualTo(7);
        await Assert.That(failed).IsEqualTo(1);
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    public async Task CandidateValidatorCannotFetchMissingLinkedObjects()
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: true, completeness: "linked", includeDocument: true);
        var content = candidate.Objects.Where(item =>
            !PublicationReferenceComparer.DescriptorsEqual(item.Descriptor, candidate.Manifest.Documents[0].Content))
            .ToArray();
        var before = await PersistenceImageAsync(persistence);
        var calls = 0;
        var store = new PublicationChannelStore(persistence, Storage,
            extensionValidators: [new DelegateValidator(ExtensionUri)], candidateValidator: async (snapshot, token) =>
            {
                calls++;
                await snapshot.ReadDocumentAsync(ViewVersion, token);
            });

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), content, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing candidate bytes.");

        await Assert.That(failure.Code).IsEqualTo("object_not_found");
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    public async Task CandidateValidatorRunsOnceAcrossUnrelatedGenerationRetry()
    {
        var persistence = new InMemoryRegistryPersistence();
        var contender = new OneConflictPersistence(persistence);
        var candidate = CreateCandidate(required: false);
        var calls = 0;
        var store = new PublicationChannelStore(contender, Storage, candidateValidator: (_, _) =>
        {
            calls++;
            return ValueTask.CompletedTask;
        });

        var selected = await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);

        await Assert.That(contender.PrepareCount).IsEqualTo(2);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That((await store.OpenChannelAsync(Channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    public async Task CandidateValidatorCannotCommitAfterACompetingChannelUpdate()
    {
        var persistence = new InMemoryRegistryPersistence();
        var competing = new PublicationChannelStore(persistence, Storage);
        var candidate = CreateCandidate(required: false);
        await competing.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);
        var replacement = PublicationManifest.Create(candidate.Manifest.Scope, "live-observation",
            "offline-complete", candidate.Manifest.Registry, []);
        PublicationOpenRecord? competingHead = null;
        var calls = 0;
        var store = new PublicationChannelStore(persistence, Storage, candidateValidator: async (_, token) =>
        {
            calls++;
            competingHead = await competing.PublishAsync(Channel, replacement.GetExactBytes(), candidate.Objects, 1, token);
        });

        var conflict = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 1))
            .Throws<PublicationChannelConflictException>()
            ?? throw new InvalidOperationException("Expected a changed channel epoch.");

        await Assert.That(conflict.ActualEpoch).IsEqualTo(new System.Numerics.BigInteger(2));
        await Assert.That(calls).IsEqualTo(1);
        var opened = await store.OpenChannelAsync(Channel);
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(competingHead!.Snapshot.Digest);
        await Assert.That(opened.Channel!.Epoch).IsEqualTo(competingHead.Channel!.Epoch);
    }

    [Test]
    public async Task CandidateValidatorRunsAfterPreflightSnapshotIsReleased()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-candidate-graph-" +
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var fileStore = LocalFileStore.Initialize(directory);
            using var persistence = new LocalRegistryPersistence(fileStore, maxSnapshots: 1);
            var candidate = CreateCandidate(required: false);
            var bootstrap = new PublicationChannelStore(persistence, Storage);
            await bootstrap.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);
            var calls = 0;
            PublicationChannelStore? store = null;
            store = new PublicationChannelStore(persistence, Storage, candidateValidator: async (_, token) =>
            {
                calls++;
                await store!.OpenChannelAsync(Channel, token);
            });

            var selected = await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 1);

            await Assert.That(calls).IsEqualTo(1);
            await Assert.That((await store.OpenChannelAsync(Channel)).Channel!.Epoch).IsEqualTo(selected.Channel!.Epoch);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task FailedOrCanceledValidationDoesNotChangeRetainedState(bool existing, bool cancel)
    {
        var persistence = new InMemoryRegistryPersistence();
        using var cancellation = new CancellationTokenSource();
        var rejection = new InvalidOperationException("The extension rejected this candidate.");
        var validator = new DelegateValidator(ExtensionUri, (_, _, _) =>
        {
            if (cancel)
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            }
            throw rejection;
        });
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [validator]);
        var plain = CreateCandidate(required: false);
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await store.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
        }
        var before = await PersistenceImageAsync(persistence);
        var candidate = CreateCandidate(required: true, includeDocument: true);

        if (cancel)
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects,
                        existing ? 1 : 0, cancellation.Token))
                .Throws<OperationCanceledException>();
            await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects,
                        existing ? 1 : 0))
                .Throws<InvalidOperationException>();
            await Assert.That(ReferenceEquals(failure, rejection)).IsTrue();
        }

        await Assert.That(validator.Invocations).IsEqualTo(1);
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var opened = await store.OpenChannelAsync(Channel);
            await Assert.That(opened.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(opened.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancellationStopsWaitingForAnUnresponsivePublicationValidator(bool requiredExtension)
    {
        var persistence = new InMemoryRegistryPersistence();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask WaitForValidation()
        {
            entered.SetResult();
            return new ValueTask(pending.Task);
        }

        var store = requiredExtension
            ? new PublicationChannelStore(persistence, Storage,
                extensionValidators: [new DelegateValidator(ExtensionUri, (_, _, _) => WaitForValidation())])
            : new PublicationChannelStore(persistence, Storage, candidateValidator: (_, _) => WaitForValidation());
        var bootstrap = new PublicationChannelStore(persistence, Storage);
        var plain = CreateCandidate(required: false);
        var previous = await bootstrap.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
        var before = await PersistenceImageAsync(persistence);
        var candidate = CreateCandidate(required: requiredExtension, includeDocument: true);
        using var cancellation = new CancellationTokenSource();
        var attempt = store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects,
            previous.Channel!.Epoch, cancellation.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            var failure = await Assert.That(async () => await attempt.WaitAsync(TimeSpan.FromSeconds(2)))
                .Throws<OperationCanceledException>();
            await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
            await Assert.That(pending.Task.IsCompleted).IsFalse();
        }
        finally
        {
            pending.TrySetResult();
            if (!attempt.IsCompleted)
            {
                using var delayCancellation = new CancellationTokenSource();
                await Task.WhenAny(attempt, Task.Delay(2000, delayCancellation.Token));
                delayCancellation.Cancel();
            }
        }
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
        var current = await store.OpenChannelAsync(Channel);
        await Assert.That(current.Channel!.Epoch).IsEqualTo(previous.Channel.Epoch);
        await Assert.That(current.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
    }

    [Test]
    public async Task LinkedCandidateWithoutRequiredExtensionBytesIsNotPublished()
    {
        var persistence = new InMemoryRegistryPersistence();
        var validator = new DelegateValidator(ExtensionUri);
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [validator]);
        var candidate = CreateCandidate(required: true, completeness: "linked", includeExtension: false);
        var before = await PersistenceImageAsync(persistence);

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing candidate bytes.");

        await Assert.That(failure.Code).IsEqualTo("object_not_found");
        await Assert.That(validator.Invocations).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
        await Assert.That(async () => await store.OpenChannelAsync(Channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    public async Task EveryRequiredValidatorMustBeRegisteredBeforeAnyValidatorRuns()
    {
        const string unsupportedUri = "urn:example:unsupported";
        var persistence = new InMemoryRegistryPersistence();
        var validator = new DelegateValidator(ExtensionUri);
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [validator]);
        var candidate = CreateCandidate(required: true);
        var extensions = new Dictionary<string, PublicationByteDescriptor>(candidate.Manifest.Extensions)
        {
            [unsupportedUri] = candidate.Manifest.Registry
        };
        var manifest = PublicationManifest.Create(candidate.Manifest.Scope, "assembled", "offline-complete",
            candidate.Manifest.Registry, candidate.Manifest.Documents, extensions: extensions,
            requiredExtensions: [ExtensionUri, unsupportedUri]);
        var before = await PersistenceImageAsync(persistence);

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, manifest.GetExactBytes(), candidate.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unsupported extension.");

        await Assert.That(failure.Code).IsEqualTo("unsupported_required_extension");
        await Assert.That(validator.Invocations).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    public async Task ValidatorRegistrationsAreCheckedAndCaptured()
    {
        var persistence = new InMemoryRegistryPersistence();
        var validator = new DelegateValidator(ExtensionUri);
        var registrations = new List<IPublicationExtensionValidator> { validator };
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: registrations);
        registrations.Clear();
        validator.ExtensionUri = "urn:example:changed";
        var candidate = CreateCandidate(required: true);

        await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);

        await Assert.That(validator.Invocations).IsEqualTo(1);
        await Assert.That(() => new PublicationChannelStore(persistence, Storage,
            extensionValidators: [validator, validator])).Throws<ArgumentException>();
        await Assert.That(() => new PublicationChannelStore(persistence, Storage,
            extensionValidators: [null!])).Throws<ArgumentNullException>();
        await Assert.That(() => new PublicationChannelStore(persistence, Storage,
            maxValidationReads: 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new PublicationChannelStore(persistence, Storage,
            maxValidationBytes: 0)).Throws<ArgumentOutOfRangeException>();
        var invalid = await Assert.That(() => new PublicationChannelStore(persistence, Storage,
            extensionValidators: [new DelegateValidator("relative")])).Throws<PublicationException>();
        await Assert.That(invalid!.Code).IsEqualTo("invalid_uri");
    }

    [Test]
    public async Task SourceSnapshotRequiresARequiredAtomicCaptureValidator()
    {
        var persistence = new InMemoryRegistryPersistence();
        var ordinary = new DelegateValidator(ExtensionUri);
        var optionalAtomic = new AtomicValidator(OptionalExtensionUri);
        var unsupported = new PublicationChannelStore(persistence, Storage,
            extensionValidators: [ordinary, optionalAtomic]);
        var candidate = CreateCandidate(required: true, capture: "source-snapshot", includeOptional: true);
        var before = await PersistenceImageAsync(persistence);

        var failure = await Assert.That(async () =>
                await unsupported.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing provenance validation.");

        await Assert.That(failure.Code).IsEqualTo("atomic_capture_provenance_unsupported");
        await Assert.That(ordinary.Invocations).IsZero();
        await Assert.That(optionalAtomic.Invocations).IsZero();
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);

        var trusted = new AtomicValidator(ExtensionUri);
        var supported = new PublicationChannelStore(persistence, Storage, extensionValidators: [trusted]);
        var selected = await supported.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);

        await Assert.That(trusted.Invocations).IsEqualTo(1);
        await Assert.That(selected.Snapshot.Digest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(candidate.Manifest.GetExactBytes())).ToLowerInvariant());
    }

    [Test]
    [Arguments("reads", -1)]
    [Arguments("reads", 0)]
    [Arguments("bytes", -1)]
    [Arguments("bytes", 0)]
    public async Task ValidationReadAndByteLimitsCoverAllCandidateBindings(string limit, int difference)
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: true, includeDocument: true);
        var validator = new DelegateValidator(ExtensionUri, async (snapshot, _, token) =>
        {
            await snapshot.ReadDocumentAsync(ViewVersion, token);
            await snapshot.ReadDocumentAsync(ViewVersion, token);
        });
        var expectedBytes = candidate.Manifest.GetExactBytes().Length + candidate.RegistryBytes.Length +
            candidate.ExtensionBytes!.Length + 2 * candidate.DocumentBytes!.Length;
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [validator],
            maxValidationReads: limit == "reads" ? 5 + difference : 4096,
            maxValidationBytes: limit == "bytes" ? expectedBytes + difference : 64 * 1024 * 1024);
        var before = await PersistenceImageAsync(persistence);

        if (difference < 0)
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected validation limit.");
            await Assert.That(failure.Code).IsEqualTo("candidate_validation_limit");
            await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
        }
        else
        {
            var selected = await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);
            await Assert.That((await store.OpenChannelAsync(Channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        }
        await Assert.That(validator.Invocations).IsEqualTo(1);
    }

    [Test]
    public async Task AValidatorCannotSuppressAnExceededCandidateReadLimit()
    {
        var persistence = new InMemoryRegistryPersistence();
        var candidate = CreateCandidate(required: true, includeDocument: true);
        var caught = false;
        var validator = new DelegateValidator(ExtensionUri, async (snapshot, _, token) =>
        {
            try
            {
                await snapshot.ReadDocumentAsync(ViewVersion, token);
            }
            catch (PublicationException exception) when (exception.Code == "candidate_validation_limit")
            {
                caught = true;
            }
        });
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [validator],
            maxValidationReads: 3);
        var before = await PersistenceImageAsync(persistence);

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected validation limit.");

        await Assert.That(caught).IsTrue();
        await Assert.That(failure.Code).IsEqualTo("candidate_validation_limit");
        await Assert.That(await PersistenceImageAsync(persistence)).IsEqualTo(before);
    }

    [Test]
    public async Task AChannelChangeDuringValidationPreventsTheCandidateCommit()
    {
        var persistence = new InMemoryRegistryPersistence();
        var competing = new PublicationChannelStore(persistence, Storage);
        var plain = CreateCandidate(required: false);
        await competing.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
        var replacement = PublicationManifest.Create(plain.Manifest.Scope, "live-observation", "offline-complete",
            plain.Manifest.Registry, []);
        PublicationOpenRecord? competingHead = null;
        var validator = new DelegateValidator(ExtensionUri, async (_, _, token) =>
        {
            competingHead = await competing.PublishAsync(Channel, replacement.GetExactBytes(), plain.Objects, 1, token);
        });
        var store = new PublicationChannelStore(persistence, Storage, extensionValidators: [validator]);
        var candidate = CreateCandidate(required: true);

        var failure = await Assert.That(async () =>
                await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 1))
            .Throws<PublicationChannelConflictException>()
            ?? throw new InvalidOperationException("Expected a changed channel epoch.");

        await Assert.That(failure.ActualEpoch).IsEqualTo(new System.Numerics.BigInteger(2));
        await Assert.That(validator.Invocations).IsEqualTo(1);
        var opened = await store.OpenChannelAsync(Channel);
        await Assert.That(opened.Snapshot.Digest).IsEqualTo(competingHead!.Snapshot.Digest);
        using var snapshot = await persistence.ReadSnapshotAsync();
        var extensionKey = "publication/v1/objects/" +
            PublicationReferenceComparer.GetReferenceIdentityKey(candidate.Manifest.Extensions[ExtensionUri].Reference);
        await Assert.That(snapshot.Find(extensionKey)).IsNull();
    }

    [Test]
    public async Task PreflightSnapshotIsReleasedBeforeTheValidatorRuns()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-candidate-validation-" +
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var fileStore = LocalFileStore.Initialize(directory);
            using var persistence = new LocalRegistryPersistence(fileStore, maxSnapshots: 1);
            PublicationChannelStore? store = null;
            var validator = new DelegateValidator(ExtensionUri, async (_, _, token) =>
            {
                await store!.OpenChannelAsync(Channel, token);
            });
            store = new PublicationChannelStore(persistence, Storage, extensionValidators: [validator]);
            var plain = CreateCandidate(required: false);
            await store.PublishAsync(Channel, plain.Manifest.GetExactBytes(), plain.Objects, 0);
            var candidate = CreateCandidate(required: true);

            var selected = await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 1);

            await Assert.That(validator.Invocations).IsEqualTo(1);
            await Assert.That((await store.OpenChannelAsync(Channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task UnrelatedGenerationConflictDoesNotRepeatCandidateValidation()
    {
        var persistence = new InMemoryRegistryPersistence();
        var contender = new OneConflictPersistence(persistence);
        var validator = new DelegateValidator(ExtensionUri);
        var store = new PublicationChannelStore(contender, Storage, extensionValidators: [validator]);
        var candidate = CreateCandidate(required: true);

        var selected = await store.PublishAsync(Channel, candidate.Manifest.GetExactBytes(), candidate.Objects, 0);

        await Assert.That(contender.PrepareCount).IsEqualTo(2);
        await Assert.That(validator.Invocations).IsEqualTo(1);
        await Assert.That((await store.OpenChannelAsync(Channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find("unrelated") is not null).IsTrue();
    }

    private static Candidate CreateCandidate(bool required, string completeness = "offline-complete",
        bool includeExtension = true, bool includeDocument = false, bool includeOptional = false,
        string capture = "assembled")
    {
        var registryBytes = Encoding.UTF8.GetBytes("""{"registry":"captured"}""");
        var registry = Descriptor("/publications/team/objects/registry/versions/content", registryBytes);
        if (!required)
        {
            return new(PublicationManifest.Create("urn:example:scope", "assembled", "offline-complete",
                registry, []), [new(registry, registryBytes)], registryBytes, null, null);
        }

        var extensionBytes = Encoding.UTF8.GetBytes("""{"policy":"checked"}""");
        var extension = Descriptor("/publications/team/objects/extension/versions/content", extensionBytes);
        var objects = new List<PublicationStoredObject> { new(registry, registryBytes) };
        if (includeExtension) { objects.Add(new(extension, extensionBytes)); }
        var extensions = new Dictionary<string, PublicationByteDescriptor> { [ExtensionUri] = extension };
        if (includeOptional) { extensions.Add(OptionalExtensionUri, registry); }
        var documents = new List<PublicationDocument>();
        byte[]? documentBytes = null;
        if (includeDocument)
        {
            documentBytes = Encoding.UTF8.GetBytes("candidate document bytes");
            var foreign = new PublicationRegistryAccess("http", "https://foreign.example.test",
                new Dictionary<string, string>(StringComparer.Ordinal));
            var document = Descriptor(extension.Reference.Version, documentBytes, foreign);
            objects.Add(new(document, documentBytes));
            documents.Add(new(ViewVersion, "urn:example:origin", ViewVersion, "https://origin.example.test/",
                document));
        }
        var manifest = PublicationManifest.Create("urn:example:scope", capture, completeness,
            registry, documents, extensions: extensions,
            requiredExtensions: [ExtensionUri]);
        return new(manifest, objects, registryBytes, extensionBytes, documentBytes);
    }

    private static PublicationByteDescriptor Descriptor(string version, byte[] bytes,
        PublicationRegistryAccess? access = null) =>
        new(new(access ?? Storage, version),
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);

    private static async Task<string> PersistenceImageAsync(InMemoryRegistryPersistence persistence)
    {
        using var snapshot = await persistence.ReadSnapshotAsync();
        var records = new List<string>();
        foreach (var record in snapshot.EnumerateRecords().OrderBy(record => record.Key, StringComparer.Ordinal))
        {
            var bytes = "";
            if (record.HasDocument)
            {
                using var document = snapshot.OpenDocument(record.Key);
                using var copy = new MemoryStream();
                await document.CopyToAsync(copy);
                bytes = Convert.ToHexString(copy.ToArray());
            }
            records.Add(record.Key + "\n" + record.Metadata.RootElement.GetRawText() + "\n" + bytes);
        }
        return snapshot.Generation + "\n" + string.Join("\n", records);
    }

    private class DelegateValidator(string uri,
        Func<PublicationOpenedSnapshot, ReadOnlyMemory<byte>, CancellationToken, ValueTask>? validate = null)
        : IPublicationExtensionValidator
    {
        public string ExtensionUri { get; set; } = uri;
        public int Invocations { get; private set; }

        public ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot, ReadOnlyMemory<byte> exactExtensionBytes,
            CancellationToken cancellationToken = default)
        {
            Invocations++;
            return validate?.Invoke(snapshot, exactExtensionBytes, cancellationToken) ?? ValueTask.CompletedTask;
        }
    }

    private sealed class AtomicValidator(string uri) : DelegateValidator(uri), IPublicationAtomicSourceCaptureValidator
    {
    }

    private sealed class OneConflictPersistence(InMemoryRegistryPersistence inner) : IRegistryPersistence
    {
        public int PrepareCount { get; private set; }
        public bool IsReadOnly => false;

        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            if (++PrepareCount == 1)
            {
                using var other = await inner.PrepareAsync(expectedGeneration,
                    [RegistryMutation.PutWithoutDocument("unrelated", RegistryJson.Parse("{}"))], cancellationToken);
                await other.CommitAsync(cancellationToken);
            }
            return await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
        }
    }

    private sealed record Candidate(PublicationManifest Manifest, IReadOnlyList<PublicationStoredObject> Objects,
        byte[] RegistryBytes, byte[]? ExtensionBytes, byte[]? DocumentBytes);
}
