// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Publication;

namespace XRegistry.Publication.Tests;

public class PublicationManifestTests
{
    private static readonly byte[] ValidManifest = """
        {
          "format": "xregistry-publication/1",
          "scope": "urn:example:release",
          "capture": "assembled",
          "completeness": "offline-complete",
          "registry": {
            "reference": {
              "registry": {
                "binding": "http",
                "endpoint": "https://publisher.example.test"
              },
              "version": "/publications/team/objects/registry-capture/versions/content"
            },
            "digest": "sha256:d7e50157645e98260f0fa754e6940c59ab5b4f2d36e79b8fa3b08130b4e7a3e6",
            "size": 790
          },
          "documents": [
            {
              "viewVersion": "/sets/manual/documents/intro/versions/7",
              "originRegistry": "https://author.example.test/registry",
              "originVersion": "/sets/manual/documents/intro/versions/7",
              "base": "https://author.example.test/manual/intro.txt",
              "content": {
                "reference": {
                  "registry": {
                    "binding": "http",
                    "endpoint": "https://publisher.example.test"
                  },
                  "version": "/sets/manual/documents/intro/versions/7"
                },
                "digest": "sha256:0a3fdd7ff022bd6a263d031e640fd0bc074fa877ed320a367784067b7a1d78e1",
                "size": 36
              }
            }
          ],
          "extensions": {
            "urn:example:manifest-extension": {
              "reference": {
                "registry": {
                  "binding": "opcua",
                  "endpoint": "opc.tcp://ua.example.test:4840",
                  "parameters": {
                    "registryroot": "nsu=urn:example:publication;s=Registry"
                  }
                },
                "version": "/publications/team/objects/extension/versions/content"
              },
              "digest": "sha256:9c5cc111ee6c5070d3c3cf23f2b83af84a05a42ff39fc89b5926d795617a5d69",
              "size": 24
            }
          },
          "requiredExtensions": ["urn:example:manifest-extension"]
        }
        """u8.ToArray();

