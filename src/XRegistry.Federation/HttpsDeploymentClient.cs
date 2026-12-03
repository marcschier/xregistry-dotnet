// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using XRegistry.Client;

namespace XRegistry.Federation;

internal sealed class DeploymentCommitIndeterminateException(HttpsDeploymentClient client, string stage, RegistryPath target, Exception cause) :
    Exception("The dispatched commit did not return a usable result. Abort the exact stage and inspect the target before another attempt.", cause)
{
    internal HttpsDeploymentClient Client { get; } = client;
    internal string Stage { get; } = stage;
    internal RegistryPath Target { get; } = target;
}

internal abstract record HttpsDeploymentRecovery
{
    internal sealed record AlreadyCommitted : HttpsDeploymentRecovery;
    internal sealed record AbortRejected(HttpsDeploymentReply.Error Error) : HttpsDeploymentRecovery;
    internal sealed record Inspected(HttpsDeploymentReply.Aborted Abort,
        HttpsDeploymentReply.Inspection Target) : HttpsDeploymentRecovery;
    internal sealed record InspectRejected(HttpsDeploymentReply.Aborted Abort,
        HttpsDeploymentReply.Error Error) : HttpsDeploymentRecovery;
}

internal sealed record HttpsDeploymentAbortReceipt(HttpsDeploymentClient Client, RegistryPath Target,
    string Stage, HttpsDeploymentReply.Aborted Result);

internal abstract record HttpsDeploymentReview
{
    internal sealed record Observed(HttpsDeploymentReply.Inspection Observation, DeploymentSynchronizationDecision Decision)
        : HttpsDeploymentReview;
    internal sealed record Rejected(HttpsDeploymentReply.Error Error) : HttpsDeploymentReview;
}

internal abstract record HttpsDeploymentCommit
{
    internal sealed record NotSent(HttpsDeploymentReview Review) : HttpsDeploymentCommit;
    internal sealed record Sent(HttpsDeploymentReply Reply, Exception? JournalFailure = null) : HttpsDeploymentCommit;
}

internal abstract record HttpsDeploymentUpload
{
    internal sealed record Complete(HttpsDeploymentClient Client, HttpsDeploymentReply.Stage Stage) : HttpsDeploymentUpload
    {
        private readonly DispatchGate _dispatch = new();

        internal bool HasAttempt => Volatile.Read(ref _dispatch.Claimed) != 0;

        internal bool TryClaimDispatch() => Interlocked.Exchange(ref _dispatch.Claimed, 1) == 0;

        private sealed class DispatchGate
        {
            internal int Claimed;
        }
    }
    internal sealed record Rejected(HttpsDeploymentReply.Error Error) : HttpsDeploymentUpload;
}

internal abstract record HttpsDeploymentPreparation
{
    internal sealed record NotStarted(HttpsDeploymentReview Review) : HttpsDeploymentPreparation;
    internal sealed record Started(HttpsDeploymentReply.Stage Stage) : HttpsDeploymentPreparation;
    internal sealed record Rejected(HttpsDeploymentReply.Error Error) : HttpsDeploymentPreparation;
}

internal sealed class NativeDeploymentCommitUnknownException(HttpsDeploymentReply.Stage stage, Exception cause) :
    IOException("The native deployment commit has no usable outcome. Recover the exact stage and target before another attempt.", cause)
{
    internal HttpsDeploymentReply.Stage Stage { get; } = stage;
}

internal sealed class HttpsDeploymentClient : IDisposable
{
    internal delegate ValueTask<HttpsDeploymentReply> NativeCall(DeploymentRequest request, RegistryJsonLimits limits,
        int maxChunkBytes, HttpsDeploymentReply.Stage? stage, Func<CancellationToken, ValueTask>? beforeCommit,
        CancellationToken cancellationToken);

    private readonly string _entryPoint;
    private readonly HttpClient? _client;
    private readonly (Stream Connection, MqttShortReadSession Session, string RequestTopic, uint Expiry)? _mqtt;
    private readonly NativeCall? _native;
    private readonly AuthenticationHeaderValue? _authorization;
    private readonly RegistryJsonLimits _controlLimits;
    private readonly int _maxChunkBytes;
    private readonly TimeSpan _timeout;
    private HttpsDeploymentReply.Limits? _confirmed;

