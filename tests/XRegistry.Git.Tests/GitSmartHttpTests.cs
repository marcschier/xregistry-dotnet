// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Git;
using XRegistry.Bindings.Git.Objects;
using XRegistry.Federation;
using XRegistry.Federation.Tests;

namespace XRegistry.Git.Tests;

public class GitSmartHttpTests
{
    private sealed class TracedTree(GitDocumentTreeReader reader) : IDocumentTreeReader
    {
        public NativeRegistryContext Context => reader.Context;
        internal List<string> Documents { get; } = [];

        public ValueTask<Stream?> OpenReadAsync(string rootRelativePath, CancellationToken cancellationToken = default)
        {
            if (rootRelativePath.StartsWith("documents/", StringComparison.Ordinal)) { Documents.Add(rootRelativePath); }
            return reader.OpenReadAsync(rootRelativePath, cancellationToken);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PinnedReadsOpenOnlyTheSelectedPayloadAfterExplicitPackAcquisition(bool complete)
    {
        const GitHashAlgorithm algorithm = GitHashAlgorithm.Sha256;
        const string item = "/documents/main/assets/item";
        var files = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        var (objects, tag) = BinaryTestData.MappingObjects(algorithm, files, "xregistry", annotatedTag: true);
        var unrelated = BinaryTestData.Id(algorithm, "blob", files["documents/n0.bin"]);
        var transferred = objects.Objects.Where(value => complete || !value.Id.Equals(unrelated)).ToArray();
        var pack = EncodePack(algorithm, transferred);
        var requests = new List<string>();
        GitSnapshot snapshot;
        await using (var server = await StartAsync(
            Packets("version 2\n", "ls-refs\n", "fetch\n", "object-format=sha256\n"), body =>
            {
                requests.Add(body);
                return V2Pack(pack);
            }))
        {
            snapshot = await GitSmartHttpClient.FetchAsync(new Uri(new Uri(server.Urls.Single()), "/repo.git"),
                tag.ToString(), new() { AllowLoopbackHttp = true });
        }
        await Assert.That(requests.Single()).Contains("want " + tag + "\n");
        await Assert.That(snapshot.CommitId.Equals(tag)).IsFalse();
        using var received = new MemoryStream(pack);
        var inventory = GitObjectReader.ReadPack(received, algorithm);
        await Assert.That(inventory.Objects.Any(value => value.Id.Equals(unrelated))).IsEqualTo(complete);

        var tree = new TracedTree(new GitDocumentTreeReader(snapshot, new Uri("https://git.example/repo.git")));
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var label = await mapping.ReadAsync(new(FederationOperation.Collection, item + "/versions", new("stage", "development")));
        await Assert.That(label.SelectedXid).IsEqualTo(item + "/versions/v2");
        await Assert.That(tree.Documents).IsEmpty();
        var exact = await mapping.ReadAsync(new(FederationOperation.Document, item + "/versions/v2"));
        await Assert.That(exact.Document!.Length).IsEqualTo(0L);
        await Assert.That(tree.Documents.Single()).IsEqualTo("documents/n2.bin");
        var current = await mapping.ReadAsync(new(FederationOperation.Document, item));
        await Assert.That(current.SelectedXid).IsEqualTo(item + "/versions/v1");
        await Assert.That(current.Context.Revision).IsEqualTo(snapshot.CommitId.ToString());
        await Assert.That(tree.Documents.SequenceEqual(["documents/n2.bin", "documents/n1.bin"], StringComparer.Ordinal)).IsTrue();
    }

    [Test]
    public async Task OwnedGitHttpsEnforcesAddressCertificateAndRepositoryPolicy()
    {
        var revision = Fixtures.Id(GitHashAlgorithm.Sha256, "commit");
        var denied = await Assert.That(async () => await GitSmartHttpClient.FetchAsync(
            new Uri("https://127.0.0.1/repo.git"), revision, new() { AllowPrivateOrigin = true }))
            .Throws<HttpRequestException>();
        await Assert.That(denied!.Message).Contains("unauthorized destination");

        if (Environment.GetEnvironmentVariable("XREGISTRY_TEST_REPOSITORY_PORT") is not { } port) { return; }
        var repository = new Uri($"https://10.47.83.1:{port}/repo.git");
        var other = new Uri($"https://10.47.83.1:{Environment.GetEnvironmentVariable("XREGISTRY_TEST_UNTRUSTED_PORT")}/repo.git");
        var options = new GitFetchOptions { AllowPrivateOrigin = true, RootPath = "" };
        var tls = await Assert.That(async () => await GitSmartHttpClient.FetchAsync(other, revision, options))
            .Throws<HttpRequestException>();
        await Assert.That(tls!.HttpRequestError).IsEqualTo(HttpRequestError.SecureConnectionError);
        var anonymous = await Assert.That(async () => await GitSmartHttpClient.FetchAsync(repository, revision, options))
            .Throws<GitDataException>();
        await Assert.That(anonymous!.Failure).IsEqualTo(GitFailure.PolicyDenied);
        var destinations = new List<string>();
        var snapshot = await GitSmartHttpClient.FetchAsync(repository, revision, options with
        {
            AuthorizationProvider = (uri, _) =>
            {
                if (uri.Authority != repository.Authority || !uri.AbsolutePath.StartsWith("/repo.git/", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Git credentials requested outside the selected repository.");
                }
                destinations.Add(uri.PathAndQuery);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(new("Bearer", "git-fixture"));
            }
        });
        await Assert.That(snapshot.CommitId.ToString()).IsEqualTo(revision);
        await Assert.That(destinations.SequenceEqual(
            ["/repo.git/info/refs?service=git-upload-pack", "/repo.git/git-upload-pack"], StringComparer.Ordinal)).IsTrue();
    }

    [Test]
    public async Task V2NegotiationSelectsExactRefAndVerifiesTheIndependentSnapshotPack()
    {
        var posts = new List<string>();
        var oid = Fixtures.Id(GitHashAlgorithm.Sha256, "tag");
        await using var server = await StartAsync(
            Packets("version 2\n", "ls-refs=unborn\n", "fetch=shallow\n", "object-format=sha256\n"),
            body =>
            {
                posts.Add(body);
                return body.Contains("command=ls-refs", StringComparison.Ordinal)
                    ? Packets(oid + " refs/heads/main-other\n", oid + " refs/heads/main\n")
                    : V2Pack(Fixtures.Pack(GitHashAlgorithm.Sha256, "snapshot"));
            });
        var snapshot = await GitSmartHttpClient.FetchAsync(
            new Uri(new Uri(server.Urls.Single()), "/repo.git"), "refs/heads/main",
            new() { AllowLoopbackHttp = true, RootPath = "" });

        await Assert.That(snapshot.CommitId.ToString()).IsEqualTo(Fixtures.Id(GitHashAlgorithm.Sha256, "commit"));
        await Assert.That(Convert.ToHexString(snapshot.ReadBlob("nested/raw.bin").Content)).IsEqualTo("00FF0D0A62696E6172790A");
        await Assert.That(posts.Count).IsEqualTo(2);
        await Assert.That(posts[0]).Contains("ref-prefix refs/heads/main\n");
        await Assert.That(posts[1]).Contains("want " + oid + "\n");
        await Assert.That(posts[1]).Contains("deepen 1\n");
        await Assert.That(posts[1].Contains("thin-pack", StringComparison.Ordinal)).IsFalse();
        await Assert.That(posts[1].Contains("filter ", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    [Arguments("refs/heads/a\u0085b")]
    [Arguments("refs/heads/a\u009fb")]
    [Arguments("refs/heads/rocket-\ud83d\ude80")]
    public async Task V2NegotiationPreservesGitValidUnicodeRefs(string revision)
    {
        var posts = new List<string>();
        var oid = Fixtures.Id(GitHashAlgorithm.Sha256, "commit");
        await using var server = await StartAsync(
            Packets("version 2\n", "ls-refs\n", "fetch\n", "object-format=sha256\n"),
            body =>
            {
                posts.Add(body);
                return body.Contains("command=ls-refs", StringComparison.Ordinal)
                    ? Packets(oid + " " + revision + "\n")
                    : V2Pack(Fixtures.Pack(GitHashAlgorithm.Sha256, "snapshot"));
            });

        var snapshot = await GitSmartHttpClient.FetchAsync(
            new Uri(new Uri(server.Urls.Single()), "/repo.git"), revision,
            new() { AllowLoopbackHttp = true, RootPath = "" });

        await Assert.That(snapshot.SelectedId.ToString()).IsEqualTo(oid);
        await Assert.That(snapshot.CommitId.ToString()).IsEqualTo(oid);
        await Assert.That(Convert.ToHexString(snapshot.ReadBlob("nested/raw.bin").Content)).IsEqualTo("00FF0D0A62696E6172790A");
        await Assert.That(posts.Count).IsEqualTo(2);
        await Assert.That(posts[0]).Contains("ref-prefix " + revision + "\n");
        await Assert.That(posts[1]).Contains("want " + oid + "\n");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LegacyNegotiationSupportsSidebandAndRawPackWithoutUnadvertisedCapabilities(bool sideband)
    {
        var oid = Fixtures.Id(GitHashAlgorithm.Sha256, "commit");
        string? request = null;
        var capabilities = "object-format=sha256" + (sideband ? " side-band-64k" : "");
        await using var server = await StartAsync(
            Packets(oid + " refs/heads/main\0" + capabilities + "\n"),
            body =>
            {
                request = body;
                using var response = new MemoryStream();
                WritePacket(response, "NAK\n"u8);
                var pack = Fixtures.Pack(GitHashAlgorithm.Sha256, "snapshot");
                if (sideband)
                {
                    WritePacket(response, [1, .. pack]);
                    response.Write("0000"u8);
                }
                else { response.Write(pack); }
                return response.ToArray();
            });
        var snapshot = await GitSmartHttpClient.FetchAsync(
            new Uri(new Uri(server.Urls.Single()), "/repo.git"), "refs/heads/main",
            new() { AllowLoopbackHttp = true, RootPath = "" });

        await Assert.That(snapshot.CommitId.ToString()).IsEqualTo(oid);
        await Assert.That(request!.Contains("deepen ", StringComparison.Ordinal)).IsFalse();
        await Assert.That(request.Contains("side-band-64k", StringComparison.Ordinal)).IsEqualTo(sideband);
    }

    [Test]
    public async Task SimilarRefDoesNotReplaceAnAbsentExactRef()
    {
        var oid = Fixtures.Id(GitHashAlgorithm.Sha256, "commit");
        var requests = 0;
        await using var server = await StartAsync(
            Packets("version 2\n", "ls-refs\n", "fetch\n", "object-format=sha256\n"),
            _ =>
            {
                requests++;
                return Packets(oid + " refs/heads/main-other\n");
            });
        await Assert.That(async () => await GitSmartHttpClient.FetchAsync(
            new Uri(new Uri(server.Urls.Single()), "/repo.git"), "refs/heads/main",
            new() { AllowLoopbackHttp = true, RootPath = "" })).Throws<GitDataException>();
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    [Arguments(GitHashAlgorithm.Sha1, "commit", "commit", GitFailure.SelectionUnavailable)]
    [Arguments(GitHashAlgorithm.Sha1, "tag", "tag", GitFailure.SelectionUnavailable)]
    [Arguments(GitHashAlgorithm.Sha1, "tag", "commit", GitFailure.SelectionUnavailable)]
    [Arguments(GitHashAlgorithm.Sha1, "nestedTag", "tag", GitFailure.SelectionUnavailable)]
    [Arguments(GitHashAlgorithm.Sha1, "commit", "root", GitFailure.MissingObject)]
    [Arguments(GitHashAlgorithm.Sha1, "nestedTag", "root", GitFailure.MissingObject)]
    [Arguments(GitHashAlgorithm.Sha256, "commit", "commit", GitFailure.SelectionUnavailable)]
    [Arguments(GitHashAlgorithm.Sha256, "tag", "tag", GitFailure.SelectionUnavailable)]
    [Arguments(GitHashAlgorithm.Sha256, "tag", "commit", GitFailure.SelectionUnavailable)]
    [Arguments(GitHashAlgorithm.Sha256, "nestedTag", "tag", GitFailure.SelectionUnavailable)]
    [Arguments(GitHashAlgorithm.Sha256, "commit", "root", GitFailure.MissingObject)]
    [Arguments(GitHashAlgorithm.Sha256, "nestedTag", "root", GitFailure.MissingObject)]
    public async Task MissingSelectionAndPinnedTreeHaveDifferentFailures(
        GitHashAlgorithm algorithm, string selectedName, string missingName, GitFailure expectedFailure)
    {
        using var source = new MemoryStream(Fixtures.Pack(algorithm, "snapshot"));
        var objects = GitObjectReader.ReadPack(source, algorithm);
        var missing = Fixtures.Id(algorithm, missingName);
        var selected = Fixtures.Id(algorithm, selectedName);
        var retained = objects.Objects.Where(value => value.Id.ToString() != missing).ToArray();
        var partialPack = EncodePack(algorithm, retained);
        using var verified = new MemoryStream(partialPack);
        await Assert.That(GitObjectReader.ReadPack(verified, algorithm).Count).IsEqualTo(retained.Length);
        var requests = new List<string>();
        await using var server = await StartAsync(
            Packets("version 2\n", "ls-refs\n", "fetch\n",
                algorithm == GitHashAlgorithm.Sha1 ? "object-format=sha1\n" : "object-format=sha256\n"),
            body =>
            {
                requests.Add(body);
                return body.Contains("command=ls-refs", StringComparison.Ordinal)
                    ? Packets(selected + " refs/heads/main\n")
                    : V2Pack(partialPack);
            });

        var failure = await Assert.That(async () => await GitSmartHttpClient.FetchAsync(
            new Uri(new Uri(server.Urls.Single()), "/repo.git"), "refs/heads/main",
            new()
            {
                AllowLoopbackHttp = true,
                RootPath = "",
                TrustedRegistryRootSha256 = algorithm == GitHashAlgorithm.Sha1 ? new string('0', 64) : null
            })).Throws<GitDataException>()
            ?? throw new InvalidOperationException("Expected the requested snapshot to be unavailable.");

        await Assert.That(failure.Failure).IsEqualTo(expectedFailure);
        if (expectedFailure == GitFailure.SelectionUnavailable)
        {
            var cause = failure.InnerException as GitDataException
                ?? throw new InvalidOperationException("Expected the unavailable object to remain the cause.");
            await Assert.That(cause.Failure).IsEqualTo(GitFailure.MissingObject);
        }
        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(requests[1]).Contains("want " + selected + "\n");
    }

    [Test]
    public async Task Sha1RequiresIndependentStrongerRootCommitmentBeforeFetch()
    {
        var requests = 0;
        await using var server = await StartAsync(Packets("version 2\n", "ls-refs\n", "fetch\n", "object-format=sha1\n"),
            _ => { requests++; return []; });
        var exception = await Assert.That(async () => await GitSmartHttpClient.FetchAsync(
            new Uri(new Uri(server.Urls.Single()), "/repo.git"), "refs/heads/main",
            new() { AllowLoopbackHttp = true })).Throws<GitDataException>()
            ?? throw new InvalidOperationException("Expected explicit SHA-1 trust rejection.");

        await Assert.That(exception.Failure).IsEqualTo(GitFailure.PolicyDenied);
        await Assert.That(requests).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Sha1SnapshotMustMatchTheCallerSuppliedRootCommitment(bool wrongRoot)
    {
        const GitHashAlgorithm algorithm = GitHashAlgorithm.Sha1;
        var content = "{}\n"u8.ToArray();
        var blob = BinaryTestData.Id(algorithm, "blob", content);
        byte[] treeContent = [.. "100644 registry.json\0"u8, .. blob.Bytes];
        var tree = BinaryTestData.Id(algorithm, "tree", treeContent);
        var commitContent = Encoding.ASCII.GetBytes(
            $"tree {tree}\nauthor Fixture <fixture@example.invalid> 0 +0000\ncommitter Fixture <fixture@example.invalid> 0 +0000\n\nroot\n");
        var commit = BinaryTestData.Id(algorithm, "commit", commitContent);
        var pack = BinaryTestData.Pack(algorithm,
            [.. BinaryTestData.Entry(3, content), .. BinaryTestData.Entry(2, treeContent), .. BinaryTestData.Entry(1, commitContent)], 3);
        var expected = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        await using var server = await StartAsync(
            Packets("version 2\n", "ls-refs\n", "fetch\n", "object-format=sha1\n"),
            body => body.Contains("ls-refs", StringComparison.Ordinal)
                ? Packets(commit + " refs/heads/main\n") : V2Pack(pack));
        var options = new GitFetchOptions
        {
            AllowLoopbackHttp = true,
            RootPath = "",
            TrustedRegistryRootSha256 = wrongRoot ? new string('0', 64) : expected
        };
        var uri = new Uri(new Uri(server.Urls.Single()), "/repo.git");
        if (wrongRoot)
        {
            var exception = await Assert.That(async () => await GitSmartHttpClient.FetchAsync(uri, "refs/heads/main", options))
                .Throws<GitDataException>() ?? throw new InvalidOperationException("Expected root integrity rejection.");
            await Assert.That(exception.Failure).IsEqualTo(GitFailure.IntegrityMismatch);
        }
        else
        {
            var snapshot = await GitSmartHttpClient.FetchAsync(uri, "refs/heads/main", options);
            await Assert.That(snapshot.CommitId).IsEqualTo(commit);
            await Assert.That(Convert.ToHexString(snapshot.ReadBlob("registry.json").Content)).IsEqualTo("7B7D0A");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FatalSidebandAndCorruptPacksNeverPublishASnapshot(bool corrupt)
    {
        var oid = Fixtures.Id(GitHashAlgorithm.Sha256, "commit");
        await using var server = await StartAsync(
            Packets("version 2\n", "ls-refs\n", "fetch\n", "object-format=sha256\n"),
            body =>
            {
                if (body.Contains("ls-refs", StringComparison.Ordinal)) { return Packets(oid + " refs/heads/main\n"); }
                if (corrupt)
                {
                    var pack = Fixtures.Pack(GitHashAlgorithm.Sha256, "snapshot");
                    pack[^1] ^= 1;
                    return V2Pack(pack);
                }

                using var response = new MemoryStream();
                WritePacket(response, "packfile\n"u8);
                WritePacket(response, [3, .. "remote sensitive text must not become the error message"u8]);
                response.Write("0000"u8);
                return response.ToArray();
            });
        var exception = await Assert.That(async () => await GitSmartHttpClient.FetchAsync(
            new Uri(new Uri(server.Urls.Single()), "/repo.git"), "refs/heads/main",
            new() { AllowLoopbackHttp = true, RootPath = "" })).Throws<GitDataException>()
            ?? throw new InvalidOperationException("Expected pack failure.");
        await Assert.That(exception.Failure).IsEqualTo(corrupt ? GitFailure.IntegrityMismatch : GitFailure.RemoteFatal);
        await Assert.That(exception.Message.Contains("sensitive", StringComparison.Ordinal)).IsFalse();
    }

    private static byte[] EncodePack(GitHashAlgorithm algorithm, GitObject[] objects)
    {
        var entries = new List<byte>();
        foreach (var value in objects)
        {
            if (value.Length == 0)
            {
                entries.AddRange(BinaryTestData.ObjectHeader((int)value.Type, 0));
                entries.AddRange(Convert.FromHexString("789C030000000001"));
            }
            else
            {
                entries.AddRange(BinaryTestData.Entry((int)value.Type, value.Content));
            }
        }
        return BinaryTestData.Pack(algorithm, entries.ToArray(), (uint)objects.Length);
    }

    private static byte[] Packets(params string[] lines)
    {
        using var stream = new MemoryStream();
        foreach (var line in lines) { WritePacket(stream, Encoding.UTF8.GetBytes(line)); }
        stream.Write("0000"u8);
        return stream.ToArray();
    }

    private static byte[] V2Pack(byte[] pack)
    {
        using var stream = new MemoryStream();
        WritePacket(stream, "packfile\n"u8);
        WritePacket(stream, [1, .. pack]);
        stream.Write("0000"u8);
        return stream.ToArray();
    }

    private static void WritePacket(Stream stream, ReadOnlySpan<byte> payload)
    {
        stream.Write(Encoding.ASCII.GetBytes((payload.Length + 4).ToString("x4", CultureInfo.InvariantCulture)));
        stream.Write(payload);
    }

    private static async Task<WebApplication> StartAsync(byte[] advertisement, Func<string, byte[]> response)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/repo.git/info/refs", () => Results.Bytes(advertisement, "application/x-git-upload-pack-advertisement"));
        app.MapPost("/repo.git/git-upload-pack", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            return Results.Bytes(response(body), "application/x-git-upload-pack-result");
        });
        try { await app.StartAsync(); return app; }
        catch { await app.DisposeAsync(); throw; }
    }
}
