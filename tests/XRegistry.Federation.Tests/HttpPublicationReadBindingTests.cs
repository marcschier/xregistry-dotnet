// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;
using XRegistry.Publication;

namespace XRegistry.Federation.Tests;

public class HttpPublicationReadBindingTests
{
    private const string Channel = "/publications/team/channels/stable";
    private const string RegistryVersion = "/publications/team/objects/capture/versions/content";
    private const string DocumentVersion = "/publications/team/objects/document/versions/content";
    private const string ViewVersion = "/sets/manual/documents/intro/versions/1";
    private const string ViewMeta = """{"xid":"/sets/manual/documents/intro/meta","defaultversionid":"1"}""";
    private const string Scope = "urn:example:release";
    private static readonly XRegistryHttpClientOptions Loopback = new() { AllowLoopbackHttp = true };

    [Test]
    [Arguments("source-snapshot", false, "missing_capture_provenance", "/requiredExtensions")]
    [Arguments("assembled", true, "atomic_capture_unavailable", "/capture")]
    [Arguments("live-observation", true, "atomic_capture_unavailable", "/capture")]
    public async Task HttpPublicationRejectsUnprovenCaptureBeforeOpeningRegistry(
        string capture, bool atomic, string code, string path)
    {
        await using var fixture = await Fixture.StartAsync(capture: capture);
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token),
            requireAtomicSourceCapture: atomic);
        var failure = await Assert.ThrowsAsync<PublicationException>(async () =>
            await client.OpenChannelAsync(fixture.Access, Channel));
        await Assert.That(failure!.Code).IsEqualTo(code);
        await Assert.That(failure.Path).IsEqualTo(path);
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
        await Assert.That(fixture.Paths.Any(p => p.StartsWith("/mount" + RegistryVersion, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("format", FederationErrorCode.UnsupportedVersion, "unsupported_version")]
    [Arguments("missing", FederationErrorCode.InvalidPackage, "missing_property")]
    [Arguments("scope", FederationErrorCode.InconsistentSnapshot, "inconsistent_snapshot")]
    [Arguments("size", FederationErrorCode.IntegrityError, "size_mismatch")]
    public async Task AdvertisedSnapshotReportsFederationErrorsAndKeepsThePublicationDiagnostic(
        string mutation, FederationErrorCode expected, string cause)
    {
        await using var fixture = await Fixture.StartAsync();
        var reader = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var original = await reader.OpenChannelAsync(fixture.Access, Channel);
        var record = JsonNode.Parse(original.OpenRecord.GetExactBytes())!.AsObject();
        switch (mutation)
        {
            case "format": record["format"] = "xregistry-open/2"; break;
            case "missing": record.Remove("snapshot"); break;
            case "scope": record["scope"] = "urn:example:other"; break;
            case "size": record["snapshot"]!["size"] = fixture.Manifest.Length + 1; break;
        }
        var bytes = Encoding.UTF8.GetBytes(record.ToJsonString());
        var failure = await Assert.That(async () => await PublicationHttpContext.OpenAdvertisedSnapshotAsync(
            new Uri(fixture.Access.Endpoint + "/"), [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
            (_, _) => ValueTask.FromResult<FederationDocument?>(new(bytes, "application/json")), reader))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(expected);
        await Assert.That((failure.InnerException as PublicationException)?.Code).IsEqualTo(cause);
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    public async Task AdvertisedHttpContextOpensItsPinnedRecordWithoutReselectingTheChannel()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.AdvanceChannel = true;
        var client = new PublicationReadClient(async (access, cancellationToken) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: cancellationToken));
        var original = await client.OpenChannelAsync(fixture.Access, Channel);
        var responseUri = new Uri(fixture.Access.Endpoint + "/");
        var calls = 0;
        var verified = await PublicationHttpContext.OpenAdvertisedSnapshotAsync(responseUri,
            [$"""<.well-known/xregistry-open>; rel="{PublicationHttpContext.Relation}" """],
            (destination, _) =>
            {
                calls++;
                if (destination != new Uri(responseUri, ".well-known/xregistry-open"))
                {
                    throw new InvalidOperationException("The selected context must resolve from the root response URI.");
                }
                return ValueTask.FromResult<FederationDocument?>(new(original.OpenRecord.GetExactBytes(),
                    "application/vnd.example.publication+json; charset=utf-8", documentOrigin: destination.AbsoluteUri));
            }, client);

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
        await Assert.That(verified.OpenRecord.Snapshot.Reference.Version).IsEqualTo(original.OpenRecord.Snapshot.Reference.Version);
        await Assert.That(verified.GetExactRegistryBytes().SequenceEqual(fixture.Registry)).IsTrue();

        var exactContext = new FederationDocument(original.OpenRecord.GetExactBytes(), "application/json");
        var budget = new FederationReadBudget();
        var contextReader = new PublicationReadClient((_, _) =>
            throw new InvalidOperationException("The budget rejection must precede pinned reads."));
        var tooMuchWork = await Assert.That(async () => await PublicationHttpContext.OpenAdvertisedSnapshotAsync(
            responseUri, [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
            (_, _) =>
            {
                budget.ChargeWork(budget.Limits.MaxWork - budget.Work - exactContext.Length + 1);
                return ValueTask.FromResult<FederationDocument?>(exactContext);
            }, contextReader, budget)).Throws<FederationException>();
        await Assert.That(tooMuchWork!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, false)]
    [Arguments(false, true, true)]
    [Arguments(true, false, false)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    [Arguments(true, true, true)]
    public async Task HttpContextChecksThePinnedObjectBudgetsBeforeAcquiringThem(
        bool manifest, bool workLimit, bool verifyRoot)
    {
        await using var fixture = await Fixture.StartAsync(
            """{"registryid":"captured"}""" + (manifest ? "" : new string(' ', 8192)));
        var bindingOpens = 0;
        var client = new PublicationReadClient(async (access, cancellationToken) =>
        {
            bindingOpens++;
            return await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: cancellationToken);
        });
        var original = (await client.OpenChannelAsync(fixture.Access, Channel)).OpenRecord;
        var record = manifest
            ? PublicationOpenRecord.Create(original.Scope, original.Snapshot with { Size = 8192 },
                original.Registry, original.Completeness).GetExactBytes()
            : original.GetExactBytes();
        bindingOpens = 0;
        var budget = new FederationReadBudget(workLimit ? new(maxWork: 4096) : new(maxObjectBytes: record.Length));
        var uri = new Uri(fixture.Access.Endpoint + "/");
        string[] links = [$"""<context>; rel="{PublicationHttpContext.Relation}" """];
        ValueTask<FederationDocument?> ReadContext(Uri _, CancellationToken token) =>
            ValueTask.FromResult<FederationDocument?>(new(record, "application/json"));
        var failure = await Assert.That(async () => await (verifyRoot
            ? PublicationHttpContext.OpenVerifiedAdvertisedSnapshotAsync(uri, RegistryJson.Parse("""{"registryid":"captured"}"""),
                links, ReadContext, client, budget)
            : PublicationHttpContext.OpenAdvertisedSnapshotAsync(uri, links, ReadContext, client, budget)))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(bindingOpens).IsEqualTo(0);
    }

    [Test]
    [Arguments("bytes")]
    [Arguments("requests")]
    [Arguments("objects")]
    public async Task AdvertisedHttpContextReservesBothPinsBeforeOpeningEither(string bound)
    {
        await using var fixture = await Fixture.StartAsync();
        var bindingOpens = 0;
        var client = new PublicationReadClient(async (access, cancellationToken) =>
        {
            bindingOpens++;
            return await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: cancellationToken);
        });
        var original = (await client.OpenChannelAsync(fixture.Access, Channel)).OpenRecord;
        var record = original.GetExactBytes();
        var bytes = record.Length + (long)original.Snapshot.Size + (long)original.Registry.Size;
        bindingOpens = 0;
        var shortBudget = new FederationReadBudget(new(maxTotalBytes: bound == "bytes" ? bytes - 1 : bytes,
            maxRequests: bound == "requests" ? 2 : 3, maxObjects: bound == "objects" ? 2 : 3));

        var failure = await Assert.That(async () => await Open(shortBudget)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(bindingOpens).IsZero();
        await Assert.That(shortBudget.Requests).IsEqualTo(1L);
        await Assert.That(shortBudget.ObjectsRead).IsEqualTo(1L);
        await Assert.That(shortBudget.BytesRead).IsEqualTo((long)record.Length);

        var exact = new FederationReadBudget(new(maxTotalBytes: bytes, maxRequests: 3, maxObjects: 3));
        var opened = await Open(exact);
        await Assert.That(opened.OpenRecord.Snapshot.Digest).IsEqualTo(original.Snapshot.Digest);
        await Assert.That(bindingOpens).IsEqualTo(2);
        await Assert.That(exact.BytesRead).IsEqualTo(bytes);
        await Assert.That(exact.Requests).IsEqualTo(3L);
        await Assert.That(exact.ObjectsRead).IsEqualTo(3L);
        await Assert.That(exact.Work - shortBudget.Work)
            .IsEqualTo((long)original.Snapshot.Size + (long)original.Registry.Size);

        ValueTask<PublicationOpenedSnapshot> Open(FederationReadBudget budget) =>
            PublicationHttpContext.OpenAdvertisedSnapshotAsync(new Uri(fixture.Access.Endpoint + "/"),
                [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
                (_, _) => ValueTask.FromResult<FederationDocument?>(new(record, "application/json")), client, budget);
    }

    [Test]
    [Arguments("bytes")]
    [Arguments("requests")]
    [Arguments("objects")]
    public async Task AdvertisedHttpContextChecksRequiredExtensionBudgetBeforeReadingRegistry(string bound)
    {
        const string extension = "urn:example:required";
        await using var fixture = await Fixture.StartAsync(requiredExtension: extension);
        var bindingOpens = 0;
        var validator = new RequiredDocumentValidator(extension, fixture.Document);
        var client = new PublicationReadClient(async (access, cancellationToken) =>
        {
            bindingOpens++;
            return await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: cancellationToken);
        }, extensionValidators: [validator]);
        var original = (await client.OpenChannelAsync(fixture.Access, Channel)).OpenRecord;
        var record = original.GetExactBytes();
        var pinBytes = record.Length + (long)original.Snapshot.Size + (long)original.Registry.Size;
        var total = pinBytes + fixture.Document.Length;
        bindingOpens = 0;
        var shortBudget = new FederationReadBudget(new(maxTotalBytes: bound == "bytes" ? total - 1 : total,
            maxRequests: bound == "requests" ? 3 : 4, maxObjects: bound == "objects" ? 3 : 4));

        var error = await Assert.That(async () => await Open(shortBudget)).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(bindingOpens).IsEqualTo(1);
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(shortBudget.BytesRead).IsEqualTo(pinBytes);
        await Assert.That(shortBudget.Requests).IsEqualTo(3L);
        await Assert.That(shortBudget.ObjectsRead).IsEqualTo(3L);

        var exact = new FederationReadBudget(new(maxTotalBytes: total, maxRequests: 4, maxObjects: 4));
        var opened = await Open(exact);
        await Assert.That(opened.Manifest.RequiredExtensions.Single()).IsEqualTo(extension);
        await Assert.That(bindingOpens).IsEqualTo(4);
        await Assert.That(validator.Calls).IsEqualTo(2);
        await Assert.That(exact.BytesRead).IsEqualTo(total);
        await Assert.That(exact.Requests).IsEqualTo(4L);
        await Assert.That(exact.ObjectsRead).IsEqualTo(4L);
        await Assert.That(exact.Work - shortBudget.Work).IsEqualTo((long)fixture.Document.Length);

        ValueTask<PublicationOpenedSnapshot> Open(FederationReadBudget budget) =>
            PublicationHttpContext.OpenAdvertisedSnapshotAsync(new Uri(fixture.Access.Endpoint + "/"),
                [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
                (_, _) => ValueTask.FromResult<FederationDocument?>(new(record, "application/json")), client, budget);
    }

    private sealed class RequiredDocumentValidator(string uri, byte[] expected) : IPublicationExtensionValidator
    {
        public string ExtensionUri => uri;
        public int Calls { get; private set; }

        public ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot, ReadOnlyMemory<byte> exactExtensionBytes,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!exactExtensionBytes.Span.SequenceEqual(expected))
            {
                throw new InvalidDataException("The extension bytes do not match the test fixture.");
            }
            Calls++;
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    [Arguments("""{"registryid":"captured","xid":"/"}""", null, 1)]
    [Arguments("""{"registryid":"captured","xid":"/","epoch":7}""", null, 1)]
    [Arguments("""{"registryid":"captured","xid":"/","epoch":8}""", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("""{"registryid":"captured","xid":"/","specversion":"0.0.1"}""", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("""{"registryid":"Captured","xid":"/"}""", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("""{"registryid":"captured","xid":"/sets/g"}""", FederationErrorCode.InvalidPackage, 0)]
    public async Task VerifiedHttpContextRequiresTheActualRootToMatchTheCapturedRegistry(
        string metadata, FederationErrorCode? error, int expectedContextReads)
    {
        await using var fixture = await Fixture.StartAsync(registryJson: """{"registryid":"captured","epoch":7,"specversion":"1.0-rc4"}""");
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var original = await client.OpenChannelAsync(fixture.Access, Channel);
        var contextReads = 0;
        ValueTask<PublicationOpenedSnapshot> OpenAsync() => PublicationHttpContext.OpenVerifiedAdvertisedSnapshotAsync(
            new Uri(fixture.Access.Endpoint + "/"), RegistryJson.Parse(metadata),
            [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
            (_, _) =>
            {
                contextReads++;
                return ValueTask.FromResult<FederationDocument?>(new(original.OpenRecord.GetExactBytes(), "application/json"));
            }, client);

        if (error is { } expected)
        {
            var failure = await Assert.That(async () => await OpenAsync()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
        }
        else
        {
            var opened = await OpenAsync();
            await Assert.That(opened.OpenRecord.Snapshot.Digest).IsEqualTo(original.OpenRecord.Snapshot.Digest);
        }
        await Assert.That(contextReads).IsEqualTo(expectedContextReads);
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    [Arguments("exact", null, 1)]
    [Arguments("corrupt", FederationErrorCode.IntegrityError, 1)]
    [Arguments("different-root", FederationErrorCode.InconsistentSnapshot, 0)]
    [Arguments("different-root-epoch", FederationErrorCode.InconsistentSnapshot, 0)]
    [Arguments("different-model", FederationErrorCode.InconsistentSnapshot, 0)]
    [Arguments("different-modelsource", FederationErrorCode.InconsistentSnapshot, 0)]
    [Arguments("equivalent-media-type", null, 1)]
    [Arguments("invalid-retained-media-type", FederationErrorCode.InvalidPackage, 0)]
    [Arguments("null-retained-media-type", FederationErrorCode.InvalidPackage, 0)]
    [Arguments("different-media-type", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("equivalent-media-parameters", null, 1)]
    [Arguments("different-media-parameter", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("retained-external", FederationErrorCode.UnsupportedOperation, 0)]
    [Arguments("matching-epoch", null, 1)]
    [Arguments("different-epoch", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("invalid-epoch", FederationErrorCode.InvalidPackage, 1)]
    [Arguments("missing-pin", FederationErrorCode.NotFound, 0)]
    [Arguments("oversized-projection", FederationErrorCode.IntegrityError, 1)]
    [Arguments("wrong-content-length", FederationErrorCode.IntegrityError, 1)]
    [Arguments("short-stream", FederationErrorCode.IntegrityError, 1)]
    [Arguments("gzip-exact", null, 1)]
    [Arguments("gzip-oversized", FederationErrorCode.IntegrityError, 1)]
    [Arguments("oversized-wrong-media-type", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("orphaned-version", FederationErrorCode.InvalidPackage, 0)]
    [Arguments("incorrect-retained-id", FederationErrorCode.InvalidPackage, 0)]
    [Arguments("revoked", FederationErrorCode.PolicyDenied, 0)]
    [Arguments("revoked-in-flight", FederationErrorCode.PolicyDenied, 1)]
    [Arguments("oversized-revoked-in-flight", FederationErrorCode.PolicyDenied, 1)]
    public async Task ReadsProjectedDocumentOnlyWhenItsExactBytesAndRetainedPolicyAgree(
        string scenario, FederationErrorCode? error, int expectedRequests)
    {
        var retained = scenario switch
        {
            "different-root-epoch" => """{"registryid":"captured","epoch":2}""",
            "different-model" => """{"registryid":"captured","model":{"groups":{}}}""",
            "different-modelsource" => """{"registryid":"captured","modelsource":{}}""",
            "orphaned-version" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"2":{}}}}}}}
                """,
            "incorrect-retained-id" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{"versionid":"2"}}}}}}}
                """,
            "matching-epoch" or "different-epoch" or "invalid-epoch" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{
                  "epoch":18446744073709551616
                }}}}}}}
                """,
            "retained-external" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{
                  "artifacturl":"https://documents.example/retained"
                }}}}}}}
                """,
            "equivalent-media-type" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{
                  "contenttype":"Application/Octet-Stream"
                }}}}}}}
                """,
            "invalid-retained-media-type" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{
                  "contenttype":"application/octet-stream; charset=utf-8; CHARSET=utf-16"
                }}}}}}}
                """,
            "null-retained-media-type" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{
                  "contenttype":null
                }}}}}}}
                """,
            "different-media-type" or "oversized-wrong-media-type" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{
                  "contenttype":"text/plain"
                }}}}}}}
                """,
            "equivalent-media-parameters" or "different-media-parameter" => """
                {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{
                  "contenttype":"application/octet-stream; profile=\"Example\"; charset=UTF-8"
                }}}}}}}
                """,
            _ => null
        };
        await using var fixture = await Fixture.StartAsync(retained, projectionRegistryId:
            scenario == "different-root" ? "other" : "captured");
        var deny = false;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token),
            canReadVersion: pin => !deny || pin.Version != DocumentVersion);
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        fixture.CorruptDocument = scenario == "corrupt";
        if (scenario is "oversized-projection" or "oversized-wrong-media-type" or "oversized-revoked-in-flight" or "wrong-content-length")
        {
            fixture.ProjectedDocument = new byte[fixture.Document.Length + 1];
        }
        fixture.StreamProjectedDocument = scenario == "oversized-projection";
        if (scenario == "short-stream")
        {
            fixture.ProjectedDocument = fixture.Document[..^1];
            fixture.StreamProjectedDocument = true;
        }
        fixture.GzipProjectedDocument = scenario is "gzip-exact" or "gzip-oversized";
        if (scenario == "gzip-oversized") { fixture.ProjectedDocument = [.. fixture.Document, 0]; }
        fixture.ProjectedEpoch = scenario switch
        {
            "matching-epoch" => "18446744073709551616",
            "different-epoch" => "18446744073709551617",
            "invalid-epoch" => "-1",
            _ => null
        };
        fixture.ProjectedContentType = scenario switch
        {
            "equivalent-media-parameters" => "application/octet-stream; Charset=utf-8; PROFILE=Example",
            "different-media-parameter" => "application/octet-stream; charset=utf-8; profile=example",
            _ => "application/octet-stream"
        };
        deny = scenario == "revoked";
        if (scenario is "revoked-in-flight" or "oversized-revoked-in-flight")
        {
            fixture.OnProjectedDocumentRead = () => deny = true;
        }
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"),
            Loopback with { EnableContentDecoding = fixture.GzipProjectedDocument });
        var xid = scenario == "missing-pin" ? ViewVersion[..^1] + "2" : ViewVersion;
        if (error is { } expected)
        {
            var failure = await Assert.That(async () =>
                await source.ReadVerifiedPublicationDocumentAsync(snapshot, xid)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
            if (scenario is "oversized-projection" or "gzip-oversized")
            {
                await Assert.That(failure.InnerException?.Message).Contains("exceeds its retained descriptor size");
            }
            if (scenario == "wrong-content-length")
            {
                await Assert.That(failure.InnerException?.Message).Contains("Content-Length does not match");
            }
            if (scenario == "short-stream")
            {
                await Assert.That(failure.InnerException?.Message).Contains("ended before reaching");
            }
            if (scenario == "oversized-wrong-media-type")
            {
                await Assert.That(failure.Message).Contains("media type does not match");
            }
        }
        else
        {
            var document = await source.ReadVerifiedPublicationDocumentAsync(snapshot, xid);
            await Assert.That(document.ExactBytes.SequenceEqual(fixture.Document)).IsTrue();
            await Assert.That(document.Base).IsEqualTo("urn:example:document");
            await Assert.That(document.Origin).IsEqualTo(fixture.Access.Endpoint + ViewVersion);
        }
        await Assert.That(fixture.Paths.Count(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal)))
            .IsEqualTo(expectedRequests);
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VerifiedHttpBodyChecksTheDigestThroughTheLastDecodedChunk(bool gzip)
    {
        await using var fixture = await Fixture.StartAsync(projectionRegistryId: "captured", document: new byte[192 * 1024]);
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        fixture.GzipProjectedDocument = gzip;
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"),
            Loopback with { EnableContentDecoding = gzip });

        var exact = await source.ReadVerifiedPublicationDocumentAsync(snapshot, ViewVersion);
        await Assert.That(exact.ExactBytes.SequenceEqual(fixture.Document)).IsTrue();
        using (var first = exact.OpenRead())
        using (var second = exact.OpenRead())
        {
            await Assert.That(first.CanWrite).IsFalse();
            await Assert.That(first.ReadByte()).IsEqualTo(0);
            await Assert.That(second.Position).IsEqualTo(0L);
            await Assert.That(((MemoryStream)second).TryGetBuffer(out _)).IsFalse();
        }
        fixture.ProjectedDocument = (byte[])fixture.Document.Clone();
        fixture.ProjectedDocument[^1] = 1;
        var failure = await Assert.That(async () => await source.ReadVerifiedPublicationDocumentAsync(snapshot, ViewVersion))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        await Assert.That((failure.InnerException as PublicationException)?.Code).IsEqualTo("digest_mismatch");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VerifiedHttpBodyStopsRetainingBytesAfterPolicyRevocation(bool gzip)
    {
        await using var fixture = await Fixture.StartAsync(projectionRegistryId: "captured", document: new byte[192 * 1024]);
        var budget = new FederationReadBudget();
        long start = -1;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token),
            canReadVersion: pin =>
            {
                var before = Interlocked.Read(ref start);
                return pin.Version != DocumentVersion || before < 0 || budget.BytesRead == before;
            });
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        fixture.GzipProjectedDocument = gzip;
        fixture.OnProjectedDocumentRead = () => Interlocked.Exchange(ref start, budget.BytesRead);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"),
            Loopback with { EnableContentDecoding = gzip }, null, budget);

        var error = await Assert.That(async () => await source.ReadVerifiedPublicationDocumentAsync(snapshot, ViewVersion))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        var retainedBytes = budget.BytesRead - Interlocked.Read(ref start);
        await Assert.That(retainedBytes).IsGreaterThan(0L);
        await Assert.That(retainedBytes).IsLessThanOrEqualTo(64 * 1024L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task VerifiedPublicationDocumentRequiresThePinnedDecodedSizeToFitTheRemainingBudget(int adjustment)
    {
        await using var fixture = await Fixture.StartAsync(projectionRegistryId: "captured");
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        var budget = new FederationReadBudget();
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"),
            Loopback, null, budget);
        var remaining = fixture.Document.Length + adjustment;
        budget.ChargeBytes(budget.Limits.MaxTotalBytes - budget.BytesRead - remaining);

        if (adjustment < 0)
        {
            var failure = await Assert.That(async () => await source.ReadVerifiedPublicationDocumentAsync(snapshot, ViewVersion))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(fixture.Paths.Any(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal))).IsFalse();
            await Assert.That(budget.Limits.MaxTotalBytes - budget.BytesRead).IsEqualTo((long)remaining);
        }
        else
        {
            var document = await source.ReadVerifiedPublicationDocumentAsync(snapshot, ViewVersion);
            await Assert.That(document.ExactBytes.SequenceEqual(fixture.Document)).IsTrue();
            await Assert.That(budget.BytesRead).IsEqualTo(budget.Limits.MaxTotalBytes);
        }
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    public async Task HttpDocumentResultLimitAppliesToStreamedAndPinnedReads(bool verified, int adjustment)
    {
        await using var fixture = await Fixture.StartAsync(projectionRegistryId: "captured", document: new byte[4097]);
        fixture.StreamProjectedDocument = true;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback,
            new() { Limits = new(maxResultBytes: fixture.Document.Length + adjustment) });

        if (adjustment < 0)
        {
            var failure = await Assert.That(async () => await Read()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            await Assert.That((await Read()).ExactBytes.SequenceEqual(fixture.Document)).IsTrue();
        }
        await Assert.That(fixture.Paths.Count(path => path == "/mount" + ViewVersion))
            .IsEqualTo(verified && adjustment < 0 ? 0 : 1);

        async ValueTask<FederationDocument> Read() => verified
            ? await source.ReadVerifiedPublicationDocumentAsync(snapshot, ViewVersion)
            : (await source.ReadAsync(new(FederationOperation.Document, ViewVersion))).Document!;
    }

    [Test]
    [Arguments("object")]
    [Arguments("result")]
    [Arguments("aggregate")]
    public async Task HttpDocumentRejectsAnOversizedUnencodedContentLengthWithoutBuffering(string limit)
    {
        const int length = 192 * 1024;
        await using var fixture = await Fixture.StartAsync(projectionRegistryId: "captured", document: new byte[length]);
        var limits = new FederationReadLimits(
            maxObjectBytes: limit == "object" ? length - 1 : length,
            maxResultBytes: limit == "result" ? length - 1 : length);
        var budget = new FederationReadBudget(limits);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"),
            Loopback, null, budget);
        if (limit == "aggregate") { budget.ChargeBytes(limits.MaxTotalBytes - budget.BytesRead - length + 1); }
        var before = budget.BytesRead;

        var failure = await Assert.That(async () => await source.ReadAsync(new(FederationOperation.Document, ViewVersion)))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.BytesRead).IsEqualTo(before + Encoding.UTF8.GetByteCount(ViewMeta));
        await Assert.That(fixture.Paths.Count(path => path == "/mount" + ViewVersion)).IsEqualTo(1);
    }

    [Test]
    [Arguments("matching", null, 3)]
    [Arguments("changed-before", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("changed-after", FederationErrorCode.InconsistentSnapshot, 3)]
    [Arguments("missing-after", FederationErrorCode.InconsistentSnapshot, 3)]
    [Arguments("denied-after", FederationErrorCode.PolicyDenied, 3)]
    [Arguments("not-default", FederationErrorCode.InconsistentSnapshot, 2)]
    [Arguments("retained-alias", FederationErrorCode.NotFound, 0)]
    [Arguments("insufficient-before-meta", FederationErrorCode.LimitExceeded, 0)]
    [Arguments("insufficient-after-meta", FederationErrorCode.LimitExceeded, 1)]
    public async Task VerifiedDefaultDocumentUsesRetainedVersionAndRechecksMeta(
        string scenario, FederationErrorCode? error, int expectedRequests)
    {
        const string resource = "/sets/manual/documents/intro";
        const string meta = resource + "/meta";
        var attributes = scenario == "retained-alias"
            ? """{"xref":"/sets/manual/documents/other"}"""
            : """{"defaultversionid":"1"}""";
        var capture = """{"registryid":"captured","sets":{"manual":{"documents":{"intro":{"meta":""" + attributes + "}}}}}";
        await using var fixture = await Fixture.StartAsync(capture, "captured", """{"defaultversionid":"1"}""", metadataXid: meta);
        if (scenario == "changed-before") { fixture.ProjectedDefaultVersion = "2"; }
        if (scenario == "changed-after")
        {
            fixture.OnProjectedDocumentRead = () => fixture.ProjectedDefaultVersion = "2";
        }
        if (scenario is "missing-after" or "denied-after")
        {
            fixture.OnProjectedDocumentRead = () => fixture.ProjectedMetadataStatus = scenario == "missing-after" ? 404 : 403;
        }
        if (scenario == "not-default") { fixture.ProjectedIsDefault = "false"; }
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        var budget = new FederationReadBudget();
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback, null, budget);
        if (scenario is "insufficient-before-meta" or "insufficient-after-meta")
        {
            var remaining = fixture.Document.Length + (scenario == "insufficient-before-meta" ? -1 : 0);
            budget.ChargeBytes(budget.Limits.MaxTotalBytes - budget.BytesRead - remaining);
        }
        if (error is { } expected)
        {
            var failure = await Assert.That(async () =>
                await source.ReadVerifiedPublicationDefaultDocumentAsync(snapshot, resource)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
            if (scenario is "missing-after" or "denied-after" or "not-default")
            {
                await Assert.That(failure.HttpStatusCode).IsEqualTo(scenario switch { "missing-after" => 404, "denied-after" => 403, _ => 200 });
            }
        }
        else
        {
            var document = await source.ReadVerifiedPublicationDefaultDocumentAsync(snapshot, resource);
            await Assert.That(document.ExactBytes.SequenceEqual(fixture.Document)).IsTrue();
            await Assert.That(source.LastCapture!.SelectedXid).IsEqualTo(ViewVersion);
        }
        var outcome = source.LastCapture!;
        await Assert.That(outcome.Request.Target).IsEqualTo(resource);
        await Assert.That(outcome.RequestedSnapshotDigest).IsEqualTo(snapshot.OpenRecord.Snapshot.Digest);
        await Assert.That(outcome.IsComplete).IsEqualTo(error is null);
        await Assert.That(outcome.Failure).IsEqualTo(error);
        await Assert.That(outcome.ObservationCount).IsEqualTo(expectedRequests);
        var paths = fixture.Paths.Where(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal)).ToArray();
        await Assert.That(paths.Length).IsEqualTo(expectedRequests);
        if (scenario == "insufficient-after-meta")
        {
            await Assert.That(paths.Single()).IsEqualTo($"/mount{meta}$doc");
        }
        if (expectedRequests == 3)
        {
            await Assert.That(string.Join('|', paths)).IsEqualTo(
                $"/mount{meta}$doc|/mount{ViewVersion}|/mount{meta}$doc");
        }
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task VerifiedDefaultDocumentRechecksTheCapturedAlias(bool retarget, bool exact)
    {
        const string alias = "/sets/manual/documents/alias";
        const string capture = """
            {"registryid":"captured","sets":{"manual":{"documents":{
              "intro":{"meta":{"defaultversionid":"1"}},
              "alias":{"meta":{"xref":"/sets/manual/documents/intro"}}
            }}}}
            """;
        await using var fixture = await Fixture.StartAsync(capture, "captured", """{"defaultversionid":"1"}""",
            metadataXid: "/sets/manual/documents/intro/meta", serveProjectedAlias: true);
        if (exact)
        {
            fixture.ProjectedDefaultVersion = "2";
            fixture.ProjectedIsDefault = "false";
        }
        if (retarget) { fixture.OnProjectedDocumentRead = () => fixture.ProjectedAliasTarget = "/sets/manual/documents/other"; }
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);
        ValueTask<FederationDocument> ReadAsync() => exact
            ? source.ReadVerifiedPublicationDocumentAsync(snapshot, alias + "/versions/1")
            : source.ReadVerifiedPublicationDefaultDocumentAsync(snapshot, alias);
        if (retarget)
        {
            var failure = await Assert.That(async () =>
                await ReadAsync()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var document = await ReadAsync();
            await Assert.That(document.ExactBytes.SequenceEqual(fixture.Document)).IsTrue();
        }
        var paths = fixture.Paths.Where(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal));
        await Assert.That(string.Join('|', paths)).IsEqualTo(
            $"/mount{alias}/meta$doc|/mount/sets/manual/documents/intro/meta$doc|/mount{ViewVersion}|" +
            $"/mount/sets/manual/documents/intro/meta$doc|/mount{alias}/meta$doc");
    }

    [Test]
    public async Task VerifiedHttpMetadataDoesNotFollowARedirectAfterSnapshotRevocation()
    {
        const string retained = """{"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{"epoch":1}}}}}}}""";
        await using var fixture = await Fixture.StartAsync(retained, "captured", projectedMetadata: """{"epoch":1}""");
        var revoked = 0;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token),
            canReadVersion: pin => Volatile.Read(ref revoked) == 0 || pin.Version != fixture.SnapshotVersion);
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        fixture.ProjectedMetadataRedirect = () => Interlocked.Exchange(ref revoked, 1);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"),
            Loopback, new() { FollowSameRegistryRedirects = true });

        var failure = await Assert.That(async () => await source.ReadVerifiedPublicationVersionAsync(snapshot, ViewVersion))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(fixture.Paths.Count(path => path.StartsWith("/mount" + ViewVersion + "$doc", StringComparison.Ordinal)))
            .IsEqualTo(1);
        await Assert.That(fixture.Paths.Any(path => path.Contains("redirected=true", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("entity")]
    [Arguments("export")]
    [Arguments("problem")]
    [Arguments("collection")]
    public async Task VerifiedHttpMetadataStopsBufferingAfterSnapshotRevocation(string representation)
    {
        const string retained = """
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{
              "meta":{"defaultversionid":"1"},"versions":{"1":{"epoch":1},"2":{"epoch":2}}
            }}}}}
            """;
        var export = representation == "export";
        var collection = representation == "collection";
        const string versions = "/sets/manual/documents/intro/versions";
        var responsePath = export ? "/mount/export" : "/mount" + (collection ? versions : ViewVersion) + "$doc";
        var description = new string('x', 192 * 1024);
        var metadata = $$"""{"epoch":1,"description":"{{description}}"}""";
        var exportBody = $$"""{"registryid":"captured","xid":"/","self":"#","description":"{{description}}"}""";
        await using var fixture = await Fixture.StartAsync(retained, "captured", projectedMetadata: metadata,
            projectedExport: exportBody, lastVersionPage: collection ? """{"2":{"epoch":2}}""" : null);
        var budget = new FederationReadBudget();
        long start = -1;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token),
            canReadVersion: pin =>
            {
                var before = Interlocked.Read(ref start);
                return pin.Version != fixture.SnapshotVersion || before < 0 || budget.BytesRead == before;
            });
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        if (representation == "problem")
        {
            fixture.ProjectedMetadataStatus = 404;
            fixture.ProjectedMetadataProblem = $$"""{"status":404,"detail":"{{description}}"}""";
        }
        fixture.OnJsonResponse = path =>
        {
            if (path == responsePath)
            {
                Interlocked.Exchange(ref start, budget.BytesRead);
            }
        };
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"),
            Loopback, null, budget);
        var error = await Assert.That(async () => await (representation switch
        {
            "export" => source.ReadVerifiedPublicationExportAsync(snapshot),
            "collection" => source.ReadVerifiedPublicationVersionsAsync(snapshot, versions),
            _ => source.ReadVerifiedPublicationVersionAsync(snapshot, ViewVersion)
        })).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        var retainedBytes = budget.BytesRead - Interlocked.Read(ref start);
        await Assert.That(retainedBytes).IsGreaterThan(0L);
        await Assert.That(retainedBytes).IsLessThanOrEqualTo(64 * 1024L);
        if (collection)
        {
            await Assert.That(fixture.Paths.Any(path => path.StartsWith(responsePath + "?", StringComparison.Ordinal) &&
                path.Contains("page=last", StringComparison.Ordinal))).IsFalse();
        }
    }

    [Test]
    [Arguments("""{"epoch":1e0,"labels":{"state":"published"}}""", null)]
    [Arguments("""{"epoch":1,"labels":{"state":"published"},"isdefault":true}""", null)]
    [Arguments("""{"epoch":1,"labels":{"state":"published"},"isdefault":false}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("""{"epoch":2,"labels":{"state":"published"}}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("""{"epoch":1}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("""{"epoch":1,"labels":{"state":"published"},"artifactbase64":"AA=="}""", FederationErrorCode.InvalidPackage)]
    public async Task VerifiedPublicationVersionChecksRetainedAttributesWithoutFetchingDocuments(
        string metadata, FederationErrorCode? error)
    {
        const string captured = """
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"meta":{"defaultversionid":"1"},"versions":{"1":{
                "epoch":1,"labels":{"state":"published"},"artifactbase64":"cmV0YWluZWQgZG9jdW1lbnQ="
            }}}}}}}
            """;
        await using var fixture = await Fixture.StartAsync(captured, "captured", metadata);
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);
        if (error is { } expected)
        {
            var failure = await Assert.That(async () =>
                await source.ReadVerifiedPublicationVersionAsync(snapshot, ViewVersion)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
        }
        else
        {
            var result = await source.ReadVerifiedPublicationVersionAsync(snapshot, ViewVersion);
            await Assert.That(result.SelectedXid).IsEqualTo(ViewVersion);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
        }
        await Assert.That(fixture.Paths.Where(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal)).Single())
            .IsEqualTo("/mount" + ViewVersion + "$doc");
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    [Arguments(true, """{"defaultversionid":"1","defaultversionurl":"https://projection.example/versions/1$details"}""", null)]
    [Arguments(true, """{"defaultversionid":"2"}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments(true, "{}", FederationErrorCode.InconsistentSnapshot)]
    [Arguments(false, """{"defaultversionid":"1"}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments(false, """{"xref":"/sets/manual/documents/other"}""", FederationErrorCode.InconsistentSnapshot)]
    public async Task VerifiedPublicationMetaChecksTheRetainedDefaultWithoutFollowingNavigation(
        bool retainDefault, string metadata, FederationErrorCode? error)
    {
        const string xid = "/sets/manual/documents/intro/meta";
        const string captured = """
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"meta":{
              "defaultversionid":"1","defaultversionurl":"https://capture.example/versions/1$details"
            }}}}}}
            """;
        var graph = JsonNode.Parse(captured)!.AsObject();
        if (!retainDefault) { graph["sets"]!["manual"]!["documents"]!["intro"]!["meta"] = new JsonObject(); }
        await using var fixture = await Fixture.StartAsync(graph.ToJsonString(), "captured", metadata, metadataXid: xid);
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);
        if (error is { } expected)
        {
            var failure = await Assert.That(async () =>
                await source.ReadVerifiedPublicationMetaAsync(snapshot, xid)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
        }
        else
        {
            var result = await source.ReadVerifiedPublicationMetaAsync(snapshot, xid);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("defaultversionid").GetString()).IsEqualTo("1");
        }
        await Assert.That(fixture.Paths.Where(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal)).Single())
            .IsEqualTo("/mount" + xid + "$doc");
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    [Arguments("meta")]
    [Arguments("version")]
    [Arguments("versions")]
    [Arguments("version", true)]
    [Arguments("versions", true)]
    public async Task VerifiedPublicationMetadataRejectsInvalidRetainedStateBeforeRequestingMetadata(
        string route, bool malformedType = false)
    {
        const string resource = "/sets/manual/documents/intro";
        const string captured = """
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{
              "meta":{"defaultversionid":"missing"},"versions":{"1":{}}
            }}}}}
            """;
        var representation = malformedType
            ? captured.Replace("\"missing\"", "\"1\"", StringComparison.Ordinal)
                .Replace("\"1\":{}", "\"1\":{\"contenttype\":\"text/*\"}", StringComparison.Ordinal)
            : captured;
        await using var fixture = await Fixture.StartAsync(representation, "captured");
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);

        var failure = await Assert.That(async () => await Read()).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(fixture.Paths.Any(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal))).IsFalse();

        ValueTask<FederationReadResult> Read() => route switch
        {
            "meta" => source.ReadVerifiedPublicationMetaAsync(snapshot, resource + "/meta"),
            "version" => source.ReadVerifiedPublicationVersionAsync(snapshot, ViewVersion),
            _ => source.ReadVerifiedPublicationVersionsAsync(snapshot, resource + "/versions")
        };
    }

    [Test]
    [Arguments("/sets", "count")]
    [Arguments("/sets/manual/documents", "count")]
    [Arguments("/sets/manual/documents/intro/versions", "count")]
    [Arguments("/sets/manual/documents", "collision")]
    [Arguments("/sets/manual/documents", "xid")]
    [Arguments("/sets/manual/documents", "resource-id")]
    [Arguments("/sets/manual/documents/intro/versions", "version-id")]
    public async Task VerifiedPublicationCollectionsRejectInvalidRetainedMembersBeforeRequestingPages(string xid, string invalid)
    {
        const string captured = """
            {"registryid":"captured","setscount":2,"sets":{"manual":{"documentscount":2,"documents":{"intro":{
              "versionscount":2,"versions":{"1":{}}
            }}}}}
            """;
        var graph = JsonNode.Parse(captured)!;
        var documents = graph["sets"]!["manual"]!["documents"]!;
        if (invalid == "collision") { documents["INTRO"] = new JsonObject(); }
        if (invalid == "xid")
        {
            graph["sets"]!["manual"]!["documentscount"] = 1;
            documents["intro"]!["xid"] = "/sets/manual/documents/other";
        }
        if (invalid == "resource-id") { documents["intro"]!["artifactid"] = "other"; }
        if (invalid == "version-id") { documents["intro"]!["versions"]!["1"]!["versionid"] = "2"; }
        await using var fixture = await Fixture.StartAsync(graph.ToJsonString(), "captured");
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);

        var failure = await Assert.That(async () => await source.ReadVerifiedPublicationCollectionAsync(snapshot, xid))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains(invalid switch
        {
            "collision" => "colliding ID",
            "xid" => "XID does not match",
            "resource-id" or "version-id" => "identifier does not match",
            _ => "count disagrees"
        });
        await Assert.That(fixture.Paths.Any(path => path.StartsWith("/mount/sets", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("""{"2":{"epoch":2}}""", null)]
    [Arguments("""{"2":{"epoch":2,"isdefault":false}}""", null)]
    [Arguments("""{"2":{"epoch":2,"isdefault":true}}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("""{"3":{"epoch":2}}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("""{"2":{"epoch":3}}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("{}", FederationErrorCode.InconsistentSnapshot)]
    public async Task VerifiedPublicationVersionCollectionChecksEveryPage(string lastPage, FederationErrorCode? error)
    {
        const string xid = "/sets/manual/documents/intro/versions";
        const string capture = """
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"meta":{"defaultversionid":"1"},"versions":{
              "1":{"epoch":1},"2":{"epoch":2}
            }}}}}}
            """;
        await using var fixture = await Fixture.StartAsync(capture, "captured", lastVersionPage: lastPage);
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);
        if (error is { } expected)
        {
            var failure = await Assert.That(async () =>
                await source.ReadVerifiedPublicationVersionsAsync(snapshot, xid)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
        }
        else
        {
            var result = await source.ReadVerifiedPublicationVersionsAsync(snapshot, xid);
            await Assert.That(source.LastCapture!.VersionXids.Order(StringComparer.Ordinal)
                .SequenceEqual([xid + "/1", xid + "/2"])).IsTrue();
            await Assert.That(result.Metadata.GetProperty("entities").EnumerateObject().Select(member => member.Name)
                .Order(StringComparer.Ordinal).SequenceEqual(["1", "2"])).IsTrue();
        }
        await Assert.That(fixture.Paths.Where(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).SequenceEqual(["/mount" + xid + "$doc", "/mount" + xid + "$doc?page=last"])).IsTrue();
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    [Arguments(FederationOperation.Entity, "/sets/manual/documents/added")]
    [Arguments(FederationOperation.Collection, "/sets/manual/documents/added/versions")]
    [Arguments(FederationOperation.Document, "/sets/manual/documents/intro/versions/2")]
    public async Task PublicationMissDoesNotReadTheProjectionOrReopenTheChannel(
        FederationOperation operation, string xid)
    {
        const string capture = """
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{"1":{}}}}}}}
            """;
        await using var fixture = await Fixture.StartAsync(capture, "captured", """{"epoch":1}""",
            metadataXid: "/sets/manual/documents/added",
            collectionXid: "/sets/manual/documents/added/versions", collectionJson: """{"2":{"epoch":1}}""",
            additionalProjectedDocumentXid: "/sets/manual/documents/intro/versions/2");
        fixture.AdvanceChannel = true;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);
        var requestCount = fixture.Paths.Count;

        var failure = await Assert.That(async () =>
        {
            switch (operation)
            {
                case FederationOperation.Entity:
                    await source.ReadVerifiedPublicationEntityAsync(snapshot, xid);
                    break;
                case FederationOperation.Collection:
                    await source.ReadVerifiedPublicationCollectionAsync(snapshot, xid);
                    break;
                case FederationOperation.Document:
                    await source.ReadVerifiedPublicationDocumentAsync(snapshot, xid);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }).Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(fixture.Paths.Count).IsEqualTo(requestCount);
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    [Arguments(404, FederationErrorCode.Unavailable)]
    [Arguments(403, FederationErrorCode.PolicyDenied)]
    public async Task PublicationContinuationFailureDoesNotReopenTheChannel(int pageStatus, FederationErrorCode expected)
    {
        const string xid = "/sets/manual/documents/intro/versions";
        const string capture = """
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{"versions":{
              "1":{"epoch":1},"2":{"epoch":2}
            }}}}}}
            """;
        await using var fixture = await Fixture.StartAsync(capture, "captured", lastVersionPage: """{"2":{"epoch":2}}""");
        fixture.AdvanceChannel = true;
        fixture.ProjectedContinuationStatus = pageStatus;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);

        var failure = await Assert.That(async () => await source.ReadVerifiedPublicationVersionsAsync(snapshot, xid))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(expected);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(pageStatus);
        await Assert.That(fixture.Paths.Where(path => path.StartsWith("/mount/sets/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).SequenceEqual(["/mount" + xid + "$doc", "/mount" + xid + "$doc?page=last"])).IsTrue();
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    [Arguments("/sets", """{"manual":{"epoch":1}}""", null)]
    [Arguments("/sets/manual/documents", """{"intro":{"epoch":2}}""", null)]
    [Arguments("/sets/manual/documents", """{"intro":{"epoch":3}}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("/sets", """{"manual":{"epoch":1,"documents":{}}}""", FederationErrorCode.InvalidPackage)]
    public async Task VerifiedPublicationCollectionsCompareOnlyTheirScopedMembers(
        string xid, string response, FederationErrorCode? error)
    {
        const string capture = """
            {"registryid":"captured","sets":{"manual":{"epoch":1,"documents":{"intro":{"epoch":2,
              "meta":{"defaultversionid":"1"},"versions":{"1":{}}
            }}}}}
            """;
        await using var fixture = await Fixture.StartAsync(capture, "captured", collectionXid: xid, collectionJson: response);
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);
        if (error is { } expected)
        {
            var failure = await Assert.That(async () =>
                await source.ReadVerifiedPublicationCollectionAsync(snapshot, xid)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
        }
        else
        {
            var result = await source.ReadVerifiedPublicationCollectionAsync(snapshot, xid);
            await Assert.That(result.Metadata.GetProperty("entities").EnumerateObject().Single().Name)
                .IsEqualTo(xid == "/sets" ? "manual" : "intro");
        }
        await Assert.That(fixture.Paths.Where(path => path.StartsWith("/mount/sets", StringComparison.Ordinal)).Single())
            .IsEqualTo("/mount" + xid + "$doc");
    }

    [Test]
    [Arguments("/", """{"registryid":"captured","description":"retained root"}""", null)]
    [Arguments("/", """{"registryid":"captured","description":"changed root"}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("/", """{"registryid":"captured","description":"retained root","model":{}}""", FederationErrorCode.InvalidPackage)]
    [Arguments("/sets/manual", """{"epoch":1}""", null)]
    [Arguments("/sets/manual/documents/intro", """{"description":"original"}""", null)]
    [Arguments("/sets/manual/documents/intro", """{"description":"changed"}""", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("/sets/manual/documents/intro", """{"description":"original","meta":{}}""", FederationErrorCode.InvalidPackage)]
    public async Task VerifiedPublicationEntityComparesStandaloneMetadata(
        string xid, string response, FederationErrorCode? error)
    {
        const string capture = """
            {"registryid":"captured","description":"retained root","capabilities":{"pagination":true},
             "sets":{"manual":{"epoch":1,"documents":{"intro":{"description":"original",
              "meta":{"defaultversionid":"1"},"versions":{"1":{}}
            }}}}}
            """;
        await using var fixture = await Fixture.StartAsync(capture, "captured", response, metadataXid: xid);
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token));
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);
        if (error is { } expected)
        {
            var failure = await Assert.That(async () =>
                await source.ReadVerifiedPublicationEntityAsync(snapshot, xid)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
        }
        else
        {
            var result = await source.ReadVerifiedPublicationEntityAsync(snapshot, xid);
            await Assert.That(result.SelectedXid).IsEqualTo(xid);
        }
        await Assert.That(fixture.Paths.Count(observed => observed == "/mount" + xid + "$doc")).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task VerifiedVersionMetadataChecksAccessBeforeRequestingAnAssociatedExternalUrl(
        bool collection, bool revoked)
    {
        const string versions = "/sets/manual/documents/intro/versions";
        const string url = "https://documents.example/retained";
        const string version = """{"artifacturl":"https://documents.example/retained"}""";
        var capture = $$"""
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{
              "versions":{"1":{{version}} }
            } } } } }
            """;
        await using var fixture = await Fixture.StartAsync(capture, "captured", projectedMetadata: version,
            collectionXid: versions, collectionJson: $$"""{"1":{{version}} }""");
        var deny = false;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token),
            canReadVersion: pin => !deny || pin.Version != DocumentVersion);
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback);
        deny = revoked;
        ValueTask<FederationReadResult> Read() => collection
            ? source.ReadVerifiedPublicationVersionsAsync(snapshot, versions)
            : source.ReadVerifiedPublicationEntityAsync(snapshot, ViewVersion);
        if (revoked)
        {
            var failure = await Assert.That(async () => await Read()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        }
        else
        {
            var result = await Read();
            var entity = collection ? result.Metadata.GetProperty("entities").GetProperty("1")
                : result.Metadata.GetProperty("entity");
            await Assert.That(entity.GetProperty("artifacturl").GetString()).IsEqualTo(url);
        }
        await Assert.That(fixture.Paths.Count(path => path.StartsWith("/mount" + versions, StringComparison.Ordinal)))
            .IsEqualTo(revoked ? 0 : 1);
    }

    [Test]
    [Arguments("matching", null)]
    [Arguments("changed-epoch", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("matching-default-marker", null)]
    [Arguments("wrong-default-marker", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("matching-counts", null)]
    [Arguments("wrong-group-count", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("wrong-version-count", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("bad-retained-count", FederationErrorCode.InvalidPackage)]
    [Arguments("orphaned-default", FederationErrorCode.InvalidPackage)]
    [Arguments("extra-version", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("corrupt-inline", FederationErrorCode.IntegrityError)]
    [Arguments("corrupt-inline-before-result", FederationErrorCode.IntegrityError)]
    [Arguments("matching-inline-null", FederationErrorCode.InvalidPackage)]
    [Arguments("base64-null", null)]
    [Arguments("invalid-inline-media-type", FederationErrorCode.InvalidPackage)]
    [Arguments("valid-inline-media-type", null)]
    [Arguments("revoked-inline", FederationErrorCode.PolicyDenied)]
    [Arguments("revoked-inline-before-result", FederationErrorCode.PolicyDenied)]
    [Arguments("missing-inline", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("orphaned-association", FederationErrorCode.InvalidPackage)]
    [Arguments("same-external", null)]
    [Arguments("revoked-external", FederationErrorCode.PolicyDenied)]
    [Arguments("added-external", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("changed-external", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("missing-external", FederationErrorCode.InconsistentSnapshot)]
    public async Task VerifiedPublicationExportChecksGraphAndInlineDocuments(string scenario, FederationErrorCode? error)
    {
        const string capture = """
            {"registryid":"captured","sets":{"manual":{"documents":{"intro":{
              "meta":{"defaultversionid":"1"},"versions":{"1":{"epoch":1}}
            }}}}}
            """;
        const string external = "https://documents.example/retained";
        var retained = JsonNode.Parse(capture)!.AsObject();
        if (scenario == "bad-retained-count") { retained["setscount"] = 2; }
        if (scenario == "orphaned-default")
        {
            retained["sets"]!["manual"]!["documents"]!["intro"]!["meta"]!["defaultversionid"] = "missing";
        }
        if (scenario == "orphaned-association")
        {
            retained["sets"]!["manual"]!["documents"]!["intro"]!["versions"]!.AsObject().Clear();
            retained["sets"]!["manual"]!["documents"]!["intro"]!.AsObject().Remove("meta");
        }
        if (scenario is "same-external" or "revoked-external" or "changed-external" or "missing-external")
        {
            retained["sets"]!["manual"]!["documents"]!["intro"]!["versions"]!["1"]!["artifacturl"] = external;
        }
        if (scenario is "invalid-inline-media-type" or "valid-inline-media-type")
        {
            retained["sets"]!["manual"]!["documents"]!["intro"]!["versions"]!["1"]!["contenttype"] =
                scenario == "invalid-inline-media-type" ? "application/*" : "application/octet-stream";
        }
        var export = retained.DeepClone().AsObject();
        export["xid"] = "/";
        export["self"] = "#";
        export["specversion"] = "1.0-rc4";
        if (scenario == "bad-retained-count") { export["setscount"] = 1; }
        var versions = export["sets"]!["manual"]!["documents"]!["intro"]!["versions"]!.AsObject();
        switch (scenario)
        {
            case "orphaned-association":
            case "missing-inline":
            case "same-external":
            case "revoked-external": break;
            case "matching-inline-null": versions["1"]!["artifact"] = null; break;
            case "base64-null": versions["1"]!["artifactbase64"] = "bnVsbA=="; break;
            case "added-external":
            case "changed-external": versions["1"]!["artifacturl"] = "https://documents.example/other"; break;
            case "missing-external": versions["1"]!.AsObject().Remove("artifacturl"); break;
            default:
                versions["1"]!["artifactbase64"] = Convert.ToBase64String(
                    scenario is "corrupt-inline" or "corrupt-inline-before-result" ? "altered document"u8 : "retained document"u8);
                break;
        }
        if (scenario == "changed-epoch") { versions["1"]!["epoch"] = 2; }
        if (scenario is "matching-default-marker" or "wrong-default-marker")
        {
            versions["1"]!["isdefault"] = scenario == "matching-default-marker";
        }
        if (scenario is "matching-counts" or "wrong-group-count" or "wrong-version-count")
        {
            export["setscount"] = scenario == "wrong-group-count" ? 2 : 1;
            export["sets"]!["manual"]!["documentscount"] = 1;
            export["sets"]!["manual"]!["documents"]!["intro"]!["versionscount"] =
                scenario == "wrong-version-count" ? 0 : 1;
        }
        if (scenario == "extra-version") { versions["2"] = new JsonObject(); }
        await using var fixture = await Fixture.StartAsync(retained.ToJsonString(), "captured", projectedExport: export.ToJsonString(),
            document: scenario is "matching-inline-null" or "base64-null" ? "null"u8.ToArray() : null);
        var deny = false;
        var client = new PublicationReadClient(async (access, token) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: token),
            canReadVersion: pin => !deny || pin.Version != DocumentVersion);
        var snapshot = await client.OpenChannelAsync(fixture.Access, Channel);
        deny = scenario is "revoked-inline" or "revoked-inline-before-result" or "revoked-external";
        var limits = scenario.EndsWith("-before-result", StringComparison.Ordinal)
            ? new FederationReadLimits(maxResultBytes: 1) : new FederationReadLimits();
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(fixture.Access.Endpoint + "/"), Loopback,
            new() { Limits = limits });
        if (error is { } expected)
        {
            var failure = await Assert.That(async () =>
                await source.ReadVerifiedPublicationExportAsync(snapshot)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
        }
        else
        {
            var result = await source.ReadVerifiedPublicationExportAsync(snapshot);
            await Assert.That(source.LastCapture!.IsExport).IsTrue();
            await Assert.That(source.LastCapture.VersionXids.Single()).IsEqualTo(ViewVersion);
            await Assert.That(source.LastCapture.RequestedSnapshotDigest).IsEqualTo(snapshot.OpenRecord.Snapshot.Digest);
            var version = result.Metadata.GetProperty("entity").GetProperty("sets").GetProperty("manual")
                .GetProperty("documents").GetProperty("intro").GetProperty("versions").GetProperty("1");
            if (scenario == "same-external")
            {
                await Assert.That(version.GetProperty("artifacturl").GetString()).IsEqualTo(external);
            }
            else if (scenario == "base64-null")
            {
                await Assert.That(version.GetProperty("artifactbase64").GetString()).IsEqualTo("bnVsbA==");
            }
            else
            {
                await Assert.That(version.GetProperty("artifactbase64").GetString())
                    .IsEqualTo(Convert.ToBase64String("retained document"u8));
            }
        }
        await Assert.That(fixture.Paths.Count(path => path == "/mount/export")).IsEqualTo(1);
        await Assert.That(fixture.Paths.Contains("/mount" + DocumentVersion)).IsFalse();
    }

    [Test]
    public async Task CancellingHttpContextWaitDoesNotOpenAnyPinnedBinding()
    {
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource<FederationDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new PublicationReadClient((_, _) => throw new InvalidOperationException("No binding may be opened."));
        var pending = PublicationHttpContext.OpenAdvertisedSnapshotAsync(new Uri("https://registry.example/snapshot/"),
            [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
            (_, _) => new(completion.Task), reader, cancellationToken: cancellation.Token).AsTask();
        try
        {
            cancellation.Cancel();
            await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
        }
        finally
        {
            completion.TrySetResult(new FederationDocument("{}"u8.ToArray()));
        }
    }

    [Test]
    public async Task EmptyHttpLinkFieldsStillConsumeThePublicationWorkBudget()
    {
        var seen = 0;
        var reader = new PublicationReadClient((_, _) => throw new InvalidOperationException("No binding may be opened."));
        var error = await Assert.That(async () => await PublicationHttpContext.OpenAdvertisedSnapshotAsync(
            new Uri("https://registry.example/snapshot/"), Fields(),
            (_, _) => throw new InvalidOperationException("No context may be fetched."),
            reader, new FederationReadBudget(new(maxWork: 8)))).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(seen).IsEqualTo(9);

        IEnumerable<string> Fields()
        {
            for (var index = 0; index < 64; index++)
            {
                seen++;
                yield return "";
            }
        }
    }

    [Test]
    public async Task OversizedHttpContextDoesNotOpenAnyPinnedBinding()
    {
        var reader = new PublicationReadClient((_, _) => throw new InvalidOperationException("No binding may be opened."));
        var budget = new FederationReadBudget(new(maxObjectBytes: 16));
        var failure = await Assert.That(async () => await PublicationHttpContext.OpenAdvertisedSnapshotAsync(
            new Uri("https://registry.example/snapshot/"), [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
            (_, _) => ValueTask.FromResult<FederationDocument?>(new(new byte[17])), reader, budget)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Requests).IsEqualTo(1L);
        await Assert.That(budget.ObjectsRead).IsEqualTo(1L);
    }

    [Test]
    [Arguments(false, FederationErrorCode.LimitExceeded)]
    [Arguments(true, FederationErrorCode.PolicyDenied)]
    public async Task HttpContextRequiresObjectBudgetAndCallerAdmissionBeforeOpeningPins(
        bool permitObject, FederationErrorCode expected)
    {
        var budget = new FederationReadBudget(new(maxObjects: 1));
        if (!permitObject) { budget.ChargeObject(); }
        var reader = new PublicationReadClient((_, _) => throw new InvalidOperationException("No binding may be opened."));
        var reads = 0;
        var failure = await Assert.That(async () => await PublicationHttpContext.OpenAdvertisedSnapshotAsync(
            new Uri("https://registry.example/snapshot/"), [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
            (_, _) =>
            {
                reads++;
                throw new UnauthorizedAccessException("Context not authorized.");
            }, reader, budget)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(expected);
        await Assert.That(reads).IsEqualTo(permitObject ? 1 : 0);
        await Assert.That(budget.Requests).IsEqualTo(permitObject ? 1L : 0L);
    }

    [Test]
    [Arguments("absent", FederationErrorCode.NotFound)]
    [Arguments("anchor", FederationErrorCode.NotFound)]
    [Arguments("wrong-case", FederationErrorCode.NotFound)]
    [Arguments("conflicting", FederationErrorCode.Ambiguous)]
    [Arguments("credentials", FederationErrorCode.PolicyDenied)]
    [Arguments("empty-userinfo", FederationErrorCode.PolicyDenied)]
    [Arguments("network-path-userinfo", FederationErrorCode.PolicyDenied)]
    [Arguments("reinterpreted-ipv4", FederationErrorCode.UnsupportedOperation)]
    [Arguments("missing-authority", FederationErrorCode.InvalidPackage)]
    [Arguments("non-http", FederationErrorCode.InvalidPackage)]
    public async Task UnusableHttpContextLinksDoNotAuthorizeAcquisition(string scenario, FederationErrorCode code)
    {
        var relation = PublicationHttpContext.Relation;
        var fields = scenario switch
        {
            "absent" => """<context>; rel="alternate" """,
            "anchor" => $"""<context>; rel="{relation}"; anchor="somewhere-else" """,
            "wrong-case" => $"""<context>; rel="{relation.ToUpperInvariant()}" """,
            "conflicting" => $"""<first>; rel="{relation}", <second>; rel="{relation}" """,
            "credentials" => $"""<https://user@context.example/record>; rel="{relation}" """,
            "empty-userinfo" => $"""<https://@context.example/record>; rel="{relation}" """,
            "network-path-userinfo" => $"""<//@context.example/record>; rel="{relation}" """,
            "reinterpreted-ipv4" => $"""<//192.0.2/record>; rel="{relation}" """,
            "missing-authority" => $"""<https:record>; rel="{relation}" """,
            _ => $"""<file:///record>; rel="{relation}" """
        };
        var reader = new PublicationReadClient((_, _) => throw new InvalidOperationException("No binding may be opened."));
        var failure = await Assert.That(async () => await PublicationHttpContext.OpenAdvertisedSnapshotAsync(
            new Uri("https://registry.example/snapshot/"), [fields],
            (_, _) => throw new InvalidOperationException("No context may be fetched."), reader)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task QueryOnlyPublicationContextLinkPreservesTheRootIpv6Scope()
    {
        var root = new Uri("https://[fe80::1%25scope]/snapshot/?view=old");
        Uri? observed = null;
        var client = new PublicationReadClient((_, _) => throw new InvalidOperationException("No binding may be opened."));
        var failure = await Assert.That(async () => await PublicationHttpContext.OpenAdvertisedSnapshotAsync(root,
            [$"""<?view=record>; rel="{PublicationHttpContext.Relation}" """],
            (destination, _) =>
            {
                observed = destination;
                return ValueTask.FromResult<FederationDocument?>(null);
            }, client)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(observed).IsNotNull();
        await Assert.That(observed!.IdnHost).IsEqualTo(root.IdnHost);
        await Assert.That(observed.Query).IsEqualTo("?view=record");
    }

    [Test]
    [Arguments("text/html", null, FederationErrorCode.InvalidPackage)]
    [Arguments("application/*+json", null, FederationErrorCode.InvalidPackage)]
    [Arguments("application/json; charset=utf-8; CHARSET=utf-16", null, FederationErrorCode.InvalidPackage)]
    [Arguments("application/json", "https://@context.example/record", FederationErrorCode.PolicyDenied)]
    [Arguments("application/json", "file:///record", FederationErrorCode.InvalidPackage)]
    [Arguments("application/json", "https://context.example/record#other", FederationErrorCode.InvalidPackage)]
    public async Task RejectedContextResponseMetadataStopsBeforeRecordParsing(
        string mediaType, string? origin, FederationErrorCode expected)
    {
        var client = new PublicationReadClient((_, _) => throw new InvalidOperationException("No binding may be opened."));
        var failure = await Assert.That(async () => await PublicationHttpContext.OpenAdvertisedSnapshotAsync(
            new Uri("https://registry.example/snapshot/"), [$"""<context>; rel="{PublicationHttpContext.Relation}" """],
            (_, _) => ValueTask.FromResult<FederationDocument?>(new("not JSON"u8, mediaType, documentOrigin: origin)), client))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task OpensPinnedSnapshotAndReopensItsRecordWithoutReselectingTheMovedChannel()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.AdvanceChannel = true;
        var budget = new FederationReadBudget();
        var client = new PublicationReadClient(async (access, cancellationToken) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, budget: budget,
                cancellationToken: cancellationToken));

        var opened = await client.OpenChannelAsync(fixture.Access, Channel);
        var bytes = await opened.ReadDocumentAsync(ViewVersion);
        var reopened = await client.OpenRecordAsync(opened.OpenRecord);

        await Assert.That(opened.OpenRecord.Channel!.Epoch).IsEqualTo(new BigInteger(17));
        await Assert.That(opened.OpenRecord.Channel.Resource).IsEqualTo(Channel);
        await Assert.That(opened.OpenRecord.Channel.Registry.Endpoint).IsEqualTo(fixture.Access.Endpoint);
        await Assert.That(opened.OpenRecord.Snapshot.Reference.Version).IsEqualTo(fixture.SnapshotVersion);
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.Registry)).IsTrue();
        await Assert.That(bytes.SequenceEqual(fixture.Document)).IsTrue();
        await Assert.That(reopened.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(reopened.GetExactRegistryBytes().SequenceEqual(fixture.Registry)).IsTrue();
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
        await Assert.That(fixture.Paths.Count(path => path == "/mount" + Channel + "/meta")).IsEqualTo(1);
        await Assert.That(fixture.Paths.Any(path => path.Contains("$doc", StringComparison.Ordinal))).IsFalse();
        await Assert.That(budget.Requests).IsGreaterThan(1);

        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);
        var next = await binding.ReadChannelMetadataAsync(Channel);
        await Assert.That(next.Epoch).IsEqualTo(new BigInteger(18));
        await Assert.That(next.Head.Reference.Version).IsEqualTo(fixture.NextSnapshotVersion);
        await Assert.That(next.Head.Digest).IsEqualTo(fixture.NextDigest);
        await Assert.That(next.Head.Size).IsEqualTo(fixture.NextManifest.Length);
    }

    [Test]
    public async Task KeepsExactAccessSpellingAndReturnsAnOwnedStream()
    {
        await using var fixture = await Fixture.StartAsync();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var access = fixture.Access with { Parameters = parameters };
        var binding = await HttpPublicationReadBinding.OpenAsync(access, Loopback);
        parameters.Add("later", "not selected");

        await Assert.That(binding.Access.Endpoint).IsEqualTo(access.Endpoint);
        await Assert.That(binding.Access.Endpoint.EndsWith('/')).IsFalse();
        await Assert.That(binding.Access.Parameters.Count).IsZero();
        await using var stream = await binding.OpenVersionDocumentAsync(DocumentVersion);
        await binding.DisposeAsync();
        await binding.DisposeAsync();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);

        await Assert.That(buffer.ToArray().SequenceEqual(fixture.Document)).IsTrue();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await binding.ReadChannelMetadataAsync(Channel));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await binding.OpenVersionDocumentAsync(DocumentVersion));
    }

    [Test]
    public async Task UsesCallerCredentialsForTheSelectedOriginWithoutRecordingThem()
    {
        await using var fixture = await Fixture.StartAsync();
        var options = new XRegistryHttpClientOptions
        {
            AllowLoopbackHttp = true,
            AuthorizationProvider = (_, _) =>
                ValueTask.FromResult<AuthenticationHeaderValue?>(new("Bearer", "test-token"))
        };
        var client = new PublicationReadClient(async (access, cancellationToken) =>
            await HttpPublicationReadBinding.OpenAsync(access, options, cancellationToken: cancellationToken));

        var opened = await client.OpenChannelAsync(fixture.Access, Channel);

        await Assert.That(fixture.Authorizations.Count).IsGreaterThan(0);
        await Assert.That(fixture.Authorizations.All(value => value == "Bearer test-token")).IsTrue();
        await Assert.That(Encoding.UTF8.GetString(opened.OpenRecord.GetExactBytes())
            .Contains("test-token", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    [Arguments("binding", FederationErrorCode.UnsupportedBinding)]
    [Arguments("parameters", FederationErrorCode.UnsupportedOperation)]
    [Arguments("endpoint", FederationErrorCode.InvalidPackage)]
    [Arguments("query", FederationErrorCode.InvalidPackage)]
    [Arguments("userinfo", FederationErrorCode.InvalidPackage)]
    public async Task RejectsInvalidAccessBeforeContactingTheRegistry(string field, FederationErrorCode expected)
    {
        await using var fixture = await Fixture.StartAsync();
        var access = field switch
        {
            "binding" => fixture.Access with { Binding = "opcua" },
            "parameters" => fixture.Access with { Parameters = new Dictionary<string, string> { ["extra"] = "value" } },
            "endpoint" => fixture.Access with { Endpoint = "/relative" },
            "query" => fixture.Access with { Endpoint = fixture.Access.Endpoint + "?view=1" },
            "userinfo" => fixture.Access with { Endpoint = "https://@example.test/root" },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await HttpPublicationReadBinding.OpenAsync(access, Loopback));

        await Assert.That(error!.Code).IsEqualTo(expected);
        await Assert.That(fixture.Paths.Count).IsZero();
    }

    [Test]
    [Arguments("17.0", "17")]
    [Arguments("170e-1", "17")]
    [Arguments("-0", "0")]
    [Arguments("4294967296", "4294967296")]
    public async Task ParsesTheChannelEpochAsAnExactNonNegativeInteger(string token, string expected)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.EditChannel(meta => meta["epoch"] = JsonNode.Parse(token));
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);

        var selected = await binding.ReadChannelMetadataAsync(Channel);

        await Assert.That(selected.Epoch).IsEqualTo(BigInteger.Parse(expected, CultureInfo.InvariantCulture));
        await Assert.That(selected.Scope).IsEqualTo(Scope);
        await Assert.That(selected.Head.Reference.Version).IsEqualTo(fixture.SnapshotVersion);
    }

    [Test]
    [Arguments("scope", "missing_property")]
    [Arguments("head", "missing_property")]
    [Arguments("epoch", "missing_property")]
    [Arguments("fraction", "invalid_epoch")]
    [Arguments("negative", "invalid_epoch")]
    [Arguments("digest", "invalid_digest")]
    [Arguments("uri", "invalid_uri")]
    public async Task RejectsMalformedChannelMetadataWithoutReadingDocuments(string field, string expected)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.EditChannel(meta =>
        {
            switch (field)
            {
                case "scope":
                case "head":
                case "epoch": meta.Remove(field); break;
                case "fraction": meta["epoch"] = JsonNode.Parse("1.5"); break;
                case "negative": meta["epoch"] = -1; break;
                case "digest": meta["head"]!["digest"] = "sha256:invalid"; break;
                case "uri": meta["scope"] = "/relative"; break;
                default: throw new ArgumentOutOfRangeException(nameof(field));
            }
        });
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);

        var error = await Assert.ThrowsAsync<PublicationException>(
            async () => await binding.ReadChannelMetadataAsync(Channel));

        await Assert.That(error!.Code).IsEqualTo(expected);
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
        await Assert.That(fixture.Paths.Any(path => path.Contains("/versions/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task RejectsDifferentChannelIdentityBeforeAcceptingItsMetadata()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.EditChannel(meta => meta["xid"] = "/publications/Team/channels/stable/meta");
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.ReadChannelMetadataAsync(Channel));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(fixture.Paths.Any(path => path.Contains("/versions/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("/publications/team/channels/stable$details")]
    [Arguments("/publications/team/objects/capture")]
    [Arguments("/publications/team/channels/stable/versions/1")]
    public async Task RejectsNonChannelPathsWithoutAnEntityRead(string target)
    {
        await using var fixture = await Fixture.StartAsync();
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);
        var before = fixture.Paths.Count;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.ReadChannelMetadataAsync(target));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(fixture.Paths.Count).IsEqualTo(before);
    }

    [Test]
    [Arguments("/unknown/team/objects/document/versions/content")]
    [Arguments("/publications/team/unknown/document/versions/content")]
    [Arguments("/publications/team/channels/stable/versions/content")]
    public async Task PublicationRejectsUndeclaredOrMetadataOnlyVersionsBeforeRetrieval(string xid)
    {
        await using var fixture = await Fixture.StartAsync();
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);
        var before = fixture.Paths.Count;
        var error = await Assert.ThrowsAsync<FederationException>(async () => await binding.OpenVersionDocumentAsync(xid));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That((error.InnerException as PublicationException)?.Code).IsEqualTo("invalid_version_xid");
        await Assert.That(fixture.Paths.Count).IsEqualTo(before);
    }

    [Test]
    public async Task RejectsResourceAndDetailsDocumentRequestsWithoutReadingThem()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);
        var before = fixture.Paths.Count;

        var resource = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.OpenVersionDocumentAsync("/publications/team/objects/document"));
        var details = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.OpenVersionDocumentAsync(DocumentVersion + "$details"));

        await Assert.That(resource!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(details!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(fixture.Paths.Count).IsEqualTo(before);
    }

    [Test]
    public async Task RejectsAnExactVersionResponseWithADifferentVersionHeader()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.VersionHeader = "Content";
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.OpenVersionDocumentAsync(DocumentVersion));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(fixture.Paths.Count(path => path == "/mount" + DocumentVersion)).IsEqualTo(1);
    }

    [Test]
    public async Task DoesNotFetchAnExternalDocumentRedirect()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.OpenVersionDocumentAsync("/publications/team/objects/external/versions/content"));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(fixture.Paths.Any(path => path == "/outside/document")).IsFalse();
        await Assert.That(fixture.Paths.Any(path => path.EndsWith("content$details", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task RejectsChangedBytesEvenWhenTheirLengthIsUnchanged()
    {
        await using var fixture = await Fixture.StartAsync();
        var client = new PublicationReadClient(async (access, cancellationToken) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: cancellationToken));
        var opened = await client.OpenChannelAsync(fixture.Access, Channel);
        fixture.CorruptDocument = true;

        var error = await Assert.ThrowsAsync<PublicationException>(
            async () => await opened.ReadDocumentAsync(ViewVersion));

        await Assert.That(error!.Code).IsEqualTo("digest_mismatch");
        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
    }

    [Test]
    public async Task SharedBudgetAppliesAcrossIndependentlyOpenedBindings()
    {
        await using var fixture = await Fixture.StartAsync();
        var budget = new FederationReadBudget(new FederationReadLimits(maxSources: 1));
        await using var first = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback, budget: budget);
        var before = fixture.Paths.Count;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback, budget: budget));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(fixture.Paths.Count).IsEqualTo(before);
    }

    [Test]
    public async Task CancellationStopsOpenAndReadsBeforeRequests()
    {
        await using var fixture = await Fixture.StartAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback, cancellationToken: cancellation.Token));
        await Assert.That(fixture.Paths.Count).IsZero();

        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);
        var before = fixture.Paths.Count;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await binding.ReadChannelMetadataAsync(Channel, cancellation.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await binding.OpenVersionDocumentAsync(DocumentVersion, cancellation.Token));
        await Assert.That(fixture.Paths.Count).IsEqualTo(before);
    }

    [Test]
    public async Task CancellationDuringChannelReadDoesNotReturnASelection()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.BlockChannel = true;
        await using var binding = await HttpPublicationReadBinding.OpenAsync(fixture.Access, Loopback);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var read = binding.ReadChannelMetadataAsync(Channel, cancellation.Token).AsTask();
            await fixture.ChannelEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await read);
        }
        finally
        {
            fixture.ReleaseChannel.TrySetResult();
        }

        await Assert.That(fixture.ChannelReads).IsEqualTo(1);
        await Assert.That(fixture.Paths.Any(path => path.Contains("/versions/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HttpAlternateRegistryRequiresBothItsOwnPinAndEquivalentMetadata(bool differentMetadata)
    {
        await using var origin = await Fixture.StartAsync(
            """{"registryid":"captured","model":{"groups":{}},"description":"manual"}""");
        await using var alternate = await Fixture.StartAsync(differentMetadata
            ? """{ "description": "changed", "model": {"groups":{}}, "registryid": "captured" }"""
            : """{ "description": "manual", "model": {"groups":{}}, "registryid": "captured" }""");
        var client = new PublicationReadClient(async (access, cancellationToken) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: cancellationToken));
        var original = await client.OpenChannelAsync(origin.Access, Channel);
        var descriptor = new PublicationByteDescriptor(new(alternate.Access, RegistryVersion),
            "sha256:" + Convert.ToHexString(SHA256.HashData(alternate.Registry)).ToLowerInvariant(), alternate.Registry.Length);
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal) { [ViewVersion] = DocumentVersion };

        if (differentMetadata)
        {
            var failure = await Assert.That(async () => await original.OpenAlternateBindingAsync(descriptor, mapping))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("registry_mapping_mismatch");
            await Assert.That(alternate.Paths.Contains("/mount" + DocumentVersion)).IsFalse();
        }
        else
        {
            var mapped = await original.OpenAlternateBindingAsync(descriptor, mapping);
            await Assert.That(mapped.GetExactRegistryBytes().SequenceEqual(origin.Registry)).IsTrue();
            await Assert.That(mapped.GetExactRegistryBytes().SequenceEqual(alternate.Registry)).IsFalse();
            await Assert.That((await mapped.ReadDocumentAsync(ViewVersion)).SequenceEqual(origin.Document)).IsTrue();
            var wrongPin = descriptor with { Digest = "sha256:" + new string('0', 64) };
            var failure = await Assert.That(async () => await original.OpenAlternateBindingAsync(wrongPin, mapping))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("digest_mismatch");
        }
        await Assert.That(alternate.ChannelReads).IsEqualTo(0);
    }

    [Test]
    public async Task VerifiedAlternateHttpBindingKeepsItsOwnOriginAndDoesNotReopenChannels()
    {
        await using var origin = await Fixture.StartAsync();
        await using var alternate = await Fixture.StartAsync();
        var client = new PublicationReadClient(async (access, cancellationToken) =>
            await HttpPublicationReadBinding.OpenAsync(access, Loopback, cancellationToken: cancellationToken));
        var opened = await client.OpenChannelAsync(origin.Access, Channel);
        origin.AdvanceChannel = true;
        var mapped = await opened.OpenAlternateBindingAsync(alternate.Access, RegistryVersion,
            new Dictionary<string, string>(StringComparer.Ordinal) { [ViewVersion] = DocumentVersion });
        await Assert.That(mapped.Manifest.SnapshotId).IsEqualTo(opened.Manifest.SnapshotId);
        await Assert.That(mapped.GetExactManifestBytes().SequenceEqual(origin.Manifest)).IsTrue();
        await Assert.That(mapped.GetExactManifestBytes().SequenceEqual(alternate.Manifest)).IsFalse();
        await Assert.That((await mapped.ReadDocumentAsync(ViewVersion)).SequenceEqual(origin.Document)).IsTrue();
        await Assert.That(origin.Paths.Contains("/mount" + DocumentVersion)).IsFalse();
        await Assert.That(alternate.Paths.Contains("/mount" + DocumentVersion)).IsTrue();
        await Assert.That(alternate.Paths.Contains("/mount" + alternate.SnapshotVersion)).IsFalse();

        alternate.CorruptDocument = true;
        var failure = await Assert.That(async () => await mapped.ReadDocumentAsync(ViewVersion)).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("digest_mismatch");
        await Assert.That(origin.Paths.Contains("/mount" + DocumentVersion)).IsFalse();
        await Assert.That(origin.ChannelReads).IsEqualTo(1);
        await Assert.That(alternate.ChannelReads).IsEqualTo(0);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private const string ModelSource = """
            {"groups":{"publications":{"singular":"publication","resources":{
              "channels":{"singular":"channel","hasdocument":false,"maxversions":1,
                "metaattributes":{"scope":"uri","head":{"type":"object","attributes":{
                  "reference":"any","digest":"string","size":"uinteger"}}}},
              "snapshots":{"singular":"snapshot"},
              "objects":{"singular":"object"}
            }}}}
            """;

        private WebApplication _app = null!;
        private string _channel = "";
        private string _nextChannel = "";
        private int _channelReads;

        public ConcurrentQueue<string> Paths { get; } = new();
        public ConcurrentQueue<string> Authorizations { get; } = new();
        public TaskCompletionSource ChannelEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseChannel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PublicationRegistryAccess Access { get; private set; } = null!;
        public byte[] Manifest { get; private set; } = [];
        public required byte[] Registry { get; init; }
        public required byte[] Document { get; init; }
        public byte[] NextManifest { get; } = "next manifest"u8.ToArray();
        public string SnapshotVersion { get; private set; } = "";
        public string NextSnapshotVersion { get; private set; } = "";
        public string NextDigest => Digest(NextManifest);
        public bool AdvanceChannel { get; set; }
        public bool BlockChannel { get; set; }
        public bool CorruptDocument { get; set; }
        public byte[]? ProjectedDocument { get; set; }
        public bool StreamProjectedDocument { get; set; }
        public bool GzipProjectedDocument { get; set; }
        public string? VersionHeader { get; set; }
        public Action? OnProjectedDocumentRead { get; set; }
        public Action<string>? OnJsonResponse { get; set; }
        public string? ProjectedDefaultVersion { get; set; }
        public int? ProjectedMetadataStatus { get; set; }
        public string? ProjectedMetadataProblem { get; set; }
        public Action? ProjectedMetadataRedirect { get; set; }
        public int? ProjectedContinuationStatus { get; set; }
        public string? ProjectedIsDefault { get; set; }
        public string? ProjectedEpoch { get; set; }
        public string ProjectedContentType { get; set; } = "application/octet-stream";
        public string ProjectedAliasTarget { get; set; } = "/sets/manual/documents/intro";
        public int ChannelReads => Volatile.Read(ref _channelReads);

        public static async Task<Fixture> StartAsync(string? registryJson = null, string? projectionRegistryId = null,
            string? projectedMetadata = null, string? metadataXid = null, string? lastVersionPage = null,
            string? collectionXid = null, string? collectionJson = null,
            string? projectedExport = null, bool serveProjectedAlias = false, string? additionalProjectedDocumentXid = null,
            string? requiredExtension = null, byte[]? document = null, string capture = "assembled")
        {
            var fixture = new Fixture
            {
                Registry = Encoding.UTF8.GetBytes(registryJson ?? """{"registryid":"captured"}"""),
                Document = document ?? "retained document"u8.ToArray()
            };
            var authoredModel = ModelSource;
            if (projectionRegistryId is not null)
            {
                var model = JsonNode.Parse(ModelSource)!.AsObject();
                model["groups"]!["sets"] = JsonNode.Parse("""{"singular":"set","resources":{"documents":{"singular":"artifact"}}}""");
                authoredModel = model.ToJsonString();
            }
            var effectiveModel = RegistryModel.Compile(RegistryJson.Parse(authoredModel))
                .EffectiveModel.RootElement.GetRawText();
            fixture._app = await HttpFederationReadSourceTests.StartAsync(app =>
            {
                app.MapGet("/mount/", (HttpContext context) => fixture.Json(context,
                    $$"""{"registryid":"{{projectionRegistryId ?? "source"}}","specversion":"1.0-rc4","xid":"/","epoch":1}"""));
                if (metadataXid == "/" && projectedMetadata is not null)
                {
                    app.MapGet("/mount/$doc", (HttpContext context) =>
                    {
                        var metadata = JsonNode.Parse(projectedMetadata)!.AsObject();
                        metadata["xid"] = "/";
                        metadata["self"] = "#";
                        metadata["specversion"] = "1.0-rc4";
                        return fixture.Json(context, metadata.ToJsonString());
                    });
                }
                app.MapGet("/mount/model", (HttpContext context) => fixture.Json(context, effectiveModel));
                app.MapGet("/mount/modelsource", (HttpContext context) => fixture.Json(context, authoredModel));
                if (serveProjectedAlias)
                {
                    app.MapGet("/mount/sets/manual/documents/alias/meta$doc", (HttpContext context) => fixture.Json(context,
                        $$"""{"xid":"/sets/manual/documents/alias/meta","self":"#","xref":"{{fixture.ProjectedAliasTarget}}"}"""));
                }
                if (collectionXid is not null && collectionJson is not null)
                {
                    var members = JsonNode.Parse(collectionJson)!.AsObject();
                    foreach (var member in members)
                    {
                        member.Value!["xid"] = collectionXid + "/" + member.Key;
                        member.Value["self"] = "#/" + member.Key;
                    }
                    var json = members.ToJsonString();
                    app.MapGet("/mount" + collectionXid + "$doc", (HttpContext context) => fixture.Json(context, json));
                }
                if (lastVersionPage is not null)
                {
                    const string versions = "/sets/manual/documents/intro/versions";
                    var last = JsonNode.Parse(lastVersionPage)!.AsObject();
                    foreach (var member in last)
                    {
                        member.Value!["xid"] = versions + "/" + member.Key;
                        member.Value["self"] = "#/" + member.Key;
                    }
                    var lastJson = last.ToJsonString();
                    app.MapGet("/mount" + versions + "$doc", (HttpContext context) =>
                    {
                        if (context.Request.Query.ContainsKey("page"))
                        {
                            if (fixture.ProjectedContinuationStatus is { } status)
                            {
                                fixture.Track(context);
                                return Results.StatusCode(status);
                            }
                            return fixture.Json(context, lastJson);
                        }
                        context.Response.Headers.Link = "<?page=last>;rel=next";
                        return fixture.Json(context, $$$"""{"1":{"epoch":1,"xid":"{{{versions}}}/1","self":"#/1"}}""");
                    });
                }
                if (projectedMetadata is not null && metadataXid != "/")
                {
                    var details = JsonNode.Parse(projectedMetadata)!.AsObject();
                    details["xid"] = metadataXid ?? ViewVersion;
                    details["self"] = "#";
                    app.MapGet("/mount" + (metadataXid ?? ViewVersion) + "$doc",
                        (HttpContext context) =>
                        {
                            if (fixture.ProjectedMetadataRedirect is { } revoke && !context.Request.Query.ContainsKey("redirected"))
                            {
                                fixture.Track(context);
                                revoke();
                                return Results.Redirect("?redirected=true");
                            }
                            if (fixture.ProjectedMetadataStatus is { } status)
                            {
                                if (fixture.ProjectedMetadataProblem is { } problem)
                                {
                                    fixture.Track(context);
                                    fixture.OnJsonResponse?.Invoke(context.Request.Path.Value!);
                                    return Results.Text(problem, "application/problem+json", statusCode: status);
                                }
                                fixture.Track(context);
                                return Results.StatusCode(status);
                            }
                            if (fixture.ProjectedDefaultVersion is not { } id) { return fixture.Json(context, details.ToJsonString()); }
                            var current = details.DeepClone();
                            current["defaultversionid"] = id;
                            return fixture.Json(context, current.ToJsonString());
                        });
                }
                if (projectionRegistryId is not null)
                {
                    app.MapGet("/mount/sets/manual/documents/intro/meta", () => HttpFederationReadSourceTests.Json(ViewMeta));
                    app.MapGet("/mount" + ViewVersion, (HttpContext context) =>
                    {
                        fixture.Track(context);
                        fixture.OnProjectedDocumentRead?.Invoke();
                        if (fixture.ProjectedIsDefault is { } marker) { context.Response.Headers["xRegistry-isdefault"] = marker; }
                        if (fixture.ProjectedEpoch is { } epoch) { context.Response.Headers["xRegistry-epoch"] = epoch; }
                        var bytes = (byte[])(fixture.ProjectedDocument ?? fixture.Document).Clone();
                        if (fixture.CorruptDocument) { bytes[0] ^= 1; }
                        if (fixture.GzipProjectedDocument)
                        {
                            using var compressed = new MemoryStream();
                            using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                            {
                                gzip.Write(bytes);
                            }
                            context.Response.Headers.ContentEncoding = "gzip";
                            return Results.Bytes(compressed.ToArray(), fixture.ProjectedContentType);
                        }
                        return fixture.StreamProjectedDocument
                            ? Results.Stream(async stream => await stream.WriteAsync(bytes, context.RequestAborted), fixture.ProjectedContentType)
                            : Results.Bytes(bytes, fixture.ProjectedContentType);
                    });
                }
                if (additionalProjectedDocumentXid is not null)
                {
                    app.MapGet("/mount" + additionalProjectedDocumentXid, (HttpContext context) =>
                    {
                        fixture.Track(context);
                        return Results.Bytes("unretained projection bytes"u8.ToArray(), "application/octet-stream");
                    });
                }
                app.MapGet("/mount/capabilities", (HttpContext context) => fixture.Json(context, projectedExport is null
                    ? """{"available":{"entities":{},"model":{},"modelsource":{}},"flags":[],"pagination":false}"""
                    : """{"available":{"entities":{},"model":{},"modelsource":{},"export":{}},"flags":[],"pagination":false}"""));
                if (projectedExport is not null)
                {
                    app.MapGet("/mount/export", (HttpContext context) => fixture.Json(context, projectedExport));
                }
                app.MapGet("/mount" + Channel + "/meta", async (HttpContext context) =>
                {
                    var count = Interlocked.Increment(ref fixture._channelReads);
                    if (fixture.BlockChannel)
                    {
                        fixture.ChannelEntered.TrySetResult();
                        await fixture.ReleaseChannel.Task;
                    }
                    return fixture.Json(context, fixture.AdvanceChannel && count > 1
                        ? fixture._nextChannel : fixture._channel);
                });
                app.MapGet("/mount/publications/team/snapshots/{id}/meta", (string id) =>
                    HttpFederationReadSourceTests.Json($$"""{"xid":"/publications/team/snapshots/{{Uri.EscapeDataString(id)}}/meta","defaultversionid":"manifest"}"""));
                app.MapGet("/mount/publications/team/objects/{id}/meta", (string id) =>
                    HttpFederationReadSourceTests.Json($$"""{"xid":"/publications/team/objects/{{Uri.EscapeDataString(id)}}/meta","defaultversionid":"content"}"""));
                app.MapGet("/mount/publications/team/snapshots/{id}/versions/manifest",
                    (HttpContext context, string id) =>
                    {
                        fixture.Track(context);
                        return id == RegistryPath.Parse(fixture.SnapshotVersion).ResourceId!.Value
                            ? Results.Bytes(fixture.Manifest, "application/json") : Results.NotFound();
                    });
                app.MapGet("/mount" + RegistryVersion, (HttpContext context) =>
                {
                    fixture.Track(context);
                    return Results.Bytes(fixture.Registry, "application/json");
                });
                app.MapGet("/mount" + DocumentVersion, (HttpContext context) =>
                {
                    fixture.Track(context);
                    var bytes = (byte[])fixture.Document.Clone();
                    if (fixture.CorruptDocument) { bytes[0] ^= 1; }
                    if (fixture.VersionHeader is not null)
                    {
                        context.Response.Headers["xRegistry-versionid"] = fixture.VersionHeader;
                    }
                    return Results.Bytes(bytes, "application/octet-stream");
                });
                app.MapGet("/mount/publications/team/objects/external/versions/content", (HttpContext context) =>
                {
                    fixture.Track(context);
                    context.Response.Headers.Location = fixture._app.Urls.Single() + "/outside/document";
                    return Results.StatusCode(303);
                });
                app.MapGet("/mount/publications/team/objects/external/versions/content$details",
                    (HttpContext context) => fixture.Json(context,
                        $$"""
                        {"xid":"/publications/team/objects/external/versions/content",
                         "self":"https://registry.example/publications/team/objects/external/versions/content$details",
                         "documenturl":"{{fixture._app.Urls.Single()}}/outside/document",
                         "objecturl":"{{fixture._app.Urls.Single()}}/outside/document"}
                        """));
                app.MapGet("/outside/document", (HttpContext context) =>
                {
                    fixture.Track(context);
                    return Results.Bytes("external"u8.ToArray());
                });
            });
            fixture.Initialize(requiredExtension, capture);
            return fixture;
        }

        public void EditChannel(Action<JsonObject> edit)
        {
            var meta = JsonNode.Parse(_channel)!.AsObject();
            edit(meta);
            _channel = meta.ToJsonString();
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();

        private void Initialize(string? requiredExtension, string capture)
        {
            var endpoint = _app.Urls.Single().TrimEnd('/') + "/mount";
            Access = new("http", endpoint, new Dictionary<string, string>(StringComparer.Ordinal));
            var manifest = new JsonObject
            {
                ["format"] = "xregistry-publication/1",
                ["scope"] = Scope,
                ["capture"] = capture,
                ["completeness"] = "linked",
                ["registry"] = Descriptor(RegistryVersion, Registry),
                ["documents"] = new JsonArray(new JsonObject
                {
                    ["viewVersion"] = ViewVersion,
                    ["originRegistry"] = "urn:example:origin",
                    ["originVersion"] = ViewVersion,
                    ["base"] = "urn:example:document",
                    ["content"] = Descriptor(DocumentVersion, Document)
                })
            };
            if (requiredExtension is not null)
            {
                manifest["extensions"] = new JsonObject { [requiredExtension] = Descriptor(DocumentVersion, Document) };
                manifest["requiredExtensions"] = new JsonArray(JsonValue.Create(requiredExtension));
            }
            Manifest = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            SnapshotVersion = "/publications/team/snapshots/" + Digest(Manifest)[7..] + "/versions/manifest";
            NextSnapshotVersion = "/publications/team/snapshots/" + Digest(NextManifest)[7..] + "/versions/manifest";
            _channel = ChannelMeta(SnapshotVersion, Manifest, 17).ToJsonString();
            _nextChannel = ChannelMeta(NextSnapshotVersion, NextManifest, 18).ToJsonString();
        }

        private JsonObject ChannelMeta(string version, byte[] bytes, int epoch) => new()
        {
            ["xid"] = Channel + "/meta",
            ["scope"] = Scope,
            ["epoch"] = epoch,
            ["head"] = Descriptor(version, bytes)
        };

        private JsonObject Descriptor(string version, byte[] bytes) => new()
        {
            ["reference"] = new JsonObject
            {
                ["registry"] = new JsonObject { ["binding"] = "http", ["endpoint"] = Access.Endpoint },
                ["version"] = version
            },
            ["digest"] = Digest(bytes),
            ["size"] = bytes.Length
        };

        private static string Digest(byte[] bytes) =>
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        private IResult Json(HttpContext context, string json)
        {
            Track(context);
            OnJsonResponse?.Invoke(context.Request.Path.Value!);
            return HttpFederationReadSourceTests.Json(json);
        }

        private void Track(HttpContext context)
        {
            Paths.Enqueue(context.Request.Path + context.Request.QueryString);
            Authorizations.Enqueue(context.Request.Headers.Authorization.ToString());
        }
    }
}
