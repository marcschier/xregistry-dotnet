// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private const string ResponseInteractionKey = "$responseinteraction";
    private const int ResponseInteractionReservationAttempts = 8;

    /// <summary>Reserves a durable transaction ID for a response without a committed mutation ID.</summary>
    /// <remarks>The reservation changes only internal persistence metadata, never entity epochs or
    /// outbox contents. It uses a namespace distinct from compact GUID mutation IDs. The caller
    /// must not publish the ID before this method returns.</remarks>
    public async ValueTask<string> ReserveResponseInteractionIdAsync(CancellationToken cancellationToken = default) =>
        "r" + (await UpdateResponseInteractionCounterAsync(null, cancellationToken).ConfigureAwait(false))
            .ToString(CultureInfo.InvariantCulture);

    /// <summary>Advances the response-ID counter past an independently confirmed high-water mark.</summary>
    /// <remarks>After restoring an older Registry backup, stop all response-ID issuers and confirm
    /// the greatest response ID issued before the restore from independent records. Apply that
    /// value before serving traffic. This API never lowers the persisted counter or reserves an ID.</remarks>
    public async ValueTask AdvanceResponseInteractionWatermarkAsync(string highestIssuedId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(highestIssuedId);
        if (highestIssuedId.Length is < 2 or > 21 || highestIssuedId[0] != 'r' ||
            highestIssuedId[1] is < '1' or > '9' || highestIssuedId.AsSpan(1).IndexOfAnyExceptInRange('0', '9') >= 0 ||
            !ulong.TryParse(highestIssuedId.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var watermark))
        {
            throw new ArgumentException("Supply a canonical response transaction ID returned by the Registry.", nameof(highestIssuedId));
        }
        _ = await UpdateResponseInteractionCounterAsync(watermark, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ulong> UpdateResponseInteractionCounterAsync(ulong? minimumWatermark, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsReadOnly)
        {
            throw ServerErrors.Create("readonly", "/", "The Registry cannot reserve a response transaction ID in read-only persistence.");
        }
        if (Interlocked.Increment(ref _activeOperations) > Limits.MaxConcurrentOperations)
        {
            Interlocked.Decrement(ref _activeOperations);
            throw ServerErrors.Create("server_busy", "/", "The concurrent operation budget is exhausted.");
        }
        try
        {
            for (var attempt = 0; attempt < ResponseInteractionReservationAttempts; attempt++)
            {
                try
                {
                    return await TryUpdateResponseInteractionCounterAsync(minimumWatermark, cancellationToken).ConfigureAwait(false);
                }
                catch (RegistryConcurrencyException exception) when (!exception.HasCleanupFailure &&
                    attempt + 1 < ResponseInteractionReservationAttempts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            throw new InvalidOperationException("The response transaction reservation loop ended without a result.");
        }
        finally
        {
            Interlocked.Decrement(ref _activeOperations);
        }
    }

    private async ValueTask<ulong> TryUpdateResponseInteractionCounterAsync(ulong? minimumWatermark, CancellationToken cancellationToken)
    {
        var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The registry persistence returned no snapshot.");
        Exception? snapshotFailure = null;
        var committed = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ulong current = 0;
            if (snapshot.Find(ResponseInteractionKey) is { } stored)
            {
                var metadata = stored.Metadata.RootElement;
                if (stored.HasDocument || metadata.ValueKind != JsonValueKind.Object ||
                    metadata.EnumerateObject().Count() != 1 || !metadata.TryGetProperty("last", out var last) ||
                    last.ValueKind != JsonValueKind.Number || !last.TryGetUInt64(out current) || current == 0)
                {
                    throw new InvalidDataException("The persisted response transaction counter is invalid.");
                }
            }
            if (minimumWatermark is { } known && known <= current)
            {
                return current;
            }
            if (minimumWatermark is null && current == ulong.MaxValue)
            {
                throw ServerErrors.Create("operation_limit", "/", "The response transaction ID space is exhausted.");
            }
            var next = minimumWatermark ?? current + 1;
            var value = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("last", next);
                writer.WriteEndObject();
            });
            var candidate = await _persistence.PrepareAsync(snapshot.Generation,
                [RegistryMutation.PutWithoutDocument(ResponseInteractionKey, value)], cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The registry persistence returned no commit candidate.");
            Exception? commitFailure = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await candidate.CommitAsync(cancellationToken).ConfigureAwait(false);
                committed = true;
                return next;
            }
            catch (Exception exception)
            {
                commitFailure = exception;
                throw;
            }
            finally
            {
                DisposeAfterOperation(candidate, commitFailure, committed, "Registry.CommitDisposeFailure");
            }
        }
        catch (Exception exception)
        {
            snapshotFailure = exception;
            throw;
        }
        finally
        {
            DisposeAfterOperation(snapshot, snapshotFailure, committed, "Registry.SnapshotDisposeFailure");
        }
    }
}
