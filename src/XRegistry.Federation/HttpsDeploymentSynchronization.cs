// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Publication;

namespace XRegistry.Federation;

internal sealed record HttpsDeploymentSyncItem(string MappingId, RegistryPath Target,
    DeploymentComparisonState Desired, Func<CancellationToken, ValueTask<Stream>>? OpenSourceDocument,
    bool ContinuityVerified, bool IndependentlyNew)
{
    internal DeploymentPublicationPin? PublicationSource { get; init; }
    internal Func<CancellationToken, ValueTask>? AuthorizeSource { get; init; }
}

internal sealed record DeploymentPublicationPin(PublicationOpenRecord OpenRecord, RegistryPath Version);

internal static class DeploymentRedistribution
{
    internal static async ValueTask RequireAsync(ValueTask<bool> pending, string deniedMessage, CancellationToken token)
    {
        var permitted = pending.IsCompletedSuccessfully ? pending.Result :
            await pending.AsTask().WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!permitted)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, deniedMessage);
        }
    }
}

/// <summary>Distinguishes a confirmed write from convergence and outcomes that require another decision.</summary>
public enum HttpsDeploymentSyncStatus
{
    /// <summary>The destination confirmed a write.</summary>
    Written,
    /// <summary>A fresh inspection matched the desired state without a write.</summary>
    Converged,
    /// <summary>The source or destination does not permit the requested operation.</summary>
    Blocked,
    /// <summary>The sender lacks evidence for a safe write or cannot verify the source.</summary>
    Review,
    /// <summary>A prior commit remains indeterminate.</summary>
    Unresolved,
    /// <summary>A fresh run can re-evaluate after a transport or transient destination failure.</summary>
    Retryable
}

internal sealed record HttpsDeploymentSyncResult(HttpsDeploymentSyncItem Item, HttpsDeploymentSyncStatus Status,
    HttpsDeploymentReply.Committed? Write = null, HttpsDeploymentReply.Error? Rejection = null, Exception? Failure = null);

internal sealed record HttpsDeploymentSyncBatch(IReadOnlyList<HttpsDeploymentSyncResult> Items,
    HttpsDeploymentReply.Error? LimitsRejection = null);

