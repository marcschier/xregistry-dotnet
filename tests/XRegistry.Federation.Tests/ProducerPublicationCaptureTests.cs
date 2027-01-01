// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Publication;
using XRegistry.Publication.Server;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace XRegistry.Federation.Tests;

public class ProducerPublicationCaptureTests
{
    [Test]
    public async Task CaptureRetainsExactDocumentsAndCallerEstablishedOriginsAcrossSources()
    {
        var first = Source("first");
        first.Source.AddGroup("g");
        first.Source.AddResource("g", "item", Versions("v1", "v2"), "v2");
        first.Source.AddAlias("g", "alias", "/gs/g/rs/item");
        var second = Source("second");
        second.Source.AddGroup("g");
        second.Source.AddResource("g", "item", Versions("v9"), "v9");
        second.Source.AddResource("g", "other", Versions("v1"));
        var budget = new FederationReadBudget();
        ProducerPublicationCapture capture;
        await using (var view = View(first, second, budget))
        {
            capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }

        await Assert.That(first.Closes).IsEqualTo(1);
        await Assert.That(second.Closes).IsEqualTo(1);
        await Assert.That(capture.Documents.Select(document => document.ViewVersionXid))
            .IsEquivalentTo(["/gs/g/rs/item/versions/v1", "/gs/g/rs/item/versions/v2",
                "/gs/g/rs/other/versions/v1"], StringComparer.Ordinal);
        await Assert.That(capture.Origins.Select(origin => origin.Name))
            .IsEquivalentTo(["first", "second"], StringComparer.Ordinal);
        await Assert.That(capture.Dependencies.Any(dependency => dependency.Source == "first" &&
            dependency.Path.EscapedPath == "/gs/g/rs/item/versions/v2")).IsTrue();
        await Assert.That(capture.Dependencies.Any(dependency => dependency.Source == "first" &&
            dependency.Path.EscapedPath == "/gs/g/rs/item")).IsTrue();
        await Assert.That(capture.Dependencies.Any(dependency => dependency.Source == "second" &&
            dependency.Path.EscapedPath == "/gs/g/rs/other")).IsTrue();
        await Assert.That(second.Source.Reads.Any(read => read.Operation == FederationOperation.Document &&
            read.Target.Contains("/item/", StringComparison.Ordinal))).IsFalse();

        var selected = capture.Documents.Single(document => document.ViewVersionXid == "/gs/g/rs/item/versions/v2");
        await Assert.That(selected.Selection.Source.Name).IsEqualTo("first");
        await Assert.That(selected.Selection.VersionXid).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(selected.Origin.Registry).IsEqualTo("urn:author:first");
        await Assert.That(selected.Origin.VersionXid).IsEqualTo("/original/o/files/first/versions/v2");
        await Assert.That(selected.Origin.Base).IsEqualTo("https://author.test/first/v2/");
        await Assert.That(selected.Document.Origin).IsEqualTo("https://author.test/first/v2/document");
        await Assert.That(Convert.ToHexString(await Bytes(selected.Document))).IsEqualTo("00FF0D0A");
        await Assert.That((await Bytes(capture.Documents.Single(document =>
            document.ViewVersionXid == "/gs/g/rs/item/versions/v1").Document)).Length).IsEqualTo(0);

        var mutableCopy = capture.GetExactRegistryBytes();
        mutableCopy[0] = 0;
        var graphBytes = capture.GetExactRegistryBytes();
        await Assert.That(graphBytes[0]).IsEqualTo((byte)'{');
        var documents = capture.Documents.ToDictionary(document => document.ViewVersionXid,
            document => document.Document, StringComparer.Ordinal);
        var retained = new CapturedRegistryReadSource(graphBytes, first.Source.Model,
            new("test", "urn:test:publication-capture", "revision", true), documents);
        var alias = await retained.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/alias"));
        await Assert.That(alias.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(Convert.ToHexString(await Bytes(alias.Document!))).IsEqualTo("00FF0D0A");
    }

    [Test]
    [Arguments("document-tree", false, false)]
    [Arguments("document-tree", true, true)]
    [Arguments("oci-layout", false, true)]
    [Arguments("oci-layout", true, false)]
    public async Task CapturedGraphRetainsOriginalFileRootSeparatelyFromGraphCommitment(
        string layout, bool immutableFileSystem, bool suppliedGraphCommitment)
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1"));
        ProducerPublicationCapture capture;
        await using (var view = View(source))
        {
            capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }

        var graphBytes = capture.GetExactRegistryBytes();
        var graphHash = Convert.ToHexString(SHA256.HashData(graphBytes)).ToLowerInvariant();
        var fileHash = new string('a', 64);
        var context = new NativeRegistryContext("file", "file:///capture/", "revision-1", true,
            suppliedGraphCommitment ? graphHash : null)
        {
            FileOrigin = new(layout, immutableFileSystem, fileHash),
            RequestedRevision = "selected",
        };
        var documents = capture.Documents.ToDictionary(document => document.ViewVersionXid,
            document => document.Document, StringComparer.Ordinal);
        var retained = new CapturedRegistryReadSource(graphBytes, source.Source.Model, context, documents);
        var metadata = await retained.ReadAsync(new(FederationOperation.Entity, "/gs/g/rs/item/versions/v1"));
        var document = await retained.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/item/versions/v1"));

        await Assert.That(graphHash).IsNotEqualTo(fileHash);
        foreach (var result in new[] { metadata, document })
        {
            await Assert.That(result.Context.RootSha256).IsEqualTo(graphHash);
            await Assert.That(result.Context.FileOrigin!.RootSha256).IsEqualTo(fileHash);
            await Assert.That(result.Context.FileOrigin.Layout).IsEqualTo(layout);
            await Assert.That(result.Context.FileOrigin.HasImmutableFileSystemSnapshot).IsEqualTo(immutableFileSystem);
            await Assert.That(result.Context.RequestedRevision).IsEqualTo("selected");
        }
        await Assert.That((await Bytes(document.Document!)).Length).IsEqualTo(0);
        var incorrect = new NativeRegistryContext("file", "file:///capture/", "revision-1", true, new string('b', 64))
        {
            FileOrigin = context.FileOrigin
        };
        var failure = await Assert.That(() => new CapturedRegistryReadSource(
            graphBytes, source.Source.Model, incorrect, documents)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
    }

    [Test]
    [Arguments("no-origin", FederationErrorCode.InvalidPackage)]
    [Arguments("missing-registry", FederationErrorCode.InvalidPackage)]
    [Arguments("relative-registry", FederationErrorCode.InvalidPackage)]
    [Arguments("credential-registry", FederationErrorCode.PolicyDenied)]
    [Arguments("different-registry", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("resource-origin", FederationErrorCode.InvalidPackage)]
    [Arguments("relative-base", FederationErrorCode.InvalidPackage)]
    [Arguments("different-base", FederationErrorCode.InconsistentSnapshot)]
    public async Task CaptureRejectsMissingInvalidOrContradictoryOriginData(string problem, FederationErrorCode code)
    {
        var source = Source("first");
        if (problem == "different-registry")
        {
            source.Source.Context = source.Source.Context with { RegistryUri = "urn:author:FIRST" };
        }
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1"));
        await using var view = View(source);
        var calls = 0;

        var failure = await Assert.That(async () =>
        {
            await view.CapturePublicationContentsAsync((_, _, _, _, _) =>
            {
                calls++;
                if (problem == "no-origin") { return ValueTask.FromResult<ProducerDocumentOrigin>(null!); }
                var registry = problem == "missing-registry" ? "" :
                    problem == "relative-registry" ? "/not-a-registry" :
                    problem == "credential-registry" ? "https://user:password@author.test/registry" : "urn:author:first";
                var version = problem == "resource-origin" ? "/original/o/files/first" :
                    "/original/o/files/first/versions/v1";
                var documentBase = problem == "relative-base" ? "relative/path" :
                    problem == "different-base" ? "https://other.test/base/" : "https://author.test/first/v1/";
                return ValueTask.FromResult(new ProducerDocumentOrigin(registry, version, documentBase));
            });
        }).Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingBytesOrDeniedReadsAbortWithoutUsingAShadowedSource(bool external)
    {
        var first = Source("first");
        first.Source.AddGroup("g");
        first.Source.AddResource("g", "item", Versions("v1", "v2"));
        if (external) { first.ExternalVersion = "v2"; }
        else { first.DeniedVersion = "v2"; }
        var second = Source("second");
        second.Source.AddGroup("g");
        second.Source.AddResource("g", "item", Versions("v1", "v2"));
        var calls = 0;
        await using var view = View(first, second);

        var failure = await Assert.That(async () =>
        {
            await view.CapturePublicationContentsAsync((xid, selection, document, budget, token) =>
            {
                calls++;
                return ResolveOrigin(xid, selection, document, budget, token);
            });
        }).Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(external
            ? FederationErrorCode.UnsupportedOperation : FederationErrorCode.PolicyDenied);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(second.Source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task CancellationDuringOriginResolutionStopsBeforeAnotherDocument()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"));
        using var cancellation = new CancellationTokenSource();
        await using var view = View(source);

        await Assert.That(async () =>
        {
            await view.CapturePublicationContentsAsync((xid, selection, document, budget, token) =>
            {
                var origin = ResolveOrigin(xid, selection, document, budget, token);
                cancellation.Cancel();
                return origin;
            }, cancellation.Token);
        }).Throws<OperationCanceledException>();

        await Assert.That(source.Source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    public async Task ContextChangeDuringOriginResolutionInvalidatesTheCapture()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1"));
        await using var view = View(source);

        var failure = await Assert.That(async () =>
        {
            await view.CapturePublicationContentsAsync((xid, selection, document, budget, token) =>
            {
                var origin = ResolveOrigin(xid, selection, document, budget, token);
                source.Changed = true;
                return origin;
            });
        }).Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task OriginResolutionFailureStopsBeforeLaterVersionsAndLeavesTheViewReusable()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2", "v3"));
        await using var view = View(source);
        var calls = 0;

        var failure = await Assert.That(async () =>
        {
            await view.CapturePublicationContentsAsync((xid, selection, document, budget, token) =>
            {
                calls++;
                if (xid.EndsWith("/v2", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Origin unavailable.");
                }
                return ResolveOrigin(xid, selection, document, budget, token);
            });
        }).Throws<InvalidOperationException>();

        await Assert.That(failure!.Message).IsEqualTo("Origin unavailable.");
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(source.Source.Reads.Any(read => read.Operation == FederationOperation.Document &&
            read.Target.EndsWith("/v3", StringComparison.Ordinal))).IsFalse();

        var recovered = await view.CapturePublicationContentsAsync(ResolveOrigin);
        await Assert.That(recovered.Documents.Count).IsEqualTo(3);
    }

    [Test]
    public async Task OriginResolverCannotReenterTheViewAndTheViewRemainsUsable()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1"));
        await using var view = View(source);

        var failure = await Assert.That(async () =>
        {
            await view.CapturePublicationContentsAsync(async (xid, selection, document, budget, token) =>
            {
                await view.ReadAsync(RegistryPath.Parse("/gs/g"), token);
                return await ResolveOrigin(xid, selection, document, budget, token);
            });
        }).Throws<InvalidOperationException>();

        await Assert.That(failure!.Message).IsEqualTo("A producer view permits one active read.");
        var recovered = await view.CapturePublicationContentsAsync(ResolveOrigin);
        await Assert.That(recovered.Documents.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CancellationDiscardsAnOriginCallbackThatDoesNotObserveTheToken()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"));
        await using var view = View(source);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<ProducerDocumentOrigin>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = view.CapturePublicationContentsAsync((_, _, _, _, _) =>
        {
            entered.SetResult();
            return new(late.Task);
        }, cancellation.Token).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            var failure = await Assert.That(async () => await capture.WaitAsync(TimeSpan.FromSeconds(5)))
                .Throws<OperationCanceledException>();
            await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
            await Assert.That(source.Source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        }
        finally
        {
            late.TrySetCanceled();
        }

        var recovered = await view.CapturePublicationContentsAsync(ResolveOrigin);
        await Assert.That(recovered.Documents.Count).IsEqualTo(2);
    }

    [Test]
    public async Task RejectedOriginAdmissionDoesNotChargeBytes()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1"));
        var budget = new FederationReadBudget();
        await using var view = View(source, budget: budget);
        long beforeOrigin = -1;
        var failure = await Assert.That(async () =>
            await view.CapturePublicationContentsAsync((xid, selection, document, callbackBudget, token) =>
            {
                beforeOrigin = callbackBudget.BytesRead;
                callbackBudget.ChargeObjects(callbackBudget.Limits.MaxObjects - callbackBudget.ObjectsRead);
                return ResolveOrigin(xid, selection, document, callbackBudget, token);
            })).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeOrigin).IsGreaterThan(0L);
        await Assert.That(budget.BytesRead).IsEqualTo(beforeOrigin);
    }

    [Test]
    public async Task OriginResolverUsesTheCaptureBudgetAndStopsOnExhaustion()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"));
        var budget = new FederationReadBudget();
        await using var view = View(source, budget: budget);
        var sameBudget = false;
        var calls = 0;

        var failure = await Assert.That(async () =>
        {
            await view.CapturePublicationContentsAsync((_, _, _, callbackBudget, _) =>
            {
                calls++;
                sameBudget = ReferenceEquals(budget, callbackBudget);
                callbackBudget.ChargeWork(callbackBudget.Limits.MaxWork);
                throw new InvalidOperationException("The budget charge should reject first.");
            });
        }).Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(sameBudget).IsTrue();
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(source.Source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task GraphAndDocumentReadsShareTheInclusiveRequestBudget(int difference)
    {
        var baselineSource = Source("first");
        baselineSource.Source.AddGroup("g");
        baselineSource.Source.AddResource("g", "item", Versions("v1", "v2"));
        var baseline = new FederationReadBudget();
        await using (var view = View(baselineSource, budget: baseline))
        {
            _ = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"));
        var budget = new FederationReadBudget(new(maxRequests: baseline.Requests + difference));
        await using var bounded = View(source, budget: budget);

        if (difference < 0)
        {
            var failure = await Assert.That(async () => await bounded.CapturePublicationContentsAsync(ResolveOrigin))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var capture = await bounded.CapturePublicationContentsAsync(ResolveOrigin);
            await Assert.That(capture.Documents.Count).IsEqualTo(2);
            await Assert.That(budget.Requests).IsEqualTo(baseline.Requests);
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task GraphDocumentsAndOriginsShareTheInclusiveByteBudget(int difference)
    {
        var baselineSource = Source("first");
        baselineSource.Source.AddGroup("g");
        baselineSource.Source.AddResource("g", "item", Versions("v1", "v2"));
        var baseline = new FederationReadBudget();
        await using (var view = View(baselineSource, budget: baseline))
        {
            _ = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"));
        var budget = new FederationReadBudget(new(maxTotalBytes: baseline.BytesRead + difference));
        await using var bounded = View(source, budget: budget);

        if (difference < 0)
        {
            var failure = await Assert.That(async () => await bounded.CapturePublicationContentsAsync(ResolveOrigin))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var capture = await bounded.CapturePublicationContentsAsync(ResolveOrigin);
            await Assert.That(capture.Documents.Count).IsEqualTo(2);
            await Assert.That(budget.BytesRead).IsEqualTo(baseline.BytesRead);
        }
    }

    [Test]
    public async Task CaptureDoesNotResolveOriginsWhenThereAreNoDocumentVersions()
    {
        var source = Source("first");
        source.Source.AddGroup("empty");
        var calls = 0;
        await using var view = View(source);

        var capture = await view.CapturePublicationContentsAsync((_, _, _, _, _) =>
        {
            calls++;
            throw new InvalidOperationException("There is no document to identify.");
        });

        await Assert.That(capture.Documents).IsEmpty();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task CallerEstablishedBaseIsRetainedWhenTheSourceDoesNotSupplyOne()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v2"), "v2");
        source.OmitBase = true;
        await using var view = View(source);

        var capture = await view.CapturePublicationContentsAsync((_, _, _, _, _) =>
            ValueTask.FromResult(new ProducerDocumentOrigin("urn:author:first",
                "/original/o/files/first/versions/v2", "https://author.test/base/")));

        var document = capture.Documents.Single();
        await Assert.That(document.Origin.Base).IsEqualTo("https://author.test/base/");
        await Assert.That(document.Document.Base).IsEqualTo("https://author.test/base/");
        await Assert.That(document.Document.Origin).IsEqualTo("https://author.test/first/v2/document");
        await Assert.That(document.Document.ContentType).IsEqualTo("application/octet-stream");
        await Assert.That(Convert.ToHexString(await Bytes(document.Document))).IsEqualTo("00FF0D0A");
    }

    [Test]
    public async Task SourceSnapshotPreparationRequiresOneMatchingImmutableSourceAndRetainsItsEvidence()
    {
        const string uri = "urn:example:source-provenance";
        const string scope = "urn:example:release";
        const string collection = "/publications/team/objects";
        var storage = new PublicationRegistryAccess("http", "https://publication.test/registry",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var original = Source("first");
        original.Source.AddGroup("g");
        original.Source.AddResource("g", "item", Versions("v1"));
        await using var liveView = View(original);
        var live = await liveView.CapturePublicationContentsAsync(ResolveOrigin);
        var retained = new CapturedRegistryReadSource(live.GetExactRegistryBytes(), original.Model,
            new("test", "urn:example:pinned-registry", "revision-1", true),
            live.Documents.ToDictionary(item => item.ViewVersionXid, item => item.Document, StringComparer.Ordinal));
        await using var immutableView = new ProducerRegistryView(original.Model, new("https://view.test/registry"), "view",
            [Register("pinned")]);
        var capture = await immutableView.CapturePublicationContentsAsync(ResolveOrigin);
        await using var compositeView = new ProducerRegistryView(original.Model, new("https://view.test/registry"), "view",
            [Register("pinned"), Register("other")]);
        var composite = await compositeView.CapturePublicationContentsAsync(ResolveOrigin);
        await Assert.That(composite.Origins.Count).IsEqualTo(1);
        var calls = 0;
        string? mismatchedField = null;
        byte[] bytes = [];
        FederationDocument Encode(ProducerSourceSnapshotProvenanceInput input, FederationReadBudget _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (input.Source != retained.Context) { throw new InvalidOperationException("The selected source changed."); }
            calls++;
            var evidence = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                Write("source", input.Source.Source);
                Write("revision", input.Source.Revision);
                Write("scope", input.Scope);
                Write("registry", input.Registry.Digest);
                Write("document", input.Documents.Single().Content.Digest);
                writer.WriteEndObject();

                void Write(string field, string? value) =>
                    writer.WriteString(field, mismatchedField == field ? "unrelated" : value);
            });
            bytes = System.Text.Encoding.UTF8.GetBytes(evidence.RootElement.GetRawText());
            return new FederationDocument(bytes);
        }

        var mutable = await Assert.That(() => live.PrepareSourceSnapshotOffline(scope, storage, collection,
            original.Context, uri, Encode)).Throws<FederationException>();
        await Assert.That(mutable!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        var different = await Assert.That(() => capture.PrepareSourceSnapshotOffline(scope, storage, collection,
            new("test", "urn:example:pinned-registry", "revision-2", true), uri, Encode)).Throws<FederationException>();
        await Assert.That(different!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        var multiple = await Assert.That(() => composite.PrepareSourceSnapshotOffline(scope, storage, collection,
            retained.Context, uri, Encode)).Throws<FederationException>();
        await Assert.That(multiple!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        var invalidScope = await Assert.That(() => capture.PrepareSourceSnapshotOffline("relative", storage, collection,
            retained.Context, uri, Encode)).Throws<PublicationException>();
        await Assert.That(invalidScope!.Code).IsEqualTo("invalid_uri");
        await Assert.That(invalidScope.Path).IsEqualTo("/scope");
        var unpinnedStorage = await Assert.That(() => capture.PrepareSourceSnapshotOffline(scope,
            storage with { Binding = "git" }, collection, retained.Context, uri, Encode)).Throws<PublicationException>();
        await Assert.That(unpinnedStorage!.Code).IsEqualTo("unpinned_reference");
        await Assert.That(unpinnedStorage.Path).IsEqualTo("/reference/registry/parameters/revision");
        var invalidExtension = await Assert.That(() => capture.PrepareSourceSnapshotOffline(scope, storage, collection,
            retained.Context, "https://example.test/provenance/caf\u00e9", Encode)).Throws<PublicationException>();
        await Assert.That(invalidExtension!.Code).IsEqualTo("invalid_uri");
        await Assert.That(invalidExtension.Path).IsEqualTo("/extensions");
        var ordinaryBudget = new FederationReadBudget();
        await Assert.That(capture.PrepareOffline(scope, storage, collection, ordinaryBudget).Manifest.Capture)
            .IsEqualTo("live-observation");
        var noProvenanceSlot = new FederationReadBudget(new(maxObjects: ordinaryBudget.ObjectsRead));
        var exhausted = await Assert.That(() => capture.PrepareSourceSnapshotOffline(scope, storage, collection,
            retained.Context, uri, Encode, noProvenanceSlot)).Throws<FederationException>();
        await Assert.That(exhausted!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var bytesBeforeProvenance = ordinaryBudget.BytesRead + System.Text.Encoding.UTF8.GetByteCount(uri);
        await Assert.That(noProvenanceSlot.BytesRead).IsEqualTo(bytesBeforeProvenance);
        var noProvenanceBytes = new FederationReadBudget(new(maxTotalBytes: bytesBeforeProvenance));
        var byteExhausted = await Assert.That(() => capture.PrepareSourceSnapshotOffline(scope, storage, collection,
            retained.Context, uri, Encode, noProvenanceBytes)).Throws<FederationException>();
        await Assert.That(byteExhausted!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(noProvenanceBytes.ObjectsRead).IsEqualTo(ordinaryBudget.ObjectsRead);
        await Assert.That(calls).IsZero();
        var empty = await Assert.That(() => capture.PrepareSourceSnapshotOffline(scope, storage, collection,
            retained.Context, uri, static (_, _, _) => new FederationDocument([]))).Throws<FederationException>();
        await Assert.That(empty!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);

        var exactBudget = new FederationReadBudget(new(maxObjects: ordinaryBudget.ObjectsRead + 1));
        var prepared = capture.PrepareSourceSnapshotOffline(scope, storage, collection, retained.Context, uri, Encode, exactBudget);
        await Assert.That(exactBudget.ObjectsRead).IsEqualTo(ordinaryBudget.ObjectsRead + 1);
        await Assert.That(exactBudget.BytesRead).IsEqualTo(bytesBeforeProvenance + bytes.Length);
        var descriptor = prepared.Manifest.Extensions[uri];
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(prepared.Manifest.Capture).IsEqualTo("source-snapshot");
        await Assert.That(prepared.Manifest.RequiredExtensions.Single()).IsEqualTo(uri);
        var evidence = prepared.Objects.Single(item => item.Descriptor.Reference.Version == descriptor.Reference.Version);
        PublicationIntegrity.Verify(evidence.GetExactBytes(), descriptor);
        await Assert.That(evidence.GetExactBytes().SequenceEqual(bytes)).IsTrue();

        var validator = new SourceSnapshotEvidenceValidator(uri);
        var opened = await Open(prepared, validator);
        await Assert.That(opened.Manifest.SnapshotId).IsEqualTo(prepared.Manifest.SnapshotId);
        await Assert.That(validator.Evidence!.SequenceEqual(bytes)).IsTrue();

        await Assert.That(EvidenceWork(256) - EvidenceWork(128)).IsEqualTo(128L);

        long EvidenceWork(int size)
        {
            var budget = new FederationReadBudget();
            var before = 0L;
            _ = capture.PrepareSourceSnapshotOffline(scope, storage, collection, retained.Context, uri, (_, current, _) =>
            {
                before = current.Work;
                return new FederationDocument(new byte[size]);
            }, budget);
            return budget.Work - before;
        }

        foreach (var field in new[] { "source", "revision", "scope", "registry", "document" })
        {
            mismatchedField = field;
            var unrelated = capture.PrepareSourceSnapshotOffline(scope, storage, collection, retained.Context, uri, Encode);
            var rejection = await Assert.That(async () => await Open(unrelated, new SourceSnapshotEvidenceValidator(uri)))
                .Throws<InvalidDataException>();
            await Assert.That(rejection!.Message).Contains("exact capture");
        }

        FederationSourceRegistration Register(string name) =>
            new(name, FederationRepresentation.DocumentView,
                (_, _) => ValueTask.FromResult(new FederationSourceLease(retained, static () => ValueTask.CompletedTask)));

        ValueTask<PublicationOpenedSnapshot> Open(ProducerPreparedPublication candidate, SourceSnapshotEvidenceValidator required)
        {
            var manifestBytes = candidate.Manifest.GetExactBytes();
            var snapshot = new PublicationByteDescriptor(new(storage,
                "/publications/team/snapshots/" + candidate.Manifest.SnapshotId + "/versions/manifest"),
                "sha256:" + candidate.Manifest.SnapshotId, manifestBytes.Length);
            var objects = candidate.Objects.ToDictionary(item => item.Descriptor.Reference.Version,
                item => item.GetExactBytes(), StringComparer.Ordinal);
            objects.Add(snapshot.Reference.Version, manifestBytes);
            var client = new PublicationReadClient((access, _) =>
                ValueTask.FromResult<IPublicationReadBinding>(new MemoryPublicationBinding(access, objects, [])),
                extensionValidators: [required], requireAtomicSourceCapture: true);
            return client.OpenSnapshotAsync(snapshot);
        }
    }

    [Test]
    public async Task PreparedCandidateHashesAcrossChunkBoundariesWithoutChangingExactBytes()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1"));
        var json = "{\"value\":\"" + new string('x', 128 * 1024 + 1) + "\"}\n";
        var payload = System.Text.Encoding.UTF8.GetBytes(json);
        source.JsonDocumentBytes = payload;
        source.Source.Entities["/gs/g/rs/item/versions/v1"]["contenttype"] = "application/json";
        await using var view = View(source);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        var prepared = capture.PrepareOffline("urn:example:release",
            new("http", "https://publication.test/registry", new Dictionary<string, string>(StringComparer.Ordinal)),
            "/publications/team/objects");

        var descriptor = prepared.Manifest.Documents.Single().Content;
        await Assert.That(descriptor.Digest).IsEqualTo("sha256:" + Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant());
        var retained = prepared.Objects.Single(item => item.Descriptor.Reference.Version == descriptor.Reference.Version);
        await Assert.That(retained.GetExactBytes().SequenceEqual(payload)).IsTrue();
    }

    [Test]
    public async Task PreparedCandidateRetainsExactBytesOriginsAndCanBeReopenedOffline()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2", "v3"), "v2");
        source.Source.AddAlias("g", "alias", "/gs/g/rs/item");
        ProducerPublicationCapture capture;
        await using (var view = View(source))
        {
            capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var access = new PublicationRegistryAccess("http", "https://publication.test/registry", parameters);
        var prepared = capture.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var repeated = capture.PrepareOffline("urn:example:release", access, "/publications/team/objects");

        await Assert.That(prepared.Manifest.Capture).IsEqualTo("live-observation");
        await Assert.That(prepared.Manifest.Completeness).IsEqualTo("offline-complete");
        await Assert.That(prepared.Manifest.GetExactBytes().SequenceEqual(repeated.Manifest.GetExactBytes())).IsTrue();
        await Assert.That(prepared.Manifest.Documents.Count).IsEqualTo(3);
        await Assert.That(prepared.Objects.Count).IsEqualTo(3);
        var second = prepared.Manifest.Documents.Single(item => item.ViewVersion.EndsWith("/v2", StringComparison.Ordinal));
        var third = prepared.Manifest.Documents.Single(item => item.ViewVersion.EndsWith("/v3", StringComparison.Ordinal));
        await Assert.That(second.OriginRegistry).IsEqualTo("urn:author:first");
        await Assert.That(second.OriginVersion).IsEqualTo("/original/o/files/first/versions/v2");
        await Assert.That(second.Base).IsEqualTo("https://author.test/first/v2/");
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(second.Content, third.Content)).IsTrue();
        foreach (var item in prepared.Objects)
        {
            var bytes = item.GetExactBytes();
            PublicationIntegrity.Verify(bytes, item.Descriptor);
            var path = RegistryPath.Parse(item.Descriptor.Reference.Version);
            await Assert.That(path.ResourceType).IsEqualTo("objects");
            await Assert.That(path.ResourceId!.Value).IsEqualTo(item.Descriptor.Digest["sha256:".Length..]);
            await Assert.That(path.VersionId!.Value).IsEqualTo("content");
            if (bytes.Length != 0)
            {
                var original = bytes[0];
                bytes[0] ^= 0xff;
                await Assert.That(item.GetExactBytes()[0]).IsEqualTo(original);
            }
        }
        parameters.Add("later", "change");
        await Assert.That(prepared.Manifest.Registry.Reference.Registry.Parameters.Count).IsEqualTo(0);

        var manifestBytes = prepared.Manifest.GetExactBytes();
        var snapshot = new PublicationByteDescriptor(new(prepared.Manifest.Registry.Reference.Registry,
            "/publications/team/snapshots/" + prepared.Manifest.SnapshotId + "/versions/manifest"),
            "sha256:" + Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant(), manifestBytes.Length);
        var objects = prepared.Objects.ToDictionary(item => item.Descriptor.Reference.Version,
            item => item.GetExactBytes(), StringComparer.Ordinal);
        objects.Add(snapshot.Reference.Version, manifestBytes);
        var openedVersions = new List<string>();
        var client = new PublicationReadClient((registry, _) => ValueTask.FromResult<IPublicationReadBinding>(
            new MemoryPublicationBinding(registry, objects, openedVersions)));
        var record = PublicationOpenRecord.Create(prepared.Manifest.Scope, snapshot, prepared.Manifest.Registry,
            prepared.Manifest.Completeness);
        var opened = await client.OpenRecordAsync(record);
        var sourceVersion = RegistryPath.Parse("/gs/g/rs/item/versions/v2");
        var destination = RegistryPath.Parse("/gs/destination/rs/item/versions/v9");
        var beforeDeployment = openedVersions.Count;
        await Assert.That(beforeDeployment).IsEqualTo(2);
        var permitted = false;
        ValueTask<bool> Authorize(PublicationOpenRecord pin, RegistryPath version, RegistryPath path, CancellationToken _)
        {
            if (pin.Snapshot.Digest != record.Snapshot.Digest ||
                version.ToXid() != sourceVersion.ToXid() || path.ToXid() != destination.ToXid())
            {
                throw new InvalidOperationException("Redistribution policy received the wrong immutable source or destination.");
            }
            return ValueTask.FromResult(permitted);
        }
        ValueTask<HttpsDeploymentMapping> Prepare() => HttpsDeploymentMapping.FromPublicationAsync(opened, sourceVersion,
            destination, "publication-mapping", ["name"], Authorize, continuityVerified: true, independentlyNew: true);
        var notPermitted = await Assert.That(async () => await Prepare()).Throws<FederationException>();
        await Assert.That(notPermitted!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);

        using (var cancellation = new CancellationTokenSource())
        {
            var policy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = HttpsDeploymentMapping.FromPublicationAsync(opened, sourceVersion, destination,
                "publication-mapping", ["name"], (_, _, _, _) => new(policy.Task),
                continuityVerified: true, independentlyNew: true, cancellationToken: cancellation.Token).AsTask();
            try
            {
                cancellation.Cancel();
                await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)))
                    .Throws<OperationCanceledException>();
                await Assert.That(openedVersions.Count).IsEqualTo(beforeDeployment);
            }
            finally
            {
                policy.TrySetResult(true);
            }
        }

        permitted = true;
        var mapping = await Prepare();
        await Assert.That(openedVersions.Count).IsEqualTo(beforeDeployment);
        await Assert.That(mapping.Publication!.Snapshot.Digest).IsEqualTo(record.Snapshot.Digest);
        await Assert.That(mapping.SourceVersion.ToXid()).IsEqualTo(sourceVersion.ToXid());
        await Assert.That(mapping.Item.Desired.Descriptor)
            .IsEqualTo(new DeploymentDescriptor(4, second.Content.Digest, "application/octet-stream"));
        var contentKey = second.Content.Reference.Version;
        await VerifyDeploymentAsync(mapping, objects, contentKey, allowed => permitted = allowed);
        await Assert.That(openedVersions.Skip(beforeDeployment)
            .SequenceEqual([contentKey, contentKey, contentKey, contentKey])).IsTrue();

        string? deniedVersion = null;
        var revocationReads = new List<string>();
        var revocableClient = new PublicationReadClient((registry, _) => ValueTask.FromResult<IPublicationReadBinding>(
            new MemoryPublicationBinding(registry, objects, revocationReads)),
            canReadVersion: reference => reference.Version != deniedVersion);
        var revocableSnapshot = await revocableClient.OpenRecordAsync(record);
        var revocableMapping = await PrepareWithAssociationAsync(revocableSnapshot);
        foreach (var pin in new[] { record.Registry.Reference.Version, contentKey })
        {
            deniedVersion = pin;
            var sourceDenied = await Assert.That(async () =>
                await revocableMapping.Item.AuthorizeSource!(CancellationToken.None)).Throws<FederationException>();
            await Assert.That(sourceDenied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            var bytesDenied = await Assert.That(async () =>
                await revocableMapping.Item.OpenSourceDocument!(CancellationToken.None)).Throws<FederationException>();
            await Assert.That(bytesDenied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        }
        await Assert.That(revocationReads.SequenceEqual([record.Snapshot.Reference.Version, record.Registry.Reference.Version])).IsTrue();
        deniedVersion = null;
        await VerifyDeploymentAsync(revocableMapping, objects, contentKey,
            allowed => deniedVersion = allowed ? null : contentKey, revokeDuringFinalInspection: true);

        var equivalent = await OpenWithAssociationAsync("/gs/g/rs/item/versions/%762");
        var equivalentMapping = await PrepareWithAssociationAsync(equivalent);
        await using (var document = await equivalentMapping.Item.OpenSourceDocument!(CancellationToken.None))
        using (var content = new MemoryStream())
        {
            await document.CopyToAsync(content);
            await Assert.That(Convert.ToHexString(content.ToArray())).IsEqualTo("00FF0D0A");
        }
        var differentVersion = await OpenWithAssociationAsync("/gs/g/rs/item/versions/V2");
        var mismatch = await Assert.That(async () => await PrepareWithAssociationAsync(differentVersion)).Throws<FederationException>();
        await Assert.That(mismatch!.Code).IsEqualTo(FederationErrorCode.Unavailable);

        var beforeReconstruction = openedVersions.Count;
        var reconstructed = await CapturedRegistryReadSource.FromPublicationAsync(opened);
        objects.Clear();

        await Assert.That(reconstructed.GetExactRegistryBytes().SequenceEqual(capture.GetExactRegistryBytes())).IsTrue();
        var selected = await reconstructed.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/alias"));
        await Assert.That(selected.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(selected.Document!.Base).IsEqualTo("https://author.test/first/v2/");
        await Assert.That(Convert.ToHexString(await Bytes(selected.Document))).IsEqualTo("00FF0D0A");
        var empty = await reconstructed.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/item/versions/v1"));
        await Assert.That((await Bytes(empty.Document!)).Length).IsEqualTo(0);
        await Assert.That(openedVersions.Count - beforeReconstruction).IsEqualTo(prepared.Manifest.Documents.Count);
        await Assert.That(source.Closes).IsEqualTo(1);

        async ValueTask<PublicationOpenedSnapshot> OpenWithAssociationAsync(string viewVersion)
        {
            var manifest = JsonNode.Parse(manifestBytes)!.AsObject();
            var association = manifest["documents"]!.AsArray().Single(item =>
                item!["viewVersion"]!.GetValue<string>() == sourceVersion.ToXid());
            association!["viewVersion"] = viewVersion;
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                manifest.WriteTo(writer);
            }
            var bytes = buffer.ToArray();
            var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var descriptor = new PublicationByteDescriptor(new(snapshot.Reference.Registry,
                "/publications/team/snapshots/" + digest + "/versions/manifest"), "sha256:" + digest, bytes.Length);
            objects.Add(descriptor.Reference.Version, bytes);
            return await client.OpenRecordAsync(PublicationOpenRecord.Create(record.Scope, descriptor,
                record.Registry, record.Completeness));
        }

        ValueTask<HttpsDeploymentMapping> PrepareWithAssociationAsync(PublicationOpenedSnapshot sourceSnapshot) =>
            HttpsDeploymentMapping.FromPublicationAsync(sourceSnapshot, sourceVersion, destination, "publication-mapping",
                ["name"], static (_, _, _, _) => ValueTask.FromResult(true), continuityVerified: true, independentlyNew: true);
    }

    private static async Task VerifyDeploymentAsync(HttpsDeploymentMapping mapping,
        Dictionary<string, byte[]> objects, string contentKey, Action<bool> allowSource,
        bool revokeDuringFinalInspection = false)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-publication-deployment-");
        try
        {
            var group = RegistryPath.ForGroup(mapping.Target.GroupType!, mapping.Target.GroupId!);
            var persistence = new InMemoryRegistryPersistence();
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "destination",
                PublicRoot = new("https://destination.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}"""))
            }, persistence, new DeploymentTestPolicy());
            var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
            var context = new RegistryOperationContext(caller);
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, context);
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "destination",
                Binding = "https-deploy/1:publication",
                StagingDirectory = directory.CreateSubdirectory("staging").FullName,
                MaxChunkBytes = 2
            });
            var grant = await receiver.ProvisionGrantAsync(new("deployer", group, "rs", ["item"], ["name"]) { AllowReplace = true });
            var handler = new DeploymentReceiverHandler(receiver, caller);
            using var sender = new HttpsDeploymentSender(() => new(new("https://destination.test/deploy"),
                null, new(), 2, TimeSpan.FromSeconds(10), new HttpClient(handler)),
                Path.Combine(directory.FullName, "journal"), grant.Generation, static (_, left, right) =>
                    JsonNode.DeepEquals(JsonNode.Parse(left.GetRawText()), JsonNode.Parse(right.GetRawText())));

            if (revokeDuringFinalInspection)
            {
                handler.AfterInspection = () => allowSource(false);
                var preStageDenied = (await sender.RunAsync([mapping])).Items.Single();
                await Assert.That(preStageDenied.Status).IsEqualTo(HttpsDeploymentSyncStatus.Blocked);
                await Assert.That(((FederationException)preStageDenied.Failure!).Code).IsEqualTo(FederationErrorCode.PolicyDenied);
                await Assert.That(handler.Begins).IsEqualTo(0);
                allowSource(true);
                handler.AfterInspection = null;
            }

            var exact = objects[contentKey];
            objects.Remove(contentKey);
            var unavailable = (await sender.RunAsync([mapping])).Items.Single();
            await Assert.That(unavailable.Status).IsEqualTo(HttpsDeploymentSyncStatus.Review);
            await Assert.That(((FederationException)unavailable.Failure!).Code).IsEqualTo(FederationErrorCode.Unavailable);

            objects[contentKey] = [1, 2, 3, 4];
            var corrupt = (await sender.RunAsync([mapping])).Items.Single();
            await Assert.That(corrupt.Status).IsEqualTo(HttpsDeploymentSyncStatus.Review);
            await Assert.That(((PublicationException)corrupt.Failure!).Code).IsEqualTo("digest_mismatch");
            await Assert.That(handler.Chunks).IsEqualTo(0);

            objects[contentKey] = exact;
            if (revokeDuringFinalInspection)
            {
                handler.AfterInspection = () =>
                {
                    if (handler.Chunks == 2) { allowSource(false); }
                };
            }
            else
            {
                handler.AfterChunk = () => allowSource(false);
            }
            var revoked = (await sender.RunAsync([mapping])).Items.Single();
            await Assert.That(revoked.Status).IsEqualTo(HttpsDeploymentSyncStatus.Blocked);
            await Assert.That(((FederationException)revoked.Failure!).Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(handler.Chunks).IsEqualTo(revokeDuringFinalInspection ? 2 : 1);
            await Assert.That(handler.Commits).IsEqualTo(0);
            using (var beforeWrite = await persistence.ReadSnapshotAsync())
            {
                await Assert.That(beforeWrite.Find(mapping.Target.ToXid())).IsNull();
            }

            allowSource(true);
            handler.AfterChunk = null;
            handler.AfterInspection = null;
            var written = (await sender.RunAsync([mapping])).Items.Single();
            await Assert.That(written.Status).IsEqualTo(HttpsDeploymentSyncStatus.Written);
            await Assert.That(written.Write!.Created).IsTrue();
            await Assert.That(written.Write.Document).IsEqualTo(mapping.Item.Desired.Descriptor);
            var result = await engine.ExecuteAsync(new(RegistryAction.Read, mapping.Target), context);
            await using var stream = result.Document!.OpenRead();
            using var received = new MemoryStream();
            await stream.CopyToAsync(received);
            await Assert.That(Convert.ToHexString(received.ToArray())).IsEqualTo("00FF0D0A");
            await Assert.That(result.ContentType).IsEqualTo("application/octet-stream");
            await Assert.That((await sender.RunAsync([mapping])).Items.Single().Status).IsEqualTo(HttpsDeploymentSyncStatus.Converged);
            await Assert.That(handler.Chunks).IsEqualTo(2);
            await Assert.That(handler.Commits).IsEqualTo(1);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class DeploymentTestPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(caller.FindFirst(ClaimTypes.NameIdentifier)?.Value == "deployer");
    }

    private sealed class DeploymentReceiverHandler(HttpsDeploymentReceiver receiver, ClaimsPrincipal caller) : HttpMessageHandler
    {
        internal int Begins { get; private set; }
        internal int Chunks { get; private set; }
        internal int Commits { get; private set; }
        internal Action? AfterChunk { get; set; }
        internal Action? AfterInspection { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var headers = request.Content?.Headers;
            await using var body = request.Content is { } content
                ? await content.ReadAsStreamAsync(cancellationToken) : Stream.Null;
            var operation = await HttpsDeploymentRequestReader.ReadAsync(request.Method.Method, uri.AbsolutePath["/deploy".Length..],
                uri.Query, headers?.ContentType?.ToString(), null, headers?.ContentLength, body,
                receiver.ControlLimits, receiver.MaxChunkBytes, cancellationToken);
            if (operation is DeploymentRequest.Begin) { Begins++; }
            if (operation is DeploymentRequest.Commit) { Commits++; }
            var reply = await receiver.ExecuteAsync(operation, caller, "deployer", cancellationToken);
            if (operation is DeploymentRequest.InspectTarget) { AfterInspection?.Invoke(); }
            if (operation is DeploymentRequest.Append)
            {
                Chunks++;
                AfterChunk?.Invoke();
            }
            return new((HttpStatusCode)reply.Status)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(reply.Body)
                {
                    Headers = { ContentType = MediaTypeHeaderValue.Parse(HttpsDeploymentResponse.ContentType) }
                },
                Headers = { CacheControl = CacheControlHeaderValue.Parse(HttpsDeploymentResponse.CacheControl) }
            };
        }
    }

    [Test]
    public async Task PreparedCandidateRetainsAnEmptyGraphWithoutDocumentObjects()
    {
        var source = Source("first");
        source.Source.AddGroup("empty");
        await using var view = View(source);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);

        var prepared = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects");

        await Assert.That(prepared.Manifest.Documents).IsEmpty();
        await Assert.That(prepared.Objects.Count).IsEqualTo(1);
        await Assert.That(prepared.Objects.Single().GetExactBytes().SequenceEqual(capture.GetExactRegistryBytes())).IsTrue();
    }

    [Test]
    [Arguments("valid")]
    [Arguments("unsupported")]
    [Arguments("invalid-root")]
    [Arguments("whitespace-root")]
    [Arguments("bad-escape-root")]
    [Arguments("duplicate-source")]
    [Arguments("duplicate-name")]
    [Arguments("retained-includes")]
    [Arguments("retained-includes-local-constituents")]
    [Arguments("retained-includes-different-model")]
    [Arguments("missing-include")]
    [Arguments("duplicate-include")]
    [Arguments("oversized-offline-model")]
    [Arguments("oversized-offline-constituent")]
    public async Task MaterializedCompositionRetainsOrderedSourcePinsAsAnOptionalExtension(string policyCase)
    {
        const string localIncludes = """
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{},
             "$include":"#/groups/gs/resources/rs/attributes"}}}}}
            """;
        var sourceModel = policyCase == "retained-includes-local-constituents" ? localIncludes : null;
        var source = Source("first", sourceModel);
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"), "v2");
        await using var view = View(source);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        var prioritizedSource = Source("second", sourceModel);
        prioritizedSource.Source.AddGroup("g");
        prioritizedSource.Source.AddResource("g", "item", Versions("v3"), "v3");
        await using var prioritizedView = View(prioritizedSource);
        var materializedCapture = await prioritizedView.CapturePublicationContentsAsync(ResolveOrigin);
        var storage = StorageAccess();
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), storage);
        const string channel = "/publications/team/channels/stable";
        const string scope = "urn:example:release";
        const string objects = "/publications/team/objects";
        var original = capture.PrepareOffline(scope, storage, objects);
        var originalBytes = original.Manifest.GetExactBytes();
        if (policyCase == "valid")
        {
            originalBytes = [.. originalBytes, .. System.Text.Encoding.UTF8.GetBytes(new string(' ', 4096))];
        }
        var initial = await store.PublishAsync(channel, originalBytes, Stored(original), 0);
        var preferred = materializedCapture.PrepareOffline(scope, storage, objects);
        var preferredBytes = preferred.Manifest.GetExactBytes();
        if (policyCase == "oversized-offline-constituent")
        {
            preferredBytes = [.. preferredBytes, .. System.Text.Encoding.UTF8.GetBytes(new string(' ', 128 * 1024))];
        }
        var preferredOpen = await store.PublishAsync("/publications/team/channels/preferred",
            preferredBytes, Stored(preferred), 0);

        var policyFormat = policyCase == "unsupported" ? "urn:example:unsupported" : OrderedPublicationComposition.PolicyFormat;
        var supported = policyCase is "valid" or "retained-includes" or "retained-includes-local-constituents"
            or "retained-includes-different-model" or "oversized-offline-model" or "oversized-offline-constituent";
        var rootUri = policyCase switch
        {
            "invalid-root" => "file:///example",
            "whitespace-root" => " https://composed.example.test ",
            "bad-escape-root" => "https://composed.example.test/path%zz",
            _ => "https://composed.example.test"
        };
        var rejection = policyCase switch
        {
            "unsupported" => "policy format is not supported",
            "invalid-root" => "credential-free public HTTP root",
            "duplicate-source" or "duplicate-name" => "select each source once with a unique name",
            "missing-include" => "missing from the retained composition model",
            "duplicate-include" => "cannot repeat a document URI",
            _ => "requires an absolute public Registry root"
        };
        var secondaryIndex = policyCase == "duplicate-source" ? 1 : 0;
        var secondaryName = policyCase == "duplicate-name" ? "PREFERRED" : "secondary";
        var policyBytes = System.Text.Encoding.UTF8.GetBytes($$"""
            {"format":"{{policyFormat}}","root":"{{rootUri}}","registryid":"composed",
             "precedence":[{"source":1,"name":"preferred"},{"source":{{secondaryIndex}},"name":"{{secondaryName}}"}]}
            """);
        if (policyCase == "valid")
        {
            policyBytes = [.. policyBytes, .. System.Text.Encoding.UTF8.GetBytes(new string(' ', 2048))];
        }
        var exactRegistry = materializedCapture.GetExactRegistryBytes();
        using var registryDocument = JsonDocument.Parse(exactRegistry);
        var modelText = registryDocument.RootElement.GetProperty("modelsource").GetRawText();
        if (policyCase.StartsWith("retained-includes", StringComparison.Ordinal) ||
            policyCase is "missing-include" or "duplicate-include")
        {
            const string firstInclude = """
                {"uri":"https://model.example.test/partials/groups.json","document":{"part":{"$include":"final.json#/part"}}}
                """;
            var groups = JsonNode.Parse(prioritizedSource.Model.ResolvedSource.RootElement.GetProperty("groups").GetRawText())!;
            if (policyCase == "retained-includes-different-model")
            {
                groups["gs"]!["resources"]!["rs"]!["attributes"] = JsonNode.Parse("""{"other":"string"}""");
            }
            var finalInclude = $$$$"""
                {"uri":"https://model.example.test/partials/final.json","document":{"part":{"groups":{{{{groups}}}}}}}
                """;
            var additional = policyCase == "missing-include" ? ""
                : "," + (policyCase == "duplicate-include" ? firstInclude : finalInclude);
            modelText = $$"""
                {"format":"{{OrderedPublicationComposition.RetainedModelFormat}}",
                 "sourceUri":"https://model.example.test/root.json",
                 "model":{"$include":"partials/groups.json#/part"},
                 "includes":[{{firstInclude}}{{additional}}]}
                """;
        }
        var modelBytes = System.Text.Encoding.UTF8.GetBytes(policyCase switch
        {
            "valid" => modelText + new string(' ', policyBytes.Length),
            "oversized-offline-model" => modelText + new string(' ', 128 * 1024),
            _ => modelText
        });
        var policy = Describe("policy", policyBytes);
        var model = Describe("model", modelBytes);
        PublicationSnapshotSource[] sources =
        [
            new(storage with { Endpoint = "https://first.example.test" }, initial.Snapshot),
            new(storage with { Endpoint = "https://second.example.test" }, preferredOpen.Snapshot)
        ];
        var composed = materializedCapture.PrepareComposedOffline(scope, storage, objects, sources, policy, model);
        var advanced = await store.PublishAsync(channel, composed.Manifest.GetExactBytes(), Stored(composed),
            initial.Channel!.Epoch);
        var extension = composed.Manifest.Extensions[PublicationComposition.ExtensionUri];
        var retained = composed.Objects.Single(item => item.Descriptor.Reference.Version == extension.Reference.Version);
        var composition = PublicationComposition.Parse(retained.GetExactBytes());

        await Assert.That(advanced.Snapshot.Digest).IsNotEqualTo(initial.Snapshot.Digest);
        await Assert.That(composed.Manifest.Capture).IsEqualTo("live-observation");
        await Assert.That(composed.Manifest.Completeness).IsEqualTo("offline-complete");
        await Assert.That(composed.Manifest.RequiredExtensions).IsEmpty();
        await Assert.That(advanced.Sources).IsEmpty();
        await Assert.That(composition.Sources.Select(item => item.Registry.Endpoint)
            .SequenceEqual(sources.Select(item => item.Registry.Endpoint))).IsTrue();
        await Assert.That(composition.Sources.Zip(sources).All(pair =>
            PublicationReferenceComparer.DescriptorsEqual(pair.First.Snapshot, pair.Second.Snapshot))).IsTrue();
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(composition.Policy, policy)).IsTrue();
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(composition.Model, model)).IsTrue();

