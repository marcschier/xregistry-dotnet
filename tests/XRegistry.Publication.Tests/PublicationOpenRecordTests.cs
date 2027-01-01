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

public class PublicationOpenRecordTests
{
    private static readonly byte[] ManifestBytes = """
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
              "version": "/publications/team/objects/registry/versions/content"
            },
            "digest": "sha256:d7e50157645e98260f0fa754e6940c59ab5b4f2d36e79b8fa3b08130b4e7a3e6",
            "size": 790
          },
          "documents": []
        }
        """u8.ToArray();

    [Test]
    [Arguments("12.0", "12")]
    [Arguments("1.2e1", "12")]
    [Arguments("120e-1", "12")]
    [Arguments("-0", "0")]
    [Arguments("-0.000e999", "0")]
    [Arguments("9007199254740993e0", "9007199254740993")]
    [Arguments("340282366920938463463374607431768211456.0", "340282366920938463463374607431768211456")]
    public async Task ChannelEpochUsesExactUnsignedIntegerValuesAndRetainsOpenRecordBytes(
        string token, string expected)
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var text = Encoding.UTF8.GetString(CreateOpenRecord(manifest, SnapshotDescriptor(manifest)));
        var bytes = Encoding.UTF8.GetBytes(text.Replace("\"epoch\":12", "\"epoch\":" + token, StringComparison.Ordinal));

        var open = PublicationOpenRecord.Parse(bytes);

