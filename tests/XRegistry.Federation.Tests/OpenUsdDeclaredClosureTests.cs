// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ICSharpCode.SharpZipLib.Zip;
using TUnit.Assertions;
using TUnit.Core;
using TUnit.Core.Exceptions;
using XRegistry.Models;

namespace XRegistry.Federation.Tests;

public sealed class OpenUsdDeclaredClosureTests
{
    [Test]
    [Arguments("././", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("pkg.usdz[\u00e9.png]", 15, FederationErrorCode.LimitExceeded)]
    public async Task AssetAndPackageMemberReadsReportIdentifierErrorsWithoutChargingPayloadBytes(
        string identifier, int limit, FederationErrorCode expected)
    {
        var package = Package(("a.png", [1]));
        var limits = new FederationReadLimits(maxObjectBytes: limit);
        var assetBudget = new FederationReadBudget(limits);
        var memberBudget = new FederationReadBudget(limits);
        var assetFailure = await Assert.That(async () =>
            await OpenUsdDeclaredClosure.ResolveAssetAsync(identifier, [package], assetBudget)).Throws<FederationException>();
        var memberFailure = await Assert.That(async () =>
            await OpenUsdPackageMembers.ReadAsync(package, identifier, memberBudget)).Throws<FederationException>();
        await Assert.That(assetFailure!.Code).IsEqualTo(expected);
        await Assert.That(memberFailure!.Code).IsEqualTo(expected);
        await Assert.That(assetBudget.BytesRead).IsEqualTo(0L);
        await Assert.That(memberBudget.BytesRead).IsEqualTo(0L);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task DescriptorPrimAssociationResultsShareAnInclusiveByteLimit(int delta)
    {
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/site/descriptors/scene/versions/1","descriptorid":"scene","versionid":"1","usdasset":{
              "geometry":{"url":"https://assets.example/root.usda","primpath":"/Scene","fieldmode":"byname",
                "fieldmappings":[{"field":"/sensor","prim":"Sensor"},{"field":"/absent","prim":"Absent"}]}}}
            """);
        var data = RegistryJson.Parse("""{"sensor":1,"absent":2,"extra":3}""");
        var bytes = "geometryhttps://assets.example/root.usda/Scene/sensor/Scene/Sensor/absent/Scene/Absent/extra/Scene/extra"u8.Length;
        var budget = new FederationReadBudget(new(maxResultBytes: bytes + delta));
        DescriptorOpenUsdAssociationResult Resolve() => DescriptorOpenUsdAssociations.Resolve(metadata, data,
            static (_, path) => path is "/Scene" or "/Scene/Sensor" or "/Scene/extra", "geometry", budget: budget);
        if (delta == 0)
        {
            var result = Resolve();
            await Assert.That(result.Fields.SequenceEqual(
                [new("/sensor", "/Scene/Sensor"), new("/extra", "/Scene/extra")])).IsTrue();
            await Assert.That(result.UnresolvedFields.Single()).IsEqualTo(new DescriptorOpenUsdFieldAssociation("/absent", "/Scene/Absent"));
            return;
        }
        var failure = await Assert.That(() => Resolve()).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments("")]
    [Arguments("Sublayer")]
    [Arguments("UnknownRole")]
    public async Task CapturedArtifactRolesMustMatchThePinnedOpenUsdVocabulary(string role)
    {
        var root = Version("root.usda", "root", "RootLayer", "child.usda");
        var child = Version("child.usda", "child", role);
        var reads = 0;
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireAsync(null, [root, child],
            (_, _) => { reads++; return ValueTask.FromResult<FederationDocument?>(new FederationDocument([1])); }))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("assetkind");
        await Assert.That(reads).IsEqualTo(0);

        var unverified = new OpenUsdAcquiredArtifact(child, new FederationDocument([1]));
        var resolveFailure = await Assert.That(async () => await OpenUsdDeclaredClosure.ResolveAssetAsync("child.usda", [unverified]))
            .Throws<FederationException>();
        await Assert.That(resolveFailure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(resolveFailure.Message).Contains("assetkind");
    }

    [Test]
    public async Task BadMediaTypeOnLaterVersionStopsClosureBeforeOpeningAnyDocument()
    {
        var source = new OpenUsdSource(false) { InvalidChildMediaType = true };
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child])).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("declares an invalid Document media type");
        await Assert.That(source.Requests.Select(static request => request.Operation)
            .SequenceEqual([FederationOperation.Entity, FederationOperation.Entity])).IsTrue();
    }

    [Test]
    [Arguments("GeneratedSchema", null, false)]
    [Arguments("GeneratedSchema", "OpenUSD/1.0", false)]
    [Arguments("GeneratedSchema", "usd-generatedschema/1.0", true)]
    [Arguments("SchemaPlugin", null, false)]
    [Arguments("SchemaPlugin", "USD-GeneratedSchema/1.0", false)]
    [Arguments("SchemaPlugin", "usd-pluginfo/1.0", true)]
    public async Task CapturedPluginArtifactsRequireTheirOwnFormatsBeforeAnyDocumentRead(string kind, string? format, bool accepted)
    {
        var source = new OpenUsdSource(false) { ChildKind = kind, ChildFormat = format };
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            OpenUsdDeclaredClosure.AcquireFromSourceAsync(source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child]);

        if (accepted)
        {
            var schema = (await Acquire()).Single(item => item.Version.AssetKind == kind);
            await Assert.That(schema.Version.Format).IsEqualTo(format);
            await Assert.That(schema.Version.VersionXid).IsEqualTo(OpenUsdSource.Child);
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains(kind);
            await Assert.That(source.Requests.Any(request => request.Operation == FederationOperation.Document)).IsFalse();
        }
    }

    [Test]
    [Arguments("model/*", false)]
    [Arguments("model/vnd.usda; profile=one; PROFILE=two", false)]
    [Arguments("Model/Vnd.Usda", true)]
    public async Task SourceClosureValidatesMediaTypeEvenWhenVersionMetadataOmitsIt(string mediaType, bool valid)
    {
        var source = new OpenUsdSource(false, scene: (new("root"u8, mediaType), new("child"u8)));
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() => OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child]);
        if (valid)
        {
            var closure = await Acquire();
            await Assert.That(closure[0].Document.ContentType).IsEqualTo(mediaType);
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
            await Assert.That(failure.Message).Contains("invalid source media type");
            await Assert.That(source.Requests.Any(request =>
                request.Operation == FederationOperation.Document && request.Target == OpenUsdSource.Child)).IsFalse();
        }
    }

    [Test]
    public async Task SourceClosureChecksLocalAssetSizeBeforeParsingMediaType()
    {
        var source = new OpenUsdSource(false, scene: (new("root"u8, "model/*"), new("child"u8)));
        var budget = new FederationReadBudget(new(maxResultBytes: 3));
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child], budget: budget)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Requests.Where(request => request.Operation == FederationOperation.Document)
            .Select(request => request.Target).SequenceEqual([OpenUsdSource.Root])).IsTrue();
    }

    [Test]
    public async Task CancelingClosureAcquisitionDiscardsLateArtifactAndSkipsItsDependencies()
    {
        var inventory = new[]
        {
            Version("root.usda", "root", "RootLayer", "leaf.usda"),
            Version("leaf.usda", "leaf", "SubLayer")
        };
        var late = new TaskCompletionSource<FederationDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var reads = new List<string>();
        var acquisition = OpenUsdDeclaredClosure.AcquireAsync(null, inventory, (xid, _) =>
        {
            reads.Add(xid);
            return new(late.Task);
        }, cancellationToken: cancel.Token).AsTask();

        try
        {
            await Assert.That(reads.Single()).IsEqualTo(inventory[0].VersionXid);
            cancel.Cancel();
            await Assert.That(async () => await acquisition.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
            await Assert.That(acquisition.IsCanceled).IsTrue();
        }
        finally
        {
            late.TrySetResult(new FederationDocument("#usda 1.0"u8));
        }
        await Assert.That(reads.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(6, true)]
    [Arguments(5, false)]
    public async Task AcquiredClosureBoundsCumulativeRetainedDocumentBytes(int maximum, bool accepted)
    {
        var inventory = new[]
        {
            Version("root.usda", "root", "RootLayer", "leaf.usda"),
            Version("leaf.usda", "leaf", "SubLayer")
        };
        var budget = new FederationReadBudget(new FederationReadLimits(maxResultBytes: maximum));
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() => OpenUsdDeclaredClosure.AcquireAsync(null,
            inventory, (_, _) => ValueTask.FromResult<FederationDocument?>(new FederationDocument([1, 2, 3])), budget);

        if (accepted)
        {
            var result = await Acquire();
            await Assert.That(result.Sum(item => item.Document.Length)).IsEqualTo(6L);
        }
        else
        {
            var error = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(error.Message).Contains("cumulative result byte limit");
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task SuppliedArtifactDigestVerificationUsesTheInclusiveWorkBudget(int delta)
    {
        var bytes = new byte[4096];
        var version = Version("target.png", "image", "Texture") with { Digest = Hex(SHA256.HashData(bytes)) };
        var artifact = new OpenUsdAcquiredArtifact(version, new FederationDocument(bytes));
        var budget = new FederationReadBudget(new(maxWork: bytes.Length + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                OpenUsdDeclaredClosure.ChargeAndVerifySuppliedArtifact(artifact, budget, CancellationToken.None))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            return;
        }
        OpenUsdDeclaredClosure.ChargeAndVerifySuppliedArtifact(artifact, budget, CancellationToken.None);
        await Assert.That(budget.Work).IsEqualTo((long)bytes.Length);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeclaredClosureUsesShortestTraversalDepthBeforeReadingArtifacts(bool directLeaf)
    {
        var inventory = new[]
        {
            Version("root.usda", "root", "RootLayer", directLeaf ? ["middle.usda", "leaf.usda"] : ["middle.usda"]),
            Version("middle.usda", "middle", "SubLayer", "leaf.usda"),
            Version("leaf.usda", "leaf", "SubLayer")
        };
        var budget = new FederationReadBudget(new FederationReadLimits(maxDepth: 1));
        var reads = new List<string>();
        var operation = OpenUsdDeclaredClosure.AcquireAsync(null, inventory, (xid, _) =>
        {
            reads.Add(xid);
            return ValueTask.FromResult<FederationDocument?>(new FederationDocument("#usda 1.0"u8));
        }, budget);
        if (directLeaf)
        {
            await Assert.That((await operation).Select(static item => item.Version.VersionXid).Order(StringComparer.Ordinal)
                .SequenceEqual(inventory.Select(static item => item.VersionXid).Order(StringComparer.Ordinal))).IsTrue();
            await Assert.That(reads.Count).IsEqualTo(3);
        }
        else
        {
            var error = await Assert.That(async () => await operation).Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(reads.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RejectsOrdinaryZipPackagesWithCompressionOrUnalignedMemberData(bool compressed)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("target.png", compressed ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
            using var contents = entry.Open();
            contents.Write(new byte[128]);
        }
        var package = new OpenUsdAcquiredArtifact(Version("pkg.usdz", "package", "Package"),
            new FederationDocument(stream.ToArray()));

        var error = await Assert.That(async () => await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[target.png]"))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        await Assert.That(error.Message).Contains(compressed ? "uncompressed" : "64-byte boundary");
    }

    [Test]
    public async Task RejectsEncryptedZipMembersWithoutRequestingCredentials()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipOutputStream(stream) { IsStreamOwner = false, Password = "test-fixture" })
        {
            archive.PutNextEntry(new ZipEntry("target.png") { CompressionMethod = CompressionMethod.Stored, Size = 1 });
            archive.WriteByte(42);
            archive.CloseEntry();
        }
        var package = new OpenUsdAcquiredArtifact(Version("pkg.usdz", "package", "Package"),
            new FederationDocument(stream.ToArray()));

        var error = await Assert.That(async () => await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[target.png]"))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        await Assert.That(error.Message).Contains("unencrypted");
    }

    [Test]
    public async Task RejectsUnsupportedEmbeddedFileNamesEvenWhenReadingAnotherMember()
    {
        var package = Package(("scene.usda", "#usda 1.0"u8.ToArray()), ("notes.txt", "notes"u8.ToArray()));
        var error = await Assert.That(async () => await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[scene.usda]"))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        await Assert.That(error.Message).Contains("file type");
    }

    [Test]
    [Arguments("texture.jpeg")]
    [Arguments("texture.JPG")]
    [Arguments("preview.avif")]
    [Arguments("sound.wav")]
    public async Task AllowsUsdzImageAndAudioNamesWithoutChangingExactMemberSpelling(string member)
    {
        var package = Package((member, [42]));
        var document = await OpenUsdPackageMembers.ReadAsync(package, $"pkg.usdz[{member}]");
        using var reader = document.OpenRead();
        await Assert.That(reader.ReadByte()).IsEqualTo(42);
    }

    [Test]
    public async Task RejectsSameLengthCorruptionOfAnAcquiredPackageMember()
    {
        var package = Package(("target.png", "unique-member-text"u8.ToArray()));
        using var stream = package.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var bytes = copy.ToArray();
        var offset = bytes.AsSpan().IndexOf("unique-member-text"u8);
        await Assert.That(offset >= 0).IsTrue();
        bytes[offset] ^= 1;
        var corrupted = package with { Document = new FederationDocument(bytes) };
        var error = await Assert.That(async () => await OpenUsdPackageMembers.ReadAsync(corrupted, "pkg.usdz[target.png]"))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        await Assert.That(error!.Message).IsEqualTo("The OpenUSD package member does not match its stored CRC-32.");
    }

    [Test]
    [Arguments("valid")]
    [Arguments("package-digest")]
    [Arguments("member-digest")]
    [Arguments("different-bytes")]
    public async Task DualPublicationChecksEachDigestAndTheActualExtractedMember(string scenario)
    {
        var package = Package(("tex/a.png", [1, 2, 3]));
        using var archive = package.Document.OpenRead();
        var outer = Hex(SHA256.HashData(archive));
        byte[] published = scenario == "different-bytes" ? [1, 2, 4] : [1, 2, 3];
        var inner = Hex(SHA256.HashData(published));
        package = package with { Version = package.Version with { Digest = scenario == "package-digest" ? inner : outer } };
        var member = new OpenUsdAcquiredArtifact(Version("pkg.usdz[tex/a.png]", "image", "Texture") with
        {
            Digest = scenario == "member-digest" ? outer : inner
        }, new FederationDocument(published));
        if (scenario == "valid")
        {
            await OpenUsdPackageMembers.VerifyPublicationAsync(package, member);
            var resolved = await OpenUsdDeclaredClosure.ResolveAssetAsync(member.Version.AssetIdentifier, [member, package]);
            await Assert.That(resolved.Source.Version.Digest).IsEqualTo(outer);
            using var extracted = resolved.Document.OpenRead();
            await Assert.That(Hex(SHA256.HashData(extracted))).IsEqualTo(inner);
            return;
        }
        var failure = await Assert.That(async () => await OpenUsdPackageMembers.VerifyPublicationAsync(package, member))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
    }

    [Test]
    [Arguments("valid")]
    [Arguments("missing")]
    [Arguments("group")]
    [Arguments("manifest")]
    [Arguments("format")]
    [Arguments("native")]
    public async Task RegistrationRequiresBothDefaultDocumentsFromTheSelectedPlugin(string scenario)
    {
        var group = await OpenUsdGroupResolution.ResolveAsync("Vendor", OpenUsdGroupKind.SchemaPlugin,
            (_, _, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                """{"usdschemaplugingroupid":"Vendor","name":"Vendor"}"""u8.ToArray()), new(128, 512));
        const string prefix = "/usdschemaplugingroups/Vendor/usdassets/";
        var manifest = new OpenUsdAcquiredArtifact(new("plugInfo.json", prefix + "plugInfo.json/versions/1",
            "SchemaPlugin", []) { Format = "USD-PlugInfo/1.0" },
            new FederationDocument(scenario == "manifest" ? """{"Name":"Other"}"""u8 :
                """{"Plugins":[{"Name":"Vendor","Type":"resource"}]}"""u8));
        var schema = new OpenUsdAcquiredArtifact(new("generatedSchema.usda",
            (scenario == "group" ? "/usdschemaplugingroups/Other/usdassets/" : prefix) + "generatedSchema.usda/versions/2",
            "GeneratedSchema", []) { Format = scenario == "format" ? "OpenUSD/1.0" : "USD-GeneratedSchema/1.0" },
            new FederationDocument("#usda 1.0\n"u8));
        var checkedKinds = new List<string>();
        OpenUsdSchemaPlugin Prepare() => OpenUsdDeclaredClosure.PrepareSchemaPlugin(group,
            scenario == "missing" ? [manifest] : [schema, manifest], artifact =>
            {
                checkedKinds.Add(artifact.Version.AssetKind);
                return scenario != "native" || artifact.Version.AssetKind != "GeneratedSchema";
            });
        if (scenario == "valid")
        {
            var pair = Prepare();
            await Assert.That(pair.Manifest).IsEqualTo(manifest);
            await Assert.That(pair.GeneratedSchema).IsEqualTo(schema);
        }
        else
        {
            var error = await Assert.That(Prepare).Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(string.Join(',', checkedKinds)).IsEqualTo(scenario is "valid" or "native"
            ? "SchemaPlugin,GeneratedSchema" : "");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResolvesAnExactMemberFromItsPackageUnlessThePackageIsAbsent(bool hasPackage)
    {
        var package = Package(("dir/Image.png", [1]));
        var member = new OpenUsdAcquiredArtifact(Version("pkg.usdz[dir/Image.png]", "image", "Texture"),
            new FederationDocument([2], "image/png", "https://assets.example/published.png"));
        var result = await OpenUsdDeclaredClosure.ResolveAssetAsync("./pkg.usdz[dir/Image.png]",
            hasPackage ? [package, member] : [member]);
        await Assert.That(result.AssetIdentifier).IsEqualTo("pkg.usdz[dir/Image.png]");
        await Assert.That(result.Source.Version.VersionXid).IsEqualTo(hasPackage ? package.Version.VersionXid : member.Version.VersionXid);
        using var document = result.Document.OpenRead();
        await Assert.That(document.ReadByte()).IsEqualTo(hasPackage ? 1 : 2);
        await Assert.That(result.Document.Base).IsEqualTo(hasPackage ? null : "https://assets.example/published.png");
    }

    [Test]
    public async Task RefusesUncapturedOrCaseMismatchedAssetsWithoutANameFallback()
    {
        var package = Package(("dir/Image.png", [1]));
        var standalone = new OpenUsdAcquiredArtifact(Version("pkg.usdz[dir/image.png]", "image", "Texture"),
            new FederationDocument([2]));
        var error = await Assert.That(async () => await OpenUsdDeclaredClosure.ResolveAssetAsync("pkg.usdz[dir/image.png]", [package, standalone]))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        var unrelated = await Assert.That(async () => await OpenUsdDeclaredClosure.ResolveAssetAsync("dir/Image.png", [package]))
            .Throws<FederationException>();
        await Assert.That(unrelated!.Code).IsEqualTo(FederationErrorCode.Unavailable);
    }

    [Test]
    public async Task ReadsExactPackageMemberBytesWithoutUsingTheOuterAssetBase()
    {
        var package = Package(("dir/Image.png", [0, 255]), ("dir/image.png", [42]), ("other.png", [7]));
        var document = await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[dir/Image.png]");
        await Assert.That(document.Base).IsNull();
        using var contents = document.OpenRead();
        await Assert.That(contents.ReadByte()).IsEqualTo(0);
        await Assert.That(contents.ReadByte()).IsEqualTo(255);
        await Assert.That(contents.ReadByte()).IsEqualTo(-1);
        var missing = await Assert.That(async () => await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[dir/IMAGE.png]"))
            .Throws<FederationException>();
        await Assert.That(missing!.Code).IsEqualTo(FederationErrorCode.Unavailable);
    }

    [Test]
    public async Task ResolvesNestedUsdzMembersFromTheCapturedOuterPackage()
    {
        var inner = Package(("dir/Image.png", [0, 255]));
        using var innerStream = inner.Document.OpenRead();
        using var innerBytes = new MemoryStream();
        await innerStream.CopyToAsync(innerBytes);
        var outer = Package(("areas/Inner.usdz", innerBytes.ToArray()));
        const string identifier = "pkg.usdz[areas/Inner.usdz[dir/Image.png]]";
        var totalBytes = (long)outer.Document.Length + inner.Document.Length + 2;

        var result = await OpenUsdDeclaredClosure.ResolveAssetAsync(identifier, [outer],
            new(new FederationReadLimits(maxResultBytes: 2, maxTotalBytes: totalBytes)));
        await Assert.That(result.AssetIdentifier).IsEqualTo(identifier);
        await Assert.That(result.Source).IsSameReferenceAs(outer);
        await Assert.That(result.Document.Base).IsNull();
        using var contents = result.Document.OpenRead();
        await Assert.That(contents.ReadByte()).IsEqualTo(0);
        await Assert.That(contents.ReadByte()).IsEqualTo(255);
        await Assert.That(contents.ReadByte()).IsEqualTo(-1);
        var tooManyBytes = await Assert.That(async () => await OpenUsdDeclaredClosure.ResolveAssetAsync(identifier,
            [outer], new(new FederationReadLimits(maxTotalBytes: totalBytes - 1)))).Throws<FederationException>();
        await Assert.That(tooManyBytes!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var limited = await Assert.That(async () => await OpenUsdDeclaredClosure.ResolveAssetAsync(
            identifier, [outer], new(new FederationReadLimits(maxDepth: 1)))).Throws<FederationException>();
        await Assert.That(limited!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var wrongCase = await Assert.That(async () => await OpenUsdDeclaredClosure.ResolveAssetAsync(
            "pkg.usdz[areas/inner.usdz[dir/Image.png]]", [outer])).Throws<FederationException>();
        await Assert.That(wrongCase!.Code).IsEqualTo(FederationErrorCode.Unavailable);
    }

    [Test]
    [Arguments("duplicate", FederationErrorCode.InvalidPackage)]
    [Arguments("duplicate other member", FederationErrorCode.InvalidPackage)]
    [Arguments("bad nesting", FederationErrorCode.InvalidPackage)]
    [Arguments("limit", FederationErrorCode.LimitExceeded)]
    [Arguments("malformed", FederationErrorCode.IntegrityError)]
    public async Task RejectsAmbiguityNestedSelectorsLimitsAndMalformedPackageBytes(string scenario, FederationErrorCode code)
    {
        var package = scenario switch
        {
            "duplicate" => Package(("target.png", [1]), ("target.png", [2])),
            "duplicate other member" => Package(("target.png", [1]), ("other.png", [2]), ("other.png", [3])),
            "malformed" => Package() with { Document = new FederationDocument("not an archive"u8) },
            _ => Package(("target.png", [1, 2]))
        };
        var budget = scenario == "limit" ? new FederationReadBudget(new(maxResultBytes: 1)) : null;
        var requested = scenario == "bad nesting" ? "pkg.usdz[nested.usdz[target.png]x]" : "pkg.usdz[target.png]";
        var failure = await Assert.That(async () => await OpenUsdPackageMembers.ReadAsync(package, requested, budget))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(code);
    }

    [Test]
    public async Task PackageMemberChecksumWorkIsChargedBeforeReadingTheMember()
    {
        const string identifier = "pkg.usdz[image.png]";
        var emptyBudget = new FederationReadBudget();
        _ = await OpenUsdPackageMembers.ReadAsync(Package(("image.png", [])), identifier, emptyBudget);

        var bytes = new byte[4096];
        bytes[^1] = 42;
        var package = Package(("image.png", bytes));
        var requiredWork = emptyBudget.Work + bytes.Length;
        var exactBudget = new FederationReadBudget(new(maxWork: requiredWork));
        var member = await OpenUsdPackageMembers.ReadAsync(package, identifier, exactBudget);
        await Assert.That(member.CopyBytes().SequenceEqual(bytes)).IsTrue();
        await Assert.That(exactBudget.Work).IsEqualTo(requiredWork);

        var shortBudget = new FederationReadBudget(new(maxWork: requiredWork - 1));
        var failure = await Assert.That(async () => await OpenUsdPackageMembers.ReadAsync(package, identifier, shortBudget))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(shortBudget.BytesRead).IsEqualTo(package.Document.Length);
    }

    private static OpenUsdAcquiredArtifact Package(params (string Name, byte[] Bytes)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipOutputStream(stream) { IsStreamOwner = false, UseZip64 = UseZip64.Off })
        {
            foreach (var (name, bytes) in entries)
            {
                var unpaddedOffset = stream.Position + 30 + Encoding.UTF8.GetByteCount(name);
                var padding = (int)((64 - unpaddedOffset % 64) % 64);
                if (padding is > 0 and < 4) { padding += 64; }
                var extra = new byte[padding];
                if (padding >= 4)
                {
                    extra[0] = 0x86;
                    extra[1] = 0x19;
                    extra[2] = (byte)(padding - 4);
                }
                var entry = new ZipEntry(name)
                {
                    Size = bytes.Length,
                    CompressionMethod = CompressionMethod.Stored,
                    IsUnicodeText = true,
                    ExtraData = extra
                };
                zip.PutNextEntry(entry);
                zip.Write(bytes);
                zip.CloseEntry();
            }
        }
        return new(Version("pkg.usdz", "package", "Package"),
            new FederationDocument(stream.ToArray(), documentBase: "https://assets.example/pkg.usdz"));
    }

    [Test]
    [Arguments("absent")]
    [Arguments("empty")]
    [Arguments("runtime")]
    [Arguments("inconsistent")]
    public async Task CompositionDistinguishesAbsentAndEmptyDeclarationsAndChecksRuntimeArcs(string scenario)
    {
        var root = Version("root.usda", "root", "RootLayer", scenario is "absent" or "empty"
            ? [] : ["runtime.usda"]) with { DependsOnDeclared = scenario != "absent" };
        var child = Version("runtime.usda", "runtime", "Reference");
        OpenUsdAcquiredArtifact[] inventory =
        [
            new(root, new FederationDocument("root"u8)),
            new(child, new FederationDocument("child"u8))
        ];
        ValueTask<OpenUsdComposition> Prepare() => OpenUsdDeclaredClosure.PrepareCompositionAsync(null, inventory,
            (artifact, _) => ValueTask.FromResult<IReadOnlyList<string>>(artifact.Version.AssetKind == "RootLayer"
                ? ["search:dynamic"] : []),
            (reference, _) => scenario == "inconsistent" ? "different.usda" : "runtime.usda");
        if (scenario is "empty" or "inconsistent")
        {
            var failure = await Assert.That(async () => await Prepare()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            return;
        }
        var result = await Prepare();
        await Assert.That(result.Resolve("root.usda", "search:dynamic").Document).IsEqualTo(inventory[1].Document);
        var denied = await Assert.That(() => result.Resolve("root.usda", "runtime.usda")).Throws<FederationException>();
        await Assert.That(denied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    [Test]
    [Arguments("ordered")]
    [Arguments("reversed")]
    [Arguments("missing")]
    [Arguments("external")]
    [Arguments("undeclared")]
    public async Task NativeSublayersAreCheckedInAuthoredOrderAndConfinedToCapturedSuppliers(string scenario)
    {
        var python = Environment.GetEnvironmentVariable("XREGISTRY_TEST_OPENUSD_PYTHON");
        if (string.IsNullOrEmpty(python)) { throw new SkipTestException("Set XREGISTRY_TEST_OPENUSD_PYTHON to a Python executable with pxr installed."); }
        var rootText = scenario == "external"
            ? "#usda 1.0\n(subLayers = [@./b.usda@, @https://outside.invalid/a.usda@])"
            : "#usda 1.0\n(subLayers = [@./b.usda@, @./a.usda@])";
        string[] declared = scenario switch
        {
            "reversed" => ["scene/a.usda", "scene/b.usda"],
            "undeclared" => [],
            _ => ["scene/b.usda", "scene/a.usda"]
        };
        var root = Version("scene/root.usda", "root", "RootLayer", declared) with
        {
            DependsOnDeclared = scenario != "undeclared"
        };
        var captured = new List<OpenUsdAcquiredArtifact>
        {
            new(root, new FederationDocument(Encoding.UTF8.GetBytes(rootText))),
            new(Version("scene/a.usda", "a", "SubLayer"), new FederationDocument("#usda 1.0\n"u8)),
            new(Version("scene/b.usda", "b", "SubLayer", "scene/nested.usda"),
                new FederationDocument("#usda 1.0\n(subLayers = [@./nested.usda@])"u8))
        };
        if (scenario != "missing")
        {
            captured.Add(new(Version("scene/nested.usda", "nested", "SubLayer"), new FederationDocument("#usda 1.0\n"u8)));
        }
        var budget = new FederationReadBudget();
        var inspected = new List<string>();
        async ValueTask<IReadOnlyList<string>> Inspect(OpenUsdAcquiredArtifact artifact, CancellationToken token)
        {
            inspected.Add(artifact.Version.AssetIdentifier);
            return await ReadFixtureArcsAsync(python, artifact.Document, token);
        }
        ValueTask<OpenUsdComposition> Prepare() => OpenUsdDeclaredClosure.PrepareCompositionAsync(
            "scene/root.usda", captured, Inspect, (reference, _) => reference, budget);
        if (scenario is "ordered" or "undeclared")
        {
            var composition = await Prepare();
            await Assert.That(string.Join(',', inspected)).IsEqualTo("scene/root.usda,scene/b.usda,scene/a.usda,scene/nested.usda");
            var child = composition.Resolve(root.AssetIdentifier, "./b.usda");
            await Assert.That(child.Source.Version.VersionXid).IsEqualTo(captured[2].Version.VersionXid);
            await Assert.That(composition.Resolve(child.AssetIdentifier, "./nested.usda").Document).IsEqualTo(captured[3].Document);
            var denied = await Assert.That(() => composition.Resolve(root.AssetIdentifier, "./nested.usda")).Throws<FederationException>();
            await Assert.That(denied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        }
        else
        {
            var error = await Assert.That(async () => await Prepare()).Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(scenario == "missing"
                ? FederationErrorCode.Unavailable : FederationErrorCode.InvalidPackage);
            await Assert.That(inspected.Count).IsEqualTo(scenario == "missing" ? 0 : 1);
        }
        await Assert.That(budget.Requests).IsZero();
    }

    private static async Task<string[]> ReadFixtureArcsAsync(string python, FederationDocument document, CancellationToken token)
    {
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("""
            import json, sys
            from pxr import Sdf
            layer = Sdf.Layer.CreateAnonymous('.usda')
            layer.ImportFromString(sys.stdin.buffer.read().decode('utf-8'))
            refs = [r.assetPath for p in layer.rootPrims for r in p.referenceList.GetAppliedItems() if r.assetPath]
            print(json.dumps(list(layer.subLayerPaths) + refs))
            """);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Native OpenUSD inspector did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            using var input = document.OpenRead();
            await input.CopyToAsync(process.StandardInput.BaseStream, timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) { throw new InvalidOperationException("Native OpenUSD inspection failed: " + await errors); }
            return JsonSerializer.Deserialize(await output, FederationTestJsonSerializerContext.Default.StringArray)
                ?? throw new InvalidOperationException("Missing native sublayer inventory.");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NativeOpenUsdCompositionResolvesAPrimFromAnAcquiredLayer(bool packaged)
    {
        var python = Environment.GetEnvironmentVariable("XREGISTRY_TEST_OPENUSD_PYTHON");
        if (string.IsNullOrEmpty(python))
        {
            throw new SkipTestException("Set XREGISTRY_TEST_OPENUSD_PYTHON to a Python executable with pxr installed.");
        }
        const string rootUrl = "https://assets.example/container/root.usda";
        var root = new FederationDocument(packaged ? """
            #usda 1.0
            def Xform "Scene" (
                references = @pkg.usdz[scene.usda]@</Parts>
            ) {}
            """u8 : """
            #usda 1.0
            (subLayers = [@child.usda@])
            def Xform "Scene" {}
            """u8, documentBase: rootUrl);
        var childBytes = packaged ? """
            #usda 1.0
            def Xform "Parts" {
                def Xform "Sensor" {}
                def Xform "sensor" {}
                def Xform "absent" {}
                def Xform "Temperature" {}
            }
            """u8.ToArray() : """
            #usda 1.0
            over "Scene" {
                def Xform "Sensor" {}
                def Xform "sensor" {}
                def Xform "absent" {}
                def Xform "Temperature" {}
            }
            """u8.ToArray();
        var child = new FederationDocument(childBytes);
        var package = packaged ? Package(("scene.usda", childBytes)).Document : null;
        var source = new OpenUsdSource(false, packagedChild: package, scene: (root, child));
        var descriptor = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/site/descriptors/scene/versions/1","descriptorid":"scene","versionid":"1","usdasset":{
              "geometry":{"url":"https://assets.example/container/root.usda","primpath":"/Scene","fieldmode":"byname",
                "fieldmappings":[{"field":"/sensor","prim":"Sensor"},{"field":"/absent","prim":"Absent"}]}
            }}
            """);
        var result = await DescriptorOpenUsdAssociations.ResolveFromContainerAsync(descriptor,
            RegistryJson.Parse("""{"sensor":1,"absent":2,"Temperature":3,"temperature":4}"""),
            (_, _) => ValueTask.FromResult<FederationDocument?>(root),
            new(source, null, [OpenUsdSource.Root, OpenUsdSource.Child]), Compose, namedEntry: "geometry");