        var root = Path.Combine(Path.GetTempPath(), "xregistry-composition-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(root, "composed");
        var compositionDirectory = Path.Combine(root, "inputs");
        try
        {
            var repeated = PublicationOpenRecord.CreateWithSources(composed.Manifest, advanced.Snapshot,
                retained.GetExactBytes(), advanced.Channel);
            await Assert.That(repeated.Sources.Select(source => source.Registry.Endpoint)
                .SequenceEqual(sources.Select(source => source.Registry.Endpoint))).IsTrue();
            var wire = JsonNode.Parse(repeated.GetExactBytes())!;
            var pins = wire["sources"]!.AsArray();
            wire["sources"] = new JsonArray(pins[1]!.DeepClone(), pins[0]!.DeepClone());
            var reversed = PublicationOpenRecord.Parse(System.Text.Encoding.UTF8.GetBytes(wire.ToJsonString()));
            var mismatch = await Assert.That(async () => await store.ReplayOfflineBundleAsync(reversed))
                .Throws<PublicationException>();
            await Assert.That(mismatch!.Code).IsEqualTo("inconsistent_snapshot");
            var bundle = await store.ReplayOfflineBundleAsync(repeated);
            await bundle.WritePackageAsync(directory);
            var materialized = await PublicationPackage.OpenDirectoryAsync(directory);
            await Assert.That(materialized.GetExactRegistryBytes().SequenceEqual(exactRegistry)).IsTrue();
            var missing = await Assert.That(async () =>
                    await PublicationPackage.OpenDirectoryAsync(directory, includeCompositionInputs: true))
                .Throws<PublicationException>();
            await Assert.That(missing!.Code).IsEqualTo("bundle_object_missing");

            var originalBundle = await store.ReplayOfflineBundleAsync(initial);
            var preferredBundle = await store.ReplayOfflineBundleAsync(preferredOpen);
            var indexed = originalBundle.Objects.Concat(preferredBundle.Objects).Concat(bundle.Objects)
                .GroupBy(item => item.Descriptor.Reference.Version, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().GetExactBytes(), StringComparer.Ordinal);
            indexed.Add(initial.Snapshot.Reference.Version, originalBundle.GetExactManifestBytes());
            indexed.Add(preferredOpen.Snapshot.Reference.Version, preferredBundle.GetExactManifestBytes());
            indexed.Add(advanced.Snapshot.Reference.Version, bundle.GetExactManifestBytes());
            indexed.Add(policy.Reference.Version, policyBytes);
            indexed.Add(model.Reference.Version, modelBytes);
            var openedVersions = new List<string>();
            var reader = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(
                new MemoryPublicationBinding(storage, indexed, openedVersions)));
            var opened = await reader.OpenRecordAsync(repeated);
            if (policyCase == "valid")
            {
                var extensionSize = checked((int)extension.Size);
                var extensionLimit = new FederationReadBudget(new(maxObjectBytes: extensionSize - 1));
                var oversized = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, extensionLimit)).Throws<PublicationException>();
                await Assert.That(oversized!.Code).IsEqualTo("object_limit");
                await Assert.That(oversized.Path).IsEqualTo("/extensions");
                await Assert.That(openedVersions.Contains(extension.Reference.Version)).IsFalse();
                var exactLimit = new FederationReadBudget(new(maxObjectBytes: extensionSize));
                var nextLimit = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, exactLimit)).Throws<PublicationException>();
                await Assert.That(nextLimit!.Path).IsEqualTo("/policy");
                await Assert.That(openedVersions.Contains(extension.Reference.Version)).IsTrue();
            }
            var sourceLimit = await Assert.That(async () => await opened.OpenCompositionInputsAsync(1, CancellationToken.None))
                .Throws<PublicationException>();
            await Assert.That(sourceLimit!.Code).IsEqualTo("object_limit");
            await Assert.That(openedVersions.Contains(policy.Reference.Version)).IsFalse();
            if (policyCase == "valid")
            {
                foreach (var (bytes, path) in new[] { (policyBytes.Length - 1, "/policy"), (policyBytes.Length, "/model") })
                {
                    var budget = new FederationReadBudget(new(maxObjectBytes: bytes));
                    var limit = await Assert.That(async () => await OrderedPublicationComposition.OpenViewAsync(opened, budget))
                        .Throws<PublicationException>();
                    await Assert.That(limit!.Code).IsEqualTo("object_limit");
                    await Assert.That(limit.Path).IsEqualTo(path);
                    await Assert.That(openedVersions.Contains(policy.Reference.Version)).IsFalse();
                    await Assert.That(openedVersions.Contains(model.Reference.Version)).IsFalse();
                    await Assert.That(openedVersions.Contains(initial.Snapshot.Reference.Version)).IsFalse();
                    await Assert.That(openedVersions.Contains(preferredOpen.Snapshot.Reference.Version)).IsFalse();

                }

                var snapshotLimit = new FederationReadBudget(new(maxObjectBytes: modelBytes.Length));
                var oversizedSource = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, snapshotLimit)).Throws<PublicationException>();
                await Assert.That(oversizedSource!.Code).IsEqualTo("object_limit");
                await Assert.That(oversizedSource.Path).IsEqualTo("/sources/0/snapshot");
                await Assert.That(openedVersions.Contains(policy.Reference.Version)).IsFalse();
                await Assert.That(openedVersions.Contains(model.Reference.Version)).IsFalse();
                await Assert.That(openedVersions.Contains(initial.Snapshot.Reference.Version)).IsFalse();
                await Assert.That(openedVersions.Contains(preferredOpen.Snapshot.Reference.Version)).IsFalse();

                var definitionBytes = (long)extension.Size + policyBytes.Length + modelBytes.Length;
                var firstRead = openedVersions.Count;
                var shortBudget = new FederationReadBudget(new(maxTotalBytes: definitionBytes - 1));
                var shortDefinition = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, shortBudget)).Throws<FederationException>();
                await Assert.That(shortDefinition!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
                await Assert.That(openedVersions.Skip(firstRead).SequenceEqual([extension.Reference.Version])).IsTrue();
                var preflightBytes = definitionBytes + (long)initial.Snapshot.Size + (long)preferredOpen.Snapshot.Size;
                firstRead = openedVersions.Count;
                var shortPreflight = new FederationReadBudget(new(maxTotalBytes: preflightBytes - 1));
                var oversizedManifests = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, shortPreflight)).Throws<FederationException>();
                await Assert.That(oversizedManifests!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
                await Assert.That(openedVersions.Skip(firstRead).SequenceEqual([extension.Reference.Version])).IsTrue();
                firstRead = openedVersions.Count;
                var shortRegistry = new FederationReadBudget(new(maxTotalBytes:
                    preflightBytes + (long)original.Manifest.Registry.Size - 1));
                var oversizedRegistry = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, shortRegistry)).Throws<FederationException>();
                await Assert.That(oversizedRegistry!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
                await Assert.That(openedVersions.Skip(firstRead).SequenceEqual(
                    [extension.Reference.Version, policy.Reference.Version, model.Reference.Version,
                     initial.Snapshot.Reference.Version, preferredOpen.Snapshot.Reference.Version])).IsTrue();
                var acquisitionBytes = preflightBytes + (long)original.Manifest.Registry.Size + (long)preferred.Manifest.Registry.Size;
                firstRead = openedVersions.Count;
                var shortRequests = new FederationReadBudget(new(maxRequests: 2, maxTotalBytes: acquisitionBytes));
                var tooManyRequests = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, shortRequests)).Throws<FederationException>();
                await Assert.That(tooManyRequests!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
                await Assert.That(openedVersions.Skip(firstRead).SequenceEqual([extension.Reference.Version])).IsTrue();
                await Assert.That(shortRequests.Requests).IsEqualTo(1L);
                await Assert.That(shortRequests.BytesRead).IsEqualTo((long)extension.Size);
                await Assert.That(shortRequests.ObjectsRead).IsEqualTo(1L);
                firstRead = openedVersions.Count;
                var shortObjects = new FederationReadBudget(new(maxObjects: 4));
                var tooManyObjects = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, shortObjects)).Throws<FederationException>();
                await Assert.That(tooManyObjects!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
                await Assert.That(openedVersions.Skip(firstRead).SequenceEqual([extension.Reference.Version])).IsTrue();
                await Assert.That(shortObjects.Requests).IsEqualTo(1L);
                await Assert.That(shortObjects.ObjectsRead).IsEqualTo(1L);
                await Assert.That(shortObjects.BytesRead).IsEqualTo((long)extension.Size);
                var exactBudget = new FederationReadBudget(new(maxTotalBytes: acquisitionBytes, maxRequests: 7, maxObjects: 7));
                await using var exactView = await OrderedPublicationComposition.OpenViewAsync(opened, exactBudget);
                await Assert.That(exactBudget.BytesRead).IsEqualTo(acquisitionBytes);
                await Assert.That(exactBudget.Requests).IsEqualTo(7L);
                await Assert.That(exactBudget.ObjectsRead).IsEqualTo(7L);

                firstRead = openedVersions.Count;
                var shortSources = new FederationReadBudget(new(maxSources: 1));
                var tooManySources = await Assert.That(async () =>
                    await OrderedPublicationComposition.OpenViewAsync(opened, shortSources)).Throws<FederationException>();
                await Assert.That(tooManySources!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
                await Assert.That(openedVersions.Skip(firstRead).SequenceEqual([extension.Reference.Version])).IsTrue();
                var exactSources = new FederationReadBudget(new(maxSources: 2));
                await using var boundedView = await OrderedPublicationComposition.OpenViewAsync(opened, exactSources);
                var selectedResource = await boundedView.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"));
                await Assert.That(selectedResource.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v3");

                var revocationReads = new List<string>();
                var policyRevoked = false;
                var policyReader = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(
                    new MemoryPublicationBinding(storage, indexed, revocationReads)),
                    canReadVersion: reference => !policyRevoked || reference.Version != policy.Reference.Version);
                var revocable = await policyReader.OpenRecordAsync(repeated);
                await using var revocableView = await OrderedPublicationComposition.OpenViewAsync(revocable);
                var modelPath = RegistryPath.Parse("/model");
                var beforeRevocation = await revocableView.ReadAsync(modelPath);
                await Assert.That(beforeRevocation.Metadata.ValueKind).IsEqualTo(JsonValueKind.Object);
                var versionsBeforeRevocation = revocationReads.Count;
                policyRevoked = true;
                var denied = await Assert.That(async () => await revocableView.ReadAsync(modelPath)).Throws<FederationException>();
                await Assert.That(denied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
                await Assert.That(revocationReads.Count).IsEqualTo(versionsBeforeRevocation);
            }
            if (!supported)
            {
                var invalid = await Assert.That(async () => await OrderedPublicationComposition.OpenViewAsync(opened))
                    .Throws<FederationException>();
                await Assert.That(invalid!.Message).Contains(rejection);
                await Assert.That(openedVersions.Contains(policy.Reference.Version)).IsTrue();
                await Assert.That(openedVersions.Contains(initial.Snapshot.Reference.Version)).IsFalse();
                await Assert.That(openedVersions.Contains(preferredOpen.Snapshot.Reference.Version)).IsFalse();
            }
            var inputs = await opened.OpenCompositionInputsAsync();
            var limited = await Assert.That(async () =>
                    await bundle.WriteCompositionPackageAsync(compositionDirectory, inputs, maxObjects: bundle.Objects.Count + 1))
                .Throws<PublicationException>();
            await Assert.That(limited!.Code).IsEqualTo("object_limit");
            await Assert.That(Directory.Exists(compositionDirectory)).IsFalse();
            await bundle.WriteCompositionPackageAsync(compositionDirectory, inputs);

            var complete = PublicationPackage.Parse(await File.ReadAllBytesAsync(Path.Combine(compositionDirectory, "publication-package.json")));
            if (policyCase == "valid")
            {
                var reservedBytes = (long)bundle.GetExactManifestBytes().Length +
                    bundle.Objects.Sum(static item => (long)item.Descriptor.Size);
                var exactDefinitionBytes = reservedBytes + policyBytes.Length + modelBytes.Length;
                var authorized = new List<string>();
                var shortDefinition = await Assert.That(async () => await OpenWithBudget(exactDefinitionBytes - 1))
                    .Throws<PublicationException>();
                await Assert.That(shortDefinition!.Code).IsEqualTo("object_limit");
                await Assert.That(authorized.Contains(policy.Reference.Version)).IsFalse();
                await Assert.That(authorized.Contains(model.Reference.Version)).IsFalse();
                await Assert.That(shortDefinition.Path).IsEqualTo("/model");

                var shortConstituent = await Assert.That(async () => await OpenWithBudget(exactDefinitionBytes))
                    .Throws<PublicationException>();
                await Assert.That(shortConstituent!.Code).IsEqualTo("object_limit");
                await Assert.That(shortConstituent.Path).IsEqualTo("/sources/0/snapshot");
                await Assert.That(authorized.Contains(policy.Reference.Version)).IsFalse();
                await Assert.That(authorized.Contains(model.Reference.Version)).IsFalse();

                authorized.Clear();
                var shortManifests = await Assert.That(async () => await OpenWithBudget(exactDefinitionBytes +
                    (long)initial.Snapshot.Size + (long)preferredOpen.Snapshot.Size - 1)).Throws<PublicationException>();
                await Assert.That(shortManifests!.Code).IsEqualTo("object_limit");
                await Assert.That(authorized.Contains(initial.Snapshot.Reference.Version)).IsFalse();
                await Assert.That(authorized.Contains(preferredOpen.Snapshot.Reference.Version)).IsFalse();
                await Assert.That(shortManifests.Path).IsEqualTo("/sources/1/snapshot");

                authorized.Clear();
                var manifestsOnly = await Assert.That(async () => await OpenWithBudget(exactDefinitionBytes +
                    (long)initial.Snapshot.Size + (long)preferredOpen.Snapshot.Size)).Throws<PublicationException>();
                await Assert.That(manifestsOnly!.Code).IsEqualTo("object_limit");
                await Assert.That(authorized.Contains(initial.Snapshot.Reference.Version)).IsTrue();
                await Assert.That(authorized.Contains(preferredOpen.Snapshot.Reference.Version)).IsTrue();
                await Assert.That(authorized.Contains(initial.Registry.Reference.Version)).IsFalse();

                await AssertDenialBeforeReadAsync(policy, model);
                await AssertDenialBeforeReadAsync(initial.Registry, preferredOpen.Registry);

                var firstPin = initial.Snapshot.Reference.Version;
                var lastPin = preferredOpen.Snapshot.Reference.Version;
                var firstDocument = original.Manifest.Documents[0].Content.Reference.Version;
                var lastPinChecks = 0;
                var payloadChecksAfterRevocation = 0;
                var revokedDuringManifest = await Assert.That(async () => await complete.OpenSnapshotAsync(
                    compositionDirectory, includeCompositionInputs: true, canReadVersion: pin =>
                    {
                        if (pin.Version == lastPin) { lastPinChecks++; }
                        // The first two checks are before definition reads and before the constituent pass.
                        if (lastPinChecks <= 2) { return true; }
                        if (pin.Version == firstDocument)
                        {
                            payloadChecksAfterRevocation++;
                        }
                        return pin.Version != firstPin;
                    })).Throws<PublicationException>();
                await Assert.That(revokedDuringManifest!.Code).IsEqualTo("policy_denied");
                await Assert.That(payloadChecksAfterRevocation).IsEqualTo(0);

                var firstPinPath = Path.Combine(compositionDirectory,
                    complete.Objects.Single(item => item.Reference.Version == firstPin).Path);
                var firstPinBytes = await File.ReadAllBytesAsync(firstPinPath);
                await File.WriteAllBytesAsync(firstPinPath, new byte[firstPinBytes.Length]);
                try
                {
                    var sourceChecks = 0;
                    var denied = await Assert.That(async () => await complete.OpenSnapshotAsync(compositionDirectory,
                        includeCompositionInputs: true, canReadVersion: pin =>
                        {
                            if (pin.Version == firstPin) { sourceChecks++; }
                            return pin.Version != policy.Reference.Version || sourceChecks < 2;
                        })).Throws<PublicationException>();
                    await Assert.That(denied!.Code).IsEqualTo("policy_denied");
                    await Assert.That(sourceChecks).IsEqualTo(2);
                }
                finally
                {
                    await File.WriteAllBytesAsync(firstPinPath, firstPinBytes);
                }

                async Task AssertDenialBeforeReadAsync(PublicationByteDescriptor earlier, PublicationByteDescriptor deniedPin)
                {
                    var item = complete.Objects.Single(objectEntry => objectEntry.Reference.Version == earlier.Reference.Version);
                    var path = Path.Combine(compositionDirectory, item.Path);
                    var exact = await File.ReadAllBytesAsync(path);
                    await File.WriteAllBytesAsync(path, new byte[exact.Length]);
                    try
                    {
                        var denied = await Assert.That(async () => await OpenWithPolicy(pin => pin.Version != deniedPin.Reference.Version))
                            .Throws<PublicationException>();
                        await Assert.That(denied!.Code).IsEqualTo("policy_denied");
                        var corrupt = await Assert.That(async () => await OpenWithPolicy(static _ => true))
                            .Throws<PublicationException>();
                        await Assert.That(corrupt!.Code).IsEqualTo("digest_mismatch");
                    }
                    finally
                    {
                        await File.WriteAllBytesAsync(path, exact);
                    }

                    ValueTask<PublicationOpenedSnapshot> OpenWithPolicy(Func<PublicationVersionReference, bool> authorize) =>
                        complete.OpenSnapshotAsync(compositionDirectory, includeCompositionInputs: true, canReadVersion: authorize);
                }

                ValueTask<PublicationOpenedSnapshot> OpenWithBudget(long budget) => complete.OpenSnapshotAsync(
                    compositionDirectory, maxTotalBytes: budget, includeCompositionInputs: true,
                    canReadVersion: reference =>
                    {
                        authorized.Add(reference.Version);
                        return true;
                    });
            }
            if (policyCase == "oversized-offline-model")
            {
                var authorized = new List<string>();
                var oversizedModel = await Assert.That(async () => await complete.OpenSnapshotAsync(
                    compositionDirectory, maxDocumentBytes: modelBytes.Length - 1, includeCompositionInputs: true,
                    canReadVersion: reference =>
                    {
                        authorized.Add(reference.Version);
                        return true;
                    }))
                    .Throws<PublicationException>();
                await Assert.That(oversizedModel!.Code).IsEqualTo("object_limit");
                await Assert.That(authorized.Contains(policy.Reference.Version)).IsFalse();
                await Assert.That(oversizedModel.Path).IsEqualTo("/model").Because(
                    $"The captured Registry is {composed.Manifest.Registry.Size} bytes and the model is {modelBytes.Length} bytes.");
            }
            if (policyCase == "oversized-offline-constituent")
            {
                var authorized = new List<string>();
                var oversized = await Assert.That(async () => await complete.OpenSnapshotAsync(
                    compositionDirectory, maxDocumentBytes: preferredBytes.Length - 1, includeCompositionInputs: true,
                    canReadVersion: reference =>
                    {
                        authorized.Add(reference.Version);
                        return true;
                    })).Throws<PublicationException>();
                await Assert.That(oversized!.Code).IsEqualTo("object_limit");
                await Assert.That(authorized.Contains(policy.Reference.Version)).IsFalse();
                await Assert.That(authorized.Contains(model.Reference.Version)).IsFalse();
                await Assert.That(authorized.Contains(initial.Snapshot.Reference.Version)).IsFalse();
                await Assert.That(oversized.Path).IsEqualTo("/sources/1/snapshot");
            }
            var originalManifest = complete.Objects.Single(item => item.Reference.Version == initial.Snapshot.Reference.Version);
            var sourceManifestPath = Path.Combine(compositionDirectory, originalManifest.Path);
            var exactSourceManifest = await File.ReadAllBytesAsync(sourceManifestPath);
            await File.WriteAllBytesAsync(sourceManifestPath, new byte[exactSourceManifest.Length]);
            var checkedPins = new List<string>();
            var deniedLaterSource = await Assert.That(async () => await PublicationPackage.OpenDirectoryAsync(
                    compositionDirectory, includeCompositionInputs: true,
                    canReadVersion: pin =>
                    {
                        checkedPins.Add(pin.Version);
                        return pin.Version != preferredOpen.Snapshot.Reference.Version;
                    }))
                .Throws<PublicationException>();
            await Assert.That(deniedLaterSource!.Code).IsEqualTo("policy_denied");
            await Assert.That(checkedPins.Contains(policy.Reference.Version)).IsFalse();
            await Assert.That(checkedPins.Contains(model.Reference.Version)).IsFalse();
            var tampered = await Assert.That(async () =>
                    await PublicationPackage.OpenDirectoryAsync(compositionDirectory, includeCompositionInputs: true))
                .Throws<PublicationException>();
            await Assert.That(tampered!.Code).IsEqualTo("digest_mismatch");
            await File.WriteAllBytesAsync(sourceManifestPath, exactSourceManifest);

            var checkedSnapshot = await PublicationPackage.OpenDirectoryAsync(compositionDirectory, includeCompositionInputs: true);
            Directory.Delete(root, recursive: true);
            var checkedInputs = await checkedSnapshot.OpenCompositionInputsAsync();
            await Assert.That(checkedInputs.PolicyBytes.ToArray().SequenceEqual(policyBytes)).IsTrue();
            await Assert.That(checkedInputs.ModelBytes.ToArray().SequenceEqual(modelBytes)).IsTrue();
            await Assert.That(checkedInputs.Sources.Count).IsEqualTo(2);
            await Assert.That(checkedInputs.Sources.Select(item => item.Manifest.SnapshotId)
                .SequenceEqual([initial.Snapshot.Digest["sha256:".Length..],
                    preferredOpen.Snapshot.Digest["sha256:".Length..]])).IsTrue();
            if (!supported)
            {
                var invalid = await Assert.That(async () => await OrderedPublicationComposition.OpenViewAsync(checkedSnapshot))
                    .Throws<FederationException>();
                await Assert.That(invalid!.Message).Contains(rejection);
            }
            else
            {
                await using var rebuilt = await OrderedPublicationComposition.OpenViewAsync(checkedSnapshot);
                if (policyCase == "retained-includes-different-model")
                {
                    var incompatible = await Assert.That(async () => await rebuilt.ReadAsync(RegistryPath.Parse("/gs/g/rs/item")))
                        .Throws<FederationException>();
                    await Assert.That(incompatible!.Message).Contains("source model/import identity is incompatible");
                    return;
                }
                var selected = await rebuilt.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"));
                await Assert.That(selected.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v3");
                await Assert.That(selected.DocumentSelection!.Source.Name).IsEqualTo("preferred");
                await Assert.That(async () => await rebuilt.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v2")))
                    .Throws<FederationException>();
            }
        }
        finally
        {
            if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); }
        }

        PublicationByteDescriptor Describe(string id, byte[] bytes) => new(
            new(storage, $"/publications/inputs/objects/{id}/versions/v1"),
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);
    }

    [Test]
    public async Task PreparedCandidateSurvivesPublicationChannelMovementAndOfflinePackageReplay()
    {
        var firstSource = Source("first");
        firstSource.Source.AddGroup("g");
        firstSource.Source.AddResource("g", "item", Versions("v1", "v2"), "v2");
        firstSource.Source.AddAlias("g", "alias", "/gs/g/rs/item");
        ProducerPublicationCapture first;
        await using (var view = View(firstSource))
        {
            first = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var access = StorageAccess();
        var preparedFirst = first.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var validations = 0;
        var store = new PublicationChannelStore(persistence, access, candidateValidator: async (candidate, token) =>
        {
            var validated = await CapturedRegistryReadSource.FromPublicationAsync(candidate, cancellationToken: token);
            await Assert.That(validated.GetExactRegistryBytes().SequenceEqual(candidate.GetExactRegistryBytes())).IsTrue();
            validations++;
        });
        const string channel = "/publications/team/channels/stable";
        var initial = await store.PublishAsync(channel, preparedFirst.Manifest.GetExactBytes(),
            Stored(preparedFirst), 0);

        var baseline = await store.OpenChannelAsync(channel);
        await Assert.That(baseline.Snapshot.Digest).IsEqualTo(initial.Snapshot.Digest);
        await Assert.That(baseline.Channel!.Epoch).IsEqualTo(initial.Channel!.Epoch);
        var nextSource = Source("first");
        nextSource.Source.AddGroup("g");
        nextSource.Source.AddResource("g", "item", Versions("v1", "v2", "v3"), "v3");
        ProducerPublicationCapture next;
        await using (var view = View(nextSource))
        {
            next = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var preparedNext = next.PrepareOffline(baseline.Scope, access, "/publications/team/objects");
        var advanced = await store.PublishAsync(channel, preparedNext.Manifest.GetExactBytes(),
            Stored(preparedNext), baseline.Channel.Epoch);
        await Assert.That(advanced.Snapshot.Digest).IsNotEqualTo(initial.Snapshot.Digest);
        await Assert.That(advanced.Channel!.Epoch).IsEqualTo(initial.Channel.Epoch + 1);
        await Assert.That(async () => await store.PublishAsync(channel, preparedFirst.Manifest.GetExactBytes(),
            Stored(preparedFirst), baseline.Channel.Epoch)).Throws<PublicationChannelConflictException>();
        await Assert.That(validations).IsEqualTo(2);
        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(advanced.Snapshot.Digest);

        var retained = await store.ReplayOfflineBundleAsync(initial);
        await Assert.That(retained.GetExactManifestBytes().SequenceEqual(preparedFirst.Manifest.GetExactBytes())).IsTrue();
        var directory = Path.Combine(Path.GetTempPath(), "xregistry-prepared-" + Guid.NewGuid().ToString("N"));
        try
        {
            await retained.WritePackageAsync(directory);
            var opened = await PublicationPackage.OpenDirectoryAsync(directory);
            var reconstructed = await CapturedRegistryReadSource.FromPublicationAsync(opened);
            Directory.Delete(directory, recursive: true);
            var document = await reconstructed.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/alias"));
            await Assert.That(document.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v2");
            await Assert.That(document.Document!.Base).IsEqualTo("https://author.test/first/v2/");
            await Assert.That(Convert.ToHexString(await Bytes(document.Document))).IsEqualTo("00FF0D0A");
            await Assert.That(reconstructed.GetExactRegistryBytes().SequenceEqual(first.GetExactRegistryBytes())).IsTrue();
        }
        finally
        {
            if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CandidateGraphValidationRejectsInvalidDefaultsBeforePublication(bool existing)
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"), "v2");
        ProducerPublicationCapture capture;
        await using (var view = View(source))
        {
            capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var calls = 0;
        CapturedRegistryReadSource? validated = null;
        var store = new PublicationChannelStore(persistence, access, candidateValidator: async (snapshot, token) =>
        {
            calls++;
            validated = await CapturedRegistryReadSource.FromPublicationAsync(snapshot,
                budget: new FederationReadBudget(), cancellationToken: token);
        });
        const string channel = "/publications/team/channels/stable";
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);
        }

        var invalidGraph = JsonNode.Parse(capture.GetExactRegistryBytes())!.AsObject();
        invalidGraph["gs"]!["g"]!["rs"]!["item"]!["versions"]!["v1"]!["isdefault"] = true;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            invalidGraph.WriteTo(writer);
        }
        var invalidBytes = buffer.ToArray();
        var invalidDescriptor = new PublicationByteDescriptor(
            new(access, "/publications/team/objects/invalid-graph/versions/content"),
            "sha256:" + Convert.ToHexString(SHA256.HashData(invalidBytes)).ToLowerInvariant(), invalidBytes.Length);
        var invalidManifest = PublicationManifest.Create(prepared.Manifest.Scope, prepared.Manifest.Capture,
            prepared.Manifest.Completeness, invalidDescriptor, prepared.Manifest.Documents);
        var invalidObjects = prepared.Objects
            .Where(item => !PublicationReferenceComparer.DescriptorsEqual(item.Descriptor, prepared.Manifest.Registry))
            .Select(item => new PublicationStoredObject(item.Descriptor, item.GetExactBytes()))
            .Append(new PublicationStoredObject(invalidDescriptor, invalidBytes)).ToArray();
        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, invalidManifest.GetExactBytes(), invalidObjects, existing ? 1 : 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid captured graph.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(calls).IsEqualTo(existing ? 2 : 1);
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation);
            var invalidKey = "publication/v1/objects/" +
                PublicationReferenceComparer.GetReferenceIdentityKey(invalidDescriptor.Reference);
            await Assert.That(after.Find(invalidKey)).IsNull();
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var retained = await store.OpenChannelAsync(channel);
            await Assert.That(retained.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(retained.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }

        var accepted = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared),
            existing ? 1 : 0);
        await Assert.That(calls).IsEqualTo(existing ? 3 : 2);
        await Assert.That(validated!.GetExactRegistryBytes().SequenceEqual(capture.GetExactRegistryBytes())).IsTrue();
        var document = await validated.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/item"));
        await Assert.That(document.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(Convert.ToHexString(await Bytes(document.Document!))).IsEqualTo("00FF0D0A");
        await Assert.That((await store.OpenChannelAsync(channel)).Channel!.Epoch).IsEqualTo(accepted.Channel!.Epoch);
    }

    [Test]
    public async Task CandidateGraphValidationRejectsAnUnassociatedOfflineVersion()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"), "v2");
        ProducerPublicationCapture capture;
        await using (var view = View(source))
        {
            capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var omitted = prepared.Manifest.Documents[0];
        var documents = prepared.Manifest.Documents.Skip(1).ToArray();
        var manifest = PublicationManifest.Create(prepared.Manifest.Scope, prepared.Manifest.Capture,
            prepared.Manifest.Completeness, prepared.Manifest.Registry, documents);
        var objects = prepared.Objects.Where(item =>
                !PublicationReferenceComparer.DescriptorsEqual(item.Descriptor, omitted.Content) ||
                documents.Any(document => PublicationReferenceComparer.DescriptorsEqual(item.Descriptor, document.Content)))
            .Select(item => new PublicationStoredObject(item.Descriptor, item.GetExactBytes())).ToArray();
        var persistence = new InMemoryRegistryPersistence();
        var calls = 0;
        var store = new PublicationChannelStore(persistence, access, candidateValidator: async (snapshot, token) =>
        {
            calls++;
            await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
        });
        const string channel = "/publications/team/channels/stable";

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, manifest.GetExactBytes(), objects, 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an incomplete graph.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(calls).IsEqualTo(1);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments(false, false, "root")]
    [Arguments(false, true, "root")]
    [Arguments(true, false, "root")]
    [Arguments(true, true, "root")]
    [Arguments(false, false, "type")]
    [Arguments(true, false, "type")]
    public async Task CandidateGraphValidationRejectsInvalidCatalogMetadataBeforePublishing(
        bool existing, bool hasDocument, string invalidField)
    {
        var validCapture = await CaptureCatalogAsync(RegistryDomainRules.CatalogModelUri, false, hasDocument,
            """{"xregurl":"https://registry.example/old","registrytypes":["urn:example:catalog"]}""");
        var invalidCapture = await CaptureCatalogAsync(RegistryDomainRules.CatalogModelUri, false, hasDocument,
            invalidField == "root" ? """{"xregurl":"relative/root"}""" : """{"registrytypes":["schema"]}""");
        var access = StorageAccess();
        var valid = validCapture.PrepareOffline("urn:example:catalog", access, "/publications/team/objects");
        var invalid = invalidCapture.PrepareOffline("urn:example:catalog", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var verifier = new PublicationChannelStore(persistence, access, candidateValidator: async (snapshot, token) =>
        {
            await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
        });
        const string channel = "/publications/team/channels/catalog";
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await verifier.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), 0);
        }
        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }
        var candidateCalls = 0;
        var store = new PublicationChannelStore(persistence, access, maxValidationReads: 2,
            candidateValidator: async (snapshot, token) =>
            {
                candidateCalls++;
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, invalid.Manifest.GetExactBytes(), Stored(invalid), existing ? 1 : 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid catalog metadata.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected the catalog validation diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo(invalidField == "root" ? "/xregurl" : "/registrytypes/0");
        await Assert.That(candidateCalls).IsEqualTo(1);
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation);
            var invalidKey = "publication/v1/objects/" +
                PublicationReferenceComparer.GetReferenceIdentityKey(invalid.Manifest.Registry.Reference);
            await Assert.That(after.Find(invalidKey)).IsNull();
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var retained = await store.OpenChannelAsync(channel);
            await Assert.That(retained.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(retained.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }
        var accepted = await verifier.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid),
            existing ? 1 : 0);
        await Assert.That((await verifier.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(accepted.Snapshot.Digest);
    }

    [Test]
    [Arguments("", false)]
    [Arguments("https://xregistry.io/xreg/domains/registry/specs/model.json#other", false)]
    [Arguments("https://xregistry.io/xreg/domains/Registry/specs/model.json", false)]
    [Arguments(RegistryDomainRules.CatalogModelUri, true)]
    public async Task CandidateGraphValidationDoesNotInferCatalogCompatibility(string compatibility, bool groupOnly)
    {
        var capture = await CaptureCatalogAsync(compatibility, groupOnly, false, """{"xregurl":"relative/root"}""");
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:catalog", access, "/publications/team/objects");
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/catalog";

        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    public async Task CatalogMetadataValidationUsesTheSharedFederationWorkBudget()
    {
        var metadata = new JsonObject
        {
            ["xregurl"] = "https://registry.example/" + new string('a', 2048)
        }.ToJsonString();
        var ordinaryCapture = await CaptureCatalogAsync("", false, false, metadata);
        var catalogCapture = await CaptureCatalogAsync(RegistryDomainRules.CatalogModelUri, false, false, metadata);
        var access = StorageAccess();
        var ordinary = ordinaryCapture.PrepareOffline("urn:example:catalog", access, "/publications/team/objects");
        var catalog = catalogCapture.PrepareOffline("urn:example:catalog", access, "/publications/team/objects");
        var ordinaryBudget = new FederationReadBudget();
        var catalogBudget = new FederationReadBudget();
        var ordinaryStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: ordinaryBudget,
                    cancellationToken: token);
            });
        var catalogStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: catalogBudget,
                    cancellationToken: token);
            });
        const string channel = "/publications/team/channels/catalog";

        await ordinaryStore.PublishAsync(channel, ordinary.Manifest.GetExactBytes(), Stored(ordinary), 0);
        await catalogStore.PublishAsync(channel, catalog.Manifest.GetExactBytes(), Stored(catalog), 0);

        await Assert.That(catalogBudget.Work).IsGreaterThanOrEqualTo(ordinaryBudget.Work + 2048);
        var persistence = new InMemoryRegistryPersistence();
        var boundedBudget = new FederationReadBudget(new(maxWork: ordinaryBudget.Work + 512));
        var boundedStore = new PublicationChannelStore(persistence, access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: boundedBudget,
                    cancellationToken: token);
            });
        var failure = await Assert.That(async () =>
                await boundedStore.PublishAsync(channel, catalog.Manifest.GetExactBytes(), Stored(catalog), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a work budget failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        await Assert.That(async () => await boundedStore.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments(false, "Open API/3", "Open API/3", true)]
    [Arguments(true, "Open API/3", "Open API/3", true)]
    [Arguments(false, null, "OpenAPI//3", true)]
    [Arguments(true, null, "OpenAPI//3", true)]
    [Arguments(false, "OpenAPI/3", "AsyncAPI/3", true)]
    [Arguments(true, "OpenAPI/3", "AsyncAPI/3", true)]
    [Arguments(false, "Open API/3", "OpenAPI/3", false)]
    [Arguments(true, "Open API/3", "OpenAPI/3", false)]
    [Arguments(false, "OpenAPI/", "OpenAPI/3", false)]
    [Arguments(true, "OpenAPI/", "OpenAPI/3", false)]
    public async Task CandidateGraphValidationRejectsInvalidApiFormatsBeforePublishing(
        bool existing, string? groupFormat, string versionFormat, bool includeResources)
    {
        // The producer view rejects these formats during capture, so the candidate graph is edited after capture.
        var validCapture = await CaptureApiAsync("apigroup", "api", "OpenAPI/3", "openapi/3", includeResources);
        var invalidGraph = JsonNode.Parse(validCapture.GetExactRegistryBytes())!.AsObject();
        var invalidGroup = invalidGraph["gs"]!["g"]!.AsObject();
        if (groupFormat is null) { invalidGroup.Remove("format"); }
        else { invalidGroup["format"] = groupFormat; }
        if (!includeResources)
        {
            await Assert.That(invalidGroup["rs"]!.AsObject()).IsEmpty();
            await Assert.That(validCapture.Documents).IsEmpty();
        }
        else
        {
            var item = invalidGraph["gs"]!["g"]!["rs"]!["item"]!.AsObject();
            if (item.ContainsKey("format")) { item["format"] = versionFormat; }
            foreach (var version in item["versions"]!.AsObject())
            {
                version.Value!["format"] = versionFormat;
            }
        }
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            invalidGraph.WriteTo(writer);
        }
        var invalidBytes = buffer.ToArray();
        var access = StorageAccess();
        var valid = validCapture.PrepareOffline("urn:example:apis", access, "/publications/team/objects");
        var invalidDescriptor = new PublicationByteDescriptor(
            new(access, "/publications/team/objects/invalid-graph/versions/content"),
            "sha256:" + Convert.ToHexString(SHA256.HashData(invalidBytes)).ToLowerInvariant(), invalidBytes.Length);
        var invalidManifest = PublicationManifest.Create(valid.Manifest.Scope, valid.Manifest.Capture,
            valid.Manifest.Completeness, invalidDescriptor, valid.Manifest.Documents);
        var invalidObjects = valid.Objects
            .Where(item => !PublicationReferenceComparer.DescriptorsEqual(item.Descriptor, valid.Manifest.Registry))
            .Select(item => new PublicationStoredObject(item.Descriptor, item.GetExactBytes()))
            .Append(new PublicationStoredObject(invalidDescriptor, invalidBytes)).ToArray();
        var persistence = new InMemoryRegistryPersistence();
        var verifier = new PublicationChannelStore(persistence, access, candidateValidator: async (snapshot, token) =>
        {
            await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
        });
        const string channel = "/publications/team/channels/api";
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await verifier.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), 0);
        }
        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }
        var store = new PublicationChannelStore(persistence, access, maxValidationReads: 2,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, invalidManifest.GetExactBytes(), invalidObjects, existing ? 1 : 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid API metadata.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected the API validation diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/format");
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation);
            var invalidKey = "publication/v1/objects/" +
                PublicationReferenceComparer.GetReferenceIdentityKey(invalidDescriptor.Reference);
            await Assert.That(after.Find(invalidKey)).IsNull();
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var retained = await store.OpenChannelAsync(channel);
            await Assert.That(retained.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(retained.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }
        var accepted = await verifier.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid),
            existing ? 1 : 0);
        await Assert.That((await verifier.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(accepted.Snapshot.Digest);
    }

    [Test]
    [Arguments("apigroup", null)]
    [Arguments("apigroup", "OpenAPI/3")]
    [Arguments("apigroup", "VendorCustom/2026.1")]
    [Arguments("g", "Open API/3")]
    public async Task CandidateGraphValidationAcceptsEmptyGroupsWithApplicableFormatRules(
        string groupSingular, string? groupFormat)
    {
        var capture = await CaptureApiAsync(groupSingular, "api", groupFormat, "unused", includeResources: false);
        using var graph = JsonDocument.Parse(capture.GetExactRegistryBytes());
        var group = graph.RootElement.GetProperty("gs").GetProperty("g");
        await Assert.That(group.GetProperty("rs").EnumerateObject()).IsEmpty();
        await Assert.That(capture.Documents).IsEmpty();
        if (groupFormat is null)
        {
            await Assert.That(group.TryGetProperty("format", out _)).IsFalse();
        }
        else
        {
            await Assert.That(group.GetProperty("format").GetString()).IsEqualTo(groupFormat);
        }
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:apis", access, "/publications/team/objects");
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/api";

        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    [Arguments("g", "api")]
    [Arguments("apigroup", "other")]
    public async Task CandidateGraphValidationDoesNotApplyApiVersionRulesToOtherModelTypes(
        string groupSingular, string resourceSingular)
    {
        var capture = await CaptureApiAsync(groupSingular, resourceSingular, "OpenAPI/3", "OpenAPI//3");
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:apis", access, "/publications/team/objects");
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/api";

        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    public async Task ApiMetadataValidationUsesTheSharedFederationWorkBudget()
    {
        var format = "OpenAPI/" + new string('a', 1024);
        var ordinaryCapture = await CaptureApiAsync("g", "api", format, format);
        var apiCapture = await CaptureApiAsync("apigroup", "api", format, format);
        var access = StorageAccess();
        var ordinary = ordinaryCapture.PrepareOffline("urn:example:apis", access, "/publications/team/objects");
        var api = apiCapture.PrepareOffline("urn:example:apis", access, "/publications/team/objects");
        var ordinaryBudget = new FederationReadBudget();
        var apiBudget = new FederationReadBudget();
        var ordinaryStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: ordinaryBudget,
                    cancellationToken: token);
            });
        var apiStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: apiBudget,
                    cancellationToken: token);
            });
        const string channel = "/publications/team/channels/api";

        await ordinaryStore.PublishAsync(channel, ordinary.Manifest.GetExactBytes(), Stored(ordinary), 0);
        await apiStore.PublishAsync(channel, api.Manifest.GetExactBytes(), Stored(api), 0);

        await Assert.That(apiBudget.Work).IsGreaterThanOrEqualTo(ordinaryBudget.Work + 3 * format.Length);
        var persistence = new InMemoryRegistryPersistence();
        var boundedBudget = new FederationReadBudget(new(maxWork: ordinaryBudget.Work + 512));
        var boundedStore = new PublicationChannelStore(persistence, access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: boundedBudget,
                    cancellationToken: token);
            });
        var failure = await Assert.That(async () =>
                await boundedStore.PublishAsync(channel, api.Manifest.GetExactBytes(), Stored(api), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a work budget failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        await Assert.That(async () => await boundedStore.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments(false, "group-envelope")]
    [Arguments(true, "group-envelope")]
    [Arguments(false, "group-protocol")]
    [Arguments(true, "group-protocol")]
    [Arguments(false, "version-protocol")]
    [Arguments(true, "version-protocol")]
    [Arguments(false, "http-query")]
    [Arguments(true, "http-query")]
    [Arguments(false, "group-constraint")]
    [Arguments(true, "group-constraint")]
    [Arguments(false, "envelope-constraint")]
    [Arguments(true, "envelope-constraint")]
    [Arguments(false, "base-reference")]
    [Arguments(true, "base-reference")]
    public async Task CandidateGraphValidationRejectsInvalidMessageMetadataBeforePublishing(bool existing, string problem)
    {
        var (groupMetadata, firstVersion, secondVersion, expectedPath) = problem switch
        {
            "group-envelope" => ("""{"envelope":"CloudEvents"}""", "{}", "{}", "/envelope"),
            "group-protocol" => ("""{"protocol":"MQTT"}""", "{}", "{}", "/protocol"),
            "version-protocol" => ("{}", """{"protocol":"MQTT","protocoloptions":{}}""", "{}", "/protocol"),
            "http-query" => ("{}", """{"protocol":"HTTP","protocoloptions":{"query":[{"name":"foo","value":17}]}}""",
                "{}", "/protocoloptions/query/0/value"),
            "group-constraint" => ("""{"protocol":"AMQP/1.0"}""",
                """{"protocol":"MQTT/5.0","protocoloptions":{}}""",
                """{"protocol":"AMQP/1.0","protocoloptions":{}}""", "/protocol"),
            "envelope-constraint" => ("""{"envelope":"CloudEvents/1.0"}""",
                """{"envelope":"CloudEvents/1.0.1","envelopemetadata":{}}""",
                """{"envelope":"CloudEvents/1.0","envelopemetadata":{}}""", "/envelope"),
            "base-reference" => ("{}", """{"basemessage":"/missing/g/rs/item"}""", "{}", "/basemessage"),
            _ => throw new ArgumentOutOfRangeException(nameof(problem))
        };
        var validCapture = await CaptureMessageAsync(RegistryDomainRules.MessageModelUri,
            RegistryDomainRules.MessageModelUri, """{"protocol":"HTTP"}""",
            """{"protocol":"HTTP","protocoloptions":{"query":[{"name":"foo","value":"bar"}]}}""",
            """{"protocol":"http","protocoloptions":{"status":"200"}}""");
        var invalidCapture = await CaptureMessageAsync(RegistryDomainRules.MessageModelUri,
            RegistryDomainRules.MessageModelUri, groupMetadata, firstVersion, secondVersion);
        var access = StorageAccess();
        var valid = validCapture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var invalid = invalidCapture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, access, maxValidationReads: 2,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await store.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), 0);
        }
        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, invalid.Manifest.GetExactBytes(), Stored(invalid), existing ? 1 : 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid Message metadata.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected the Message validation diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo(expectedPath);
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation);
            var invalidKey = "publication/v1/objects/" +
                PublicationReferenceComparer.GetReferenceIdentityKey(invalid.Manifest.Registry.Reference);
            await Assert.That(after.Find(invalidKey)).IsNull();
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var retained = await store.OpenChannelAsync(channel);
            await Assert.That(retained.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(retained.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }
        var accepted = await store.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), existing ? 1 : 0);
        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(accepted.Snapshot.Digest);
    }

    [Test]
    [Arguments("", RegistryDomainRules.MessageModelUri, true)]
    [Arguments("https://xregistry.io/xreg/domains/message/specs/model.json#other", "", true)]
    [Arguments("https://xregistry.io/xreg/domains/Message/specs/model.json", "", true)]
    [Arguments(RegistryDomainRules.MessageModelUri, "", false)]
    [Arguments("", "https://xregistry.io/xreg/domains/message/specs/model.json#other", false)]
    public async Task CandidateGraphValidationDoesNotInferMessageCompatibility(
        string groupCompatibility, string resourceCompatibility, bool invalidGroup)
    {
        var capture = await CaptureMessageAsync(groupCompatibility, resourceCompatibility,
            invalidGroup ? """{"protocol":"MQTT"}""" : "{}",
            invalidGroup ? "{}" : """{"protocol":"MQTT","protocoloptions":{}}""", "{}");
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";

        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    public async Task CandidateGraphValidationAppliesEndpointGroupConstraintsToCompatibleMessages()
    {
        var capture = await CaptureMessageAsync(RegistryDomainRules.EndpointModelUri, RegistryDomainRules.MessageModelUri,
            """{"usage":["producer"],"protocol":"AMQP/1.0"}""", """{"protocol":"MQTT/5.0","protocoloptions":{}}""",
            """{"protocol":"AMQP/1.0","protocoloptions":{}}""");
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Group constraint failure.");

        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected the Group constraint diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/protocol");
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
    }

    [Test]
    [Arguments("CloudEvents/1.0.1", true)]
    [Arguments("CloudEvents/1.1", false)]
    public async Task CandidateGraphValidationUsesEndpointEnvelopeRefinement(string versionEnvelope, bool accepted)
    {
        var version = new JsonObject
        {
            ["envelope"] = versionEnvelope,
            ["envelopemetadata"] = new JsonObject()
        }.ToJsonString();
        var capture = await CaptureMessageAsync(RegistryDomainRules.EndpointModelUri, RegistryDomainRules.MessageModelUri,
            """{"usage":["producer"],"envelope":"CloudEvents/1.0"}""", version,
            """{"envelope":"CloudEvents/1.0","envelopemetadata":{}}""");
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";

        if (accepted)
        {
            var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);
            await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        }
        else
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an envelope mismatch.");
            var cause = failure.InnerException as RegistryException
                ?? throw new InvalidOperationException("Expected the envelope constraint diagnostic.");
            await Assert.That(cause.Diagnostic.Path).IsEqualTo("/envelope");
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.Generation).IsEqualTo(0L);
            await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        }
    }

    [Test]
    public async Task CandidateGraphValidationDoesNotResolveMessageBaseReferences()
    {
        var capture = await CaptureMessageAsync("", RegistryDomainRules.MessageModelUri, "{}",
            """{"basemessage":"/gs/g/rs/missing"}""", "{}");
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";

        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    [Arguments(false, "/gs/g/rs/item")]
    [Arguments(true, "/gs/g/rs/item")]
    [Arguments(false, "/gs/g")]
    [Arguments(true, "/gs/g")]
    [Arguments(false, "/gs/g/schemas/missing/versions/1")]
    [Arguments(true, "/gs/g/schemas/missing/versions/1")]
    [Arguments(false, "/gs/g/schemas/missing/meta")]
    [Arguments(true, "/gs/g/schemas/missing/meta")]
    [Arguments(false, "/unknown/g/schemas/missing")]
    [Arguments(true, "/unknown/g/schemas/missing")]
    [Arguments(false, "/GS/g/schemas/missing")]
    [Arguments(true, "/GS/g/schemas/missing")]
    [Arguments(false, "https://example.test/gs/g/schemas/missing")]
    [Arguments(true, "https://example.test/gs/g/schemas/missing")]
    public async Task CandidateGraphValidationRejectsInvalidMessageSchemaReferencesBeforePublishing(bool existing, string reference)
    {
        var validCapture = await CaptureMessageAsync("", RegistryDomainRules.MessageModelUri, "{}",
            """{"dataschemaxid":"/gs/g/schemas/missing"}""", "{}", schemaCompatibility: RegistryDomainRules.SchemaModelUri);
        var invalidMetadata = new JsonObject { ["dataschemaxid"] = reference }.ToJsonString();
        var invalidCapture = await CaptureMessageAsync("", RegistryDomainRules.MessageModelUri, "{}",
            invalidMetadata, "{}", schemaCompatibility: RegistryDomainRules.SchemaModelUri);
        var access = StorageAccess();
        var valid = validCapture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var invalid = invalidCapture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, access, maxValidationReads: 2,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await store.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), 0);
        }
        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, invalid.Manifest.GetExactBytes(), Stored(invalid), existing ? 1 : 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Schema reference diagnostic.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected the Schema reference validation diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/dataschemaxid");
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation);
            var invalidKey = "publication/v1/objects/" +
                PublicationReferenceComparer.GetReferenceIdentityKey(invalid.Manifest.Registry.Reference);
            await Assert.That(after.Find(invalidKey)).IsNull();
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var retained = await store.OpenChannelAsync(channel);
            await Assert.That(retained.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(retained.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }
        var accepted = await store.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), existing ? 1 : 0);
        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(accepted.Snapshot.Digest);
    }

    [Test]
    [Arguments(RegistryDomainRules.MessageModelUri, RegistryDomainRules.SchemaModelUri, "/gs/g/schemas/missing", true)]
    [Arguments(RegistryDomainRules.MessageModelUri, RegistryDomainRules.SchemaModelUri, "/gs/%67/schemas/f%75ture", true)]
    [Arguments(RegistryDomainRules.MessageModelUri, "", "/gs/g/schemas/missing", false)]
    [Arguments(RegistryDomainRules.MessageModelUri, "https://xregistry.io/xreg/domains/schema/specs/model.json#other", "/gs/g/schemas/missing", false)]
    [Arguments(RegistryDomainRules.MessageModelUri, "https://xregistry.io/xreg/domains/Schema/specs/model.json", "/gs/g/schemas/missing", false)]
    [Arguments("", RegistryDomainRules.SchemaModelUri, "/gs/g/rs/item", true)]
    [Arguments("https://xregistry.io/xreg/domains/Message/specs/model.json", RegistryDomainRules.SchemaModelUri, "/gs/g/rs/item", true)]
    public async Task CandidateGraphValidationUsesExplicitMessageAndSchemaModelTypes(
        string messageCompatibility, string schemaCompatibility, string reference, bool accepted)
    {
        var metadata = new JsonObject { ["dataschemaxid"] = reference }.ToJsonString();
        var capture = await CaptureMessageAsync("", messageCompatibility, "{}", metadata, "{}",
            schemaCompatibility: schemaCompatibility);
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, access, maxValidationReads: 2,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";

        if (accepted)
        {
            var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);
            await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        }
        else
        {
            var failure = await Assert.That(async () =>
                    await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a Schema type diagnostic.");
            var cause = failure.InnerException as RegistryException
                ?? throw new InvalidOperationException("Expected the Schema reference validation diagnostic.");
            await Assert.That(cause.Diagnostic.Path).IsEqualTo("/dataschemaxid");
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.Generation).IsEqualTo(0L);
            await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        }
    }

    [Test]
    public async Task CandidateGraphValidationDoesNotResolveOrCompareMessageSchemaReferences()
    {
        const string reference = "/gs/g/schemas/missing";
        const string uri = "https://other.example/schema#Thing";
        var metadata = new JsonObject
        {
            ["dataschemaxid"] = reference,
            ["dataschemaformat"] = "JSONSchema/draft-07",
            ["dataschemauri"] = uri
        }.ToJsonString();
        var capture = await CaptureMessageAsync("", RegistryDomainRules.MessageModelUri, "{}", metadata, "{}",
            schemaCompatibility: RegistryDomainRules.SchemaModelUri);
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        CapturedRegistryReadSource? captured = null;
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access, maxValidationReads: 2,
            candidateValidator: async (snapshot, token) =>
            {
                captured = await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";

        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        var retained = captured ?? throw new InvalidOperationException("Expected the validated captured source.");
        var result = await retained.ReadAsync(new(FederationOperation.Entity, "/gs/g/rs/item/versions/v1"));
        var message = result.Metadata.GetProperty("entity");
        await Assert.That(message.GetProperty("dataschemaxid").GetString()).IsEqualTo(reference);
        await Assert.That(message.GetProperty("dataschemauri").GetString()).IsEqualTo(uri);
    }

    [Test]
    public async Task MessageSchemaReferenceTypeValidationUsesTheSharedFederationWorkBudget()
    {
        var reference = "/gs/" + new string('g', 100) + "/schemas/" + new string('s', 100);
        var metadata = new JsonObject { ["dataschemaxid"] = reference }.ToJsonString();
        var ordinaryCapture = await CaptureMessageAsync("",
            "https://xregistry.io/xreg/domains/Message/specs/model.json", "{}", metadata, metadata,
            schemaCompatibility: RegistryDomainRules.SchemaModelUri);
        var messageCapture = await CaptureMessageAsync("", RegistryDomainRules.MessageModelUri, "{}", metadata, metadata,
            schemaCompatibility: RegistryDomainRules.SchemaModelUri);
        var access = StorageAccess();
        var ordinary = ordinaryCapture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var message = messageCapture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var ordinaryBudget = new FederationReadBudget();
        var messageBudget = new FederationReadBudget();
        var ordinaryStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: ordinaryBudget,
                    cancellationToken: token);
            });
        var messageStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: messageBudget,
                    cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";

        await ordinaryStore.PublishAsync(channel, ordinary.Manifest.GetExactBytes(), Stored(ordinary), 0);
        await messageStore.PublishAsync(channel, message.Manifest.GetExactBytes(), Stored(message), 0);

        await Assert.That(messageBudget.Work).IsGreaterThanOrEqualTo(ordinaryBudget.Work + 2 * reference.Length);
        var persistence = new InMemoryRegistryPersistence();
        var boundedBudget = new FederationReadBudget(new(maxWork: ordinaryBudget.Work + reference.Length));
        var boundedStore = new PublicationChannelStore(persistence, access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: boundedBudget,
                    cancellationToken: token);
            });
        var failure = await Assert.That(async () =>
                await boundedStore.PublishAsync(channel, message.Manifest.GetExactBytes(), Stored(message), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a work budget failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        await Assert.That(async () => await boundedStore.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments("group")]
    [Arguments("version")]
    [Arguments("group-constraints")]
    public async Task MessageMetadataValidationUsesTheSharedFederationWorkBudget(string scope)
    {
        var large = new string('a', 2048);
        var selector = "Example/" + large;
        var groupMetadata = scope is "group" or "group-constraints"
            ? new JsonObject { ["protocol"] = selector }.ToJsonString() : "{}";
        var versionMetadata = scope switch
        {
            "group" => "{}",
            "version" => new JsonObject
            {
                ["protocol"] = "HTTP",
                ["protocoloptions"] = new JsonObject { ["path"] = "/" + large }
            }.ToJsonString(),
            "group-constraints" => new JsonObject
            {
                ["protocol"] = selector,
                ["protocoloptions"] = new JsonObject()
            }.ToJsonString(),
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
        var secondVersion = scope == "group-constraints" ? versionMetadata : "{}";
        var ordinaryCapture = await CaptureMessageAsync("", "", groupMetadata, versionMetadata, secondVersion);
        var messageCapture = await CaptureMessageAsync(scope is "group" or "group-constraints"
                ? RegistryDomainRules.MessageModelUri : "",
            scope is "version" or "group-constraints" ? RegistryDomainRules.MessageModelUri : "",
            groupMetadata, versionMetadata, secondVersion);
        var access = StorageAccess();
        var ordinary = ordinaryCapture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var message = messageCapture.PrepareOffline("urn:example:messages", access, "/publications/team/objects");
        var ordinaryBudget = new FederationReadBudget();
        var messageBudget = new FederationReadBudget();
        var ordinaryStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: ordinaryBudget,
                    cancellationToken: token);
            });
        var messageStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: messageBudget,
                    cancellationToken: token);
            });
        const string channel = "/publications/team/channels/messages";

        await ordinaryStore.PublishAsync(channel, ordinary.Manifest.GetExactBytes(), Stored(ordinary), 0);
        await messageStore.PublishAsync(channel, message.Manifest.GetExactBytes(), Stored(message), 0);

        var expectedCharge = scope == "group-constraints" ? 5 * large.Length : large.Length;
        await Assert.That(messageBudget.Work).IsGreaterThanOrEqualTo(ordinaryBudget.Work + expectedCharge);
        var persistence = new InMemoryRegistryPersistence();
        var boundedBudget = new FederationReadBudget(new(maxWork: ordinaryBudget.Work + 512));
        var boundedStore = new PublicationChannelStore(persistence, access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: boundedBudget,
                    cancellationToken: token);
            });
        var failure = await Assert.That(async () =>
                await boundedStore.PublishAsync(channel, message.Manifest.GetExactBytes(), Stored(message), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a work budget failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        await Assert.That(async () => await boundedStore.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    [Arguments(false, "missing-usage")]
    [Arguments(true, "missing-usage")]
    [Arguments(false, "roles")]
    [Arguments(true, "roles")]
    [Arguments(false, "option-kind")]
    [Arguments(true, "option-kind")]
    [Arguments(false, "template")]
    [Arguments(true, "template")]
    [Arguments(false, "media-usage")]
    [Arguments(true, "media-usage")]
    public async Task CandidateGraphValidationRejectsInvalidEndpointGroupsBeforePublishing(bool existing, string problem)
    {
        var (invalidMetadata, expectedPath) = problem switch
        {
            "missing-usage" => ("{}", "/usage"),
            "roles" => ("""{"usage":["producer","subscriber"]}""", "/usage"),
            "option-kind" => ("""{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"deployed":"true"}}""",
                "/protocoloptions/deployed"),
            "template" => ("""{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"query":{"target":"{+id}"}}}""",
                "/protocoloptions/query/target"),
            "media-usage" => ("""{"usage":["consumer"],"protocol":"SRT","protocoloptions":{"streamformat":"mpegts"}}""",
                "/protocoloptions/streamformat"),
            _ => throw new ArgumentOutOfRangeException(nameof(problem))
        };
        var validCapture = await CaptureMessageAsync(RegistryDomainRules.EndpointModelUri, "",
            """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"query":{"target":"{id}"}}}""",
            "{}", "{}");
        var invalidCapture = await CaptureMessageAsync(RegistryDomainRules.EndpointModelUri, "",
            invalidMetadata, "{}", "{}");
        var access = StorageAccess();
        var valid = validCapture.PrepareOffline("urn:example:endpoints", access, "/publications/team/objects");
        var invalid = invalidCapture.PrepareOffline("urn:example:endpoints", access, "/publications/team/objects");
        var persistence = new InMemoryRegistryPersistence();
        var store = new PublicationChannelStore(persistence, access, maxValidationReads: 2,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/endpoints";
        PublicationOpenRecord? previous = null;
        if (existing)
        {
            previous = await store.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), 0);
        }
        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }

        var failure = await Assert.That(async () =>
                await store.PublishAsync(channel, invalid.Manifest.GetExactBytes(), Stored(invalid), existing ? 1 : 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid Endpoint metadata.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected the Endpoint validation diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo(expectedPath);
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation);
            var invalidKey = "publication/v1/objects/" +
                PublicationReferenceComparer.GetReferenceIdentityKey(invalid.Manifest.Registry.Reference);
            await Assert.That(after.Find(invalidKey)).IsNull();
        }
        if (previous is null)
        {
            await Assert.That(async () => await store.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
        }
        else
        {
            var retained = await store.OpenChannelAsync(channel);
            await Assert.That(retained.Snapshot.Digest).IsEqualTo(previous.Snapshot.Digest);
            await Assert.That(retained.Channel!.Epoch).IsEqualTo(previous.Channel!.Epoch);
        }
        var accepted = await store.PublishAsync(channel, valid.Manifest.GetExactBytes(), Stored(valid), existing ? 1 : 0);
        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(accepted.Snapshot.Digest);
    }

    [Test]
    [Arguments("")]
    [Arguments("https://xregistry.io/xreg/domains/endpoint/specs/model.json#other")]
    [Arguments("https://xregistry.io/xreg/domains/Endpoint/specs/model.json")]
    public async Task CandidateGraphValidationDoesNotInferEndpointCompatibility(string compatibility)
    {
        var capture = await CaptureMessageAsync(compatibility, "", """{"usage":["producer","subscriber"]}""",
            "{}", "{}");
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:endpoints", access, "/publications/team/objects");
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, cancellationToken: token);
            });
        const string channel = "/publications/team/channels/endpoints";

        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    public async Task CandidateGraphValidationExcludesResourceCollectionsFromEndpointGroupMetadata()
    {
        var values = string.Join(',', Enumerable.Repeat(0, 50_010));
        var version = """{"protocoloptions":{"opaque":[""" + values + "]}}";
        var limits = new FederationReadLimits(maxWork: 10_000_000);
        var capture = await CaptureMessageAsync(RegistryDomainRules.EndpointModelUri, "",
            """{"usage":["producer"],"protocol":"HTTP"}""", version, version, new FederationReadBudget(limits));
        using var registry = JsonDocument.Parse(capture.GetExactRegistryBytes());
        var group = registry.RootElement.GetProperty("gs").GetProperty("g");
        var wholeGroupFailure = await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(group))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected the whole-Group node limit.");
        var nodeLimit = wholeGroupFailure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected the underlying node-limit diagnostic.");
        await Assert.That(nodeLimit.Diagnostic.Code).IsEqualTo("node_limit");
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:endpoints", access, "/publications/team/objects",
            new FederationReadBudget(limits));
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: new FederationReadBudget(limits),
                    cancellationToken: token);
            });
        const string channel = "/publications/team/channels/endpoints";

        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);

        await Assert.That((await store.OpenChannelAsync(channel)).Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
    }

    [Test]
    public async Task EndpointMetadataValidationUsesTheSharedFederationWorkBudget()
    {
        var metadata = new JsonObject
        {
            ["usage"] = new JsonArray("producer"),
            ["protocol"] = "HTTP",
            ["protocoloptions"] = new JsonObject
            {
                ["query"] = new JsonObject { ["target"] = new string('a', 2048) }
            }
        }.ToJsonString();
        var ordinaryCapture = await CaptureMessageAsync("", "", metadata, "{}", "{}");
        var endpointCapture = await CaptureMessageAsync(RegistryDomainRules.EndpointModelUri, "", metadata, "{}", "{}");
        var access = StorageAccess();
        var ordinary = ordinaryCapture.PrepareOffline("urn:example:endpoints", access, "/publications/team/objects");
        var endpoint = endpointCapture.PrepareOffline("urn:example:endpoints", access, "/publications/team/objects");
        var ordinaryBudget = new FederationReadBudget();
        var endpointBudget = new FederationReadBudget();
        var ordinaryStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: ordinaryBudget,
                    cancellationToken: token);
            });
        var endpointStore = new PublicationChannelStore(new InMemoryRegistryPersistence(), access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: endpointBudget,
                    cancellationToken: token);
            });
        const string channel = "/publications/team/channels/endpoints";

        await ordinaryStore.PublishAsync(channel, ordinary.Manifest.GetExactBytes(), Stored(ordinary), 0);
        await endpointStore.PublishAsync(channel, endpoint.Manifest.GetExactBytes(), Stored(endpoint), 0);

        await Assert.That(endpointBudget.Work).IsGreaterThanOrEqualTo(ordinaryBudget.Work + 2048);
        var persistence = new InMemoryRegistryPersistence();
        var boundedBudget = new FederationReadBudget(new(maxWork: ordinaryBudget.Work + 512));
        var boundedStore = new PublicationChannelStore(persistence, access,
            candidateValidator: async (snapshot, token) =>
            {
                await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: boundedBudget,
                    cancellationToken: token);
            });
        var failure = await Assert.That(async () =>
                await boundedStore.PublishAsync(channel, endpoint.Manifest.GetExactBytes(), Stored(endpoint), 0))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a work budget failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords()).IsEmpty();
        await Assert.That(async () => await boundedStore.OpenChannelAsync(channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    public async Task OfflineCapturePreservesAuthoredIdentifiersAndLinksAgainstItsOriginalBase()
    {
        const string version = "/gs/g/rs/item/versions/v2";
        const string alias = "/gs/g/rs/alias";
        const string originalBase = "https://author.test/first/v2/";
        var authored = """{ "id" : "urn:original:manual", "href" : "../unselected.json" }"""u8.ToArray();
        var source = Source("first");
        source.JsonDocumentBytes = authored;
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v2"), "v2");
        source.Source.Entities[version]["contenttype"] = "application/json";
        source.Source.AddAlias("g", "alias", "/gs/g/rs/item");

        await using var view = View(source);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var association = prepared.Manifest.Documents.Single();
        await Assert.That(association.ViewVersion).IsEqualTo(version);
        await Assert.That(association.OriginRegistry).IsEqualTo("urn:author:first");
        await Assert.That(association.OriginVersion).IsEqualTo("/original/o/files/first/versions/v2");
        await Assert.That(association.Base).IsEqualTo(originalBase);
        await Assert.That(source.Source.Reads.Where(request => request.Operation == FederationOperation.Document)
            .Select(request => request.Target).SequenceEqual([version])).IsTrue();

        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access);
        const string channel = "/publications/team/channels/stable";
        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);
        var reader = new PublicationReadClient((_, _) => ValueTask.FromResult(store.OpenReadBinding()));
        var snapshot = await reader.OpenRecordAsync(selected);
        var relocated = await CapturedRegistryReadSource.FromPublicationAsync(snapshot);
        var result = await relocated.ReadAsync(new(FederationOperation.Document, alias));
        await Assert.That(result.SelectedXid).IsEqualTo(version);
        await Assert.That(result.Document!.Base).IsEqualTo(originalBase);
        var bytes = await Bytes(result.Document);
        await Assert.That(bytes.SequenceEqual(authored)).IsTrue();
        var href = RegistryJson.Parse(bytes).RootElement.GetProperty("href").GetString();
        await Assert.That(new Uri(new Uri(result.Document.Base!), href!).AbsoluteUri)
            .IsEqualTo("https://author.test/first/unselected.json");
    }

    [Test]
    public async Task PreparedCandidateReconstructsThroughThePinnedInProcessStoreBinding()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"), "v2");
        source.Source.AddAlias("g", "alias", "/gs/g/rs/item");
        ProducerPublicationCapture capture;
        await using (var view = View(source))
        {
            capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var access = StorageAccess();
        var prepared = capture.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var store = new PublicationChannelStore(new InMemoryRegistryPersistence(), access);
        const string channel = "/publications/team/channels/stable";
        var selected = await store.PublishAsync(channel, prepared.Manifest.GetExactBytes(), Stored(prepared), 0);
        var reader = new PublicationReadClient((_, _) => ValueTask.FromResult(store.OpenReadBinding()));
        var opened = await reader.OpenChannelAsync(access, channel);

        var nextSource = Source("first");
        nextSource.Source.AddGroup("g");
        nextSource.Source.AddResource("g", "item", Versions("v1", "v2", "v3"), "v3");
        ProducerPublicationCapture nextCapture;
        await using (var view = View(nextSource))
        {
            nextCapture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var nextPrepared = nextCapture.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var next = await store.PublishAsync(channel, nextPrepared.Manifest.GetExactBytes(), Stored(nextPrepared),
            selected.Channel!.Epoch);
        await Assert.That(next.Snapshot.Digest).IsNotEqualTo(selected.Snapshot.Digest);
        await store.DeleteChannelAsync(channel, next.Channel!.Epoch);
        var retained = await reader.OpenRecordAsync(opened.OpenRecord);
        var reconstructed = await CapturedRegistryReadSource.FromPublicationAsync(retained);

        await Assert.That(retained.OpenRecord.Snapshot.Digest).IsEqualTo(selected.Snapshot.Digest);
        await Assert.That(reconstructed.GetExactRegistryBytes().SequenceEqual(capture.GetExactRegistryBytes())).IsTrue();
        var result = await reconstructed.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/alias"));
        await Assert.That(result.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(result.Document!.Base).IsEqualTo("https://author.test/first/v2/");
        await Assert.That(Convert.ToHexString(await Bytes(result.Document))).IsEqualTo("00FF0D0A");
        await Assert.That(source.Closes).IsEqualTo(1);
        await Assert.That(nextSource.Closes).IsEqualTo(1);
        await Assert.That(async () => await reader.OpenChannelAsync(access, channel)).Throws<KeyNotFoundException>();
    }

    [Test]
    public async Task PreparedCandidateSurvivesDurableChannelReopenAndOfflinePackageReplay()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"), "v2");
        source.Source.AddAlias("g", "alias", "/gs/g/rs/item");
        ProducerPublicationCapture first;
        await using (var view = View(source))
        {
            first = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var access = StorageAccess();
        var preparedFirst = first.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var nextSource = Source("first");
        nextSource.Source.AddGroup("g");
        nextSource.Source.AddResource("g", "item", Versions("v1", "v2", "v3"), "v3");
        ProducerPublicationCapture next;
        await using (var view = View(nextSource))
        {
            next = await view.CapturePublicationContentsAsync(ResolveOrigin);
        }
        var preparedNext = next.PrepareOffline("urn:example:release", access, "/publications/team/objects");
        var storeDirectory = Path.Combine(Path.GetTempPath(), "xregistry-prepared-store-" + Guid.NewGuid().ToString("N"));
        var packageDirectory = Path.Combine(Path.GetTempPath(), "xregistry-prepared-package-" + Guid.NewGuid().ToString("N"));
        const string channel = "/publications/team/channels/stable";
        Directory.CreateDirectory(storeDirectory);
        try
        {
            PublicationOpenRecord initial;
            PublicationOpenRecord advanced;
            using (var fileStore = LocalFileStore.Initialize(storeDirectory))
            using (var persistence = new LocalRegistryPersistence(fileStore))
            {
                var store = new PublicationChannelStore(persistence, access);
                initial = await store.PublishAsync(channel, preparedFirst.Manifest.GetExactBytes(),
                    Stored(preparedFirst), 0);
                advanced = await store.PublishAsync(channel, preparedNext.Manifest.GetExactBytes(),
                    Stored(preparedNext), initial.Channel!.Epoch);
                await Assert.That(advanced.Channel!.Epoch).IsEqualTo(initial.Channel.Epoch + 1);
                await Assert.That(advanced.Snapshot.Digest).IsNotEqualTo(initial.Snapshot.Digest);
            }

            using (var fileStore = LocalFileStore.Open(storeDirectory))
            using (var persistence = new LocalRegistryPersistence(fileStore))
            {
                var reopened = new PublicationChannelStore(persistence, access);
                var current = await reopened.OpenChannelAsync(channel);
                await Assert.That(current.Channel!.Epoch).IsEqualTo(advanced.Channel!.Epoch);
                await Assert.That(current.Snapshot.Digest).IsEqualTo(advanced.Snapshot.Digest);
                var retained = await reopened.ReplayOfflineBundleAsync(initial);
                await Assert.That(retained.GetExactManifestBytes().SequenceEqual(preparedFirst.Manifest.GetExactBytes())).IsTrue();
                await retained.WritePackageAsync(packageDirectory);
            }

            Directory.Delete(storeDirectory, recursive: true);
            var descriptor = preparedFirst.Manifest.Documents.Single(item =>
                item.ViewVersion == "/gs/g/rs/item/versions/v2").Content;
            var documentPath = Path.Combine(packageDirectory, "objects", descriptor.Digest["sha256:".Length..] + ".bin");
            var originalBytes = await File.ReadAllBytesAsync(documentPath);

            File.Delete(documentPath);
            var missing = await Assert.That(async () => await PublicationPackage.OpenDirectoryAsync(packageDirectory))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing package content to reject replay.");
            await Assert.That(missing.Code).IsEqualTo("unavailable");

            var tampered = (byte[])originalBytes.Clone();
            tampered[0] ^= 0xff;
            await File.WriteAllBytesAsync(documentPath, tampered);
            var corrupt = await Assert.That(async () => await PublicationPackage.OpenDirectoryAsync(packageDirectory))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected tampered package content to reject replay.");
            await Assert.That(corrupt.Code).IsEqualTo("digest_mismatch");

            await File.WriteAllBytesAsync(documentPath, originalBytes);
            var opened = await PublicationPackage.OpenDirectoryAsync(packageDirectory);
            Directory.Delete(packageDirectory, recursive: true);
            var reconstructed = await CapturedRegistryReadSource.FromPublicationAsync(opened);
            var document = await reconstructed.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/alias"));
            await Assert.That(document.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v2");
            await Assert.That(document.Document!.Base).IsEqualTo("https://author.test/first/v2/");
            await Assert.That(Convert.ToHexString(await Bytes(document.Document))).IsEqualTo("00FF0D0A");
            await Assert.That(reconstructed.GetExactRegistryBytes().SequenceEqual(first.GetExactRegistryBytes())).IsTrue();
        }
        finally
        {
            if (Directory.Exists(packageDirectory)) { Directory.Delete(packageDirectory, recursive: true); }
            if (Directory.Exists(storeDirectory)) { Directory.Delete(storeDirectory, recursive: true); }
        }
    }

    [Test]
    [Arguments("partial")]
    [Arguments("owner-change")]
    public async Task PublicationNeverLabelsAPartialOrChangedCompositionAsProducer(string problem)
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1"));
        source.CapabilitiesOverride = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement;
        source.Source.Complete = problem != "partial";
        await using var view = View(source);
        var origins = 0;
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await view.CapturePublicationContentsAsync((xid, selection, document, budget, token) =>
            {
                origins++;
                source.CapabilitiesOverride = RegistryJson.Parse("""{"federation":{"resolution":"consumer"}}""").RootElement;
                return ResolveOrigin(xid, selection, document, budget, token);
            }));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(origins).IsEqualTo(problem == "partial" ? 0 : 1);
    }

    [Test]
    public async Task ReplicaLocationsRetainCapturedIdentityWithoutBackfillingEarlierPackages()
    {
        const string identity = "urn:example:Registry%2fSite";
        var source = Source("first", """
            {"attributes":{"registryuri":{"type":"uriabsolute","readonly":true}},
             "groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
            """);
        source.Source.AddGroup("g");
        async Task<byte[]> Prepare(string? assigned)
        {
            await using var view = new ProducerRegistryView(source.Model, new Uri("https://view.test/registry"),
                "view", [source.Registration()], registryUri: assigned);
            var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
            var prepared = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects");
            return prepared.Objects.Single(item => item.Descriptor.Digest == prepared.Manifest.Registry.Digest).GetExactBytes();
        }
        var before = await Prepare(null);
        var assigned = await Prepare(identity);
        var reads = source.Source.Reads.Count;
        foreach (var endpoint in new[] { "https://first.test/copy", "https://second.test/replica" })
        {
            CapturedRegistryReadSource Open(byte[] bytes, string revision, string? expected = null) =>
                new(bytes, source.Model, new("http", endpoint, revision, true) { RegistryUri = expected },
                    new Dictionary<string, FederationDocument>(StringComparer.Ordinal));
            var original = Open(before, "before");
            var root = await original.ReadAsync(new(FederationOperation.Entity, "/"));
            await Assert.That(root.Context.RegistryUri).IsNull();
            await Assert.That(root.Metadata.GetProperty("entity").TryGetProperty("registryuri", out _)).IsFalse();
            var mismatch = await Assert.That(() => Open(before, "before", identity)).Throws<FederationException>();
            await Assert.That(mismatch!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
            var current = Open(assigned, "assigned", identity);
            var replica = await current.ReadAsync(new(FederationOperation.Entity, "/", expectedRegistryUri: identity));
            await Assert.That(replica.Context.Source).IsEqualTo(endpoint);
            await Assert.That(replica.Context.RegistryUri).IsEqualTo(identity);
            await Assert.That(replica.Metadata.GetProperty("entity").GetProperty("registryuri").GetString()).IsEqualTo(identity);
            await Assert.That(original.Context.RegistryUri).IsNull();
        }
        await Assert.That(source.Source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments(null)]
    [Arguments("urn:example:Registry%2fSite")]
    public async Task PreparedRegistryGraphRetainsOnlyTheDisclosedViewIdentity(string? registryUri)
    {
        var source = Source("first", """
            {"attributes":{"registryuri":{"type":"uriabsolute","readonly":true}},
             "groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
            """);
        source.Source.AddGroup("g");
        await using var view = new ProducerRegistryView(source.Model, new Uri("https://view.test/registry"),
            "view", [source.Registration()], registryUri: registryUri);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        var prepared = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects");
        var bytes = prepared.Objects.Single(item => item.Descriptor.Digest == prepared.Manifest.Registry.Digest).GetExactBytes();
        await Assert.That(bytes.SequenceEqual(capture.GetExactRegistryBytes())).IsTrue();
        var root = RegistryJson.Parse(bytes).RootElement;
        await Assert.That(root.TryGetProperty("registryuri", out var identity)).IsEqualTo(registryUri is not null);
        if (registryUri is not null) { await Assert.That(identity.GetString()).IsEqualTo(registryUri); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PublicationCaptureUsesViewCapabilitiesAndRejectsAnExplicitWritableView(bool availableMutable)
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v2"), "v2");
        var claims = JsonNode.Parse(ProducerRegistryView.Capabilities.GetRawText())!.AsObject();
        if (availableMutable)
        {
            claims["available"]!["entities"]!["mutable"] = true;
        }
        else
        {
            claims["mutable"] = new JsonArray("entities");
        }
        var writable = RegistryJson.Parse(claims.ToJsonString()).RootElement;
        source.CapabilitiesOverride = writable;

        await using var view = View(source);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        using var graph = JsonDocument.Parse(capture.GetExactRegistryBytes());
        var reported = graph.RootElement.GetProperty("capabilities");
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(reported.GetRawText()),
            JsonNode.Parse(ProducerRegistryView.Capabilities.GetRawText()))).IsTrue();
        await Assert.That(reported.GetProperty("available").GetProperty("entities")
            .GetProperty("mutable").GetBoolean()).IsFalse();
        await Assert.That(reported.TryGetProperty("mutable", out _)).IsFalse();

        var reads = source.Source.Reads.Count(request => request.Operation == FederationOperation.Document);
        await using var invalid = new ProducerRegistryView(source.Model, new Uri("https://view.test/registry"),
            "view", [source.Registration()], capabilities: writable);
        var error = await Assert.That(async () => await invalid.CapturePublicationContentsAsync(ResolveOrigin))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).Contains("must not advertise mutations");
        await Assert.That(source.Source.Reads.Count(request => request.Operation == FederationOperation.Document))
            .IsEqualTo(reads);
    }

    [Test]
    public async Task PreparationReconstructsLocalIncludesButRejectsUnretainedExternalIncludes()
    {
        const string groups = """{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}""";
        var local = RegistryModel.Compile(RegistryJson.Parse(
            """{"attributes":{"first":{"type":"string"},"second":{"$include":"#/attributes/first"}},"groups":""" +
            groups + "}"));
        var externalSource = RegistryJson.Parse("""{"$include":"https://never-fetch.invalid/model","groups":""" +
            groups + "}");
        var external = RegistryModel.CompileCaptured(externalSource, RegistryJson.Parse("""{"groups":""" + groups + "}"));

        var localSource = new ProbeSource("local", new ProducerModelDataSource("local", local));
        await using var localView = View(localSource);
        var localCapture = await localView.CapturePublicationContentsAsync(ResolveOrigin);
        var prepared = localCapture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects");
        await Assert.That(prepared.Manifest.Completeness).IsEqualTo("offline-complete");

        var externalSourceProbe = new ProbeSource("external", new ProducerModelDataSource("external", external));
        await using var externalView = View(externalSourceProbe);
        var externalCapture = await externalView.CapturePublicationContentsAsync(ResolveOrigin);
        using var externalGraph = JsonDocument.Parse(externalCapture.GetExactRegistryBytes());
        await Assert.That(externalGraph.RootElement.GetProperty("modelsource").GetProperty("$include").GetString())
            .IsEqualTo("https://never-fetch.invalid/model");
        var failure = await Assert.That(() => externalCapture.PrepareOffline(
            "urn:example:release", StorageAccess(), "/publications/team/objects")).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task PreparationEnforcesInclusiveWorkAndByteBudgets(int difference)
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"));
        await using var view = View(source);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        var baseline = new FederationReadBudget();
        var expected = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects", baseline);
        var work = new FederationReadBudget(new(maxWork: baseline.Work + difference));
        var bytes = new FederationReadBudget(new(maxTotalBytes: baseline.BytesRead + difference));

        if (difference < 0)
        {
            var workError = await Assert.That(() => capture.PrepareOffline(
                "urn:example:release", StorageAccess(), "/publications/team/objects", work)).Throws<FederationException>();
            var bytesError = await Assert.That(() => capture.PrepareOffline(
                "urn:example:release", StorageAccess(), "/publications/team/objects", bytes)).Throws<FederationException>();
            await Assert.That(workError!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(bytesError!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var byWork = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects", work);
            var byBytes = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects", bytes);
            await Assert.That(byWork.Manifest.GetExactBytes().SequenceEqual(expected.Manifest.GetExactBytes())).IsTrue();
            await Assert.That(byBytes.Manifest.GetExactBytes().SequenceEqual(expected.Manifest.GetExactBytes())).IsTrue();
            await Assert.That(work.Work).IsEqualTo(baseline.Work);
            await Assert.That(bytes.BytesRead).IsEqualTo(baseline.BytesRead);
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task PreparationEnforcesInclusiveObjectAndManifestSizeLimits(int difference)
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1", "v2"));
        await using var view = View(source);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        var baseline = new FederationReadBudget();
        var expected = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects", baseline);
        var objects = new FederationReadBudget(new(maxObjects: baseline.ObjectsRead + difference));
        var result = new FederationReadBudget(new(maxResultBytes: expected.Manifest.GetExactBytes().Length + difference));

        if (difference < 0)
        {
            var objectsError = await Assert.That(() => capture.PrepareOffline(
                "urn:example:release", StorageAccess(), "/publications/team/objects", objects)).Throws<FederationException>();
            var resultError = await Assert.That(() => capture.PrepareOffline(
                "urn:example:release", StorageAccess(), "/publications/team/objects", result)).Throws<FederationException>();
            await Assert.That(objectsError!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(resultError!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(objects.BytesRead).IsEqualTo(baseline.BytesRead - capture.Documents[^1].Document.Length);
        }
        else
        {
            var byObjects = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects", objects);
            var byResult = capture.PrepareOffline("urn:example:release", StorageAccess(), "/publications/team/objects", result);
            await Assert.That(byObjects.Manifest.GetExactBytes().SequenceEqual(expected.Manifest.GetExactBytes())).IsTrue();
            await Assert.That(byResult.Manifest.GetExactBytes().SequenceEqual(expected.Manifest.GetExactBytes())).IsTrue();
            await Assert.That(objects.ObjectsRead).IsEqualTo(baseline.ObjectsRead);
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task CaptureRegistryGraphFitsBothByteLimitsBeforeOpeningDocuments(int delta)
    {
        var baselineSource = Source("first");
        baselineSource.Source.AddGroup("g");
        baselineSource.Source.AddResource("g", "item", Versions("v1"));
        await using var baseline = View(baselineSource);
        var exact = (await baseline.CapturePublicationContentsAsync(ResolveOrigin)).GetExactRegistryBytes();

        var source = Source("first");
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", Versions("v1"));
        var budget = new FederationReadBudget(new(maxObjectBytes: exact.Length + delta, maxResultBytes: exact.Length));
        await using var view = View(source, budget: budget);
        if (delta < 0)
        {
            var failure = await Assert.That(async () => await view.CapturePublicationContentsAsync(ResolveOrigin))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(source.Source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        }
        else
        {
            var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
            await Assert.That(capture.GetExactRegistryBytes().SequenceEqual(exact)).IsTrue();
            await Assert.That(capture.Documents.Count).IsEqualTo(1);
        }
    }

    [Test]
    public async Task PreparationRejectsInvalidStorageSelectionAndCancellation()
    {
        var source = Source("first");
        source.Source.AddGroup("g");
        await using var view = View(source);
        var capture = await view.CapturePublicationContentsAsync(ResolveOrigin);
        var git = new PublicationRegistryAccess("git", "https://publication.test/repository.git",
            new Dictionary<string, string>(StringComparer.Ordinal));

        await Assert.That(() => capture.PrepareOffline("urn:example:release", StorageAccess(),
            "/publications/team/objects/item")).Throws<ArgumentException>();
        var unpinned = await Assert.That(() => capture.PrepareOffline("urn:example:release", git,
            "/publications/team/objects")).Throws<PublicationException>();
        await Assert.That(unpinned!.Code).IsEqualTo("unpinned_reference");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var budget = new FederationReadBudget();
        await Assert.That(() => capture.PrepareOffline("urn:example:release", StorageAccess(),
            "/publications/team/objects", budget, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(budget.Work).IsEqualTo(0L);
    }

    private static PublicationRegistryAccess StorageAccess() =>
        new("http", "https://publication.test/registry", new Dictionary<string, string>(StringComparer.Ordinal));

    private static PublicationStoredObject[] Stored(ProducerPreparedPublication prepared) =>
        prepared.Objects.Select(item => new PublicationStoredObject(item.Descriptor, item.GetExactBytes())).ToArray();

    private sealed class MemoryPublicationBinding(PublicationRegistryAccess access,
        IReadOnlyDictionary<string, byte[]> objects, List<string> openedVersions) : IPublicationReadBinding
    {
        public PublicationRegistryAccess Access => access;

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("An open record must not reopen a channel.");

        public ValueTask<Stream> OpenVersionDocumentAsync(string version, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            openedVersions.Add(version);
            return objects.TryGetValue(version, out var document)
                ? ValueTask.FromResult<Stream>(new MemoryStream(document, writable: false))
                : throw new FederationException(FederationErrorCode.Unavailable, "The fixture does not retain the requested object.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SourceSnapshotEvidenceValidator(string uri) : IPublicationAtomicSourceCaptureValidator
    {
        public string ExtensionUri => uri;
        internal byte[]? Evidence { get; private set; }

        public ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot, ReadOnlyMemory<byte> exactExtensionBytes,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evidence = RegistryJson.Parse(exactExtensionBytes.Span).RootElement;
            if (snapshot.Manifest.Capture != "source-snapshot" ||
                evidence.GetProperty("source").GetString() != "urn:example:pinned-registry" ||
                evidence.GetProperty("revision").GetString() != "revision-1" ||
                evidence.GetProperty("scope").GetString() != snapshot.Manifest.Scope ||
                evidence.GetProperty("registry").GetString() != snapshot.Manifest.Registry.Digest ||
                evidence.GetProperty("document").GetString() != snapshot.Manifest.Documents.Single().Content.Digest)
            {
                throw new InvalidDataException("The provenance does not identify this exact capture.");
            }
            Evidence = exactExtensionBytes.ToArray();
            return ValueTask.CompletedTask;
        }
    }

    private static ProbeSource Source(string name, string? modelSource = null)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(modelSource ??
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}"""));
        return new ProbeSource(name, new ProducerModelDataSource(name, model));
    }

    private static async Task<ProducerPublicationCapture> CaptureCatalogAsync(string compatibility, bool groupOnly,
        bool hasDocument, string firstVersionMetadata)
    {
        var sourceModel = JsonNode.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r",
            "attributes":{"xregurl":{"type":"url"},"registrytypes":{"type":"array","item":{"type":"string"}}}}}}}}
            """)!.AsObject();
        var group = sourceModel["groups"]!["gs"]!;
        var resource = group["resources"]!["rs"]!;
        resource["hasdocument"] = hasDocument;
        if (compatibility.Length != 0)
        {
            (groupOnly ? group : resource)["modelcompatiblewith"] = compatibility;
        }
        var model = RegistryModel.Compile(RegistryJson.Parse(sourceModel.ToJsonString()));
        var source = new ProbeSource("first", new ProducerModelDataSource("first", model));
        source.Source.AddGroup("g");
        source.Source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = firstVersionMetadata,
            ["v2"] = """{"xregurl":"https://registry.example/current"}"""
        }, "v2");
        if (!hasDocument)
        {
            source.Source.Entities["/gs/g/rs/item/versions/v1"].Remove("contenttype");
            source.Source.Entities["/gs/g/rs/item/versions/v2"].Remove("contenttype");
        }
        await using var view = View(source);
        return await view.CapturePublicationContentsAsync(ResolveOrigin);
    }

    private static async Task<ProducerPublicationCapture> CaptureApiAsync(string groupSingular, string resourceSingular,
        string? groupFormat, string versionFormat, bool includeResources = true)
    {
        var sourceModel = JsonNode.Parse("""
            {"groups":{"gs":{"singular":"g","attributes":{"format":{"type":"string"}},
            "resources":{"rs":{"singular":"api","attributes":{"format":{"type":"string","required":true}}}}}}}
            """)!.AsObject();
        var group = sourceModel["groups"]!["gs"]!;
        group["singular"] = groupSingular;
        group["resources"]!["rs"]!["singular"] = resourceSingular;
        var model = RegistryModel.Compile(RegistryJson.Parse(sourceModel.ToJsonString()));
        var source = new ProbeSource("first", new ProducerModelDataSource("first", model));
        var attributes = new JsonObject();
        if (groupFormat is not null) { attributes["format"] = groupFormat; }
        source.Source.AddGroup("g", attributes.ToJsonString());
        if (groupSingular != "g")
        {
            source.Source.Entities["/gs/g"].Remove("gid");
            source.Source.Entities["/gs/g"][groupSingular + "id"] = "g";
        }
        if (includeResources)
        {
            var metadata = new JsonObject { ["format"] = versionFormat }.ToJsonString();
            source.Source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["v1"] = metadata,
                ["v2"] = metadata
            }, "v2");
        }
        await using var view = View(source);
        return await view.CapturePublicationContentsAsync(ResolveOrigin);
    }

    private static async Task<ProducerPublicationCapture> CaptureMessageAsync(string groupCompatibility,
        string resourceCompatibility, string groupMetadata, string firstVersionMetadata, string secondVersionMetadata,
        FederationReadBudget? budget = null, string? schemaCompatibility = null)
    {
        var sourceModel = JsonNode.Parse("""
            {"groups":{"gs":{"singular":"g",
            "attributes":{"envelope":{"type":"string"},"protocol":{"type":"string"},
            "usage":{"type":"array","item":{"type":"string"}},"protocoloptions":{"type":"any"}},
            "resources":{"rs":{"singular":"r","hasdocument":false,"attributes":{
            "basemessage":{"type":"string"},"envelope":{"type":"string"},"envelopeoptions":{"type":"any"},
            "envelopemetadata":{"type":"any"},"protocol":{"type":"string"},"protocoloptions":{"type":"any"},
            "datacontenttype":{"type":"string"},"dataschema":{"type":"any"},
            "dataschemaformat":{"type":"string"},"dataschemauri":{"type":"string"},
            "dataschemaxid":{"type":"string"}}}}}}}
            """)!.AsObject();
        var group = sourceModel["groups"]!["gs"]!;
        var resource = group["resources"]!["rs"]!;
        if (groupCompatibility.Length != 0) { group["modelcompatiblewith"] = groupCompatibility; }
        if (resourceCompatibility.Length != 0) { resource["modelcompatiblewith"] = resourceCompatibility; }
        if (schemaCompatibility is not null)
        {
            var schema = new JsonObject
            {
                ["singular"] = "schema",
                ["hasdocument"] = false
            };
            if (schemaCompatibility.Length != 0) { schema["modelcompatiblewith"] = schemaCompatibility; }
            group["resources"]!["schemas"] = schema;
        }
        var model = RegistryModel.Compile(RegistryJson.Parse(sourceModel.ToJsonString()));
        var source = new ProbeSource("first", new ProducerModelDataSource("first", model)
        {
            JsonLimits = budget is null ? null : new RegistryJsonLimits
            {
                MaxBytes = budget.Limits.MaxResultBytes,
                MaxDepth = budget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork)
            }
        });
        source.Source.AddGroup("g", groupMetadata);
        source.Source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = firstVersionMetadata,
            ["v2"] = secondVersionMetadata
        }, "v2");
        source.Source.Entities["/gs/g/rs/item/versions/v1"].Remove("contenttype");
        source.Source.Entities["/gs/g/rs/item/versions/v2"].Remove("contenttype");
        await using var view = View(source, budget: budget);
        return await view.CapturePublicationContentsAsync(ResolveOrigin);
    }

    private static Dictionary<string, string> Versions(params string[] ids) =>
        ids.ToDictionary(id => id, _ => "{}", StringComparer.Ordinal);

    private static ProducerRegistryView View(ProbeSource first, ProbeSource? second = null,
        FederationReadBudget? budget = null) =>
        new(first.Source.Model, new("https://view.test/registry"), "view",
            second is null ? [first.Registration()] : [first.Registration(), second.Registration()], budget);

    private static ValueTask<ProducerDocumentOrigin> ResolveOrigin(string xid, FederationViewDocumentSelection selection,
        FederationDocument document, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var version = xid[(xid.LastIndexOf('/') + 1)..];
        return ValueTask.FromResult(new ProducerDocumentOrigin("urn:author:" + selection.Source.Name,
            "/original/o/files/" + selection.Source.Name + "/versions/" + version, document.Base!));
    }

    private static async Task<byte[]> Bytes(FederationDocument document)
    {
        using var stream = document.OpenRead();
        using var result = new MemoryStream();
        await stream.CopyToAsync(result);
        return result.ToArray();
    }

    private sealed class ProbeSource(string name, ProducerModelDataSource source) : IFederationReadSource
    {
        internal ProducerModelDataSource Source => source;
        internal int Closes { get; private set; }
        internal string? ExternalVersion { get; set; }
        internal string? DeniedVersion { get; set; }
        internal bool Changed { get; set; }
        internal bool OmitBase { get; set; }
        internal byte[]? JsonDocumentBytes { get; set; }
        internal JsonElement? CapabilitiesOverride { get; set; }
        public NativeRegistryContext Context => Changed ? new("http", "https://changed.test/registry") : source.Context;
        public RegistryModel Model => source.Model;
        public JsonElement Capabilities => CapabilitiesOverride ?? source.Capabilities;

        internal FederationSourceRegistration Registration() => new(name, FederationRepresentation.ApiView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(this, () =>
            {
                Closes++;
                return ValueTask.CompletedTask;
            })));

        public async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request,
            CancellationToken cancellationToken = default)
        {
            var result = await source.ReadAsync(request, cancellationToken);
            if (request.Operation != FederationOperation.Document) { return result; }
            var version = result.SelectedXid[(result.SelectedXid.LastIndexOf('/') + 1)..];
            if (version == DeniedVersion) { throw new FederationException(FederationErrorCode.PolicyDenied, "Denied."); }
            if (version == ExternalVersion)
            {
                return FederationReadResult.FromExternalDocument(result.SelectedXid, Context,
                    RegistryJson.Parse("""{"kind":"external","uri":"https://external.test/document"}""").RootElement);
            }
            byte[] bytes = JsonDocumentBytes ?? (version == "v1" ? [] : [0, 255, 13, 10]);
            var documentBase = "https://author.test/" + name + "/" + version + "/";
            return FederationReadResult.FromDocument(result.SelectedXid, Context,
                new FederationDocument(bytes, JsonDocumentBytes is null ? "application/octet-stream" : "application/json",
                    OmitBase ? null : documentBase,
                    documentBase + "document"));
        }
    }
}