        await Assert.That(open.Channel!.Epoch).IsEqualTo(BigInteger.Parse(expected, CultureInfo.InvariantCulture));
        await Assert.That(open.GetExactBytes().SequenceEqual(bytes)).IsTrue();
        open.ValidateAgainstManifest(manifest);
    }

    [Test]
    public async Task RepeatingSourcesRequiresTheManifestCompositionEvenForAnEmptyWireList()
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var snapshot = SnapshotDescriptor(manifest);
        var failure = await Assert.That(() => PublicationOpenRecord.CreateWithSources(manifest, snapshot, "{}"u8))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("inconsistent_snapshot");
        await Assert.That(failure.Path).IsEqualTo("/sources");
        var json = JsonNode.Parse(CreateOpenRecord(manifest, snapshot))!;
        json["sources"] = new JsonArray();
        var parsed = PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(json.ToJsonString()));
        var mismatch = await Assert.That(() => parsed.ValidateAgainstManifest(manifest)).Throws<PublicationException>();
        await Assert.That(mismatch!.Code).IsEqualTo("inconsistent_snapshot");
        await Assert.That(mismatch.Path).IsEqualTo("/sources");
    }

    internal static PublicationOpenRecord ParseWithSource(string scope, PublicationByteDescriptor snapshot,
        PublicationByteDescriptor registry, string completeness, PublicationSnapshotSource source)
    {
        var json = JsonNode.Parse(PublicationOpenRecord.Create(scope, snapshot, registry, completeness).GetExactBytes())!;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("registry");
            PublicationJson.WriteRegistry(writer, source.Registry);
            writer.WritePropertyName("snapshot");
            PublicationJson.WriteDescriptor(writer, source.Snapshot);
            writer.WriteEndObject();
        }
        json["sources"] = new JsonArray(JsonNode.Parse(buffer.ToArray()));
        return PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(json.ToJsonString()));
    }

    [Test]
    public async Task CreatingAnOpenRecordRejectsOversizedScopeWithoutAllocatingTheOutput()
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var snapshot = SnapshotDescriptor(manifest);
        var scope = "urn:example:" + new string('x', 1024 * 1024);
        var limits = new RegistryJsonLimits { MaxBytes = 1024 };
        var before = GC.GetAllocatedBytesForCurrentThread();
        RegistryException? rejection = null;
        try { PublicationOpenRecord.Create(scope, snapshot, manifest.Registry, manifest.Completeness, limits: limits); }
        catch (RegistryException exception) { rejection = exception; }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(rejection?.Diagnostic.Code).IsEqualTo("byte_limit");
        await Assert.That(allocated).IsLessThan(scope.Length / 2L);
    }

    [Test]
    [Arguments("-1")]
    [Arguments("-0.1")]
    [Arguments("12.01")]
    [Arguments("121e-1")]
    [Arguments("\"12\"")]
    [Arguments("null")]
    [Arguments("true")]
    [Arguments("[]")]
    [Arguments("{}")]
    public async Task ChannelEpochRejectsNegativeFractionalAndNonNumericValues(string token)
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var text = Encoding.UTF8.GetString(CreateOpenRecord(manifest, SnapshotDescriptor(manifest)));
        var bytes = Encoding.UTF8.GetBytes(text.Replace("\"epoch\":12", "\"epoch\":" + token, StringComparison.Ordinal));

        var error = await Assert.That(() => PublicationOpenRecord.Parse(bytes))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid epoch.");

        await Assert.That(error.Code).IsEqualTo("invalid_integer");
        await Assert.That(error.Path).IsEqualTo("/channel/epoch");
    }

    [Test]
    public async Task OpenRecordNumbersHonorCallerLimitsForChannelAndAllDescriptors()
    {
        var json = SourceContextRecord();
        json["channel"]!["epoch"] = JsonNode.Parse("1e10001");
        json["snapshot"]!["size"] = JsonNode.Parse("1e10001");
        json["registry"]!["size"] = JsonNode.Parse("1e10001");
        json["sources"]![0]!["snapshot"]!["size"] = JsonNode.Parse("1e10001");
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());

        var error = await Assert.That(() => PublicationOpenRecord.Parse(bytes))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected numeric limit rejection.");
        await Assert.That(error.Diagnostic.Code).IsEqualTo("number_limit");

        var open = PublicationOpenRecord.Parse(bytes, new RegistryJsonLimits { MaxNumberExponent = 10001 });
        var expected = BigInteger.Pow(10, 10001);
        await Assert.That(open.Channel!.Epoch).IsEqualTo(expected);
        await Assert.That(open.Snapshot.Size).IsEqualTo(expected);
        await Assert.That(open.Registry.Size).IsEqualTo(expected);
        await Assert.That(open.Sources[0].Snapshot.Size).IsEqualTo(expected);
        await Assert.That(open.GetExactBytes().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    public async Task ValidatesTheOpenRecordAgainstItsExactManifestAndChannelHead()
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var snapshot = SnapshotDescriptor(manifest);
        var openJson = CreateOpenRecord(manifest, snapshot);
        var open = PublicationOpenRecord.Parse(openJson);

        open.ValidateAgainstManifest(manifest);
        open.ValidateSelectedHead(snapshot);
        await Assert.That(open.Scope).IsEqualTo(manifest.Scope);
        await Assert.That(open.Completeness).IsEqualTo(manifest.Completeness);
        await Assert.That(open.Channel!.Epoch).IsEqualTo(new System.Numerics.BigInteger(12));
        await Assert.That(open.Channel.Resource).IsEqualTo("/publications/team/channels/stable");
    }

    [Test]
    [Arguments("scope")]
    [Arguments("completeness")]
    [Arguments("registry-digest")]
    [Arguments("registry-size")]
    public async Task RejectsOpenRecordsThatMismatchManifest(string field)
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var snapshot = SnapshotDescriptor(manifest);
        var json = JsonNode.Parse(CreateOpenRecord(manifest, snapshot))!.AsObject();
        switch (field)
        {
            case "scope": json["scope"] = "urn:example:other"; break;
            case "completeness": json["completeness"] = manifest.Completeness == "linked" ? "offline-complete" : "linked"; break;
            case "registry-digest": json["registry"]!["digest"] = "sha256:" + new string('0', 64); break;
            case "registry-size": json["registry"]!["size"] = (long)manifest.Registry.Size + 1; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
        var mismatchedOpen = PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(json.ToJsonString()));
        var error = await Assert.That(() => mismatchedOpen.ValidateAgainstManifest(manifest))
            .Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo("inconsistent_snapshot");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectsOpenRecordsThatMismatchSelectedHead(bool sizeMismatch)
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var snapshot = SnapshotDescriptor(manifest);
        var wrongHead = sizeMismatch ? snapshot with { Size = snapshot.Size + 1 } :
            snapshot with { Digest = "sha256:" + new string('0', 64) };
        var headError = await Assert.That(() => PublicationOpenRecord.Parse(CreateOpenRecord(manifest, snapshot))
                .ValidateSelectedHead(wrongHead))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected selected head mismatch.");
        await Assert.That(headError.Code).IsEqualTo("inconsistent_snapshot");
    }

    [Test]
    public async Task RetainsSourceAccessContextSeparatelyFromManifestStorage()
    {
        var sourceAccess = new PublicationRegistryAccess("http", "https://source.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var snapshotAccess = new PublicationRegistryAccess("http", "https://other.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var sourceSnapshot = new PublicationByteDescriptor(
            new PublicationVersionReference(snapshotAccess, "/publications/source/snapshots/pinned/versions/manifest"),
            "sha256:" + new string('a', 64), 1);
        var json = JsonNode.Parse(CreateOpenRecord(PublicationManifest.Parse(ManifestBytes),
            SnapshotDescriptor(PublicationManifest.Parse(ManifestBytes))))!.AsObject();
        json["sources"] = new JsonArray(new JsonObject
        {
            ["registry"] = new JsonObject
            {
                ["binding"] = sourceAccess.Binding,
                ["endpoint"] = sourceAccess.Endpoint
            },
            ["snapshot"] = new JsonObject
            {
                ["reference"] = new JsonObject
                {
                    ["registry"] = new JsonObject
                    {
                        ["binding"] = snapshotAccess.Binding,
                        ["endpoint"] = snapshotAccess.Endpoint
                    },
                    ["version"] = sourceSnapshot.Reference.Version
                },
                ["digest"] = sourceSnapshot.Digest,
                ["size"] = (long)sourceSnapshot.Size
            }
        });

        var source = PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(json.ToJsonString())).Sources.Single();
        await Assert.That(source.Registry.Endpoint).IsEqualTo(sourceAccess.Endpoint);
        await Assert.That(source.Snapshot.Reference.Registry.Endpoint).IsEqualTo(snapshotAccess.Endpoint);
    }

    [Test]
    public async Task RejectsNegativeEpochAndSnapshotIdentityMismatch()
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var snapshot = SnapshotDescriptor(manifest);
        var json = JsonNode.Parse(CreateOpenRecord(manifest, snapshot))!.AsObject();
        json["channel"]!["epoch"] = -1;
        var epochError = await Assert.That(() =>
                PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(json.ToJsonString())))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected negative epoch rejection.");
        await Assert.That(epochError.Code).IsEqualTo("invalid_integer");

        var wrongSnapshot = snapshot with
        {
            Reference = snapshot.Reference with
            {
                Version = "/publications/team/snapshots/" + new string('0', 64) + "/versions/manifest"
            }
        };
        var identityError = await Assert.That(() => manifest.ValidateSnapshotDescriptor(wrongSnapshot))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected Snapshot ID mismatch.");
        await Assert.That(identityError.Code).IsEqualTo("snapshot_identity_mismatch");
    }

    [Test]
    public async Task ReferenceComparisonDecodesXidsButPreservesVersionAndAccessContextIdentity()
    {
        var empty = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var parameters = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var encoded = new PublicationVersionReference(empty, "/groups/main/resources/item/versions/v%3A1");
        var decoded = new PublicationVersionReference(parameters, "/groups/main/resources/item/versions/v%3a1");
        var differentVersionCase = new PublicationVersionReference(empty, "/groups/main/resources/item/versions/V%3A1");

        await Assert.That(PublicationReferenceComparer.ReferencesEqual(encoded, decoded)).IsTrue();
        await Assert.That(PublicationReferenceComparer.ReferencesEqual(encoded, differentVersionCase)).IsFalse();
        await Assert.That(PublicationReferenceComparer.ResourceReferencesEqual(empty,
            "/publications/TEAM/channels/Stable", parameters, "/publications/team/channels/stable")).IsFalse();

        var otherEndpoint = new PublicationRegistryAccess("http", "https://publisher.example.test:443",
            new Dictionary<string, string>(StringComparer.Ordinal));
        await Assert.That(PublicationReferenceComparer.ReferencesEqual(encoded,
            new PublicationVersionReference(otherEndpoint, decoded.Version))).IsFalse();
    }

    [Test]
    [Arguments("/groups/main/resources/item/versions/v1", true)]
    [Arguments("/groups/%6dain/resources/item/versions/v1", true)]
    [Arguments("/groups/main/resources/%69tem/versions/v1", true)]
    [Arguments("/groups/main/resources/item/versions/%761", true)]
    [Arguments("/groups/Main/resources/item/versions/v1", false)]
    [Arguments("/groups/%4dain/resources/item/versions/v1", false)]
    [Arguments("/groups/main/resources/Item/versions/v1", false)]
    [Arguments("/groups/main/resources/%49tem/versions/v1", false)]
    [Arguments("/groups/main/resources/item/versions/V1", false)]
    [Arguments("/groups/main/resources/item/versions/%561", false)]
    public async Task VersionReferenceKeysAndDescriptorsUseExactDecodedIdentity(string candidate, bool equivalent)
    {
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var original = new PublicationVersionReference(access, "/groups/main/resources/item/versions/v1");
        var other = new PublicationVersionReference(access, candidate);
        var originalDescriptor = new PublicationByteDescriptor(original, "sha256:" + new string('a', 64), 12);
        var otherDescriptor = originalDescriptor with { Reference = other };

        await Assert.That(PublicationReferenceComparer.ReferencesEqual(original, other)).IsEqualTo(equivalent);
        await Assert.That(PublicationReferenceComparer.GetReferenceIdentityKey(original) ==
            PublicationReferenceComparer.GetReferenceIdentityKey(other)).IsEqualTo(equivalent);
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(originalDescriptor, otherDescriptor))
            .IsEqualTo(equivalent);
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(originalDescriptor,
            otherDescriptor with { Size = 13 })).IsFalse();
    }

    [Test]
    [Arguments("/groups/main/resources/item", true)]
    [Arguments("/groups/%6dain/resources/item", true)]
    [Arguments("/groups/main/resources/%69tem", true)]
    [Arguments("/groups/Main/resources/item", false)]
    [Arguments("/groups/%4dain/resources/item", false)]
    [Arguments("/groups/main/resources/Item", false)]
    [Arguments("/groups/main/resources/%49tem", false)]
    public async Task ResourceReferenceKeysUseExactDecodedGroupAndResourceIds(string candidate, bool equivalent)
    {
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        const string original = "/groups/main/resources/item";

        await Assert.That(PublicationReferenceComparer.ResourceReferencesEqual(access, original, access, candidate))
            .IsEqualTo(equivalent);
        await Assert.That(PublicationReferenceComparer.GetResourceIdentityKey(original) ==
            PublicationReferenceComparer.GetResourceIdentityKey(candidate)).IsEqualTo(equivalent);
    }

    [Test]
    public async Task UppercaseEntityIdsAreValidWhenTheirDecodedSpellingMatchesExactly()
    {
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var original = new PublicationVersionReference(access, "/groups/Main/resources/Item/versions/V1");
        var encoded = new PublicationVersionReference(access, "/groups/%4dain/resources/%49tem/versions/%561");

        await Assert.That(PublicationReferenceComparer.ReferencesEqual(original, encoded)).IsTrue();
        await Assert.That(PublicationReferenceComparer.GetReferenceIdentityKey(original))
            .IsEqualTo(PublicationReferenceComparer.GetReferenceIdentityKey(encoded));
        foreach (var different in new[]
                 {
                     "/groups/main/resources/Item/versions/V1",
                     "/groups/Main/resources/item/versions/V1",
                     "/groups/Main/resources/Item/versions/v1"
                 })
        {
            await Assert.That(PublicationReferenceComparer.ReferencesEqual(original, new(access, different))).IsFalse();
        }
        await Assert.That(PublicationReferenceComparer.ResourceReferencesEqual(access,
            "/groups/Main/resources/Item", access, "/groups/%4dain/resources/%49tem")).IsTrue();
        await Assert.That(PublicationReferenceComparer.ResourceReferencesEqual(access,
            "/groups/Main/resources/Item", access, "/groups/Main/resources/item")).IsFalse();
    }

    [Test]
    [Arguments(false, "invalid_version_xid")]
    [Arguments(true, "invalid_resource_xid")]
    public async Task ReferenceIdentityKeysRejectDetailsRequestPaths(bool resource, string expectedCode)
    {
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var error = resource
            ? await Assert.That(() =>
                    PublicationReferenceComparer.GetResourceIdentityKey("/groups/main/resources/item$details"))
                .Throws<PublicationException>()
            : await Assert.That(() => PublicationReferenceComparer.GetReferenceIdentityKey(
                    new(access, "/groups/main/resources/item/versions/v1$details")))
                .Throws<PublicationException>();

        await Assert.That(error!.Code).IsEqualTo(expectedCode);
        await Assert.That(error.Path).IsEqualTo("");
    }

    [Test]
    [Arguments("/publications/team/objects/registry/versions/content", true)]
    [Arguments("/publications/%74eam/objects/registry/versions/content", true)]
    [Arguments("/publications/team/objects/%72egistry/versions/content", true)]
    [Arguments("/publications/team/objects/registry/versions/%63ontent", true)]
    [Arguments("/publications/Team/objects/registry/versions/content", false)]
    [Arguments("/publications/team/objects/Registry/versions/content", false)]
    [Arguments("/publications/team/objects/registry/versions/Content", false)]
    public async Task OpenRecordRegistryDescriptorMatchesExactDecodedIds(string candidate, bool equivalent)
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var json = JsonNode.Parse(CreateOpenRecord(manifest, SnapshotDescriptor(manifest)))!.AsObject();
        json["registry"]!["reference"]!["version"] = candidate;
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        var open = PublicationOpenRecord.Parse(bytes);

        if (equivalent)
        {
            open.ValidateAgainstManifest(manifest);
            await Assert.That(open.Registry.Reference.Version).IsEqualTo(candidate);
        }
        else
        {
            var error = await Assert.That(() => open.ValidateAgainstManifest(manifest))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected context mismatch.");
            await Assert.That(error.Code).IsEqualTo("inconsistent_snapshot");
        }

        await Assert.That(open.GetExactBytes().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("encoded-group", true)]
    [Arguments("encoded-snapshot", true)]
    [Arguments("encoded-version", true)]
    [Arguments("group-case", false)]
    [Arguments("snapshot-case", false)]
    [Arguments("version-case", false)]
    public async Task OpenRecordSelectedHeadMatchesExactDecodedIds(string variation, bool equivalent)
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var snapshot = SnapshotDescriptor(manifest);
        var open = PublicationOpenRecord.Parse(CreateOpenRecord(manifest, snapshot));
        var id = manifest.SnapshotId;
        await Assert.That(id.Any(static character => character is >= 'a' and <= 'f')).IsTrue();
        var encodedFirst = "%" + ((int)id[0]).ToString("X2", CultureInfo.InvariantCulture) + id[1..];
        var candidate = variation switch
        {
            "encoded-group" => $"/publications/%74eam/snapshots/{id}/versions/manifest",
            "encoded-snapshot" => $"/publications/team/snapshots/{encodedFirst}/versions/manifest",
            "encoded-version" => $"/publications/team/snapshots/{id}/versions/%6danifest",
            "group-case" => $"/publications/Team/snapshots/{id}/versions/manifest",
            "snapshot-case" => $"/publications/team/snapshots/{id.ToUpperInvariant()}/versions/manifest",
            _ => $"/publications/team/snapshots/{id}/versions/Manifest"
        };
        var selected = snapshot with { Reference = snapshot.Reference with { Version = candidate } };

        if (equivalent)
        {
            open.ValidateSelectedHead(selected);
            await Assert.That(open.Snapshot.Digest).IsEqualTo("sha256:" + id);
        }
        else
        {
            var error = await Assert.That(() => open.ValidateSelectedHead(selected))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected head mismatch.");
            await Assert.That(error.Code).IsEqualTo("inconsistent_snapshot");
        }

        await Assert.That(open.Channel!.Epoch).IsEqualTo(new BigInteger(12));
    }

    [Test]
    public async Task OpenRecordRejectsNonChannelResourcesAsChannelProvenance()
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var json = JsonNode.Parse(CreateOpenRecord(manifest, SnapshotDescriptor(manifest)))!.AsObject();
        json["channel"]!["reference"]!["resource"] = "/publications/team/objects/stable";

        var error = await Assert.That(() => PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(json.ToJsonString())))
            .Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo("invalid_channel_resource");
        await Assert.That(error.Path).IsEqualTo("/channel/reference/resource");
    }

    [Test]
    [Arguments("channel", "invalid_resource_xid", "/channel/reference/resource")]
    [Arguments("snapshot", "invalid_version_xid", "/reference/version")]
    [Arguments("registry", "invalid_version_xid", "/reference/version")]
    public async Task OpenRecordRejectsDetailsRequestPathsAsEntityReferences(
        string location, string expectedCode, string expectedPath)
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var json = JsonNode.Parse(CreateOpenRecord(manifest, SnapshotDescriptor(manifest)))!.AsObject();
        var reference = location == "channel"
            ? json["channel"]!["reference"]!
            : json[location]!["reference"]!;
        var property = location == "channel" ? "resource" : "version";
        reference[property] = reference[property]!.GetValue<string>() + "$details";

        var error = await Assert.That(() =>
                PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(json.ToJsonString())))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected entity XID rejection.");

        await Assert.That(error.Code).IsEqualTo(expectedCode);
        await Assert.That(error.Path).IsEqualTo(expectedPath);
    }

    [Test]
    public async Task GitReferenceComparisonUsesItsDefaultPathAndLowercaseCommitIdentity()
    {
        var noParameters = new PublicationRegistryAccess("git", "https://git.example.test/repo.git",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var explicitDefaultPath = new PublicationRegistryAccess("git", "https://git.example.test/repo.git",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["path"] = "xregistry"
            });
        var upperOid = new PublicationRegistryAccess("git", "https://git.example.test/repo.git",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["path"] = "xregistry",
                ["revision"] = new string('A', 40)
            });
        var lowerOid = new PublicationRegistryAccess("git", "https://git.example.test/repo.git",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["path"] = "xregistry",
                ["revision"] = new string('a', 40)
            });
        var rootPath = new PublicationRegistryAccess("git", "https://git.example.test/repo.git",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["path"] = "",
                ["revision"] = new string('a', 40)
            });
        const string version = "/groups/main/resources/item/versions/v1";

        await Assert.That(PublicationReferenceComparer.ReferencesEqual(
            new(noParameters, version), new(explicitDefaultPath, version))).IsTrue();
        await Assert.That(PublicationReferenceComparer.ReferencesEqual(
            new(upperOid, version), new(lowerOid, version))).IsTrue();
        await Assert.That(PublicationReferenceComparer.ReferencesEqual(
            new(lowerOid, version), new(rootPath, version))).IsFalse();
    }

    private static PublicationByteDescriptor SnapshotDescriptor(PublicationManifest manifest)
    {
        var bytes = manifest.GetExactBytes();
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        return new PublicationByteDescriptor(
            new PublicationVersionReference(access,
                $"/publications/team/snapshots/{manifest.SnapshotId}/versions/manifest"),
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);
    }

    private static byte[] CreateOpenRecord(PublicationManifest manifest, PublicationByteDescriptor snapshot)
    {
        var root = JsonNode.Parse(ManifestBytes)!.AsObject();
        var registry = root["registry"]!.DeepClone();
        var document = new JsonObject
        {
            ["format"] = "xregistry-open/1",
            ["scope"] = manifest.Scope,
            ["snapshot"] = new JsonObject
            {
                ["reference"] = new JsonObject
                {
                    ["registry"] = new JsonObject
                    {
                        ["binding"] = "http",
                        ["endpoint"] = "https://publisher.example.test"
                    },
                    ["version"] = snapshot.Reference.Version
                },
                ["digest"] = snapshot.Digest,
                ["size"] = checked((long)snapshot.Size)
            },
            ["registry"] = registry,
            ["completeness"] = manifest.Completeness,
            ["channel"] = new JsonObject
            {
                ["reference"] = new JsonObject
                {
                    ["registry"] = new JsonObject
                    {
                        ["binding"] = "http",
                        ["endpoint"] = "https://publisher.example.test"
                    },
                    ["resource"] = "/publications/team/channels/stable"
                },
                ["epoch"] = 12
            }
        };
        return Encoding.UTF8.GetBytes(document.ToJsonString());
    }

    [Test]
    public async Task SourceParsingAcceptsExactAccessContextAndRetainsPinnedDescriptor()
    {
        var open = PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(SourceContextRecord().ToJsonString()));

        await Assert.That(open.Sources.Count).IsEqualTo(1);
        var source = open.Sources[0];
        await Assert.That(source.Registry.Binding).IsEqualTo("vendor");
        await Assert.That(source.Registry.Endpoint).IsEqualTo("https://source.example.test");
        await Assert.That(source.Registry.Parameters.Count).IsEqualTo(2);
        await Assert.That(source.Registry.Parameters["tenant"]).IsEqualTo("blue");
        await Assert.That(source.Registry.Parameters["region"]).IsEqualTo("west");
        await Assert.That(source.Snapshot.Reference.Registry.Binding).IsEqualTo("vendor");
        await Assert.That(source.Snapshot.Reference.Registry.Endpoint).IsEqualTo("https://source.example.test");
        await Assert.That(source.Snapshot.Reference.Registry.Parameters.Count).IsEqualTo(2);
        await Assert.That(source.Snapshot.Reference.Registry.Parameters["tenant"]).IsEqualTo("blue");
        await Assert.That(source.Snapshot.Reference.Registry.Parameters["region"]).IsEqualTo("west");
        await Assert.That(source.Snapshot.Reference.Version)
            .IsEqualTo("/publications/source/snapshots/pinned/versions/manifest");
        await Assert.That(source.Snapshot.Digest).IsEqualTo("sha256:" + new string('a', 64));
        await Assert.That(source.Snapshot.Size).IsEqualTo(new System.Numerics.BigInteger(37));
    }

    private static JsonObject SourceContextRecord()
    {
        var manifest = PublicationManifest.Parse(ManifestBytes);
        var json = JsonNode.Parse(CreateOpenRecord(manifest, SnapshotDescriptor(manifest)))!.AsObject();
        var access = new JsonObject
        {
            ["binding"] = "vendor",
            ["endpoint"] = "https://source.example.test",
            ["parameters"] = new JsonObject { ["tenant"] = "blue", ["region"] = "west" }
        };
        json["sources"] = new JsonArray(new JsonObject
        {
            ["registry"] = access.DeepClone(),
            ["snapshot"] = new JsonObject
            {
                ["reference"] = new JsonObject
                {
                    ["registry"] = access.DeepClone(),
                    ["version"] = "/publications/source/snapshots/pinned/versions/manifest"
                },
                ["digest"] = "sha256:" + new string('a', 64),
                ["size"] = 37
            }
        });
        return json;
    }
}
