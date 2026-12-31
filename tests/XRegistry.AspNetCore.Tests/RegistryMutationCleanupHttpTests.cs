// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryMutationCleanupHttpTests
{
    [Test]
    public async Task RawDocumentReadReportsStoredDataCorruptionWithoutReturningBytes()
    {
        var persistence = new FaultingPersistence("");
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        const string version = "/teams/g/files/f/versions/1";
        using var created = await host.Client.PutAsync(version, new ByteArrayContent([1]));
        created.EnsureSuccessStatusCode();

        persistence.UnreadableDocument = version;
        persistence.DocumentReadFailure = new InvalidDataException("private fixture storage detail");
        using var failed = await host.Client.GetAsync(version);
        await Assert.That(failed.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        var body = await failed.Content.ReadAsStringAsync();
        await Assert.That(RegistryJson.Parse(body).RootElement.GetProperty("code").GetString())
            .IsEqualTo("data_retrieval_error");
        await Assert.That(body.Contains("private fixture storage detail", StringComparison.Ordinal)).IsFalse();
        await Assert.That(persistence.FailedDocumentReads).IsEqualTo(1);

        persistence.UnreadableDocument = null;
        await Assert.That((await host.Client.GetByteArrayAsync(version)).SequenceEqual(new byte[] { 1 })).IsTrue();
    }

    [Test]
    public async Task InlineCollectionReadDoesNotReturnPartialDataWhenARequestedDocumentFails()
    {
        var persistence = new FaultingPersistence("");
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        const string first = "/teams/g/files/a/versions/1";
        const string second = "/teams/g/files/b/versions/1";
        using var firstWrite = await host.Client.PutAsync(first, new ByteArrayContent([1]));
        using var secondWrite = await host.Client.PutAsync(second, new ByteArrayContent([2]));
        firstWrite.EnsureSuccessStatusCode();
        secondWrite.EnsureSuccessStatusCode();

        const string collection = "/teams/g/files?inline=file&binary";
        var before = await host.Client.GetStringAsync(collection);
        var content = RegistryJson.Parse(before).RootElement;
        await Assert.That(content.GetProperty("a").GetProperty("filebase64").GetString()).IsEqualTo("AQ==");
        await Assert.That(content.GetProperty("b").GetProperty("filebase64").GetString()).IsEqualTo("Ag==");

        persistence.UnreadableDocument = second;
        using var failed = await host.Client.GetAsync(collection);
        await Assert.That(failed.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        var problem = RegistryJson.Parse(await failed.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("data_retrieval_error");
        await Assert.That(problem.TryGetProperty("a", out _)).IsFalse();
        await Assert.That(persistence.FailedDocumentReads).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsEqualTo(2);

        persistence.UnreadableDocument = null;
        await Assert.That(await host.Client.GetStringAsync(collection)).IsEqualTo(before);
    }

    [Test]
    public async Task InlineDocumentReadFailureDuringWriteResponseDoesNotPublishThePatch()
    {
        var persistence = new FaultingPersistence("");
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        const string version = "/teams/g/files/f/versions/1";
        const string details = version + "$details?inline=file&binary";
        using var created = await host.Client.PutAsync(version, new ByteArrayContent([1]));
        created.EnsureSuccessStatusCode();
        var before = await host.Client.GetStringAsync(details);
        await Assert.That(RegistryJson.Parse(before).RootElement.GetProperty("filebase64").GetString()).IsEqualTo("AQ==");

        persistence.UnreadableDocument = version;
        using var rejected = await host.Client.PatchAsync(details,
            new StringContent("""{"name":"not written"}""", Encoding.UTF8, "application/json"));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        var errorBody = await rejected.Content.ReadAsStringAsync();
        var problem = RegistryJson.Parse(errorBody).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("data_retrieval_error");
        await Assert.That(errorBody.Contains("Fixture document read failed.", StringComparison.Ordinal)).IsFalse();
        await Assert.That(persistence.FailedDocumentReads).IsEqualTo(1);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);

        persistence.UnreadableDocument = null;
        await Assert.That(await host.Client.GetStringAsync(details)).IsEqualTo(before);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OversizedInlineWriteResponseDoesNotPublishThePatch(bool binary)
    {
        var persistence = new FaultingPersistence("");
        const string version = "/teams/g/files/f/versions/1";
        const string metadata = version + "$details";
        await using (var seed = await HttpTests.TestHost.StartAsync(persistence: persistence))
        {
            using var document = new StringContent("{\"data\":\"" + new string('x', 8192) + "\"}",
                Encoding.UTF8, "application/json");
            using var created = await seed.Client.PutAsync(version, document);
            await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        }

        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence, limits: new() { MaxResponseBytes = 4096 });
        var before = await host.Client.GetStringAsync(metadata);
        const string update = """{"name":"new name"}""";
        using var rejected = await host.Client.PatchAsync(metadata + (binary ? "?inline=file&binary" : "?inline=file"),
            new StringContent(update, Encoding.UTF8, "application/json"));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.NotAcceptable);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(await host.Client.GetStringAsync(metadata)).IsEqualTo(before);

        using var badInline = await host.Client.PatchAsync(metadata + "?inline=missing",
            new StringContent(update, Encoding.UTF8, "application/json"));
        await Assert.That(badInline.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var invalid = RegistryJson.Parse(await badInline.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(invalid.GetProperty("code").GetString()).IsEqualTo("bad_inline");
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
        await Assert.That(await host.Client.GetStringAsync(metadata)).IsEqualTo(before);

        using var updated = await host.Client.PatchAsync(metadata, new StringContent(update, Encoding.UTF8, "application/json"));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var committed = RegistryJson.Parse(await updated.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(committed.GetProperty("name").GetString()).IsEqualTo("new name");
        await Assert.That(persistence.CommitCalls).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapabilityUpdateDoesNotExposeCandidateSemanticsBeforeCommit(bool replace)
    {
        var commitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistence = new FaultingPersistence("", commitStarted: commitStarted, allowCommit: allowCommit.Task);
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence, allowCapabilityUpdates: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var content = new StringContent("""{"pagination":true}""", Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(replace ? HttpMethod.Put : HttpMethod.Patch, "/capabilities?limit=1")
        {
            Content = content
        };
        var updating = host.Client.SendAsync(request, deadline.Token);
        try
        {
            await commitStarted.Task.WaitAsync(deadline.Token);
            using var current = await host.Client.GetAsync("/capabilities?limit=1", deadline.Token);
            await Assert.That(current.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var oldProfile = RegistryJson.Parse(await current.Content.ReadAsByteArrayAsync(deadline.Token)).RootElement;
            await Assert.That(oldProfile.GetProperty("pagination").GetBoolean()).IsFalse();
        }
        finally
        {
            allowCommit.TrySetResult();
        }

        using var updated = await updating;
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var profile = RegistryJson.Parse(await updated.Content.ReadAsByteArrayAsync(deadline.Token)).RootElement;
        await Assert.That(profile.GetProperty("pagination").GetBoolean()).IsTrue();
        using var after = await host.Client.GetAsync("/capabilities?limit=1", deadline.Token);
        await Assert.That(after.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await after.Content.ReadAsByteArrayAsync(deadline.Token)).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("pagination_noncollection");
    }

    [Test]
    [Arguments("candidate")]
    [Arguments("snapshot")]
    [Arguments("both")]
    public async Task CommittedMutationCleanupFailureDoesNotReturnAFalseConflict(string cleanup)
    {
        var persistence = new FaultingPersistence(cleanup);
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        using var response = await host.Client.PutAsync("/teams/g/notes/n", content);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(response.Headers.Contains("xRegistry-commit-outcome")).IsTrue();
        await Assert.That(response.Headers.GetValues("xRegistry-commit-outcome").Single()).IsEqualTo("committed");
        var problemText = await response.Content.ReadAsStringAsync();
        await Assert.That(problemText.Contains("no changes were committed", StringComparison.OrdinalIgnoreCase)).IsFalse();
        var problem = RegistryJson.Parse(problemText).RootElement;
        var transactionId = response.Headers.GetValues("xRegistry-txid").Single();
        await Assert.That(problem.GetProperty("txid").GetString()).IsEqualTo(transactionId);
        using var snapshot = await persistence.ReadSnapshotAsync();
        var batch = snapshot.Find("$events/" + transactionId);
        await Assert.That(batch).IsNotNull();
        await Assert.That(batch!.Metadata.RootElement.GetProperty("events").EnumerateArray()
            .All(item => item.GetProperty("xregtxid").GetString() == transactionId)).IsTrue();
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("commit_cleanup_failed");
        await Assert.That(problem.GetProperty("title").GetString()).IsEqualTo(
            "The mutation committed, but cleanup failed; do not automatically retry this mutation.");
        await Assert.That(problem.GetProperty("detail").GetString()).IsEqualTo(
            "The mutation committed, but persistence cleanup failed. Do not automatically retry this mutation.");

        using var read = await host.Client.GetAsync("/teams/g/notes/n");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var resource = RegistryJson.Parse(await read.Content.ReadAsStringAsync()).RootElement;
        await Assert.That(resource.GetProperty("name").GetString()).IsEqualTo("created");
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments("conflict", false)]
    [Arguments("unknown", false)]
    [Arguments("unknown", true)]
    [Arguments("committed", true)]
    public async Task HttpPreservesPersistenceCommitOutcomeWhenCleanupAlsoFails(string kind, bool commitFirst)
    {
        Exception failure = kind switch
        {
            "conflict" => new RegistryConcurrencyException(),
            "unknown" => new RegistryCommitOutcomeUnknownException("Commit acknowledgement is unavailable."),
            _ => new RegistryCommittedCleanupException(new IOException("Persistence cleanup failed."))
        };
        var persistence = new FaultingPersistence("both", failure, commitFirst);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        using var response = await host.Client.PutAsync("/teams/g/notes/n", content);

        await Assert.That(response.StatusCode).IsEqualTo(kind == "unknown"
            ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.InternalServerError);
        var problem = RegistryJson.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo(kind switch
        {
            "conflict" => "conflict_cleanup_failed",
            "unknown" => "commit_outcome_unknown",
            _ => "commit_cleanup_failed"
        });
        if (kind is "conflict" or "unknown")
        {
            await Assert.That(response.Headers.GetValues("xRegistry-commit-outcome").Single())
                .IsEqualTo(kind == "conflict" ? "not-committed" : "unknown");
            await Assert.That(response.Headers.Contains("xRegistry-txid")).IsFalse();
            await Assert.That(problem.TryGetProperty("txid", out _)).IsFalse();
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.GetChildren("$events").Count()).IsEqualTo(commitFirst ? 1 : 0);
        }
        else
        {
            await Assert.That(response.Headers.GetValues("xRegistry-commit-outcome").Single()).IsEqualTo(kind);
            var transactionId = response.Headers.GetValues("xRegistry-txid").Single();
            await Assert.That(problem.GetProperty("txid").GetString()).IsEqualTo(transactionId);
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.Find("$events/" + transactionId) is not null).IsEqualTo(commitFirst);
        }
        await Assert.That(failure.Data["Registry.CommitDisposeFailure"] is Exception).IsTrue();
        await Assert.That(failure.Data["Registry.SnapshotDisposeFailure"] is Exception).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && ReferenceEquals(entry.Exception, failure.Data["Registry.CommitDisposeFailure"]))).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && ReferenceEquals(entry.Exception, failure.Data["Registry.SnapshotDisposeFailure"]))).IsTrue();

        using var read = await host.Client.GetAsync("/teams/g/notes/n");
        await Assert.That(read.StatusCode).IsEqualTo(commitFirst ? HttpStatusCode.OK : HttpStatusCode.NotFound);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments("Registry.PersistenceCleanupFailure")]
    [Arguments("Registry.CommitDisposeFailure")]
    [Arguments("Registry.RequestDisposeFailure")]
    [Arguments("Registry.SnapshotDisposeFailure")]
    [Arguments("Storage.CandidateCleanupFailure")]
    [Arguments("Storage.TransactionDisposeFailure")]
    [Arguments("Storage.OperationDisposeFailure")]
    public async Task HttpReportsKnownConflictCleanupFailureWithoutInvitingRetry(string cleanupKey)
    {
        var conflict = new RegistryConcurrencyException();
        var cleanupFailure = new IOException("Private persistence cleanup detail.");
        if (cleanupKey.StartsWith("Storage.", StringComparison.Ordinal))
        {
            var storageConflict = new IOException("Storage generation mismatch.");
            storageConflict.Data[cleanupKey] = cleanupFailure;
            conflict.Data[RegistryConcurrencyException.PersistenceCleanupFailureDataKey] = storageConflict;
        }
        else
        {
            conflict.Data[cleanupKey] = cleanupFailure;
        }

        var persistence = new FaultingPersistence("none", conflict);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        using var response = await host.Client.PutAsync("/teams/g/notes/n", content);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(response.Headers.GetValues("xRegistry-commit-outcome").Single()).IsEqualTo("not-committed");
        var problemText = await response.Content.ReadAsStringAsync();
        var problem = RegistryJson.Parse(problemText).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("conflict_cleanup_failed");
        await Assert.That(problem.GetProperty("title").GetString()).IsEqualTo(
            "The mutation was not committed, but cleanup failed; do not automatically retry it.");
        await Assert.That(problem.GetProperty("detail").GetString()).IsEqualTo(
            "The registry changed before publication. No changes were committed, but cleanup failed. Do not automatically retry this mutation.");
        await Assert.That(problemText.Contains("Private persistence cleanup detail", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryInfrastructureFailure"
            && ReferenceEquals(entry.Exception, conflict))).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && entry.CleanupKey == cleanupKey && ReferenceEquals(entry.Exception, cleanupFailure))).IsTrue();
        using var read = await host.Client.GetAsync("/teams/g/notes/n");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    public async Task OrdinaryConflictStillReturnsServerBusyWithoutAnOutcomeHeader()
    {
        var persistence = new FaultingPersistence("none", new RegistryConcurrencyException());
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        using var response = await host.Client.PutAsync("/teams/g/notes/n", content);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(response.Headers.Contains("xRegistry-commit-outcome")).IsFalse();
        var problem = RegistryJson.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("server_busy");
        using var read = await host.Client.GetAsync("/teams/g/notes/n");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    public async Task ValidationFailureRetainsItsHttpDiagnosticAndLogsSnapshotCleanupFailure()
    {
        using var baselineLogs = new CapturedLoggerProvider();
        await using var baseline = await HttpTests.TestHost.StartAsync(
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(baselineLogs));
        using var baselineResponse = await baseline.Client.PutAsync("/teams/g",
            new StringContent("""{"name":{}}""", Encoding.UTF8, "application/json"));
        await Assert.That(baselineResponse.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var baselineProblem = RegistryJson.Parse(await baselineResponse.Content.ReadAsStringAsync()).RootElement;
        await Assert.That(baselineLogs.Entries).IsEmpty();

        var cleanupFailure = new IOException("Private snapshot cleanup detail.");
        var persistence = new FaultingPersistence("snapshot", failValidationSnapshot: true,
            snapshotCleanupFailure: cleanupFailure);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var response = await host.Client.PutAsync("/teams/g",
            new StringContent("""{"name":{}}""", Encoding.UTF8, "application/json"));

        await Assert.That(response.StatusCode).IsEqualTo(baselineResponse.StatusCode);
        var problemText = await response.Content.ReadAsStringAsync();
        var problem = RegistryJson.Parse(problemText).RootElement;
        await Assert.That(problem.GetProperty("code").GetString())
            .IsEqualTo(baselineProblem.GetProperty("code").GetString());
        await Assert.That(problemText.Contains("Private snapshot cleanup detail", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && entry.CleanupKey == "Registry.SnapshotDisposeFailure"
            && ReferenceEquals(entry.Exception, cleanupFailure))).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryFailureWithCleanup"
            && entry.Exception is RegistryException)).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequestTimeoutRetainsItsHttpDiagnosticAndLogsCleanupFailures(bool cleanupFails)
    {
        var commitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new RequestDeadlineClock();
        var persistence = new FaultingPersistence(cleanupFails ? "both" : "none", waitForCancellation: true,
            commitStarted: commitStarted);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            httpOptions: new() { RequestTimeProvider = clock },
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var body = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");
        var pending = host.Client.PutAsync("/teams/g/notes/n", body);
        await commitStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        clock.ExpireRequest();
        using var response = await pending;

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestTimeout);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("code").GetString()).IsEqualTo("request_timeout");
        await Assert.That(response.Headers.Contains("xRegistry-commit-outcome")).IsFalse();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryFailureWithCleanup"
            && entry.Exception is OperationCanceledException)).IsEqualTo(cleanupFails);
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && entry.CleanupKey == "Registry.CommitDisposeFailure")).IsEqualTo(cleanupFails);
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && entry.CleanupKey == "Registry.SnapshotDisposeFailure")).IsEqualTo(cleanupFails);
        if (!cleanupFails)
        {
            await Assert.That(logs.Entries).IsEmpty();
        }
        using var read = await host.Client.GetAsync("/teams/g/notes/n");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments("bad_request")]
    [Arguments("invalid_operation")]
    public async Task HttpLogsCleanupForOtherHandledFailuresWithoutChangingTheProblem(string kind)
    {
        Exception failure = kind == "bad_request"
            ? new Microsoft.AspNetCore.Http.BadHttpRequestException("Private request failure.", 413)
            : new InvalidOperationException("Private infrastructure failure.");
        var persistence = new FaultingPersistence("both", failure);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var response = await host.Client.PutAsync("/teams/g/notes/n",
            new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json"));

        await Assert.That(response.StatusCode).IsEqualTo(kind == "bad_request"
            ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.InternalServerError);
        var text = await response.Content.ReadAsStringAsync();
        await Assert.That(RegistryJson.Parse(text).RootElement.GetProperty("code").GetString())
            .IsEqualTo(kind == "bad_request" ? "request_too_large" : "server_error");
        await Assert.That(text.Contains("Private ", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Entries.Any(entry => ReferenceEquals(entry.Exception, failure))).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && ReferenceEquals(entry.Exception, failure.Data["Registry.CommitDisposeFailure"]))).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && ReferenceEquals(entry.Exception, failure.Data["Registry.SnapshotDisposeFailure"]))).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PathAndScopeFailureTranslationsRetainAttachedCleanup(bool scope)
    {
        var cleanupFailure = new IOException("Private cleanup detail.");
        Exception failure = scope
            ? new UnauthorizedAccessException("Private authorization detail.")
            : new RegistryException(new("malformed_path", "", "The path is invalid."));
        failure.Data["Registry.SnapshotDisposeFailure"] = cleanupFailure;
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(
            hostBackend: scope ? null : new FailingPathBackend(failure),
            httpOptions: scope ? new()
            {
                RequestScopeFactory = (_, _) => ValueTask.FromException<IRegistryRequestScope>(failure)
            } : null,
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));

        using var response = await host.Client.GetAsync("/teams/g");

        await Assert.That(response.StatusCode).IsEqualTo(scope ? HttpStatusCode.Unauthorized : HttpStatusCode.BadRequest);
        var text = await response.Content.ReadAsStringAsync();
        await Assert.That(RegistryJson.Parse(text).RootElement.GetProperty("code").GetString())
            .IsEqualTo(scope ? "unauthorized" : "bad_request");
        await Assert.That(text.Contains("Private ", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Entries.Count(entry => entry.Event.Name == "RegistryFailureWithCleanup"
            && ReferenceEquals(entry.Exception, failure))).IsEqualTo(1);
        await Assert.That(logs.Entries.Count(entry => entry.Event.Name == "RegistryCleanupFailure"
            && ReferenceEquals(entry.Exception, cleanupFailure))).IsEqualTo(1);
    }

    [Test]
    public async Task ConnectionResetLogsAttachedCleanupBeforeAborting()
    {
        var failure = new Microsoft.AspNetCore.Connections.ConnectionResetException("Private connection failure.");
        var persistence = new FaultingPersistence("both", failure);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        await Assert.That(async () => await host.Client.PutAsync("/teams/g/notes/n", content))
            .Throws<HttpRequestException>();

        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryFailureWithCleanup"
            && ReferenceEquals(entry.Exception, failure))).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && ReferenceEquals(entry.Exception, failure.Data["Registry.CommitDisposeFailure"]))).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && ReferenceEquals(entry.Exception, failure.Data["Registry.SnapshotDisposeFailure"]))).IsTrue();
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClientDisconnectLogsCleanupFailuresOnlyWhenTheyOccur(bool cleanupFails)
    {
        var commitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistence = new FaultingPersistence(cleanupFails ? "both" : "none",
            waitForCancellation: true, commitStarted: commitStarted);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            httpOptions: new() { RequestTimeout = TimeSpan.FromSeconds(10) },
            completed: context =>
            {
                if (context.Request.Method == "PUT")
                {
                    requestCompleted.TrySetResult();
                }
            },
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var cancellation = new CancellationTokenSource();
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");
        var request = host.Client.PutAsync("/teams/g/notes/n", content, cancellation.Token);
        await commitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();
        var clientCanceled = false;
        try
        {
            using var response = await request;
        }
        catch (OperationCanceledException)
        {
            clientCanceled = true;
        }

        await Assert.That(clientCanceled).IsTrue();
        await requestCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryFailureWithCleanup"
            && entry.Exception is OperationCanceledException)).IsEqualTo(cleanupFails);
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && entry.CleanupKey == "Registry.CommitDisposeFailure")).IsEqualTo(cleanupFails);
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupFailure"
            && entry.CleanupKey == "Registry.SnapshotDisposeFailure")).IsEqualTo(cleanupFails);
        if (!cleanupFails)
        {
            await Assert.That(logs.Entries).IsEmpty();
        }
        using var read = await host.Client.GetAsync("/teams/g/notes/n");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    public async Task CyclicCleanupFailuresDoNotPreventTheConflictResponse()
    {
        var conflict = new RegistryConcurrencyException();
        conflict.Data[RegistryConcurrencyException.PersistenceCleanupFailureDataKey] = conflict;
        var persistence = new FaultingPersistence("none", conflict);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        using var response = await host.Client.PutAsync("/teams/g/notes/n", content);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(response.Headers.GetValues("xRegistry-commit-outcome").Single()).IsEqualTo("not-committed");
        await Assert.That(logs.Entries.Count(entry => entry.Event.Name == "RegistryCleanupFailure"
            && ReferenceEquals(entry.Exception, conflict))).IsEqualTo(1);
        await Assert.That(logs.Entries.Any(entry => entry.Event.Name == "RegistryCleanupLogLimit")).IsFalse();
    }

    [Test]
    public async Task CleanupFailureLoggingIsBoundedAndReportsTruncation()
    {
        var conflict = new RegistryConcurrencyException();
        for (var index = 0; index < 130; index++)
        {
            conflict.Data[$"Host.{index}.DisposeFailure"] = new IOException("Cleanup failed.");
        }
        conflict.Data[RegistryConcurrencyException.PersistenceCleanupFailureDataKey] = new IOException("Persistence cleanup failed.");
        var persistence = new FaultingPersistence("none", conflict);
        using var logs = new CapturedLoggerProvider();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            configureEndpoints: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs));
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        using var response = await host.Client.PutAsync("/teams/g/notes/n", content);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(logs.Entries.Count(entry => entry.Event.Name == "RegistryCleanupFailure")).IsEqualTo(128);
        await Assert.That(logs.Entries.Count(entry => entry.Event.Name == "RegistryCleanupLogLimit")).IsEqualTo(1);
    }

    [Test]
    public async Task UnexpectedCancellationBeforeCommitIsReportedAsInfrastructureFailure()
    {
        var persistence = new FaultingPersistence("none", new OperationCanceledException("Unrequested cancellation."));
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        using var response = await host.Client.PutAsync("/teams/g/notes/n", content);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(response.Headers.Contains("xRegistry-commit-outcome")).IsFalse();
        var problem = RegistryJson.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("server_error");
        using var read = await host.Client.GetAsync("/teams/g/notes/n");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(persistence.CommitCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments("conflict")]
    [Arguments("unknown")]
    [Arguments("committed")]
    [Arguments("bad_request")]
    [Arguments("canceled")]
    public async Task ResponseWriteFailureAfterCommitAbortsInsteadOfReclassifyingTheMutation(string kind)
    {
        var persistence = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence, started: context =>
        {
            if (context.Request.Method == "PUT")
            {
                Exception failure = kind switch
                {
                    "conflict" => new RegistryConcurrencyException(),
                    "unknown" => new RegistryCommitOutcomeUnknownException("Response write failed."),
                    "bad_request" => new Microsoft.AspNetCore.Http.BadHttpRequestException("Response write failed.", 400),
                    "canceled" => new OperationCanceledException("Response write failed."),
                    _ => new RegistryCommittedCleanupException(new IOException("Response write failed."))
                };
                context.Response.Body = new FailFirstWriteStream(context.Response.Body, failure);
            }
        });
        using var content = new StringContent("""{"name":"created"}""", Encoding.UTF8, "application/json");

        await Assert.That(async () => await host.Client.PutAsync("/teams/g/notes/n", content))
            .Throws<HttpRequestException>();

        using var read = await host.Client.GetAsync("/teams/g/notes/n");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var resource = RegistryJson.Parse(await read.Content.ReadAsStringAsync()).RootElement;
        await Assert.That(resource.GetProperty("name").GetString()).IsEqualTo("created");
    }

    private sealed class FailFirstWriteStream(Stream inner, Exception failure) : Stream
    {
        private int _failed;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Interlocked.Exchange(ref _failed, 1) == 0 ? ValueTask.FromException(failure) : inner.WriteAsync(buffer, cancellationToken);
    }

    private sealed class CapturedLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(EventId Event, string? CleanupKey, Exception? Exception)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturedLogger(categoryName, Entries);
        public void Dispose() { }
    }

    private sealed class CapturedLogger(
        string category, ConcurrentQueue<(EventId Event, string? CleanupKey, Exception? Exception)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (category == "XRegistry.AspNetCore" && logLevel == LogLevel.Error)
            {
                var cleanupKey = (state as IEnumerable<KeyValuePair<string, object?>>)?
                    .FirstOrDefault(static field => field.Key == "CleanupKey").Value as string;
                entries.Enqueue((eventId, cleanupKey, exception));
            }
        }
    }

    private sealed class FailingPathBackend(Exception failure) : IRegistryHostBackend
    {
        public Uri PublicRoot { get; } = new("https://public.example/registry");
        public RegistryLimits Limits { get; } = new();
        public ValueTask AuthorizeRequestAsync(RegistryAction action, RegistryPath path, RegistryOperationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<RegistryPath> ResolvePathAsync(RegistryAction action, string escapedPath,
            RegistryOperationContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<RegistryPath>(failure);
        public ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
            RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<RegistryResult> ExecuteAsync(RegistryOperation operation, RegistryOperationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RequestDeadlineClock : TimeProvider
    {
        private DeadlineTimer? _current;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new DeadlineTimer(() => callback(state));
            Volatile.Write(ref _current, timer);
            return timer;
        }

        public void ExpireRequest() =>
            (Interlocked.Exchange(ref _current, null) ?? throw new InvalidOperationException("No request deadline is scheduled.")).Fire();

        private sealed class DeadlineTimer(Action fire) : ITimer
        {
            private Action? _fire = fire;
            internal void Fire() => Interlocked.Exchange(ref _fire, null)?.Invoke();
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _fire, null);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FaultingPersistence(string cleanup, Exception? commitFailure = null, bool commitFirst = false,
        bool failValidationSnapshot = false, bool waitForCancellation = false, Exception? snapshotCleanupFailure = null,
        TaskCompletionSource? commitStarted = null, Task? allowCommit = null) : IRegistryPersistence
    {
        private readonly InMemoryRegistryPersistence _inner = new();
        private readonly Exception? _commitFailure = commitFailure;
        private readonly bool _commitFirst = commitFirst;
        private readonly bool _failValidationSnapshot = failValidationSnapshot;
        private readonly bool _waitForCancellation = waitForCancellation;
        private readonly Exception? _snapshotCleanupFailure = snapshotCleanupFailure;
        private readonly TaskCompletionSource? _commitStarted = commitStarted;
        private readonly Task? _allowCommit = allowCommit;
        private int _candidateFailure = cleanup is "candidate" or "both" ? 1 : 0;
        private int _snapshotFailure = cleanup is "snapshot" or "both" ? 1 : 0;
        private int _snapshotReads;
        private bool _prepared;
        public bool IsReadOnly => false;
        public int CommitCalls { get; private set; }
        internal string? UnreadableDocument { get; set; }
        internal Exception? DocumentReadFailure { get; set; }
        internal int FailedDocumentReads { get; private set; }

        public async ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            new Snapshot(await _inner.ReadSnapshotAsync(cancellationToken), this, Interlocked.Increment(ref _snapshotReads));

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration,
            IReadOnlyList<RegistryMutation> mutations, CancellationToken cancellationToken = default)
        {
            var candidate = await _inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            _prepared = true;
            return new Candidate(candidate, this);
        }

        private sealed class Snapshot(IRegistrySnapshot inner, FaultingPersistence owner, int readNumber) : IRegistrySnapshot
        {
            public long Generation => inner.Generation;
            public RegistryRecord? Find(string key) => inner.Find(key);
            public IEnumerable<RegistryRecord> GetChildren(string key) => inner.GetChildren(key);
            public IEnumerable<RegistryRecord> EnumerateRecords() => inner.EnumerateRecords();
            public Stream OpenDocument(string key, CancellationToken cancellationToken = default)
            {
                if (key == owner.UnreadableDocument)
                {
                    owner.FailedDocumentReads++;
                    throw owner.DocumentReadFailure ?? new IOException("Fixture document read failed.");
                }
                return inner.OpenDocument(key, cancellationToken);
            }
            public void Dispose()
            {
                inner.Dispose();
                if ((owner._prepared || owner._failValidationSnapshot && readNumber > 1)
                    && Interlocked.Exchange(ref owner._snapshotFailure, 0) != 0)
                {
                    throw owner._snapshotCleanupFailure ?? new RegistryConcurrencyException();
                }
            }
        }

        private sealed class Candidate(IRegistryCommit inner, FaultingPersistence owner) : IRegistryCommit
        {
            public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
            {
                owner.CommitCalls++;
                if (owner._allowCommit is { } gate)
                {
                    owner._commitStarted?.TrySetResult();
                    await gate.WaitAsync(cancellationToken);
                }
                if (owner._waitForCancellation)
                {
                    owner._commitStarted?.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                if (!owner._commitFirst && owner._commitFailure is not null)
                {
                    throw owner._commitFailure;
                }
                var generation = await inner.CommitAsync(cancellationToken);
                if (owner._commitFailure is not null)
                {
                    throw owner._commitFailure;
                }
                return generation;
            }
            public void Dispose()
            {
                inner.Dispose();
                if (Interlocked.Exchange(ref owner._candidateFailure, 0) != 0)
                {
                    throw new RegistryConcurrencyException();
                }
            }
        }
    }
}