// Invoke explicitly for one authenticated destination. Opening a source must already be authorized by caller policy.
internal sealed class HttpsDeploymentSynchronization(HttpsDeploymentClient client, HttpsDeploymentJournal journal,
    string grantIdentity, Func<string, JsonElement, JsonElement, bool> equivalentValue)
{
    private const int MaxAttempts = 1024;
    internal const int MaxItems = 1024;

    internal async ValueTask<HttpsDeploymentSyncBatch> RunAsync(IReadOnlyList<HttpsDeploymentSyncItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(items.Count, MaxItems);
        var captured = items.Select(item => item with
        {
            Desired = item.Desired with
            {
                Fields = item.Desired.Fields.ToDictionary(static field => field.Key,
                    static field => field.Value.ValueKind == JsonValueKind.Undefined ? default : field.Value.Clone(), StringComparer.Ordinal)
            }
        }).ToArray();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in captured)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Target is not { Kind: RegistryPathKind.Version, HasView: false } target ||
                !targets.Add(RegistryPath.ForVersion(target.GroupType!, target.GroupId!, target.ResourceType!,
                    target.ResourceId!, target.VersionId!).ToXid()) ||
                !mappings.Add(DeploymentRequest.Opaque(item.MappingId, 128, "/mapping")) ||
                (item.Desired.Descriptor is null) != (item.OpenSourceDocument is null))
            {
                throw new RegistryException(new("invalid_request", "/mapping",
                    "Each mapping must select a unique exact destination Version and supply the matching source shape."));
            }
        }
        if (captured.Length == 0) { return new([]); }

        if (await client.SendAsync(new DeploymentRequest.Limits(), cancellationToken: cancellationToken).ConfigureAwait(false)
            is HttpsDeploymentReply.Error denied)
        {
            return new([], denied);
        }
        var results = new List<HttpsDeploymentSyncResult>(captured.Length);
        foreach (var item in captured)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                results.Add(await ProcessAsync(item, cancellationToken).ConfigureAwait(false));
            }
            catch (DeploymentCommitIndeterminateException exception)
            {
                results.Add(new(item, HttpsDeploymentSyncStatus.Unresolved, Failure: exception));
            }
            catch (RegistryException exception)
            {
                results.Add(new(item, HttpsDeploymentSyncStatus.Review, Failure: exception));
            }
            catch (FederationException exception)
            {
                results.Add(new(item, exception.Code == FederationErrorCode.PolicyDenied
                    ? HttpsDeploymentSyncStatus.Blocked : HttpsDeploymentSyncStatus.Review, Failure: exception));
            }
            catch (PublicationException exception)
            {
                results.Add(new(item, HttpsDeploymentSyncStatus.Review, Failure: exception));
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException)
            {
                results.Add(new(item, HttpsDeploymentSyncStatus.Retryable, Failure: exception));
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                results.Add(new(item, HttpsDeploymentSyncStatus.Retryable, Failure: exception));
            }
        }
        return new(results.AsReadOnly());
    }

    private async ValueTask<HttpsDeploymentSyncResult> ProcessAsync(HttpsDeploymentSyncItem item, CancellationToken token)
    {
        if (item.AuthorizeSource is { } authorize) { await authorize(token).ConfigureAwait(false); }
        var selected = item.Desired.Fields.Keys.ToArray();
        var attempts = await client.FindJournaledAttemptsAsync(item.Target, grantIdentity, journal, MaxAttempts, token)
            .ConfigureAwait(false);
        foreach (var attempt in attempts)
        {
            if (await journal.HasConfirmedCommitAsync(attempt, token).ConfigureAwait(false) ||
                await journal.HasRecoveryInspectionAsync(attempt, token).ConfigureAwait(false))
            {
                continue;
            }
            var recovery = await client.RecoverJournaledAsync(attempt, grantIdentity, journal, selected, token).ConfigureAwait(false);
            if (recovery is HttpsDeploymentRecovery.AbortRejected refused)
            {
                return new(item, HttpsDeploymentSyncStatus.Unresolved, Rejection: refused.Error);
            }
            if (recovery is HttpsDeploymentRecovery.InspectRejected rejected)
            {
                return new(item, HttpsDeploymentSyncStatus.Unresolved, Rejection: rejected.Error);
            }
        }

        var review = await client.ReviewJournaledMappingAsync(item.Target, grantIdentity, item.MappingId, journal,
            item.Desired, equivalentValue, item.ContinuityVerified, item.IndependentlyNew, MaxAttempts, token).ConfigureAwait(false);
        if (review is not HttpsDeploymentReview.Observed { Decision: DeploymentSynchronizationDecision.Create or DeploymentSynchronizationDecision.Replace })
        {
            return ReviewResult(item, review);
        }
        var history = await client.ReadJournaledMappingHistoryAsync(item.Target, grantIdentity, item.MappingId, journal,
            selected, item.ContinuityVerified, item.IndependentlyNew, MaxAttempts, token).ConfigureAwait(false);
        if (history.CommitPending && history.AbortRemoved is null)
        {
            return new(item, HttpsDeploymentSyncStatus.Unresolved);
        }
        // A reconciled abort with no proof of removal cannot make a mapping new.
        history = history with
        {
            CommitPending = false,
            Continuity = history.AbortRemoved == false && history.Continuity == DeploymentMappingContinuity.New
                ? DeploymentMappingContinuity.Uncertain : history.Continuity
        };
        var prepare = await client.PrepareUploadAsync(item.Target, item.Desired, history, equivalentValue,
            item.AuthorizeSource, token).ConfigureAwait(false);
        if (prepare is HttpsDeploymentPreparation.NotStarted noUpload) { return ReviewResult(item, noUpload.Review); }
        if (prepare is HttpsDeploymentPreparation.Rejected unavailable) { return Rejected(item, unavailable.Error); }
        var stage = ((HttpsDeploymentPreparation.Started)prepare).Stage;
        HttpsDeploymentUpload upload;
        if (item.OpenSourceDocument is { } open)
        {
            var source = await open(token).ConfigureAwait(false) ?? throw new InvalidOperationException("The selected source did not return a Document stream.");
            await using var lease = source.ConfigureAwait(false);
            upload = await client.UploadAsync(stage, source, item.AuthorizeSource, token).ConfigureAwait(false);
        }
        else
        {
            upload = await client.UploadAsync(stage, null, cancellationToken: token).ConfigureAwait(false);
        }
        if (upload is HttpsDeploymentUpload.Rejected uploadRejected) { return Rejected(item, uploadRejected.Error); }
        var commit = await client.CommitUploadedJournaledAsync((HttpsDeploymentUpload.Complete)upload, item.Desired, history,
            equivalentValue, grantIdentity, journal, item.AuthorizeSource, token).ConfigureAwait(false);
        if (commit is HttpsDeploymentCommit.NotSent notSent) { return ReviewResult(item, notSent.Review); }
        var sent = (HttpsDeploymentCommit.Sent)commit;
        return sent.Reply is HttpsDeploymentReply.Committed written
            ? new(item, HttpsDeploymentSyncStatus.Written, Write: written, Failure: sent.JournalFailure)
            : Rejected(item, (HttpsDeploymentReply.Error)sent.Reply);
    }

    private static HttpsDeploymentSyncResult ReviewResult(HttpsDeploymentSyncItem item, HttpsDeploymentReview review) =>
        review is HttpsDeploymentReview.Rejected rejected ? Rejected(item, rejected.Error) :
        new(item, ((HttpsDeploymentReview.Observed)review).Decision switch
        {
            DeploymentSynchronizationDecision.Converged => HttpsDeploymentSyncStatus.Converged,
            DeploymentSynchronizationDecision.Blocked => HttpsDeploymentSyncStatus.Blocked,
            DeploymentSynchronizationDecision.Unresolved => HttpsDeploymentSyncStatus.Unresolved,
            _ => HttpsDeploymentSyncStatus.Review
        });

    private static HttpsDeploymentSyncResult Rejected(HttpsDeploymentSyncItem item, HttpsDeploymentReply.Error error) =>
        new(item, error.Code switch
        {
            "policy_denied" or "unsupported_operation" or "validation_error" => HttpsDeploymentSyncStatus.Blocked,
            "limit_exceeded" or "offset_mismatch" or "conflict" or "unavailable" => HttpsDeploymentSyncStatus.Retryable,
            _ => HttpsDeploymentSyncStatus.Review
        }, Rejection: error);
}
