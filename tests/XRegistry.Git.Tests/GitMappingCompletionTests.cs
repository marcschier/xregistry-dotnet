// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Git;
using XRegistry.Bindings.Git.Objects;
using XRegistry.Federation;
using XRegistry.Federation.Tests;

namespace XRegistry.Git.Tests;

public class GitMappingCompletionTests
{
    private const string Item = "/documents/main/assets/item";
    private static readonly Uri Repository = new("https://git.example/completion.git");

    private sealed class Destination : IGitMappingDestination
    {
        public Uri Repository => GitMappingCompletionTests.Repository;
        public GitObjectSet? Objects { get; private set; }
        public int Calls { get; private set; }
        public bool WrongCommit { get; init; }

        public ValueTask<GitObjectId> PublishAsync(GitObjectSet objects, GitObjectId commit,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Objects = objects;
            return ValueTask.FromResult(WrongCommit
                ? GitSnapshot.Open(objects, commit, cancellationToken: cancellationToken).RootTreeId : commit);
        }
    }

    [Test]
    [Arguments(GitHashAlgorithm.Sha1, "", false)]
    [Arguments(GitHashAlgorithm.Sha256, "export/registry", false)]
    [Arguments(GitHashAlgorithm.Sha1, "export/registry", true)]
    [Arguments(GitHashAlgorithm.Sha256, "", true)]
    public async Task PublicationReopensOneCompleteCommitAtTheAdvertisedPath(
        GitHashAlgorithm algorithm, string root, bool linked)
    {
        var files = linked ? ExternalMapping(false) : Original();
        files["unrelated.bin"] = [42];
        var source = new GitDocumentTreeReader(BinaryTestData.Snapshot(algorithm, files), Repository);
        var destination = new Destination();
        var commit = await GitMappingPublisher.PublishAsync(source, destination, root, algorithm,
            "Publisher", "publisher@example.invalid", DateTimeOffset.UnixEpoch);
        await Assert.That(destination.Calls).IsEqualTo(1);
        var set = destination.Objects!;
        await Assert.That(set.Objects.Single(o => o.Type == GitObjectType.Commit).Id).IsEqualTo(commit);
        var snapshot = GitSnapshot.Open(set, commit);
        var reader = new GitDocumentTreeReader(snapshot, Repository, root);
        await Assert.That(await reader.OpenReadAsync("unrelated.bin")).IsNull();
        var prepared = await DirectoryMapping.PreparePublicationAsync(source);
        var selected = prepared.Paths.ToDictionary(path => path, path => files[path], StringComparer.Ordinal);
        await Assert.That(snapshot.RootTreeId).IsEqualTo(BinaryTestData.Snapshot(algorithm, selected, root).RootTreeId);
        await using var mapping = await DirectoryMapping.OpenAsync(reader);
        await Assert.That(await mapping.ValidateAsync()).IsEqualTo(prepared.Validation);
        var alias = await mapping.ReadAsync(new(FederationOperation.Document, "/mirrors/local/assets/copy/versions/v2"));
        await Assert.That(alias.Context.Revision).IsEqualTo(commit.ToString());
        if (linked)
        {
            await Assert.That(alias.ExternalDocument.GetProperty("base").GetString())
                .IsEqualTo("https://must-not-fetch.invalid/original/");
            await Assert.That(alias.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo("../uncaptured.json");
        }
        else { await Assert.That(alias.Document!.Length).IsZero(); }
    }

    [Test]
    [Arguments("absent")]
    [Arguments("offline-external")]
    [Arguments("limit")]
    [Arguments("receipt")]
    public async Task GitPublicationRejectsIncompleteClosureAndNeverRetriesAnUnexpectedReceipt(string failure)
    {
        var files = failure == "offline-external" ? ExternalMapping(true) : Original();
        if (failure == "absent") { files.Remove("documents/n0.bin"); }
        var algorithm = GitHashAlgorithm.Sha256;
        var source = new GitDocumentTreeReader(BinaryTestData.Snapshot(algorithm, files), Repository);
        var destination = new Destination { WrongCommit = failure == "receipt" };
        Task Publish() => GitMappingPublisher.PublishAsync(source, destination, "xregistry", algorithm,
            "Publisher", "publisher@example.invalid", DateTimeOffset.UnixEpoch,
            failure == "limit" ? new GitReadLimits { MaxObjects = 1 } : null).AsTask();
        if (failure == "limit")
        {
            var error = await Assert.That(Publish).Throws<GitDataException>();
            await Assert.That(error!.Failure).IsEqualTo(GitFailure.LimitExceeded);
        }
        else
        {
            await Failure(Publish, failure == "receipt"
                ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.InvalidPackage);
        }
        await Assert.That(destination.Calls).IsEqualTo(failure == "receipt" ? 1 : 0);
    }

    [Test]
    [Arguments("absent", FederationErrorCode.NotFound)]
    [Arguments("unknown-type", FederationErrorCode.InvalidPackage)]
    [Arguments("missing", FederationErrorCode.InvalidPackage)]
    [Arguments("kind", FederationErrorCode.InvalidPackage)]
    [Arguments("default", FederationErrorCode.InvalidPackage)]
    [Arguments("digest", FederationErrorCode.IntegrityError)]
    [Arguments("length", FederationErrorCode.IntegrityError)]
    public async Task DocumentTreeReadPreservesTheSpecificGitFailure(string scenario, FederationErrorCode code)
    {
        var files = MappingUriFixture.ReadFailure(scenario);
        foreach (var algorithm in new[] { GitHashAlgorithm.Sha1, GitHashAlgorithm.Sha256 })
        {
            var snapshot = BinaryTestData.Snapshot(algorithm, files);
            await using var mapping = await DirectoryMapping.OpenAsync(new GitDocumentTreeReader(snapshot, Repository));
            await Failure(() => mapping.ReadAsync(MappingUriFixture.FailureRequest(scenario)).AsTask(), code);
        }
    }

    [Test]
    [Arguments(GitHashAlgorithm.Sha1, "valid")]
    [Arguments(GitHashAlgorithm.Sha256, "valid")]
    [Arguments(GitHashAlgorithm.Sha1, "ancestor")]
    [Arguments(GitHashAlgorithm.Sha256, "ancestor")]
    [Arguments(GitHashAlgorithm.Sha1, "default")]
    [Arguments(GitHashAlgorithm.Sha256, "default")]
    public async Task GitValidatesInlineSiblingsInAnExternalVersionIndex(GitHashAlgorithm algorithm, string scenario)
    {
        var files = MappingUriFixture.Inline(Original(), path => path == "records/nb.json", record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() != Item + "/versions/v2") { return; }
            if (scenario == "ancestor") { record["entity"]!["ancestorid"] = "missing"; }
            if (scenario == "default") { record["entity"]!["isdefault"] = true; }
        });
        await Assert.That(files.ContainsKey("indexes/n6.json")).IsTrue();
        await Assert.That(files.ContainsKey("records/nb.json")).IsFalse();
        var snapshot = BinaryTestData.Snapshot(algorithm, files);
        await using var mapping = await DirectoryMapping.OpenAsync(new GitDocumentTreeReader(snapshot, Repository));
        var request = new FederationReadRequest(FederationOperation.Document, Item + "/versions/v1");
        if (scenario != "valid")
        {
            await Failure(() => mapping.ReadAsync(request).AsTask(), FederationErrorCode.InvalidPackage);
            return;
        }
        var result = await mapping.ReadAsync(request);
        await Assert.That(result.Context.Revision).IsEqualTo(snapshot.CommitId.ToString());
        using var input = result.Document!.OpenRead();
        using var buffer = new MemoryStream();
        await input.CopyToAsync(buffer);
        await Assert.That(buffer.ToArray().SequenceEqual(files["documents/n1.bin"])).IsTrue();
        var empty = await mapping.ReadAsync(new(FederationOperation.Document, Item + "/versions/v2"));
        await Assert.That(empty.Document!.Length).IsEqualTo(0L);
    }

    [Test]
    [Arguments("ambiguous", FederationErrorCode.Ambiguous)]
    [Arguments("late-invalid", FederationErrorCode.InvalidPackage)]
    [Arguments("literal", null)]
    public async Task GitBackedLabelsInspectLaterMetadataAndKeepWildcardLookingValuesLiteral(
        string scenario, FederationErrorCode? expected)
    {
        var files = MappingUriFixture.Rewrite(Original(), record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == Item + "/versions/v1") { record["entity"]!["labels"]!["stage"] = scenario == "literal" ? "p*" : "pick"; }
            if (xid == Item + "/versions/v2")
            {
                record["entity"]!["labels"]!["stage"] = scenario == "ambiguous" ? "pick" : "production";
                if (scenario == "late-invalid") { record["entity"]!["epoch"] = "not-an-epoch"; }
            }
        });
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files);
        await using var mapping = await DirectoryMapping.OpenAsync(new GitDocumentTreeReader(snapshot, Repository,
            requestedRevision: "refs/tags/pinned"));
        var request = new FederationReadRequest(FederationOperation.Collection, Item + "/versions",
            new("stage", scenario == "literal" ? "p*" : "pick"));
        if (expected is { } code) { await Failure(() => mapping.ReadAsync(request).AsTask(), code); }
        else
        {
            var result = await mapping.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(Item + "/versions/v1");
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("labels").GetProperty("stage").GetString()).IsEqualTo("p*");
            await Assert.That(result.Context.Source).IsEqualTo(Repository.AbsoluteUri);
            await Assert.That(result.Context.Revision).IsEqualTo(snapshot.CommitId.ToString());
            await Assert.That(result.Context.RequestedRevision).IsEqualTo("refs/tags/pinned");
        }
    }

    private static Dictionary<string, byte[]> ExternalMapping(bool offline) =>
        MappingUriFixture.Rewrite(Original(), record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/") { record["snapshot"]!["completeness"] = offline ? "offline-complete" : "linked"; }
            if (xid == Item + "/versions/v2")
            {
                record["entity"]!["asseturl"] = "../uncaptured.json";
                record["document"] = new JsonObject
                {
                    ["kind"] = "external",
                    ["uri"] = "../uncaptured.json",
                    ["base"] = "https://must-not-fetch.invalid/original/",
                };
            }
        });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GitBackedExternalDescriptorsAndOneHopAliasesRetainContextAndClosureRules(bool offline)
    {
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, ExternalMapping(offline));
        await using var mapping = await DirectoryMapping.OpenAsync(new GitDocumentTreeReader(snapshot, Repository,
            requestedRevision: "refs/heads/pinned"));
        var request = new FederationReadRequest(FederationOperation.Document, "/mirrors/local/assets/copy/versions/v2");
        if (offline)
        {
            await Failure(() => mapping.ReadAsync(request).AsTask(), FederationErrorCode.InvalidPackage);
            await Failure(() => mapping.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
            return;
        }
        var result = await mapping.ReadAsync(request);
        await Assert.That(result.SelectedXid).IsEqualTo(Item + "/versions/v2");
        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo("../uncaptured.json");
        await Assert.That(result.ExternalDocument.GetProperty("base").GetString()).IsEqualTo("https://must-not-fetch.invalid/original/");
        await Assert.That(result.Context.Source).IsEqualTo(Repository.AbsoluteUri);
        await Assert.That(result.Context.Revision).IsEqualTo(snapshot.CommitId.ToString());
        await Assert.That(result.Context.RootPath).IsEqualTo("xregistry");
        await Assert.That((await mapping.ValidateAsync()).Documents).IsEqualTo(2);
        await Failure(() => mapping.ReadAsync(new(FederationOperation.Document, "/mirrors/local/assets/chain")).AsTask(),
            FederationErrorCode.NotFound);
        await Failure(() => mapping.ReadAsync(new(FederationOperation.Document, "/mirrors/local/assets/dangling")).AsTask(),
            FederationErrorCode.NotFound);
    }

    [Test]
    public async Task GitBackedFullClosureFindsAnUnvisitedMissingDocumentAfterAValidSelectiveRead()
    {
        var files = Original();
        files.Remove("documents/n0.bin");
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files);
        await using var mapping = await DirectoryMapping.OpenAsync(new GitDocumentTreeReader(snapshot, Repository));
        var selected = await mapping.ReadAsync(new(FederationOperation.Document, Item));
        using var stream = selected.Document!.OpenRead();
        using var reader = new StreamReader(stream);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("{\"hello\":\"world\"}\n");
        await Failure(() => mapping.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(mapping.Context.Revision).IsEqualTo(snapshot.CommitId.ToString());
    }

    [Test]
    public async Task GitObjectIdentityDoesNotReplaceAnIndependentMappingDocumentDigest()
    {
        var files = Original();
        var changed = files["documents/n1.bin"].ToArray();
        changed[0] ^= 1;
        files["documents/n1.bin"] = changed;
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files);
        await using var mapping = await DirectoryMapping.OpenAsync(new GitDocumentTreeReader(snapshot, Repository));
        await Failure(() => mapping.ReadAsync(new(FederationOperation.Document, Item)).AsTask(),
            FederationErrorCode.IntegrityError);
    }

    [Test]
    [Arguments("mapping")]
    [Arguments("core")]
    public async Task UnsupportedCapturedVersionsFailBeforeGitMappingReadsBecomeSuccessful(string version)
    {
        var files = MappingUriFixture.Rewrite(Original(), record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() != "/") { return; }
            if (version == "mapping") { record["formatversion"] = "999"; }
            else { record["entity"]!["specversion"] = "unsupported-core"; }
        });
        var snapshot = BinaryTestData.Snapshot(GitHashAlgorithm.Sha256, files);
        await Failure(() => DirectoryMapping.OpenAsync(new GitDocumentTreeReader(snapshot, Repository)).AsTask(),
            FederationErrorCode.UnsupportedVersion);
    }

    [Test]
    [Arguments("120000", FederationErrorCode.PolicyDenied)]
    [Arguments("160000", FederationErrorCode.UnsupportedOperation)]
    public async Task SelectedGitIndirectionsFailButUnrelatedIndirectionsDoNotInvalidateOrdinaryBytes(
        string mode, FederationErrorCode expected)
    {
        const GitHashAlgorithm algorithm = GitHashAlgorithm.Sha256;
        var blob = Object(algorithm, GitObjectType.Blob, "ordinary executable-mode data"u8.ToArray());
        var link = Object(algorithm, GitObjectType.Blob, "../must-not-follow"u8.ToArray());
        var target = mode == "160000" ? GitObjectId.Parse(algorithm, new string('1', 64)) : link.Id;
        var tree = Object(algorithm, GitObjectType.Tree,
            [.. "100755 good\0"u8, .. blob.Id.Bytes, .. Encoding.ASCII.GetBytes(mode + " link\0"), .. target.Bytes]);
        var commit = Commit(algorithm, tree.Id);
        var snapshot = GitSnapshot.Open(GitObjectSet.Create(algorithm, [blob, link, tree, commit]), commit.Id);
        var source = new GitDocumentTreeReader(snapshot, Repository, "");
        using var ordinary = await source.OpenReadAsync("good");
        using var reader = new StreamReader(ordinary!);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("ordinary executable-mode data");
        await Failure(async () =>
        {
            using var selected = await source.OpenReadAsync("link");
        }, expected);
    }

    [Test]
    public async Task MissingPinnedObjectsHaveAnExactErrorDistinctFromAbsentTreeNames()
    {
        const GitHashAlgorithm algorithm = GitHashAlgorithm.Sha256;
        using var pack = new MemoryStream(Fixtures.Pack(algorithm, "snapshot"));
        var all = GitObjectReader.ReadPack(pack, algorithm);
        var incomplete = GitObjectSet.Create(algorithm, all.Objects.Where(item => item.Id.ToString() != Fixtures.Id(algorithm, "binary")));
        var snapshot = GitSnapshot.Open(incomplete, GitObjectId.Parse(algorithm, Fixtures.Id(algorithm, "commit")));
        var source = new GitDocumentTreeReader(snapshot, Repository, "");
        await Assert.That(await source.OpenReadAsync("nested/absent.bin")).IsNull();
        await Failure(async () =>
        {
            using var missing = await source.OpenReadAsync("nested/raw.bin");
        }, FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Context.Revision).IsEqualTo(Fixtures.Id(algorithm, "commit"));
    }

    [Test]
    public async Task NonCommitSelectionsAndContradictoryTagTypesNeverSubstituteAReachableCommit()
    {
        const GitHashAlgorithm algorithm = GitHashAlgorithm.Sha256;
        using var pack = new MemoryStream(Fixtures.Pack(algorithm, "snapshot"));
        var objects = GitObjectReader.ReadPack(pack, algorithm);
        await TestAssert.Fails(() => GitSnapshot.Open(objects, GitObjectId.Parse(algorithm, Fixtures.Id(algorithm, "binary"))),
            GitFailure.MalformedData);
        await TestAssert.Fails(() => GitSnapshot.Open(objects, GitObjectId.Parse(algorithm, Fixtures.Id(algorithm, "root"))),
            GitFailure.MalformedData);
        var blobTag = Object(algorithm, GitObjectType.Tag,
            Encoding.ASCII.GetBytes("object " + Fixtures.Id(algorithm, "binary") + "\ntype blob\ntag blob-tag\n\nfixture\n"));
        var tagged = GitObjectSet.Create(algorithm, objects.Objects.Append(blobTag));
        await TestAssert.Fails(() => GitSnapshot.Open(tagged, blobTag.Id), GitFailure.MalformedData);
        var tag = Object(algorithm, GitObjectType.Tag,
            Encoding.ASCII.GetBytes("object " + Fixtures.Id(algorithm, "binary") + "\ntype commit\ntag wrong-type\n\nfixture\n"));
        var extended = GitObjectSet.Create(algorithm, objects.Objects.Append(tag));
        await TestAssert.Fails(() => GitSnapshot.Open(extended, tag.Id), GitFailure.MalformedData);
    }

    private static Dictionary<string, byte[]> Original() =>
        MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));

    private static async Task Failure(Func<Task> action, FederationErrorCode expected)
    {
        var error = await Assert.That(action).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected an explicit Git-backed mapping failure.");
        await Assert.That(error.Code).IsEqualTo(expected);
    }

    private static GitObject Object(GitHashAlgorithm algorithm, GitObjectType type, byte[] bytes) =>
        GitObject.Verify(BinaryTestData.Id(algorithm, type.ToString().ToLowerInvariant(), bytes), type, bytes);

    private static GitObject Commit(GitHashAlgorithm algorithm, GitObjectId tree) => Object(algorithm, GitObjectType.Commit,
        Encoding.ASCII.GetBytes("tree " + tree + "\nauthor Fixture <fixture@example.invalid> 0 +0000\n" +
            "committer Fixture <fixture@example.invalid> 0 +0000\n\nfixture\n"));
}
