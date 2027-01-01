// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.File;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;
using XRegistry.Federation.Tests;
using XRegistry.Oci.Tests;
using XRegistry.Publication;

namespace XRegistry.File.Tests;

public class FilePublicationReadBindingTests
{
    private const string Channel = MappingPublicationFixture.Channel;
    private const string Document = MappingPublicationFixture.DocumentVersion;
    private const string ViewVersion = MappingPublicationFixture.ViewVersion;

    private static void MapAlternateOwners(WebApplication app)
    {
        app.MapGet("/alternate/documents/main/objects/capture/meta", () =>
            Results.Text("""{"xid":"/documents/main/objects/capture/meta","defaultversionid":"content"}""", "application/json"));
        app.MapGet("/alternate/documents/main/assets/item/meta", () =>
            Results.Text("""{"xid":"/documents/main/assets/item/meta","defaultversionid":"v1"}""", "application/json"));
    }

    [Test]
    public async Task ReadsChannelMetadataAndExactBytesFromOneSelectedFileTree()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var access = Access(root, "document-tree");
            var parameters = (Dictionary<string, string>)access.Parameters;
            var fixture = WriteChannelFixture(root, access);
            var budget = new FederationReadBudget();
            var binding = await FilePublicationReadBinding.OpenAsync(access,
                FileIntegrationFixture.Uri(root.FullName), budget);
            parameters["layout"] = "changed";

            var meta = await binding.ReadChannelMetadataAsync(Channel);
            await Assert.That(meta.Scope).IsEqualTo("urn:example:scope");
            await Assert.That(meta.Epoch).IsEqualTo(new BigInteger(17));
            await Assert.That(meta.Head.Reference.Version).IsEqualTo(fixture.SnapshotVersion);
            await Assert.That(meta.Head.Size).IsEqualTo(fixture.Manifest.Length);
            await Assert.That(binding.Access.Parameters["layout"]).IsEqualTo("document-tree");
            await Assert.That(binding.Access.Endpoint).IsEqualTo(access.Endpoint);
            await Assert.That(budget.Requests).IsGreaterThan(0);

