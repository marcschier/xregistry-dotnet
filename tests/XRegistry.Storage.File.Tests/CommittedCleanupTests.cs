// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using TUnit.Core.Enums;
using XRegistry.Server;

namespace XRegistry.Storage.File.Tests;

public class CommittedCleanupTests
{
    [Test]
    [RunOn(OS.Linux)]
    public async Task LinuxCleanupFailurePreservesConfirmedCommitAndSubsequentConflict()
    {
        using var directory = new TestDirectory();
        using (var store = LocalFileStore.Initialize(directory.Path,
            new() { MaxPreparedCandidates = 2 }))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            using var firstBody = new MemoryStream([1, 2, 3]);
            using (var first = await store.PrepareAsync(0, [StorageMutation.Put("/first", "{}"u8.ToArray(), firstBody)]))
            {
                await Assert.That(store.Commit(first)).IsEqualTo(1L);
            }

            using var stale = await persistence.PrepareAsync(1,
                [RegistryMutation.PutWithoutDocument("/stale", RegistryJson.Parse("{}"))]);
            using var secondBody = new MemoryStream([1, 2, 3]);
            using var second = await store.PrepareAsync(1, [StorageMutation.Put("/second", "{}"u8.ToArray(), secondBody)]);
            var stagingPath = Directory.GetFiles(Path.Combine(directory.Path, "staging")).Single();
            System.IO.File.Move(stagingPath, stagingPath + ".saved");
            try
            {
                System.IO.File.CreateSymbolicLink(stagingPath, stagingPath + ".saved");
                var committed = await Assert.That(() => store.Commit(second)).Throws<StorageException>()
                    ?? throw new InvalidOperationException("Expected a committed cleanup failure.");
                await Assert.That(committed.Failure).IsEqualTo(StorageFailure.CommitCleanupFailed);
                await Assert.That((committed.Data["Storage.CandidateCleanupFailure"] as StorageException)?.Failure)
                    .IsEqualTo(StorageFailure.InvalidStore);

                var conflict = await Assert.That(async () => await stale.CommitAsync()).Throws<RegistryConcurrencyException>()
                    ?? throw new InvalidOperationException("Expected a generation conflict.");
                var storageConflict = conflict.InnerException as StorageException;
                await Assert.That(storageConflict?.Failure).IsEqualTo(StorageFailure.GenerationMismatch);
                await Assert.That((storageConflict?.Data["Storage.OperationDisposeFailure"] as StorageException)?.Failure)
                    .IsEqualTo(StorageFailure.InvalidStore);
                await Assert.That(ReferenceEquals(
                    conflict.Data[RegistryConcurrencyException.PersistenceCleanupFailureDataKey], storageConflict)).IsTrue();
            }
            finally
            {
                System.IO.File.Delete(stagingPath);
                System.IO.File.Move(stagingPath + ".saved", stagingPath);
            }

            using var snapshot = store.ReadMetadataSnapshot();
            await Assert.That(snapshot.Generation).IsEqualTo(2L);
            await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
        }