        await Assert.That(result.Fields.SequenceEqual(
            [new("/sensor", "/Scene/Sensor"), new("/Temperature", "/Scene/Temperature")])).IsTrue();
        await Assert.That(result.UnresolvedFields.Single()).IsEqualTo(new DescriptorOpenUsdFieldAssociation("/absent", "/Scene/Absent"));
        return;

        async ValueTask<IDescriptorOpenUsdStage?> Compose(DescriptorOpenUsdAsset asset,
            IReadOnlyList<OpenUsdAcquiredArtifact> closure, CancellationToken token)
        {
            var admitted = await OpenUsdDeclaredClosure.PrepareCompositionAsync("root.usda", closure,
                async (item, ct) => item.Version.IsUsdz ? [] : await ReadFixtureArcsAsync(python, item.Document, ct),
                (reference, _) => reference, cancellationToken: token);
            var scratch = Directory.CreateTempSubdirectory("xreg-openusd-native-");
            var rootPath = Path.Combine(scratch.FullName, "root.usda");
            var childName = packaged ? "pkg.usdz" : "child.usda";
            var childPath = Path.Combine(scratch.FullName, childName);
            try
            {
                await WriteAsync(rootPath, admitted.Root.Document, token);
                var linked = admitted.Resolve("root.usda", packaged ? "pkg.usdz[scene.usda]" : childName);
                await WriteAsync(childPath, linked.Source.Document, token);
                var start = new ProcessStartInfo(python) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add("-B");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("""
                    import json, sys
                    from pxr import Usd
                    stage = Usd.Stage.Open(sys.argv[1])
                    print(json.dumps([str(prim.GetPath()) for prim in stage.Traverse()]))
                    """);
                start.ArgumentList.Add(rootPath);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Native OpenUSD probe did not start.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                    if (process.ExitCode != 0)
                    {
                        throw new InvalidOperationException("Native OpenUSD probe failed: " + await errors);
                    }
                    return new NativePrimSnapshot(JsonSerializer.Deserialize(await output,
                        FederationTestJsonSerializerContext.Default.StringArray)
                        ?? throw new InvalidOperationException("Native OpenUSD probe returned no prim inventory."));
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await process.WaitForExitAsync(cleanupTimeout.Token);
                    }
                }
            }
            finally
            {
                File.Delete(rootPath);
                File.Delete(childPath);
                scratch.Delete();
            }
        }

        static async Task WriteAsync(string path, FederationDocument document, CancellationToken token)
        {
            using var input = document.OpenRead();
            await using var output = File.Create(path);
            await input.CopyToAsync(output, token);
        }
    }

    private sealed class NativePrimSnapshot(string[] paths) : IDescriptorOpenUsdStage
    {
        private readonly HashSet<string> _paths = new(paths, StringComparer.Ordinal);
        public bool ContainsPrim(string absolutePath) => _paths.Contains(absolutePath);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Test]
    [Arguments("matched")]
    [Arguments("default-matched")]
    [Arguments("default-missing")]
    [Arguments("bytes")]
    [Arguments("base")]
    [Arguments("media-match")]
    [Arguments("media-conflict")]
    [Arguments("trusted")]
    [Arguments("untrusted-child")]
    public async Task ComposesOnlyWhenTheDescriptorRootMatchesTheVerifiedContainer(string scenario)
    {
        var useDefault = scenario is "default-matched" or "default-missing";
        var matched = scenario is "matched" or "default-matched" or "media-match" or "trusted";
        var source = new OpenUsdSource(false, rootBase: "https://assets.example/container/root.usda",
            defaultVersion: scenario == "default-matched" ? "3" : null,
            rootContentType: scenario.StartsWith("media-", StringComparison.Ordinal) ? "model/vnd.usda" : null);
        var descriptor = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/site/descriptors/scene/versions/1","descriptorid":"scene","versionid":"1","usdasset":{
              "geometry":{"url":"https://assets.example/container/root.usda","primpath":"/Scene"}
            }}
            """);
        var stage = new RootStage();
        var composed = 0;
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var checkedVersions = new List<string>();
        var signatures = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [OpenUsdSource.Root] = publisher.SignData("root"u8.ToArray(), HashAlgorithmName.SHA256),
            [OpenUsdSource.Child] = (scenario == "untrusted-child" ? other : publisher)
                .SignData("child"u8.ToArray(), HashAlgorithmName.SHA256)
        };
        ValueTask<bool> Verify(OpenUsdAcquiredArtifact artifact, CancellationToken token)
        {
            checkedVersions.Add(artifact.Version.VersionXid);
            using var stream = artifact.Document.OpenRead();
            return ValueTask.FromResult(publisher.VerifyData(stream, signatures[artifact.Version.VersionXid], HashAlgorithmName.SHA256));
        }
        ValueTask<DescriptorOpenUsdAssociationResult> Resolve() => DescriptorOpenUsdAssociations.ResolveFromContainerAsync(
            descriptor, RegistryJson.Parse("{}"),
            (_, _) => ValueTask.FromResult<FederationDocument?>(new FederationDocument(scenario == "bytes" ? "bad!"u8 :
                useDefault ? "root3"u8 : "root"u8,
                contentType: scenario switch
                {
                    "media-match" => "Model/Vnd.Usda",
                    "media-conflict" => "model/vnd.usdc",
                    _ => null
                },
                documentBase: scenario == "base" ? "https://assets.example/other/root.usda" : null)),
            new(source, "root.usda", [useDefault ? OpenUsdSource.RootResource : OpenUsdSource.Root, OpenUsdSource.Child])
            {
                VerifyProvenance = scenario is "trusted" or "untrusted-child" ? Verify : null
            },
            async (root, closure, _) =>
            {
                composed++;
                await Assert.That(root.EntryName).IsEqualTo("geometry");
                await Assert.That(closure[0].Version.VersionXid)
                    .IsEqualTo(useDefault ? OpenUsdSource.RootResource + "/versions/3" : OpenUsdSource.Root);
                await Assert.That(closure[1].Version.VersionXid).IsEqualTo(OpenUsdSource.Child);
                await Assert.That(closure[1].Version.Digest).IsEqualTo(Hex(SHA256.HashData("child"u8)));
                return stage;
            }, namedEntry: "geometry");
        if (matched)
        {
            await Assert.That((await Resolve()).AnchorPrim).IsEqualTo("/Scene");
            await Assert.That(stage.Disposed).IsTrue();
        }
        else
        {
            var failure = await Assert.That(async () => await Resolve()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(scenario switch
            {
                "default-missing" => FederationErrorCode.InvalidPackage,
                "untrusted-child" => FederationErrorCode.PolicyDenied,
                _ => FederationErrorCode.IntegrityError
            });
        }
        if (scenario is "trusted" or "untrusted-child")
        {
            await Assert.That(checkedVersions.SequenceEqual([OpenUsdSource.Root, OpenUsdSource.Child])).IsTrue();
        }
        await Assert.That(composed).IsEqualTo(matched ? 1 : 0);
    }

    [Test]
    [Arguments("relative.usda", null)]
    [Arguments(null, "relative.usda")]
    public async Task AcquiredArtifactCannotReturnAnUnusableBaseOrOrigin(string? documentBase, string? documentOrigin)
    {
        var root = Version("root.usda", "root", "RootLayer");
        var document = new FederationDocument("#usda 1.0"u8, documentBase: documentBase, documentOrigin: documentOrigin);
        var acquireError = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireAsync(null, [root],
            (_, _) => ValueTask.FromResult<FederationDocument?>(document))).Throws<FederationException>();
        await Assert.That(acquireError!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var resolveError = await Assert.That(async () =>
            await OpenUsdDeclaredClosure.ResolveAssetAsync("root.usda", [new(root, document)])).Throws<FederationException>();
        await Assert.That(resolveError!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("verified")]
    [Arguments("modeled-url")]
    [Arguments("explicit-document-base")]
    [Arguments("unapproved")]
    [Arguments("mismatch")]
    [Arguments("mismatch-without-resolver")]
    [Arguments("undeclared-external")]
    [Arguments("local-instead-of-delegated")]
    [Arguments("local-instead-of-delegated-without-resolver")]
    [Arguments("corrupt")]
    [Arguments("wrong-size-without-origin")]
    [Arguments("oci-verified")]
    [Arguments("oci-corrupt")]
    [Arguments("declared-over-budget")]
    public async Task DelegatedAcquisitionRequiresExplicitPolicyAndChecksTheCapturedReferenceAndIntegrity(string scenario)
    {
        var source = new OpenUsdSource(false, external: true,
            mismatchedReference: scenario is "mismatch" or "mismatch-without-resolver",
            useModeledUrl: scenario == "modeled-url",
            localBytesForExternal: scenario.StartsWith("local-instead-of-delegated", StringComparison.Ordinal),
            omitExternalUrl: scenario == "undeclared-external", ociDigest: scenario is "oci-verified" or "oci-corrupt");
        var calls = 0;
        ValueTask<FederationDocument?> Resolve(string reference, string? documentBase, CancellationToken _)
        {
            if (reference != "child%2Ffile.usda" || documentBase != "https://assets.example/container/")
            {
                throw new InvalidOperationException("The captured reference must reach the policy unchanged.");
            }
            calls++;
            return ValueTask.FromResult<FederationDocument?>(new FederationDocument(
                scenario == "wrong-size-without-origin" ? "bad"u8 : scenario is "corrupt" or "oci-corrupt" ? "wrong"u8 : "child"u8,
                documentBase: scenario == "explicit-document-base" ? "https://assets.example/authored/child.usda" : null,
                documentOrigin: scenario == "wrong-size-without-origin" ? null : "https://cdn.example/child.usda"));
        }
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() => OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child],
            budget: scenario == "declared-over-budget" ? new(new FederationReadLimits(maxResultBytes: 8)) : null,
            resolveExternal: scenario is "unapproved" or "local-instead-of-delegated-without-resolver" or "mismatch-without-resolver" or
                "undeclared-external" ? null : Resolve);
        if (scenario is "verified" or "oci-verified" or "modeled-url" or "explicit-document-base")
        {
            var result = await Acquire();
            await Assert.That(result[1].Document.Base).IsEqualTo(scenario == "explicit-document-base" ?
                "https://assets.example/authored/child.usda" : "https://cdn.example/child.usda");
            await Assert.That(result[1].Document.Origin).IsEqualTo("https://cdn.example/child.usda");
        }
        else
        {
            var error = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(scenario switch
            {
                "mismatch" or "mismatch-without-resolver" or "undeclared-external" or
                    "local-instead-of-delegated" or "local-instead-of-delegated-without-resolver" =>
                    FederationErrorCode.InconsistentSnapshot,
                "corrupt" or "oci-corrupt" or "wrong-size-without-origin" => FederationErrorCode.IntegrityError,
                "declared-over-budget" => FederationErrorCode.LimitExceeded,
                _ => FederationErrorCode.Unavailable
            });
        }
        await Assert.That(calls).IsEqualTo(scenario is "verified" or "oci-verified" or "oci-corrupt" or "modeled-url" or "corrupt" or
            "wrong-size-without-origin" or "explicit-document-base" ? 1 : 0);
    }

    [Test]
    public async Task DelegatedAcquisitionChecksRemainingSharedBytesBeforeResolvingAPinnedAsset()
    {
        var baseline = new FederationReadBudget();
        long bytesBeforeResolution = 0;
        var closure = await OpenUsdDeclaredClosure.AcquireFromSourceAsync(new OpenUsdSource(false, external: true),
            "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child], budget: baseline, resolveExternal: (_, _, _) =>
            {
                bytesBeforeResolution = baseline.BytesRead;
                return ValueTask.FromResult<FederationDocument?>(new("child"u8, documentOrigin: "https://cdn.example/child.usda"));
            });
        var size = closure[1].Document.Length;
        await Assert.That(bytesBeforeResolution).IsGreaterThan(0L);

        var calls = 0;
        var shortBudget = new FederationReadBudget(new(maxTotalBytes: bytesBeforeResolution + size - 1));
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            new OpenUsdSource(false, external: true), "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child],
            budget: shortBudget, resolveExternal: (_, _, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(shortBudget.BytesRead).IsEqualTo(bytesBeforeResolution);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task DelegatedAcquisitionStopsWaitingForAnExternalResolverOnCancellation()
    {
        var source = new OpenUsdSource(false, external: true);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<FederationDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquisition = OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child],
            resolveExternal: (_, _, token) =>
            {
                if (token != cancellation.Token) { throw new InvalidOperationException("The resolver received a different token."); }
                entered.SetResult();
                return new(pending.Task);
            }, cancellationToken: cancellation.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            var failure = await Assert.That(async () => await acquisition.WaitAsync(TimeSpan.FromSeconds(5)))
                .Throws<OperationCanceledException>();
            await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
            await Assert.That(pending.Task.IsCompleted).IsFalse();
        }
        finally
        {
            pending.TrySetResult(null);
        }
    }

    [Test]
    [Arguments("relative-without-base")]
    [Arguments("size-without-digest")]
    public async Task DelegatedClosureValidatesCapturedDescriptorEvenWithoutAnExternalResolver(string scenario)
    {
        var source = new OpenUsdSource(false, external: true, externalDescriptorFault: scenario);
        var error = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child])).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).Contains(scenario == "relative-without-base" ? "captured base" : "sha256");
        await Assert.That(source.Requests.Count(request => request.Operation == FederationOperation.Document &&
            request.Target == OpenUsdSource.Child)).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UsesSourceVersionMetadataAndRejectsCrossContextDocumentSubstitution(bool substituteContext)
    {
        var source = new OpenUsdSource(substituteContext);
        if (substituteContext)
        {
            var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSourceAsync(
                source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child])).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var artifacts = await OpenUsdDeclaredClosure.AcquireFromSourceAsync(source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child]);
            await Assert.That(artifacts[1].Version.VersionXid).IsEqualTo(OpenUsdSource.Child);
            await Assert.That(artifacts[1].Version.Digest).IsEqualTo(Hex(SHA256.HashData("child"u8)));
        }
        await Assert.That(string.Join(",", source.Requests.Select(static request => $"{request.Operation}:{request.Target}")))
            .IsEqualTo($"Entity:{OpenUsdSource.Root},Entity:{OpenUsdSource.Child},Document:{OpenUsdSource.Root},Document:{OpenUsdSource.Child}" +
                (substituteContext ? "" : $",Entity:{OpenUsdSource.Root},Entity:{OpenUsdSource.Child}"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClosureRechecksExactVersionMetadataOnlyOnMutableSources(bool immutable)
    {
        var source = new OpenUsdSource(false, changeChildMetadata: true, immutable: immutable);
        async Task<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            await OpenUsdDeclaredClosure.AcquireFromSourceAsync(source, "root.usda", [OpenUsdSource.Root, OpenUsdSource.Child]);

        if (immutable)
        {
            await Assert.That((await Acquire()).Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(failure.Message).Contains("Version metadata changed");
        }
        await Assert.That(source.Requests.Count(request => request.Operation == FederationOperation.Entity &&
            request.Target == OpenUsdSource.Child)).IsEqualTo(immutable ? 1 : 2);
        await Assert.That(source.Requests.Count(request => request.Operation == FederationOperation.Document &&
            request.Target == OpenUsdSource.Child)).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancelingClosureDoesNotWaitForAnUnresponsiveMetadataRead(bool recheck)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var targetReads = 0;
        var source = new OpenUsdSource(false)
        {
            DelayRead = async request =>
            {
                if (request.Operation == FederationOperation.Entity &&
                    request.Target == (recheck ? OpenUsdSource.Child : OpenUsdSource.Root) &&
                    Interlocked.Increment(ref targetReads) == (recheck ? 2 : 1))
                {
                    entered.SetResult();
                    await release.Task;
                }
            }
        };
        using var cancellation = new CancellationTokenSource();
        var operation = OpenUsdDeclaredClosure.AcquireFromSourceAsync(source, "root.usda",
            [OpenUsdSource.Root, OpenUsdSource.Child], cancellationToken: cancellation.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.That(async () => await operation.WaitAsync(TimeSpan.FromSeconds(2))).Throws<OperationCanceledException>();
            await Assert.That(release.Task.IsCompleted).IsFalse();
        }
        finally
        {
            release.TrySetResult();
            if (!operation.IsCompleted)
            {
                using var delayCancellation = new CancellationTokenSource();
                await Task.WhenAny(operation, Task.Delay(2000, delayCancellation.Token));
                delayCancellation.Cancel();
            }
        }
        await Assert.That(source.Requests.Count(request => request.Operation == FederationOperation.Document)).IsEqualTo(recheck ? 2 : 0);
    }

    [Test]
    [Arguments(false, FederationErrorCode.NotFound, 404, FederationErrorCode.InconsistentSnapshot)]
    [Arguments(true, FederationErrorCode.Unavailable, 503, FederationErrorCode.InconsistentSnapshot)]
    [Arguments(false, FederationErrorCode.PolicyDenied, 403, FederationErrorCode.PolicyDenied)]
    [Arguments(true, FederationErrorCode.PolicyDenied, 403, FederationErrorCode.PolicyDenied)]
    public async Task ClosureRecheckPreservesDenialAndReportsMissingEvidenceAsInconsistent(bool resourceMeta,
        FederationErrorCode underlying, int status, FederationErrorCode expected)
    {
        var target = resourceMeta ? OpenUsdSource.RootResource + "/meta" : OpenUsdSource.Child;
        var original = new FederationException(underlying, "The selected source rejected the recheck.", "source-rejected")
        {
            HttpStatusCode = status,
            HttpTransactionId = "recheck",
            HttpProblemDetails = RegistryJson.Parse("""{"detail":"recheck rejected"}""").RootElement
        };
        var source = new OpenUsdSource(false, defaultVersion: "3")
        {
            BeforeRead = (request, history) =>
            {
                if (request.Operation == FederationOperation.Entity && request.Target == target &&
                    history.Any(previous => previous.Operation == FederationOperation.Document))
                {
                    throw original;
                }
            }
        };
        string[] selections = [resourceMeta ? OpenUsdSource.RootResource : OpenUsdSource.Root, OpenUsdSource.Child];
        var failure = await Assert.That(async () =>
            await OpenUsdDeclaredClosure.AcquireFromSelectionsAsync(source, "root.usda", selections)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(expected);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(status);
        await Assert.That(failure.HttpTransactionId).IsEqualTo("recheck");
        await Assert.That(failure.HttpProblemDetails.GetProperty("detail").GetString()).IsEqualTo("recheck rejected");
        await Assert.That(ReferenceEquals(expected == FederationErrorCode.PolicyDenied ? failure : failure.InnerException, original))
            .IsTrue();
        await Assert.That(source.Requests.Count(request => request.Operation == FederationOperation.Document)).IsEqualTo(2);
        await Assert.That(source.Requests.Count(request => request.Operation == FederationOperation.Entity && request.Target == target))
            .IsEqualTo(2);
        await Assert.That(source.Requests[^1].Target).IsEqualTo(target);
    }

    [Test]
    [Arguments("USDZ/1.0")]
    [Arguments("usdz/1.0")]
    public async Task CapturedUsdzFormatSupportsPackageReferencesIndependentlyOfAssetKind(string format)
    {
        var package = Package(("scene.usda", "#usda 1.0"u8.ToArray()));
        var source = new OpenUsdSource(false, packagedChild: package.Document) { PackageFormat = format };
        var closure = await OpenUsdDeclaredClosure.AcquireFromSourceAsync(source,
            null, [OpenUsdSource.Root, OpenUsdSource.Child]);
        var result = await OpenUsdDeclaredClosure.ResolveAssetAsync("pkg.usdz[scene.usda]", closure);

        await Assert.That(result.Source.Version.AssetKind).IsEqualTo("Reference");
        await Assert.That(result.Source.Version.Format).IsEqualTo(format);
        await Assert.That(result.Source.Version.VersionXid).IsEqualTo(OpenUsdSource.Child);
        using var contents = result.Document.OpenRead();
        await Assert.That(contents.ReadByte()).IsEqualTo((int)'#');
    }

    [Test]
    [Arguments("aligned")]
    [Arguments("duplicate")]
    [Arguments("not a USDZ ZIP")]
    [Arguments("")]
    public async Task AcquiringAPackageDirectlyChecksItsStorageLayout(string scenario)
    {
        var root = Version("root.usda", "root", "RootLayer", "pkg.usdz");
        var package = Package(("scene.usda", "#usda 1.0"u8.ToArray()));
        var document = scenario switch
        {
            "aligned" => package.Document,
            "duplicate" => Package(("scene.usda", "#usda 1.0"u8.ToArray()),
                ("scene.usda", "#usda 1.0"u8.ToArray())).Document,
            _ => new FederationDocument(Encoding.UTF8.GetBytes(scenario))
        };
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            OpenUsdDeclaredClosure.AcquireAsync("root.usda", [root, package.Version], (xid, _) =>
                ValueTask.FromResult<FederationDocument?>(xid == root.VersionXid
                    ? new FederationDocument("#usda 1.0"u8) : document));

        if (scenario == "aligned")
        {
            var closure = await Acquire();
            await Assert.That(closure.Single(item => item.Version.AssetKind == "Package").Document)
                .IsSameReferenceAs(document);
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(scenario == "duplicate"
                ? FederationErrorCode.InvalidPackage : FederationErrorCode.IntegrityError);
        }
    }

    [Test]
    [Arguments("a.png", -1, FederationErrorCode.LimitExceeded)]
    [Arguments("a.png", 0, null)]
    [Arguments("absent.png", 0, FederationErrorCode.Unavailable)]
    public async Task DeclaredClosurePreflightsSiblingPackageMembersBeforeReadingPayloads(
        string second, int adjustment, FederationErrorCode? error)
    {
        var root = Version("root.usda", "root", "RootLayer", "pkg.usdz[b.png]", $"pkg.usdz[{second}]");
        var package = Package(("b.png", [1, 2]), ("a.png", [3, 4, 5]));
        var outerBytes = "root"u8.Length + package.Document.Length;
        var budget = new FederationReadBudget(new(maxTotalBytes: outerBytes + 5 + adjustment));
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            OpenUsdDeclaredClosure.AcquireAsync(null, [root, package.Version], (xid, _) =>
                ValueTask.FromResult<FederationDocument?>(xid == root.VersionXid ? new("root"u8) : package.Document), budget);

        if (error is { } expected)
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(expected);
            await Assert.That(budget.BytesRead).IsEqualTo(outerBytes);
        }
        else
        {
            await Assert.That((await Acquire()).Count).IsEqualTo(2);
            await Assert.That(budget.BytesRead).IsEqualTo(outerBytes + 5);
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task DeclaredClosureKeepsTheByteBudgetForPendingOuterSiblings(int adjustment)
    {
        var root = Version("root.usda", "root", "RootLayer", "pkg.usdz[inner.usdz[a.png]]", "pkg.usdz[b.png]");
        var inner = Package(("a.png", [1, 2]));
        var outer = Package(("inner.usdz", inner.Document.ExactBytes.ToArray()), ("b.png", [3, 4, 5, 6]));
        var archiveBytes = "root"u8.Length + outer.Document.Length + inner.Document.Length;
        var budget = new FederationReadBudget(new(maxTotalBytes: archiveBytes + 6 + adjustment));
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            OpenUsdDeclaredClosure.AcquireAsync(null, [root, outer.Version], (xid, _) =>
                ValueTask.FromResult<FederationDocument?>(xid == root.VersionXid ? new("root"u8) : outer.Document), budget);

        if (adjustment < 0)
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.BytesRead).IsEqualTo(archiveBytes);
        }
        else
        {
            await Assert.That((await Acquire()).Count).IsEqualTo(2);
            await Assert.That(budget.BytesRead).IsEqualTo(archiveBytes + 6);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UsdzEntryBudgetIsCheckedBeforeReadingTheCentralDirectory(bool zip64, bool sufficientBudget)
    {
        var fixture = Package(("a.png", [1]), ("b.png", [2]));
        var bytes = fixture.Document.CopyBytes();
        var directorySize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 10));
        var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 6));
        if (!sufficientBudget)
        {
            bytes[checked((int)directoryOffset)] = 0;
        }
        if (zip64)
        {
            using var stream = new MemoryStream();
            stream.Write(bytes.AsSpan(0, bytes.Length - 22));
            var footer = stream.Position;
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write(0x06064b50u);
            writer.Write(44UL);
            writer.Write((ushort)45);
            writer.Write((ushort)45);
            writer.Write(0UL);
            writer.Write(2UL);
            writer.Write(2UL);
            writer.Write((ulong)directorySize);
            writer.Write((ulong)directoryOffset);
            writer.Write(0x07064b50u);
            writer.Write(0u);
            writer.Write(footer);
            writer.Write(1u);
            writer.Write(bytes.AsSpan(bytes.Length - 22));
            bytes = stream.ToArray();
        }

        var package = fixture with { Document = new FederationDocument(bytes) };
        var budget = new FederationReadBudget(new(maxObjects: sufficientBudget ? 2 : 1));
        if (sufficientBudget)
        {
            var member = await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[a.png]", budget);
            await Assert.That(Convert.ToHexString(member.CopyBytes())).IsEqualTo("01");
        }
        else
        {
            var failure = await Assert.That(async () =>
                await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[a.png]", budget)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.ObjectsRead).IsEqualTo(0L);

            var admitted = new FederationReadBudget(new(maxObjects: 2));
            var malformed = await Assert.That(async () =>
                await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[a.png]", admitted)).Throws<FederationException>();
            await Assert.That(malformed!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
            await Assert.That(admitted.ObjectsRead).IsEqualTo(2L);
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task DeclaredClosurePreflightsChecksumWorkForAllSelectedSiblings(int delta)
    {
        var root = Version("root.usda", "root", "RootLayer", "pkg.usdz[a.png]", "pkg.usdz[b.png]");
        var package = Package(("a.png", [1]), ("b.png", [2, 3]));
        var baseline = new FederationReadBudget();
        await Acquire(baseline);
        var budget = new FederationReadBudget(new(maxWork: baseline.Work + delta));
        if (delta < 0)
        {
            var failure = await Assert.That(async () => await Acquire(budget)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.BytesRead).IsEqualTo("root"u8.Length + package.Document.Length);
        }
        else
        {
            await Assert.That((await Acquire(budget)).Count).IsEqualTo(2);
            await Assert.That(budget.Work).IsEqualTo(baseline.Work);
            await Assert.That(budget.BytesRead).IsEqualTo(baseline.BytesRead);
        }

        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire(FederationReadBudget readBudget) =>
            OpenUsdDeclaredClosure.AcquireAsync(null, [root, package.Version], (xid, _) =>
                ValueTask.FromResult<FederationDocument?>(xid == root.VersionXid ? new("root"u8) : package.Document),
                readBudget);
    }

    [Test]
    [Arguments(5, false)]
    [Arguments(6, true)]
    public async Task DeclaredClosureChargesASharedNestedArchiveOnce(int objects, bool accepted)
    {
        var root = Version("root.usda", "root", "RootLayer",
            "pkg.usdz[inner.usdz[b.png]]", "pkg.usdz[c.png]", "pkg.usdz[inner.usdz[a.png]]");
        var nested = Package(("a.png", [1]), ("b.png", [2]));
        var package = Package(("c.png", [3]), ("inner.usdz", nested.Document.ExactBytes.ToArray()));
        var budget = new FederationReadBudget(new(maxObjects: objects));
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            OpenUsdDeclaredClosure.AcquireAsync(null, [root, package.Version], (xid, _) =>
                ValueTask.FromResult<FederationDocument?>(xid == root.VersionXid ? new("root"u8) : package.Document), budget);

        if (accepted)
        {
            await Assert.That((await Acquire()).Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        await Assert.That(budget.ObjectsRead).IsEqualTo(accepted ? objects : 4L);
        await Assert.That(budget.BytesRead)
            .IsEqualTo("root"u8.Length + package.Document.Length + nested.Document.Length + (accepted ? 3 : 0));
    }

    [Test]
    [Arguments(4, false)]
    [Arguments(5, true)]
    public async Task DeclaredClosureChargesOneArchiveInventoryForSeveralDirectMembers(int objects, bool accepted)
    {
        var root = Version("root.usda", "root", "RootLayer", "pkg.usdz[b.png]", "pkg.usdz[a.png]");
        var package = Package(("a.png", [1]), ("b.png", [2]), ("unused.png", [3]));
        var budget = new FederationReadBudget(new(maxObjects: objects));
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            OpenUsdDeclaredClosure.AcquireAsync(null, [root, package.Version], (xid, _) =>
                ValueTask.FromResult<FederationDocument?>(xid == root.VersionXid ? new("root"u8) : package.Document), budget);

        if (accepted)
        {
            await Assert.That((await Acquire()).Count).IsEqualTo(2);
            await Assert.That(budget.BytesRead).IsEqualTo("root"u8.Length + package.Document.Length + 2);
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.BytesRead).IsEqualTo("root"u8.Length + package.Document.Length);
        }
        await Assert.That(budget.ObjectsRead).IsEqualTo(accepted ? objects : 2L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeclaredClosureVerifiesTheLastChunkOfAStoredPackageMember(bool corruptTail)
    {
        var root = Version("root.usda", "root", "RootLayer", "pkg.usdz[image.png]");
        var content = new byte[24 * 1024 + 17];
        "unique-image-tail"u8.CopyTo(content.AsSpan(content.Length - 17));
        var package = Package(("image.png", content));
        var document = package.Document;
        if (corruptTail)
        {
            var bytes = document.ExactBytes.ToArray();
            var offset = bytes.AsSpan().IndexOf("unique-image-tail"u8);
            await Assert.That(offset >= 0).IsTrue();
            bytes[offset] ^= 1;
            document = new FederationDocument(bytes);
        }
        var budget = new FederationReadBudget();
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            OpenUsdDeclaredClosure.AcquireAsync(null, [root, package.Version], (xid, _) =>
                ValueTask.FromResult<FederationDocument?>(xid == root.VersionXid ? new("root"u8) : document), budget);

        if (corruptTail)
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
            await Assert.That(failure.Message).Contains("CRC-32");
            var extraction = await Assert.That(async () =>
                await OpenUsdPackageMembers.ReadAsync(package with { Document = document }, "pkg.usdz[image.png]"))
                .Throws<FederationException>();
            await Assert.That(extraction!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
            await Assert.That(extraction.Message).Contains("CRC-32");
        }
        else
        {
            var closure = await Acquire();
            await Assert.That(closure.Single(item => item.Version.VersionXid == package.Version.VersionXid).Document)
                .IsSameReferenceAs(document);
            var extracted = await OpenUsdPackageMembers.ReadAsync(package, "pkg.usdz[image.png]");
            await Assert.That(extracted.ExactBytes.SequenceEqual(content)).IsTrue();
        }
        await Assert.That(budget.BytesRead).IsEqualTo("root"u8.Length + document.Length + content.Length);
    }

    [Test]
    [Arguments("image.png", true)]
    [Arguments("Image.png", false)]
    public async Task AcquiringADeclaredPackageDependencyChecksItsExactMember(string storedName, bool available)
    {
        var root = Version("root.usda", "root", "RootLayer", "pkg.usdz[image.png]");
        var package = Package((storedName, [42]));
        ValueTask<IReadOnlyList<OpenUsdAcquiredArtifact>> Acquire() =>
            OpenUsdDeclaredClosure.AcquireAsync("root.usda", [root, package.Version], (xid, _) =>
                ValueTask.FromResult<FederationDocument?>(xid == root.VersionXid
                    ? new FederationDocument("root"u8) : package.Document),
                new(new FederationReadLimits(maxTotalBytes: "root"u8.Length + (long)package.Document.Length + 1)));

        if (available)
        {
            var closure = await Acquire();
            await Assert.That(closure.Select(static item => item.Version.AssetIdentifier).Order(StringComparer.Ordinal)
                .SequenceEqual(["pkg.usdz", "root.usda"])).IsTrue();
            var extracted = await OpenUsdDeclaredClosure.ResolveAssetAsync("pkg.usdz[image.png]", closure);
            await Assert.That(Convert.ToHexString(extracted.Document.CopyBytes())).IsEqualTo("2A");
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SuppliedArtifactsCannotBypassDeclaredDigestChecks(bool packageMember)
    {
        var package = Package(("target.png", [42]));
        var artifact = packageMember ? package : new OpenUsdAcquiredArtifact(
            Version("target.png", "image", "Texture"), new FederationDocument(new byte[] { 42 }));
        using var bytes = artifact.Document.OpenRead();
        var valid = artifact with { Version = artifact.Version with { Digest = Hex(SHA256.HashData(bytes)) } };
        var invalid = artifact with { Version = artifact.Version with { Digest = Hex(SHA256.HashData("different"u8)) } };
        var identifier = packageMember ? "pkg.usdz[target.png]" : "target.png";
        var verified = await OpenUsdDeclaredClosure.ResolveAssetAsync(identifier, [valid]);
        await Assert.That(Convert.ToHexString(verified.Document.CopyBytes())).IsEqualTo("2A");

        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.ResolveAssetAsync(identifier, [invalid]))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        if (packageMember)
        {
            var extraction = await Assert.That(async () => await OpenUsdPackageMembers.ReadAsync(invalid, identifier))
                .Throws<FederationException>();
            await Assert.That(extraction!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        }
    }

    [Test]
    public async Task VerifiesExactVersionBytesWithAllDeclaredAlgorithmsAndTheSha256Default()
    {
        var root = Version("root.usda", "root", "RootLayer", "sub.usda", "pkg.usdz[image.png]") with
        {
            Digest = Hex(SHA256.HashData("root"u8))
        };
        var sub = Version("sub.usda", "sub", "SubLayer") with
        {
            DigestAlgorithm = "Sha384",
            Digest = Hex(SHA384.HashData("sub"u8))
        };
        var capturedPackage = Package(("image.png", [42]));
        using var packageBytes = capturedPackage.Document.OpenRead();
        var package = capturedPackage.Version with
        {
            DigestAlgorithm = "Sha512",
            Digest = Hex(SHA512.HashData(packageBytes))
        };
        var requested = new List<string>();
        var result = await OpenUsdDeclaredClosure.AcquireAsync("root.usda", [sub, package, root], (xid, _) =>
        {
            requested.Add(xid);
            return ValueTask.FromResult<FederationDocument?>(xid == package.VersionXid ? capturedPackage.Document :
                new FederationDocument(xid == root.VersionXid ? "root"u8 : "sub"u8));
        });
        await Assert.That(string.Join(",", requested)).IsEqualTo($"{root.VersionXid},{sub.VersionXid},{package.VersionXid}");
        await Assert.That(result[2].Version.AssetIdentifier).IsEqualTo("pkg.usdz");
        using var rootBytes = result[0].Document.OpenRead();
        await Assert.That(rootBytes.ReadByte()).IsEqualTo((int)'r');
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StopsAtACorruptOrUnavailableDependencyWithoutTryingAnotherVersion(bool unavailable)
    {
        var root = Version("root.usda", "root", "RootLayer", "sub.usda", "later.usda");
        var sub = Version("sub.usda", "sub", "SubLayer") with { Digest = Hex(SHA256.HashData("sub"u8)) };
        var later = Version("later.usda", "later", "SubLayer");
        var requests = new List<string>();
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireAsync("root.usda",
            [root, sub, later], (xid, _) =>
            {
                requests.Add(xid);
                return ValueTask.FromResult<FederationDocument?>(xid == sub.VersionXid && unavailable ? null :
                    new FederationDocument("bad"u8));
            })).Throws<FederationException>();
        await Assert.That(failure!.Message).IsEqualTo(unavailable
            ? "A selected OpenUSD artifact Version is unavailable."
            : "A selected OpenUSD artifact does not match its declared digest.");
        await Assert.That(failure.Code).IsEqualTo(unavailable
            ? FederationErrorCode.Unavailable : FederationErrorCode.IntegrityError);
        await Assert.That(string.Join(",", requests)).IsEqualTo($"{root.VersionXid},{sub.VersionXid}");
    }

    [Test]
    public async Task RejectsMalformedDigestMetadataBeforeReadingAnySelectedVersion()
    {
        var root = Version("root.usda", "root", "RootLayer", "sub.usda");
        var sub = Version("sub.usda", "sub", "SubLayer") with { DigestAlgorithm = "Sha256", Digest = new string('A', 64) };
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireAsync("root.usda",
            [root, sub], (_, _) => throw new InvalidOperationException("The whole plan must be checked before document retrieval.")))
            .Throws<FederationException>();
        await Assert.That(failure!.Message).IsEqualTo("A selected OpenUSD artifact has an invalid lowercase hexadecimal digest.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PlansExactReachableVersionsIncludingDeclaredRuntimeArcsAndPackageMembers(bool declaresRoot)
    {
        var root = Version("root.usda", "root", "RootLayer", "sub.usda", "texture.usdz[image.png]");
        var sub = Version("sub.usda", "sub", "SubLayer", "runtime.usda", "root.usda");
        var package = Version("texture.usdz", "package", "Package");
        var runtime = Version("runtime.usda", "runtime", "SubLayer");
        var result = OpenUsdDeclaredClosure.Plan(declaresRoot ? "root.usda" : null,
            [Version("texture.usdz[image.png]", "other", "Texture"), package, runtime, root, sub]);
        await Assert.That(string.Join(",", result.Select(static item => item.VersionXid)))
            .IsEqualTo(string.Join(",", new[] { root, sub, package, runtime }.Select(static item => item.VersionXid)));
    }

    [Test]
    [Arguments("textures/a.png", "plain")]
    [Arguments("site/textures/a.png", "prefixed")]
    public async Task DeclaredClosureDoesNotAddOrStripAContainerIdFromMemberIdentifiers(
        string authored, string selectedId)
    {
        var root = Version("root.usda", "root", "RootLayer", authored);
        var plain = Version("textures/a.png", "plain", "Texture");
        var prefixed = Version("site/textures/a.png", "prefixed", "Texture");
        var reads = new List<string>();
        var closure = await OpenUsdDeclaredClosure.AcquireAsync(null, [prefixed, root, plain], (xid, _) =>
        {
            reads.Add(xid);
            return ValueTask.FromResult<FederationDocument?>(new("artifact"u8));
        });

        var selected = closure.Single(item => item.Version.AssetKind == "Texture").Version;
        await Assert.That(selected.AssetIdentifier).IsEqualTo(authored);
        await Assert.That(selected.VersionXid).IsEqualTo($"/usdassetgroups/site/usdassets/{selectedId}/versions/1");
        await Assert.That(reads.SequenceEqual([root.VersionXid, selected.VersionXid])).IsTrue();
    }

    [Test]
    public async Task AcquiredClosureRetainsTheDependenciesItActuallyPlanned()
    {
        string[] dependencies = ["z.usda", "a.usda", "z.usda", "a.usda"];
        var root = Version("root.usda", "root", "RootLayer", dependencies);
        var first = Version("z.usda", "first", "SubLayer");
        var second = Version("a.usda", "second", "SubLayer");
        var replacement = Version("other.usda", "other", "SubLayer");
        var inventory = new[] { second, replacement, root, first };
        var plan = OpenUsdDeclaredClosure.Plan(null, inventory);
        var reads = new List<string>();
        var closure = await OpenUsdDeclaredClosure.AcquireAsync(null, inventory, (xid, _) =>
        {
            reads.Add(xid);
            dependencies[0] = "other.usda";
            return ValueTask.FromResult<FederationDocument?>(new("layer"u8));
        });

        string[] authored = ["z.usda", "a.usda", "z.usda", "a.usda"];
        await Assert.That(plan[0].DependsOn.SequenceEqual(authored)).IsTrue();
        await Assert.That(closure[0].Version.DependsOn.SequenceEqual(authored)).IsTrue();
        await Assert.That(reads.SequenceEqual([root.VersionXid, first.VersionXid, second.VersionXid])).IsTrue();
    }

    [Test]
    [Arguments("texture.usdz[]")]
    [Arguments("texture.usdz[dir/]")]
    [Arguments("texture.usdz[dir.png[image.png]]")]
    [Arguments("texture.usdz[nested.usdz[image.png]")]
    [Arguments("")]
    [Arguments("././")]
    [Arguments(".//usdassetgroups/site/usdassets/child/versions/2")]
    public async Task ClosurePlanningRejectsMalformedReachableDependencies(string dependency)
    {
        var root = Version("root.usda", "root", "RootLayer", dependency);
        var package = Version("texture.usdz", "package", "Package");
        var failure = await Assert.That(() => OpenUsdDeclaredClosure.Plan("root.usda", [root, package]))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task SourceClosureRejectsADependencyNamingAVersionInAnotherModeledGroup()
    {
        var source = new OpenUsdSource(false)
        {
            RootDependency = "/usdschemaplugingroups/Vendor/usdassets/plugInfo.json/versions/1"
        };
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            source, null, [OpenUsdSource.Root])).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("Version XID");
        await Assert.That(source.Requests.Select(static request => request.Operation)
            .SequenceEqual([FederationOperation.Entity])).IsTrue();
    }

    [Test]
    public async Task DeclaredRootMustIdentifyTheSoleCapturedRootLayer()
    {
        var root = Version("root.usda", "root", "RootLayer");
        var alternate = Version("alternate.usda", "alternate", "Texture");
        await Assert.That(OpenUsdDeclaredClosure.Plan(null, [root, alternate]).Single().VersionXid).IsEqualTo(root.VersionXid);
        var failure = await Assert.That(() => OpenUsdDeclaredClosure.Plan("alternate.usda", [root, alternate]))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("rootlayer");
    }

    [Test]
    public async Task ADeclaredRootCannotDisambiguateMultipleCapturedRootLayers()
    {
        var root = Version("root.usda", "root", "RootLayer");
        var another = Version("alternate.usda", "alternate", "RootLayer");
        var failure = await Assert.That(() => OpenUsdDeclaredClosure.Plan("root.usda", [root, another]))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("more than one");
    }

    [Test]
    public async Task TreatsAnIndividuallyPublishedMemberAsAnArtifactWhenItsPackageIsAbsent()
    {
        var root = Version("root.usda", "root", "RootLayer", "texture.usdz[image.png]");
        var member = Version("texture.usdz[image.png]", "image", "Texture");
        var result = OpenUsdDeclaredClosure.Plan("root.usda", [root, member]);
        await Assert.That(result[1].VersionXid).IsEqualTo(member.VersionXid);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectsMissingMembersAndDoesNotUseAnOrdinaryArtifactAsAPackage(bool nonPackage)
    {
        var root = Version("root.usda", "root", "RootLayer", "texture.usdz[image.png]");
        OpenUsdArtifactVersion[] inventory = nonPackage ? [root, Version("texture.usdz", "not-a-package", "Texture")] : [root];
        var error = await Assert.That(() => OpenUsdDeclaredClosure.Plan("root.usda", inventory)).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(nonPackage ? FederationErrorCode.InvalidPackage : FederationErrorCode.Unavailable);
    }

    [Test]
    [Arguments("/usdassetgroups/other/usdassets/sub/versions/2")]
    [Arguments("/usdassetgroups/site/usdassets/sub")]
    [Arguments("/usdassetgroups/site/usdassets/root/versions/2")]
    [Arguments("/usdassetgroups/site/usdassets/ROOT/versions/2")]
    public async Task RejectsOtherGroupsUnpinnedAndRepeatedResources(string xid)
    {
        var root = Version("root.usda", "root", "RootLayer", "sub.usda");
        await Assert.That(() => OpenUsdDeclaredClosure.Plan("root.usda", [root, new("sub.usda", xid, "SubLayer", [])]))
            .Throws<FederationException>();
    }

    [Test]
    public async Task SourceAcquisitionRejectsCaseCollidingResourceIdsBeforeReading()
    {
        var source = new OpenUsdSource(substituteContext: false);
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSourceAsync(
            source, "root.usda", [OpenUsdSource.Root, "/usdassetgroups/site/usdassets/ROOT/versions/2"]))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ResourceSelectionPinsTheCapturedDefaultWithoutReadingTheOtherVersion()
    {
        var source = new OpenUsdSource(substituteContext: false, defaultVersion: "3");
        var closure = await OpenUsdDeclaredClosure.AcquireFromSelectionsAsync(source, "root.usda",
            [OpenUsdSource.RootResource, OpenUsdSource.Child]);

        await Assert.That(closure[0].Version.VersionXid).IsEqualTo(OpenUsdSource.RootResource + "/versions/3");
        await Assert.That(Convert.ToHexString(closure[0].Document.CopyBytes())).IsEqualTo("726F6F7433");
        await Assert.That(source.Requests.Select(static request => request.Target).Contains(OpenUsdSource.Root)).IsFalse();
        await Assert.That(source.Requests[0].Target).IsEqualTo(OpenUsdSource.RootResource + "/meta");
        await Assert.That(source.Requests[^1].Target).IsEqualTo(OpenUsdSource.RootResource + "/meta");
    }

    [Test]
    public async Task DefaultChangeDuringClosureAcquisitionDoesNotSelectAnotherVersion()
    {
        var source = new OpenUsdSource(substituteContext: false, defaultVersion: "3", metaFault: "changed-default");
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSelectionsAsync(
            source, "root.usda", [OpenUsdSource.RootResource, OpenUsdSource.Child])).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Requests.Any(request => request.Target == OpenUsdSource.Root)).IsFalse();
        await Assert.That(source.Requests[^1].Target).IsEqualTo(OpenUsdSource.RootResource + "/meta");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("../1")]
    public async Task MissingOrInvalidCapturedDefaultDoesNotFallBackToAnotherVersion(string? defaultVersion)
    {
        var source = new OpenUsdSource(substituteContext: false, defaultVersion: defaultVersion);
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSelectionsAsync(
            source, "root.usda", [OpenUsdSource.RootResource, OpenUsdSource.Child])).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Requests.Select(static request => request.Target)
            .SequenceEqual([OpenUsdSource.RootResource + "/meta"])).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DefaultSelectionRejectsMisaddressedOrCrossContextMetaBeforeReadingVersions(bool wrongContext)
    {
        var source = new OpenUsdSource(substituteContext: false, defaultVersion: "3",
            metaFault: wrongContext ? "context" : "identity");
        var failure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSelectionsAsync(
            source, "root.usda", [OpenUsdSource.RootResource, OpenUsdSource.Child])).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(wrongContext
            ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.InvalidPackage);
        await Assert.That(source.Requests.Select(static request => request.Target)
            .SequenceEqual([OpenUsdSource.RootResource + "/meta"])).IsTrue();
    }

    [Test]
    public async Task CapturedVersionXidCannotStandInForAnAuthoredAssetIdentifier()
    {
        var root = Version(OpenUsdSource.Root, "root", "RootLayer");
        var failure = await Assert.That(() => OpenUsdDeclaredClosure.Plan(null, [root]))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);

        foreach (var modeledXid in new[]
        {
            OpenUsdSource.Root,
            "/usdschemaplugingroups/Vendor/usdassets/plugInfo.json/versions/1"
        })
        {
            var source = new OpenUsdSource(substituteContext: false, rootIdentifier: modeledXid);
            var readFailure = await Assert.That(async () => await OpenUsdDeclaredClosure.AcquireFromSourceAsync(
                source, null, [OpenUsdSource.Root])).Throws<FederationException>();
            await Assert.That(readFailure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(source.Requests.Select(static request => request.Operation)
                .SequenceEqual([FederationOperation.Entity])).IsTrue();
        }

        const string ordinaryPath = "/scenes/project/assets/file/versions/revised.usda";
        var plan = OpenUsdDeclaredClosure.Plan(null, [root with { AssetIdentifier = ordinaryPath }]);
        await Assert.That(plan.Single().AssetIdentifier).IsEqualTo(ordinaryPath);
    }

    private static OpenUsdArtifactVersion Version(string identifier, string id, string kind, params string[] dependencies) =>
        new(identifier, "/usdassetgroups/site/usdassets/" + id + "/versions/1", kind, dependencies);

    private static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();

    private sealed class RootStage : IDescriptorOpenUsdStage
    {
        public bool Disposed { get; private set; }
        public bool ContainsPrim(string absolutePath) => !Disposed && absolutePath == "/Scene";
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OpenUsdSource(bool substituteContext, bool external = false, bool mismatchedReference = false,
        string? rootBase = null, FederationDocument? packagedChild = null,
        (FederationDocument Root, FederationDocument Child)? scene = null, string? rootIdentifier = null,
        string? defaultVersion = null, string? metaFault = null, bool useModeledUrl = false,
        string? rootContentType = null, bool localBytesForExternal = false, bool omitExternalUrl = false,
        bool changeChildMetadata = false, bool immutable = false, string? externalDescriptorFault = null,
        bool ociDigest = false) : IFederationReadSource
    {
        internal const string RootResource = "/usdassetgroups/site/usdassets/root";
        internal const string Root = RootResource + "/versions/1";
        internal const string Child = "/usdassetgroups/site/usdassets/child/versions/2";
        internal List<FederationReadRequest> Requests { get; } = [];
        internal bool InvalidChildMediaType { get; init; }
        internal string ChildKind { get; init; } = "SubLayer";
        internal string? ChildFormat { get; init; }
        internal string RootDependency { get; init; } = "child.usda";
        internal string PackageFormat { get; init; } = "USDZ/1.0";
        internal Action<FederationReadRequest, IReadOnlyList<FederationReadRequest>>? BeforeRead { get; init; }
        internal Func<FederationReadRequest, ValueTask>? DelayRead { get; init; }
        public NativeRegistryContext Context { get; } = new("test", "urn:test:usd",
            revision: immutable ? "captured" : null, isImmutable: immutable);
        public RegistryModel Model { get; } = useModeledUrl
            ? RegistryModel.Compile(RegistryJson.Parse("""
                {
                  "groups": {"usdassetgroups":{"singular":"usdassetgroup",
                    "modelcompatiblewith":"https://xregistry.io/xreg/domains/openusd/specs/model.json",
                    "resources":{"usdassets":{"singular":"artifact","hasdocument":true,
                      "modelcompatiblewith":"https://xregistry.io/xreg/domains/openusd/specs/model.json"}}
                  }}
                }
                """))
            : BuiltInRegistryModels.Compile(RegistryModelKind.OpenUsd);
        public JsonElement Capabilities { get; } = RegistryJson.Parse("{}").RootElement;

        public async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            BeforeRead?.Invoke(request, Requests);
            var result = (request.Operation, request.Target) switch
            {
                (FederationOperation.Entity, RootResource + "/meta") => FederationReadResult.FromMetadata(request.Target,
                    metaFault == "context" ? new NativeRegistryContext("other", "urn:test:other") : Context,
                    RegistryJson.Create(writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteString("xid", metaFault == "identity" ?
                            "/usdassetgroups/site/usdassets/other/meta" : request.Target);
                        writer.WriteString("defaultversionurl", "https://unacquired.invalid/versions/1");
                        if (defaultVersion is not null)
                        {
                            writer.WriteString("defaultversionid", metaFault == "changed-default" && Requests.Count > 1
                                ? "1" : defaultVersion);
                        }
                        writer.WriteEndObject();
                    }).RootElement),
                (FederationOperation.Entity, RootResource + "/versions/3") =>
                    FederationReadResult.FromMetadata(request.Target, Context, RegistryJson.Parse($$"""
                        {"xid":"{{request.Target}}","versionid":"3","assetidentifier":"root.usda","assetkind":"RootLayer","dependson":["child.usda"]}
                        """).RootElement),
                (FederationOperation.Document, RootResource + "/versions/3") =>
                    FederationReadResult.FromDocument(request.Target, Context, new("root3"u8)),
                (FederationOperation.Entity, Root) when packagedChild is not null =>
                    FederationReadResult.FromMetadata(Root, Context, RegistryJson.Parse("""
                        {"xid":"/usdassetgroups/site/usdassets/root/versions/1","versionid":"1","assetidentifier":"root.usda",
                          "assetkind":"RootLayer","dependson":["pkg.usdz"]}
                        """).RootElement),
                (FederationOperation.Entity, Child) when packagedChild is not null =>
                    FederationReadResult.FromMetadata(Child, Context, RegistryJson.Parse($$"""
                        {"xid":"{{Child}}","versionid":"2","assetidentifier":"pkg.usdz","assetkind":"Reference","format":"{{PackageFormat}}"}
                        """).RootElement),
                (FederationOperation.Document, Child) when packagedChild is not null =>
                    FederationReadResult.FromDocument(Child, Context, packagedChild),
                (FederationOperation.Entity, Child) when scene is not null =>
                    FederationReadResult.FromMetadata(Child, Context, RegistryJson.Parse($$"""
                        {"xid":"{{Child}}","versionid":"2","assetidentifier":"child.usda","assetkind":"SubLayer","format":"OpenUSD/1.0"}
                        """).RootElement),
                (FederationOperation.Document, Root) when scene is { } captured =>
                    FederationReadResult.FromDocument(Root, Context, captured.Root),
                (FederationOperation.Document, Child) when scene is { } captured =>
                    FederationReadResult.FromDocument(Child, Context, captured.Child),
                (FederationOperation.Entity, Child) when changeChildMetadata &&
                    Requests.Any(previous => previous.Operation == FederationOperation.Document && previous.Target == Child) =>
                    FederationReadResult.FromMetadata(Child, Context, RegistryJson.Parse("""
                        {"xid":"/usdassetgroups/site/usdassets/child/versions/2","versionid":"2",
                         "assetidentifier":"child.usda","assetkind":"Reference"}
                        """).RootElement),
                (FederationOperation.Entity, Root) => FederationReadResult.FromMetadata(Root, Context, RegistryJson.Parse($$"""
                    {"xid":"/usdassetgroups/site/usdassets/root/versions/1","versionid":"1","assetidentifier":"{{rootIdentifier ?? "root.usda"}}",
                      "assetkind":"RootLayer","dependson":["{{RootDependency}}"]}
                    """).RootElement),
                (FederationOperation.Entity, Child) => FederationReadResult.FromMetadata(Child, Context, RegistryJson.Parse($$"""
                    {"xid":"{{Child}}","versionid":"2","assetidentifier":"child.usda","assetkind":"{{ChildKind}}",
                      "digest":"{{Hex(SHA256.HashData("child"u8))}}"
                    """ + (ChildFormat is null ? "" : $",\"format\":\"{ChildFormat}\"") +
                    (InvalidChildMediaType ? ",\"contenttype\":\"model/*\"" : "") + (external && !omitExternalUrl
                        ? useModeledUrl
                            ? ""","artifacturl":"child%2Ffile.usda","usdasseturl":"unrelated.usda"}"""
                            : ""","usdasseturl":"child%2Ffile.usda"}"""
                        : "}")).RootElement),
                (FederationOperation.Document, Root) => FederationReadResult.FromDocument(Root, Context, new("root"u8, rootContentType, documentBase: rootBase)),
                (FederationOperation.Document, Child) when external && !localBytesForExternal => FederationReadResult.FromExternalDocument(Child, Context,
                    RegistryJson.Create(writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteString("kind", "external");
                        writer.WriteString("uri", mismatchedReference ? "substitute.usda" : "child%2Ffile.usda");
                        if (externalDescriptorFault != "relative-without-base")
                        {
                            writer.WriteString("base", "https://assets.example/container/");
                        }
                        writer.WriteNumber("size", 5);
                        if (externalDescriptorFault != "size-without-digest")
                        {
                            var hash = Hex(SHA256.HashData("child"u8));
                            if (ociDigest) { writer.WriteString("digest", "sha256:" + hash); }
                            else { writer.WriteString("sha256", hash); }
                        }
                        writer.WriteEndObject();
                    }).RootElement),
                (FederationOperation.Document, Child) => FederationReadResult.FromDocument(Child,
                    substituteContext ? new NativeRegistryContext("other", "urn:test:other") : Context, new("child"u8)),
                _ => throw new InvalidOperationException(request.Target)
            };
            if (DelayRead is not null) { await DelayRead(request); }
            return result;
        }
    }
}
