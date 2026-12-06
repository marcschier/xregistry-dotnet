// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

internal sealed record HttpsDeploymentJournalMapping(string Destination, string GrantIdentity, RegistryPath Target, string MappingId);

internal sealed partial class HttpsDeploymentJournal
{
    private static readonly RegistryJsonLimits s_mappingLimits = new() { MaxBytes = 256 * 1024 };

    // The caller holds the target's recovery lease across reading attempts, inspection and recording convergence.
    internal async ValueTask<DeploymentSynchronizationHistory> ReadMappingHistoryAsync(HttpsDeploymentJournalMapping mapping,
        IReadOnlyCollection<string> fields, bool continuityVerified, bool independentlyNew, int maxAttempts, CancellationToken token)
    {
        var path = MappingPath(mapping);
        var stored = continuityVerified ? await ReadMappingAsync(path, token).ConfigureAwait(false) : null;
        var continuity = !continuityVerified ? DeploymentMappingContinuity.Uncertain :
            stored is not null ? DeploymentMappingContinuity.PreviouslyObserved :
            independentlyNew ? DeploymentMappingContinuity.New : DeploymentMappingContinuity.Uncertain;
        var baseline = stored is not null && stored.Fields.Count == fields.Count && fields.All(stored.Fields.ContainsKey) ? stored : null;
        var attempts = await FindAttemptsAsync(mapping.Destination, mapping.GrantIdentity, mapping.Target, maxAttempts, token)
            .ConfigureAwait(false);
        var pending = false;
        var allRemoved = true;
        var unresolved = false;
        foreach (var attempt in attempts)
        {
            if (attempt.Mode == DeploymentMode.Replace)
            {
                continuity = DeploymentMappingContinuity.PreviouslyObserved;
            }
            if (await HasConfirmedCommitAsync(attempt, token).ConfigureAwait(false))
            {
                continuity = DeploymentMappingContinuity.PreviouslyObserved;
                continue;
            }
            pending = true;
            var removed = await ReadAbortAsync(attempt, token).ConfigureAwait(false);
            if (removed is null || !await HasRecoveryInspectionAsync(attempt, token).ConfigureAwait(false))
            {
                unresolved = true;
                continue;
            }
            allRemoved &= removed == true;
            if (await ObservedPresentDuringRecoveryAsync(attempt, token).ConfigureAwait(false))
            {
                continuity = DeploymentMappingContinuity.PreviouslyObserved;
            }
        }
        return new(continuity, baseline, pending, !pending || unresolved ? null : allRemoved);
    }

    internal ValueTask RecordConvergenceAsync(HttpsDeploymentJournalMapping mapping, HttpsDeploymentReply.Inspection observation,
        DeploymentComparisonState desired, DeploymentSynchronizationHistory history,
        Func<string, JsonElement, JsonElement, bool> equivalentValue, CancellationToken token)
    {
        if (observation.Target.ToXid() != mapping.Target.ToXid() || DeploymentSynchronizationPolicy.Decide(
            observation, desired, history, equivalentValue) != DeploymentSynchronizationDecision.Converged)
        {
            throw new InvalidOperationException("A baseline requires an authorized inspection confirming convergence of the exact target.");
        }
        var json = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            if (observation.Descriptor is { } descriptor)
            {
                writer.WriteStartObject("descriptor");
                writer.WriteString("size", descriptor.Size.ToString(CultureInfo.InvariantCulture));
                writer.WriteString("digest", descriptor.Digest);
                writer.WriteString("contenttype", descriptor.ContentType);
                writer.WriteEndObject();
            }
            else { writer.WriteNull("descriptor"); }
            writer.WriteStartObject("fields");
            foreach (var name in desired.Fields.Keys.Order(StringComparer.Ordinal))
            {
                writer.WritePropertyName(name);
                observation.Fields![name].WriteTo(writer);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, s_mappingLimits);
        return WriteAtomicAsync(MappingPath(mapping), Encoding.UTF8.GetBytes(json.RootElement.GetRawText()), overwrite: true, token);
    }

    private string MappingPath(HttpsDeploymentJournalMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        var id = DeploymentRequest.Opaque(mapping.MappingId, 128, "/mapping");
        return Path.Combine(_directory, ScopeKey(mapping.Destination, mapping.GrantIdentity, mapping.Target) +
            "-" + Hash(id) + ".baseline");
    }

    private static async ValueTask<DeploymentComparisonState?> ReadMappingAsync(string path, CancellationToken token)
    {
        FileStream stream;
        try { stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true); }
        catch (FileNotFoundException) { return null; }
        await using var lifetime = stream.ConfigureAwait(false);
        var data = await HttpsDeploymentRequestReader.ReadBoundedAsync(stream, stream.Length, s_mappingLimits.MaxBytes, token)
            .ConfigureAwait(false);
        var json = RegistryJson.Parse(data, s_mappingLimits).RootElement;
        var descriptor = DeploymentRequest.ParseDescriptor(json.GetProperty("descriptor"));
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in json.GetProperty("fields").EnumerateObject())
        {
            var present = field.Value.GetProperty("present").GetBoolean();
            if (field.Value.TryGetProperty("value", out var value) != present)
            {
                throw new InvalidDataException("A deployment baseline has inconsistent field presence.");
            }
            fields.Add(field.Name, value);
        }
        return new(descriptor, new ReadOnlyDictionary<string, JsonElement>(fields));
    }
}