    internal HttpsDeploymentClient(string destinationIdentity, NativeCall call, RegistryJsonLimits controlLimits,
        int maxChunkBytes, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationIdentity);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(controlLimits);
        controlLimits.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        _entryPoint = destinationIdentity;
        _native = call;
        _controlLimits = controlLimits;
        _maxChunkBytes = maxChunkBytes;
        _timeout = timeout;
    }

    internal HttpsDeploymentClient(Stream connection, MqttShortReadSession session, MqttDeploymentTopics topics,
        RegistryJsonLimits controlLimits, int maxChunkBytes, TimeSpan timeout, uint expiry)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(topics);
        topics.Validate();
        if (!session.IsDeploymentSubscription(topics.Reply))
        {
            throw new ArgumentException("The MQTT session does not match the journal's deployment reply topic.", nameof(session));
        }
        ArgumentNullException.ThrowIfNull(controlLimits);
        controlLimits.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        ArgumentOutOfRangeException.ThrowIfZero(expiry);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        _entryPoint = RegistryJson.Create(writer =>
        {
            writer.WriteStartArray();
            writer.WriteStringValue(MqttDeploymentRequest.Profile);
            writer.WriteStringValue(topics.BrokerIdentity);
            writer.WriteStringValue(topics.Request);
            writer.WriteStringValue(topics.Reply);
            writer.WriteEndArray();
        }).RootElement.GetRawText();
        _mqtt = (connection, session, topics.Request, expiry);
        _controlLimits = controlLimits;
        _maxChunkBytes = maxChunkBytes;
        _timeout = timeout;
    }

    internal HttpsDeploymentClient(Uri entryPoint, AuthenticationHeaderValue? authorization,
        RegistryJsonLimits controlLimits, int maxChunkBytes, TimeSpan timeout, bool allowPrivateOrigin = false)
        : this(entryPoint, authorization, controlLimits, maxChunkBytes, timeout, allowPrivateOrigin, null) { }

    internal HttpsDeploymentClient(Uri entryPoint, AuthenticationHeaderValue? authorization,
        RegistryJsonLimits controlLimits, int maxChunkBytes, TimeSpan timeout, HttpClient client)
        : this(entryPoint, authorization, controlLimits, maxChunkBytes, timeout, false,
            client ?? throw new ArgumentNullException(nameof(client)))
    { }

    private HttpsDeploymentClient(Uri entryPoint, AuthenticationHeaderValue? authorization,
        RegistryJsonLimits controlLimits, int maxChunkBytes, TimeSpan timeout, bool allowPrivateOrigin, HttpClient? client)
    {
        ArgumentNullException.ThrowIfNull(entryPoint);
        ArgumentNullException.ThrowIfNull(controlLimits);
        controlLimits.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        if (!entryPoint.IsAbsoluteUri || entryPoint.Scheme != Uri.UriSchemeHttps || entryPoint.UserInfo.Length != 0 ||
            entryPoint.Query.Length != 0 || entryPoint.Fragment.Length != 0)
        {
            throw new ArgumentException("A credential-free HTTPS entry point without a query or fragment is required.", nameof(entryPoint));
        }
        var path = entryPoint.GetLeftPart(UriPartial.Path);
        _entryPoint = path.EndsWith('/') ? path[..^1] : path;
        _authorization = authorization;
        _controlLimits = controlLimits;
        _maxChunkBytes = maxChunkBytes;
        _timeout = timeout;
        _client = client ?? new RegistryHttpConnectionPolicy(entryPoint, allowPrivateOrigin: allowPrivateOrigin).CreateClient(timeout);
    }

    internal ValueTask<HttpsDeploymentReply> SendAsync(DeploymentRequest operation,
        HttpsDeploymentReply.Stage? commitStage = null, CancellationToken cancellationToken = default) =>
        SendCoreAsync(operation, commitStage, beforeCommit: null, cancellationToken);

    private async ValueTask<HttpsDeploymentReply> SendCoreAsync(DeploymentRequest operation,
        HttpsDeploymentReply.Stage? commitStage, Func<CancellationToken, ValueTask>? beforeCommit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        var confirmed = Volatile.Read(ref _confirmed);
        if (operation is DeploymentRequest.Limits)
        {
            Volatile.Write(ref _confirmed, null);
        }
        if (operation is not DeploymentRequest.Limits && confirmed is null)
        {
            throw Error("The destination must confirm its deployment profile and limits before another operation.");
        }
        if (operation is DeploymentRequest.Commit commit &&
            (commitStage is null || commit.Stage != commitStage.Id ||
             commitStage.NextOffset != (commitStage.Descriptor?.Size ?? 0)))
        {
            throw Error("Commit requires the exact previously inspected stage with a complete upload.");
        }

        var limit = confirmed is null || operation is DeploymentRequest.Limits ? _controlLimits
            : _controlLimits with { MaxBytes = (int)Math.Min((ulong)_controlLimits.MaxBytes, confirmed.MaxControlBytes) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        deadline.Token.ThrowIfCancellationRequested();
        if (_mqtt is { } transport)
        {
            try
            {
                var result = await transport.Session.RequestDeploymentAsync(transport.RequestTopic, operation, transport.Expiry,
                    limit, _maxChunkBytes, commitStage, beforeCommit, deadline.Token).ConfigureAwait(false);
                if (result is HttpsDeploymentReply.Limits bounds) { Volatile.Write(ref _confirmed, bounds); }
                return result;
            }
            catch (MqttDeploymentCommitUnknownException exception)
            {
                throw new DeploymentCommitIndeterminateException(this, exception.Stage.Id, exception.Stage.Target, exception);
            }
        }

        if (_native is { } call)
        {
            var chunkLimit = confirmed is null ? _maxChunkBytes : (int)Math.Min((ulong)_maxChunkBytes, confirmed.MaxChunkBytes);
            if (confirmed is not null && operation is DeploymentRequest.Begin { Descriptor.Size: var size } &&
                size > confirmed.MaxDocumentBytes)
            {
                throw Error("The Document exceeds the confirmed destination limit.");
            }
            try
            {
                var result = await call(operation, limit, chunkLimit, commitStage, beforeCommit, deadline.Token).ConfigureAwait(false);
                if (result is HttpsDeploymentReply.Limits bounds) { Volatile.Write(ref _confirmed, bounds); }
                return result;
            }
            catch (NativeDeploymentCommitUnknownException exception)
            {
                throw new DeploymentCommitIndeterminateException(this, exception.Stage.Id, exception.Stage.Target, exception);
            }
        }

        using var request = BuildRequest(operation, limit, confirmed);
        if (operation is DeploymentRequest.Commit && beforeCommit is not null)
        {
            await beforeCommit(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
        }
        try
        {
            using var response = await _client!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri != request.RequestUri ||
                (int)response.StatusCode is >= 300 and < 400)
            {
                throw Error("A redirected response is not a deployment result.");
            }
            if (response.Content.Headers.NonValidated.TryGetValues("Content-Encoding", out var encodings) &&
                (encodings.Count != 1 || !HttpsDeploymentRequestReader.IsIdentityContentEncoding(encodings.First())))
            {
                throw Error("A deployment response must omit Content-Encoding or declare a single identity coding.");
            }
            if (response.StatusCode == HttpStatusCode.PartialContent || response.Content.Headers.NonValidated.Contains("Content-Range"))
            {
                throw Error("A byte-range response is not a complete deployment result.");
            }
            response.Content.Headers.NonValidated.TryGetValues("Content-Type", out var mediaTypes);
            if (mediaTypes.Count > 1)
            {
                throw Error("A deployment response cannot repeat its Content-Type field.");
            }
            HttpsDeploymentReply.ValidateHttpHeaders(mediaTypes.Count == 1 ? mediaTypes.First() : null,
                response.Headers.CacheControl?.ToString());
            var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using var streamLifetime = stream.ConfigureAwait(false);
            var bytes = await HttpsDeploymentRequestReader.ReadBoundedAsync(stream, response.Content.Headers.ContentLength,
                limit.MaxBytes, deadline.Token).ConfigureAwait(false);
            var reply = HttpsDeploymentReply.DecodeHttpBody(operation, (int)response.StatusCode, bytes, limit, commitStage);
            if (reply is HttpsDeploymentReply.Limits limits)
            {
                Volatile.Write(ref _confirmed, limits);
            }
            return reply;
        }
        catch (Exception exception) when (operation is DeploymentRequest.Commit && commitStage is not null &&
            exception is HttpRequestException or IOException or OperationCanceledException or RegistryException)
        {
            throw new DeploymentCommitIndeterminateException(this, commitStage.Id, commitStage.Target, exception);
        }
    }

    internal async ValueTask<HttpsDeploymentRecovery> RecoverAsync(DeploymentCommitIndeterminateException pending,
        IReadOnlyList<string> fields, Func<HttpsDeploymentAbortReceipt, CancellationToken, ValueTask> retainAbort,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(retainAbort);
        if (!ReferenceEquals(pending.Client, this))
        {
            throw Error("Commit recovery must use the binding and destination that dispatched the commit.");
        }
        var inspection = new DeploymentRequest.InspectTarget(pending.Target, fields.ToArray());
        var abort = await SendAsync(new DeploymentRequest.Abort(pending.Target, pending.Stage),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (abort is HttpsDeploymentReply.Error rejected)
        {
            return new HttpsDeploymentRecovery.AbortRejected(rejected);
        }

        var receipt = new HttpsDeploymentAbortReceipt(this, pending.Target, pending.Stage, (HttpsDeploymentReply.Aborted)abort);
        cancellationToken.ThrowIfCancellationRequested();
        await retainAbort(receipt, cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await InspectAfterAbortAsync(receipt, inspection, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<HttpsDeploymentRecovery> RecoverJournaledAsync(HttpsDeploymentAttempt attempt,
        string grantIdentity, HttpsDeploymentJournal journal, IReadOnlyList<string> fields,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(fields);
        if (attempt != CreateAttempt(attempt.Target, attempt.Stage, attempt.Mode, grantIdentity) ||
            !await journal.ExistsAsync(attempt, cancellationToken).ConfigureAwait(false))
        {
            throw Error("The recovered commit attempt does not match the configured destination and grant journal.");
        }

        var inspection = new DeploymentRequest.InspectTarget(attempt.Target, fields.ToArray());
        using var recovery = journal.AcquireRecovery(attempt);
        if (await journal.HasConfirmedCommitAsync(attempt, cancellationToken).ConfigureAwait(false))
        {
            return new HttpsDeploymentRecovery.AlreadyCommitted();
        }
        var removed = await journal.ReadAbortAsync(attempt, cancellationToken).ConfigureAwait(false);
        if (removed is null)
        {
            var reply = await SendAsync(new DeploymentRequest.Abort(attempt.Target, attempt.Stage),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (reply is HttpsDeploymentReply.Error rejection)
            {
                return new HttpsDeploymentRecovery.AbortRejected(rejection);
            }
            removed = ((HttpsDeploymentReply.Aborted)reply).Removed;
            await journal.RecordAbortAsync(attempt, removed.Value, CancellationToken.None).ConfigureAwait(false);
        }
        var result = await InspectAfterAbortAsync(new(this, attempt.Target, attempt.Stage, new(removed.Value)),
            inspection, cancellationToken).ConfigureAwait(false);
        if (result is HttpsDeploymentRecovery.Inspected inspected)
        {
            await journal.RecordRecoveryInspectionAsync(attempt, inspected.Target.State != "version_present",
                CancellationToken.None).ConfigureAwait(false);
        }
        return result;
    }

    internal HttpsDeploymentAttempt CreateAttempt(RegistryPath target, string stage, DeploymentMode mode, string grantIdentity)
    {
        ValidateAttemptScope(target, grantIdentity);
        if (!Enum.IsDefined(mode))
        {
            throw Error("The commit attempt must use a supported write mode.");
        }
        return new(_entryPoint, grantIdentity, target, DeploymentRequest.Opaque(stage, 128, "/stage"), mode);
    }

    private static void ValidateAttemptScope(RegistryPath target, string grantIdentity)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(grantIdentity);
        if (target.Kind != RegistryPathKind.Version || target.IsDetails ||
            grantIdentity.Length > 256 || grantIdentity.Any(char.IsControl))
        {
            throw Error("The commit attempt must identify an exact Version and bounded opaque grant identity.");
        }
    }

    internal ValueTask<IReadOnlyList<HttpsDeploymentAttempt>> FindJournaledAttemptsAsync(RegistryPath target,
        string grantIdentity, HttpsDeploymentJournal journal, int maxAttempts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ValidateAttemptScope(target, grantIdentity);
        return journal.FindAttemptsAsync(_entryPoint, grantIdentity, target, maxAttempts, cancellationToken);
    }

    internal ValueTask<HttpsDeploymentRecovery> ResumeInspectionAsync(HttpsDeploymentAbortReceipt receipt,
        IReadOnlyList<string> fields, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(fields);
        if (!ReferenceEquals(receipt.Client, this))
        {
            throw Error("Commit recovery must use the binding and destination that dispatched the abort.");
        }
        return InspectAfterAbortAsync(receipt, new DeploymentRequest.InspectTarget(receipt.Target, fields.ToArray()),
            cancellationToken);
    }

    private async ValueTask<HttpsDeploymentRecovery> InspectAfterAbortAsync(HttpsDeploymentAbortReceipt receipt,
        DeploymentRequest.InspectTarget request, CancellationToken cancellationToken)
    {
        var inspection = await SendAsync(request,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return inspection is HttpsDeploymentReply.Error invalid
            ? new HttpsDeploymentRecovery.InspectRejected(receipt.Result, invalid)
            : new HttpsDeploymentRecovery.Inspected(receipt.Result, (HttpsDeploymentReply.Inspection)inspection);
    }

    internal async ValueTask<DeploymentSynchronizationHistory> ReadJournaledMappingHistoryAsync(RegistryPath target,
        string grantIdentity, string mappingId, HttpsDeploymentJournal journal, IReadOnlyCollection<string> fields,
        bool continuityVerified, bool independentlyNew, int maxAttempts, CancellationToken cancellationToken)
    {
        ValidateAttemptScope(target, grantIdentity);
        using var recovery = journal.AcquireScope(_entryPoint, grantIdentity, target);
        return await journal.ReadMappingHistoryAsync(new(_entryPoint, grantIdentity, target, mappingId), fields,
            continuityVerified, independentlyNew, maxAttempts, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<HttpsDeploymentReview> ReviewJournaledMappingAsync(RegistryPath target,
        string grantIdentity, string mappingId, HttpsDeploymentJournal journal, DeploymentComparisonState desired,
        Func<string, JsonElement, JsonElement, bool> equivalentValue, bool continuityVerified, bool independentlyNew,
        int maxAttempts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(desired);
        ValidateAttemptScope(target, grantIdentity);
        var mapping = new HttpsDeploymentJournalMapping(_entryPoint, grantIdentity, target, mappingId);
        using var recovery = journal.AcquireScope(_entryPoint, grantIdentity, target);
        var history = await journal.ReadMappingHistoryAsync(mapping, desired.Fields.Keys.ToArray(), continuityVerified,
            independentlyNew, maxAttempts, cancellationToken).ConfigureAwait(false);
        var review = await ReviewTargetAsync(target, desired, history, equivalentValue, cancellationToken).ConfigureAwait(false);
        if (review is HttpsDeploymentReview.Observed { Decision: DeploymentSynchronizationDecision.Converged } converged)
        {
            await journal.RecordConvergenceAsync(mapping, converged.Observation, desired, history, equivalentValue, cancellationToken)
                .ConfigureAwait(false);
        }
        return review;
    }

    internal async ValueTask<HttpsDeploymentReview> ReviewTargetAsync(RegistryPath target,
        DeploymentComparisonState desired, DeploymentSynchronizationHistory history,
        Func<string, JsonElement, JsonElement, bool> equivalentValue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(equivalentValue);
        var reply = await SendAsync(new DeploymentRequest.InspectTarget(target, desired.Fields.Keys.ToArray()),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (reply is HttpsDeploymentReply.Error rejected)
        {
            return new HttpsDeploymentReview.Rejected(rejected);
        }
        var observed = (HttpsDeploymentReply.Inspection)reply;
        return new HttpsDeploymentReview.Observed(observed,
            DeploymentSynchronizationPolicy.Decide(observed, desired, history, equivalentValue));
    }

    internal async ValueTask<HttpsDeploymentPreparation> PrepareUploadAsync(RegistryPath target,
        DeploymentComparisonState desired, DeploymentSynchronizationHistory history,
        Func<string, JsonElement, JsonElement, bool> equivalentValue,
        Func<CancellationToken, ValueTask>? recheckSource = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(history);
        if (history.CommitPending)
        {
            throw Error("The previous commit attempt must be reconciled before preparing another upload.");
        }
        desired = desired with { Fields = CaptureFields(desired.Fields) };
        var review = await ReviewTargetAsync(target, desired, history, equivalentValue, cancellationToken)
            .ConfigureAwait(false);
        if (review is not HttpsDeploymentReview.Observed observed ||
            observed.Decision is not (DeploymentSynchronizationDecision.Create or DeploymentSynchronizationDecision.Replace))
        {
            return new HttpsDeploymentPreparation.NotStarted(review);
        }

        var mode = observed.Decision == DeploymentSynchronizationDecision.Create ? DeploymentMode.Create : DeploymentMode.Replace;
        if (mode == DeploymentMode.Replace && RequiresOmittedFieldRemoval(desired.Fields, observed.Observation))
        {
            return new HttpsDeploymentPreparation.NotStarted(observed with { Decision = DeploymentSynchronizationDecision.Review });
        }
        if (recheckSource is not null) { await recheckSource(cancellationToken).ConfigureAwait(false); }
        var reply = await SendAsync(new DeploymentRequest.Begin(observed.Observation.Target, mode, desired.Descriptor),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return reply is HttpsDeploymentReply.Stage stage
            ? new HttpsDeploymentPreparation.Started(stage)
            : new HttpsDeploymentPreparation.Rejected((HttpsDeploymentReply.Error)reply);
    }

    // The stream starts at byte zero, including when a stage already has a partial upload.
    // An offset does not prove which bytes the receiver retained; commit still verifies its digest.
    internal async ValueTask<HttpsDeploymentUpload> UploadAsync(HttpsDeploymentReply.Stage stage, Stream? document,
        Func<CancellationToken, ValueTask>? recheckSource = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stage);
        cancellationToken.ThrowIfCancellationRequested();
        var limits = Volatile.Read(ref _confirmed) ??
            throw Error("The destination must confirm its deployment profile and limits before upload.");
        var descriptor = stage.Descriptor;
        if (descriptor is null)
        {
            if (document is not null || stage.NextOffset != 0)
            {
                throw Error("A metadata-only stage does not accept a Document.");
            }
            return new HttpsDeploymentUpload.Complete(this, stage);
        }
        if (document is null || !document.CanRead || stage.NextOffset > descriptor.Size ||
            descriptor.Size > limits.MaxDocumentBytes || stage.MaxChunkBytes == 0)
        {
            throw Error("Upload requires a readable stream and a stage within the confirmed limits.");
        }

        var chunkLimit = (int)Math.Min(Math.Min(stage.MaxChunkBytes, limits.MaxChunkBytes), (ulong)_maxChunkBytes);
        if (_mqtt is { } transport && stage.NextOffset < descriptor.Size)
        {
            var maxControl = (int)Math.Min((ulong)_controlLimits.MaxBytes, limits.MaxControlBytes);
            var payloadLimit = transport.Session.DeploymentRequestPayloadLimit(transport.RequestTopic, maxControl);
            chunkLimit = Math.Min(chunkLimit, MqttDeploymentRequest.AppendCapacity(stage.Id, descriptor.Size - 1, payloadLimit));
            if (chunkLimit == 0)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "An MQTT deployment chunk cannot fit the control and packet limits.");
            }
        }
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(chunkLimit, 64 * 1024));
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            ulong offset = 0;
            while (offset < descriptor.Size)
            {
                var untilBoundary = offset < stage.NextOffset ? stage.NextOffset : descriptor.Size;
                var length = (int)Math.Min((ulong)Math.Min(buffer.Length, chunkLimit), untilBoundary - offset);
                var count = await document.ReadAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    throw Error("The source document ended before its declared length.");
                }
                digest.AppendData(buffer.AsSpan(0, count));
                if (offset >= stage.NextOffset)
                {
                    if (recheckSource is not null) { await recheckSource(cancellationToken).ConfigureAwait(false); }
                    var reply = await SendAsync(new DeploymentRequest.Append(stage.Id, offset, buffer.AsMemory(0, count)),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (reply is HttpsDeploymentReply.Error rejection)
                    {
                        return new HttpsDeploymentUpload.Rejected(rejection);
                    }
                }
                offset += (ulong)count;
            }
            if (await document.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
            {
                throw Error("The source document exceeds its declared length.");
            }
            var actual = "sha256:" + Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, descriptor.Digest, StringComparison.Ordinal))
            {
                throw Error("The source document does not match the staged digest.");
            }
            return new HttpsDeploymentUpload.Complete(this, stage with { NextOffset = offset });
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal async ValueTask<HttpsDeploymentCommit> CommitUploadedJournaledAsync(HttpsDeploymentUpload.Complete upload,
        DeploymentComparisonState desired, DeploymentSynchronizationHistory history,
        Func<string, JsonElement, JsonElement, bool> equivalentValue, string grantIdentity,
        HttpsDeploymentJournal journal, Func<CancellationToken, ValueTask>? recheckSource = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(upload);
        cancellationToken.ThrowIfCancellationRequested();
        var stage = upload.Stage;
        var attempt = CreateAttempt(stage.Target, stage.Id, stage.Mode, grantIdentity);
        using var recovery = journal.AcquireRecovery(attempt);
        if (await journal.HasStageAttemptAsync(attempt, cancellationToken).ConfigureAwait(false))
        {
            throw Error("The journal already contains a commit attempt for this stage. Use recovery instead.");
        }
        var priorAttempts = await journal.FindAttemptsAsync(attempt.Destination, attempt.GrantIdentity, attempt.Target,
            maxAttempts: 1024, cancellationToken).ConfigureAwait(false);
        foreach (var prior in priorAttempts)
        {
            var priorCommitted = await journal.HasConfirmedCommitAsync(prior, cancellationToken).ConfigureAwait(false);
            if (!priorCommitted &&
                !await journal.HasRecoveryInspectionAsync(prior, cancellationToken).ConfigureAwait(false))
            {
                throw Error("The journal contains an unresolved commit attempt for this target. Use recovery instead.");
            }
            if (stage.Mode == DeploymentMode.Create &&
                (priorCommitted || prior.Mode != DeploymentMode.Create ||
                 await journal.ReadAbortAsync(prior, cancellationToken).ConfigureAwait(false) != true ||
                 await journal.ObservedPresentDuringRecoveryAsync(prior, cancellationToken).ConfigureAwait(false)))
            {
                throw Error("The target has prior deployment history that does not establish a safe first create.");
            }
        }
        var result = await CommitUploadedAsync(upload, desired, history, equivalentValue,
            (_, _, token) => journal.RecordAttemptAsync(attempt, token), recheckSource, cancellationToken).ConfigureAwait(false);
        if (result is HttpsDeploymentCommit.Sent { Reply: HttpsDeploymentReply.Committed } confirmed)
        {
            try { await journal.RecordConfirmedCommitAsync(attempt, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The caller received the actual commit result; local bookkeeping must not reclassify it.
                return confirmed with { JournalFailure = exception };
            }
        }
        return result;
    }

    // The journal callback must durably retain the attempt before returning. Receiving a commit reply
    // does not establish a baseline: that requires a separate authorized inspection.
    internal async ValueTask<HttpsDeploymentCommit> CommitUploadedAsync(HttpsDeploymentUpload.Complete upload,
        DeploymentComparisonState desired, DeploymentSynchronizationHistory history,
        Func<string, JsonElement, JsonElement, bool> equivalentValue,
        Func<HttpsDeploymentReply.Stage, JsonElement, CancellationToken, ValueTask> retainAttempt,
        Func<CancellationToken, ValueTask>? recheckSource = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(equivalentValue);
        ArgumentNullException.ThrowIfNull(retainAttempt);
        var stage = upload.Stage;
        if (!ReferenceEquals(upload.Client, this) || history.CommitPending || stage.Descriptor != desired.Descriptor ||
            stage.NextOffset != (stage.Descriptor?.Size ?? 0))
        {
            throw Error("Commit requires a complete matching upload and no unresolved prior attempt.");
        }
        if (upload.HasAttempt)
        {
            throw Error("This completed upload already has a commit attempt. Reconcile it before starting another.");
        }

        var fields = CaptureFields(desired.Fields);
        var review = await ReviewTargetAsync(stage.Target, desired with { Fields = fields }, history,
            equivalentValue, cancellationToken).ConfigureAwait(false);
        if (review is not HttpsDeploymentReview.Observed observed)
        {
            return new HttpsDeploymentCommit.NotSent(review);
        }
        var needed = stage.Mode == DeploymentMode.Create
            ? DeploymentSynchronizationDecision.Create : DeploymentSynchronizationDecision.Replace;
        if (observed.Decision != needed || observed.Observation.Token is not { } token)
        {
            return new HttpsDeploymentCommit.NotSent(review);
        }
        if (stage.Mode == DeploymentMode.Replace && RequiresOmittedFieldRemoval(fields, observed.Observation))
        {
            // Omission preserves a field on replace; it cannot express the requested removal.
            return new HttpsDeploymentCommit.NotSent(observed with { Decision = DeploymentSynchronizationDecision.Review });
        }

        var metadata = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            foreach (var (name, value) in fields)
            {
                if (value.ValueKind == JsonValueKind.Undefined) { continue; }
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }, _controlLimits);
        var commit = new DeploymentRequest.Commit(stage.Id, token, metadata.RootElement);
        if (!upload.TryClaimDispatch())
        {
            throw Error("This completed upload already has a commit attempt. Reconcile it before starting another.");
        }
        return new HttpsDeploymentCommit.Sent(await SendCoreAsync(commit, stage, BeforeDispatchAsync,
            cancellationToken).ConfigureAwait(false));

        async ValueTask BeforeDispatchAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (recheckSource is not null)
            {
                await recheckSource(token).AsTask().WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            await retainAttempt(stage, metadata.RootElement, token).AsTask().WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }

    private static Dictionary<string, JsonElement> CaptureFields(IReadOnlyDictionary<string, JsonElement> fields) =>
        fields.ToDictionary(static item => item.Key, static item =>
            item.Value.ValueKind == JsonValueKind.Undefined ? default : item.Value.Clone(), StringComparer.Ordinal);

    private static bool RequiresOmittedFieldRemoval(IReadOnlyDictionary<string, JsonElement> fields,
        HttpsDeploymentReply.Inspection observation) =>
        observation.Fields is { } current && fields.Any(item => item.Value.ValueKind == JsonValueKind.Undefined &&
            current.TryGetValue(item.Key, out var state) && state.GetProperty("present").GetBoolean());

    private HttpRequestMessage BuildRequest(DeploymentRequest operation, RegistryJsonLimits limit,
        HttpsDeploymentReply.Limits? confirmed)
    {
        HttpContent? content;
        string suffix;
        if (operation is DeploymentRequest.Limits)
        {
            suffix = "/limits";
            content = null;
        }
        else if (operation is DeploymentRequest.Append append)
        {
            var stage = DeploymentRequest.Opaque(append.Stage, 128, "/stage");
            if (append.Data.IsEmpty || append.Data.Length > _maxChunkBytes ||
                (ulong)append.Data.Length > confirmed!.MaxChunkBytes)
            {
                throw Error("The raw append chunk is empty or exceeds the confirmed chunk limit.");
            }
            suffix = $"/stages/{stage}/chunks?offset={append.Offset.ToString(CultureInfo.InvariantCulture)}";
            content = new ReadOnlyMemoryContent(append.Data);
            content.Headers.ContentType = new("application/octet-stream");
        }
        else
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                var (route, name, stage) = WriteControl(operation, writer);
                suffix = route;
                writer.WriteEndObject();
                writer.Flush();
                DeploymentRequest.DecodeHttpsControl(name, buffer.GetBuffer().AsSpan(0, (int)buffer.Length), limit, stage);
            }
            if (operation is DeploymentRequest.Begin { Descriptor: { } descriptor } &&
                descriptor.Size > confirmed!.MaxDocumentBytes)
            {
                throw Error("The document exceeds the confirmed destination limit.");
            }
            content = new ByteArrayContent(buffer.ToArray());
            content.Headers.ContentType = new("application/json");
        }

        var message = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, _entryPoint + suffix)
        {
            Content = content
        };
        message.Headers.Authorization = _authorization;
        message.Headers.Accept.Add(new("application/json"));
        message.Headers.CacheControl = new() { NoStore = true };
        return message;
    }

    private static (string Route, string Operation, string? Stage) WriteControl(DeploymentRequest operation, Utf8JsonWriter writer)
    {
        var name = DeploymentRequest.WriteArguments(operation, writer, mqtt: false);
        return operation switch
        {
            DeploymentRequest.InspectTarget => ("/inspect-target", name, null),
            DeploymentRequest.Begin => ("/stages", name, null),
            DeploymentRequest.InspectStage => ("/inspect-stage", name, null),
            DeploymentRequest.Commit commit => ($"/stages/{DeploymentRequest.Opaque(commit.Stage, 128, "/stage")}/commit", name, commit.Stage),
            DeploymentRequest.Abort abort => ($"/stages/{DeploymentRequest.Opaque(abort.Stage, 128, "/stage")}/abort", name, abort.Stage),
            _ => throw Error("Unsupported HTTPS deployment operation.")
        };
    }

    private static RegistryException Error(string message) => new(new("invalid_deployment_exchange", "", message));

    public void Dispose()
    {
        _client?.Dispose();
        _mqtt?.Connection.Dispose();
    }
}
