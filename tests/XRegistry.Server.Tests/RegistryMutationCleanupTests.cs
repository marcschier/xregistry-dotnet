// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Server.Tests;

public class RegistryMutationCleanupTests
{
    private const string Resource = "/teams/g/notes/n";

    [Test]
    [Arguments("candidate")]
    [Arguments("snapshot")]
    [Arguments("both")]
    public async Task CommittedMutationReportsCleanupFailureWithoutReportingConflict(string cleanup)
    {
        var inner = new InMemoryRegistryPersistence();
        var persistence = new FaultingPersistence(inner)
        {
            FailCandidateDispose = cleanup is "candidate" or "both",
            FailSnapshotDispose = cleanup is "snapshot" or "both"
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(() => CreateResourceAsync(engine));

        await Assert.That(failure is RegistryCommittedCleanupException).IsTrue();
        var expected = cleanup == "snapshot"
            ? (Exception)persistence.SnapshotFailure : persistence.CandidateFailure;
        await Assert.That(ReferenceEquals(failure.InnerException, expected)).IsTrue();
        if (cleanup is "candidate" or "both")
        {
            await Assert.That(ReferenceEquals(failure.Data["Registry.CommitDisposeFailure"],
                persistence.CandidateFailure)).IsTrue();
        }
        if (cleanup is "snapshot" or "both")
        {
            await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
                persistence.SnapshotFailure)).IsTrue();
        }
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await AssertResourceExistsAsync(inner, true);
    }

    [Test]
    [Arguments("conflict")]
    [Arguments("unknown")]
    public async Task FailedCommitPreservesPrimaryAndCleanupFailures(string kind)
    {
        var inner = new InMemoryRegistryPersistence();
        Exception commitFailure = kind == "conflict"
            ? new RegistryConcurrencyException()
            : new RegistryCommitOutcomeUnknownException("The commit outcome is unknown.");
        var persistence = new FaultingPersistence(inner)
        {
            CommitFailure = commitFailure,
            FailCandidateDispose = true,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(() => CreateResourceAsync(engine));

        await Assert.That(ReferenceEquals(failure, commitFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.CommitDisposeFailure"],
            persistence.CandidateFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await AssertResourceExistsAsync(inner, false);
    }

    [Test]
    public async Task UnknownOutcomeAfterCommitRemainsUnknown()
    {
        var inner = new InMemoryRegistryPersistence();
        var unknown = new RegistryCommitOutcomeUnknownException("The response was lost after the commit.");
        var persistence = new FaultingPersistence(inner)
        {
            CommitFailure = unknown,
            ThrowAfterCommit = true,
            FailCandidateDispose = true,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(() => CreateResourceAsync(engine));

        await Assert.That(ReferenceEquals(failure, unknown)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.CommitDisposeFailure"],
            persistence.CandidateFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await AssertResourceExistsAsync(inner, true);
    }

    [Test]
    public async Task PersistenceReportedCommittedCleanupFailureRemainsCommitted()
    {
        var inner = new InMemoryRegistryPersistence();
        var cleanupFailure = new IOException("Persistence cleanup failed.");
        var committed = new RegistryCommittedCleanupException(cleanupFailure);
        var persistence = new FaultingPersistence(inner)
        {
            CommitFailure = committed,
            ThrowAfterCommit = true,
            FailCandidateDispose = true,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(() => CreateResourceAsync(engine));

        await Assert.That(ReferenceEquals(failure, committed)).IsTrue();
        await Assert.That(ReferenceEquals(failure.InnerException, cleanupFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.CommitDisposeFailure"],
            persistence.CandidateFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await AssertResourceExistsAsync(inner, true);
    }

    [Test]
    public async Task PreparationFailureRemainsPrimaryWhenSnapshotCleanupFails()
    {
        var inner = new InMemoryRegistryPersistence();
        var preparationFailure = new IOException("Preparation failed.");
        var persistence = new FaultingPersistence(inner)
        {
            PrepareFailure = preparationFailure,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(() => CreateResourceAsync(engine));

        await Assert.That(ReferenceEquals(failure, preparationFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.PrepareCalls).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsZero();
        await AssertResourceExistsAsync(inner, false);
    }

    [Test]
    [Arguments("snapshot")]
    [Arguments("candidate")]
    public async Task MissingPersistenceResourceFailsWithoutPublishing(string missing)
    {
        var inner = new InMemoryRegistryPersistence();
        var persistence = new FaultingPersistence(inner)
        {
            ReturnNullSnapshot = missing == "snapshot",
            ReturnNullCandidate = missing == "candidate",
            FailSnapshotDispose = missing == "candidate"
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(() => CreateResourceAsync(engine));

        await Assert.That(failure is InvalidOperationException).IsTrue();
        await Assert.That(failure.Message).IsEqualTo(missing == "snapshot"
            ? "The registry persistence returned no snapshot."
            : "The registry persistence returned no commit candidate.");
        if (missing == "candidate")
        {
            await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
                persistence.SnapshotFailure)).IsTrue();
        }
        await Assert.That(persistence.CommitCalls).IsZero();
        await AssertResourceExistsAsync(inner, false);
    }

    [Test]
    public async Task CancellationAfterSnapshotAcquisitionPreventsRecordReads()
    {
        var inner = new InMemoryRegistryPersistence();
        using var cancellation = new CancellationTokenSource();
        var persistence = new FaultingPersistence(inner)
        {
            CancelAfterSnapshot = cancellation,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(() => CreateResourceAsync(engine, cancellation.Token));

        await Assert.That(failure is OperationCanceledException).IsTrue();
        await Assert.That(((OperationCanceledException)failure).CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.RecordReads).IsZero();
        await Assert.That(persistence.PrepareCalls).IsZero();
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await AssertResourceExistsAsync(inner, false);
    }

    [Test]
    public async Task CancellationAfterPreparationAbandonsCandidateBeforeCommit()
    {
        var inner = new InMemoryRegistryPersistence();
        using var cancellation = new CancellationTokenSource();
        var persistence = new FaultingPersistence(inner)
        {
            CancelAfterPrepare = cancellation,
            FailCandidateDispose = true,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(() => CreateResourceAsync(engine, cancellation.Token));

        await Assert.That(failure is OperationCanceledException).IsTrue();
        await Assert.That(((OperationCanceledException)failure).CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(ReferenceEquals(failure.Data["Registry.CommitDisposeFailure"],
            persistence.CandidateFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.PrepareCalls).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsZero();
        await Assert.That(persistence.CandidateDisposals).IsEqualTo(1);
        await Assert.That(persistence.SnapshotDisposals).IsEqualTo(1);
        await AssertResourceExistsAsync(inner, false);
    }

    [Test]
    public async Task CancellationAfterConfirmedCommitDoesNotReportRollback()
    {
        var inner = new InMemoryRegistryPersistence();
        using var cancellation = new CancellationTokenSource();
        var persistence = new FaultingPersistence(inner) { CancelAfterCommit = cancellation };
        var engine = EngineTests.Create(persistence: persistence);

        await CreateResourceAsync(engine, cancellation.Token);

        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await AssertResourceExistsAsync(inner, true);
    }

    [Test]
    [Arguments("candidate")]
    [Arguments("snapshot")]
    [Arguments("both")]
    public async Task CommittedEventAcknowledgementReportsCleanupFailure(string cleanup)
    {
        var inner = new InMemoryRegistryPersistence();
        var normal = EngineTests.Create(persistence: inner);
        await CreateResourceAsync(normal);
        var batch = (await normal.ReadEventBatchesAsync(EngineTests.Writer())).Single();
        var persistence = new FaultingPersistence(inner)
        {
            FailCandidateDispose = cleanup is "candidate" or "both",
            FailSnapshotDispose = cleanup is "snapshot" or "both"
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(async () =>
            await engine.AcknowledgeEventBatchAsync(batch.CorrelationId, EngineTests.Writer()));

        await Assert.That(failure is RegistryCommittedCleanupException).IsTrue();
        var expected = cleanup == "snapshot"
            ? (Exception)persistence.SnapshotFailure : persistence.CandidateFailure;
        await Assert.That(ReferenceEquals(failure.InnerException, expected)).IsTrue();
        if (cleanup == "both")
        {
            await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
                persistence.SnapshotFailure)).IsTrue();
        }
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(await normal.ReadEventBatchesAsync(EngineTests.Writer())).IsEmpty();
    }

    [Test]
    public async Task CanceledEventAcknowledgementDoesNotRemoveTheBatch()
    {
        var inner = new InMemoryRegistryPersistence();
        var normal = EngineTests.Create(persistence: inner);
        await CreateResourceAsync(normal);
        var batch = (await normal.ReadEventBatchesAsync(EngineTests.Writer())).Single();
        using var cancellation = new CancellationTokenSource();
        var persistence = new FaultingPersistence(inner)
        {
            CancelAfterPrepare = cancellation,
            FailCandidateDispose = true,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(async () =>
            await engine.AcknowledgeEventBatchAsync(batch.CorrelationId, EngineTests.Writer(), cancellation.Token));

        await Assert.That(failure is OperationCanceledException).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.CommitDisposeFailure"],
            persistence.CandidateFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.CommitCalls).IsZero();
        var remaining = await normal.ReadEventBatchesAsync(EngineTests.Writer());
        await Assert.That(remaining.Count).IsEqualTo(1);
        await Assert.That(remaining[0].CorrelationId).IsEqualTo(batch.CorrelationId);
    }

    [Test]
    public async Task EventAcknowledgementCancellationAfterSnapshotDoesNotPrepare()
    {
        var inner = new InMemoryRegistryPersistence();
        var normal = EngineTests.Create(persistence: inner);
        await CreateResourceAsync(normal);
        var batch = (await normal.ReadEventBatchesAsync(EngineTests.Writer())).Single();
        using var cancellation = new CancellationTokenSource();
        var persistence = new FaultingPersistence(inner)
        {
            CancelAfterSnapshot = cancellation,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(async () =>
            await engine.AcknowledgeEventBatchAsync(batch.CorrelationId, EngineTests.Writer(), cancellation.Token));

        await Assert.That(failure is OperationCanceledException).IsTrue();
        await Assert.That(((OperationCanceledException)failure).CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.PrepareCalls).IsZero();
        await Assert.That((await normal.ReadEventBatchesAsync(EngineTests.Writer())).Single().CorrelationId)
            .IsEqualTo(batch.CorrelationId);
    }

    [Test]
    public async Task EventAcknowledgementCancellationAfterCommitDoesNotReportRollback()
    {
        var inner = new InMemoryRegistryPersistence();
        var normal = EngineTests.Create(persistence: inner);
        await CreateResourceAsync(normal);
        var batch = (await normal.ReadEventBatchesAsync(EngineTests.Writer())).Single();
        using var cancellation = new CancellationTokenSource();
        var persistence = new FaultingPersistence(inner) { CancelAfterCommit = cancellation };
        var engine = EngineTests.Create(persistence: persistence);

        await engine.AcknowledgeEventBatchAsync(batch.CorrelationId, EngineTests.Writer(), cancellation.Token);

        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(await normal.ReadEventBatchesAsync(EngineTests.Writer())).IsEmpty();
    }

    [Test]
    [Arguments("conflict", false)]
    [Arguments("unknown", false)]
    [Arguments("unknown", true)]
    public async Task EventAcknowledgementPreservesFailedOrUnknownCommitAndCleanup(string kind, bool commitFirst)
    {
        var inner = new InMemoryRegistryPersistence();
        var normal = EngineTests.Create(persistence: inner);
        await CreateResourceAsync(normal);
        var batch = (await normal.ReadEventBatchesAsync(EngineTests.Writer())).Single();
        Exception commitFailure = kind == "conflict"
            ? new RegistryConcurrencyException()
            : new RegistryCommitOutcomeUnknownException("Acknowledgement outcome is unknown.");
        var persistence = new FaultingPersistence(inner)
        {
            CommitFailure = commitFailure,
            ThrowAfterCommit = commitFirst,
            FailCandidateDispose = true,
            FailSnapshotDispose = true
        };
        var engine = EngineTests.Create(persistence: persistence);

        var failure = await CaptureFailureAsync(async () =>
            await engine.AcknowledgeEventBatchAsync(batch.CorrelationId, EngineTests.Writer()));

        await Assert.That(ReferenceEquals(failure, commitFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.CommitDisposeFailure"],
            persistence.CandidateFailure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["Registry.SnapshotDisposeFailure"],
            persistence.SnapshotFailure)).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        var remaining = await normal.ReadEventBatchesAsync(EngineTests.Writer());
        await Assert.That(remaining.Count).IsEqualTo(commitFirst ? 0 : 1);
    }

    private static async Task CreateResourceAsync(RegistryEngine engine, CancellationToken cancellationToken = default)
    {
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(Resource))
        {
            Metadata = RegistryJson.Parse("""{"name":"created"}""")
        }, EngineTests.Writer(), cancellationToken);
    }

    private static async Task AssertResourceExistsAsync(InMemoryRegistryPersistence persistence, bool expected)
    {
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find(Resource) is not null).IsEqualTo(expected);
    }

    private static async Task<Exception> CaptureFailureAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception failure) { return failure; }
        throw new InvalidOperationException("Expected the operation to fail.");
    }

    private sealed class FaultingPersistence(IRegistryPersistence inner) : IRegistryPersistence
    {
        public bool IsReadOnly => inner.IsReadOnly;
        public RegistryConcurrencyException CandidateFailure { get; } = new();
        public RegistryConcurrencyException SnapshotFailure { get; } = new();
        public bool FailCandidateDispose { get; init; }
        public bool FailSnapshotDispose { get; init; }
        public bool ReturnNullSnapshot { get; init; }
        public bool ReturnNullCandidate { get; init; }
        public Exception? PrepareFailure { get; init; }
        public Exception? CommitFailure { get; init; }
        public bool ThrowAfterCommit { get; init; }
        public CancellationTokenSource? CancelAfterSnapshot { get; init; }
        public CancellationTokenSource? CancelAfterPrepare { get; init; }
        public CancellationTokenSource? CancelAfterCommit { get; init; }
        public int RecordReads { get; private set; }
        public int PrepareCalls { get; private set; }
        public int CommitCalls { get; private set; }
        public int CandidateDisposals { get; private set; }
        public int SnapshotDisposals { get; private set; }

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            if (ReturnNullSnapshot) { return null!; }
            var snapshot = await inner.ReadSnapshotAsync(CancellationToken.None);
            CancelAfterSnapshot?.Cancel();
            return new Snapshot(snapshot, this);
        }

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            PrepareCalls++;
            if (PrepareFailure is { } failure) { throw failure; }
            if (ReturnNullCandidate) { return null!; }
            var candidate = await inner.PrepareAsync(expectedGeneration, mutations, CancellationToken.None);
            CancelAfterPrepare?.Cancel();
            return new Candidate(candidate, this);
        }

        private sealed class Snapshot(IRegistrySnapshot inner, FaultingPersistence owner) : IRegistrySnapshot
        {
            public long Generation => inner.Generation;
            public RegistryRecord? Find(string key) { owner.RecordReads++; return inner.Find(key); }
            public IEnumerable<RegistryRecord> GetChildren(string key) { owner.RecordReads++; return inner.GetChildren(key); }
            public IEnumerable<RegistryRecord> EnumerateRecords() { owner.RecordReads++; return inner.EnumerateRecords(); }
            public Stream OpenDocument(string key, CancellationToken cancellationToken = default)
            {
                owner.RecordReads++;
                return inner.OpenDocument(key, cancellationToken);
            }
            public void Dispose()
            {
                inner.Dispose();
                owner.SnapshotDisposals++;
                if (owner.FailSnapshotDispose) { throw owner.SnapshotFailure; }
            }
        }

        private sealed class Candidate(IRegistryCommit inner, FaultingPersistence owner) : IRegistryCommit
        {
            public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
            {
                owner.CommitCalls++;
                if (!owner.ThrowAfterCommit && owner.CommitFailure is { } failure) { throw failure; }
                var generation = await inner.CommitAsync(CancellationToken.None);
                owner.CancelAfterCommit?.Cancel();
                if (owner.CommitFailure is { } unknown) { throw unknown; }
                return generation;
            }
            public void Dispose()
            {
                inner.Dispose();
                owner.CandidateDisposals++;
                if (owner.FailCandidateDispose) { throw owner.CandidateFailure; }
            }
        }
    }
}
