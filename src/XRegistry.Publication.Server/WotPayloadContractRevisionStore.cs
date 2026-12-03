// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.Publication.Server;

/// <summary>Retains WoT payload-contract revisions for one publisher's type namespace.</summary>
/// <remarks>Use the same persistence store across publisher restarts. Store access and the
/// completeness of each declared payload contract are the publisher's responsibility.</remarks>
public sealed class WotPayloadContractRevisionStore
{
    private const string KeyPrefix = "publication/wot-contracts/v1/";
    private const int MaxRevisions = 2048;
    private const int MaxAttempts = 8;
    private readonly IRegistryPersistence _persistence;

    /// <summary>Uses the supplied generation-checked persistence to retain revision assignments.</summary>
    public WotPayloadContractRevisionStore(IRegistryPersistence persistence) =>
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));

    /// <summary>Returns a retained type or atomically commits a new assignment before returning it.</summary>
    /// <remarks>A known assignment can be read from read-only persistence. A new assignment requires
    /// a writable store. If a commit outcome is unknown, the caller may reconcile by assigning the
    /// same contract again; no revision is returned by the uncertain call.</remarks>
    public async ValueTask<DescriptorWotTypeAssignment> AssignAsync(string baseType, RegistryJson contract,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseType);
        if (baseType.Length > 1024 - KeyPrefix.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(baseType), "The WoT event type family exceeds the revision store key budget.");
        }
        var fingerprint = RegistryDomainRules.FingerprintDescriptorWotPayloadContract(contract, cancellationToken);
        _ = RegistryDomainRules.AssignDescriptorWotEventType(baseType, fingerprint, [], cancellationToken);
        var key = KeyPrefix + baseType;
        for (var attempt = 1; ; attempt++)
        {
            long generation;
            string[] history;
            using (var snapshot = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false))
            {
                generation = snapshot.Generation;
                history = ReadHistory(snapshot.Find(key), cancellationToken);
            }
            var assignment = RegistryDomainRules.AssignDescriptorWotEventType(baseType, fingerprint, history, cancellationToken);
            if (!assignment.IsNew) { return assignment; }
            if (_persistence.IsReadOnly)
            {
                throw new InvalidOperationException("The read-only store cannot assign a new WoT contract revision.");
            }
            if (history.Length == MaxRevisions)
            {
                throw new InvalidOperationException("The WoT contract revision history is full.");
            }

            var metadata = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("revisions");
                foreach (var existing in history)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteStringValue(existing);
                }
                writer.WriteStringValue(fingerprint);
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
            try
            {
                var candidate = await _persistence.PrepareAsync(generation,
                    [RegistryMutation.PutWithoutDocument(key, metadata)], cancellationToken).ConfigureAwait(false);
                await CommitAsync(candidate, cancellationToken).ConfigureAwait(false);
                return assignment;
            }
            catch (RegistryConcurrencyException conflict) when (attempt < MaxAttempts && !conflict.HasCleanupFailure &&
                !conflict.Data.Contains("WoT.RevisionCommitDisposeFailure"))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static string[] ReadHistory(RegistryRecord? record, CancellationToken token)
    {
        if (record is null) { return []; }
        var metadata = record.Metadata.RootElement;
        if (record.HasDocument || metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("revisions", out var history) || history.ValueKind != JsonValueKind.Array ||
            history.GetArrayLength() is 0 or > MaxRevisions)
        {
            throw new InvalidDataException("The retained WoT contract revision history has an invalid shape.");
        }
        var values = new string[history.GetArrayLength()];
        var index = 0;
        foreach (var value in history.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (value.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("The retained WoT contract revision history must contain fingerprints.");
            }
            values[index++] = value.GetString()!;
        }
        return values;
    }

    private static async ValueTask CommitAsync(IRegistryCommit candidate, CancellationToken token)
    {
        try
        {
            await candidate.CommitAsync(token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            try { candidate.Dispose(); }
            catch (Exception cleanup) { exception.Data["WoT.RevisionCommitDisposeFailure"] = cleanup; }
            throw;
        }
        try { candidate.Dispose(); }
        catch (Exception cleanup) { throw new RegistryCommittedCleanupException(cleanup); }
    }
}
