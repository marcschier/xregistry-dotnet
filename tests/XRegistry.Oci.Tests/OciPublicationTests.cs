// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Client;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciPublicationTests
{
    [Test]
    [Arguments("offline", 99)]
    [Arguments("linked", 98)]
    public async Task CopyPreservesOnlySelectedContainmentBytesThroughDistribution(string reference, int count)
    {
        var tree = MemoryLayout.Load();
        OciSnapshotPackage copy;
        await using (var snapshot = await OciSnapshot.OpenLayoutAsync(tree, reference))
        {
            copy = await snapshot.CreateCopyAsync();
        }
        var expected = reference == "offline" ? OciBootstrapTests.Offline : OciBootstrapTests.Linked;
        await Assert.That(copy.RootDigest).IsEqualTo(expected);
        await Assert.That(tree.Reads.Count).IsEqualTo(count + 2);
        await Assert.That(copy.Objects.Count).IsEqualTo(count);
        await Assert.That(copy.Objects.Count(item => item.MediaType == GraphFixture.Index)).IsEqualTo(44);
        await Assert.That(copy.Objects.Count(item => item.MediaType == GraphFixture.Config)).IsEqualTo(25);
        using var handler = new PublicationHandler();
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse("oci://registry.example.org/team/catalog");
        using var destination = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        await copy.PublishAsync(destination, "release");
        await Assert.That(handler.CommittedDigest).IsEqualTo(expected);
        await Assert.That(handler.Objects.Count).IsEqualTo(count);
        var copied = new MemoryLayout();
        foreach (var pair in handler.Objects)
        {
            var path = "blobs/sha256/" + pair.Key.Item2[7..];
            await Assert.That(tree.Files[path].AsSpan().SequenceEqual(pair.Value)).IsTrue();
            copied.Files.Add(path, pair.Value);
        }
        await Assert.That(copied.Files.Values.Any(bytes => bytes.Length == 0)).IsTrue();
        copied.Files.Add("oci-layout", tree.Files["oci-layout"]);
        using var entry = copy.CreateLayoutEntryPoint("returned").OpenRead();
        using var buffer = new MemoryStream();
        await entry.CopyToAsync(buffer);
        copied.Files.Add("index.json", buffer.ToArray());
        await using var reopened = await OciSnapshot.OpenLayoutAsync(copied, "returned");
        await Assert.That(await reopened.ValidateAsync()).IsEqualTo(copy.Validation);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CopyRejectsMissingOrCorruptOpaqueDescendantBeforePublication(bool corrupt)
    {
        var tree = MemoryLayout.Load();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var path = "blobs/sha256/" + GraphFixture.Binary;
        if (corrupt) { tree.Files[path][0] ^= 1; }
        else { tree.Files.Remove(path); }
        await Check.Error(() => snapshot.CreateCopyAsync().AsTask(),
            corrupt ? FederationErrorCode.IntegrityError : FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("mounted")]
    [Arguments("fallback")]
    [Arguments("missing-digest")]
    [Arguments("wrong-digest")]
    [Arguments("denied")]
    [Arguments("outside-origin")]
    [Arguments("same-repository")]
    public async Task BlobMountUsesOnlyAnExplicitSameRegistryRepository(string scenario)
    {
        var repository = OciRepository.Parse("oci://registry.example.org/team/catalog");
        var source = OciRepository.Parse(scenario switch
        {
            "outside-origin" => "oci://elsewhere.example.org/team/source",
            "same-repository" => repository.Endpoint,
            _ => "oci://registry.example.org/team/source"
        });
        var capture = GraphFixture.Capture(MemoryLayout.Load());
        var package = await OciSnapshotWriter.CreateAsync(new(capture.Records, capture.Documents));
        var blob = package.Objects.Single(item => item.Size == 0);
        using var handler = new PublicationHandler
        {
            Mount = _ =>
            {
                if (scenario == "fallback") { return null; }
                var response = new HttpResponseMessage(scenario == "denied"
                    ? HttpStatusCode.Forbidden : HttpStatusCode.Created);
                if (scenario != "missing-digest")
                {
                    response.Headers.TryAddWithoutValidation("Docker-Content-Digest",
                        scenario == "wrong-digest" ? OciBootstrapTests.Linked : blob.Digest);
                }
                return response;
            }
        };
        using var http = new HttpClient(handler);
        var options = new OciDistributionOptions { BlobMountSource = source };
        var policy = new RegistryHttpConnectionPolicy(repository.Origin);
        if (scenario is "outside-origin" or "same-repository")
        {
            var failure = await Assert.That(() => new OciDistributionClient(repository, http, policy, options))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(handler.Requests).IsEmpty();
            return;
        }

        using var publisher = new OciDistributionClient(repository, http, policy, options);
        if (scenario is "missing-digest" or "wrong-digest" or "denied")
        {
            await Check.Error(() => publisher.PutBlobAsync(blob).AsTask(), scenario == "denied"
                ? FederationErrorCode.PolicyDenied : FederationErrorCode.IntegrityError);
        }
        else
        {
            await publisher.PutBlobAsync(blob);
        }
        await Assert.That(handler.Requests[0])
            .IsEqualTo("POST /v2/team/catalog/blobs/uploads/?mount=" + blob.Digest + "&from=team%2Fsource");
        await Assert.That(handler.Requests.Count).IsEqualTo(scenario == "fallback" ? 2 : 1);
        if (scenario == "fallback")
        {
            await Assert.That(handler.Requests[1]).IsEqualTo(
                "PUT /v2/team/catalog/blobs/uploads/session?_state=opaque&digest=" + blob.Digest);
            await Assert.That(handler.Objects[(false, blob.Digest)]).IsEmpty();
        }
    }

    [Test]
    [Arguments("present")]
    [Arguments("absent")]
    [Arguments("unsupported")]
    [Arguments("missing-length")]
    [Arguments("missing-digest")]
    [Arguments("wrong-length")]
    [Arguments("duplicate-length")]
    [Arguments("malformed-length")]
    [Arguments("wrong-digest")]
    [Arguments("redirect")]
    [Arguments("denied")]
    public async Task BlobReuseRequiresMatchingDestinationEvidence(string scenario)
    {
        var capture = GraphFixture.Capture(MemoryLayout.Load());
        var package = await OciSnapshotWriter.CreateAsync(new(capture.Records, capture.Documents));
        var blob = package.Objects.Single(item => item.Digest == "sha256:" + GraphFixture.Binary);
        using var handler = new PublicationHandler
        {
            BlobHead = _ =>
            {
                var response = new HttpResponseMessage(scenario switch
                {
                    "absent" => HttpStatusCode.NotFound,
                    "unsupported" => HttpStatusCode.MethodNotAllowed,
                    "redirect" => HttpStatusCode.TemporaryRedirect,
                    "denied" => HttpStatusCode.Forbidden,
                    _ => HttpStatusCode.OK
                });
                if (scenario is "duplicate-length" or "malformed-length")
                {
                    var actual = blob.Size.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    response.Content.Headers.TryAddWithoutValidation("Content-Length",
                        scenario == "duplicate-length" ? [actual, "0"] : ["invalid"]);
                }
                else if (scenario != "missing-length")
                {
                    response.Content.Headers.ContentLength = blob.Size + (scenario == "wrong-length" ? 1 : 0);
                }
                if (scenario != "missing-digest")
                {
                    response.Headers.TryAddWithoutValidation("Docker-Content-Digest",
                        scenario == "wrong-digest" ? OciBootstrapTests.Linked : blob.Digest);
                }
                return response;
            }
        };
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse("oci://registry.example.org/team/catalog");
        using var publisher = new OciDistributionClient(repository, http,
            new RegistryHttpConnectionPolicy(repository.Origin), new() { ReuseExistingBlobs = true });

        if (scenario is "wrong-length" or "duplicate-length" or "malformed-length" or "wrong-digest" or "redirect" or "denied")
        {
            await Check.Error(() => publisher.PutBlobAsync(blob).AsTask(), scenario is "redirect" or "denied"
                ? FederationErrorCode.PolicyDenied : FederationErrorCode.IntegrityError);
        }
        else
        {
            await publisher.PutBlobAsync(blob);
        }

        var uploaded = scenario is "absent" or "unsupported" or "missing-length" or "missing-digest";
        await Assert.That(handler.Requests[0]).IsEqualTo("HEAD /v2/team/catalog/blobs/" + blob.Digest);
        await Assert.That(handler.Requests.Count).IsEqualTo(uploaded ? 3 : 1);
        await Assert.That(handler.Objects.ContainsKey((false, blob.Digest))).IsEqualTo(uploaded);
    }

    [Test]
    public async Task DistributionPublishesOrdinaryBlobsAndNestedManifestsBeforeTheSelectedTag()
    {
        var capture = GraphFixture.Capture(MemoryLayout.Load());
        var package = await OciSnapshotWriter.CreateAsync(new(capture.Records, capture.Documents));
        using var handler = new PublicationHandler();
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse("oci://registry.example.org/team/catalog");
        using var publisher = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        await package.PublishAsync(publisher, "release");
        await Assert.That(handler.CommittedDigest).IsEqualTo(package.RootDigest);
        await Assert.That(handler.Requests[^1]).IsEqualTo("PUT /v2/team/catalog/manifests/release");
        await Assert.That(handler.Requests[^2]).IsEqualTo("PUT /v2/team/catalog/manifests/" + package.RootDigest);
        await Assert.That(handler.Objects[(false, "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")].Length).IsEqualTo(0);
        await Assert.That(handler.Requests.Any(r => r.Contains("?_state=opaque&digest=", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    [Arguments("https://unauthorized.example.org/v2/team/catalog/blobs/uploads/session")]
    [Arguments("https://registry.example.org/v2/different/repository/blobs/uploads/session")]
    [Arguments("http://registry.example.org/v2/team/catalog/blobs/uploads/session")]
    [Arguments("https://user:password@registry.example.org/v2/team/catalog/blobs/uploads/session")]
    public async Task UploadSessionDestinationsRequireIndependentRepositoryScopedAuthorization(string location)
    {
        var capture = GraphFixture.Capture(MemoryLayout.Load());
        var package = await OciSnapshotWriter.CreateAsync(new(capture.Records, capture.Documents));
        using var handler = new PublicationHandler { UploadLocation = new Uri(location) };
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse("oci://registry.example.org/team/catalog");
        var credentialCalls = 0;
        using var publisher = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin), new()
        {
            AuthorizationProvider = (_, _) =>
            {
                credentialCalls++;
                return ValueTask.FromResult<AuthenticationHeaderValue?>(new("Bearer", "repository-test-only"));
            },
        });
        await Check.Error(() => package.PublishAsync(publisher, "release").AsTask(), FederationErrorCode.PolicyDenied);
        await Assert.That(handler.CommittedDigest).IsNull();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        await Assert.That(credentialCalls).IsEqualTo(1);
    }
}
