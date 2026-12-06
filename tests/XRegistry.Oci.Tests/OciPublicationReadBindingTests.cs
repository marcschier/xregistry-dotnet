// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Client;
using XRegistry.Federation;
using XRegistry.Publication;

namespace XRegistry.Oci.Tests;

public class OciPublicationReadBindingTests
{
    private const string Endpoint = "oci://registry.example.org/team/catalog";
    private const string ManifestEndpoint = "oci://registry.example.org/team/snapshots";
    private const string ContentEndpoint = "oci://registry.example.org/team/content";
    private const string Sample = "/dirs/main/files/sample/versions/v2";

    [Test]
    public async Task PinsTheSelectedRootAndKeepsCallerTransportAndDocumentStream()
    {
        using var handler = new DistributionHandler(MemoryLayout.Load()) { MoveTagAfterRead = true };
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse(Endpoint);
        using var transport = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        var parameters = new Dictionary<string, string> { ["reference"] = "release" };
        var access = new PublicationRegistryAccess("oci", Endpoint, parameters);
        var budget = new FederationReadBudget();
        var binding = await OciPublicationReadBinding.OpenAsync(access, transport, budget);
        parameters["reference"] = "changed";

        await Assert.That(binding.RootDigest).IsEqualTo(OciBootstrapTests.Offline);
        await Assert.That(binding.Access.Parameters["reference"]).IsEqualTo("release");
        await using var stream = await binding.OpenVersionDocumentAsync(Sample);
        await binding.DisposeAsync();
        await binding.DisposeAsync();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        await Assert.That(Encoding.UTF8.GetString(bytes.ToArray())).IsEqualTo("{\"type\":\"number\"}\n");
        await Assert.That(handler.Requests.Count(path => path.EndsWith("/release", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(budget.Requests).IsGreaterThan(1);
        await using var response = await transport.OpenManifestAsync(OciBootstrapTests.Offline);
        await Assert.That(response).IsNotNull();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await binding.OpenVersionDocumentAsync(Sample));
    }

    [Test]
    public async Task OpenRecordReplaysDigestPinnedArtifactsAfterChannelTagMoves()
    {
        var fixture = await CreateChannelFixture();
        var layout = await AddPackagesToLayout(fixture);
        using var handler = new DistributionHandler(layout)
        {
            TagDigest = fixture.Channel.RootDigest,
            MoveTagAfterRead = true,
            MovedTagDigest = fixture.Content.RootDigest,
        };
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse(Endpoint);
        using var transport = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        var manifestRepository = OciRepository.Parse(ManifestEndpoint);
        using var manifestTransport = new OciDistributionClient(manifestRepository, http,
            new RegistryHttpConnectionPolicy(manifestRepository.Origin));
        var contentRepository = OciRepository.Parse(ContentEndpoint);
        using var contentTransport = new OciDistributionClient(contentRepository, http,
            new RegistryHttpConnectionPolicy(contentRepository.Origin));
        var transports = new Dictionary<string, OciDistributionClient>(StringComparer.Ordinal)
        {
            [Endpoint] = transport,
            [ManifestEndpoint] = manifestTransport,
            [ContentEndpoint] = contentTransport,
        };
        var client = new PublicationReadClient(async (access, cancellationToken) =>
            await OciPublicationReadBinding.OpenAsync(access, transports[access.Endpoint], cancellationToken: cancellationToken));

        var opened = await client.OpenChannelAsync(Access("release"), OciPublicationFixture.ChannelResource);
        var savedRecord = PublicationOpenRecord.Parse(opened.OpenRecord.GetExactBytes());
        var reopened = await client.OpenRecordAsync(savedRecord);

        await Assert.That(savedRecord.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(17));
        await Assert.That(savedRecord.Channel.Registry.Endpoint).IsEqualTo(Endpoint);
        await Assert.That(savedRecord.Snapshot.Reference.Registry.Endpoint).IsEqualTo(ManifestEndpoint);
        await Assert.That(savedRecord.Registry.Reference.Registry.Endpoint).IsEqualTo(ContentEndpoint);
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(reopened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That((await reopened.ReadDocumentAsync(OciPublicationFixture.ViewVersion))
            .SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(handler.Requests.Count(path => path.EndsWith("/release", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(handler.Requests.Any(path => path.StartsWith("GET /v2/team/snapshots/", StringComparison.Ordinal))).IsTrue();
        await Assert.That(handler.Requests.Any(path => path.StartsWith("GET /v2/team/content/", StringComparison.Ordinal))).IsTrue();
        await Check.Error(() => client.OpenChannelAsync(Access("release"), OciPublicationFixture.ChannelResource).AsTask(),
            FederationErrorCode.NotFound);
    }

    [Test]
    public async Task ChannelHeadRepositoryRequiresIndependentAuthorization()
    {
        var fixture = await CreateChannelFixture();
        var layout = await AddPackagesToLayout(fixture);
        using var handler = new DistributionHandler(layout) { TagDigest = fixture.Channel.RootDigest };
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse(Endpoint);
        using var transport = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        var client = new PublicationReadClient(async (access, cancellationToken) =>
        {
            if (access.Endpoint != Endpoint)
            {
                throw new FederationException(FederationErrorCode.PolicyDenied, "The referenced repository was not authorized.");
            }
            return await OciPublicationReadBinding.OpenAsync(access, transport, cancellationToken: cancellationToken);
        });

        await Check.Error(() => client.OpenChannelAsync(Access("release"),
            OciPublicationFixture.ChannelResource).AsTask(), FederationErrorCode.PolicyDenied);
        await Assert.That(handler.Requests.Any(path => path.StartsWith("GET /v2/team/snapshots/", StringComparison.Ordinal))).IsFalse();
        await Assert.That(handler.Requests.Any(path => path.StartsWith("GET /v2/team/content/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task RejectsWrongAccessAndRepositoryBeforeAnyNetworkRequest()
    {
        using var handler = new DistributionHandler(MemoryLayout.Load());
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse(Endpoint);
        using var transport = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        var valid = Access("release");

        await Check.Error(() => OciPublicationReadBinding.OpenAsync(
            valid with { Binding = "http" }, transport).AsTask(), FederationErrorCode.UnsupportedBinding);
        await Check.Error(() => OciPublicationReadBinding.OpenAsync(
            valid with { Endpoint = "oci://registry.example.org/team/other" }, transport).AsTask(),
            FederationErrorCode.InconsistentSnapshot);
        await Check.Error(() => OciPublicationReadBinding.OpenAsync(
            valid with { Parameters = new Dictionary<string, string> { ["reference"] = "release", ["extra"] = "x" } },
            transport).AsTask(), FederationErrorCode.UnsupportedOperation);
        await Check.Error(() => OciPublicationReadBinding.OpenAsync(
            valid with { Parameters = new Dictionary<string, string>() }, transport).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Check.Error(() => OciPublicationReadBinding.OpenAsync(
            Access("../invalid"), transport).AsTask(), FederationErrorCode.InvalidPackage);
        await Check.Error(() => OciPublicationReadBinding.OpenAsync(
            valid with { Endpoint = "oci://@registry.example.org/team/catalog" }, transport).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Assert.That(handler.Requests.Count).IsZero();
    }

    [Test]
    public async Task RejectsExternalDocumentsAndAliasesSelectingDifferentVersions()
    {
        using var handler = new DistributionHandler(MemoryLayout.Load()) { TagDigest = OciBootstrapTests.Linked };
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse(Endpoint);
        using var transport = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        await using var binding = await OciPublicationReadBinding.OpenAsync(Access("release"), transport);

        await Check.Error(() => binding.OpenVersionDocumentAsync(
            "/imports/shared/files/alias/versions/v2").AsTask(), FederationErrorCode.InconsistentSnapshot);
        await Check.Error(() => binding.OpenVersionDocumentAsync(Sample).AsTask(), FederationErrorCode.UnsupportedOperation);
        await Check.Error(() => binding.ReadChannelMetadataAsync("/dirs/main/files/sample").AsTask(),
            FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task HonorsCancellationAndCumulativeSourceBudget()
    {
        using var handler = new DistributionHandler(MemoryLayout.Load());
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse(Endpoint);
        using var transport = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await OciPublicationReadBinding.OpenAsync(Access("release"), transport, cancellationToken: cancellation.Token));
        await Assert.That(handler.Requests.Count).IsZero();

        var budget = new FederationReadBudget(new FederationReadLimits(maxSources: 1));
        await using var binding = await OciPublicationReadBinding.OpenAsync(Access("release"), transport, budget);
        var previous = handler.Requests.Count;
        await Check.Error(() => OciPublicationReadBinding.OpenAsync(Access("release"), transport, budget).AsTask(),
            FederationErrorCode.LimitExceeded);
        await Assert.That(handler.Requests.Count).IsEqualTo(previous);
    }

    private static PublicationRegistryAccess Access(string reference) =>
        Access(Endpoint, reference);

    private static PublicationRegistryAccess Access(string endpoint, string reference) =>
        new("oci", endpoint, new Dictionary<string, string> { ["reference"] = reference });

    private static Task<OciPublicationFixture> CreateChannelFixture() =>
        OciPublicationFixture.CreateAsync((source, reference) =>
            Access(source == OciPublicationFixtureSource.Content ? ContentEndpoint : ManifestEndpoint, reference));

    private static async Task<MemoryLayout> AddPackagesToLayout(OciPublicationFixture fixture)
    {
        var layout = MemoryLayout.Load();
        foreach (var package in new[] { fixture.Channel, fixture.Manifest, fixture.Content })
        {
            foreach (var item in package.Objects)
            {
                await using var stream = item.OpenRead();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                layout.Files["blobs/sha256/" + item.Digest[7..]] = buffer.ToArray();
            }
        }
        return layout;
    }
}
