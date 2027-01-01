// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Numerics;
using XRegistry.Publication;
using XRegistry.Server;

namespace XRegistry.Publication.Server;

public sealed partial class PublicationChannelStore
{
    private async ValueTask CheckChannelBeforeValidationAsync(RegistryPath channelPath, string channelResource,
        string scope, BigInteger expectedEpoch, CancellationToken cancellationToken)
    {
        var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The publication persistence returned no snapshot.");
        Exception? failure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = CheckChannelForPublish(snapshot, channelPath, channelResource, scope, expectedEpoch);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            DisposeAfterRead(snapshot, failure, "Publication.SnapshotDisposeFailure");
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static bool CheckChannelForPublish(IRegistrySnapshot snapshot, RegistryPath channelPath,
        string channelResource, string scope, BigInteger expectedEpoch)
    {
        var current = FindChannel(snapshot, channelPath, expectedEpoch == BigInteger.Zero, out var groupExists);
        if (current is null)
        {
            if (expectedEpoch != BigInteger.Zero)
            {
                throw new PublicationChannelConflictException(channelResource, expectedEpoch, null);
            }
            if (IsRetired(snapshot, channelPath))
            {
                if (!groupExists)
                {
                    throw new PublicationException("invalid_group_record", "",
                        "The retired publication channel has no Group identity record.");
                }
                throw new PublicationException("channel_identity_retired", "/channel/reference/resource",
                    "A deleted publication channel identity cannot be reused.");
            }
        }
        else
        {
            if (current.Epoch != expectedEpoch)
            {
                throw new PublicationChannelConflictException(channelResource, expectedEpoch, current.Epoch);
            }
            if (!string.Equals(current.Scope, scope, StringComparison.Ordinal))
            {
                throw new PublicationException("invalid_attribute", "/head",
                    "The proposed manifest must have the channel's publication scope.");
            }
        }
        return groupExists;
    }

    private async ValueTask ValidateCandidateAsync(PublicationOpenRecord openRecord,
        PublicationManifest manifest, IReadOnlyList<PublicationStoredObject> content,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var supplied = new Dictionary<string, PublicationStoredObject>(StringComparer.Ordinal);
        foreach (var item in content)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(item.Descriptor.Reference);
            if (!supplied.TryAdd(key, item))
            {
                throw new PublicationException("duplicate_reference", "",
                    "A publication cannot retain multiple objects for one reference.");
            }
        }

        var budget = new CandidateValidationBudget(_maxValidationReads, _maxValidationBytes);
        var reader = new PublicationReadClient(
            (access, token) =>
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult<IPublicationReadBinding>(new CandidateReadBinding(access, supplied, budget));
            },
            _maxDocumentBytes, _extensionValidators,
            requireAtomicSourceCapture: string.Equals(manifest.Capture, "source-snapshot", StringComparison.Ordinal));
        var snapshot = await reader.OpenRecordAsync(openRecord, cancellationToken).ConfigureAwait(false);
        budget.ThrowIfExceeded();
        cancellationToken.ThrowIfCancellationRequested();
        if (_candidateValidator is not null)
        {
            await _candidateValidator(snapshot, cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        budget.ThrowIfExceeded();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private class CapturedExtensionValidator(string uri, IPublicationExtensionValidator inner)
        : IPublicationExtensionValidator
    {
        public string ExtensionUri => uri;

        public ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot, ReadOnlyMemory<byte> exactExtensionBytes,
            CancellationToken cancellationToken = default) =>
            inner.ValidateAsync(snapshot, exactExtensionBytes, cancellationToken);
    }

    private sealed class CapturedAtomicExtensionValidator(string uri, IPublicationAtomicSourceCaptureValidator inner)
        : CapturedExtensionValidator(uri, inner), IPublicationAtomicSourceCaptureValidator
    {
    }

    private sealed class CandidateReadBinding(PublicationRegistryAccess access,
        IReadOnlyDictionary<string, PublicationStoredObject> supplied,
        CandidateValidationBudget budget) : IPublicationReadBinding
    {
        private int _disposed;

        public PublicationRegistryAccess Access { get; } = access;

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("A candidate has no published channel metadata.");

        public ValueTask<Stream> OpenVersionDocumentAsync(string version,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            var key = PublicationReferenceComparer.GetReferenceIdentityKey(new(Access, version));
            var found = supplied.TryGetValue(key, out var item);
            budget.ChargeRead(item?.Content.Length ?? 0);
            if (!found)
            {
                throw new PublicationException("object_not_found", "/version",
                    "The exact Version bytes were not supplied for candidate validation.");
            }

            return ValueTask.FromResult(item!.OpenRead());
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CandidateValidationBudget(int maxReads, long maxBytes)
    {
        private readonly object _gate = new();
        private int _reads;
        private long _bytes;
        private bool _exceeded;

        public void ChargeRead(int bytes)
        {
            lock (_gate)
            {
                if (_exceeded || _reads >= maxReads || bytes > maxBytes - _bytes)
                {
                    _exceeded = true;
                    throw LimitExceeded();
                }

                _reads++;
                _bytes += bytes;
            }
        }

        public void ThrowIfExceeded()
        {
            lock (_gate)
            {
                if (_exceeded) { throw LimitExceeded(); }
            }
        }

        private static PublicationException LimitExceeded() =>
            new("candidate_validation_limit", "",
                "Candidate validation exceeded its configured read or byte limit.");
    }
}
