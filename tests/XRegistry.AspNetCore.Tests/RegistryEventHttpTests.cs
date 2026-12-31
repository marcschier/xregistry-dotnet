// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryEventHttpTests
{
    [Test]
    public async Task ReservesHttpReadAndProblemIdsAcrossHostReopenWithoutReplacingMutationIds()
    {
        var persistence = new InMemoryRegistryPersistence();
        var options = new RegistryHttpOptions { ReserveResponseTransactionIds = true };
        string readId;
        string mutationId;
        await using (var first = await HttpTests.TestHost.StartAsync(persistence: persistence, httpOptions: options))
        {
            using var created = await first.Client.PutAsync("/teams/durable", new StringContent("{}", Encoding.UTF8, "application/json"));
            await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
            mutationId = created.Headers.GetValues("xRegistry-txid").Single();
            await Assert.That(Guid.TryParseExact(mutationId, "N", out _)).IsTrue();
            using var read = await first.Client.GetAsync("/teams/durable");
            readId = read.Headers.GetValues("xRegistry-txid").Single();
            await Assert.That(readId).IsEqualTo("r1");
        }
        await using var reopened = await HttpTests.TestHost.StartAsync(persistence: persistence, httpOptions: options);
        using var head = await reopened.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/teams/durable"));
        using var missing = await reopened.Client.GetAsync("/teams/not-present");
        await Assert.That(head.Headers.GetValues("xRegistry-txid").Single()).IsEqualTo("r2");
        var problemId = missing.Headers.GetValues("xRegistry-txid").Single();
        await Assert.That(problemId).IsEqualTo("r3");
        var problem = RegistryJson.Parse(await missing.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("txid").GetString()).IsEqualTo(problemId);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(async index =>
        {
            using var request = new HttpRequestMessage(index % 2 == 0 ? HttpMethod.Get : HttpMethod.Head, "/teams/durable");
            using var response = await reopened.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            return response.Headers.GetValues("xRegistry-txid").Single();
        }));
        await Assert.That(concurrent).IsEquivalentTo(["r4", "r5", "r6", "r7"], StringComparer.OrdinalIgnoreCase);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.GetChildren("$events").Single().Key).IsEqualTo("$events/" + mutationId);
    }

    [Test]
    public async Task OmitsAnUnreservableResponseIdWithoutReplacingTheOriginalResponse()
    {
        var persistence = new InMemoryRegistryPersistence();
        using (var snapshot = await persistence.ReadSnapshotAsync())
        using (var candidate = await persistence.PrepareAsync(snapshot.Generation,
            [RegistryMutation.Put("$responseinteraction", RegistryJson.Parse("""{"last":0}"""))]))
        {
            await candidate.CommitAsync();
        }
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            httpOptions: new() { ReserveResponseTransactionIds = true });
        using var root = await host.Client.GetAsync("/");
        using var missing = await host.Client.GetAsync("/teams/not-present");
        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(root.Headers.Contains("xRegistry-txid")).IsFalse();
        await Assert.That(missing.Headers.Contains("xRegistry-txid")).IsFalse();
        var body = RegistryJson.Parse(await missing.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.TryGetProperty("txid", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeliversACommittedBinaryCloudEventToALoopbackReceiverWithoutRetry(bool reject)
    {
        var persistence = new InMemoryRegistryPersistence();
        var received = new ConcurrentQueue<(string Type, string Transaction, string Id, string ContentType, RegistryJson Body)>();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence, configureEndpoints: app =>
        {
            app.MapPost("/receive-event", async (HttpContext context) =>
            {
                using var buffer = new MemoryStream();
                await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
                received.Enqueue((context.Request.Headers["ce-type"].ToString(), context.Request.Headers["ce-xregtxid"].ToString(),
                    context.Request.Headers["ce-id"].ToString(), context.Request.ContentType!, RegistryJson.Parse(buffer.ToArray())));
                context.Response.StatusCode = reject ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status204NoContent;
            });
        });
        using var created = await host.Client.PutAsync("/teams/events", new StringContent("{}", Encoding.UTF8, "application/json"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var correlation = created.Headers.GetValues("xRegistry-txid").Single();
        using var snapshot = await persistence.ReadSnapshotAsync();
        var stored = snapshot.Find("$events/" + correlation)!.Metadata.RootElement.GetProperty("events");
        var batch = new RegistryEventBatch(correlation, RegistryJson.FromElement(stored));
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        var sink = new RegistryBinaryHttpEventSink(client, new Uri(host.Client.BaseAddress!, "receive-event"));
        if (reject)
        {
            var failure = await Assert.That(async () => await sink.PublishAsync(batch)).Throws<HttpRequestException>();
            await Assert.That(failure!.StatusCode).IsEqualTo((HttpStatusCode?)HttpStatusCode.ServiceUnavailable);
        }
        else
        {
            await sink.PublishAsync(batch);
        }
        var actual = received.ToArray();
        await Assert.That(actual.Length).IsEqualTo(reject ? 1 : stored.GetArrayLength());
        var first = actual[0];
        await Assert.That(first.Id).IsEqualTo(stored[0].GetProperty("id").GetString());
        await Assert.That(first.Type).IsEqualTo(stored[0].GetProperty("type").GetString());
        await Assert.That(first.Transaction).IsEqualTo(correlation);
        await Assert.That(first.Body.RootElement.GetRawText()).IsEqualTo(stored[0].GetProperty("data").GetRawText());
        await Assert.That(first.ContentType).IsEqualTo("application/json; charset=utf-8");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Find("$events/" + correlation)).IsNotNull();
    }

    [Test]
    public async Task DefaultResponsesOmitUnreservedTransactionIds()
    {
        var persistence = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        using var before = await persistence.ReadSnapshotAsync();
        using var read = await host.Client.GetAsync("/");
        using var head = await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/"));
        using var rejected = await host.Client.PutAsync("/teams/rejected",
            new StringContent("""{"undeclared":true}""", Encoding.UTF8, "application/json"));
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        foreach (var response in new[] { read, head, rejected })
        {
            await Assert.That(response.Headers.Contains("xRegistry-txid")).IsFalse();
        }
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.TryGetProperty("txid", out _)).IsFalse();
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
    }

    [Test]
    public async Task ReadHeadAndNotFoundCarryDistinctIdsWithoutCreatingOutboxRecords()
    {
        var persistence = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            httpOptions: new() { ReserveResponseTransactionIds = true });
        using var read = await host.Client.GetAsync("/");
        using var head = await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/"));
        using var missing = await host.Client.GetAsync("/teams/absent");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var ids = new[] { read, head, missing }.Select(response => response.Headers.GetValues("xRegistry-txid").Single()).ToArray();
        await Assert.That(ids).IsEquivalentTo(["r1", "r2", "r3"], StringComparer.Ordinal);
        await Assert.That(ids.Distinct(StringComparer.OrdinalIgnoreCase).Count()).IsEqualTo(3);
        var problem = RegistryJson.Parse(await missing.Content.ReadAsStringAsync()).RootElement;
        await Assert.That(problem.GetProperty("txid").GetString()).IsEqualTo(ids[2]);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(ids.All(id => snapshot.Find("$events/" + id) is null)).IsTrue();
    }

    [Test]
    public async Task SuccessfulHttpMutationReturnsTheExactCommittedEventCorrelation()
    {
        var persistence = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        using var response = await host.Client.PutAsync("/teams/events", new StringContent("{}", Encoding.UTF8, "application/json"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var correlation = response.Headers.GetValues("xRegistry-txid").Single();
        await Assert.That(Guid.TryParseExact(correlation, "N", out _)).IsTrue();
        using var snapshot = await persistence.ReadSnapshotAsync();
        var batch = snapshot.Find("$events/" + correlation);
        await Assert.That(batch).IsNotNull();
        await Assert.That(batch!.Metadata.RootElement.GetProperty("correlationid").GetString()).IsEqualTo(correlation);
        var events = batch.Metadata.RootElement.GetProperty("events").EnumerateArray().ToArray();
        await Assert.That(events.Length).IsEqualTo(2);
        await Assert.That(events.All(item => item.GetProperty("xregtxid").GetString() == correlation &&
            item.GetProperty("data").GetProperty("txid").GetString() == correlation)).IsTrue();
        await Assert.That(events.Select(static item => item.GetProperty("subject").GetString()!).ToArray())
            .IsEquivalentTo(["/", "/teams/events"], StringComparer.Ordinal);
        await Assert.That(events.Select(static item => item.GetProperty("time").GetString()).Distinct().Count()).IsEqualTo(1);
    }
}
