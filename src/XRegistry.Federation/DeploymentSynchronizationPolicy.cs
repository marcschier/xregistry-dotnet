// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

internal enum DeploymentSynchronizationDecision { Create, Replace, Converged, Blocked, Review, Unresolved }

internal enum DeploymentMappingContinuity { Uncertain, New, PreviouslyObserved }

internal sealed record DeploymentComparisonState(DeploymentDescriptor? Descriptor,
    IReadOnlyDictionary<string, JsonElement> Fields);

internal sealed record DeploymentSynchronizationHistory(DeploymentMappingContinuity Continuity,
    DeploymentComparisonState? VerifiedBaseline = null, bool CommitPending = false, bool? AbortRemoved = null);

internal static class DeploymentSynchronizationPolicy
{
    // Baselines and recovery observations must be for the same destination, mapping, target and field set.
    // Undefined represents an absent field. Null is a present value.
    internal static DeploymentSynchronizationDecision Decide(HttpsDeploymentReply.Inspection observation,
        DeploymentComparisonState desired, DeploymentSynchronizationHistory history,
        Func<string, JsonElement, JsonElement, bool> equivalentValue)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(equivalentValue);

        if (history.CommitPending && history.AbortRemoved is null)
        {
            return DeploymentSynchronizationDecision.Unresolved;
        }

        var readable = observation.ReadableFields.ToHashSet(StringComparer.Ordinal);
        var writable = observation.WritableFields.ToHashSet(StringComparer.Ordinal);
        if (desired.Fields.Keys.Any(field => !readable.Contains(field) || !writable.Contains(field)))
        {
            return DeploymentSynchronizationDecision.Blocked;
        }

        if (observation.State is "resource_absent" or "version_absent")
        {
            if (history.Continuity != DeploymentMappingContinuity.New ||
                history.CommitPending && history.AbortRemoved != true)
            {
                return DeploymentSynchronizationDecision.Review;
            }
            return observation.Mode == DeploymentMode.Create
                ? DeploymentSynchronizationDecision.Create : DeploymentSynchronizationDecision.Blocked;
        }

        if (observation.ComparisonUnavailable || observation.Fields is null)
        {
            return DeploymentSynchronizationDecision.Review;
        }
        if (Matches(desired))
        {
            return DeploymentSynchronizationDecision.Converged;
        }

        if (history.Continuity == DeploymentMappingContinuity.PreviouslyObserved &&
            history.VerifiedBaseline is { } baseline && desired.Fields.Count == baseline.Fields.Count &&
            desired.Fields.Keys.All(baseline.Fields.ContainsKey) && Matches(baseline))
        {
            return observation.Mode == DeploymentMode.Replace
                ? DeploymentSynchronizationDecision.Replace : DeploymentSynchronizationDecision.Blocked;
        }
        return DeploymentSynchronizationDecision.Review;

        bool Matches(DeploymentComparisonState expected)
        {
            if (expected.Descriptor != observation.Descriptor) { return false; }
            foreach (var (name, value) in expected.Fields)
            {
                if (!observation.Fields.TryGetValue(name, out var state))
                {
                    return false;
                }
                var present = state.GetProperty("present").GetBoolean();
                if (present != (value.ValueKind != JsonValueKind.Undefined))
                {
                    return false;
                }
                if (present)
                {
                    var actual = state.GetProperty("value");
                    if (value.ValueKind == JsonValueKind.Null || actual.ValueKind == JsonValueKind.Null)
                    {
                        if (value.ValueKind != actual.ValueKind) { return false; }
                    }
                    else if (!equivalentValue(name, value, actual))
                    {
                        return false;
                    }
                }
            }
            return true;
        }
    }
}
