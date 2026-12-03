// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Git;
using XRegistry.Bindings.Git.Objects;
using XRegistry.Federation;
using XRegistry.Federation.Tests;
using XRegistry.Publication;

namespace XRegistry.Git.Tests;

public class GitPublicationReadBindingTests
{
    private const string Endpoint = "https://git.example.test/catalog.git";
    private const string Version = "/documents/main/assets/item/versions/v2";

    [Test]
    public async Task CallerAcquiredCommitReadsExactVersionAndRetainsAccessAndStream()
    {
        var files = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files);
        var parameters = new Dictionary<string, string> { ["revision"] = snapshot.CommitId.ToString() };
        var access = new PublicationRegistryAccess("git", Endpoint, parameters);
        var budget = new FederationReadBudget();
        var binding = await GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot, budget: budget);
        parameters["revision"] = "refs/heads/changed";

        await Assert.That(binding.CommitId).IsEqualTo(snapshot.CommitId.ToString());
        await Assert.That(binding.Access.Parameters["revision"]).IsEqualTo(snapshot.CommitId.ToString());
        await using var stream = await binding.OpenVersionDocumentAsync(MappingPublicationFixture.DocumentVersion);
        await binding.DisposeAsync();
        await binding.DisposeAsync();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        await Assert.That(buffer.ToArray().SequenceEqual(files["documents/n1.bin"])).IsTrue();
        await Assert.That(budget.Requests).IsGreaterThan(0);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await binding.OpenVersionDocumentAsync(Version));
    }

    [Test]
    public async Task OpenRecordReplaysCommitPinnedArtifactsAfterChannelRefMoves()
    {
        var placeholder = Access(new string('0', 64));
        var contentFixture = MappingPublicationFixture.Create(placeholder, placeholder);
        var content = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, contentFixture.Files);
        var contentAccess = Access(content.CommitId.ToString());
        var manifestFixture = MappingPublicationFixture.Create(placeholder, contentAccess);
        var manifest = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, manifestFixture.Files);
        var manifestAccess = Access(manifest.CommitId.ToString());
        var channelFixture = MappingPublicationFixture.Create(manifestAccess, contentAccess);
        var channel = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, channelFixture.Files);
        var moved = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256,
            MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping")));
        var current = channel;
        var channelSelections = 0;
        var selectedRevisions = new List<string>();
        var commits = new Dictionary<string, GitSnapshot>(StringComparer.Ordinal)
        {
            [content.CommitId.ToString()] = content,
            [manifest.CommitId.ToString()] = manifest
        };
        var client = new PublicationReadClient(async (access, cancellationToken) =>
        {
            if (!string.Equals(access.Endpoint, Endpoint, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.PolicyDenied, "The repository is not authorized.");
            }
            var revision = access.Parameters["revision"];
            selectedRevisions.Add(revision);
            GitSnapshot snapshot;
            if (revision == "refs/heads/stable")
            {
                channelSelections++;
                snapshot = current;
            }
            else if (commits.TryGetValue(revision, out var selectedSnapshot))
            {
                snapshot = selectedSnapshot;
            }
            else
            {
                throw new FederationException(FederationErrorCode.PolicyDenied, "The commit is not authorized.");
            }
            return await GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot,
                cancellationToken: cancellationToken);
        });

        var opened = await client.OpenChannelAsync(Access("refs/heads/stable"), MappingPublicationFixture.Channel);
        var openRecord = PublicationOpenRecord.Parse(opened.OpenRecord.GetExactBytes());
        current = moved;
        var reopened = await client.OpenRecordAsync(openRecord);

        await Assert.That(openRecord.Channel!.Epoch).IsEqualTo(new BigInteger(17));
        await Assert.That(openRecord.Channel.Registry.Parameters["revision"]).IsEqualTo("refs/heads/stable");
        await Assert.That(openRecord.Snapshot.Reference.Registry.Parameters["revision"])
            .IsEqualTo(manifest.CommitId.ToString());
        await Assert.That(openRecord.Registry.Reference.Registry.Parameters["revision"])
            .IsEqualTo(content.CommitId.ToString());
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(channelFixture.Manifest)).IsTrue();
        await Assert.That(reopened.GetExactManifestBytes().SequenceEqual(channelFixture.Manifest)).IsTrue();
        await Assert.That(reopened.GetExactRegistryBytes().SequenceEqual(channelFixture.Registry)).IsTrue();
        await Assert.That((await reopened.ReadDocumentAsync(MappingPublicationFixture.ViewVersion))
            .SequenceEqual(channelFixture.Document)).IsTrue();
        await Assert.That(channelSelections).IsEqualTo(1);
        await Assert.That(selectedRevisions.Count(revision => revision == manifest.CommitId.ToString())).IsEqualTo(2);
        await Assert.That(selectedRevisions.Count(revision => revision == content.CommitId.ToString())).IsEqualTo(3);

        await Error(() => client.OpenChannelAsync(Access("refs/heads/stable"), MappingPublicationFixture.Channel).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Assert.That(channelSelections).IsEqualTo(2);
    }

    [Test]
    public async Task GitChannelHeadRepositoryRequiresIndependentAuthorization()
    {
        var placeholder = Access(new string('0', 64));
        var forbidden = placeholder with { Endpoint = "https://other.example.test/catalog.git" };
        var fixture = MappingPublicationFixture.Create(forbidden, placeholder);
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, fixture.Files);
        var requested = new List<string>();
        var client = new PublicationReadClient(async (access, cancellationToken) =>
        {
            requested.Add(access.Endpoint);
            if (!string.Equals(access.Endpoint, Endpoint, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.PolicyDenied, "The repository is not authorized.");
            }
            return await GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot,
                cancellationToken: cancellationToken);
        });

        await Error(() => client.OpenChannelAsync(
            Access("refs/heads/stable"), MappingPublicationFixture.Channel).AsTask(), FederationErrorCode.PolicyDenied);
        await Assert.That(requested.Count).IsEqualTo(2);
        await Assert.That(requested[0]).IsEqualTo(Endpoint);
        await Assert.That(requested[1]).IsEqualTo(forbidden.Endpoint);
    }

    [Test]
    public async Task RejectsWrongSelectionBeforeReadingTheSnapshot()
    {
        var files = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files);
        var access = Access(snapshot.CommitId.ToString());
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(
            access with { Binding = "http" }, snapshot).AsTask(), FederationErrorCode.UnsupportedBinding);
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(
            access with { Parameters = new Dictionary<string, string> { ["revision"] = "refs/heads/main", ["other"] = "x" } },
            snapshot).AsTask(), FederationErrorCode.UnsupportedOperation);
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(
            access with { Parameters = new Dictionary<string, string>() }, snapshot).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(
            access with { Endpoint = "https://@git.example.test/catalog.git" }, snapshot).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(
            Access(new string('f', 64)), snapshot).AsTask(), FederationErrorCode.InconsistentSnapshot);
        await Error(() => GitPublicationReadBinding.OpenAsync(access,
            new GitFetchOptions { RootPath = "different" }).AsTask(), FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task AnnotatedTagObjectCannotStandInForACommitPin()
    {
        var files = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files, annotatedTag: true);
        await Assert.That(snapshot.SelectedId.ToString()).IsNotEqualTo(snapshot.CommitId.ToString());
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(
            Access(snapshot.SelectedId.ToString()), snapshot).AsTask(), FederationErrorCode.InconsistentSnapshot);

        await using var binding = await GitPublicationReadBinding.OpenSnapshotAsync(
            Access("refs/tags/fixture"), snapshot);
        await using var document = await binding.OpenVersionDocumentAsync(MappingPublicationFixture.DocumentVersion);
        using var buffer = new MemoryStream();
        await document.CopyToAsync(buffer);
        await Assert.That(buffer.ToArray().SequenceEqual(files["documents/n1.bin"])).IsTrue();
    }

    [Test]
    public async Task SelectedRootPathMustIdentifyTheRegistryInTheCommit()
    {
        var files = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files, root: "nested/registry");
        var access = Access(snapshot.CommitId.ToString()) with
        {
            Parameters = new Dictionary<string, string>
            {
                ["revision"] = snapshot.CommitId.ToString(),
                ["path"] = "nested/registry"
            }
        };
        await using var binding = await GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot);
        await using var document = await binding.OpenVersionDocumentAsync(MappingPublicationFixture.DocumentVersion);
        using var buffer = new MemoryStream();
        await document.CopyToAsync(buffer);
        await Assert.That(buffer.ToArray().SequenceEqual(files["documents/n1.bin"])).IsTrue();
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(
            Access(snapshot.CommitId.ToString()), snapshot).AsTask(), FederationErrorCode.NotFound);
    }

    [Test]
    public async Task Sha1SnapshotsRequireAndVerifyAnIndependentRootCommitment()
    {
        var files = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha1, files);
        var access = Access(snapshot.CommitId.ToString());
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot).AsTask(),
            FederationErrorCode.PolicyDenied);
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot, new string('0', 64)).AsTask(),
            FederationErrorCode.IntegrityError);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot, new string('A', 64)));
        var trustedRoot = Convert.ToHexString(SHA256.HashData(files["registry.json"])).ToLowerInvariant();
        await using var binding = await GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot, trustedRoot);
        await using var document = await binding.OpenVersionDocumentAsync(MappingPublicationFixture.DocumentVersion);
        using var buffer = new MemoryStream();
        await document.CopyToAsync(buffer);
        await Assert.That(buffer.ToArray().SequenceEqual(files["documents/n1.bin"])).IsTrue();
    }

    [Test]
    public async Task RejectsExternalDocumentsAndAliasSubstitution()
    {
        var files = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        files = MappingUriFixture.Rewrite(files, record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                record["snapshot"]!["completeness"] = "linked";
            }
            if (record["entity"]?["xid"]?.GetValue<string>() != Version) { return; }
            record["entity"]!["asseturl"] = "../external.json";
            record["document"] = new JsonObject
            {
                ["kind"] = "external",
                ["uri"] = "../external.json",
                ["base"] = "https://must-not-fetch.invalid/",
            };
        });
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files);
        await using var binding = await GitPublicationReadBinding.OpenSnapshotAsync(
            Access(snapshot.CommitId.ToString()), snapshot);
        await Error(() => binding.OpenVersionDocumentAsync(
            "/mirrors/local/assets/copy/versions/v2").AsTask(), FederationErrorCode.InconsistentSnapshot);
        await Error(() => binding.OpenVersionDocumentAsync(Version).AsTask(), FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task CancellationAndSharedBudgetsApplyBeforeAcquisition()
    {
        var files = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files);
        var access = Access(snapshot.CommitId.ToString());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot, cancellationToken: cancellation.Token));
        var budget = new FederationReadBudget(new FederationReadLimits(maxSources: 1));
        await using var first = await GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot, budget: budget);
        await Error(() => GitPublicationReadBinding.OpenSnapshotAsync(access, snapshot, budget: budget).AsTask(),
            FederationErrorCode.LimitExceeded);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await first.OpenVersionDocumentAsync(Version, cancellation.Token));
    }

    private static PublicationRegistryAccess Access(string revision) =>
        new("git", Endpoint, new Dictionary<string, string> { ["revision"] = revision });

    private static async Task Error(Func<Task> action, FederationErrorCode expected)
    {
        var error = await Assert.That(action).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected an explicit Git Publication failure.");
        await Assert.That(error.Code).IsEqualTo(expected);
    }
}
