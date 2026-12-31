// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Publication;

namespace XRegistry.Publication.Tests;

public class PublicationPackageTests
{
    [Test]
    public async Task SelectedDraftPackageReplaysThePinnedRegistryAndDocument()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "PublicationSamples");
        var snapshot = await PublicationPackage.OpenDirectoryAsync(directory);
        await Assert.That(snapshot.OpenRecord.Channel!.Resource).IsEqualTo("/publications/team/channels/stable");
        await Assert.That(snapshot.OpenRecord.Channel.Epoch).IsEqualTo(new System.Numerics.BigInteger(12));
        var registry = await File.ReadAllBytesAsync(Path.Combine(directory, "registry.json"));
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(registry)).IsTrue();
        var document = await snapshot.ReadDocumentAsync("/sets/manual/documents/intro/versions/7");
        await Assert.That(Encoding.UTF8.GetString(document)).IsEqualTo("Exact bytes of authored revision 7.\n");
    }

    [Test]
    [Arguments("http", "")]
    [Arguments("opcua", "opcua-")]
    public async Task SelectedDraftOpenRecordVerifiesTheBindingSpecificHead(string binding, string prefix)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "PublicationSamples");
        var metadata = RegistryJson.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, prefix + "channel.json")));
        var channel = PublicationChannelMetadata.Parse(metadata.RootElement);
        var opened = PublicationOpenRecord.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, prefix + "open.json")));
        var manifest = PublicationManifest.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, prefix + "manifest.json")));
        opened.ValidateSelectedHead(channel.Head);
        opened.ValidateAgainstManifest(manifest);
        await Assert.That(opened.Snapshot.Reference.Registry.Binding).IsEqualTo(binding);
        await Assert.That(opened.Channel!.Epoch).IsEqualTo(channel.Epoch);
        await Assert.That(manifest.Scope).IsEqualTo("urn:example:manual-publication");
        var other = PublicationOpenRecord.Parse(await File.ReadAllBytesAsync(
            Path.Combine(directory, prefix.Length == 0 ? "opcua-open.json" : "open.json")));
        await Assert.That(() => other.ValidateSelectedHead(channel.Head)).Throws<PublicationException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflineReplayAcceptsEquivalentSnapshotResourceReferencesWithoutChangingBytesOrContext(
        bool openDirectory)
    {
        var fixture = Fixture.Create();
        var manifest = PublicationManifest.Parse(fixture.ManifestBytes);
        var id = manifest.SnapshotId;
        var encodedFirst = "%" + ((int)id[0]).ToString("X2", System.Globalization.CultureInfo.InvariantCulture) + id[1..];
        var version = $"/publications/%74eam/snapshots/{encodedFirst}/versions/%6danifest";
        var descriptor = fixture.ManifestDescriptor with
        {
            Reference = fixture.ManifestDescriptor.Reference with { Version = version }
        };
        var context = PublicationOpenRecord.Create(fixture.Context.Scope, descriptor,
            fixture.RegistryDescriptor, fixture.Context.Completeness);
        var package = PublicationPackage.Create(context, fixture.Package.Objects);
        await using var directory = await PackageDirectory.CreateAsync(fixture, package);

        var snapshot = openDirectory
            ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath)
            : await package.OpenSnapshotAsync(directory.PackagePath);

        await Assert.That(snapshot.Manifest.SnapshotId).IsEqualTo(manifest.SnapshotId);
        await Assert.That(snapshot.OpenRecord.Snapshot.Reference.Version).IsEqualTo(version);
        await Assert.That(snapshot.OpenRecord.GetExactBytes().SequenceEqual(context.GetExactBytes())).IsTrue();
        var exportedManifest = snapshot.GetExactManifestBytes();
        exportedManifest[0] ^= 0xff;
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.Manifest.GetExactBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That((await snapshot.ReadDocumentAsync(Fixture.DocumentVersion))
            .SequenceEqual(fixture.DocumentBytes)).IsTrue();
    }

    [Test]
    [Arguments("/groups/g/resources/r/versions/v1", true)]
    [Arguments("/groups/%67/resources/r/versions/v1", true)]
    [Arguments("/groups/g/resources/%72/versions/v1", true)]
    [Arguments("/groups/g/resources/r/versions/%761", true)]
    [Arguments("/groups/G/resources/r/versions/v1", false)]
    [Arguments("/groups/%47/resources/r/versions/v1", false)]
    [Arguments("/groups/g/resources/R/versions/v1", false)]
    [Arguments("/groups/g/resources/%52/versions/v1", false)]
    [Arguments("/groups/g/resources/r/versions/V1", false)]
    [Arguments("/groups/g/resources/r/versions/%561", false)]
    public async Task OfflineMappingsUseExactDecodedGroupResourceAndVersionIds(string mappedVersion, bool equivalent)
    {
        var fixture = Fixture.Create();
        var mappings = fixture.Package.Objects.Select(item =>
            item.Reference.Version == Fixture.DocumentVersion
                ? item with { Reference = item.Reference with { Version = mappedVersion } }
                : item).ToArray();
        var package = PublicationPackage.Create(fixture.Context, mappings);
        await using var directory = await PackageDirectory.CreateAsync(fixture, package);

        foreach (var openDirectory in new[] { false, true })
        {
            async ValueTask<PublicationOpenedSnapshot> OpenAsync() => openDirectory
                ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath)
                : await package.OpenSnapshotAsync(directory.PackagePath);

            if (equivalent)
            {
                var opened = await OpenAsync();
                await Assert.That((await opened.ReadDocumentAsync(Fixture.DocumentVersion))
                    .SequenceEqual(fixture.DocumentBytes)).IsTrue();
                await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
                await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
            }
            else
            {
                var error = await Assert.That(async () => await OpenAsync())
                    .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing mapping.");
                await Assert.That(error.Code).IsEqualTo("bundle_object_missing");
                await Assert.That(error.Path).IsEqualTo("");
            }
        }

        await Assert.That(package.Objects[2].Reference.Version).IsEqualTo(mappedVersion);
        await Assert.That((await File.ReadAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "document.bin")))
            .SequenceEqual(fixture.DocumentBytes)).IsTrue();
    }

    [Test]
    public async Task OfflineReplayRejectsUppercaseSnapshotIdEvenWhenMapped()
    {
        var fixture = Fixture.Create();
        var manifest = PublicationManifest.Parse(fixture.ManifestBytes);
        await Assert.That(manifest.SnapshotId.Any(static character => character is >= 'a' and <= 'f')).IsTrue();
        var upperVersion = $"/publications/team/snapshots/{manifest.SnapshotId.ToUpperInvariant()}/versions/manifest";
        var descriptor = fixture.ManifestDescriptor with
        {
            Reference = fixture.ManifestDescriptor.Reference with { Version = upperVersion }
        };
        var context = PublicationOpenRecord.Create(fixture.Context.Scope, descriptor,
            fixture.RegistryDescriptor, fixture.Context.Completeness);
        var mappings = fixture.Package.Objects.Select(item =>
            item.Reference.Version == fixture.ManifestDescriptor.Reference.Version
                ? item with { Reference = descriptor.Reference }
                : item).ToArray();
        var package = PublicationPackage.Create(context, mappings);
        await using var directory = await PackageDirectory.CreateAsync(fixture, package);

        foreach (var openDirectory in new[] { false, true })
        {
            var error = await Assert.That(async () =>
                    openDirectory
                        ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath)
                        : await package.OpenSnapshotAsync(directory.PackagePath))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected snapshot identity rejection.");
            await Assert.That(error.Code).IsEqualTo("snapshot_identity_mismatch");
        }

        await Assert.That(package.Objects[0].Reference.Version).IsEqualTo(upperVersion);
        await Assert.That((await File.ReadAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "manifest.json")))
            .SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    public async Task PackageRetainsExactNestedContextWithEscapedMemberNameAndReorderedFields()
    {
        var fixture = Fixture.Create();
        var context = Encoding.UTF8.GetString(fixture.Context.GetExactBytes())
            .Replace(",\"scope\":", ",\n \"scope\": ", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(
            """{"objects":[],"format":"xregistry-publication-package/1","\u0063ontext": """ + context + " \n}");
        var expectedPackage = bytes.ToArray();
        var package = PublicationPackage.Parse(bytes);
        Array.Fill(bytes, (byte)' ');

        await Assert.That(package.GetExactBytes().AsSpan().SequenceEqual(expectedPackage)).IsTrue();
        await Assert.That(Encoding.UTF8.GetString(package.Context.GetExactBytes())).IsEqualTo(context);
        await Assert.That(package.Context.Scope).IsEqualTo(fixture.Context.Scope);
    }

    [Test]
    [Arguments("/groups/%67/resources/r/versions/v1")]
    [Arguments("/groups/g/resources/%72/versions/v1")]
    [Arguments("/groups/g/resources/r/versions/%761")]
    public async Task PackageRejectsPercentEquivalentDuplicateMappings(string equivalentVersion)
    {
        var fixture = Fixture.Create();
        var duplicate = fixture.DocumentDescriptor.Reference with { Version = equivalentVersion };
        var mappings = fixture.Package.Objects.Concat([new PublicationPackageObject(duplicate, "objects/other.bin")])
            .ToArray();

        var error = await Assert.That(() => PublicationPackage.Create(fixture.Context, mappings))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected duplicate mapping rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_package");
        await Assert.That(error.Path).IsEqualTo("/objects/3/reference");
        await Assert.That(fixture.Package.Objects.Count).IsEqualTo(3);

        var wire = JsonNode.Parse(fixture.Package.GetExactBytes())!.AsObject();
        var objects = wire["objects"]!.AsArray();
        var alternate = objects.Single(item => item!["reference"]!["version"]!.GetValue<string>() ==
            fixture.DocumentDescriptor.Reference.Version)!.DeepClone();
        alternate["reference"]!["version"] = equivalentVersion;
        alternate["path"] = "objects/other.bin";
        objects.Add(alternate);
        var raw = Encoding.UTF8.GetBytes(wire.ToJsonString());

        var parseError = await Assert.That(() => PublicationPackage.Parse(raw)).Throws<PublicationException>();
        await Assert.That(parseError!.Code).IsEqualTo("invalid_package");
        await Assert.That(parseError.Path).IsEqualTo("/objects/3/reference");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OfflineManifestPinMustFitTheJsonLimitBeforeTheFileIsOpened(bool openDirectory)
    {
        var fixture = Fixture.Create();
        var limit = new RegistryJsonLimits().MaxBytes;
        var pin = fixture.ManifestDescriptor with { Size = limit + 1 };
        var context = PublicationOpenRecord.Create(fixture.Context.Scope, pin, fixture.RegistryDescriptor,
            fixture.Context.Completeness);
        var package = PublicationPackage.Create(context, fixture.Package.Objects);
        await using var directory = await PackageDirectory.CreateAsync(fixture, package, writeObjects: false);
        var error = await Assert.That(async () =>
        {
            _ = openDirectory
                ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, maxDocumentBytes: limit + 1)
                : await package.OpenSnapshotAsync(directory.PackagePath, maxDocumentBytes: limit + 1);
        }).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("byte_limit");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OfflineIndexMustFitBothByteLimits(bool spansReadChunks)
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var index = fixture.Package.GetExactBytes();
        if (spansReadChunks)
        {
            index = [.. index, .. Enumerable.Repeat((byte)' ', 100_000)];
            await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "publication-package.json"), index);
        }
        var size = index.Length;
        var limits = new RegistryJsonLimits { MaxBytes = size };

        var snapshot = await PublicationPackage.OpenDirectoryAsync(directory.PackagePath,
            maxPackageBytes: size, jsonLimits: limits);
        await Assert.That(snapshot.GetExactManifestBytes().AsSpan().SequenceEqual(fixture.ManifestBytes)).IsTrue();

        var fileLimit = await Assert.That(async () => await PublicationPackage.OpenDirectoryAsync(directory.PackagePath,
            maxPackageBytes: size - 1, jsonLimits: limits)).Throws<PublicationException>();
        await Assert.That(fileLimit!.Code).IsEqualTo("object_limit");
        await Assert.That(fileLimit.Path).IsEqualTo("publication-package.json");

        var jsonLimit = await Assert.That(async () => await PublicationPackage.OpenDirectoryAsync(directory.PackagePath,
            maxPackageBytes: size, jsonLimits: limits with { MaxBytes = size - 1 })).Throws<RegistryException>();
        await Assert.That(jsonLimit!.Diagnostic.Code).IsEqualTo("byte_limit");
    }

    [Test]
    [Arguments(true, 39)]
    [Arguments(true, 40)]
    [Arguments(true, 41)]
    [Arguments(false, 39)]
    [Arguments(false, 40)]
    [Arguments(false, 41)]
    public async Task OfflineReplayEnforcesCallerNumberLimitsAtTheManifestBoundary(
        bool openDirectory, int tokenLength)
    {
        var original = Fixture.Create();
        var digits = original.RegistryDescriptor.Size.ToString(
            System.Globalization.CultureInfo.InvariantCulture).Length;
        var fixture = Fixture.Create(registrySizeSuffix: "." + new string('0', tokenLength - digits - 1));
        var limits = new RegistryJsonLimits { MaxNumberCharacters = 40 };
        var package = PublicationPackage.Parse(fixture.Package.GetExactBytes(), limits);
        await using var directory = await PackageDirectory.CreateAsync(fixture);

        async ValueTask<PublicationOpenedSnapshot> OpenAsync() => openDirectory
            ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, jsonLimits: limits)
            : await package.OpenSnapshotAsync(directory.PackagePath);

        if (tokenLength > limits.MaxNumberCharacters)
        {
            var error = await Assert.That(async () => await OpenAsync())
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected manifest number limit rejection.");
            await Assert.That(error.Diagnostic.Code).IsEqualTo("number_limit");
            return;
        }

        var snapshot = await OpenAsync();
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That((await snapshot.ReadDocumentAsync(Fixture.DocumentVersion))
            .SequenceEqual(fixture.DocumentBytes)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflineReplayRetainsRelaxedCallerNumberLimitsAcrossEveryManifestParse(bool openDirectory)
    {
        var fixture = Fixture.Create(registrySizeSuffix: new string('0', 10_001) + "e-10001");
        var limits = new RegistryJsonLimits { MaxNumberCharacters = 20_000, MaxNumberExponent = 10_001 };
        var package = PublicationPackage.Parse(fixture.Package.GetExactBytes(), limits);
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var defaultError = await Assert.That(async () =>
                await PublicationPackage.OpenDirectoryAsync(directory.PackagePath))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected default number limit rejection.");
        await Assert.That(defaultError.Diagnostic.Code).IsEqualTo("number_limit");

        var snapshot = openDirectory
            ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, jsonLimits: limits)
            : await package.OpenSnapshotAsync(directory.PackagePath);

        await Assert.That(snapshot.Manifest.Registry.Size).IsEqualTo(fixture.RegistryDescriptor.Size);
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That((await snapshot.ReadDocumentAsync(Fixture.DocumentVersion))
            .SequenceEqual(fixture.DocumentBytes)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflineReplayRejectsUnknownMandatoryExtensionsBeforeReadingRegistryOrDomainObjects(
        bool openDirectory)
    {
        var fixture = Fixture.Create(requireExtension: true);
        await using var directory = await PackageDirectory.CreateAsync(fixture, writeObjects: false);
        Directory.CreateDirectory(Path.Combine(directory.PackagePath, "objects"));
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "manifest.json"),
            fixture.ManifestBytes);

        var error = await Assert.That(async () =>
                openDirectory
                    ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath)
                    : await fixture.Package.OpenSnapshotAsync(directory.PackagePath))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected mandatory extension rejection.");

        await Assert.That(error.Code).IsEqualTo("unsupported_required_extension");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions/0");
    }

    [Test]
    [Arguments(true, "assembled")]
    [Arguments(false, "assembled")]
    [Arguments(true, "source-snapshot")]
    [Arguments(false, "source-snapshot")]
    public async Task OfflineReplayValidatesRequiredExtensionsAgainstLocalPinnedContent(
        bool openDirectory, string capture)
    {
        var fixture = Fixture.Create(requireExtension: true, capture: capture);
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        byte[]? document = null;
        var validator = new PublicationReadClientTests.AtomicCaptureValidator("urn:example:required",
            async (snapshot, _, token) => document = await snapshot.ReadDocumentAsync(Fixture.DocumentVersion, token));

        var snapshot = openDirectory
            ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, extensionValidators: [validator])
            : await fixture.Package.OpenSnapshotAsync(directory.PackagePath, extensionValidators: [validator]);

        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(ReferenceEquals(validator.Snapshot, snapshot)).IsTrue();
        await Assert.That(validator.Bytes!.SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(document!.SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OfflinePublicationRejectsMissingCaptureProvenanceBeforeOpeningRegistry(bool openDirectory)
    {
        var fixture = Fixture.Create(capture: "source-snapshot");
        await using var directory = await PackageDirectory.CreateAsync(fixture, writeObjects: false);
        Directory.CreateDirectory(Path.Combine(directory.PackagePath, "objects"));
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "manifest.json"), fixture.ManifestBytes);
        var failure = await Assert.ThrowsAsync<PublicationException>(async () =>
        {
            _ = openDirectory
                ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath)
                : await fixture.Package.OpenSnapshotAsync(directory.PackagePath);
        });
        await Assert.That(failure!.Code).IsEqualTo("missing_capture_provenance");
        await Assert.That(failure.Path).IsEqualTo("/requiredExtensions");
    }

    [Test]
    [Arguments(true, "assembled")]
    [Arguments(true, "live-observation")]
    [Arguments(false, "assembled")]
    [Arguments(false, "live-observation")]
    public async Task OfflineAtomicSourceCaptureRejectsUnprovenClassificationsBeforeOtherObjects(
        bool openDirectory, string capture)
    {
        var fixture = Fixture.Create(capture: capture);
        await using var directory = await PackageDirectory.CreateAsync(fixture, writeObjects: false);
        Directory.CreateDirectory(Path.Combine(directory.PackagePath, "objects"));
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "manifest.json"),
            fixture.ManifestBytes);

        var error = await Assert.That(async () =>
                await OpenAtomicPackageAsync(fixture, directory, openDirectory))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected capture policy rejection.");

        await Assert.That(error.Code).IsEqualTo("atomic_capture_unavailable");
        await Assert.That(error.Path).IsEqualTo("/capture");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflineReplayAllowsLiveObservationWithoutAtomicSourceCapturePolicy(bool openDirectory)
    {
        var fixture = Fixture.Create(capture: "live-observation");
        await using var directory = await PackageDirectory.CreateAsync(fixture);

        var snapshot = openDirectory
            ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath)
            : await fixture.Package.OpenSnapshotAsync(directory.PackagePath);

        await Assert.That(snapshot.Manifest.Capture).IsEqualTo("live-observation");
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(false, false)]
    public async Task OfflineAtomicSourceCaptureRequiresAMandatoryTrustedProvenanceValidator(bool openDirectory, bool requireAtomic)
    {
        var fixture = Fixture.Create(requireExtension: true, capture: "source-snapshot");
        await using var directory = await PackageDirectory.CreateAsync(fixture, writeObjects: false);
        Directory.CreateDirectory(Path.Combine(directory.PackagePath, "objects"));
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "manifest.json"),
            fixture.ManifestBytes);
        var validator = new PublicationReadClientTests.ExtensionValidator("urn:example:required");

        var error = await Assert.That(async () =>
                await OpenAtomicPackageAsync(fixture, directory, openDirectory, [validator], requireAtomic: requireAtomic))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected provenance rejection.");

        await Assert.That(error.Code).IsEqualTo("atomic_capture_provenance_unsupported");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions");
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task OfflinePackageAppliesTheRequestedProfileToTheRootSnapshot(bool openDirectory, bool required)
    {
        const string uri = "urn:example:required";
        var fixture = Fixture.Create(requireExtension: required);
        await using var directory = await PackageDirectory.CreateAsync(fixture, writeObjects: required);
        if (!required)
        {
            Directory.CreateDirectory(Path.Combine(directory.PackagePath, "objects"));
            await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "manifest.json"),
                fixture.ManifestBytes);
        }
        var validator = new PublicationReadClientTests.ExtensionValidator(uri);

        if (required)
        {
            var opened = await Open();
            await Assert.That(opened.Manifest.RequiredExtensions.Single()).IsEqualTo(uri);
            await Assert.That(validator.Calls).IsEqualTo(1);
            return;
        }

        var error = await Assert.That(async () => await Open()).Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo("missing_profile_extension");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions");
        await Assert.That(validator.Calls).IsZero();

        ValueTask<PublicationOpenedSnapshot> Open() => openDirectory
            ? PublicationPackage.OpenDirectoryAsync(directory.PackagePath,
                extensionValidators: [validator], requiredProfileExtensions: [uri])
            : fixture.Package.OpenSnapshotAsync(directory.PackagePath,
                extensionValidators: [validator], requiredProfileExtensions: [uri]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflinePackageRejectsOversizedProvenanceBeforeOpeningTheRegistry(bool openDirectory)
    {
        const int maxBytes = 8192;
        var fixture = Fixture.Create(requireExtension: true, capture: "source-snapshot",
            documentPadding: maxBytes);
        await using var directory = await PackageDirectory.CreateAsync(fixture, writeObjects: false);
        Directory.CreateDirectory(Path.Combine(directory.PackagePath, "objects"));
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "manifest.json"),
            fixture.ManifestBytes);
        var validator = new PublicationReadClientTests.AtomicCaptureValidator("urn:example:required");

        var error = await Assert.That(async () => await OpenAtomicPackageAsync(
            fixture, directory, openDirectory, [validator], maxDocumentBytes: maxBytes))
            .Throws<PublicationException>();

        await Assert.That(error!.Code).IsEqualTo("object_limit");
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task OfflineAtomicSourceCaptureAwaitsAndPropagatesTrustedProvenanceValidation(
        bool openDirectory, bool rejectEvidence)
    {
        var fixture = Fixture.Create(requireExtension: true, capture: "source-snapshot");
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejection = new InvalidOperationException("The capture evidence does not establish the trusted source.");
        var validator = new PublicationReadClientTests.AtomicCaptureValidator("urn:example:required",
            async (_, _, token) =>
            {
                entered.SetResult();
                await complete.Task.WaitAsync(token);
                if (rejectEvidence)
                {
                    throw rejection;
                }
            });

        var operation = OpenAtomicPackageAsync(fixture, directory, openDirectory, [validator]).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var acceptedBeforeValidation = operation.IsCompleted;
        complete.SetResult();
        if (rejectEvidence)
        {
            var error = await Assert.That(async () => await operation)
                .Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected evidence rejection.");
            await Assert.That(ReferenceEquals(error, rejection)).IsTrue();
        }
        else
        {
            var snapshot = await operation;
            await Assert.That(snapshot.Manifest.Capture).IsEqualTo("source-snapshot");
            await Assert.That(ReferenceEquals(validator.Snapshot, snapshot)).IsTrue();
        }

        await Assert.That(acceptedBeforeValidation).IsFalse();
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(validator.Bytes!.SequenceEqual(fixture.DocumentBytes)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflineAtomicSourceCaptureChecksEvidenceIntegrityBeforeValidation(bool openDirectory)
    {
        var fixture = Fixture.Create(requireExtension: true, capture: "source-snapshot");
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var bytes = (byte[])fixture.DocumentBytes.Clone();
        bytes[0] ^= 1;
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "document.bin"), bytes);
        var validator = new PublicationReadClientTests.AtomicCaptureValidator("urn:example:required");

        var error = await Assert.That(async () =>
                await OpenAtomicPackageAsync(fixture, directory, openDirectory, [validator]))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected integrity rejection.");

        await Assert.That(error.Code).IsEqualTo("digest_mismatch");
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CancellationDuringOfflineAtomicCaptureValidationCannotAcceptSnapshot(bool openDirectory)
    {
        var fixture = Fixture.Create(requireExtension: true, capture: "source-snapshot");
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        using var cancellation = new CancellationTokenSource();
        var validator = new PublicationReadClientTests.AtomicCaptureValidator("urn:example:required",
            (_, _, _) =>
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            });

        var error = await Assert.That(async () =>
                await OpenAtomicPackageAsync(fixture, directory, openDirectory, [validator], cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(validator.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflineReplayDoesNotAcceptARequiredExtensionWhoseSemanticsReject(bool openDirectory)
    {
        var fixture = Fixture.Create(requireExtension: true);
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var rejection = new InvalidOperationException("The selected domain closure is incomplete.");
        var validator = new PublicationReadClientTests.ExtensionValidator("urn:example:required",
            (_, _, _) => ValueTask.FromException(rejection));

        var error = await Assert.That(async () =>
                openDirectory
                    ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, extensionValidators: [validator])
                    : await fixture.Package.OpenSnapshotAsync(directory.PackagePath, extensionValidators: [validator]))
            .Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected semantic rejection.");

        await Assert.That(ReferenceEquals(error, rejection)).IsTrue();
        await Assert.That(validator.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task LinkedOfflineReplayCannotSkipAnUnavailableRequiredExtension(bool openDirectory, bool corruptRegistry)
    {
        var fixture = Fixture.Create(completeness: "linked", includeDocument: false, requireExtension: true);
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var validator = new PublicationReadClientTests.ExtensionValidator("urn:example:required");
        if (corruptRegistry)
        {
            await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "registry.json"),
                new byte[fixture.RegistryBytes.Length]);
        }

        var error = await Assert.That(async () =>
                openDirectory
                    ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, extensionValidators: [validator])
                    : await fixture.Package.OpenSnapshotAsync(directory.PackagePath, extensionValidators: [validator]))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected required object rejection.");

        await Assert.That(error.Code).IsEqualTo("unavailable");
        await Assert.That(error.Path).IsEqualTo(fixture.DocumentDescriptor.Reference.Version);
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflineReplayRejectsTamperedRequiredExtensionsBeforeInterpretingThem(bool openDirectory)
    {
        var fixture = Fixture.Create(requireExtension: true);
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var bytes = (byte[])fixture.DocumentBytes.Clone();
        bytes[0] ^= 1;
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "document.bin"), bytes);
        var validator = new PublicationReadClientTests.ExtensionValidator("urn:example:required");

        var error = await Assert.That(async () =>
                openDirectory
                    ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, extensionValidators: [validator])
                    : await fixture.Package.OpenSnapshotAsync(directory.PackagePath, extensionValidators: [validator]))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected integrity rejection.");

        await Assert.That(error.Code).IsEqualTo("digest_mismatch");
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OfflineReplayPropagatesCancellationDuringRequiredExtensionValidation(bool openDirectory)
    {
        var fixture = Fixture.Create(requireExtension: true);
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        using var cancellation = new CancellationTokenSource();
        var validator = new PublicationReadClientTests.ExtensionValidator("urn:example:required", (_, _, _) =>
        {
            cancellation.Cancel();
            return ValueTask.CompletedTask;
        });

        var error = await Assert.That(async () =>
                openDirectory
                    ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, extensionValidators: [validator],
                        cancellationToken: cancellation.Token)
                    : await fixture.Package.OpenSnapshotAsync(directory.PackagePath, extensionValidators: [validator],
                        cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(validator.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(true, "before-file")]
    [Arguments(false, "before-file")]
    [Arguments(true, "during-validation")]
    [Arguments(false, "during-validation")]
    [Arguments(true, "after-open")]
    [Arguments(false, "after-open")]
    public async Task OfflinePackageVersionPolicyProtectsAcquisitionAndRetainedReplay(bool openDirectory, string phase)
    {
        var fixture = Fixture.Create(requireExtension: phase == "during-validation");
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var permitted = phase != "before-file";
        if (!permitted) { File.Delete(Path.Combine(directory.PackagePath, "objects", "document.bin")); }
        bool CanRead(PublicationVersionReference reference) =>
            reference.Version != fixture.DocumentDescriptor.Reference.Version || permitted;
        var validator = new PublicationReadClientTests.ExtensionValidator("urn:example:required", (_, _, _) =>
        {
            permitted = false;
            return ValueTask.CompletedTask;
        });
        ValueTask<PublicationOpenedSnapshot> Open() => openDirectory
            ? PublicationPackage.OpenDirectoryAsync(directory.PackagePath, extensionValidators: [validator], canReadVersion: CanRead)
            : fixture.Package.OpenSnapshotAsync(directory.PackagePath, extensionValidators: [validator], canReadVersion: CanRead);
        PublicationException? failure;
        if (phase == "after-open")
        {
            var snapshot = await Open();
            await Assert.That((await snapshot.ReadDocumentAsync(Fixture.DocumentVersion)).SequenceEqual(fixture.DocumentBytes)).IsTrue();
            permitted = false;
            failure = await Assert.That(async () => await snapshot.ReadDocumentAsync(Fixture.DocumentVersion))
                .Throws<PublicationException>();
        }
        else
        {
            failure = await Assert.That(async () => await Open()).Throws<PublicationException>();
        }
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(validator.Calls).IsEqualTo(phase == "during-validation" ? 1 : 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OfflinePackageOpensPinnedSnapshotAndReadsExactDocumentBytesLocally(bool relocate)
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var path = directory.PackagePath;
        if (relocate)
        {
            path = Path.Combine(directory.RootPath, "relocated");
            Directory.Move(directory.PackagePath, path);
        }

        var snapshot = await PublicationPackage.OpenDirectoryAsync(path);
        var document = await snapshot.ReadDocumentAsync(Fixture.DocumentVersion);

        await Assert.That(snapshot.OpenRecord.Snapshot.Digest).IsEqualTo(fixture.Context.Snapshot.Digest);
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(document.SequenceEqual(fixture.DocumentBytes)).IsTrue();
    }

    [Test]
    public async Task OfflinePackageOpensMaterializedSnapshotWithPinnedSourceProvenance()
    {
        var fixture = Fixture.Create();
        var sourceAccess = new PublicationRegistryAccess("http", "https://source.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var sourceSnapshot = fixture.ManifestDescriptor with
        {
            Reference = new PublicationVersionReference(sourceAccess, "/publications/source/snapshots/pinned/versions/manifest")
        };
        var context = PublicationOpenRecordTests.ParseWithSource(fixture.Context.Scope, fixture.ManifestDescriptor,
            fixture.RegistryDescriptor, fixture.Context.Completeness, new(sourceAccess, sourceSnapshot));
        var package = PublicationPackage.Create(context, fixture.Package.Objects);
        await using var directory = await PackageDirectory.CreateAsync(fixture, package);

        var snapshot = await PublicationPackage.OpenDirectoryAsync(directory.PackagePath);
        var document = await snapshot.ReadDocumentAsync(Fixture.DocumentVersion);

        await Assert.That(snapshot.OpenRecord.Sources.Count).IsEqualTo(1);
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(document.SequenceEqual(fixture.DocumentBytes)).IsTrue();
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task OfflinePackageRequiresMappingsForBothManifestAndRegistry(bool openDirectory, bool omitManifest)
    {
        var fixture = Fixture.Create();
        var omitted = omitManifest ? fixture.ManifestDescriptor.Reference : fixture.RegistryDescriptor.Reference;
        var package = PublicationPackage.Create(fixture.Context, fixture.Package.Objects.Where(item =>
            !PublicationReferenceComparer.ReferencesEqual(item.Reference, omitted)).ToArray());
        // The file is present but is not mapped by this package.
        await using var directory = await PackageDirectory.CreateAsync(fixture, package);
        var failure = await Assert.That(async () => openDirectory
                ? await PublicationPackage.OpenDirectoryAsync(directory.PackagePath)
                : await package.OpenSnapshotAsync(directory.PackagePath))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("bundle_object_missing");
    }

    [Test]
    [Arguments("assembled", false)]
    [Arguments("assembled", true)]
    [Arguments("live-observation", false)]
    [Arguments("live-observation", true)]
    public async Task OfflineCompletePackageRejectsMissingContentAndTamperedContent(string capture, bool truncate)
    {
        var missing = Fixture.Create(includeDocument: false, capture: capture);
        await using var missingDirectory = await PackageDirectory.CreateAsync(missing);
        var missingError = await Assert.That(async () =>
                await missing.Package.OpenSnapshotAsync(missingDirectory.PackagePath))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing package object rejection.");
        await Assert.That(missingError.Code).IsEqualTo("bundle_object_missing");

        var tampered = Fixture.Create(capture: capture, documentPadding: 128 * 1024);
        await using var tamperedDirectory = await PackageDirectory.CreateAsync(tampered);
        var changed = truncate ? tampered.DocumentBytes[..^1] : (byte[])tampered.DocumentBytes.Clone();
        changed[^1] ^= 1;
        await File.WriteAllBytesAsync(Path.Combine(tamperedDirectory.PackagePath, "objects", "document.bin"),
            changed);
        var tamperedError = await Assert.That(async () =>
                await tampered.Package.OpenSnapshotAsync(tamperedDirectory.PackagePath))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected digest rejection.");
        await Assert.That(tamperedError.Code).IsEqualTo(truncate ? "size_mismatch" : "digest_mismatch");
    }

    [Test]
    public async Task LinkedPackageReportsAnAbsentOptionalDocumentAsUnavailableWithoutNetworkFallback()
    {
        var fixture = Fixture.Create(completeness: "linked", includeDocument: false);
        await using var directory = await PackageDirectory.CreateAsync(fixture);

        var snapshot = await fixture.Package.OpenSnapshotAsync(directory.PackagePath);
        var error = await Assert.That(async () => await snapshot.ReadDocumentAsync(Fixture.DocumentVersion))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unavailable local object.");

        await Assert.That(error.Code).IsEqualTo("unavailable");
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    public async Task PackageRejectsTraversalAndDuplicateEquivalentReferences()
    {
        var fixture = Fixture.Create();
        var reference = fixture.DocumentDescriptor.Reference;

        foreach (var unsafePath in new[]
                 {
                     "../document.bin", "/document.bin", "objects\\document.bin",
                     "objects/%2e%2e/document.bin", "objects/./document.bin", "objects/file.tar.gz"
                 })
        {
            var pathError = await Assert.That(() => PublicationPackage.Create(fixture.Context,
                    [new(fixture.ManifestDescriptor.Reference, "manifest.json"),
                        new(fixture.RegistryDescriptor.Reference, "registry.json"),
                        new(reference, unsafePath)]))
                .Throws<PublicationException>() ?? throw new InvalidOperationException($"Expected unsafe path rejection: {unsafePath}");
            await Assert.That(pathError.Code).IsEqualTo("invalid_package_path");
        }

        var duplicateError = await Assert.That(() => PublicationPackage.Create(fixture.Context,
                [new(fixture.ManifestDescriptor.Reference, "manifest.json"),
                    new(fixture.RegistryDescriptor.Reference, "registry.json"),
                    new(reference, "document.bin"),
                    new(reference with { Registry = new PublicationRegistryAccess("http",
                        "https://publisher.example.test", new Dictionary<string, string>()) }, "another.bin")]))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected duplicate reference rejection.");
        await Assert.That(duplicateError.Code).IsEqualTo("invalid_package");
    }

    [Test]
    public async Task PackageRejectsSymbolicLinksThatResolveOutsideItsDirectory()
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture, writeObjects: false);
        var outsidePath = Path.Combine(directory.RootPath, "outside");
        Directory.CreateDirectory(outsidePath);
        await File.WriteAllBytesAsync(Path.Combine(outsidePath, "manifest.json"), fixture.ManifestBytes);
        await File.WriteAllBytesAsync(Path.Combine(outsidePath, "registry.json"),
            fixture.RegistryBytes);
        await File.WriteAllBytesAsync(Path.Combine(outsidePath, "document.bin"),
            fixture.DocumentBytes);
        await CreateDirectoryLinkAsync(Path.Combine(directory.PackagePath, "objects"), outsidePath);

        var error = await Assert.That(async () =>
                await fixture.Package.OpenSnapshotAsync(directory.PackagePath))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected symbolic-link escape rejection.");

        await Assert.That(error.Code).IsEqualTo("path_escape");
    }

    [Test]
    public async Task PackageTreeRejectsExternalLinkInsertedAfterItsRootWasOpened()
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        using var tree = PublicationPackageFileTree.Open(directory.PackagePath);
        var objectDirectory = Path.Combine(directory.PackagePath, "objects");
        Directory.Move(objectDirectory, Path.Combine(directory.PackagePath, "objects-original"));
        var outsidePath = Path.Combine(directory.RootPath, "outside");
        Directory.CreateDirectory(outsidePath);
        await File.WriteAllBytesAsync(Path.Combine(outsidePath, "document.bin"), fixture.DocumentBytes);
        await CreateDirectoryLinkAsync(objectDirectory, outsidePath);

        var error = await Assert.That(() => tree.OpenRead("objects/document.bin"))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected replaced-path rejection.");

        await Assert.That(error.Code).IsEqualTo("path_escape");
    }

    private static async ValueTask CreateDirectoryLinkAsync(string linkPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return;
        }

        var link = linkPath.Replace("'", "''", StringComparison.Ordinal);
        var target = targetPath.Replace("'", "''", StringComparison.Ordinal);
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add($"New-Item -ItemType Junction -Path '{link}' -Target '{target}' | Out-Null");
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start PowerShell to create a test junction.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            var error = await process.StandardError.ReadToEndAsync();
            throw new InvalidOperationException($"Could not create the test directory junction: {error}");
        }
    }

    [Test]
    public async Task OfflineIndexChecksObjectLimitBeforeMaterializingEntries()
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var index = JsonNode.Parse(fixture.Package.GetExactBytes())!.AsObject();
        index["objects"]!.AsArray().Add((JsonNode)new JsonObject());
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "publication-package.json"),
            Encoding.UTF8.GetBytes(index.ToJsonString()));

        var failure = await Assert.That(async () =>
            await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, maxObjects: fixture.Package.Objects.Count))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("object_limit");
        await Assert.That(failure.Path).IsEqualTo("/objects");
    }

    [Test]
    public async Task OfflineIndexChecksPathDepthBeforeInterpretingAnOverdeepEntry()
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var index = JsonNode.Parse(fixture.Package.GetExactBytes())!.AsObject();
        var last = index["objects"]!.AsArray()[^1]!.AsObject();
        last["path"] = "objects/deep/document.bin";
        last["reference"] = new JsonObject();
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "publication-package.json"),
            Encoding.UTF8.GetBytes(index.ToJsonString()));

        var failure = await Assert.That(async () =>
            await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, maxPathDepth: 2))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("path_limit");
        await Assert.That(failure.Path).IsEqualTo("/objects");
    }

    [Test]
    public async Task PackageEnforcesDocumentAndAggregateByteLimitsAtTheirBoundaries()
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);

        var totalLimitError = await Assert.That(async () =>
                await fixture.Package.OpenSnapshotAsync(directory.PackagePath, maxTotalBytes: 1))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected aggregate byte limit rejection.");
        await Assert.That(totalLimitError.Code).IsEqualTo("object_limit");

        var objectLimitError = await Assert.That(async () =>
                await fixture.Package.OpenSnapshotAsync(directory.PackagePath,
                    maxDocumentBytes: fixture.ManifestBytes.Length - 1))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected per-object limit rejection.");
        await Assert.That(objectLimitError.Code).IsEqualTo("object_limit");

        var objectCountError = await Assert.That(async () =>
                await fixture.Package.OpenSnapshotAsync(directory.PackagePath, maxObjects: 2))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected object-count limit rejection.");
        await Assert.That(objectCountError.Code).IsEqualTo("object_limit");

        var pathDepthError = await Assert.That(async () =>
                await fixture.Package.OpenSnapshotAsync(directory.PackagePath, maxPathDepth: 1))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected path-depth limit rejection.");
        await Assert.That(pathDepthError.Code).IsEqualTo("path_limit");

        var exactLimitSnapshot = await fixture.Package.OpenSnapshotAsync(directory.PackagePath,
            maxDocumentBytes: fixture.ManifestBytes.Length,
            maxTotalBytes: fixture.ManifestBytes.Length + fixture.RegistryBytes.Length + fixture.DocumentBytes.Length,
            maxObjects: 3, maxPathDepth: 2);
        await Assert.That(exactLimitSnapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();

        File.Delete(Path.Combine(directory.PackagePath, "objects", "document.bin"));
        var exactBytes = fixture.ManifestBytes.Length + fixture.RegistryBytes.Length + fixture.DocumentBytes.Length;
        var authorized = new List<string>();
        var shortBudget = await Assert.That(async () =>
            await fixture.Package.OpenSnapshotAsync(directory.PackagePath, maxTotalBytes: exactBytes - 1,
                canReadVersion: reference =>
                {
                    authorized.Add(reference.Version);
                    return true;
                }))
            .Throws<PublicationException>();
        await Assert.That(shortBudget!.Code).IsEqualTo("object_limit");
        await Assert.That(shortBudget.Path).IsEqualTo("objects/document.bin");
        await Assert.That(authorized.Distinct().SequenceEqual([fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        var missing = await Assert.That(async () =>
            await fixture.Package.OpenSnapshotAsync(directory.PackagePath, maxTotalBytes: exactBytes))
            .Throws<PublicationException>();
        await Assert.That(missing!.Code).IsEqualTo("unavailable");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PackageRejectsDeniedDocumentBeforeOpeningTheRegistry(bool openDirectory)
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        File.Delete(Path.Combine(directory.PackagePath, "objects", "registry.json"));
        var denied = fixture.Package.Objects.Single(item => item.Path == "objects/document.bin").Reference.Version;

        var failure = await Assert.That(async () => await Open(pin => pin.Version != denied))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        var missing = await Assert.That(async () => await Open(static _ => true)).Throws<PublicationException>();
        await Assert.That(missing!.Code).IsEqualTo("unavailable");

        ValueTask<PublicationOpenedSnapshot> Open(Func<PublicationVersionReference, bool> authorize) => openDirectory
            ? PublicationPackage.OpenDirectoryAsync(directory.PackagePath, canReadVersion: authorize)
            : fixture.Package.OpenSnapshotAsync(directory.PackagePath, canReadVersion: authorize);
    }

    [Test]
    public async Task OfflineManifestRevocationTakesPrecedenceOverDigestMismatch()
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var tampered = (byte[])fixture.ManifestBytes.Clone();
        tampered[0] ^= 0xff;
        await File.WriteAllBytesAsync(Path.Combine(directory.PackagePath, "objects", "manifest.json"), tampered);
        var checks = 0;
        var error = await Assert.That(async () => await fixture.Package.OpenSnapshotAsync(directory.PackagePath,
            canReadVersion: pin => pin.Version != fixture.ManifestDescriptor.Reference.Version || ++checks < 4))
            .Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo("policy_denied");
        await Assert.That(checks).IsEqualTo(4);
    }

    [Test]
    public async Task OfflineSnapshotRevocationStopsBeforeOpeningTheNextObject()
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        File.Delete(Path.Combine(directory.PackagePath, "objects", "document.bin"));
        var registryChecks = 0;
        var documentChecks = 0;
        var error = await Assert.That(async () => await fixture.Package.OpenSnapshotAsync(directory.PackagePath,
            canReadVersion: pin =>
            {
                if (pin.Version == fixture.RegistryDescriptor.Reference.Version) { registryChecks++; }
                if (pin.Version == Fixture.DocumentVersion) { documentChecks++; }
                return pin.Version != fixture.ManifestDescriptor.Reference.Version || registryChecks < 2;
            })).Throws<PublicationException>();

        await Assert.That(error!.Code).IsEqualTo("policy_denied");
        await Assert.That(registryChecks).IsEqualTo(2);
        await Assert.That(documentChecks).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PackageDoesNotCoalesceDistinctLocalPathSpellings(bool matching)
    {
        var fixture = Fixture.Create(documentMatchesRegistry: matching);
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var package = PublicationPackage.Create(fixture.Context, fixture.Package.Objects.Select(item =>
            item.Path == "objects/document.bin" ? item with { Path = "objects/REGISTRY.json" } : item).ToArray());
        var error = await Assert.That(async () => await package.OpenSnapshotAsync(directory.PackagePath))
            .Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo(OperatingSystem.IsWindows() ? "invalid_package" : "unavailable");
    }

    [Test]
    public async Task PackageRejectsUnrepresentablePortableFileNamesSeparatelyFromMissingObjects()
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        foreach (var name in OperatingSystem.IsWindows() ? new[] { "NUL.bin", new string('x', 1024) + ".bin" }
            : new[] { new string('x', 1024) + ".bin" })
        {
            var package = PublicationPackage.Create(fixture.Context, fixture.Package.Objects.Select(item =>
                item.Path == "objects/document.bin" ? item with { Path = "objects/" + name } : item).ToArray());
            var error = await Assert.That(async () => await package.OpenSnapshotAsync(directory.PackagePath))
                .Throws<PublicationException>();
            await Assert.That(error!.Code).IsEqualTo("unsupported_operation");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SharedPackageFileRequiresOneByteIdentity(bool matching)
    {
        var fixture = Fixture.Create(documentMatchesRegistry: matching);
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var package = PublicationPackage.Create(fixture.Context, fixture.Package.Objects.Select(item =>
            item.Path == "objects/document.bin" ? item with { Path = "objects/registry.json" } : item).ToArray());
        var authorized = new List<string>();
        if (matching)
        {
            var snapshot = await Open();
            var document = await snapshot.ReadDocumentAsync(Fixture.DocumentVersion);
            await Assert.That(document.AsSpan().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            Array.Fill(document, (byte)' ');
            await Assert.That(snapshot.GetExactRegistryBytes().AsSpan().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            await Assert.That((await snapshot.ReadDocumentAsync(Fixture.DocumentVersion)).AsSpan()
                .SequenceEqual(fixture.RegistryBytes)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(async () => await Open()).Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("descriptor_conflict");
            await Assert.That(failure.Path).IsEqualTo("objects/registry.json");
            await Assert.That(authorized.Distinct().SequenceEqual([fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        }

        ValueTask<PublicationOpenedSnapshot> Open() => package.OpenSnapshotAsync(directory.PackagePath,
            maxTotalBytes: fixture.ManifestBytes.Length + fixture.RegistryBytes.Length, canReadVersion: reference =>
            {
                authorized.Add(reference.Version);
                return true;
            });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PackageChecksPathDepthBeforeRequestingAnyVersion(bool openDirectory)
    {
        var fixture = Fixture.Create();
        await using var directory = await PackageDirectory.CreateAsync(fixture);
        var authorizedVersions = 0;
        var failure = await Assert.That(async () => await OpenAsync(1)).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("path_limit");
        await Assert.That(failure.Path).IsEqualTo("/objects");
        await Assert.That(authorizedVersions).IsZero();

        var opened = await OpenAsync(2);
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(authorizedVersions).IsGreaterThan(0);

        ValueTask<PublicationOpenedSnapshot> OpenAsync(int depth) => openDirectory
            ? PublicationPackage.OpenDirectoryAsync(directory.PackagePath, maxPathDepth: depth, canReadVersion: Authorize)
            : fixture.Package.OpenSnapshotAsync(directory.PackagePath, maxPathDepth: depth, canReadVersion: Authorize);

        bool Authorize(PublicationVersionReference _)
        {
            authorizedVersions++;
            return true;
        }
    }

    private static ValueTask<PublicationOpenedSnapshot> OpenAtomicPackageAsync(Fixture fixture,
        PackageDirectory directory, bool openDirectory,
        IEnumerable<IPublicationExtensionValidator>? validators = null,
        int maxDocumentBytes = 8 * 1024 * 1024, bool requireAtomic = true, CancellationToken cancellationToken = default) =>
        openDirectory
            ? PublicationPackage.OpenDirectoryAsync(directory.PackagePath, maxDocumentBytes: maxDocumentBytes, extensionValidators: validators,
                requireAtomicSourceCapture: requireAtomic, cancellationToken: cancellationToken)
            : fixture.Package.OpenSnapshotAsync(directory.PackagePath, maxDocumentBytes: maxDocumentBytes, extensionValidators: validators,
                requireAtomicSourceCapture: requireAtomic, cancellationToken: cancellationToken);

    private sealed class Fixture
    {
        internal const string DocumentVersion = "/groups/g/resources/r/versions/v1";
        private static readonly PublicationRegistryAccess Access = new("http",
            "https://publisher.example.test", new Dictionary<string, string>(StringComparer.Ordinal));

        private Fixture(byte[] manifestBytes, byte[] registryBytes, byte[] documentBytes,
            PublicationByteDescriptor manifestDescriptor, PublicationByteDescriptor registryDescriptor,
            PublicationByteDescriptor documentDescriptor, PublicationOpenRecord context,
            PublicationPackage package, bool includeDocument)
        {
            ManifestBytes = manifestBytes;
            RegistryBytes = registryBytes;
            DocumentBytes = documentBytes;
            ManifestDescriptor = manifestDescriptor;
            RegistryDescriptor = registryDescriptor;
            DocumentDescriptor = documentDescriptor;
            Context = context;
            Package = package;
            IncludeDocument = includeDocument;
        }

        internal byte[] ManifestBytes { get; }
        internal byte[] RegistryBytes { get; }
        internal byte[] DocumentBytes { get; }
        internal PublicationByteDescriptor ManifestDescriptor { get; }
        internal PublicationByteDescriptor RegistryDescriptor { get; }
        internal PublicationByteDescriptor DocumentDescriptor { get; }
        internal PublicationOpenRecord Context { get; }
        internal PublicationPackage Package { get; }
        internal bool IncludeDocument { get; }

        internal static Fixture Create(string completeness = "offline-complete", bool includeDocument = true,
            string? registrySizeSuffix = null, bool requireExtension = false, string capture = "assembled",
            int documentPadding = 0, bool documentMatchesRegistry = false)
        {
            var registryBytes = Encoding.UTF8.GetBytes("""{"registryid":"captured"}""");
            var documentBytes = documentMatchesRegistry ? registryBytes
                : Encoding.UTF8.GetBytes("""{"payload":"pinned"}""" + new string(' ', documentPadding));
            var registryDescriptor = Descriptor("/publications/team/objects/registry/versions/content", registryBytes);
            var documentDescriptor = Descriptor(DocumentVersion, documentBytes);
            var registryJson = ToJson(registryDescriptor);
            if (registrySizeSuffix is not null)
            {
                registryJson["size"] = JsonNode.Parse(registryJson["size"]!.ToJsonString() + registrySizeSuffix);
            }
            var manifest = new JsonObject
            {
                ["format"] = "xregistry-publication/1",
                ["scope"] = "urn:example:release",
                ["capture"] = capture,
                ["completeness"] = completeness,
                ["registry"] = registryJson,
                ["documents"] = new JsonArray(new JsonObject
                {
                    ["viewVersion"] = DocumentVersion,
                    ["originRegistry"] = "https://origin.example.test",
                    ["originVersion"] = DocumentVersion,
                    ["base"] = "https://origin.example.test",
                    ["content"] = ToJson(documentDescriptor)
                })
            };
            if (requireExtension)
            {
                manifest["extensions"] = new JsonObject
                {
                    ["urn:example:required"] = ToJson(documentDescriptor)
                };
                manifest["requiredExtensions"] = new JsonArray("urn:example:required");
            }
            var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            var manifestId = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
            var manifestDescriptor = Descriptor($"/publications/team/snapshots/{manifestId}/versions/manifest",
                manifestBytes);
            var context = PublicationOpenRecord.Create("urn:example:release", manifestDescriptor,
                registryDescriptor, completeness);
            var mappings = new List<PublicationPackageObject>
            {
                new(manifestDescriptor.Reference, "objects/manifest.json"),
                new(registryDescriptor.Reference, "objects/registry.json")
            };
            if (includeDocument)
            {
                mappings.Add(new(documentDescriptor.Reference, "objects/document.bin"));
            }

            var package = PublicationPackage.Create(context, mappings);
            return new(manifestBytes, registryBytes, documentBytes, manifestDescriptor, registryDescriptor,
                documentDescriptor, context, package, includeDocument);
        }

        private static PublicationByteDescriptor Descriptor(string version, byte[] bytes) =>
            new(new(Access, version),
                "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);

        private static JsonObject ToJson(PublicationByteDescriptor descriptor) => new()
        {
            ["reference"] = new JsonObject
            {
                ["registry"] = new JsonObject
                {
                    ["binding"] = descriptor.Reference.Registry.Binding,
                    ["endpoint"] = descriptor.Reference.Registry.Endpoint
                },
                ["version"] = descriptor.Reference.Version
            },
            ["digest"] = descriptor.Digest,
            ["size"] = (long)descriptor.Size
        };
    }

    private sealed class PackageDirectory : IAsyncDisposable
    {
        private PackageDirectory(DirectoryInfo root)
        {
            RootPath = root.FullName;
            PackagePath = Path.Combine(RootPath, "package");
            Directory.CreateDirectory(PackagePath);
        }

        internal string RootPath { get; }
        internal string PackagePath { get; }

        internal static async ValueTask<PackageDirectory> CreateAsync(Fixture fixture,
            PublicationPackage? package = null, bool writeObjects = true)
        {
            var result = new PackageDirectory(Directory.CreateTempSubdirectory("xregistry-publication-package-"));
            await File.WriteAllBytesAsync(Path.Combine(result.PackagePath, "publication-package.json"),
                (package ?? fixture.Package).GetExactBytes());
            if (writeObjects)
            {
                await WriteObjectAsync(result.PackagePath, "objects/manifest.json", fixture.ManifestBytes);
                await WriteObjectAsync(result.PackagePath, "objects/registry.json", fixture.RegistryBytes);
                if (fixture.IncludeDocument)
                {
                    await WriteObjectAsync(result.PackagePath, "objects/document.bin", fixture.DocumentBytes);
                }
            }

            return result;
        }

        private static async ValueTask WriteObjectAsync(string root, string relativePath, byte[] bytes)
        {
            var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes);
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(RootPath))
            {
                var objectDirectory = new DirectoryInfo(Path.Combine(PackagePath, "objects"));
                if (objectDirectory.LinkTarget is not null)
                {
                    objectDirectory.Delete();
                }

                Directory.Delete(RootPath, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task OfflineMaterializedReadsRetainSourceWhoseObjectIsAbsentFromPackage()
    {
        var fixture = Fixture.Create();
        var sourceAccess = new PublicationRegistryAccess("vendor", "https://source.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "blue" });
        var sourceDescriptor = new PublicationByteDescriptor(new(sourceAccess,
            "/publications/source/snapshots/" + new string('b', 64) + "/versions/manifest"),
            "sha256:" + new string('b', 64), 37);
        var context = PublicationOpenRecordTests.ParseWithSource(fixture.Context.Scope, fixture.ManifestDescriptor,
            fixture.RegistryDescriptor, fixture.Context.Completeness, new(sourceAccess, sourceDescriptor));
        var package = PublicationPackage.Create(context, fixture.Package.Objects);
        await using var directory = await PackageDirectory.CreateAsync(fixture, package);

        await Assert.That(package.Objects.Count).IsEqualTo(3);
        await Assert.That(package.Objects.Any(item =>
            item.Reference.Version == sourceDescriptor.Reference.Version)).IsFalse();
        var expectedVersions = new[]
        {
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
            fixture.DocumentDescriptor.Reference.Version
        };
        await Assert.That(package.Objects.Select(item => item.Reference.Version).Order(StringComparer.Ordinal)
            .SequenceEqual(expectedVersions.Order(StringComparer.Ordinal))).IsTrue();

        // Only the three materialized objects fit the offline package's exact budget.
        var snapshot = await PublicationPackage.OpenDirectoryAsync(directory.PackagePath, maxObjects: 3,
            maxTotalBytes: fixture.ManifestBytes.Length + fixture.RegistryBytes.Length + fixture.DocumentBytes.Length);
        var document = await snapshot.ReadDocumentAsync(Fixture.DocumentVersion);

        await Assert.That(snapshot.OpenRecord.Sources.Count).IsEqualTo(1);
        var retained = snapshot.OpenRecord.Sources[0];
        await Assert.That(retained.Registry.Binding).IsEqualTo("vendor");
        await Assert.That(retained.Registry.Endpoint).IsEqualTo("https://source.example.test");
        await Assert.That(retained.Registry.Parameters.Count).IsEqualTo(1);
        await Assert.That(retained.Registry.Parameters["tenant"]).IsEqualTo("blue");
        await Assert.That(retained.Snapshot.Reference.Registry.Binding).IsEqualTo("vendor");
        await Assert.That(retained.Snapshot.Reference.Registry.Endpoint).IsEqualTo("https://source.example.test");
        await Assert.That(retained.Snapshot.Reference.Registry.Parameters.Count).IsEqualTo(1);
        await Assert.That(retained.Snapshot.Reference.Registry.Parameters["tenant"]).IsEqualTo("blue");
        await Assert.That(retained.Snapshot.Reference.Version)
            .IsEqualTo("/publications/source/snapshots/" + new string('b', 64) + "/versions/manifest");
        await Assert.That(retained.Snapshot.Digest).IsEqualTo("sha256:" + new string('b', 64));
        await Assert.That(retained.Snapshot.Size).IsEqualTo(new System.Numerics.BigInteger(37));
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(document.SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(Directory.GetFiles(Path.Combine(directory.PackagePath, "objects")).Length).IsEqualTo(3);
    }
}
