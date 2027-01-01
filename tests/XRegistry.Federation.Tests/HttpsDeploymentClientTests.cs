// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class HttpsDeploymentClientTests
{
    [Test]
    [Arguments(null, "/descriptor/digest")]
    [Arguments("SHA256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "/descriptor/digest")]
    [Arguments("sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "/descriptor/contenttype")]
    public async Task CapturedDeploymentMappingRejectsAnInvalidDescriptorBeforeUsingAnySource(string? digest, string path)
    {
        var descriptor = new DeploymentDescriptor(0, digest!, "text/plain; profile=one; PROFILE=two");
        var failure = await Assert.That(() => HttpsDeploymentMapping.FromCapturedVersion("invalid", s_target, s_target,
            new Dictionary<string, System.Text.Json.JsonElement>(), descriptor,
            _ => throw new InvalidOperationException("The source document must not be opened."),
            _ => throw new InvalidOperationException("The source authorization must not be requested.")))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_request");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task CapturedDeploymentDisposesDocumentReturnedAfterCancellation()
    {
        var opening = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mapping = HttpsDeploymentMapping.FromCapturedVersion("cancel-open", s_target, s_target,
            new Dictionary<string, System.Text.Json.JsonElement>(),
            new DeploymentDescriptor(0, "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", null),
            _ => new(opening.Task), static _ => ValueTask.FromResult(true));
        using var cancellation = new CancellationTokenSource();
        using var document = new MemoryStream();
        var pending = mapping.Item.OpenSourceDocument!(cancellation.Token).AsTask();
        cancellation.Cancel();
        opening.SetResult(document);
        await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
        await Assert.That(document.CanRead).IsFalse();
    }

    [Test]
    public async Task CapturedDeploymentDoesNotOpenDocumentAfterRedistributionWaitIsCancelled()
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opens = 0;
        var mapping = HttpsDeploymentMapping.FromCapturedVersion("cancel-source", s_target, s_target,
            new Dictionary<string, System.Text.Json.JsonElement>(),
            new DeploymentDescriptor(0, "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", null),
            _ => { opens++; return ValueTask.FromResult<Stream>(new MemoryStream()); },
            _ => new(decision.Task));
        using var cancellation = new CancellationTokenSource();
        var pending = mapping.Item.OpenSourceDocument!(cancellation.Token).AsTask();
        try
        {
            cancellation.Cancel();
            await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
        }
        finally
        {
            decision.TrySetResult(true);
        }
        await Assert.That(opens).IsEqualTo(0);
    }

    private const string Target = "/groups/g/resources/r/versions/v1";
    private const string LimitsJson = """
        {"profile":"https-deploy/1","maxDocumentBytes":"2048","maxChunkBytes":"64","maxControlBytes":"1024",
         "maxStageBytes":"8192","maxStages":2,"stageLifetimeSeconds":90,"maxPreconditionAgeSeconds":20}
        """;
    private static readonly RegistryPath s_target = RegistryPath.Parse(Target);
    private static readonly DeploymentRequest.Commit s_commit = (DeploymentRequest.Commit)DeploymentRequest.DecodeHttpsControl(
        "commit", """{"token":"abc","metadata":{}}"""u8, new(), "stage");
    private static readonly HttpsDeploymentReply.Stage s_stage =
        new("stage", s_target, DeploymentMode.Create, null, 0, 64, DateTimeOffset.UnixEpoch);

    [Test]
    [Arguments("http://example.test/deployment")]
    [Arguments("https://user@example.test/deployment")]
    [Arguments("https://@example.test/deployment")]
    [Arguments("https://example.test/deployment?")]
    [Arguments("https://example.test/deployment#")]
    public async Task ConfiguredDeploymentBaseRejectsInvalidComponentsBeforeDispatch(string endpoint)
    {
        var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        await Assert.That(() => new HttpsDeploymentClient(new Uri(endpoint), null, new(), 128, TimeSpan.FromSeconds(10), http))
            .Throws<ArgumentException>();
        await Assert.That(handler.Requests).IsEmpty();
    }

    [Test]
    public async Task TransientInspectionIsRetryableWithoutBeginningAnUpload()
    {
        var directory = Directory.CreateTempSubdirectory("deployment-retryable-");
        try
        {
            var handler = new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Reply(HttpStatusCode.ServiceUnavailable, """{"error":{"code":"unavailable"}}"""));
            using var runner = new HttpsDeploymentSender(() => Client(handler), directory.FullName, "grant",
                static (_, _, _) => false);
            var mapping = HttpsDeploymentMapping.FromCapturedVersion("one", s_target, s_target,
                new Dictionary<string, System.Text.Json.JsonElement>(), null, null, _ => ValueTask.FromResult(true), true, true);
            var item = (await runner.RunAsync([mapping])).Items.Single();
            await Assert.That(item.Status).IsEqualTo(HttpsDeploymentSyncStatus.Retryable);
            await Assert.That(item.RejectionCode).IsEqualTo("unavailable");
            await Assert.That(item.Write).IsNull();
            await Assert.That(handler.Requests.Count).IsEqualTo(2);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public async Task NativeCommitRechecksSourceAtDispatchBeforeRetainingAttempt()
    {
        var allowed = true;
        var retained = 0;
        var dispatched = 0;
        using var client = new HttpsDeploymentClient("native:test", CallAsync, new(), 64, TimeSpan.FromSeconds(10));
        await client.SendAsync(new DeploymentRequest.Limits());
        var upload = (HttpsDeploymentUpload.Complete)await client.UploadAsync(s_stage, document: null);
        var failure = await Assert.That(async () => await client.CommitUploadedAsync(upload,
            new(null, new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)),
            new(DeploymentMappingContinuity.New), static (_, _, _) => false,
            (_, _, _) => { retained++; return ValueTask.CompletedTask; },
            _ => allowed ? ValueTask.CompletedTask : throw new FederationException(FederationErrorCode.PolicyDenied, "Source revoked.")))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(retained).IsEqualTo(0);
        await Assert.That(dispatched).IsEqualTo(0);

        async ValueTask<HttpsDeploymentReply> CallAsync(DeploymentRequest request, RegistryJsonLimits _, int _chunkBytes,
            HttpsDeploymentReply.Stage? _stage, Func<CancellationToken, ValueTask>? beforeCommit, CancellationToken token)
        {
            switch (request)
            {
                case DeploymentRequest.Limits:
                    return new HttpsDeploymentReply.Limits(2048, 64, 1024, 8192, 2, 90, 20);
                case DeploymentRequest.InspectTarget:
                    return new HttpsDeploymentReply.Inspection(s_target, "resource_absent", DeploymentMode.Create,
                        [], [], null, null, false, "abc", null, null);
                case DeploymentRequest.Commit:
                    allowed = false;
                    await beforeCommit!(token);
                    dispatched++;
                    return new HttpsDeploymentReply.Error("policy_denied", null, null, null);
                default:
                    throw new InvalidOperationException("Unexpected deployment operation.");
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CanceledPreDispatchCallbackCannotSendAnHttpsCommit(bool waitForJournal)
    {
        var handler = new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.OK, $$$"""
                {"target":"{{{Target}}}","state":"resource_absent","mode":"create","readableFields":[],"writableFields":[],
                 "token":"abc","expires":"2026-11-26T14:00:00Z","stateMarker":"absent"}
                """));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var upload = (HttpsDeploymentUpload.Complete)await client.UploadAsync(s_stage, document: null);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retained = 0;
        var commit = client.CommitUploadedAsync(upload,
            new(null, new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)), new(DeploymentMappingContinuity.New),
            static (_, _, _) => false,
            (_, _, _) =>
            {
                retained++;
                return waitForJournal ? Wait() : ValueTask.CompletedTask;
            }, _ => waitForJournal ? ValueTask.CompletedTask : Wait(), cancellation.Token).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            await Assert.That(async () => await commit.WaitAsync(TimeSpan.FromSeconds(2))).Throws<OperationCanceledException>();
        }
        finally
        {
            pending.TrySetResult();
        }
        await Assert.That(commit.IsCanceled).IsTrue();
        await Assert.That(retained).IsEqualTo(waitForJournal ? 1 : 0);
        await Assert.That(handler.Requests.Select(static item => item.Path).SequenceEqual(
            ["/deployment/v1/plant/limits", "/deployment/v1/plant/inspect-target"])).IsTrue();

        ValueTask Wait()
        {
            entered.TrySetResult();
            return new(pending.Task);
        }
    }

    [Test]
    [Arguments(307, """{"error":{"code":"not_found"}}""")]
    [Arguments(201, """{"outcome":"created","epoch":"not-an-epoch"}""")]
    public async Task UnusableDispatchedCommitNeverRetriesOrFollowsRedirect(int status, string body)
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ =>
            {
                var response = Reply((HttpStatusCode)status, body);
                response.Headers.Location = new Uri("https://other.example.test/steal");
                return response;
            });
        using var client = Client(handler);
        var missingLimits = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
            .Throws<RegistryException>();
        await Assert.That(missingLimits!.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
        await Assert.That(handler.Requests).IsEmpty();

        await client.SendAsync(new DeploymentRequest.Limits());
        var failure = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
            .Throws<DeploymentCommitIndeterminateException>();
        await Assert.That(failure!.Stage).IsEqualTo("stage");
        await Assert.That(failure.Target.ToXid()).IsEqualTo(Target);
        await Assert.That(handler.Requests.Select(static item => item.Path).SequenceEqual(
            ["/deployment/v1/plant/limits", "/deployment/v1/plant/stages/stage/commit"])).IsTrue();
        await Assert.That(handler.Requests.All(static item => item.Authorization == "Bearer scoped")).IsTrue();
        await Assert.That(handler.Requests[1].Body).IsEqualTo("""{"token":"abc","metadata":{}}""");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task RangeMarkedDeploymentReplyCannotConfirmLimitsOrCommit(bool commit, bool partialStatus)
    {
        var partial = Reply(partialStatus ? HttpStatusCode.PartialContent : commit ? HttpStatusCode.Created : HttpStatusCode.OK, commit
            ? $$"""{"outcome":"created","target":"{{Target}}","epoch":"2","descriptor":null}"""
            : LimitsJson);
        if (!partialStatus) { partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 9, 100); }
        var handler = commit
            ? new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson), _ => partial)
            : new ScriptedHandler(_ => partial);
        using var client = Client(handler);
        if (commit)
        {
            await client.SendAsync(new DeploymentRequest.Limits());
            var failure = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
                .Throws<DeploymentCommitIndeterminateException>();
            await Assert.That(failure!.Stage).IsEqualTo("stage");
            await Assert.That(failure.InnerException?.Message).Contains("byte-range");
            await Assert.That(handler.Requests.Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await client.SendAsync(new DeploymentRequest.Limits()))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
            await Assert.That(failure.Message).Contains("byte-range");
            await Assert.That(handler.Requests.Count).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedResponseContentTypeCannotConfirmLimitsOrCommit(bool commit)
    {
        var handler = commit
            ? new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson), _ => RepeatContentType(
                HttpStatusCode.Created, $$"""{"outcome":"created","target":"{{Target}}","epoch":"2","descriptor":null}"""))
            : new ScriptedHandler(_ => RepeatContentType(HttpStatusCode.OK, LimitsJson));
        using var client = Client(handler);
        if (commit)
        {
            await client.SendAsync(new DeploymentRequest.Limits());
            var failure = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
                .Throws<DeploymentCommitIndeterminateException>();
            await Assert.That(failure!.Stage).IsEqualTo("stage");
            await Assert.That(failure.InnerException?.Message).Contains("Content-Type");
            await Assert.That(handler.Requests.Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await client.SendAsync(new DeploymentRequest.Limits()))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
            await Assert.That(failure.Message).Contains("Content-Type");
            await Assert.That(handler.Requests.Count).IsEqualTo(1);
        }

        static HttpResponseMessage RepeatContentType(HttpStatusCode status, string body)
        {
            var response = Reply(status, body);
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            return response;
        }
    }

    [Test]
    [Arguments(false, "application/json; charset=utf-8; CHARSET=utf-16", true)]
    [Arguments(false, "application/json; charset=\"utf-8", true)]
    [Arguments(false, "application/json", false)]
    [Arguments(true, "application/json; charset=utf-8; CHARSET=utf-16", true)]
    [Arguments(true, "application/json", false)]
    public async Task InvalidResponseHeadersStopBodyReadsWithoutConfirmingLimitsOrCommit(
        bool commit, string contentType, bool noStore)
    {
        using var rejected = new HttpResponseMessage(commit ? HttpStatusCode.Created : HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnreadableReplyStream())
        };
        rejected.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        if (noStore) { rejected.Headers.TryAddWithoutValidation("Cache-Control", "no-store"); }
        var handler = commit
            ? new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson), _ => rejected)
            : new ScriptedHandler(_ => rejected);
        using var client = Client(handler);
        if (commit)
        {
            await client.SendAsync(new DeploymentRequest.Limits());
            var failure = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
                .Throws<DeploymentCommitIndeterminateException>();
            await Assert.That((failure!.InnerException as RegistryException)?.Diagnostic.Code)
                .IsEqualTo("invalid_deployment_reply");
        }
        else
        {
            var failure = await Assert.That(async () => await client.SendAsync(new DeploymentRequest.Limits()))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
        }
        await Assert.That(handler.Requests.Count).IsEqualTo(commit ? 2 : 1);
    }

    [Test]
    [Arguments(false, "", false)]
    [Arguments(false, "identity,", false)]
    [Arguments(false, "identity", true)]
    [Arguments(true, ", identity", false)]
    [Arguments(true, "gzip", false)]
    public async Task InvalidResponseContentCodingStopsBodyReadsWithoutConfirmingLimitsOrCommit(
        bool commit, string coding, bool repeated)
    {
        using var rejected = new HttpResponseMessage(commit ? HttpStatusCode.Created : HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnreadableReplyStream())
        };
        rejected.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        rejected.Content.Headers.TryAddWithoutValidation("Content-Encoding",
            repeated ? [coding, "identity"] : new[] { coding });
        rejected.Headers.TryAddWithoutValidation("Cache-Control", "no-store");
        var handler = commit
            ? new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson), _ => rejected)
            : new ScriptedHandler(_ => rejected);
        using var client = Client(handler);
        RegistryException? problem;
        if (commit)
        {
            await client.SendAsync(new DeploymentRequest.Limits());
            var failure = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
                .Throws<DeploymentCommitIndeterminateException>();
            problem = failure?.InnerException as RegistryException;
        }
        else
        {
            problem = await Assert.That(async () => await client.SendAsync(new DeploymentRequest.Limits()))
                .Throws<RegistryException>();
        }
        await Assert.That(problem?.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
        await Assert.That(problem!.Message).Contains("Content-Encoding");
        await Assert.That(handler.Requests.Count).IsEqualTo(commit ? 2 : 1);
    }

    [Test]
    public async Task ExplicitIdentityCodingCanConfirmDeploymentLimits()
    {
        var handler = new ScriptedHandler(_ =>
        {
            var response = Reply(HttpStatusCode.OK, LimitsJson);
            response.Content.Headers.TryAddWithoutValidation("Content-Encoding", " IdEnTiTy ");
            return response;
        });
        using var client = Client(handler);
        await Assert.That(await client.SendAsync(new DeploymentRequest.Limits())).IsTypeOf<HttpsDeploymentReply.Limits>();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AConfirmedChunkBoundRejectsAnOversizedRequestBeforeDispatch()
    {
        var handler = new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var request = new DeploymentRequest.Append("stage", 0, new byte[65]);
        var error = await Assert.That(async () => await client.SendAsync(request)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResumedUploadRechecksTheEntireSourceWithoutResendingTheAcceptedPrefix(bool corruptPrefix)
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.OK, """{"nextOffset":"4"}"""),
            _ => Reply(HttpStatusCode.OK, """{"nextOffset":"5"}"""));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var digest = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abcde"u8)).ToLowerInvariant();
        var partial = s_stage with { Descriptor = new(5, digest, "text/plain"), NextOffset = 2, MaxChunkBytes = 2 };
        using var stream = new MemoryStream(corruptPrefix ? "XXcde"u8.ToArray() : "abcde"u8.ToArray());
        if (corruptPrefix)
        {
            var failure = await Assert.That(async () => await client.UploadAsync(partial, stream)).Throws<RegistryException>();
            await Assert.That(failure!.Message).Contains("does not match the staged digest");
        }
        else
        {
            var complete = (HttpsDeploymentUpload.Complete)await client.UploadAsync(partial, stream);
            await Assert.That(complete.Stage.NextOffset).IsEqualTo(5UL);
        }
        await Assert.That(handler.Requests.Skip(1).Select(static item => item.Path).SequenceEqual(
            ["/deployment/v1/plant/stages/stage/chunks?offset=2", "/deployment/v1/plant/stages/stage/chunks?offset=4"])).IsTrue();
        await Assert.That(handler.Requests.Skip(1).Select(static item => item.Body).SequenceEqual(["cd", "e"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UploadedCommitUsesFreshInspectionAndNeverDispatchesWithoutJournal(bool journalFails)
    {
        var retained = false;
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.OK, $$"""
                {"target":"{{Target}}","state":"version_absent","mode":"create","readableFields":["name"],"writableFields":["name"],
                 "token":"fresh","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                """),
            _ => retained
                ? Reply(HttpStatusCode.Created, $$"""{"outcome":"created","target":"{{Target}}","epoch":"2","descriptor":null}""")
                : throw new InvalidOperationException("The attempted commit must be recorded before dispatch."));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var desired = new DeploymentComparisonState(null,
            new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
            {
                ["name"] = RegistryJson.Parse("\"desired\"").RootElement
            });
        var history = new DeploymentSynchronizationHistory(DeploymentMappingContinuity.New);
        var uploaded = (HttpsDeploymentUpload.Complete)await client.UploadAsync(s_stage, document: null);
        ValueTask<HttpsDeploymentCommit> Send() => client.CommitUploadedAsync(uploaded, desired, history,
            static (_, left, right) => left.GetString() == right.GetString(),
            (stage, metadata, _) =>
            {
                if (journalFails) { throw new IOException("The attempt journal is unavailable."); }
                retained = stage.Id == "stage" && metadata.GetProperty("name").GetString() == "desired";
                return ValueTask.CompletedTask;
            });
        if (journalFails)
        {
            await Assert.That(async () => await Send()).Throws<IOException>();
            await Assert.That(handler.Requests.Count).IsEqualTo(2);
        }
        else
        {
            var result = (HttpsDeploymentCommit.Sent)await Send();
            await Assert.That(result.Reply is HttpsDeploymentReply.Committed).IsTrue();
            await Assert.That(handler.Requests[2].Body).IsEqualTo("""{"token":"fresh","metadata":{"name":"desired"}}""");
        }
        await Assert.That(handler.Requests[1].Path).IsEqualTo("/deployment/v1/plant/inspect-target");
    }

    [Test]
    [Arguments(null)]
    [Arguments("integrity_error")]
    [Arguments("validation_error")]
    public async Task FailedCommitCannotBeDispatchedAgainUsingTheSameCompletedUpload(string? definitiveError)
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.OK, $$"""
                {"target":"{{Target}}","state":"version_absent","mode":"create","readableFields":[],"writableFields":[],
                 "token":"fresh","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                """),
            _ => definitiveError is null ? throw new HttpRequestException("Commit response lost.") :
                Reply(HttpStatusCode.UnprocessableEntity, $$$"""{"error":{"code":"{{{definitiveError}}}"}}"""));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var upload = (HttpsDeploymentUpload.Complete)await client.UploadAsync(s_stage, document: null);
        var desired = new DeploymentComparisonState(null,
            new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal));
        var history = new DeploymentSynchronizationHistory(DeploymentMappingContinuity.New);
        var attempts = 0;
        ValueTask<HttpsDeploymentCommit> Commit() => client.CommitUploadedAsync(upload, desired, history,
            static (_, _, _) => false, (_, _, _) =>
            {
                attempts++;
                return ValueTask.CompletedTask;
            });

        if (definitiveError is null)
        {
            await Assert.That(async () => await Commit()).Throws<DeploymentCommitIndeterminateException>();
        }
        else
        {
            var sent = (HttpsDeploymentCommit.Sent)await Commit();
            await Assert.That((sent.Reply as HttpsDeploymentReply.Error)?.Code).IsEqualTo(definitiveError);
        }
        var retry = await Assert.That(async () => await Commit()).Throws<RegistryException>();
        await Assert.That(retry!.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
        await Assert.That(attempts).IsEqualTo(1);
        await Assert.That(handler.Requests.Count).IsEqualTo(3);
    }

    [Test]
    public async Task PostUploadInspectionNeverSwitchesAStageFromCreateToReplace()
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.OK, $$"""
                {"target":"{{Target}}","state":"version_present","mode":"replace","readableFields":[],"writableFields":[],
                 "fields":{},"descriptor":null,"token":"fresh","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                """));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var uploaded = (HttpsDeploymentUpload.Complete)await client.UploadAsync(s_stage, document: null);
        var review = (HttpsDeploymentCommit.NotSent)await client.CommitUploadedAsync(uploaded,
            new(null, new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)),
            new(DeploymentMappingContinuity.New), static (_, _, _) => false,
            static (_, _, _) => throw new InvalidOperationException("No attempt should be recorded."));
        await Assert.That(((HttpsDeploymentReview.Observed)review.Review).Decision.ToString()).IsEqualTo("Converged");
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task TargetReviewRequestsTheSelectedFieldsAndDoesNotUploadWhenAFieldCannotBeWritten()
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.OK, $$$"""
                {"target":"{{{Target}}}","state":"version_present","mode":null,"readableFields":["name"],"writableFields":[],
                 "fields":{"name":{"present":true,"value":"desired"}},"descriptor":null}
                """));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var desired = new DeploymentComparisonState(null,
            new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
            {
                ["name"] = RegistryJson.Parse("\"desired\"").RootElement
            });
        var result = (HttpsDeploymentReview.Observed)await client.ReviewTargetAsync(s_target, desired,
            new(DeploymentMappingContinuity.Uncertain), static (_, left, right) => left.GetString() == right.GetString());
        await Assert.That(result.Decision.ToString()).IsEqualTo("Blocked");
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
        await Assert.That(handler.Requests[1].Body).IsEqualTo($$"""{"target":"{{Target}}","fields":["name"]}""");
    }

    [Test]
    public async Task JournaledReviewRequiresCurrentConvergenceAndDoesNotReuseAnUntrustedOrMismatchedBaseline()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-mapping-");
        try
        {
            const string grant = "grant";
            const string mapping = "mapping";
            const string prior = """
                {"state":"version_present","mode":"replace","readableFields":["name"],"writableFields":["name"],
                 "fields":{"name":{"present":true,"value":"observed"}},"descriptor":null,
                 "token":"fresh","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                """;
            static HttpResponseMessage Inspection() =>
                Reply(HttpStatusCode.OK, "{\"target\":\"" + Target + "\"," + prior[1..]);
            var handler = new ScriptedHandler(
                _ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Inspection(), _ => Inspection(), _ => Inspection(), _ => Inspection(), _ => Inspection(), _ => Inspection());
            using var client = Client(handler);
            _ = await client.SendAsync(new DeploymentRequest.Limits());
            var journal = new HttpsDeploymentJournal(directory.FullName);
            var attempt = client.CreateAttempt(s_target, "confirmed", DeploymentMode.Create, grant);
            await journal.RecordAttemptAsync(attempt, CancellationToken.None);
            await journal.RecordConfirmedCommitAsync(attempt, CancellationToken.None);

            var observed = new DeploymentComparisonState(null,
                new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
                {
                    ["name"] = RegistryJson.Parse("\"OBSERVED\"").RootElement
                });
            var desired = observed with
            {
                Fields = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
                {
                    ["name"] = RegistryJson.Parse("\"updated\"").RootElement
                }
            };
            async ValueTask<DeploymentSynchronizationDecision> Review(DeploymentComparisonState candidate,
                bool trusted = true, string id = mapping)
            {
                var result = (HttpsDeploymentReview.Observed)await client.ReviewJournaledMappingAsync(s_target, grant, id,
                    journal, candidate, static (_, left, right) => string.Equals(left.GetString(), right.GetString(),
                        StringComparison.OrdinalIgnoreCase), continuityVerified: trusted, independentlyNew: false, maxAttempts: 8);
                return result.Decision;
            }
            await Assert.That(await Review(desired)).IsEqualTo(DeploymentSynchronizationDecision.Review);
            await Assert.That(await Review(observed)).IsEqualTo(DeploymentSynchronizationDecision.Converged);
            journal = new HttpsDeploymentJournal(directory.FullName);
            await Assert.That(await Review(desired)).IsEqualTo(DeploymentSynchronizationDecision.Replace);
            await Assert.That(await Review(desired, trusted: false)).IsEqualTo(DeploymentSynchronizationDecision.Review);
            await Assert.That(await Review(desired, id: "another-mapping")).IsEqualTo(DeploymentSynchronizationDecision.Review);
            var pending = client.CreateAttempt(s_target, "unresolved", DeploymentMode.Replace, grant);
            await journal.RecordAttemptAsync(pending, CancellationToken.None);
            await Assert.That(await Review(observed)).IsEqualTo(DeploymentSynchronizationDecision.Unresolved);
            var stored = await journal.ReadMappingHistoryAsync(new(attempt.Destination, grant, s_target, mapping), ["name"],
                continuityVerified: true, independentlyNew: false, 8, CancellationToken.None);
            await Assert.That(stored.VerifiedBaseline!.Fields["name"].GetString()).IsEqualTo("observed");
            var differentFields = await journal.ReadMappingHistoryAsync(new(attempt.Destination, grant, s_target, mapping), ["description"],
                continuityVerified: true, independentlyNew: false, 8, CancellationToken.None);
            await Assert.That(differentFields.VerifiedBaseline).IsNull();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments("timestamp", "2026-11-26T13:00:00.125Z", true, HttpsDeploymentSyncStatus.Converged)]
    [Arguments("timestamp", "2026-11-26T13:00:00.126Z", true, HttpsDeploymentSyncStatus.Review)]
    [Arguments("string", "2026-11-26T13:00:00.125Z", true, HttpsDeploymentSyncStatus.Review)]
    [Arguments("timestamp", "2026-11-26T13:00:00.125Z", false, HttpsDeploymentSyncStatus.Blocked)]
    public async Task SenderUsesModeledFieldEqualityWithoutBypassingWriteAuthorization(string fieldType,
        string observed, bool writable, HttpsDeploymentSyncStatus expected)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-modeled-equality-");
        try
        {
            var model = RegistryModel.Compile(RegistryJson.Parse($$$"""
                {"groups":{"groups":{"singular":"group","resources":{"resources":{"singular":"resource",
                "attributes":{"sample":{"type":"{{{fieldType}}}"} } } } } } }
                """));
            var resource = model.Groups["groups"].Resources["resources"];
            var handler = new ScriptedHandler(
                _ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Reply(HttpStatusCode.OK, $$$"""
                    {"target":"{{{s_target.ToXid()}}}","state":"version_present","mode":"replace",
                     "readableFields":["sample"],"writableFields":{{{(writable ? """["sample"]""" : "[]")}}},
                     "fields":{"sample":{"present":true,"value":"{{{observed}}}"}},"descriptor":null,
                     "token":"fresh","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                    """));
            using var sender = new HttpsDeploymentSender(() => Client(handler), directory.FullName, "grant",
                (field, left, right) => RegistryMetadataValidator.MatchVersionsEqual(resource, [field],
                    resource.Attributes[field].Type, left, right));
            var fields = new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["sample"] = RegistryJson.Parse("\"2026-11-26T14:00:00.125+01:00\"").RootElement
            };
            var mapping = HttpsDeploymentMapping.FromCapturedVersion("modeled", s_target, s_target, fields,
                null, null, _ => ValueTask.FromResult(true));
            var item = (await sender.RunAsync([mapping])).Items.Single();
            await Assert.That(item.Status).IsEqualTo(expected);
            await Assert.That(item.Write).IsNull();
            await Assert.That(handler.Requests.Select(static request => request.Path).SequenceEqual(
                ["/deployment/v1/plant/limits", "/deployment/v1/plant/inspect-target"])).IsTrue();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task BatchReportsDistinctOutcomesAndRejectsCollidingTargetsBeforeDispatch()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-batch-");
        try
        {
            const string first = "/groups/g/resources/r/versions/v1";
            const string second = "/groups/g/resources/r/versions/v2";
            const string third = "/groups/g/resources/r/versions/v3";
            const string fourth = "/groups/g/resources/r/versions/v4";
            const string grant = "grant";
            var handler = new ScriptedHandler(
                _ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Reply(HttpStatusCode.OK, $$$"""
                    {"target":"{{{first}}}","state":"version_present","mode":"replace","readableFields":["name"],"writableFields":["name"],
                     "fields":{"name":{"present":true,"value":"desired"}},"descriptor":null,"token":"one","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                    """),
                _ => Absent(second), _ => Absent(second),
                _ => Reply(HttpStatusCode.OK, $$$"""
                    {"stage":"stage-two","target":"{{{second}}}","mode":"create","descriptor":null,"nextOffset":"0","maxChunkBytes":"64","expires":"2026-11-26T14:00:00Z"}
                    """),
                _ => Absent(second),
                _ => Reply(HttpStatusCode.Created, $$$"""{"outcome":"created","target":"{{{second}}}","epoch":"1","descriptor":null}"""),
                _ => Reply(HttpStatusCode.OK, """{"removed":false}"""),
                _ => Absent(third), _ => Absent(third),
                _ => Reply(HttpStatusCode.Forbidden, """{"error":{"code":"policy_denied"}}"""));
            var client = Client(handler);
            using var runner = new HttpsDeploymentSender(() => client, directory.FullName, grant,
                static (_, left, right) => left.GetString() == right.GetString());
            var journal = new HttpsDeploymentJournal(directory.FullName);
            await journal.RecordAttemptAsync(client.CreateAttempt(RegistryPath.Parse(third), "uncertain", DeploymentMode.Create, grant),
                CancellationToken.None);
            var fields = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
            {
                ["name"] = RegistryJson.Parse("\"desired\"").RootElement
            };
            HttpsDeploymentMapping Item(string xid, string id, bool authorized = true) => HttpsDeploymentMapping.FromCapturedVersion(
                id, s_target, RegistryPath.Parse(xid), fields, null, null, _ => ValueTask.FromResult(authorized), true, true);
            var duplicate = await Assert.That(async () => await runner.RunAsync([Item(first, "one"),
                Item("/groups/g/resources/R/versions/V1", "collision")])).Throws<RegistryException>();
            await Assert.That(duplicate!.Diagnostic.Code).IsEqualTo("invalid_request");
            await Assert.That(handler.Requests.Count).IsEqualTo(0);

            var batch = await runner.RunAsync([Item(first, "one"), Item(second, "two"), Item(third, "three"), Item(fourth, "four"),
                Item("/groups/g/resources/r/versions/v5", "source-denied", authorized: false)]);
            await Assert.That(batch.Items[0].Status).IsEqualTo(HttpsDeploymentSyncStatus.Converged);
            await Assert.That(batch.Items[1].Status).IsEqualTo(HttpsDeploymentSyncStatus.Written);
            await Assert.That(batch.Items[1].Target.ToXid()).IsEqualTo(second);
            await Assert.That(batch.Items[1].Write).IsEqualTo(new HttpsDeploymentWrite(true, 1, null));
            await Assert.That(batch.Items[2].Status).IsEqualTo(HttpsDeploymentSyncStatus.Review);
            await Assert.That(batch.Items[3].Status).IsEqualTo(HttpsDeploymentSyncStatus.Blocked);
            await Assert.That(batch.Items[3].RejectionCode).IsEqualTo("policy_denied");
            await Assert.That(batch.Items[4].Status).IsEqualTo(HttpsDeploymentSyncStatus.Blocked);
            await Assert.That(((FederationException)batch.Items[4].Failure!).Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(handler.Requests.Count).IsEqualTo(11);
            var attempted = client.CreateAttempt(RegistryPath.Parse(second), "stage-two", DeploymentMode.Create, grant);
            await Assert.That(await journal.HasConfirmedCommitAsync(attempted, CancellationToken.None)).IsTrue();
            await Assert.That((await client.ReadJournaledMappingHistoryAsync(RegistryPath.Parse(second), grant, "two", journal,
                ["name"], true, false, 8, CancellationToken.None)).VerifiedBaseline).IsNull();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static HttpResponseMessage Absent(string target) => Reply(HttpStatusCode.OK, $$$"""
            {"target":"{{{target}}}","state":"version_absent","mode":"create","readableFields":["name"],"writableFields":["name"],
             "token":"fresh","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
            """);
    }

    [Test]
    public async Task FailedLimitReconfirmationDoesNotReusePriorLimits()
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.Forbidden, """{"error":{"code":"policy_denied"}}"""));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var denied = (HttpsDeploymentReply.Error)await client.SendAsync(new DeploymentRequest.Limits());
        await Assert.That(denied.Code).IsEqualTo("policy_denied");
        var failure = await Assert.That(async () =>
                await client.SendAsync(new DeploymentRequest.InspectTarget(s_target, [])))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ValidCommitAndAbortResultsRemainDistinct()
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.Created, $$"""{"outcome":"created","target":"{{Target}}","epoch":"2","descriptor":null}"""),
            _ => Reply(HttpStatusCode.OK, """{"removed":false}"""));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var committed = (HttpsDeploymentReply.Committed)await client.SendAsync(s_commit, s_stage);
        var aborted = (HttpsDeploymentReply.Aborted)await client.SendAsync(new DeploymentRequest.Abort(s_target, "stage"));
        await Assert.That(committed.Created).IsTrue();
        await Assert.That(aborted.Removed).IsFalse();
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task BatchRetriesAbsentFirstCreateOnlyAfterConfirmedRemovalAndContinuity(bool removed, bool continuityVerified)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-first-retry-");
        try
        {
            const string grant = "grant";
            var target = s_target.ToXid();
            var retry = removed && continuityVerified;
            List<Func<HttpRequestMessage, HttpResponseMessage>> replies =
            [
                _ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Reply(HttpStatusCode.OK, removed ? """{"removed":true}""" : """{"removed":false}"""),
                _ => Absent("recovery"),
                _ => Absent("review")
            ];
            if (retry)
            {
                replies.AddRange([
                    _ => Absent("prepare"),
                    _ => Reply(HttpStatusCode.OK, $$$"""
                        {"stage":"new-stage","target":"{{{target}}}","mode":"create","descriptor":null,
                         "nextOffset":"0","maxChunkBytes":"64","expires":"2026-11-26T14:00:00Z"}
                        """),
                    _ => Absent("fresh-token"),
                    _ => Reply(HttpStatusCode.Created,
                        $$$"""{"outcome":"created","target":"{{{target}}}","epoch":"1","descriptor":null}""")
                ]);
            }
            var handler = new ScriptedHandler(replies.ToArray());
            var client = Client(handler);
            using var sender = new HttpsDeploymentSender(() => client, directory.FullName, grant,
                static (_, left, right) => left.GetString() == right.GetString());
            var journal = new HttpsDeploymentJournal(directory.FullName);
            await journal.RecordAttemptAsync(client.CreateAttempt(s_target, "old-stage", DeploymentMode.Create, grant),
                CancellationToken.None);
            var mapping = HttpsDeploymentMapping.FromCapturedVersion("first-create", s_target, s_target,
                new Dictionary<string, System.Text.Json.JsonElement>(), null, null, _ => ValueTask.FromResult(true),
                continuityVerified, independentlyNew: true);
            var item = (await sender.RunAsync([mapping])).Items.Single();
            await Assert.That(item.Status).IsEqualTo(retry ? HttpsDeploymentSyncStatus.Written : HttpsDeploymentSyncStatus.Review);
            string[] expectedPaths = ["/limits", "/stages/old-stage/abort", "/inspect-target", "/inspect-target"];
            if (retry)
            {
                expectedPaths = [.. expectedPaths, "/inspect-target", "/stages", "/inspect-target", "/stages/new-stage/commit"];
                var commit = RegistryJson.Parse(handler.Requests[^1].Body ??
                    throw new InvalidOperationException("Expected the retried commit request body.")).RootElement;
                await Assert.That(commit.GetProperty("token").GetString()).IsEqualTo("fresh-token");
            }
            else
            {
                await Assert.That(item.Write).IsNull();
            }
            await Assert.That(handler.Requests.Select(static item => item.Path).SequenceEqual(
                expectedPaths.Select(static path => "/deployment/v1/plant" + path))).IsTrue();

            HttpResponseMessage Absent(string token) => Reply(HttpStatusCode.OK, $$$"""
                {"target":"{{{target}}}","state":"resource_absent","mode":"create","readableFields":[],"writableFields":[],
                 "token":"{{{token}}}","expires":"2026-11-26T14:00:00Z","stateMarker":"absent"}
                """);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LostCommitResponseRequiresRetainedAbortBeforeExactInspection(bool removed)
    {
        bool? retainedAbort = null;
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => throw new HttpRequestException("Commit response lost."),
            _ => Reply(HttpStatusCode.OK, removed ? """{"removed":true}""" : """{"removed":false}"""),
            _ => retainedAbort == removed
                ? Reply(HttpStatusCode.OK, $$"""
                    {"target":"{{Target}}","state":"version_absent","mode":null,"readableFields":[],"writableFields":[]}
                    """)
                : throw new InvalidOperationException("The abort result must be retained before inspection."));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var pending = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
            .Throws<DeploymentCommitIndeterminateException>();
        var result = (HttpsDeploymentRecovery.Inspected)await client.RecoverAsync(pending!, [], (abort, _) =>
        {
            retainedAbort = abort.Result.Removed;
            return ValueTask.CompletedTask;
        });
        await Assert.That(result.Abort.Removed).IsEqualTo(removed);
        await Assert.That(result.Target.State).IsEqualTo("version_absent");
        await Assert.That(handler.Requests.Select(static item => item.Path).SequenceEqual(
            ["/deployment/v1/plant/limits", "/deployment/v1/plant/stages/stage/commit",
                "/deployment/v1/plant/stages/stage/abort", "/deployment/v1/plant/inspect-target"])).IsTrue();
        await Assert.That(handler.Requests[2].Body).IsEqualTo($$"""{"target":"{{Target}}"}""");
    }

    [Test]
    public async Task CanceledAbortReceiptCallbackDoesNotDispatchInspectionAndAllowsExplicitResume()
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => throw new HttpRequestException("Commit response lost."),
            _ => Reply(HttpStatusCode.OK, """{"removed":true}"""),
            _ => Reply(HttpStatusCode.OK, $$"""
                {"target":"{{Target}}","state":"version_absent","mode":null,"readableFields":[],"writableFields":[]}
                """));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var pending = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
            .Throws<DeploymentCommitIndeterminateException>();
        var entered = new TaskCompletionSource<HttpsDeploymentAbortReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var recovery = client.RecoverAsync(pending!, [], (receipt, _) =>
        {
            entered.TrySetResult(receipt);
            return new(retained.Task);
        }, cancellation.Token).AsTask();
        HttpsDeploymentAbortReceipt captured;
        try
        {
            captured = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            await Assert.That(async () => await recovery.WaitAsync(TimeSpan.FromSeconds(2))).Throws<OperationCanceledException>();
            await Assert.That(handler.Requests.Last().Path).IsEqualTo("/deployment/v1/plant/stages/stage/abort");
        }
        finally
        {
            retained.TrySetResult();
        }
        var resumed = (HttpsDeploymentRecovery.Inspected)await client.ResumeInspectionAsync(captured, []);
        await Assert.That(resumed.Abort.Removed).IsTrue();
        await Assert.That(resumed.Target.State).IsEqualTo("version_absent");
        await Assert.That(handler.Requests.Select(static item => item.Path).SequenceEqual(
            ["/deployment/v1/plant/limits", "/deployment/v1/plant/stages/stage/commit",
                "/deployment/v1/plant/stages/stage/abort", "/deployment/v1/plant/inspect-target"])).IsTrue();
    }

    [Test]
    public async Task FailedInspectionCanResumeWithoutDiscardingTheOriginalAbortResult()
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => throw new HttpRequestException("Commit response lost."),
            _ => Reply(HttpStatusCode.OK, """{"removed":true}"""),
            _ => throw new HttpRequestException("Inspection response lost."),
            _ => Reply(HttpStatusCode.OK, $$"""
                {"target":"{{Target}}","state":"version_absent","mode":null,"readableFields":[],"writableFields":[]}
                """));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var pending = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
            .Throws<DeploymentCommitIndeterminateException>();
        HttpsDeploymentAbortReceipt? retained = null;
        await Assert.That(async () => await client.RecoverAsync(pending!, [], (receipt, _) =>
        {
            retained = receipt;
            return ValueTask.CompletedTask;
        })).Throws<HttpRequestException>();

        await Assert.That(retained!.Stage).IsEqualTo("stage");
        await Assert.That(retained.Target.ToXid()).IsEqualTo(Target);
        var recovery = (HttpsDeploymentRecovery.Inspected)await client.ResumeInspectionAsync(retained, []);
        await Assert.That(recovery.Abort.Removed).IsTrue();
        await Assert.That(recovery.Target.State).IsEqualTo("version_absent");
        await Assert.That(handler.Requests.Skip(2).Select(item => item.Path).ToArray()).IsEquivalentTo(
            ["/deployment/v1/plant/stages/stage/abort", "/deployment/v1/plant/inspect-target",
                "/deployment/v1/plant/inspect-target"], StringComparer.Ordinal);
    }

    [Test]
    public async Task DeniedAbortCannotEstablishRecoveryOrTriggerInspection()
    {
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => throw new HttpRequestException("Commit response lost."),
            _ => Reply(HttpStatusCode.Forbidden, """{"error":{"code":"policy_denied"}}"""));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var pending = await Assert.That(async () => await client.SendAsync(s_commit, s_stage))
            .Throws<DeploymentCommitIndeterminateException>();
        var recovery = (HttpsDeploymentRecovery.AbortRejected)await client.RecoverAsync(pending!, [],
            static (_, _) => throw new InvalidOperationException("A denied response is not proof of abort."));
        await Assert.That(recovery.Error.Code).IsEqualTo("policy_denied");
        await Assert.That(handler.Requests.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PreparationAllocatesAStageOnlyAfterAuthorizedTargetReview(bool writable)
    {
        var fields = writable ? "[\"name\"]" : "[]";
        var handler = new ScriptedHandler(
            _ => Reply(HttpStatusCode.OK, LimitsJson),
            _ => Reply(HttpStatusCode.OK, $$"""
                {"target":"{{Target}}","state":"version_absent","mode":"create","readableFields":["name"],"writableFields":{{fields}},
                 "token":"abc","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                """),
            _ => Reply(HttpStatusCode.OK, $$"""
                {"stage":"stage","target":"{{Target}}","mode":"create","descriptor":null,
                 "nextOffset":"0","maxChunkBytes":"64","expires":"2026-11-26T14:00:00Z"}
                """));
        using var client = Client(handler);
        await client.SendAsync(new DeploymentRequest.Limits());
        var desired = new DeploymentComparisonState(null,
            new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
            {
                ["name"] = RegistryJson.Parse("\"desired\"").RootElement
            });
        var result = await client.PrepareUploadAsync(s_target, desired, new(DeploymentMappingContinuity.New),
            static (_, left, right) => left.GetString() == right.GetString());
        if (writable)
        {
            await Assert.That(((HttpsDeploymentPreparation.Started)result).Stage.Id).IsEqualTo("stage");
            await Assert.That(handler.Requests[2].Body)
                .IsEqualTo($$"""{"target":"{{Target}}","mode":"create","descriptor":null}""");
        }
        else
        {
            var stopped = (HttpsDeploymentPreparation.NotStarted)result;
            await Assert.That(((HttpsDeploymentReview.Observed)stopped.Review).Decision.ToString()).IsEqualTo("Blocked");
            await Assert.That(handler.Requests.Count).IsEqualTo(2);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ValidCommitSurvivesReopeningAndJournalFailuresDoNotReclassifyIt(bool journalFailure)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-");
        try
        {
            const string grant = "grant-generation-one";
            var journal = new HttpsDeploymentJournal(directory.FullName);
            var handler = new ScriptedHandler(
                _ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Reply(HttpStatusCode.OK, $$"""
                    {"target":"{{Target}}","state":"version_absent","mode":"create","readableFields":[],"writableFields":[],
                     "token":"fresh","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                    """),
                _ =>
                {
                    if (journalFailure)
                    {
                        var attemptFile = Directory.GetFiles(directory.FullName, "*.attempt").Single();
                        Directory.CreateDirectory(Path.ChangeExtension(attemptFile, ".committed"));
                    }
                    return Reply(HttpStatusCode.Created, $$"""{"outcome":"created","target":"{{Target}}","epoch":"2","descriptor":null}""");
                });
            using (var client = Client(handler))
            {
                await client.SendAsync(new DeploymentRequest.Limits());
                var upload = (HttpsDeploymentUpload.Complete)await client.UploadAsync(s_stage, document: null);
                var result = (HttpsDeploymentCommit.Sent)await client.CommitUploadedJournaledAsync(upload,
                    new(null, new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)),
                    new(DeploymentMappingContinuity.New), static (_, _, _) => false, grant, journal);
                await Assert.That(result.Reply is HttpsDeploymentReply.Committed { Created: true }).IsTrue();
                await Assert.That(result.JournalFailure is not null).IsEqualTo(journalFailure);
            }
            if (!journalFailure)
            {
                var reopened = new HttpsDeploymentJournal(directory.FullName);
                var reader = new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson));
                using var client = Client(reader);
                await client.SendAsync(new DeploymentRequest.Limits());
                var attempt = (await client.FindJournaledAttemptsAsync(s_target, grant, reopened, maxAttempts: 1)).Single();
                var recovery = await client.RecoverJournaledAsync(attempt, grant, reopened, []);
                await Assert.That(recovery is HttpsDeploymentRecovery.AlreadyCommitted).IsTrue();
                await Assert.That(reader.Requests.Count).IsEqualTo(1);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(false, false, true)]
    public async Task ReopenedJournalRecoversExactAttemptWithoutRepeatingConfirmedAbort(bool alternateMode, bool newStage,
        bool targetPresent)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-");
        try
        {
            const string grant = "grant-generation-one";
            var journal = new HttpsDeploymentJournal(directory.FullName);
            const string absence = $$"""
                {"target":"{{Target}}","state":"version_absent","mode":"create","readableFields":[],"writableFields":[],
                 "token":"fresh","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
                """;
            var first = new ScriptedHandler(
                _ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Reply(HttpStatusCode.OK, absence),
                _ => throw new HttpRequestException("Commit response lost."));
            HttpsDeploymentAttempt attempt;
            using (var client = Client(first))
            {
                await client.SendAsync(new DeploymentRequest.Limits());
                var upload = (HttpsDeploymentUpload.Complete)await client.UploadAsync(s_stage, document: null);
                attempt = client.CreateAttempt(s_target, s_stage.Id, s_stage.Mode, grant);
                await Assert.That(async () => await client.CommitUploadedJournaledAsync(upload,
                    new(null, new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)),
                    new(DeploymentMappingContinuity.New), static (_, _, _) => false, grant, journal))
                    .Throws<DeploymentCommitIndeterminateException>();
            }

            var second = new ScriptedHandler(
                _ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Reply(HttpStatusCode.OK, newStage ? """{"removed":false}""" : """{"removed":true}"""),
                _ => throw new HttpRequestException("Inspection response lost."));
            using (var client = Client(second))
            {
                await client.SendAsync(new DeploymentRequest.Limits());
                var duplicateJournal = new HttpsDeploymentJournal(directory.FullName);
                var repeat = (HttpsDeploymentUpload.Complete)await client.UploadAsync(s_stage with
                {
                    Id = newStage ? "different-stage" : s_stage.Id,
                    Mode = alternateMode ? DeploymentMode.Replace : s_stage.Mode
                }, document: null);
                var duplicate = await Assert.That(async () => await client.CommitUploadedJournaledAsync(repeat,
                    new(null, new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)),
                    new(DeploymentMappingContinuity.New), static (_, _, _) => false, grant, duplicateJournal))
                    .Throws<RegistryException>();
                await Assert.That(duplicate!.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
                await Assert.That(second.Requests.Count).IsEqualTo(1);
                await Assert.That(async () => await client.RecoverJournaledAsync(attempt, "another-grant",
                    journal, [])).Throws<RegistryException>();
                await Assert.That(second.Requests.Count).IsEqualTo(1);
                await Assert.That(async () => await client.RecoverJournaledAsync(attempt, grant,
                    new HttpsDeploymentJournal(directory.FullName), [])).Throws<HttpRequestException>();
            }

            const string presence = $$$"""
                {"target":"{{{Target}}}","state":"version_present","mode":null,"readableFields":[],"writableFields":[],
                 "fields":{},"descriptor":null}
                """;
            var third = new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson),
                _ => Reply(HttpStatusCode.OK, targetPresent ? presence : absence));
            using var finalClient = Client(third);
            await finalClient.SendAsync(new DeploymentRequest.Limits());
            var reopened = new HttpsDeploymentJournal(directory.FullName);
            var discovered = (await finalClient.FindJournaledAttemptsAsync(s_target, grant, reopened, maxAttempts: 1)).Single();
            await Assert.That(discovered).IsEqualTo(attempt);
            await Assert.That(await finalClient.FindJournaledAttemptsAsync(s_target, "another-grant", reopened, maxAttempts: 1))
                .IsEmpty();
            var fresh = (HttpsDeploymentUpload.Complete)await finalClient.UploadAsync(
                s_stage with { Id = "different-stage" }, document: null);
            var blocked = await Assert.That(async () => await finalClient.CommitUploadedJournaledAsync(fresh,
                new(null, new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)),
                new(DeploymentMappingContinuity.New), static (_, _, _) => false, grant, reopened))
                .Throws<RegistryException>();
            await Assert.That(blocked!.Message).Contains("unresolved commit attempt for this target");
            await Assert.That(third.Requests.Count).IsEqualTo(1);
            var result = (HttpsDeploymentRecovery.Inspected)await finalClient.RecoverJournaledAsync(discovered, grant,
                reopened, []);
            await Assert.That(result.Abort.Removed).IsEqualTo(!newStage);
            await Assert.That(third.Requests[1].Path).IsEqualTo("/deployment/v1/plant/inspect-target");
            await Assert.That(await reopened.HasRecoveryInspectionAsync(discovered, CancellationToken.None)).IsTrue();
            if (targetPresent)
            {
                var fourth = new ScriptedHandler(_ => Reply(HttpStatusCode.OK, LimitsJson),
                    _ => Reply(HttpStatusCode.OK, absence));
                using var reopenedClient = Client(fourth);
                await reopenedClient.SendAsync(new DeploymentRequest.Limits());
                var recovered = (HttpsDeploymentRecovery.Inspected)await reopenedClient.RecoverJournaledAsync(
                    discovered, grant, new HttpsDeploymentJournal(directory.FullName), []);
                await Assert.That(recovered.Target.State).IsEqualTo("version_absent");
                await Assert.That(await reopened.ObservedPresentDuringRecoveryAsync(discovered, CancellationToken.None)).IsTrue();
            }
            if (newStage || targetPresent)
            {
                var uncertain = await Assert.That(async () => await finalClient.CommitUploadedJournaledAsync(fresh,
                    new(null, new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)),
                    new(DeploymentMappingContinuity.New), static (_, _, _) => false, grant, reopened))
                    .Throws<RegistryException>();
                await Assert.That(uncertain!.Message).Contains("does not establish a safe first create");
                await Assert.That(third.Requests.Count).IsEqualTo(2);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static HttpsDeploymentClient Client(ScriptedHandler handler) =>
        new(new Uri("https://deployment.example.test/deployment/v1/plant/"), new("Bearer", "scoped"),
            new RegistryJsonLimits(), 128, TimeSpan.FromSeconds(10), new HttpClient(handler));

    private static HttpResponseMessage Reply(HttpStatusCode status, string body)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, new MediaTypeHeaderValue("application/json")) };
        response.Headers.CacheControl = new() { NoStore = true };
        return response;
    }

    private sealed class UnreadableReplyStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The response body must not be read when its headers are invalid.");
    }

    private sealed class ScriptedHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] replies) : HttpMessageHandler
    {
        internal List<(string Path, string? Authorization, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var index = Requests.Count;
            Requests.Add((request.RequestUri!.PathAndQuery, request.Headers.Authorization?.ToString(), body));
            var response = replies[index](request);
            response.RequestMessage = request;
            return response;
        }
    }
}