        using var reopened = LocalFileStore.Open(directory.Path);
        using var persisted = reopened.ReadMetadataSnapshot();
        await Assert.That(persisted.Generation).IsEqualTo(2L);
        await Assert.That(persisted.Records.Select(static record => record.Key).Order(StringComparer.Ordinal)
            .SequenceEqual(["/first", "/second"])).IsTrue();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task StoreReportsConfirmedCommitWhenStagedFileCleanupFails()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path,
            new() { MaxPreparedCandidates = 1, MaxPreparedMetadataBytes = 2 });
        using var firstBody = new MemoryStream([1, 2, 3]);
        using (var first = await store.PrepareAsync(0, [StorageMutation.Put("/first", "{}"u8.ToArray(), firstBody)]))
        {
            store.Commit(first);
        }

        using var secondBody = new MemoryStream([1, 2, 3]);
        using var second = await store.PrepareAsync(1, [StorageMutation.Put("/second", "{}"u8.ToArray(), secondBody)]);
        var stagingPath = Directory.GetFiles(Path.Combine(directory.Path, "staging")).Single();
        using (var held = System.IO.File.Open(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.That(() => store.Commit(second)).Throws<StorageException>()
                ?? throw new InvalidOperationException("Expected a storage cleanup failure.");
            await Assert.That(failure.Failure).IsEqualTo(StorageFailure.CommitCleanupFailed);
            await Assert.That(failure.InnerException is IOException).IsTrue();
            await Assert.That(failure.Data["Storage.CandidateCleanupFailure"] is IOException).IsTrue();
            await Assert.That(failure.Data["Storage.OperationDisposeFailure"] is IOException).IsTrue();
        }

        using var snapshot = store.ReadMetadataSnapshot();
        await Assert.That(snapshot.Generation).IsEqualTo(2L);
        await Assert.That(snapshot.Records.Any(static record => record.Key == "/second")).IsTrue();
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
        using var third = await store.PrepareAsync(2, [StorageMutation.Put("/third", "{}"u8.ToArray())]);
        await Assert.That(store.Commit(third)).IsEqualTo(3L);
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task StoreKeepsAnUncommittedFailureWhenStagedFileCleanupAlsoFails()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var body = new MemoryStream([4, 5, 6]);
        using var candidate = await store.PrepareAsync(0, [StorageMutation.Put("/item", "{}"u8.ToArray(), body)]);
        var stagingPath = Directory.GetFiles(Path.Combine(directory.Path, "staging")).Single();

        using (var held = System.IO.File.Open(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.That(() => store.Commit(candidate)).Throws<IOException>()
                ?? throw new InvalidOperationException("Expected a staged-file placement failure.");
            await Assert.That(failure.Message).IsEqualTo("Immutable same-filesystem file placement failed.");
            await Assert.That(failure.Data["Storage.CandidateCleanupFailure"] is IOException).IsTrue();
            await Assert.That(failure.Data["Storage.OperationDisposeFailure"] is IOException).IsTrue();
        }

        using var snapshot = store.ReadMetadataSnapshot();
        await Assert.That(snapshot.Generation).IsZero();
        await Assert.That(snapshot.Records).IsEmpty();
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task AdapterPreservesAnUncommittedFailureWhenStagedFileCleanupAlsoFails()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store);
        using var body = new MemoryStream([4, 5, 6]);
        using var candidate = await persistence.PrepareAsync(0,
            [RegistryMutation.PutDocument("/item", RegistryJson.Parse("{}"), body)]);
        var stagingPath = Directory.GetFiles(Path.Combine(directory.Path, "staging")).Single();

        using (var held = System.IO.File.Open(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.That(async () => await candidate.CommitAsync()).Throws<IOException>()
                ?? throw new InvalidOperationException("Expected a staged-file placement failure.");
            await Assert.That(failure.Message).IsEqualTo("Immutable same-filesystem file placement failed.");
            await Assert.That(failure.Data["Storage.CandidateCleanupFailure"] is IOException).IsTrue();
            await Assert.That(failure.Data["Storage.OperationDisposeFailure"] is IOException).IsTrue();
        }

        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsZero();
        await Assert.That(snapshot.Find("/item")).IsNull();
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
    }

    [Test]
    [RunOn(OS.Windows)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdapterPreservesConflictAndOperationCleanupFailure(bool duringPreparation)
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store);
        using var firstBody = new MemoryStream([1, 2, 3]);
        using (var first = await store.PrepareAsync(0, [StorageMutation.Put("/first", "{}"u8.ToArray(), firstBody)]))
        {
            store.Commit(first);
        }

        using var stale = await persistence.PrepareAsync(1,
            [RegistryMutation.PutWithoutDocument("/stale", RegistryJson.Parse("{}"))]);
        using var rawStale = await store.PrepareAsync(1,
            [StorageMutation.Put("/raw-stale", "{}"u8.ToArray())]);
        using var secondBody = new MemoryStream([1, 2, 3]);
        using var second = await store.PrepareAsync(1,
            [StorageMutation.Put("/second", "{}"u8.ToArray(), secondBody)]);
        var stagingPath = Directory.GetFiles(Path.Combine(directory.Path, "staging")).Single();
        using (var held = System.IO.File.Open(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var committed = await Assert.That(() => store.Commit(second)).Throws<StorageException>()
                ?? throw new InvalidOperationException("Expected a committed cleanup failure.");
            await Assert.That(committed.Failure).IsEqualTo(StorageFailure.CommitCleanupFailed);

            var rawConflict = await Assert.That(() => store.Commit(rawStale)).Throws<StorageException>()
                ?? throw new InvalidOperationException("Expected a storage generation conflict.");
            await Assert.That(rawConflict.Failure).IsEqualTo(StorageFailure.GenerationMismatch);
            await Assert.That(rawConflict.Data["Storage.OperationDisposeFailure"] is IOException).IsTrue();

            var conflict = await Assert.That(async () =>
            {
                if (duringPreparation)
                {
                    using var unused = await persistence.PrepareAsync(1,
                        [RegistryMutation.PutWithoutDocument("/other", RegistryJson.Parse("{}"))]);
                }
                else
                {
                    await stale.CommitAsync();
                }
            }).Throws<RegistryConcurrencyException>()
                ?? throw new InvalidOperationException("Expected a generation conflict.");

            await Assert.That(conflict.InnerException is StorageException).IsTrue();
            var storageFailure = (StorageException)conflict.InnerException!;
            await Assert.That(storageFailure.Failure).IsEqualTo(StorageFailure.GenerationMismatch);
            await Assert.That(storageFailure.Data["Storage.OperationDisposeFailure"] is IOException).IsTrue();
            await Assert.That(ReferenceEquals(
                conflict.Data[RegistryConcurrencyException.PersistenceCleanupFailureDataKey], storageFailure))
                .IsTrue();
        }

        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(2L);
        await Assert.That(snapshot.Find("/second") is not null).IsTrue();
        await Assert.That(snapshot.Find("/stale")).IsNull();
        await Assert.That(snapshot.Find("/raw-stale")).IsNull();
        await Assert.That(snapshot.Find("/other")).IsNull();
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdapterDoesNotMarkAnOrdinaryConflictAsCleanupFailure(bool duringPreparation)
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store);
        using var stale = await persistence.PrepareAsync(0,
            [RegistryMutation.PutWithoutDocument("/stale", RegistryJson.Parse("{}"))]);
        using (var competing = await persistence.PrepareAsync(0,
            [RegistryMutation.PutWithoutDocument("/competing", RegistryJson.Parse("{}"))]))
        {
            await competing.CommitAsync();
        }

        var conflict = await Assert.That(async () =>
        {
            if (duringPreparation)
            {
                using var unused = await persistence.PrepareAsync(0,
                    [RegistryMutation.PutWithoutDocument("/other", RegistryJson.Parse("{}"))]);
            }
            else
            {
                await stale.CommitAsync();
            }
        }).Throws<RegistryConcurrencyException>()
            ?? throw new InvalidOperationException("Expected a generation conflict.");

        var storageFailure = conflict.InnerException as StorageException
            ?? throw new InvalidOperationException("Expected the storage conflict as the cause.", conflict);
        await Assert.That(storageFailure.Failure).IsEqualTo(StorageFailure.GenerationMismatch);
        await Assert.That(conflict.Data.Contains(RegistryConcurrencyException.PersistenceCleanupFailureDataKey)).IsFalse();
        using (var retry = await persistence.PrepareAsync(1,
            [RegistryMutation.PutWithoutDocument("/retry", RegistryJson.Parse("{}"))]))
        {
            await Assert.That(await retry.CommitAsync()).IsEqualTo(2L);
        }
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find("/competing") is not null).IsTrue();
        await Assert.That(snapshot.Find("/retry") is not null).IsTrue();
        await Assert.That(snapshot.Find("/stale")).IsNull();
        await Assert.That(snapshot.Find("/other")).IsNull();
    }

    [Test]
    public async Task PreparationPreservesDocumentInputFailureAndCleansTheCurrentStage()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        var inputFailure = new IOException("Input read failed.");
        using var body = new ThrowingStream(inputFailure);

        var failure = await Assert.That(async () => await store.PrepareAsync(0,
            [StorageMutation.Put("/item", "{}"u8.ToArray(), body)]))
            .Throws<IOException>() ?? throw new InvalidOperationException("Expected an input failure.");

        await Assert.That(ReferenceEquals(failure, inputFailure)).IsTrue();
        await Assert.That(body.CanRead).IsTrue();
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
        using var snapshot = store.ReadMetadataSnapshot();
        await Assert.That(snapshot.Generation).IsZero();
        await Assert.That(snapshot.Records).IsEmpty();
    }

    [Test]
    [RunOn(OS.Linux)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PreparationPreservesFailureWhenLinuxStagingCleanupRefusesASymlink(bool cancel)
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var firstBody = new MemoryStream([1, 2, 3]);
        using var cancellation = new CancellationTokenSource();
        Exception original = cancel ? new OperationCanceledException(cancellation.Token) : new IOException("Input read failed.");
        using var failingBody = new LockThenThrowStream(Path.Combine(directory.Path, "staging"), original,
            cancel ? cancellation.Cancel : null, replaceWithSymlink: true);

        var failure = await Assert.That(async () => await store.PrepareAsync(0,
        [
            StorageMutation.Put("/first", "{}"u8.ToArray(), firstBody),
            StorageMutation.Put("/second", "{}"u8.ToArray(), failingBody)
        ], cancellation.Token)).Throws<Exception>() ?? throw new InvalidOperationException("Expected preparation to fail.");

        await Assert.That(ReferenceEquals(failure, original)).IsTrue();
        await Assert.That((failure.Data["Storage.StagingCleanupFailure"] as StorageException)?.Failure)
            .IsEqualTo(StorageFailure.InvalidStore);
        failingBody.Release();
        await Assert.That(store.CollectOrphans()).IsEqualTo(1);
        using var snapshot = store.ReadMetadataSnapshot();
        await Assert.That(snapshot.Generation).IsZero();
        await Assert.That(snapshot.Records).IsEmpty();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task PreparationPreservesInputFailureWhenEarlierStagingCleanupFails()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var firstBody = new MemoryStream([1, 2, 3]);
        using var failingBody = new LockThenThrowStream(Path.Combine(directory.Path, "staging"));

        var failure = await Assert.That(async () => await store.PrepareAsync(0,
        [
            StorageMutation.Put("/first", "{}"u8.ToArray(), firstBody),
            StorageMutation.Put("/second", "{}"u8.ToArray(), failingBody)
        ])).Throws<IOException>() ?? throw new InvalidOperationException("Expected an input failure.");

        await Assert.That(ReferenceEquals(failure, failingBody.Failure)).IsTrue();
        await Assert.That(failure.Data["Storage.StagingCleanupFailure"] is IOException).IsTrue();
        failingBody.Release();
        await Assert.That(store.CollectOrphans()).IsEqualTo(1);
        using var snapshot = store.ReadMetadataSnapshot();
        await Assert.That(snapshot.Generation).IsZero();
        await Assert.That(snapshot.Records).IsEmpty();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task PreparationPreservesCancellationWhenEarlierStagingCleanupFails()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var firstBody = new MemoryStream([1, 2, 3]);
        using var cancellation = new CancellationTokenSource();
        var canceled = new OperationCanceledException(cancellation.Token);
        using var failingBody = new LockThenThrowStream(Path.Combine(directory.Path, "staging"), canceled, cancellation.Cancel);

        var failure = await Assert.That(async () => await store.PrepareAsync(0,
        [
            StorageMutation.Put("/first", "{}"u8.ToArray(), firstBody),
            StorageMutation.Put("/second", "{}"u8.ToArray(), failingBody)
        ], cancellation.Token)).Throws<OperationCanceledException>()
            ?? throw new InvalidOperationException("Expected a cancellation.");

        await Assert.That(ReferenceEquals(failure, canceled)).IsTrue();
        await Assert.That(failure.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(failure.Data["Storage.StagingCleanupFailure"] is IOException).IsTrue();
        failingBody.Release();
        await Assert.That(store.CollectOrphans()).IsEqualTo(1);
        using var snapshot = store.ReadMetadataSnapshot();
        await Assert.That(snapshot.Generation).IsZero();
        await Assert.That(snapshot.Records).IsEmpty();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task PreparationPreservesInputFailureWhenOperationCleanupAlsoFails()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var firstBody = new MemoryStream([1, 2, 3]);
        using (var first = await store.PrepareAsync(0, [StorageMutation.Put("/first", "{}"u8.ToArray(), firstBody)]))
        {
            store.Commit(first);
        }

        using var secondBody = new MemoryStream([1, 2, 3]);
        using var second = await store.PrepareAsync(1, [StorageMutation.Put("/second", "{}"u8.ToArray(), secondBody)]);
        var stagingPath = Directory.GetFiles(Path.Combine(directory.Path, "staging")).Single();
        using (var held = System.IO.File.Open(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.That(() => store.Commit(second)).Throws<StorageException>();
            using var failingBody = new LockThenThrowStream(Path.Combine(directory.Path, "staging"));
            var failure = await Assert.That(async () => await store.PrepareAsync(2,
                [StorageMutation.Put("/transient", "{}"u8.ToArray(), failingBody)]))
                .Throws<IOException>() ?? throw new InvalidOperationException("Expected an input failure.");
            await Assert.That(ReferenceEquals(failure, failingBody.Failure)).IsTrue();
            await Assert.That(failure.Data["Storage.OperationDisposeFailure"] is IOException).IsTrue();
        }

        using var snapshot = store.ReadMetadataSnapshot();
        await Assert.That(snapshot.Generation).IsEqualTo(2L);
        await Assert.That(snapshot.Records.Any(static record => record.Key == "/transient")).IsFalse();
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task PreparationDisposesItsCandidateIfOperationCleanupPreventsHandoff()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path,
            new() { MaxPreparedCandidates = 2, MaxPreparedMetadataBytes = 4 });
        using var firstBody = new MemoryStream([1, 2, 3]);
        using (var first = await store.PrepareAsync(0, [StorageMutation.Put("/first", "{}"u8.ToArray(), firstBody)]))
        {
            store.Commit(first);
        }

        using var secondBody = new MemoryStream([1, 2, 3]);
        using var second = await store.PrepareAsync(1, [StorageMutation.Put("/second", "{}"u8.ToArray(), secondBody)]);
        var stagingPath = Directory.GetFiles(Path.Combine(directory.Path, "staging")).Single();
        using (var held = System.IO.File.Open(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var committed = await Assert.That(() => store.Commit(second)).Throws<StorageException>()
                ?? throw new InvalidOperationException("Expected a storage cleanup failure.");
            await Assert.That(committed.Failure).IsEqualTo(StorageFailure.CommitCleanupFailed);
            await Assert.That(async () => await store.PrepareAsync(2, [StorageMutation.Put("/transient", "{}"u8.ToArray())]))
                .Throws<IOException>();
        }

        await Assert.That(store.ReadGeneration()).IsEqualTo(2L);
        using var one = await store.PrepareAsync(2, [StorageMutation.Put("/one", "{}"u8.ToArray())]);
        using var two = await store.PrepareAsync(2, [StorageMutation.Put("/two", "{}"u8.ToArray())]);
        await Assert.That(one.ChangeCount).IsEqualTo(1);
        await Assert.That(two.ChangeCount).IsEqualTo(1);
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task AdapterReportsConfirmedCommitWhenStoreCleanupFails()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store);
        using var firstBody = new MemoryStream([1, 2, 3]);
        using (var first = await persistence.PrepareAsync(0,
            [RegistryMutation.PutDocument("/first", RegistryJson.Parse("{}"), firstBody)]))
        {
            await first.CommitAsync();
        }
        using (var cached = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(cached.Generation).IsEqualTo(1L);
        }

        using var secondBody = new MemoryStream([1, 2, 3]);
        using var second = await persistence.PrepareAsync(1,
            [RegistryMutation.PutDocument("/second", RegistryJson.Parse("{}"), secondBody)]);
        var stagingPath = Directory.GetFiles(Path.Combine(directory.Path, "staging")).Single();
        using (var held = System.IO.File.Open(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.That(async () => await second.CommitAsync()).Throws<RegistryCommittedCleanupException>()
                ?? throw new InvalidOperationException("Expected a committed cleanup failure.");
            await Assert.That(failure.InnerException is StorageException).IsTrue();
            await Assert.That(((StorageException)failure.InnerException!).Failure).IsEqualTo(StorageFailure.CommitCleanupFailed);
        }

        second.Dispose();
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(2L);
        await Assert.That(snapshot.Find("/second") is not null).IsTrue();
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsZero();
    }

    private sealed class ThrowingStream(Exception failure) : MemoryStream([1, 2, 3])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(failure);
    }

    private sealed class LockThenThrowStream(string stagingDirectory, Exception? failure = null, Action? afterLock = null,
        bool replaceWithSymlink = false) : Stream
    {
        private FileStream? _held;
        private string? _replaced;
        public Exception Failure { get; } = failure ?? new IOException("Input read failed.");
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var firstStage = Directory.GetFiles(stagingDirectory).Single(path => new FileInfo(path).Length == 3);
            if (replaceWithSymlink)
            {
                System.IO.File.Move(firstStage, firstStage + ".saved");
                _replaced = firstStage;
                System.IO.File.CreateSymbolicLink(firstStage, firstStage + ".saved");
            }
            else
            {
                _held = System.IO.File.Open(firstStage, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            afterLock?.Invoke();
            return ValueTask.FromException<int>(Failure);
        }

        public void Release()
        {
            _held?.Dispose();
            _held = null;
            if (_replaced is { } path)
            {
                System.IO.File.Delete(path);
                System.IO.File.Move(path + ".saved", path);
                _replaced = null;
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Release(); }
            base.Dispose(disposing);
        }
    }
}