    [Test]
    [Arguments("demo:release%2fV1", true)]
    [Arguments("a:Release", true)]
    [Arguments(" urn:example:release ", false)]
    [Arguments("urn:example:%zz", false)]
    [Arguments("/relative/release", false)]
    public async Task ScopeRequiresAnAuthoredAbsoluteUriWithoutNormalizingIt(string scope, bool valid)
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["scope"] = scope;
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        if (valid)
        {
            await Assert.That(PublicationManifest.Parse(bytes).Scope).IsEqualTo(scope);
        }
        else
        {
            var failure = await Assert.That(() => PublicationManifest.Parse(bytes)).Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("invalid_uri");
            await Assert.That(failure.Path).IsEqualTo("/scope");
        }
    }

    [Test]
    public async Task CreateWritesAndValidatesDescriptorsAssociationsAndExtensions()
    {
        var source = PublicationManifest.Parse(ValidManifest);
        var created = PublicationManifest.Create(source.Scope, "assembled", source.Completeness,
            source.Registry, source.Documents, source.Registry, source.Extensions, source.RequiredExtensions);
        var repeated = PublicationManifest.Create(source.Scope, "assembled", source.Completeness,
            source.Registry, source.Documents, source.Registry, source.Extensions, source.RequiredExtensions);

        await Assert.That(created.Scope).IsEqualTo(source.Scope);
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(created.Registry, source.Registry)).IsTrue();
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(created.Parent!, source.Registry)).IsTrue();
        await Assert.That(created.Documents.Single().ViewVersion).IsEqualTo(source.Documents.Single().ViewVersion);
        await Assert.That(created.Documents.Single().OriginRegistry).IsEqualTo(source.Documents.Single().OriginRegistry);
        await Assert.That(created.Documents.Single().OriginVersion).IsEqualTo(source.Documents.Single().OriginVersion);
        await Assert.That(created.Documents.Single().Base).IsEqualTo(source.Documents.Single().Base);
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(
            created.Documents.Single().Content, source.Documents.Single().Content)).IsTrue();
        await Assert.That(created.Extensions.Count).IsEqualTo(source.Extensions.Count);
        foreach (var (uri, descriptor) in source.Extensions)
        {
            await Assert.That(PublicationReferenceComparer.DescriptorsEqual(created.Extensions[uri], descriptor)).IsTrue();
        }
        await Assert.That(created.RequiredExtensions).IsEquivalentTo(source.RequiredExtensions, StringComparer.Ordinal);
        await Assert.That(created.GetExactBytes().SequenceEqual(repeated.GetExactBytes())).IsTrue();
        await Assert.That(created.SnapshotId).IsEqualTo(Convert.ToHexString(
            SHA256.HashData(created.GetExactBytes())).ToLowerInvariant());
    }

    [Test]
    public async Task CreateRejectsInvalidAssociationsAndMissingRequiredExtensions()
    {
        var source = PublicationManifest.Parse(ValidManifest);
        var duplicate = await Assert.That(() => PublicationManifest.Create(source.Scope, source.Capture,
            source.Completeness, source.Registry, [source.Documents[0], source.Documents[0]]))
            .Throws<PublicationException>();
        await Assert.That(duplicate!.Code).IsEqualTo("duplicate_view_version");

        var missing = await Assert.That(() => PublicationManifest.Create(source.Scope, source.Capture,
            source.Completeness, source.Registry, source.Documents,
            requiredExtensions: ["urn:example:missing"])).Throws<PublicationException>();
        await Assert.That(missing!.Code).IsEqualTo("missing_required_extension");
    }

    [Test]
    [Arguments("version", "invalid_version_xid")]
    [Arguments("digest", "invalid_digest")]
    [Arguments("negative-size", "invalid_size")]
    [Arguments("unpinned-git", "unpinned_reference")]
    public async Task CreateRejectsMalformedDescriptors(string change, string expected)
    {
        var source = PublicationManifest.Parse(ValidManifest);
        var descriptor = source.Registry;
        descriptor = change switch
        {
            "version" => descriptor with
            {
                Reference = descriptor.Reference with { Version = "/publications/team/objects/item" }
            },
            "digest" => descriptor with { Digest = "sha256:INVALID" },
            "negative-size" => descriptor with { Size = -1 },
            _ => descriptor with
            {
                Reference = descriptor.Reference with
                {
                    Registry = new("git", "https://publisher.example.test/repository.git",
                        new Dictionary<string, string>(StringComparer.Ordinal))
                }
            }
        };
        var failure = await Assert.That(() => PublicationManifest.Create(
            source.Scope, source.Capture, source.Completeness, descriptor, source.Documents))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task CreateOwnsItsInputsAndOrdersDescriptorMapsDeterministically()
    {
        var source = PublicationManifest.Parse(ValidManifest);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["revision"] = new string('a', 40),
            ["path"] = "xregistry"
        };
        var access = new PublicationRegistryAccess("git", "https://publisher.example.test/repository.git", parameters);
        var registry = source.Registry with { Reference = source.Registry.Reference with { Registry = access } };
        var documents = source.Documents.ToList();
        var extensions = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal)
        {
            ["urn:example:z"] = source.Registry,
            ["urn:example:a"] = source.Documents[0].Content
        };
        var ordered = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal)
        {
            ["urn:example:a"] = source.Documents[0].Content,
            ["urn:example:z"] = source.Registry
        };
        var created = PublicationManifest.Create(source.Scope, source.Capture, source.Completeness,
            registry, documents, extensions: extensions, requiredExtensions: ["urn:example:a"]);
        var same = PublicationManifest.Create(source.Scope, source.Capture, source.Completeness,
            registry, documents, extensions: ordered, requiredExtensions: ["urn:example:a"]);
        var bytes = created.GetExactBytes();

        await Assert.That(bytes.SequenceEqual(same.GetExactBytes())).IsTrue();
        parameters["revision"] = new string('b', 40);
        documents.Clear();
        extensions.Clear();
        bytes[0] = 0;
        await Assert.That(created.Registry.Reference.Registry.Parameters["revision"]).IsEqualTo(new string('a', 40));
        await Assert.That(created.Documents.Count).IsEqualTo(1);
        await Assert.That(created.Extensions.Count).IsEqualTo(2);
        await Assert.That(created.GetExactBytes()[0]).IsEqualTo((byte)'{');
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task CreateEnforcesTheInclusiveEncodedManifestLimit(int difference)
    {
        var source = PublicationManifest.Parse(ValidManifest);
        var baseline = PublicationManifest.Create(source.Scope, source.Capture, source.Completeness,
            source.Registry, source.Documents);
        var limits = new RegistryJsonLimits { MaxBytes = baseline.GetExactBytes().Length + difference };
        if (difference < 0)
        {
            var failure = await Assert.That(() => PublicationManifest.Create(source.Scope, source.Capture,
                source.Completeness, source.Registry, source.Documents, limits: limits)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("byte_limit");
        }
        else
        {
            var created = PublicationManifest.Create(source.Scope, source.Capture, source.Completeness,
                source.Registry, source.Documents, limits: limits);
            await Assert.That(created.GetExactBytes().SequenceEqual(baseline.GetExactBytes())).IsTrue();
        }
    }

    [Test]
    [Arguments("790.0", "790")]
    [Arguments("79e1", "790")]
    [Arguments("7900e-1", "790")]
    [Arguments("7.90e2", "790")]
    [Arguments("-0", "0")]
    [Arguments("-0.000e999", "0")]
    [Arguments("9007199254740993e0", "9007199254740993")]
    [Arguments("340282366920938463463374607431768211456.0", "340282366920938463463374607431768211456")]
    public async Task DescriptorSizesUseExactUnsignedIntegerValuesWithoutRewritingManifestBytes(
        string token, string expected)
    {
        var bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("\"size\": 790", "\"size\": " + token, StringComparison.Ordinal));

        var manifest = PublicationManifest.Parse(bytes);

        await Assert.That(manifest.Registry.Size).IsEqualTo(BigInteger.Parse(expected, CultureInfo.InvariantCulture));
        await Assert.That(manifest.GetExactBytes().SequenceEqual(bytes)).IsTrue();
        await Assert.That(manifest.SnapshotId)
            .IsEqualTo(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    [Test]
    [Arguments("-1")]
    [Arguments("-0.1")]
    [Arguments("790.01")]
    [Arguments("7901e-1")]
    [Arguments("\"790\"")]
    [Arguments("null")]
    [Arguments("true")]
    [Arguments("[]")]
    [Arguments("{}")]
    public async Task DescriptorSizesRejectNegativeFractionalAndNonNumericValues(string token)
    {
        var bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("\"size\": 790", "\"size\": " + token, StringComparison.Ordinal));

        var error = await Assert.That(() => PublicationManifest.Parse(bytes))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid byte size.");

        await Assert.That(error.Code).IsEqualTo("invalid_size");
        await Assert.That(error.Path).IsEqualTo("/size");
    }

    [Test]
    public async Task ManifestDescriptorNumbersHonorCallerLimitsAtEveryDescriptorLocation()
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["registry"]!["size"] = JsonNode.Parse("1e10001");
        json["parent"] = json["registry"]!.DeepClone();
        json["documents"]![0]!["content"]!["size"] = JsonNode.Parse("1e10001");
        json["extensions"]!["urn:example:manifest-extension"]!["size"] = JsonNode.Parse("1e10001");
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());

        var error = await Assert.That(() => PublicationManifest.Parse(bytes))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected numeric limit rejection.");
        await Assert.That(error.Diagnostic.Code).IsEqualTo("number_limit");

        var limits = new RegistryJsonLimits { MaxNumberExponent = 10001 };
        var manifest = PublicationManifest.Parse(bytes, limits);
        var expected = BigInteger.Pow(10, 10001);
        await Assert.That(manifest.Registry.Size).IsEqualTo(expected);
        await Assert.That(manifest.Parent!.Size).IsEqualTo(expected);
        await Assert.That(manifest.Documents[0].Content.Size).IsEqualTo(expected);
        await Assert.That(manifest.Extensions["urn:example:manifest-extension"].Size).IsEqualTo(expected);
        await Assert.That(manifest.GetExactBytes().SequenceEqual(bytes)).IsTrue();

        var descriptor = PublicationByteDescriptor.Parse(RegistryJson.Parse(
            json["registry"]!.ToJsonString(), limits).RootElement, limits);
        await Assert.That(descriptor.Size).IsEqualTo(expected);
    }

    [Test]
    [Arguments("registry")]
    [Arguments("document")]
    [Arguments("extension")]
    public async Task ChangingACapturedGraphDescriptorChangesTheSnapshotId(string descriptor)
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        var original = PublicationManifest.Parse(Encoding.UTF8.GetBytes(json.ToJsonString()));
        var changed = descriptor switch
        {
            "registry" => json["registry"]!,
            "document" => json["documents"]![0]!["content"]!,
            "extension" => json["extensions"]!["urn:example:manifest-extension"]!,
            _ => throw new ArgumentOutOfRangeException(nameof(descriptor))
        };
        changed["digest"] = "sha256:" + new string('f', 64);
        var next = PublicationManifest.Parse(Encoding.UTF8.GetBytes(json.ToJsonString()));
        await Assert.That(next.SnapshotId).IsNotEqualTo(original.SnapshotId);
    }

    [Test]
    public async Task RebindingAnExactDocumentChangesSnapshotIdentityWithoutChangingItsContentPin()
    {
        var original = PublicationManifest.Parse(ValidManifest);
        var association = original.Documents.Single();
        var selected = association.Content.Reference;
        var ua = new PublicationRegistryAccess("opcua", "opc.tcp://ua.example.test:4840",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["registryroot"] = "nsu=urn:example:publication;s=Registry"
            });
        var rebound = association with { Content = association.Content with { Reference = selected with { Registry = ua } } };
        var http = PublicationManifest.Create(original.Scope, original.Capture, original.Completeness,
            original.Registry, [association], original.Parent, original.Extensions, original.RequiredExtensions);
        var opcUa = PublicationManifest.Create(original.Scope, original.Capture, original.Completeness,
            original.Registry, [rebound], original.Parent, original.Extensions, original.RequiredExtensions);

        var alternate = opcUa.Documents.Single();
        await Assert.That(alternate.ViewVersion).IsEqualTo(association.ViewVersion);
        await Assert.That(alternate.Content.Digest).IsEqualTo(association.Content.Digest);
        await Assert.That(alternate.Content.Size).IsEqualTo(association.Content.Size);
        await Assert.That(alternate.Content.Reference.Version).IsEqualTo(selected.Version);
        await Assert.That(PublicationReferenceComparer.ReferencesEqual(alternate.Content.Reference, selected)).IsFalse();
        await Assert.That(http.SnapshotId).IsNotEqualTo(opcUa.SnapshotId);
        await Assert.That(http.Documents.Single().Content.Reference.Registry.Binding).IsEqualTo("http");
        await Assert.That(alternate.Content.Reference.Registry.Binding).IsEqualTo("opcua");
    }

    [Test]
    public async Task ManifestRetainsParentReferenceToAnotherRegistry()
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["parent"] = new JsonObject
        {
            ["reference"] = new JsonObject
            {
                ["registry"] = new JsonObject
                {
                    ["binding"] = "http",
                    ["endpoint"] = "https://origin.example.test"
                },
                ["version"] = "/publications/team/snapshots/parent/versions/manifest"
            },
            ["digest"] = "sha256:" + new string('b', 64),
            ["size"] = 37
        };
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());

        var manifest = PublicationManifest.Parse(bytes);

        await Assert.That(manifest.Parent!.Reference.Registry.Endpoint).IsEqualTo("https://origin.example.test");
        await Assert.That(manifest.Parent.Reference.Version)
            .IsEqualTo("/publications/team/snapshots/parent/versions/manifest");
        await Assert.That(manifest.Parent.Digest).IsEqualTo("sha256:" + new string('b', 64));
        await Assert.That(manifest.Parent.Size).IsEqualTo(37);
        await Assert.That(manifest.GetExactBytes().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("/reference")]
    [Arguments("/digest")]
    [Arguments("/size")]
    [Arguments("/reference/registry")]
    [Arguments("/reference/version")]
    [Arguments("/reference/registry/binding")]
    [Arguments("/reference/registry/endpoint")]
    public async Task DescriptorsRejectMissingRequiredMembersInsteadOfSubstitutingDefaults(string path)
    {
        var descriptor = JsonNode.Parse(ValidManifest)!["registry"]!.DeepClone();
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var parent = descriptor;
        foreach (var segment in segments[..^1])
        {
            parent = parent[segment]!;
        }
        parent.AsObject().Remove(segments[^1]);
        using var document = JsonDocument.Parse(descriptor.ToJsonString());

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing descriptor field.");

        await Assert.That(error.Code).IsEqualTo("missing_property");
        await Assert.That(error.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("""{"binding":"http","endpoint":"https://publisher.example.test","priority":0}""",
        "unknown_property", "/reference/registry/priority")]
    [Arguments("""[{"binding":"http","endpoint":"https://publisher.example.test"}]""",
        "expected_object", "/reference/registry")]
    public async Task DescriptorRegistryRequiresOneSelectedAccessWithoutAdvertisementPriority(
        string registry, string code, string path)
    {
        var descriptor = JsonNode.Parse(ValidManifest)!["registry"]!.DeepClone();
        descriptor["reference"]!["registry"] = JsonNode.Parse(registry);
        using var document = JsonDocument.Parse(descriptor.ToJsonString());

        var failure = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo(code);
        await Assert.That(failure.Path).IsEqualTo(path);
    }

    [Test]
    public async Task DescriptorsRejectUrlOnlyObjectsRatherThanInventingVersionReferences()
    {
        using var document = JsonDocument.Parse("""{"url":"https://publisher.example.test/document"}""");

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected URL-only descriptor rejection.");

        await Assert.That(error.Code).IsEqualTo("unknown_property");
        await Assert.That(error.Path).IsEqualTo("/url");
    }

    [Test]
    [Arguments("sha256:", 63, 'a')]
    [Arguments("sha256:", 65, 'a')]
    [Arguments("sha256:", 64, 'A')]
    [Arguments("sha256:", 64, 'g')]
    [Arguments("SHA256:", 64, 'a')]
    [Arguments("sha512:", 64, 'a')]
    public async Task DescriptorDigestsRejectWrongLengthCaseAlphabetAndAlgorithm(string prefix, int count, char digit)
    {
        var descriptor = JsonNode.Parse(ValidManifest)!["registry"]!.DeepClone();
        descriptor["digest"] = prefix + new string(digit, count);
        using var document = JsonDocument.Parse(descriptor.ToJsonString());

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected noncanonical digest rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_digest");
        await Assert.That(error.Path).IsEqualTo("/digest");
    }

    [Test]
    [Arguments("git", null)]
    [Arguments("git", "")]
    [Arguments("git", "main")]
    [Arguments("git", "refs/heads/main")]
    [Arguments("git", "refs/tags/release-1")]
    [Arguments("git", "HEAD~1")]
    [Arguments("oci", null)]
    [Arguments("oci", "")]
    [Arguments("oci", "latest")]
    [Arguments("file", null)]
    [Arguments("file", "")]
    [Arguments("file", "release-1")]
    public async Task PublicationReferencesRejectMutableOrMissingCaptureSelectors(string binding, string? selector)
    {
        var descriptor = CaptureDescriptor(binding, selector);
        using var document = JsonDocument.Parse(descriptor.ToJsonString());

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unpinned publication reference.");

        await Assert.That(error.Code).IsEqualTo("unpinned_reference");
        await Assert.That(error.Path).IsEqualTo(
            "/reference/registry/parameters/" + (binding == "git" ? "revision" : "reference"));
    }

    [Test]
    [Arguments(39, 'a')]
    [Arguments(41, 'a')]
    [Arguments(63, 'a')]
    [Arguments(65, 'a')]
    [Arguments(40, 'g')]
    [Arguments(64, 'g')]
    public async Task PublicationGitPinsRejectIncompleteAndNonHexadecimalObjectIds(int length, char digit)
    {
        using var document = JsonDocument.Parse(CaptureDescriptor("git", new string(digit, length)).ToJsonString());

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid Git object ID.");

        await Assert.That(error.Code).IsEqualTo("unpinned_reference");
        await Assert.That(error.Path).IsEqualTo("/reference/registry/parameters/revision");
    }

    [Test]
    [Arguments(40, 'a')]
    [Arguments(40, 'A')]
    [Arguments(64, 'a')]
    [Arguments(64, 'A')]
    public async Task PublicationGitPinsRetainCompleteSha1AndSha256ObjectIds(int length, char digit)
    {
        var selector = new string(digit, length);
        using var document = JsonDocument.Parse(CaptureDescriptor("git", selector).ToJsonString());

        var descriptor = PublicationByteDescriptor.Parse(document.RootElement);

        await Assert.That(descriptor.Reference.Registry.Parameters["revision"]).IsEqualTo(selector);
    }

    [Test]
    [Arguments("oci")]
    [Arguments("file")]
    public async Task PublicationOciPinsRequireTheBindingsCanonicalSha256Digest(string binding)
    {
        var selector = "sha256:" + new string('a', 64);
        using var valid = JsonDocument.Parse(CaptureDescriptor(binding, selector).ToJsonString());
        var parsed = PublicationByteDescriptor.Parse(valid.RootElement);
        await Assert.That(parsed.Reference.Registry.Parameters["reference"]).IsEqualTo(selector);

        foreach (var invalid in new[]
        {
            "sha256:" + new string('a', 63), "sha256:" + new string('a', 65),
            "sha256:" + new string('A', 64), "sha256:" + new string('g', 64),
            "SHA256:" + new string('a', 64), "sha512:" + new string('a', 64)
        })
        {
            using var document = JsonDocument.Parse(CaptureDescriptor(binding, invalid).ToJsonString());
            var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid OCI digest pin.");
            await Assert.That(error.Code).IsEqualTo("unpinned_reference");
            await Assert.That(error.Path).IsEqualTo("/reference/registry/parameters/reference");
        }
    }

    [Test]
    public async Task PublicationPinRulesDoNotInventSelectorsForDocumentTreesOrUnknownBindings()
    {
        var tree = CaptureDescriptor("file", null);
        tree["reference"]!["registry"]!["parameters"]!["layout"] = "document-tree";
        using var treeDocument = JsonDocument.Parse(tree.ToJsonString());
        var treeDescriptor = PublicationByteDescriptor.Parse(treeDocument.RootElement);
        await Assert.That(treeDescriptor.Reference.Registry.Parameters.ContainsKey("reference")).IsFalse();

        var extension = CaptureDescriptor("git", "vendor-selection");
        extension["reference"]!["registry"]!["binding"] = "vendor";
        using var extensionDocument = JsonDocument.Parse(extension.ToJsonString());
        var extensionDescriptor = PublicationByteDescriptor.Parse(extensionDocument.RootElement);
        await Assert.That(extensionDescriptor.Reference.Registry.Binding).IsEqualTo("vendor");
        await Assert.That(extensionDescriptor.Reference.Registry.Parameters["revision"]).IsEqualTo("vendor-selection");
    }

    [Test]
    [Arguments("http")]
    [Arguments("git")]
    [Arguments("oci")]
    [Arguments("file")]
    [Arguments("opcua")]
    public async Task ParsedSelectedBindingsRejectUnknownParametersEvenWithoutAcquisition(string binding)
    {
        var json = CaptureDescriptor(binding, binding == "git" ? new string('a', 40) : "sha256:" + new string('a', 64));
        if (binding is "http" or "opcua")
        {
            json["reference"]!["registry"]!["parameters"] = new JsonObject();
            json["reference"]!["registry"]!["endpoint"] = binding == "http"
                ? "https://publisher.example.test" : "opc.tcp://ua.example.test:4840";
            if (binding == "opcua")
            {
                json["reference"]!["registry"]!["parameters"]!["registryroot"] = "i=85";
            }
        }
        json["reference"]!["registry"]!["parameters"]!["unexpected"] = "value";
        using var document = JsonDocument.Parse(json.ToJsonString());

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected selected parameter rejection.");

        await Assert.That(error.Code).IsEqualTo("unsupported_operation");
        await Assert.That(error.Path).IsEqualTo("/reference/registry/parameters/unexpected");
    }

    [Test]
    [Arguments("http", "ftp://publisher.example.test", "", "", "/endpoint")]
    [Arguments("http", "https://publisher.example.test?tenant=blue", "", "", "/endpoint")]
    [Arguments("git", "http://git.example.test/captures.git", "", "", "/endpoint")]
    [Arguments("git", "https://git.example.test/captures.git", "path", "../escape", "/parameters/path")]
    [Arguments("oci", "oci://registry.example.test/Captures", "", "", "/endpoint")]
    [Arguments("file", "https://publisher.example.test/captured", "layout", "oci-layout", "/endpoint")]
    [Arguments("file", "file:///D:/captured", "layout", "unknown", "/parameters/layout")]
    [Arguments("file", "file:///D:/captured", "layout", "document-tree", "/parameters/reference")]
    [Arguments("opcua", "opc.tcp://ua.example.test:4840?state=1", "", "", "/endpoint")]
    [Arguments("opcua", "opc.tcp:registry.example.test", "", "", "/endpoint")]
    public async Task ParsedSelectedBindingsApplyTheSameEndpointAndValueRulesAsAcquisition(
        string binding, string endpoint, string parameter, string value, string errorPath)
    {
        var json = CaptureDescriptor(binding, binding == "git" ? new string('a', 40) : "sha256:" + new string('a', 64));
        var access = json["reference"]!["registry"]!;
        access["endpoint"] = endpoint;
        if (binding == "http")
        {
            access["parameters"] = new JsonObject();
        }
        else if (binding == "opcua")
        {
            access["parameters"] = new JsonObject { ["registryroot"] = "i=85" };
        }

        if (parameter.Length != 0)
        {
            access["parameters"]![parameter] = value;
        }
        using var document = JsonDocument.Parse(json.ToJsonString());

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected selected syntax rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_binding");
        await Assert.That(error.Path).IsEqualTo("/reference/registry" + errorPath);
    }

    [Test]
    public async Task ParsedMqttReferenceRetainsBrokerAndConcreteRequestTopic()
    {
        var json = CaptureDescriptor("http", null);
        var access = json["reference"]!["registry"]!;
        access["binding"] = "mqtt";
        access["endpoint"] = "mqtts://broker.example.test:8883";
        access["parameters"] = new JsonObject { ["requesttopic"] = "publications/Team/read" };
        using var document = JsonDocument.Parse(json.ToJsonString());

        var reference = PublicationByteDescriptor.Parse(document.RootElement).Reference;
        await Assert.That(reference.Registry.Endpoint).IsEqualTo("mqtts://broker.example.test:8883");
        await Assert.That(reference.Registry.Parameters["requesttopic"]).IsEqualTo("publications/Team/read");
    }

    [Test]
    public async Task ParsedOpcUaReferenceRequiresRegistryRoot()
    {
        var json = CaptureDescriptor("git", new string('a', 40));
        var access = json["reference"]!["registry"]!;
        access["binding"] = "opcua";
        access["endpoint"] = "opc.tcp://ua.example.test:4840";
        access["parameters"] = new JsonObject();
        using var document = JsonDocument.Parse(json.ToJsonString());

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing OPC UA root rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_binding");
        await Assert.That(error.Path).IsEqualTo("/reference/registry/parameters/registryroot");
    }

    [Test]
    [Arguments("registryroot", "")]
    [Arguments("registryroot", "ns=2;i=85")]
    [Arguments("registryroot", "i=0")]
    [Arguments("applicationuri", "not a URI")]
    [Arguments("applicationuri", "https://@example.test/app")]
    [Arguments("transportprofileuri", "not a URI")]
    [Arguments("transportprofileuri", "https://example.test/%zz")]
    public async Task ParsedOpcUaReferencesValidateRequiredRootAndOptionalUriParameters(
        string parameter, string value)
    {
        var json = CaptureDescriptor("git", new string('a', 40));
        var access = json["reference"]!["registry"]!;
        access["binding"] = "opcua";
        access["endpoint"] = "opc.tcp://ua.example.test:4840";
        access["parameters"] = new JsonObject
        {
            ["registryroot"] = "i=85"
        };
        access["parameters"]![parameter] = value;
        using var document = JsonDocument.Parse(json.ToJsonString());

        var error = await Assert.That(() => PublicationByteDescriptor.Parse(document.RootElement))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected OPC UA parameter rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_binding");
        await Assert.That(error.Path).IsEqualTo("/reference/registry/parameters/" + parameter);
    }

    private static JsonNode CaptureDescriptor(string binding, string? selector)
    {
        var descriptor = JsonNode.Parse(ValidManifest)!["registry"]!.DeepClone();
        var access = descriptor["reference"]!["registry"]!;
        access["binding"] = binding;
        access["endpoint"] = binding switch
        {
            "git" => "https://git.example.test/captures.git",
            "oci" => "oci://registry.example.test/captures",
            _ => "file:///D:/captured"
        };
        var parameters = new JsonObject();
        if (binding == "file")
        {
            parameters["layout"] = "oci-layout";
        }
        if (selector is not null)
        {
            parameters[binding == "git" ? "revision" : "reference"] = selector;
        }
        access["parameters"] = parameters;
        return descriptor;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SourceSnapshotCaptureRejectsAbsentOrEmptyMandatoryProvenance(bool emptyArray)
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["capture"] = "source-snapshot";
        if (emptyArray)
        {
            json["requiredExtensions"] = new JsonArray();
        }
        else
        {
            json.Remove("requiredExtensions");
        }
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());

        var error = await Assert.That(() => PublicationManifest.Parse(bytes))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing capture provenance.");

        await Assert.That(error.Code).IsEqualTo("missing_capture_provenance");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions");
    }

    [Test]
    [Arguments("assembled")]
    [Arguments("live-observation")]
    [Arguments("source-snapshot")]
    public async Task CaptureClassesPreserveIncludedMandatoryExtensionsWithoutInventingTheirVocabulary(string capture)
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["capture"] = capture;
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());

        var manifest = PublicationManifest.Parse(bytes);

        await Assert.That(manifest.Capture).IsEqualTo(capture);
        await Assert.That(manifest.RequiredExtensions.SequenceEqual(["urn:example:manifest-extension"])).IsTrue();
        await Assert.That(manifest.Extensions.ContainsKey(manifest.RequiredExtensions[0])).IsTrue();
        await Assert.That(manifest.GetExactBytes().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("assembled")]
    [Arguments("live-observation")]
    public async Task NonAtomicCaptureClassesDoNotRequireAnInventedProvenanceExtension(string capture)
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["capture"] = capture;
        json.Remove("parent");
        json.Remove("requiredExtensions");
        json.Remove("extensions");

        var manifest = PublicationManifest.Parse(Encoding.UTF8.GetBytes(json.ToJsonString()));

        await Assert.That(manifest.Capture).IsEqualTo(capture);
        await Assert.That(manifest.Parent).IsNull();
        await Assert.That(manifest.RequiredExtensions.Count).IsZero();
        await Assert.That(manifest.Extensions.Count).IsZero();
    }

    [Test]
    public async Task ParsesManifestAndRetainsItsExactBytes()
    {
        var manifest = PublicationManifest.Parse(ValidManifest);

        await Assert.That(manifest.Scope).IsEqualTo("urn:example:release");
        await Assert.That(manifest.Capture).IsEqualTo("assembled");
        await Assert.That(manifest.Completeness).IsEqualTo("offline-complete");
        await Assert.That(manifest.Documents.Count).IsEqualTo(1);
        await Assert.That(manifest.Documents[0].ViewVersion).IsEqualTo("/sets/manual/documents/intro/versions/7");
        await Assert.That(manifest.Documents[0].OriginRegistry).IsEqualTo("https://author.example.test/registry");
        await Assert.That(manifest.Documents[0].OriginVersion).IsEqualTo("/sets/manual/documents/intro/versions/7");
        await Assert.That(manifest.Documents[0].Base).IsEqualTo("https://author.example.test/manual/intro.txt");
        await Assert.That(manifest.Documents[0].Content.Reference.Registry.Binding).IsEqualTo("http");
        await Assert.That(manifest.Extensions["urn:example:manifest-extension"].Reference.Registry.Binding).IsEqualTo("opcua");
        await Assert.That(manifest.RequiredExtensions.SequenceEqual(["urn:example:manifest-extension"])).IsTrue();
        await Assert.That(manifest.GetExactBytes().SequenceEqual(ValidManifest)).IsTrue();
        await Assert.That(manifest.SnapshotId).IsEqualTo(Convert.ToHexString(SHA256.HashData(ValidManifest)).ToLowerInvariant());

        var returned = manifest.GetExactBytes();
        returned[0] = (byte)'[';
        await Assert.That(manifest.GetExactBytes().SequenceEqual(ValidManifest)).IsTrue();

        var withTrailingWhitespace = new byte[ValidManifest.Length + 1];
        ValidManifest.CopyTo(withTrailingWhitespace, 0);
        withTrailingWhitespace[^1] = (byte)'\n';
        var equivalentJson = PublicationManifest.Parse(withTrailingWhitespace);
        await Assert.That(equivalentJson.Scope).IsEqualTo(manifest.Scope);
        await Assert.That(equivalentJson.SnapshotId).IsNotEqualTo(manifest.SnapshotId);
        await Assert.That(equivalentJson.GetExactBytes().SequenceEqual(withTrailingWhitespace)).IsTrue();
    }

    [Test]
    public async Task OversizedManifestIsRejectedWithoutCopyingItsInput()
    {
        var limits = new RegistryJsonLimits { MaxBytes = ValidManifest.Length };
        var oversized = new byte[1024 * 1024];
        ValidManifest.CopyTo(oversized, 0);
        Array.Fill(oversized, (byte)' ', ValidManifest.Length, oversized.Length - ValidManifest.Length);
        var before = GC.GetAllocatedBytesForCurrentThread();
        RegistryException? rejection = null;
        try { PublicationManifest.Parse(oversized, limits); }
        catch (RegistryException exception) { rejection = exception; }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(rejection?.Diagnostic.Code).IsEqualTo("byte_limit");
        await Assert.That(allocated).IsLessThan(oversized.Length / 2L);
    }

    [Test]
    [Arguments("exact", true)]
    [Arguments("encoded-snapshot", true)]
    [Arguments("encoded-version", true)]
    [Arguments("uppercase-snapshot", false)]
    [Arguments("uppercase-version", false)]
    [Arguments("details", false)]
    [Arguments("group", false)]
    public async Task SnapshotValidationRequiresLowercaseDigestAndExactManifestVersion(string variation, bool valid)
    {
        var manifest = PublicationManifest.Parse(ValidManifest);
        var id = manifest.SnapshotId;
        var encodedFirst = "%" + ((int)id[0]).ToString("X2", CultureInfo.InvariantCulture) + id[1..];
        var snapshotId = variation switch
        {
            "encoded-snapshot" => encodedFirst,
            "uppercase-snapshot" => id.ToUpperInvariant(),
            _ => id
        };
        var versionId = variation switch
        {
            "encoded-version" => "%6danifest",
            "uppercase-version" => "Manifest",
            _ => "manifest"
        };
        var version = $"/publications/team/snapshots/{snapshotId}/versions/{versionId}" +
            (variation == "details" ? "$details" : "");
        if (variation == "group") { version = "/publications/team"; }
        var descriptor = new PublicationByteDescriptor(new(manifest.Registry.Reference.Registry, version),
            "sha256:" + id, ValidManifest.Length);
        await Assert.That(id.Any(static character => character is >= 'a' and <= 'f')).IsTrue();

        if (!valid)
        {
            var error = await Assert.That(() => manifest.ValidateSnapshotDescriptor(descriptor))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected snapshot identity rejection.");
            await Assert.That(error.Code).IsEqualTo("snapshot_identity_mismatch");
        }
        else
        {
            manifest.ValidateSnapshotDescriptor(descriptor);
        }
        await Assert.That(manifest.SnapshotId)
            .IsEqualTo(Convert.ToHexString(SHA256.HashData(ValidManifest)).ToLowerInvariant());
        await Assert.That(manifest.GetExactBytes().SequenceEqual(ValidManifest)).IsTrue();
    }

    [Test]
    [Arguments("registry", "/reference/version")]
    [Arguments("view", "/documents/0/viewVersion")]
    [Arguments("origin", "/documents/0/originVersion")]
    [Arguments("content", "/reference/version")]
    [Arguments("extension", "/reference/version")]
    public async Task ManifestRejectsDetailsRequestPathsAsVersionReferences(string location, string expectedPath)
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        var reference = location switch
        {
            "registry" => json["registry"]!["reference"]!,
            "view" or "origin" => json["documents"]![0]!,
            "content" => json["documents"]![0]!["content"]!["reference"]!,
            _ => json["extensions"]!["urn:example:manifest-extension"]!["reference"]!
        };
        var property = location switch
        {
            "view" => "viewVersion",
            "origin" => "originVersion",
            _ => "version"
        };
        reference[property] = reference[property]!.GetValue<string>() + "$details";

        var error = await Assert.That(() => PublicationManifest.Parse(Encoding.UTF8.GetBytes(json.ToJsonString())))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected entity XID rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_version_xid");
        await Assert.That(error.Path).IsEqualTo(expectedPath);
    }

    [Test]
    [Arguments("/relative")]
    [Arguments("D:\\captured")]
    [Arguments("https://publisher.example.test/a b")]
    public async Task ParsedPublicationEndpointsRejectPlatformPathsAndMalformedUriSpellings(string endpoint)
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["registry"]!["reference"]!["registry"]!["endpoint"] = endpoint;

        var error = await Assert.That(() => PublicationManifest.Parse(Encoding.UTF8.GetBytes(json.ToJsonString())))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected endpoint syntax rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_uri");
        await Assert.That(error.Path).IsEqualTo("/reference/registry/endpoint");
    }

    [Test]
    [Arguments("https://@publisher.example.test", "credentialed_endpoint")]
    [Arguments("file://@localhost/captured", "invalid_uri")]
    public async Task ParsedPublicationEndpointsDoNotNormalizeEmptyUserInformationAway(
        string endpoint, string expectedCode)
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["registry"]!["reference"]!["registry"]!["endpoint"] = endpoint;

        var error = await Assert.That(() => PublicationManifest.Parse(Encoding.UTF8.GetBytes(json.ToJsonString())))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected user-information rejection.");

        await Assert.That(error.Code).IsEqualTo(expectedCode);
        await Assert.That(error.Path).IsEqualTo("/reference/registry/endpoint");
    }

    [Test]
    public async Task RejectsSelfDigestRatherThanMakingManifestIdentityRecursive()
    {
        var json = JsonNode.Parse(ValidManifest)!.AsObject();
        json["digest"] = "sha256:" + new string('a', 64);
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());

        var error = await Assert.That(() => PublicationManifest.Parse(bytes))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected self-digest rejection.");

        await Assert.That(error.Code).IsEqualTo("unknown_property");
        await Assert.That(error.Path).IsEqualTo("/digest");
    }

    [Test]
    public async Task RejectsWrongFormatAndUnknownProperties()
    {
        var wrongFormat = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("xregistry-publication/1", "xregistry-publication/2", StringComparison.Ordinal));
        var wrongFormatError = await Assert.That(() => PublicationManifest.Parse(wrongFormat))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected format rejection.");
        await Assert.That(wrongFormatError.Code).IsEqualTo("invalid_string");
        await Assert.That(wrongFormatError.Path).IsEqualTo("/format");

        var unknown = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("\"capture\": \"assembled\",", "\"capture\": \"assembled\", \"unexpected\": true,", StringComparison.Ordinal));
        var unknownError = await Assert.That(() => PublicationManifest.Parse(unknown))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unknown property rejection.");
        await Assert.That(unknownError.Code).IsEqualTo("unknown_property");
    }

    [Test]
    [Arguments("/sets/manual/documents/intro")]
    [Arguments("ns=2;i=17")]
    [Arguments("nsu=urn:example:registry;s=/sets/manual/documents/intro/versions/7")]
    public async Task RejectsInvalidVersionXidsAndNonCanonicalDigests(string version)
    {
        var invalidVersion = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("/sets/manual/documents/intro/versions/7", version, StringComparison.Ordinal));
        var versionError = await Assert.That(() => PublicationManifest.Parse(invalidVersion))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected Version XID rejection.");
        await Assert.That(versionError.Code).IsEqualTo("invalid_version_xid");

        var invalidDigest = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("sha256:d7e501", "sha256:D7E501", StringComparison.Ordinal));
        var digestError = await Assert.That(() => PublicationManifest.Parse(invalidDigest))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected digest rejection.");
        await Assert.That(digestError.Code).IsEqualTo("invalid_digest");
    }

    [Test]
    public async Task RejectsDuplicateRequiredExtensionsAndNonIntegerSizes()
    {
        var duplicateExtension = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("[\"urn:example:manifest-extension\"]",
                "[\"urn:example:manifest-extension\", \"urn:example:manifest-extension\"]", StringComparison.Ordinal));
        var duplicateError = await Assert.That(() => PublicationManifest.Parse(duplicateExtension))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected duplicate extension rejection.");
        await Assert.That(duplicateError.Code).IsEqualTo("duplicate_required_extension");

        var nonIntegerSize = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("\"size\": 790", "\"size\": 790.5", StringComparison.Ordinal));
        var sizeError = await Assert.That(() => PublicationManifest.Parse(nonIntegerSize))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected byte size rejection.");
        await Assert.That(sizeError.Code).IsEqualTo("invalid_size");
    }

    [Test]
    public async Task RejectsCredentialedBindingsAndMissingRequiredExtensions()
    {
        var credentialedEndpoint = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ValidManifest)
            .Replace("https://publisher.example.test", "https://user:secret@publisher.example.test", StringComparison.Ordinal));
        var endpointError = await Assert.That(() => PublicationManifest.Parse(credentialedEndpoint))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected credentialed endpoint rejection.");
        await Assert.That(endpointError.Code).IsEqualTo("credentialed_endpoint");

        var missingExtension = JsonNode.Parse(ValidManifest)!.AsObject();
        missingExtension.Remove("extensions");
        var missingError = await Assert.That(() => PublicationManifest.Parse(Encoding.UTF8.GetBytes(missingExtension.ToJsonString())))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing required extension rejection.");
        await Assert.That(missingError.Code).IsEqualTo("missing_required_extension");
    }

    [Test]
    [Arguments("/sets/manual/documents/intro/versions/7", "/sets/MANUAL/documents/INTRO/versions/7")]
    [Arguments("/sets/manual/documents/intro/versions/7", "/sets/MANUAL/documents/intro/versions/7")]
    [Arguments("/sets/manual/documents/intro/versions/7", "/sets/manual/documents/INTRO/versions/7")]
    [Arguments("/sets/manual/documents/intro/versions/7", "/sets/%4danual/documents/intro/versions/7")]
    [Arguments("/sets/manual/documents/intro/versions/7", "/sets/manual/documents/%49ntro/versions/7")]
    [Arguments("/sets/manual/documents/intro/versions/7", "/sets/manual/documents/intro/versions/%37")]
    [Arguments("/sets/manual/documents/intro/versions/A", "/sets/manual/documents/intro/versions/a")]
    [Arguments("/sets/manual/documents/intro/versions/A", "/sets/manual/documents/intro/versions/%61")]
    [Arguments("/sets/manual/documents/intro/versions/A", "/sets/manual/documents/intro/versions/%41")]
    public async Task EnforcesCaseInsensitiveViewVersionUniqueness(string first, string repeated)
    {
        var duplicate = JsonNode.Parse(ValidManifest)!.AsObject();
        var duplicateDocuments = duplicate["documents"]!.AsArray();
        duplicateDocuments[0]!["viewVersion"] = first;
        var entityCollision = duplicateDocuments[0]!.DeepClone();
        entityCollision["viewVersion"] = repeated;
        duplicateDocuments.Add(entityCollision);
        var duplicateError = await Assert.That(() =>
                PublicationManifest.Parse(Encoding.UTF8.GetBytes(duplicate.ToJsonString())))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected entity identity collision.");
        await Assert.That(duplicateError.Code).IsEqualTo("duplicate_view_version");
        await Assert.That(duplicateError.Path).IsEqualTo("/documents/1/viewVersion");
    }

    [Test]
    public async Task AllowsDistinctVersionsAndEqualVersionIdsOnDifferentResources()
    {
        var distinctVersions = JsonNode.Parse(ValidManifest)!.AsObject();
        var distinctDocuments = distinctVersions["documents"]!.AsArray();
        var upperVersion = distinctDocuments[0]!.DeepClone();
        upperVersion["viewVersion"] = "/sets/MANUAL/documents/INTRO/versions/A";
        distinctDocuments.Add(upperVersion);
        var lowerVersion = distinctDocuments[0]!.DeepClone();
        lowerVersion["viewVersion"] = "/sets/manual/documents/other/versions/a";
        distinctDocuments.Add(lowerVersion);
        var parsed = PublicationManifest.Parse(Encoding.UTF8.GetBytes(distinctVersions.ToJsonString()));
        await Assert.That(parsed.Documents.Count).IsEqualTo(3);
        await Assert.That(parsed.Documents[1].ViewVersion).IsEqualTo("/sets/MANUAL/documents/INTRO/versions/A");
        await Assert.That(parsed.Documents[2].ViewVersion).IsEqualTo("/sets/manual/documents/other/versions/a");
    }

    [Test]
    [Arguments(0)]
    [Arguments(3072)]
    [Arguments(3073)]
    [Arguments(3074)]
    public async Task VerifiesCanonicalBase64AcrossDecodeBoundaries(int length)
    {
        var bytes = new byte[length];
        for (var index = 0; index < bytes.Length; index++) { bytes[index] = (byte)(index % 251); }
        var encoded = Convert.ToBase64String(bytes);
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var descriptor = new PublicationByteDescriptor(new(access, "/groups/main/resources/item/versions/v1"), digest, length);

        PublicationIntegrity.VerifyCanonicalBase64(encoded, descriptor, CancellationToken.None);
        if (length > 3072)
        {
            bytes[^1] ^= 1;
            var failure = await Assert.That(() => PublicationIntegrity.VerifyCanonicalBase64(
                Convert.ToBase64String(bytes), descriptor, CancellationToken.None)).Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("digest_mismatch");
        }
    }

    [Test]
    public async Task VerifiesExactUtf8AcrossASurrogatePairAtTheChunkBoundary()
    {
        var text = "\"" + new string('a', 1022) + "\U0001F642\u00e9\"";
        var bytes = Encoding.UTF8.GetBytes(text);
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var descriptor = new PublicationByteDescriptor(new(access, "/groups/main/resources/item/versions/v1"), digest, bytes.Length);

        PublicationIntegrity.VerifyUtf8Text(text, descriptor, CancellationToken.None);
        var wrongSize = await Assert.That(() => PublicationIntegrity.VerifyUtf8Text(text,
            descriptor with { Size = bytes.Length - 1 }, CancellationToken.None)).Throws<PublicationException>();
        await Assert.That(wrongSize!.Code).IsEqualTo("size_mismatch");
        var wrongDigest = await Assert.That(() => PublicationIntegrity.VerifyUtf8Text(
            text.Replace('\u00e9', '\u00ea'), descriptor, CancellationToken.None)).Throws<PublicationException>();
        await Assert.That(wrongDigest!.Code).IsEqualTo("digest_mismatch");
    }

    [Test]
    public async Task BudgetedJsonComparisonPreservesExactNumbersAndStopsAtTheWorkLimit()
    {
        using var left = JsonDocument.Parse("""{"data":["retained",18446744073709551616],"enabled":true}""");
        using var right = JsonDocument.Parse("""{"enabled":true,"data":["retained",18446744073709551616.0]}""");
        long work = 0;
        await Assert.That(Compare(count => work += count)).IsTrue();
        await Assert.That(Compare(Allow(work))).IsTrue();
        await Assert.That(() => Compare(Allow(work - 1))).Throws<InvalidOperationException>();

        bool Compare(Action<long> charge) =>
            PublicationJson.Equal(left.RootElement, right.RootElement, null, CancellationToken.None, charge);

        static Action<long> Allow(long remaining) => count =>
        {
            if (count > remaining) { throw new InvalidOperationException("Comparison budget exhausted."); }
            remaining -= count;
        };
    }

    [Test]
    public async Task VerifiesExactSizeAndDigestOfReferencedBytes()
    {
        var bytes = "abc"u8.ToArray();
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var descriptor = new PublicationByteDescriptor(
            new PublicationVersionReference(access, "/groups/main/resources/item/versions/v1"), digest, 3);

        PublicationIntegrity.Verify(bytes, descriptor);
        var sizeError = await Assert.That(() => PublicationIntegrity.Verify(bytes, descriptor with { Size = 2 }))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected size mismatch.");
        await Assert.That(sizeError.Code).IsEqualTo("size_mismatch");
        var digestError = await Assert.That(() => PublicationIntegrity.Verify(bytes, descriptor with { Digest = "sha256:" + new string('0', 64) }))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected digest mismatch.");
        await Assert.That(digestError.Code).IsEqualTo("digest_mismatch");
    }
}