            await using var stream = await binding.OpenVersionDocumentAsync(Document);
            await binding.DisposeAsync();
            await binding.DisposeAsync();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            await Assert.That(buffer.ToArray().SequenceEqual(fixture.Document)).IsTrue();
            await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await binding.ReadChannelMetadataAsync(Channel));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task OpenRecordReplaysExactFileVersionsAfterChannelMetaDisappears()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var access = Access(root, "document-tree");
            var fixture = WriteChannelFixture(root, access);
            var boundary = FileIntegrationFixture.Uri(root.FullName);
            var budget = new FederationReadBudget();
            var client = new PublicationReadClient(async (selected, cancellationToken) =>
                await FilePublicationReadBinding.OpenAsync(selected, boundary, budget, cancellationToken));

            var opened = await client.OpenChannelAsync(access, Channel);
            var record = PublicationOpenRecord.Parse(opened.OpenRecord.GetExactBytes());
            System.IO.File.Delete(Path.Combine(root.FullName, "records", "channel-meta.json"));
            var reopened = await client.OpenRecordAsync(record);

            await Assert.That(record.Channel!.Epoch).IsEqualTo(new BigInteger(17));
            await Assert.That(record.Channel.Resource).IsEqualTo(Channel);
            await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
            await Assert.That(reopened.GetExactRegistryBytes().SequenceEqual(fixture.Registry)).IsTrue();
            await Assert.That((await reopened.ReadDocumentAsync(ViewVersion)).SequenceEqual(fixture.Document)).IsTrue();
            await FileIntegrationFixture.Error(() => client.OpenChannelAsync(access, Channel).AsTask(),
                FederationErrorCode.InvalidPackage);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task VerifiedHttpMappingReplaysAFilePublicationWithoutChangingManifestReferences()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            const string model = """
                {"groups":{"documents":{"singular":"document","resources":{
                  "objects":{"singular":"object"},"assets":{"singular":"asset"}}}}}
                """;
            var fileAccess = Access(root, "document-tree");
            var fixture = WriteChannelFixture(root, fileAccess);
            var effectiveModel = RegistryModel.Compile(RegistryJson.Parse(model)).EffectiveModel.RootElement.GetRawText();
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var app = builder.Build();
            app.MapGet("/alternate/", () => Results.Text(
                """{"registryid":"mirror","specversion":"1.0-rc4","xid":"/","epoch":1}""", "application/json"));
            app.MapGet("/alternate/model", () => Results.Text(effectiveModel, "application/json"));
            app.MapGet("/alternate/modelsource", () => Results.Text(model, "application/json"));
            app.MapGet("/alternate/capabilities", () => Results.Text(
                """{"available":{"entities":{},"model":{},"modelsource":{}},"flags":["doc"],"pagination":false}""",
                "application/json"));
            MapAlternateOwners(app);
            app.MapGet("/alternate" + MappingPublicationFixture.RegistryVersion, () => Results.Bytes(fixture.Registry, "application/json"));
            app.MapGet("/alternate" + Document, () => Results.Bytes(fixture.Document, "application/octet-stream"));
            await app.StartAsync();
            var httpAccess = new PublicationRegistryAccess("http", app.Urls.Single().TrimEnd('/') + "/alternate",
                new Dictionary<string, string>(StringComparer.Ordinal));
            var boundary = FileIntegrationFixture.Uri(root.FullName);
            var client = new PublicationReadClient(async (access, cancellationToken) => access.Binding == "file"
                ? await FilePublicationReadBinding.OpenAsync(access, boundary, cancellationToken: cancellationToken)
                : await HttpPublicationReadBinding.OpenAsync(access, new() { AllowLoopbackHttp = true },
                    cancellationToken: cancellationToken));

            var original = await client.OpenChannelAsync(fileAccess, Channel);
            System.IO.File.Delete(Path.Combine(root.FullName, "records", "channel-meta.json"));
            System.IO.File.Delete(Path.Combine(root.FullName, "documents", "n1.bin"));
            var mapped = await original.OpenAlternateBindingAsync(httpAccess, MappingPublicationFixture.RegistryVersion,
                new Dictionary<string, string>(StringComparer.Ordinal) { [ViewVersion] = Document });
            await Assert.That(mapped.Manifest.Documents.Single().Content.Reference.Registry.Binding).IsEqualTo("file");
            await Assert.That(mapped.Manifest.SnapshotId).IsEqualTo(original.Manifest.SnapshotId);
            await Assert.That(mapped.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
            await Assert.That((await mapped.ReadDocumentAsync(ViewVersion)).SequenceEqual(fixture.Document)).IsTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task VerifiedAlternateFileTreeReplaysTheOriginalSnapshotWithoutAChannel()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var origin = root.CreateSubdirectory("origin");
            var alternate = root.CreateSubdirectory("alternate");
            var originAccess = Access(origin, "document-tree");
            var alternateAccess = Access(alternate, "document-tree");
            var fixture = WriteChannelFixture(origin, originAccess);
            var alternateFixture = WriteChannelFixture(alternate, alternateAccess);
            var boundary = FileIntegrationFixture.Uri(root.FullName);
            var bindingEndpoints = new List<string>();
            var client = new PublicationReadClient(async (access, cancellationToken) =>
            {
                bindingEndpoints.Add(access.Endpoint);
                return await FilePublicationReadBinding.OpenAsync(access, boundary, cancellationToken: cancellationToken);
            });

            var original = await client.OpenChannelAsync(originAccess, Channel);
            System.IO.File.Delete(Path.Combine(origin.FullName, "records", "channel-meta.json"));
            System.IO.File.Delete(Path.Combine(alternate.FullName, "records", "channel-meta.json"));
            var mapped = await original.OpenAlternateBindingAsync(alternateAccess, MappingPublicationFixture.RegistryVersion,
                new Dictionary<string, string>(StringComparer.Ordinal) { [ViewVersion] = Document });
            await Assert.That(mapped.Manifest.SnapshotId).IsEqualTo(original.Manifest.SnapshotId);
            await Assert.That(mapped.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
            await Assert.That(mapped.GetExactManifestBytes().SequenceEqual(alternateFixture.Manifest)).IsFalse();
            await Assert.That((await mapped.ReadDocumentAsync(ViewVersion)).SequenceEqual(fixture.Document)).IsTrue();
            await Assert.That(bindingEndpoints[^1]).IsEqualTo(alternateAccess.Endpoint);

            System.IO.File.Delete(Path.Combine(alternate.FullName, "documents", "n1.bin"));
            await FileIntegrationFixture.Error(() => mapped.ReadDocumentAsync(ViewVersion).AsTask(), FederationErrorCode.InvalidPackage);
            await Assert.That(bindingEndpoints[^1]).IsEqualTo(alternateAccess.Endpoint);
            await Assert.That((await original.ReadDocumentAsync(ViewVersion)).SequenceEqual(fixture.Document)).IsTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task OciLayoutUsesTheExplicitReferenceAndRejectsAliasSubstitution()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, FileRegistryLayout.OciLayout);
            var boundary = FileIntegrationFixture.Uri(root.FullName);
            await using (var offline = await FilePublicationReadBinding.OpenAsync(Access(root, "oci-layout", "offline"), boundary))
            {
                await using var stream = await offline.OpenVersionDocumentAsync("/dirs/main/files/sample/versions/v1");
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                await Assert.That(buffer.Length).IsGreaterThan(0L);
            }
            await using var linked = await FilePublicationReadBinding.OpenAsync(Access(root, "oci-layout", "linked"), boundary);
            await FileIntegrationFixture.Error(() => linked.OpenVersionDocumentAsync(
                "/imports/shared/files/alias/versions/v2").AsTask(), FederationErrorCode.InconsistentSnapshot);
            await FileIntegrationFixture.Error(() => linked.OpenVersionDocumentAsync(
                "/dirs/main/files/sample/versions/v2").AsTask(), FederationErrorCode.UnsupportedOperation);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task OciLayoutOpenRecordReplaysDigestPinnedArtifactsAfterChannelTagMoves()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var fixture = await OciPublicationFixture.CreateAsync((_, reference) => Access(root, "oci-layout", reference));
            await StoreOciPublicationLayout(root, fixture);
            var boundary = FileIntegrationFixture.Uri(root.FullName);
            var client = new PublicationReadClient(async (access, cancellationToken) =>
                await FilePublicationReadBinding.OpenAsync(access, boundary, cancellationToken: cancellationToken));
            var selected = Access(root, "oci-layout", "release");

            var opened = await client.OpenChannelAsync(selected, OciPublicationFixture.ChannelResource);
            await StoreOciIndex(root, fixture.Content);
            var reopened = await client.OpenRecordAsync(opened.OpenRecord);

            await Assert.That(opened.OpenRecord.Channel!.Epoch).IsEqualTo(new BigInteger(17));
            await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
            await Assert.That(reopened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            await Assert.That((await reopened.ReadDocumentAsync(OciPublicationFixture.ViewVersion))
                .SequenceEqual(fixture.DocumentBytes)).IsTrue();
            await FileIntegrationFixture.Error(() => client.OpenChannelAsync(selected,
                OciPublicationFixture.ChannelResource).AsTask(), FederationErrorCode.NotFound);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments("none", null)]
    [Arguments("description", "registry_mapping_mismatch")]
    [Arguments("model", "registry_mapping_mismatch")]
    [Arguments("document", "digest_mismatch")]
    public async Task OciLayoutPublicationChecksIndependentlyPinnedHttpRegistryAndExactDocuments(
        string drift, string? expectedError)
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            const string model = """{"groups":{"sets":{"singular":"set","resources":{"documents":{"singular":"artifact"}}}}}""";
            const string captured = $$"""{"registryid":"captured","model":{{model}},"description":"retained"}""";
            var fixture = await OciPublicationFixture.CreateAsync((_, reference) => Access(root, "oci-layout", reference), captured);
            await StoreOciPublicationLayout(root, fixture);
            var description = drift == "description" ? "changed!" : "retained";
            var alternateModel = drift == "model" ? model.Replace("\"set\"", "\"changed\"", StringComparison.Ordinal) : model;
            var alternateRegistry = Encoding.UTF8.GetBytes(
                $$"""{ "description":"{{description}}", "model":{{alternateModel}}, "registryid":"captured" }""");
            var alternateDocument = (byte[])fixture.DocumentBytes.Clone();
            if (drift == "document") { alternateDocument[^1] ^= 1; }
            const string carrierModel = """
                {"groups":{"documents":{"singular":"document","resources":{
                  "objects":{"singular":"object"},"assets":{"singular":"asset"}}}}}
                """;
            var effectiveModel = RegistryModel.Compile(RegistryJson.Parse(carrierModel)).EffectiveModel.RootElement.GetRawText();
            var documentReads = 0;
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var app = builder.Build();
            app.MapGet("/alternate/", () => Results.Text(
                """{"registryid":"captured","specversion":"1.0-rc4","xid":"/","epoch":1}""", "application/json"));
            app.MapGet("/alternate/model", () => Results.Text(effectiveModel, "application/json"));
            app.MapGet("/alternate/modelsource", () => Results.Text(carrierModel, "application/json"));
            app.MapGet("/alternate/capabilities", () => Results.Text(
                """{"available":{"entities":{},"model":{},"modelsource":{}},"flags":["doc"],"pagination":false}""",
                "application/json"));
            MapAlternateOwners(app);
            app.MapGet("/alternate" + MappingPublicationFixture.RegistryVersion, () => Results.Bytes(alternateRegistry, "application/json"));
            app.MapGet("/alternate" + Document, () =>
            {
                Interlocked.Increment(ref documentReads);
                return Results.Bytes(alternateDocument, "application/octet-stream");
            });
            await app.StartAsync();
            var httpAccess = new PublicationRegistryAccess("http", app.Urls.Single().TrimEnd('/') + "/alternate",
                new Dictionary<string, string>(StringComparer.Ordinal));
            var boundary = FileIntegrationFixture.Uri(root.FullName);
            var client = new PublicationReadClient(async (access, token) => access.Binding == "file"
                ? await FilePublicationReadBinding.OpenAsync(access, boundary, cancellationToken: token)
                : await HttpPublicationReadBinding.OpenAsync(access, new() { AllowLoopbackHttp = true }, cancellationToken: token));
            var original = await client.OpenChannelAsync(Access(root, "oci-layout", "release"),
                OciPublicationFixture.ChannelResource);
            await Assert.That(original.OpenRecord.Snapshot.Reference.Registry.Parameters["reference"])
                .IsEqualTo(fixture.Manifest.RootDigest);
            await Assert.That(original.OpenRecord.Snapshot.Digest).IsNotEqualTo(fixture.Manifest.RootDigest);
            var independentPin = new PublicationByteDescriptor(new(httpAccess, MappingPublicationFixture.RegistryVersion),
                "sha256:" + Convert.ToHexString(SHA256.HashData(alternateRegistry)).ToLowerInvariant(), alternateRegistry.Length);
            await Assert.That(independentPin.Digest).IsNotEqualTo(original.Manifest.Registry.Digest);
            var mapping = new Dictionary<string, string>(StringComparer.Ordinal) { [OciPublicationFixture.ViewVersion] = Document };
            if (expectedError is not null)
            {
                var failure = await Assert.That(async () => await original.OpenAlternateBindingAsync(independentPin, mapping))
                    .Throws<PublicationException>();
                await Assert.That(failure!.Code).IsEqualTo(expectedError);
                await Assert.That(Volatile.Read(ref documentReads)).IsEqualTo(expectedError == "digest_mismatch" ? 1 : 0);
                return;
            }

            var mapped = await original.OpenAlternateBindingAsync(independentPin, mapping);
            await Assert.That(mapped.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
            await Assert.That(mapped.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            await Assert.That(mapped.OpenRecord.GetExactBytes().SequenceEqual(original.OpenRecord.GetExactBytes())).IsTrue();
            await Assert.That(mapped.OpenRecord.Snapshot.Digest).IsEqualTo(original.OpenRecord.Snapshot.Digest);
            await Assert.That(mapped.Manifest.Documents.Single().Content.Reference.Registry.Binding).IsEqualTo("file");
            await Assert.That((await mapped.ReadDocumentAsync(OciPublicationFixture.ViewVersion)).SequenceEqual(fixture.DocumentBytes)).IsTrue();
            await Assert.That(Volatile.Read(ref documentReads)).IsEqualTo(2);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task StoreOciPublicationLayout(DirectoryInfo root, OciPublicationFixture fixture)
    {
        var blobDirectory = Path.Combine(root.FullName, "blobs", "sha256");
        Directory.CreateDirectory(blobDirectory);
        foreach (var package in new[] { fixture.Channel, fixture.Manifest, fixture.Content })
        {
            foreach (var item in package.Objects)
            {
                await using var input = item.OpenRead();
                await using var output = System.IO.File.Create(Path.Combine(blobDirectory, item.Digest[7..]));
                await input.CopyToAsync(output);
            }
        }
        await System.IO.File.WriteAllBytesAsync(Path.Combine(root.FullName, "oci-layout"),
            """{"imageLayoutVersion":"1.0.0"}"""u8.ToArray());
        await StoreOciIndex(root, fixture.Channel);
    }

    private static async Task StoreOciIndex(DirectoryInfo root, OciSnapshotPackage package)
    {
        await using var input = package.CreateLayoutEntryPoint("release").OpenRead();
        await using var output = System.IO.File.Create(Path.Combine(root.FullName, "index.json"));
        await input.CopyToAsync(output);
    }

    [Test]
    public async Task RequiresAnExplicitAuthorizedBoundaryAndSupportedAccess()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        var other = FileIntegrationFixture.CreateDirectory();
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, FileRegistryLayout.DocumentTree);
            var access = Access(root, "document-tree");
            var boundary = FileIntegrationFixture.Uri(root.FullName);
            await FileIntegrationFixture.Error(() => FilePublicationReadBinding.OpenAsync(
                access, FileIntegrationFixture.Uri(other.FullName)).AsTask(), FederationErrorCode.PolicyDenied);
            await FileIntegrationFixture.Error(() => FilePublicationReadBinding.OpenAsync(
                access with { Binding = "http" }, boundary).AsTask(), FederationErrorCode.UnsupportedBinding);
            await FileIntegrationFixture.Error(() => FilePublicationReadBinding.OpenAsync(
                access with { Parameters = new Dictionary<string, string> { ["layout"] = "document-tree", ["other"] = "x" } },
                boundary).AsTask(), FederationErrorCode.UnsupportedOperation);
            await FileIntegrationFixture.Error(() => FilePublicationReadBinding.OpenAsync(
                access with { Parameters = new Dictionary<string, string>() }, boundary).AsTask(),
                FederationErrorCode.InvalidPackage);
            await FileIntegrationFixture.Error(() => FilePublicationReadBinding.OpenAsync(
                access with { Parameters = new Dictionary<string, string> { ["layout"] = "document-tree", ["reference"] = "tag" } },
                boundary).AsTask(), FederationErrorCode.InvalidPackage);

            await using var binding = await FilePublicationReadBinding.OpenAsync(access, boundary);
            await FileIntegrationFixture.Error(() => binding.ReadChannelMetadataAsync("/documents/main/assets/item").AsTask(),
                FederationErrorCode.UnsupportedOperation);
            await FileIntegrationFixture.Error(() => binding.OpenVersionDocumentAsync("/documents/main/assets/item").AsTask(),
                FederationErrorCode.UnsupportedOperation);
        }
        finally
        {
            root.Delete(recursive: true);
            other.Delete(recursive: true);
        }
    }

    [Test]
    public async Task CancellationAndSharedBudgetsApplyBeforeAcquisition()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, FileRegistryLayout.DocumentTree);
            var access = Access(root, "document-tree");
            var boundary = FileIntegrationFixture.Uri(root.FullName);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await FilePublicationReadBinding.OpenAsync(access, boundary, cancellationToken: cancellation.Token));

            var budget = new FederationReadBudget(new FederationReadLimits(maxSources: 1));
            await using var first = await FilePublicationReadBinding.OpenAsync(access, boundary, budget);
            await FileIntegrationFixture.Error(() => FilePublicationReadBinding.OpenAsync(access, boundary, budget).AsTask(),
                FederationErrorCode.LimitExceeded);
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await first.OpenVersionDocumentAsync(Document, cancellation.Token));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task FailedSourceDisposalCanBeRetried()
    {
        var binding = new RetryDisposeBinding();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await binding.DisposeAsync());
        await FileIntegrationFixture.Error(() => binding.OpenVersionDocumentAsync(
            "/documents/main/assets/item").AsTask(), FederationErrorCode.UnsupportedOperation);
        await binding.DisposeAsync();
        await binding.DisposeAsync();
        await Assert.That(binding.DisposalAttempts).IsEqualTo(2);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await binding.OpenVersionDocumentAsync(Document));
    }

    [Test]
    public async Task FederationBindingRejectsDifferentChannelMetaIdentity()
    {
        await using var binding = new MismatchedMetaBinding();
        await FileIntegrationFixture.Error(() => binding.ReadChannelMetadataAsync(Channel).AsTask(),
            FederationErrorCode.InconsistentSnapshot);
    }

    private static PublicationRegistryAccess Access(DirectoryInfo root, string layout, string? reference = null)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["layout"] = layout };
        if (reference is not null) { parameters["reference"] = reference; }
        return new("file", FileIntegrationFixture.Uri(root.FullName).AbsoluteUri, parameters);
    }

    private static MappingPublicationFixture WriteChannelFixture(DirectoryInfo root, PublicationRegistryAccess access)
    {
        var fixture = MappingPublicationFixture.Create(access, access);
        fixture.WriteTo(root);
        return fixture;
    }

    private sealed class RetryDisposeBinding() : FederationPublicationReadBinding(
        new PublicationRegistryAccess("file", "file:///selected", new Dictionary<string, string>()),
        new UnusedSource(), FederationRepresentation.DocumentView)
    {
        public int DisposalAttempts { get; private set; }

        protected override ValueTask DisposeSourceAsync()
        {
            DisposalAttempts++;
            return DisposalAttempts == 1
                ? ValueTask.FromException(new InvalidOperationException("The source is still in use."))
                : ValueTask.CompletedTask;
        }
    }

    private sealed class UnusedSource : IFederationReadSource
    {
        public NativeRegistryContext Context { get; } = new("file", "file:///selected");
        public JsonElement Capabilities => default;
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected source read.");
    }

    private sealed class MismatchedMetaBinding() : FederationPublicationReadBinding(
        new PublicationRegistryAccess("file", "file:///selected", new Dictionary<string, string>()),
        new MismatchedMetaSource(), FederationRepresentation.DocumentView)
    {
        protected override ValueTask DisposeSourceAsync() => ValueTask.CompletedTask;
    }

    private sealed class MismatchedMetaSource : IFederationReadSource
    {
        public NativeRegistryContext Context { get; } = new("file", "file:///selected");
        public JsonElement Capabilities => default;

        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request,
            CancellationToken cancellationToken = default)
        {
            using var metadata = JsonDocument.Parse("{}");
            return ValueTask.FromResult(FederationReadResult.FromMetadata(
                "/documents/Main/channels/stable/meta", Context, metadata.RootElement));
        }
    }

}
