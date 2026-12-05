// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using XRegistry.Publication;

namespace XRegistry.Publication.Server;

public sealed partial class PublicationChannelStore
{
    /// <summary>Opens an in-process read binding over this store's retained channel and Version records.</summary>
    /// <remarks>
    /// The caller must authorize each selected channel, Version and referenced Registry. This binding
    /// does not expose a network endpoint, resolve other Registry access contexts, or validate the
    /// captured Core graph. A returned document stream remains owned by the caller after disposal.
    /// </remarks>
    public IPublicationReadBinding OpenReadBinding() => new StoreReadBinding(this, null);

    /// <summary>Opens a retained read binding with a synchronous policy check for each stored Version.</summary>
    /// <remarks>The callback receives the stored reference before bytes are loaded and before each stream read.
    /// Returning false denies access, including for previously opened streams and for a channel's selected manifest.
    /// The caller still authorizes channel and Registry access. The callback must be fast, thread-safe, and remain
    /// usable after binding disposal.</remarks>
    public IPublicationReadBinding OpenReadBinding(Func<PublicationVersionReference, bool> canReadVersion)
    {
        ArgumentNullException.ThrowIfNull(canReadVersion);
        return new StoreReadBinding(this, canReadVersion);
    }

    private async ValueTask<Stream> OpenRetainedVersionAsync(string version,
        Func<PublicationVersionReference, bool>? canReadVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        cancellationToken.ThrowIfCancellationRequested();
        var path = RegistryPath.Parse(version);
        if (path.Kind != RegistryPathKind.Version || path.IsDetails)
        {
            throw new PublicationException("invalid_version", "/version",
                "A retained publication document requires an exact Version XID.");
        }

        var requested = new PublicationVersionReference(_registry, version);
        var key = KeyPrefix + "/objects/" + PublicationReferenceComparer.GetReferenceIdentityKey(requested);
        byte[] bytes;
        PublicationVersionReference storedReference;
        var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The publication persistence returned no snapshot.");
        Exception? snapshotFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = snapshot.Find(key)
                ?? throw new PublicationException("object_not_found", "/version",
                    "The selected Version has no retained publication object in this Registry.");
            if (!TryReadObjectMetadata(record.Metadata, out var descriptor) ||
                !PublicationReferenceComparer.ReferencesEqual(requested, descriptor.Reference))
            {
                throw new PublicationException("stored_object_mismatch", "/version",
                    "The retained object metadata does not match the selected Version.");
            }

            storedReference = descriptor.Reference;
            CheckReadPolicy(canReadVersion, storedReference);
            bytes = await ReadStoredBytesAsync(snapshot, record, descriptor, cancellationToken,
                canReadVersion is null ? null : () => CheckReadPolicy(canReadVersion, storedReference)).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            snapshotFailure = failure;
            throw;
        }
        finally
        {
            DisposeAfterRead(snapshot, snapshotFailure, "Publication.SnapshotDisposeFailure");
        }

        cancellationToken.ThrowIfCancellationRequested();
        CheckReadPolicy(canReadVersion, storedReference);
        var stream = new MemoryStream(bytes, writable: false);
        return canReadVersion is null ? stream : new PolicyCheckedStream(stream, storedReference, canReadVersion);
    }

    private static void CheckReadPolicy(Func<PublicationVersionReference, bool>? canReadVersion, PublicationVersionReference reference)
    {
        if (canReadVersion?.Invoke(reference) == false)
        {
            throw new PublicationException("policy_denied", "/version",
                "The retained publication Version is no longer available to this reader.");
        }
    }

    private sealed class PolicyCheckedStream(MemoryStream inner, PublicationVersionReference reference,
        Func<PublicationVersionReference, bool> canReadVersion) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override int Read(byte[] buffer, int offset, int count)
        {
            CheckReadPolicy(canReadVersion, reference);
            return inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            CheckReadPolicy(canReadVersion, reference);
            return inner.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckReadPolicy(canReadVersion, reference);
            return inner.ReadAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); }
            base.Dispose(disposing);
        }
    }

    private sealed class StoreReadBinding(PublicationChannelStore store,
        Func<PublicationVersionReference, bool>? canReadVersion) : IPublicationReadBinding
    {
        private int _disposed;

        public PublicationRegistryAccess Access => store._registry;

        public async ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var open = await store.OpenChannelCoreAsync(channelResource, canReadVersion, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new(open.Scope, open.Snapshot, open.Channel!.Epoch);
        }

        public ValueTask<Stream> OpenVersionDocumentAsync(string version,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return store.OpenRetainedVersionAsync(version, canReadVersion, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }
}
