// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Publication;

namespace XRegistry.Publication.Tests;

public class PublicationReadClientTests
{
    [Test]
    public async Task OversizedManifestPinIsRejectedBeforeOpeningABinding()
    {
        var fixture = Fixture.Create();
        var limit = new RegistryJsonLimits().MaxBytes;
        var pin = fixture.ManifestDescriptor with { Size = limit + 1 };
        var openings = 0;
        var reader = new PublicationReadClient((_, _) =>
        {
            openings++;
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding());
        }, maxDocumentBytes: limit + 1);
        var failure = await Assert.That(async () => await reader.OpenSnapshotAsync(pin)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("byte_limit");
        await Assert.That(openings).IsEqualTo(0);
    }

    [Test]
    public async Task DirectOpenEstablishesAnExactRecordWithoutReadingChannelMeta()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var opened = await fixture.Client(binding).OpenSnapshotAsync(fixture.ManifestDescriptor);

        await Assert.That(opened.OpenRecord.Channel).IsNull();
        await Assert.That(opened.OpenRecord.Scope).IsEqualTo(opened.Manifest.Scope);
        await Assert.That(PublicationReferenceComparer.DescriptorsEqual(opened.OpenRecord.Snapshot, fixture.ManifestDescriptor)).IsTrue();
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version])).IsTrue();
        await Assert.That(binding.ChannelReadCount).IsEqualTo(0);
    }

    [Test]
    public async Task ReopenRejectsAnOpenRecordWithANonSnapshotVersionBeforeAcquiringABinding()
    {
        var fixture = Fixture.Create();
        var record = PublicationOpenRecord.Create("urn:example:release", fixture.RegistryDescriptor,
            fixture.RegistryDescriptor, "offline-complete");
        var client = new PublicationReadClient((_, _) =>
            throw new InvalidOperationException("An invalid open record pin must not acquire a binding."));
        var failure = await Assert.That(async () => await client.OpenRecordAsync(record)).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("snapshot_identity_mismatch");
    }

    [Test]
    public async Task ReopenRejectsARecordWithADifferentScopeBeforeFetchingRegistryBytes()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var openRecord = PublicationOpenRecord.Create("urn:example:different", fixture.ManifestDescriptor,
            fixture.RegistryDescriptor, "offline-complete");
        var failure = await Assert.That(async () => await fixture.Client(binding).OpenRecordAsync(openRecord))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("inconsistent_snapshot");
        await Assert.That(binding.OpenedVersions.SequenceEqual([fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        await Assert.That(binding.ChannelReadCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DirectOpenRejectsAnInvalidManifestPinBeforeAcquiringABinding(bool invalidDigest)
    {
        var fixture = Fixture.Create();
        var pin = fixture.ManifestDescriptor;
        var bad = invalidDigest ? pin with { Digest = "sha256:invalid" } :
            pin with { Reference = pin.Reference with { Version = fixture.RegistryDescriptor.Reference.Version } };
        var client = new PublicationReadClient((_, _) =>
            throw new InvalidOperationException("An invalid direct pin must not acquire a binding."));
        var failure = await Assert.That(async () => await client.OpenSnapshotAsync(bad)).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo(invalidDigest ? "invalid_digest" : "snapshot_identity_mismatch");
    }

    private const string ChannelResource = "/publications/team/channels/stable";
    private static readonly PublicationRegistryAccess Access = new("http", "https://publisher.example.test",
        new Dictionary<string, string>(StringComparer.Ordinal));

    [Test]
    public async Task ExactDocumentLookupRemainsVersionCaseSensitiveAfterUniquenessValidation()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var opened = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);
        var bytes = await opened.ReadDocumentAsync("/groups/g/resources/r/versions/v1");
        await Assert.That(bytes.SequenceEqual(fixture.DocumentBytes)).IsTrue();
        var reads = binding.OpenedVersions.Count;
        var failure = await Assert.That(async () => await opened.ReadDocumentAsync("/groups/g/resources/r/versions/V1"))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a case-sensitive Version lookup.");
        await Assert.That(failure.Code).IsEqualTo("object_not_found");
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(reads);
        var escaped = await opened.ReadDocumentAsync("/groups/g/resources/r/versions/%761");
        await Assert.That(escaped.SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(binding.OpenedVersions[^1]).IsEqualTo("/groups/g/resources/r/versions/v1");
    }

    [Test]
    public async Task ChannelOpenRetainsTheAccessSelectedBeforeMutableParametersChange()
    {
        var fixture = Fixture.Create();
        var parameters = new Dictionary<string, string> { ["context"] = "selected" };
        var requested = new PublicationRegistryAccess("vendor", "https://publisher.example.test", parameters);
        var client = new PublicationReadClient((access, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(access.Binding == "vendor"
                ? new MutatingBinding(fixture.Binding(access), () => parameters["context"] = "changed")
                : fixture.Binding()));

        var opened = await client.OpenChannelAsync(requested, ChannelResource);

        await Assert.That(opened.OpenRecord.Channel!.Registry.Parameters["context"]).IsEqualTo("selected");
        await Assert.That(parameters["context"]).IsEqualTo("changed");
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    [Arguments("channel-dispose")]
    [Arguments("manifest-open")]
    [Arguments("registry-open")]
    public async Task ChannelOpenRetainsHeadAccessBeforeBindingOwnedParametersChange(string mutationPoint)
    {
        var fixture = Fixture.Create();
        var parameters = new Dictionary<string, string> { ["context"] = "selected" };
        var headAccess = new PublicationRegistryAccess("vendor", "https://publisher.example.test", parameters);
        fixture.ChannelMetadata = fixture.ChannelMetadata with
        {
            Head = fixture.ManifestDescriptor with
            {
                Reference = fixture.ManifestDescriptor.Reference with { Registry = headAccess }
            }
        };
        var resolutions = new List<PublicationRegistryAccess>();
        var channelBinding = fixture.Binding();
        var client = new PublicationReadClient((access, _) =>
        {
            resolutions.Add(access);
            if (resolutions.Count == 1)
            {
                return ValueTask.FromResult<IPublicationReadBinding>(new DisposeMutatingBinding(
                    channelBinding, () =>
                    {
                        if (mutationPoint == "channel-dispose") { parameters["context"] = "changed"; }
                    }));
            }

            if (mutationPoint == "manifest-open" && resolutions.Count == 2 ||
                mutationPoint == "registry-open" && resolutions.Count == 3)
            {
                parameters["context"] = "changed";
            }
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding(access));
        });

        var opened = await client.OpenChannelAsync(Access, ChannelResource);

        await Assert.That(parameters["context"]).IsEqualTo("changed");
        await Assert.That(resolutions.Count).IsEqualTo(3);
        await Assert.That(resolutions[1].Parameters["context"]).IsEqualTo("selected");
        await Assert.That(opened.OpenRecord.Snapshot.Reference.Registry.Parameters["context"]).IsEqualTo("selected");
        await Assert.That(opened.OpenRecord.Channel!.Epoch).IsEqualTo(new BigInteger(7));
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(channelBinding.ChannelReadCount).IsEqualTo(1);
        parameters["context"] = "changed-again";
        await Assert.That(opened.OpenRecord.Snapshot.Reference.Registry.Parameters["context"]).IsEqualTo("selected");
    }

    [Test]
    [Arguments("missing-metadata")]
    [Arguments("missing-head")]
    [Arguments("missing-scope")]
    [Arguments("negative-epoch")]
    public async Task InvalidChannelMetaReleasesBindingWithoutOpeningHead(string problem)
    {
        var fixture = Fixture.Create();
        fixture.ChannelMetadata = problem switch
        {
            "missing-metadata" => null!,
            "missing-head" => fixture.ChannelMetadata with { Head = null! },
            "missing-scope" => fixture.ChannelMetadata with { Scope = null! },
            "negative-epoch" => fixture.ChannelMetadata with { Epoch = BigInteger.MinusOne },
            _ => throw new InvalidOperationException("Unknown test metadata problem.")
        };
        var binding = fixture.Binding();
        var resolutions = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            resolutions++;
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });

        var error = await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid channel metadata.");

        await Assert.That(error.Code).IsEqualTo("invalid_channel_meta");
        await Assert.That(error.Path).IsEqualTo("/channel");
        await Assert.That(resolutions).IsEqualTo(1);
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.DisposeCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.Count).IsZero();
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
    public async Task ExactDocumentLookupUsesDecodedGroupResourceAndVersionIds(string requested, bool equivalent)
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var opened = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);
        var initialReads = binding.OpenedVersions.Count;

        if (equivalent)
        {
            var bytes = await opened.ReadDocumentAsync(requested);
            await Assert.That(bytes.SequenceEqual(fixture.DocumentBytes)).IsTrue();
            await Assert.That(binding.OpenedVersions.Count).IsEqualTo(initialReads + 1);
            await Assert.That(binding.OpenedVersions[^1]).IsEqualTo(fixture.DocumentDescriptor.Reference.Version);
        }
        else
        {
            var error = await Assert.That(async () => await opened.ReadDocumentAsync(requested))
                .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected a missing exact Version.");
            await Assert.That(error.Code).IsEqualTo("object_not_found");
            await Assert.That(error.Path).IsEqualTo("/viewVersion");
            await Assert.That(binding.OpenedVersions.Count).IsEqualTo(initialReads);
        }

        await Assert.That(opened.OpenRecord.Channel!.Epoch).IsEqualTo(new BigInteger(7));
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    public async Task ClientRejectsDetailsPathsBeforeAcquiringOrReadingBindings()
    {
        var resolverCalls = 0;
        var rejectingClient = new PublicationReadClient((_, _) =>
        {
            resolverCalls++;
            throw new InvalidOperationException("A details path must not acquire a binding.");
        });
        var channelError = await Assert.That(async () =>
                await rejectingClient.OpenChannelAsync(Access, ChannelResource + "$details"))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid channel XID.");
        await Assert.That(channelError.Code).IsEqualTo("invalid_channel_resource");
        await Assert.That(channelError.Path).IsEqualTo("/channel/reference/resource");
        await Assert.That(resolverCalls).IsZero();

        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var opened = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);
        var initialReads = binding.OpenedVersions.Count;
        var versionError = await Assert.That(async () =>
                await opened.ReadDocumentAsync("/groups/g/resources/r/versions/v1$details"))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid Version XID.");
        await Assert.That(versionError.Code).IsEqualTo("invalid_version_xid");
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(initialReads);
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    [Arguments(false, "https://reader:password@publisher.example.test", "credentialed_endpoint")]
    [Arguments(true, "https://reader:password@publisher.example.test", "credentialed_endpoint")]
    [Arguments(false, "https://@publisher.example.test", "credentialed_endpoint")]
    [Arguments(true, "https://@publisher.example.test", "credentialed_endpoint")]
    [Arguments(false, "/relative", "invalid_uri")]
    [Arguments(true, "/relative", "invalid_uri")]
    [Arguments(false, "", "invalid_uri")]
    [Arguments(true, "", "invalid_uri")]
    [Arguments(false, "D:\\captured", "invalid_uri")]
    [Arguments(true, "D:\\captured", "invalid_uri")]
    [Arguments(false, "https://publisher.example.test/a b", "invalid_uri")]
    [Arguments(true, "https://publisher.example.test/a b", "invalid_uri")]
    public async Task ProgrammaticAccessRejectsInvalidEndpointsBeforeBindingAcquisition(
        bool channelHead, string endpoint, string expectedCode)
    {
        var fixture = Fixture.Create();
        var access = Access with { Endpoint = endpoint };
        if (channelHead)
        {
            fixture.ChannelMetadata = fixture.ChannelMetadata with
            {
                Head = fixture.ManifestDescriptor with
                {
                    Reference = fixture.ManifestDescriptor.Reference with { Registry = access }
                }
            };
        }
        var binding = fixture.Binding();
        var calls = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            calls++;
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });

        var error = await Assert.That(async () =>
                await client.OpenChannelAsync(channelHead ? Access : access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected endpoint rejection.");

        await Assert.That(error.Code).IsEqualTo(expectedCode);
        await Assert.That(error.Path).IsEqualTo("/reference/registry/endpoint");
        await Assert.That(calls).IsEqualTo(channelHead ? 1 : 0);
        await Assert.That(binding.ChannelReadCount).IsEqualTo(channelHead ? 1 : 0);
        await Assert.That(binding.OpenedVersions.Count).IsZero();
    }

    [Test]
    [Arguments("http")]
    [Arguments("git")]
    [Arguments("oci")]
    [Arguments("file")]
    [Arguments("opcua")]
    public async Task SelectedBuiltInBindingsRejectUnknownParametersWithoutInvokingTheResolver(string kind)
    {
        var fixture = Fixture.Create();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unexpected"] = "value"
        };
        if (kind == "git")
        {
            parameters["revision"] = new string('a', 40);
        }
        else if (kind is "oci" or "file")
        {
            parameters["reference"] = "sha256:" + new string('a', 64);
            if (kind == "file")
            {
                parameters["layout"] = "oci-layout";
            }
        }
        else if (kind == "opcua")
        {
            parameters["registryroot"] = "nsu=urn:example:registry;i=1";
        }
        var access = Access with
        {
            Binding = kind,
            Parameters = parameters
        };
        var calls = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            calls++;
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding(access));
        });

        var error = await Assert.That(async () => await client.OpenChannelAsync(access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected selected parameter rejection.");

        await Assert.That(error.Code).IsEqualTo("unsupported_operation");
        await Assert.That(error.Path).IsEqualTo("/reference/registry/parameters/unexpected");
        await Assert.That(calls).IsZero();
    }

    [Test]
    [Arguments(false, "http", "ftp://publisher.example.test", "", "", "/endpoint")]
    [Arguments(true, "http", "https://publisher.example.test?tenant=blue", "", "", "/endpoint")]
    [Arguments(false, "http", "https://publisher.example.test#root", "", "", "/endpoint")]
    [Arguments(false, "git", "http://git.example.test/captures.git", "", "", "/endpoint")]
    [Arguments(true, "git", "https://git.example.test/captures.git", "path", "../escape", "/parameters/path")]
    [Arguments(false, "oci", "https://registry.example.test/captures", "", "", "/endpoint")]
    [Arguments(true, "oci", "oci://registry.example.test/Captures", "", "", "/endpoint")]
    [Arguments(false, "file", "https://publisher.example.test/captured", "layout", "oci-layout", "/endpoint")]
    [Arguments(true, "file", "file:///D:/captured", "layout", "unknown", "/parameters/layout")]
    [Arguments(false, "file", "file:///D:/captured", "layout", "document-tree", "/parameters/reference")]
    [Arguments(false, "opcua", "opc.tcp://ua.example.test:4840", "registryroot", "", "/parameters/registryroot")]
    [Arguments(true, "opcua", "opc.tcp://ua.example.test:4840", "applicationuri", "not a URI", "/parameters/applicationuri")]
    [Arguments(false, "opcua", "opc.tcp://ua.example.test:4840?state=1", "", "", "/endpoint")]
    [Arguments(true, "opcua", "opc.tcp:registry.example.test", "", "", "/endpoint")]
    [Arguments(false, "mqtt", "mqtt://broker.example.test", "topicbase", "registry/read", "/endpoint")]
    [Arguments(false, "mqtt", "mqtts://broker.example.test", "", "", "/parameters/topicbase")]
    [Arguments(true, "mqtt", "mqtts://broker.example.test", "topicbase", "registry/+", "/parameters/topicbase")]
    public async Task SelectedBindingSyntaxRejectsBeforeResolverInvocation(
        bool channelHead, string kind, string endpoint, string parameter, string value, string errorPath)
    {
        var fixture = Fixture.Create();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (kind == "git")
        {
            parameters["revision"] = new string('a', 40);
        }
        else if (kind is "oci" or "file")
        {
            parameters["reference"] = "sha256:" + new string('a', 64);
        }
        else if (kind == "opcua")
        {
            parameters["registryroot"] = "i=85";
        }
        if (parameter.Length != 0)
        {
            parameters[parameter] = value;
        }
        var access = new PublicationRegistryAccess(kind, endpoint, parameters);
        if (channelHead)
        {
            fixture.ChannelMetadata = fixture.ChannelMetadata with
            {
                Head = fixture.ManifestDescriptor with
                {
                    Reference = fixture.ManifestDescriptor.Reference with { Registry = access }
                }
            };
        }
        var calls = 0;
        var binding = fixture.Binding();
        var client = new PublicationReadClient((_, _) =>
        {
            calls++;
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });

        var error = await Assert.That(async () =>
                await client.OpenChannelAsync(channelHead ? Access : access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected selected binding syntax rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_binding");
        await Assert.That(error.Path).IsEqualTo("/reference/registry" + errorPath);
        await Assert.That(calls).IsEqualTo(channelHead ? 1 : 0);
        await Assert.That(binding.OpenedVersions.Count).IsZero();
    }

    [Test]
    public async Task SelectedOpcUaAccessRetainsItsPortableIdentityAndOptionalUris()
    {
        var fixture = Fixture.Create();
        var access = new PublicationRegistryAccess("opcua", "opc.tcp://ua.example.test:4840",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["registryroot"] = "nsu=urn%3Axregistry;s=Registry",
                ["applicationuri"] = "urn:example:ua:registry",
                ["transportprofileuri"] = "http://opcfoundation.org/UA-Profile/Transport/uatcp-uasc-uabinary"
            });
        fixture.ChannelMetadata = fixture.ChannelMetadata with
        {
            Head = fixture.ManifestDescriptor with
            {
                Reference = fixture.ManifestDescriptor.Reference with { Registry = access }
            }
        };
        var calls = new List<PublicationRegistryAccess>();
        var client = new PublicationReadClient((selected, _) =>
        {
            calls.Add(selected);
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding(selected));
        });

        var snapshot = await client.OpenChannelAsync(Access, ChannelResource);

        await Assert.That(calls.Count).IsEqualTo(3);
        await Assert.That(calls[1].Endpoint).IsEqualTo(access.Endpoint);
        await Assert.That(calls[1].Parameters["registryroot"]).IsEqualTo(access.Parameters["registryroot"]);
        await Assert.That(calls[1].Parameters["applicationuri"]).IsEqualTo(access.Parameters["applicationuri"]);
        await Assert.That(calls[1].Parameters["transportprofileuri"])
            .IsEqualTo(access.Parameters["transportprofileuri"]);
        await Assert.That(snapshot.OpenRecord.Snapshot.Reference.Registry.Parameters["registryroot"])
            .IsEqualTo(access.Parameters["registryroot"]);
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    public async Task SelectedFileDocumentTreePreservesLayoutWithoutInventingAReference()
    {
        var fixture = Fixture.Create();
        var access = new PublicationRegistryAccess("file", "file:///D:/captured",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["layout"] = "document-tree" });
        var calls = new List<PublicationRegistryAccess>();
        var client = new PublicationReadClient((selected, _) =>
        {
            calls.Add(selected);
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding(selected));
        });

        var snapshot = await client.OpenChannelAsync(access, ChannelResource);

        await Assert.That(calls.Count).IsEqualTo(3);
        await Assert.That(calls[0].Parameters.Count).IsEqualTo(1);
        await Assert.That(calls[0].Parameters["layout"]).IsEqualTo("document-tree");
        await Assert.That(snapshot.OpenRecord.Channel!.Registry.Parameters.ContainsKey("reference")).IsFalse();
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    public async Task ExtensionBindingParametersRemainOpaqueToTheGenericPublicationReader()
    {
        var fixture = Fixture.Create();
        var access = Access with
        {
            Binding = "vendor",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["unexpected"] = "opaque"
            }
        };
        var calls = new List<PublicationRegistryAccess>();
        var client = new PublicationReadClient((selected, _) =>
        {
            calls.Add(selected);
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding(selected));
        });

        var snapshot = await client.OpenChannelAsync(access, ChannelResource);

        await Assert.That(calls.Count).IsEqualTo(3);
        await Assert.That(calls[0].Binding).IsEqualTo("vendor");
        await Assert.That(calls[0].Parameters["unexpected"]).IsEqualTo("opaque");
        await Assert.That(snapshot.OpenRecord.Channel!.Registry.Parameters["unexpected"]).IsEqualTo("opaque");
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
    }

    [Test]
    [Arguments("git", "https://git.example.test/captures.git", "revision", "refs/heads/main")]
    [Arguments("oci", "oci://registry.example.test/captures", "reference", "release")]
    [Arguments("file", "file:///D:/captured", "reference", "release")]
    public async Task ChannelSelectionCanUseAMutableBindingReferenceWhileDescriptorsRemainPinned(
        string kind, string endpoint, string parameter, string selector)
    {
        var fixture = Fixture.Create();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { [parameter] = selector };
        if (kind == "file") { parameters["layout"] = "oci-layout"; }
        var access = new PublicationRegistryAccess(kind, endpoint, parameters);
        var calls = new List<PublicationRegistryAccess>();
        var client = new PublicationReadClient((selected, _) =>
        {
            calls.Add(selected);
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding(selected));
        });

        var opened = await client.OpenChannelAsync(access, ChannelResource);
        var record = PublicationOpenRecord.Parse(opened.OpenRecord.GetExactBytes());
        var reopened = await client.OpenRecordAsync(record);

        await Assert.That(record.Channel!.Registry.Parameters[parameter]).IsEqualTo(selector);
        await Assert.That(calls.Count(selected => selected.Binding == kind)).IsEqualTo(1);
        await Assert.That(reopened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(reopened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    [Arguments("git", "refs/heads/main")]
    [Arguments("git", "refs/tags/release")]
    [Arguments("oci", "latest")]
    [Arguments("file", "latest")]
    public async Task ProgrammaticChannelHeadsRejectMutableCaptureSelectorsBeforeOpeningTheirBinding(string kind, string selector)
    {
        var fixture = Fixture.Create();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [kind == "git" ? "revision" : "reference"] = selector
        };
        if (kind == "file")
        {
            parameters["layout"] = "oci-layout";
        }
        var access = Access with { Binding = kind, Parameters = parameters };
        fixture.ChannelMetadata = fixture.ChannelMetadata with
        {
            Head = fixture.ManifestDescriptor with
            {
                Reference = fixture.ManifestDescriptor.Reference with { Registry = access }
            }
        };
        var binding = fixture.Binding();
        var calls = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            calls++;
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });

        var error = await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unpinned channel head rejection.");

        await Assert.That(error.Code).IsEqualTo("unpinned_reference");
        await Assert.That(error.Path).IsEqualTo(
            "/reference/registry/parameters/" + (kind == "git" ? "revision" : "reference"));
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.Count).IsZero();
    }

    [Test]
    [Arguments("git", 40)]
    [Arguments("git", 64)]
    [Arguments("oci", 64)]
    [Arguments("file", 64)]
    public async Task PinnedCaptureSelectorsReachOnlyTheExplicitlySelectedBindingUnchanged(string kind, int digits)
    {
        var fixture = Fixture.Create();
        var selector = kind == "git" ? new string('A', digits) : "sha256:" + new string('a', digits);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [kind == "git" ? "revision" : "reference"] = selector
        };
        if (kind == "file")
        {
            parameters["layout"] = "oci-layout";
        }
        var access = new PublicationRegistryAccess(kind, kind switch
        {
            "git" => "https://git.example.test/captures.git",
            "oci" => "oci://registry.example.test/captures",
            _ => "file:///D:/captured"
        }, parameters);
        fixture.ChannelMetadata = fixture.ChannelMetadata with
        {
            Head = fixture.ManifestDescriptor with
            {
                Reference = fixture.ManifestDescriptor.Reference with { Registry = access }
            }
        };
        var calls = new List<PublicationRegistryAccess>();
        var opened = new List<FakeBinding>();
        var client = new PublicationReadClient((selected, _) =>
        {
            calls.Add(selected);
            var binding = fixture.Binding(selected);
            opened.Add(binding);
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });

        var snapshot = await client.OpenChannelAsync(Access, ChannelResource);

        await Assert.That(calls.Count).IsEqualTo(3);
        await Assert.That(calls[1].Binding).IsEqualTo(kind);
        await Assert.That(calls[1].Endpoint).IsEqualTo(access.Endpoint);
        await Assert.That(calls[1].Parameters[kind == "git" ? "revision" : "reference"]).IsEqualTo(selector);
        await Assert.That(opened[1].OpenedVersions.SequenceEqual([fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        await Assert.That(snapshot.OpenRecord.Snapshot.Reference.Registry.Parameters[
            kind == "git" ? "revision" : "reference"]).IsEqualTo(selector);
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    public async Task OpenChannelReadsOneCoherentMetaAndSelectsExactBindingsAndVersions()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var resolverCalls = new List<PublicationRegistryAccess>();
        var client = new PublicationReadClient((access, _) =>
        {
            resolverCalls.Add(access);
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });

        var snapshot = await client.OpenChannelAsync(Access, ChannelResource);

        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.SequenceEqual(new[]
        {
            fixture.ManifestDescriptor.Reference.Version,
            fixture.RegistryDescriptor.Reference.Version
        })).IsTrue();
        await Assert.That(binding.OpenedVersions[0]).IsEqualTo(fixture.ManifestDescriptor.Reference.Version);
        await Assert.That(binding.OpenedVersions[1]).IsEqualTo(fixture.RegistryDescriptor.Reference.Version);
        await Assert.That(resolverCalls.Count).IsEqualTo(3);
        await Assert.That(resolverCalls.All(access => PublicationReferenceComparer.ResourceReferencesEqual(
            access, ChannelResource, Access, ChannelResource))).IsTrue();
        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(snapshot.OpenRecord.Channel!.Epoch).IsEqualTo(new BigInteger(7));
    }

    [Test]
    [Arguments(false, "assembled")]
    [Arguments(false, "live-observation")]
    [Arguments(true, "assembled")]
    [Arguments(true, "live-observation")]
    public async Task AtomicSourceCaptureRejectsUnprovenClassificationsBeforeRegistryRead(
        bool openChannel, string capture)
    {
        var fixture = Fixture.Create(capture: capture);
        var binding = fixture.Binding();
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), requireAtomicSourceCapture: true);

        var error = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected capture policy rejection.");

        await Assert.That(error.Code).IsEqualTo("atomic_capture_unavailable");
        await Assert.That(error.Path).IsEqualTo("/capture");
        await Assert.That(binding.OpenedVersions.SequenceEqual(
            [fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        await Assert.That(binding.ChannelReadCount).IsEqualTo(openChannel ? 1 : 0);

        var ordinary = await OpenFixtureAsync(fixture.Client(), fixture, openChannel);
        await Assert.That(ordinary.Manifest.Capture).IsEqualTo(capture);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequiredExtensionRevokedDuringRegistryReadStopsBeforeOpeningAnyExtension(bool openChannel)
    {
        const string firstUri = "https://publisher.example.test/extensions/policy";
        const string secondUri = "urn:example:second";
        var fixture = Fixture.Create(requiredExtension: true, additionalRequiredExtension: secondUri);
        var binding = fixture.Binding();
        var manifest = PublicationManifest.Parse(fixture.ManifestBytes);
        var denied = manifest.Extensions[secondUri].Reference.Version;
        var revoked = false;
        binding.OpenOverride = version =>
        {
            if (version == fixture.RegistryDescriptor.Reference.Version) { revoked = true; }
            return null;
        };
        var first = new ExtensionValidator(firstUri);
        var second = new ExtensionValidator(secondUri);
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [first, second], canReadVersion: pin => !revoked || pin.Version != denied);

        var failure = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(revoked).IsTrue();
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version])).IsTrue();
        await Assert.That(first.Calls).IsZero();
        await Assert.That(second.Calls).IsZero();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AtomicSourceCaptureRequiresAMandatoryTrustedProvenanceValidator(
        bool openChannel, bool registerOptionalValidator)
    {
        const string optionalUri = "urn:example:optional-provenance";
        var fixture = Fixture.Create(requiredExtension: true, capture: "source-snapshot",
            additionalOptionalExtension: optionalUri);
        var binding = fixture.Binding();
        var ordinary = new ExtensionValidator("https://publisher.example.test/extensions/policy");
        var optional = new AtomicCaptureValidator(optionalUri);
        IPublicationExtensionValidator[] validators = registerOptionalValidator ? [ordinary, optional] : [ordinary];
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), extensionValidators: validators,
            requireAtomicSourceCapture: true);

        var error = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected provenance rejection.");

        await Assert.That(error.Code).IsEqualTo("atomic_capture_provenance_unsupported");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions");
        await Assert.That(ordinary.Calls).IsZero();
        await Assert.That(optional.Calls).IsZero();
        await Assert.That(binding.OpenedVersions.SequenceEqual(
            [fixture.ManifestDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    [Arguments(false, "trusted")]
    [Arguments(false, "other-source")]
    [Arguments(false, "non-atomic")]
    [Arguments(true, "trusted")]
    [Arguments(true, "other-source")]
    [Arguments(true, "non-atomic")]
    public async Task AtomicSourceCaptureAwaitsAndPropagatesTrustedProvenanceValidation(
        bool openChannel, string evidenceCase)
    {
        var extensionJson = evidenceCase switch
        {
            "trusted" => """{"source":"urn:example:trusted","atomic":true}""",
            "other-source" => """{"source":"urn:example:other","atomic":true}""",
            "non-atomic" => """{"source":"urn:example:trusted","atomic":false}""",
            _ => throw new InvalidOperationException("Unexpected test evidence.")
        };
        var fixture = Fixture.Create(requiredExtension: true, capture: "source-snapshot", extensionJson: extensionJson);
        var binding = fixture.Binding();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejection = new InvalidOperationException("The capture evidence does not establish the trusted source.");
        var validator = new AtomicCaptureValidator("https://publisher.example.test/extensions/policy",
            async (_, bytes, token) =>
            {
                entered.SetResult();
                await complete.Task.WaitAsync(token);
                using var evidence = JsonDocument.Parse(bytes);
                if (!string.Equals(evidence.RootElement.GetProperty("source").GetString(),
                        "urn:example:trusted", StringComparison.Ordinal) ||
                    !evidence.RootElement.GetProperty("atomic").GetBoolean())
                {
                    throw rejection;
                }
            });
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), extensionValidators: [validator],
            requireAtomicSourceCapture: true);

        var operation = OpenFixtureAsync(client, fixture, openChannel).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var acceptedBeforeValidation = operation.IsCompleted;
        complete.SetResult();
        if (evidenceCase != "trusted")
        {
            var error = await Assert.That(async () => await operation)
                .Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected evidence rejection.");
            await Assert.That(ReferenceEquals(error, rejection)).IsTrue();
        }
        else
        {
            var opened = await operation;
            await Assert.That(opened.Manifest.Capture).IsEqualTo("source-snapshot");
            await Assert.That(ReferenceEquals(validator.Snapshot, opened)).IsTrue();
        }

        await Assert.That(acceptedBeforeValidation).IsFalse();
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(validator.Bytes!.SequenceEqual(fixture.ExtensionBytes)).IsTrue();
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
            fixture.ExtensionDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AtomicSourceCaptureChecksEvidenceIntegrityBeforeValidation(bool openChannel, bool truncate)
    {
        var fixture = Fixture.Create(requiredExtension: true, capture: "source-snapshot");
        var bytes = (byte[])fixture.ExtensionBytes.Clone();
        bytes[0] ^= 1;
        fixture.Objects[fixture.ExtensionDescriptor.Reference.Version] = truncate ? bytes[..^1] : bytes;
        var validator = new AtomicCaptureValidator("https://publisher.example.test/extensions/policy");
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding()), extensionValidators: [validator],
            requireAtomicSourceCapture: true);

        var error = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected integrity rejection.");

        await Assert.That(error.Code).IsEqualTo(truncate ? "size_mismatch" : "digest_mismatch");
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    public async Task ShortPinnedReadDoesNotAllocateItsFullDeclaredSize()
    {
        var fixture = Fixture.Create();
        const int pinnedSize = 1024 * 1024;
        var descriptor = fixture.DocumentDescriptor with { Size = pinnedSize };
        var binding = fixture.Binding();
        binding.OpenOverride = _ => new MemoryStream([1], writable: false);
        var client = fixture.Client(binding);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var pending = client.ReadDescriptorAsync(descriptor, CancellationToken.None);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(pending.IsCompleted).IsTrue();
        var error = await Assert.That(async () => await pending).Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo("size_mismatch");
        await Assert.That(allocated).IsLessThan(pinnedSize / 2L);
    }

    [Test]
    public async Task BindingCannotChangeVerifiedRegistryBytesDuringDisposal()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        binding.OpenOverride = version => version == fixture.RegistryDescriptor.Reference.Version
            ? new MutatingDisposeStream(fixture.RegistryBytes)
            : null;

        var snapshot = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);
        var copy = snapshot.GetExactRegistryBytes();
        await Assert.That(copy.AsSpan().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        copy[0] = 0;
        await Assert.That(snapshot.GetExactRegistryBytes().AsSpan().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    [Arguments("channel")]
    [Arguments("record")]
    [Arguments("snapshot")]
    public async Task OversizedMandatoryProvenanceStopsBeforeRegistryAcquisition(string openMode)
    {
        var fixture = Fixture.Create(requiredExtension: true, capture: "source-snapshot",
            extensionJson: """{"policy":"exact"}""" + new string(' ', 16_384));
        var binding = fixture.Binding();
        var validator = new AtomicCaptureValidator("https://publisher.example.test/extensions/policy");
        var error = await Assert.That(async () => await Open(fixture.ExtensionBytes.Length - 1))
            .Throws<PublicationException>();

        await Assert.That(error!.Code).IsEqualTo("object_limit");
        await Assert.That(binding.OpenedVersions.SequenceEqual([fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        await Assert.That(validator.Calls).IsZero();

        var exact = await Open(fixture.ExtensionBytes.Length);
        await Assert.That(exact.Manifest.Capture).IsEqualTo("source-snapshot");
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(validator.Bytes!.SequenceEqual(fixture.ExtensionBytes)).IsTrue();

        ValueTask<PublicationOpenedSnapshot> Open(int maxBytes)
        {
            var client = new PublicationReadClient((_, _) =>
                ValueTask.FromResult<IPublicationReadBinding>(binding),
                maxDocumentBytes: maxBytes, extensionValidators: [validator], requireAtomicSourceCapture: true);
            return openMode == "snapshot" ? client.OpenSnapshotAsync(fixture.ManifestDescriptor)
                : OpenFixtureAsync(client, fixture, openMode == "channel");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AtomicSourceCaptureStillRequiresEveryMandatoryExtension(bool openChannel)
    {
        var fixture = Fixture.Create(requiredExtension: true, additionalRequiredExtension: "urn:example:unknown",
            capture: "source-snapshot");
        var binding = fixture.Binding();
        var validator = new AtomicCaptureValidator("https://publisher.example.test/extensions/policy");
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), extensionValidators: [validator],
            requireAtomicSourceCapture: true);

        var error = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected mandatory extension rejection.");

        await Assert.That(error.Code).IsEqualTo("unsupported_required_extension");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions/1");
        await Assert.That(validator.Calls).IsZero();
        await Assert.That(binding.OpenedVersions.SequenceEqual(
            [fixture.ManifestDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancellationDuringAtomicCaptureValidationCannotAcceptSnapshot(bool openChannel)
    {
        var fixture = Fixture.Create(requiredExtension: true, capture: "source-snapshot");
        using var cancellation = new CancellationTokenSource();
        var validator = new AtomicCaptureValidator("https://publisher.example.test/extensions/policy",
            (_, _, _) =>
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            });
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding()), extensionValidators: [validator],
            requireAtomicSourceCapture: true);

        var error = await Assert.That(async () =>
                await OpenFixtureAsync(client, fixture, openChannel, cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(validator.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AtomicSourceCaptureAcceptsALaterRequiredProvenanceExtension(bool openChannel)
    {
        const string provenanceUri = "urn:example:trusted-provenance";
        var fixture = Fixture.Create(requiredExtension: true, additionalRequiredExtension: provenanceUri,
            capture: "source-snapshot");
        var ordinary = new ExtensionValidator("https://publisher.example.test/extensions/policy");
        var provenance = new AtomicCaptureValidator(provenanceUri);
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding()),
            extensionValidators: [provenance, ordinary], requireAtomicSourceCapture: true);

        var opened = await OpenFixtureAsync(client, fixture, openChannel);

        await Assert.That(opened.Manifest.RequiredExtensions.SequenceEqual([
            ordinary.ExtensionUri, provenanceUri])).IsTrue();
        await Assert.That(ordinary.Calls).IsEqualTo(1);
        await Assert.That(provenance.Calls).IsEqualTo(1);
        await Assert.That(provenance.Bytes!.SequenceEqual(fixture.ExtensionBytes)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SourceSnapshotRequiresTrustedProvenanceEvenWithoutAtomicPolicy(bool openChannel)
    {
        var fixture = Fixture.Create(requiredExtension: true, capture: "source-snapshot");
        var validator = new ExtensionValidator("https://publisher.example.test/extensions/policy");
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding()), extensionValidators: [validator]);

        var error = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo("atomic_capture_provenance_unsupported");
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    [Arguments("channel", "absent")]
    [Arguments("record", "optional")]
    [Arguments("snapshot", "absent")]
    [Arguments("snapshot", "required")]
    public async Task RequestedProfileRequiresAMandatoryExtensionOnTheSelectedSnapshot(string mode, string declaration)
    {
        var uri = declaration == "absent" ? "urn:example:missing" : "https://publisher.example.test/extensions/policy";
        var fixture = Fixture.Create(requiredExtension: declaration == "required");
        var binding = fixture.Binding();
        var validator = new ExtensionValidator(uri);
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [validator], requiredProfileExtensions: [uri]);

        if (declaration == "required")
        {
            var opened = await Open();
            await Assert.That(opened.Manifest.RequiredExtensions.Single()).IsEqualTo(uri);
            await Assert.That(validator.Calls).IsEqualTo(1);
            return;
        }

        var error = await Assert.That(async () => await Open()).Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo("missing_profile_extension");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions");
        await Assert.That(binding.OpenedVersions.SequenceEqual([fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        await Assert.That(validator.Calls).IsZero();

        ValueTask<PublicationOpenedSnapshot> Open() => mode switch
        {
            "channel" => client.OpenChannelAsync(Access, ChannelResource),
            "record" => client.OpenRecordAsync(PublicationOpenRecord.Create("urn:example:release",
                fixture.ManifestDescriptor, fixture.RegistryDescriptor, "offline-complete")),
            _ => client.OpenSnapshotAsync(fixture.ManifestDescriptor)
        };
    }

    [Test]
    public async Task OpenChannelRejectsUnsupportedRequiredExtensionsBeforeReadingRegistry()
    {
        var fixture = Fixture.Create(requiredExtension: true);
        var binding = fixture.Binding();

        var error = await Assert.That(async () =>
                await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unsupported extension rejection.");

        await Assert.That(error.Code).IsEqualTo("unsupported_required_extension");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions/0");
        await Assert.That(binding.OpenedVersions.SequenceEqual(
            [fixture.ManifestDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    [Arguments("channel")]
    [Arguments("record")]
    [Arguments("snapshot")]
    public async Task RequiredExtensionDenialStopsOpeningBeforeReadingTheRegistry(string route)
    {
        const string uri = "https://publisher.example.test/extensions/policy";
        var fixture = Fixture.Create(requiredExtension: true);
        var binding = fixture.Binding();
        var validatorCalls = 0;
        var validator = new ExtensionValidator(uri, (_, _, _) =>
        {
            validatorCalls++;
            return ValueTask.CompletedTask;
        });
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [validator],
            canReadVersion: pin => pin.Version != fixture.ExtensionDescriptor.Reference.Version);

        var failure = await Assert.That(async () => await Open()).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(binding.OpenedVersions.SequenceEqual([fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        await Assert.That(validatorCalls).IsZero();

        ValueTask<PublicationOpenedSnapshot> Open() => route switch
        {
            "channel" => client.OpenChannelAsync(Access, ChannelResource),
            "record" => client.OpenRecordAsync(PublicationOpenRecord.Create("urn:example:release",
                fixture.ManifestDescriptor, fixture.RegistryDescriptor, "offline-complete")),
            _ => client.OpenSnapshotAsync(fixture.ManifestDescriptor)
        };
    }

    [Test]
    [Arguments(true, "manifest")]
    [Arguments(true, "registry")]
    [Arguments(true, "extension")]
    [Arguments(false, "manifest")]
    [Arguments(false, "registry")]
    [Arguments(false, "extension")]
    public async Task RequiredExtensionValidationCannotReturnASnapshotWithRevokedInputs(bool openChannel, string revokedObject)
    {
        var fixture = Fixture.Create(requiredExtension: true);
        var binding = fixture.Binding();
        var revokedVersion = revokedObject switch
        {
            "manifest" => fixture.ManifestDescriptor.Reference.Version,
            "registry" => fixture.RegistryDescriptor.Reference.Version,
            _ => fixture.ExtensionDescriptor.Reference.Version
        };
        var revoked = false;
        var validator = new ExtensionValidator("https://publisher.example.test/extensions/policy", (_, _, _) =>
        {
            revoked = true;
            return ValueTask.CompletedTask;
        });
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [validator], canReadVersion: reference => !revoked || reference.Version != revokedVersion);
        var failure = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(revoked).IsTrue();
        await Assert.That(binding.ChannelReadCount).IsEqualTo(openChannel ? 1 : 0);
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
            fixture.ExtensionDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    public async Task RecheckingAnOpenedContextHonorsRequiredExtensionRevocationWithoutOpeningItAgain()
    {
        var fixture = Fixture.Create(requiredExtension: true);
        var binding = fixture.Binding();
        var revoked = false;
        var validations = 0;
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [new ExtensionValidator("https://publisher.example.test/extensions/policy", (_, _, _) =>
            {
                validations++;
                return ValueTask.CompletedTask;
            })],
            canReadVersion: pin => !revoked || pin.Version != fixture.ExtensionDescriptor.Reference.Version);
        var snapshot = await OpenFixtureAsync(client, fixture, openChannel: true);
        snapshot.CheckRetainedContextPolicy(CancellationToken.None);
        var opened = binding.OpenedVersions.ToArray();
        revoked = true;

        var failure = await Assert.That(() => snapshot.CheckRetainedContextPolicy(CancellationToken.None))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(validations).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.SequenceEqual(opened)).IsTrue();
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequiredExtensionValidationIsAwaitedAgainstVerifiedPinnedBytes(bool openChannel)
    {
        var fixture = Fixture.Create(requiredExtension: true);
        var binding = fixture.Binding();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[]? document = null;
        var validator = new ExtensionValidator("https://publisher.example.test/extensions/policy",
            async (snapshot, _, token) =>
            {
                entered.SetResult();
                await complete.Task.WaitAsync(token);
                document = await snapshot.ReadDocumentAsync(fixture.DocumentDescriptor.Reference.Version, token);
            });
        var registrations = new List<IPublicationExtensionValidator> { validator };
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), extensionValidators: registrations);
        registrations.Clear();

        var operation = OpenFixtureAsync(client, fixture, openChannel).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var acceptedBeforeValidation = operation.IsCompleted;
        complete.SetResult();
        var opened = await operation;

        await Assert.That(acceptedBeforeValidation).IsFalse();
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(ReferenceEquals(validator.Snapshot, opened)).IsTrue();
        await Assert.That(validator.Bytes!.SequenceEqual(fixture.ExtensionBytes)).IsTrue();
        await Assert.That(document!.SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(binding.ChannelReadCount).IsEqualTo(openChannel ? 1 : 0);
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
            fixture.ExtensionDescriptor.Reference.Version, fixture.DocumentDescriptor.Reference.Version])).IsTrue();
        await Assert.That(binding.DisposeCount).IsEqualTo(binding.OpenedVersions.Count + binding.ChannelReadCount);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequiredExtensionSemanticFailurePreventsOpeningWithoutRetry(bool openChannel)
    {
        var fixture = Fixture.Create(requiredExtension: true);
        var binding = fixture.Binding();
        var rejection = new InvalidOperationException("The selected domain closure is incomplete.");
        var validator = new ExtensionValidator("https://publisher.example.test/extensions/policy",
            (_, _, _) => ValueTask.FromException(rejection));
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), extensionValidators: [validator]);

        var error = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected semantic rejection.");

        await Assert.That(ReferenceEquals(error, rejection)).IsTrue();
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(3);
        await Assert.That(binding.DisposeCount).IsEqualTo(3 + (openChannel ? 1 : 0));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RequiredExtensionIntegrityIsCheckedBeforeSemanticValidation(bool openChannel, bool truncate)
    {
        var fixture = Fixture.Create(requiredExtension: true);
        var bytes = (byte[])fixture.ExtensionBytes.Clone();
        bytes[0] ^= 1;
        fixture.Objects[fixture.ExtensionDescriptor.Reference.Version] = truncate ? bytes[..^1] : bytes;
        var validator = new ExtensionValidator("https://publisher.example.test/extensions/policy");
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding()), extensionValidators: [validator]);

        var error = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected integrity rejection.");

        await Assert.That(error.Code).IsEqualTo(truncate ? "size_mismatch" : "digest_mismatch");
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EveryRequiredExtensionMustBeSupportedBeforeAnyDomainValidation(bool openChannel)
    {
        var fixture = Fixture.Create(requiredExtension: true,
            additionalRequiredExtension: "https://publisher.example.test/extensions/Policy");
        var binding = fixture.Binding();
        var validator = new ExtensionValidator("https://publisher.example.test/extensions/policy");
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), extensionValidators: [validator]);

        var error = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unknown extension rejection.");

        await Assert.That(error.Code).IsEqualTo("unsupported_required_extension");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions/1");
        await Assert.That(validator.Calls).IsZero();
        await Assert.That(binding.OpenedVersions.SequenceEqual(
            [fixture.ManifestDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task RequiredExtensionsValidateInManifestOrderRatherThanRegistrationOrder(bool openChannel, bool revokeDuringFirst)
    {
        const string firstUri = "https://publisher.example.test/extensions/policy";
        const string secondUri = "urn:example:second";
        var fixture = Fixture.Create(requiredExtension: true, additionalRequiredExtension: secondUri);
        var binding = fixture.Binding();
        var revoked = false;
        var calls = new List<string>();
        var first = new ExtensionValidator(firstUri, (_, _, _) =>
        {
            calls.Add(firstUri);
            revoked = revokeDuringFirst;
            return ValueTask.CompletedTask;
        });
        var second = new ExtensionValidator(secondUri, (_, _, _) =>
        {
            calls.Add(secondUri);
            return ValueTask.CompletedTask;
        });
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), extensionValidators: [second, first],
            canReadVersion: pin => !revoked || pin.Version != fixture.ManifestDescriptor.Reference.Version);

        if (revokeDuringFirst)
        {
            var failure = await Assert.That(async () => await OpenFixtureAsync(client, fixture, openChannel))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("policy_denied");
            await Assert.That(calls.Single()).IsEqualTo(firstUri);
            await Assert.That(binding.OpenedVersions.SequenceEqual([
                fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
                fixture.ExtensionDescriptor.Reference.Version])).IsTrue();
            return;
        }
        var snapshot = await OpenFixtureAsync(client, fixture, openChannel);

        await Assert.That(calls.SequenceEqual([firstUri, secondUri])).IsTrue();
        await Assert.That(first.Calls).IsEqualTo(1);
        await Assert.That(second.Calls).IsEqualTo(1);
        await Assert.That(snapshot.Manifest.RequiredExtensions.SequenceEqual(calls)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancellationDuringExtensionValidationCannotReturnAnAcceptedSnapshot(bool openChannel)
    {
        var fixture = Fixture.Create(requiredExtension: true);
        using var cancellation = new CancellationTokenSource();
        var validator = new ExtensionValidator("https://publisher.example.test/extensions/policy",
            (_, _, _) =>
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            });
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding()), extensionValidators: [validator]);

        var error = await Assert.That(async () =>
                await OpenFixtureAsync(client, fixture, openChannel, cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(validator.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OptionalExtensionsAreNotInterpretedMerelyBecauseAValidatorIsRegistered(bool openChannel)
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        const string extension = "https://publisher.example.test/extensions/policy";
        var validator = new ExtensionValidator(extension);
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), extensionValidators: [validator]);

        var snapshot = await OpenFixtureAsync(client, fixture, openChannel);

        await Assert.That(validator.Calls).IsZero();
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version])).IsTrue();
        await Assert.That(snapshot.Manifest.RequiredExtensions.Count).IsZero();
        await Assert.That((await snapshot.ReadExtensionAsync(extension)).SequenceEqual(fixture.ExtensionBytes)).IsTrue();
        await Assert.That(validator.Calls).IsZero();
    }

    [Test]
    public async Task ExtensionRegistrationRejectsDuplicateNullAndRelativeUriValidators()
    {
        var validator = new ExtensionValidator("urn:example:extension");
        var fixture = Fixture.Create();
        var resolverCalls = 0;
        ValueTask<IPublicationReadBinding> Resolve(PublicationRegistryAccess _, CancellationToken token)
        {
            resolverCalls++;
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding());
        }

        await Assert.That(() => new PublicationReadClient(Resolve, extensionValidators: [validator, validator]))
            .Throws<ArgumentException>();
        await Assert.That(() => new PublicationReadClient(Resolve, extensionValidators: [null!]))
            .Throws<ArgumentNullException>();
        var error = await Assert.That(() => new PublicationReadClient(Resolve,
                extensionValidators: [new ExtensionValidator("/relative")]))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected URI rejection.");
        await Assert.That(error.Code).IsEqualTo("invalid_uri");
        await Assert.That(resolverCalls).IsZero();
    }

    private static ValueTask<PublicationOpenedSnapshot> OpenFixtureAsync(PublicationReadClient client,
        Fixture fixture, bool openChannel, CancellationToken cancellationToken = default) =>
        openChannel
            ? client.OpenChannelAsync(Access, ChannelResource, cancellationToken)
            : client.OpenRecordAsync(PublicationOpenRecord.Create("urn:example:release", fixture.ManifestDescriptor,
                fixture.RegistryDescriptor, "offline-complete"), cancellationToken);

    internal sealed class ExtensionValidator(string uri,
        Func<PublicationOpenedSnapshot, ReadOnlyMemory<byte>, CancellationToken, ValueTask>? validate = null)
        : IPublicationExtensionValidator
    {
        public string ExtensionUri => uri;
        internal int Calls { get; private set; }
        internal PublicationOpenedSnapshot? Snapshot { get; private set; }
        internal byte[]? Bytes { get; private set; }

        public async ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot,
            ReadOnlyMemory<byte> exactExtensionBytes, CancellationToken cancellationToken = default)
        {
            Calls++;
            Snapshot = snapshot;
            Bytes = exactExtensionBytes.ToArray();
            if (validate is not null)
            {
                await validate(snapshot, exactExtensionBytes, cancellationToken);
            }
        }
    }

    internal sealed class AtomicCaptureValidator(string uri,
        Func<PublicationOpenedSnapshot, ReadOnlyMemory<byte>, CancellationToken, ValueTask>? validate = null)
        : IPublicationAtomicSourceCaptureValidator
    {
        private readonly ExtensionValidator _inner = new(uri, validate);

        public string ExtensionUri => _inner.ExtensionUri;
        internal int Calls => _inner.Calls;
        internal PublicationOpenedSnapshot? Snapshot => _inner.Snapshot;
        internal byte[]? Bytes => _inner.Bytes;

        public ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot,
            ReadOnlyMemory<byte> exactExtensionBytes, CancellationToken cancellationToken = default) =>
            _inner.ValidateAsync(snapshot, exactExtensionBytes, cancellationToken);
    }

    [Test]
    public async Task OpenRecordRejectsUnsupportedRequiredExtensionsWithoutResolvingSources()
    {
        var fixture = Fixture.Create(requiredExtension: true);
        var sourceAccess = new PublicationRegistryAccess("http", "https://source.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var sourceSnapshot = fixture.ManifestDescriptor with
        {
            Reference = new PublicationVersionReference(sourceAccess,
                "/publications/source/snapshots/pinned/versions/manifest")
        };
        var openRecord = PublicationOpenRecordTests.ParseWithSource("urn:example:release", fixture.ManifestDescriptor,
            fixture.RegistryDescriptor, "offline-complete", new(sourceAccess, sourceSnapshot));
        var binding = fixture.Binding();
        var requests = new List<PublicationRegistryAccess>();
        var client = new PublicationReadClient((access, _) =>
        {
            requests.Add(access);
            if (access.Endpoint == sourceAccess.Endpoint)
            {
                throw new InvalidOperationException("The unsupported extension must not trigger source resolution.");
            }
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });

        var error = await Assert.That(async () => await client.OpenRecordAsync(openRecord))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected unsupported extension rejection.");

        await Assert.That(error.Code).IsEqualTo("unsupported_required_extension");
        await Assert.That(error.Path).IsEqualTo("/requiredExtensions/0");
        await Assert.That(binding.OpenedVersions.SequenceEqual(
            [fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        await Assert.That(requests.Select(static request => request.Endpoint)
            .SequenceEqual([Access.Endpoint])).IsTrue();
    }

    [Test]
    public async Task ExactManifestAndRegistryByteAccessorsReturnIndependentCopies()
    {
        var fixture = Fixture.Create();
        var snapshot = await fixture.Client().OpenChannelAsync(Access, ChannelResource);
        var manifestCopy = snapshot.GetExactManifestBytes();
        var registryCopy = snapshot.GetExactRegistryBytes();

        manifestCopy[0] ^= 0xff;
        registryCopy[0] ^= 0xff;

        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    public async Task OpenChannelRejectsASelectedBindingThatDoesNotMatchTheRequestedAccess()
    {
        var fixture = Fixture.Create();
        var wrongAccess = new PublicationRegistryAccess("http", "https://other.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var binding = fixture.Binding(wrongAccess);
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding));

        var error = await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected binding mismatch.");
        await Assert.That(error.Code).IsEqualTo("binding_mismatch");
        await Assert.That(binding.ChannelReadCount).IsZero();
    }

    [Test]
    [Arguments("/groups/g")]
    [Arguments("/publications/team")]
    [Arguments("/publications/team/snapshots/retained")]
    [Arguments("/publications/team/channels/stable/versions/1")]
    public async Task OpenChannelRejectsANonChannelResourceBeforeOpeningABinding(string path)
    {
        var resolverCalls = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            resolverCalls++;
            throw new InvalidOperationException("The resolver should not run for an invalid channel resource.");
        });

        var error = await Assert.That(async () => await client.OpenChannelAsync(Access, path))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected invalid channel rejection.");

        await Assert.That(error.Code).IsEqualTo("invalid_channel_resource");
        await Assert.That(resolverCalls).IsZero();
    }

    [Test]
    public async Task OpenChannelRejectsAManifestDescriptorBindingThatDoesNotMatchItsReference()
    {
        var fixture = Fixture.Create();
        var wrongAccess = new PublicationRegistryAccess("http", "https://other.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var resolverCalls = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            resolverCalls++;
            return ValueTask.FromResult<IPublicationReadBinding>(
                fixture.Binding(resolverCalls == 2 ? wrongAccess : Access));
        });

        var error = await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected descriptor binding mismatch.");

        await Assert.That(error.Code).IsEqualTo("binding_mismatch");
        await Assert.That(resolverCalls).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChannelRejectsInvalidHeadOrScopeBeforeAcquiringSnapshotObjects(bool invalidScope)
    {
        var fixture = Fixture.Create();
        fixture.ChannelMetadata = invalidScope ? fixture.ChannelMetadata with { Scope = "urn:example:%zz" } :
            fixture.ChannelMetadata with { Head = fixture.RegistryDescriptor };
        var binding = fixture.Binding();
        var failure = await Assert.That(async () => await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo(invalidScope ? "invalid_uri" : "snapshot_identity_mismatch");
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task OpenChannelRejectsShortLongAndDigestMismatchedDescriptorBodies()
    {
        foreach (var corrupt in new[] { "short", "long", "digest" })
        {
            var fixture = Fixture.Create();
            if (corrupt == "short")
            {
                fixture.Objects[fixture.ManifestDescriptor.Reference.Version] = fixture.ManifestBytes[..^1];
            }
            else if (corrupt == "long")
            {
                fixture.Objects[fixture.ManifestDescriptor.Reference.Version] = [.. fixture.ManifestBytes, 0x20];
            }
            else
            {
                var altered = (byte[])fixture.ManifestBytes.Clone();
                altered[^1] ^= 1;
                fixture.Objects[fixture.ManifestDescriptor.Reference.Version] = altered;
            }

            var client = fixture.Client();
            var error = await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
                .Throws<PublicationException>() ?? throw new InvalidOperationException($"Expected {corrupt} descriptor rejection.");
            await Assert.That(error.Code).IsEqualTo(corrupt == "digest" ? "digest_mismatch" : "size_mismatch");
        }
    }

    [Test]
    public async Task OpenChannelDoesNotRetryAnUnavailableExactVersionThroughAnotherBinding()
    {
        var fixture = Fixture.Create();
        fixture.Objects.Remove(fixture.ManifestDescriptor.Reference.Version);
        var binding = fixture.Binding();
        var resolverCalls = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            resolverCalls++;
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });

        await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
            .Throws<KeyNotFoundException>();

        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.SequenceEqual(
            [fixture.ManifestDescriptor.Reference.Version])).IsTrue();
        await Assert.That(resolverCalls).IsEqualTo(2);
    }

    [Test]
    public async Task OpenChannelDoesNotRetryWhenCallerPolicyDeniesBindingAccess()
    {
        var resolverCalls = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            resolverCalls++;
            return ValueTask.FromException<IPublicationReadBinding>(
                new UnauthorizedAccessException("The caller denied this Registry."));
        });

        await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
            .Throws<UnauthorizedAccessException>();

        await Assert.That(resolverCalls).IsEqualTo(1);
    }

    [Test]
    public async Task OpenRecordReopensPinnedDescriptorsWithoutReadingItsChannel()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var initial = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);

        var reopened = await fixture.Client(binding).OpenRecordAsync(initial.OpenRecord);

        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.SequenceEqual(new[]
        {
            fixture.ManifestDescriptor.Reference.Version,
            fixture.RegistryDescriptor.Reference.Version,
            fixture.ManifestDescriptor.Reference.Version,
            fixture.RegistryDescriptor.Reference.Version
        })).IsTrue();
        await Assert.That(reopened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
    }

    [Test]
    [Arguments("authorized")]
    [Arguments("denied")]
    [Arguments("wrong-scope")]
    public async Task ForeignChannelHeadRequiresIndependentAccessAndMatchingScope(string scenario)
    {
        var fixture = Fixture.Create();
        var foreign = Access with { Endpoint = "https://other.example.test" };
        var head = fixture.ManifestDescriptor with
        {
            Reference = fixture.ManifestDescriptor.Reference with { Registry = foreign }
        };
        var channel = new FakeBinding(Access, fixture.ChannelMetadata with
        {
            Scope = scenario == "wrong-scope" ? "urn:example:other" : fixture.ChannelMetadata.Scope,
            Head = head
        }, new Dictionary<string, byte[]>(), int.MaxValue);
        var remote = new FakeBinding(foreign, fixture.ChannelMetadata,
            new Dictionary<string, byte[]> { [head.Reference.Version] = fixture.ManifestBytes }, int.MaxValue);
        var registry = fixture.Binding();
        var client = new PublicationReadClient((access, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(access.Endpoint == foreign.Endpoint
                ? remote : channel.ChannelReadCount == 0 ? channel : registry),
            canReadVersion: reference => reference.Registry.Endpoint != foreign.Endpoint || scenario != "denied");
        if (scenario == "authorized")
        {
            var opened = await client.OpenChannelAsync(Access, ChannelResource);
            await Assert.That(opened.OpenRecord.Channel!.Registry.Endpoint).IsEqualTo(Access.Endpoint);
            await Assert.That(opened.OpenRecord.Snapshot.Reference.Registry.Endpoint).IsEqualTo(foreign.Endpoint);
            await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo(scenario == "denied" ? "policy_denied" : "inconsistent_snapshot");
        }
        await Assert.That(channel.ChannelReadCount).IsEqualTo(1);
        await Assert.That(remote.OpenedVersions.Count).IsEqualTo(scenario == "denied" ? 0 : 1);
        await Assert.That(registry.OpenedVersions.Count).IsEqualTo(scenario == "authorized" ? 1 : 0);
    }

    [Test]
    public async Task OpenChannelRejectsNegativeEpochAndChannelManifestScopeMismatch()
    {
        var negative = Fixture.Create();
        negative.ChannelMetadata = negative.ChannelMetadata with { Epoch = BigInteger.MinusOne };
        var negativeBinding = negative.Binding();
        var negativeError = await Assert.That(async () =>
                await negative.Client(negativeBinding).OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected negative epoch rejection.");
        await Assert.That(negativeError.Code).IsEqualTo("invalid_channel_meta");
        await Assert.That(negativeBinding.ChannelReadCount).IsEqualTo(1);

        var mismatched = Fixture.Create();
        mismatched.ChannelMetadata = mismatched.ChannelMetadata with { Scope = "urn:example:other" };
        var scopeError = await Assert.That(async () =>
                await mismatched.Client().OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected scope mismatch.");
        await Assert.That(scopeError.Code).IsEqualTo("inconsistent_snapshot");
    }

    [Test]
    public async Task OpenChannelAcceptsZeroEpoch()
    {
        var fixture = Fixture.Create();
        fixture.ChannelMetadata = fixture.ChannelMetadata with { Epoch = BigInteger.Zero };

        var snapshot = await fixture.Client().OpenChannelAsync(Access, ChannelResource);

        await Assert.That(snapshot.OpenRecord.Channel!.Epoch).IsEqualTo(BigInteger.Zero);
    }

    [Test]
    public async Task ConstrainedChannelOpenDoesNotFallBackToACompatibleParent()
    {
        var fixture = Fixture.Create(requiredExtension: true, capture: "source-snapshot");
        var historical = PublicationManifest.Parse(fixture.ManifestBytes);
        var current = PublicationManifest.Create(historical.Scope, "live-observation", historical.Completeness,
            historical.Registry, historical.Documents, parent: fixture.ManifestDescriptor);
        var bytes = current.GetExactBytes();
        var head = Fixture.Descriptor($"/publications/team/snapshots/{current.SnapshotId}/versions/manifest", bytes);
        fixture.Objects.Add(head.Reference.Version, bytes);
        fixture.ChannelMetadata = fixture.ChannelMetadata with { Head = head };

        var binding = fixture.Binding();
        var validator = new AtomicCaptureValidator("https://publisher.example.test/extensions/policy");
        var constrained = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [validator], requireAtomicSourceCapture: true);

        var error = await Assert.That(async () => await constrained.OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo("atomic_capture_unavailable");
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.SequenceEqual([head.Reference.Version])).IsTrue();
        await Assert.That(validator.Calls).IsZero();

        var old = await constrained.OpenSnapshotAsync(fixture.ManifestDescriptor);
        await Assert.That(old.Manifest.SnapshotId).IsEqualTo(historical.SnapshotId);
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);

        var raw = await fixture.Client().OpenChannelAsync(Access, ChannelResource);
        await Assert.That(raw.Manifest.SnapshotId).IsEqualTo(current.SnapshotId);
    }

    [Test]
    public async Task PinnedDocumentAndExtensionReadsDoNotRereadChannelMetadata()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var snapshot = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);

        var document = await snapshot.ReadDocumentAsync("/groups/g/resources/r/versions/v1");
        var extension = await snapshot.ReadExtensionAsync("https://publisher.example.test/extensions/policy");

        await Assert.That(document.SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(extension.SequenceEqual(fixture.ExtensionBytes)).IsTrue();
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions).Contains(fixture.DocumentDescriptor.Reference.Version);
        await Assert.That(binding.OpenedVersions).Contains(fixture.ExtensionDescriptor.Reference.Version);
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(4);
    }

    [Test]
    [Arguments("channel")]
    [Arguments("pin")]
    [Arguments("record")]
    public async Task RequiredExtensionRevocationStopsTheInitialRegistryRead(string entryPoint)
    {
        var fixture = Fixture.Create(requiredExtension: true,
            registryJson: """{"registryid":"captured"}""" + new string(' ', 128 * 1024));
        var binding = fixture.Binding();
        var denied = false;
        using var stream = new ObservedDocumentStream(fixture.RegistryBytes, () => denied = true);
        binding.OpenOverride = version => version == fixture.RegistryDescriptor.Reference.Version ? stream : null;
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [new ExtensionValidator("https://publisher.example.test/extensions/policy",
                static (_, _, _) => ValueTask.CompletedTask)],
            canReadVersion: pin => !denied || pin.Version != fixture.ExtensionDescriptor.Reference.Version);
        var record = PublicationOpenRecord.Create("urn:example:release", fixture.ManifestDescriptor,
            fixture.RegistryDescriptor, "offline-complete");

        var failure = await Assert.That(async () => await (entryPoint switch
        {
            "channel" => client.OpenChannelAsync(Access, ChannelResource),
            "pin" => client.OpenSnapshotAsync(fixture.ManifestDescriptor),
            _ => client.OpenRecordAsync(record)
        })).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(stream.BytesDelivered).IsEqualTo(64 * 1024);
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    public async Task RevocationOnATruncatedReadTakesPrecedenceOverTheSizeDiagnostic()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var version = fixture.DocumentDescriptor.Reference.Version;
        var denied = false;
        using var stream = new ObservedDocumentStream([], () => denied = true);
        binding.OpenOverride = target => target == version ? stream : null;
        var reader = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            canReadVersion: pin => pin.Version != version || !denied);
        var opened = await reader.OpenSnapshotAsync(fixture.ManifestDescriptor);

        var failure = await Assert.That(async () => await opened.ReadDocumentAsync(opened.Manifest.Documents.Single().ViewVersion))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(stream.BytesDelivered).IsEqualTo(0);
    }

    [Test]
    [Arguments("none")]
    [Arguments("document")]
    [Arguments("extension")]
    public async Task PinnedDocumentReadsVerifyInChunksAndStopAfterPolicyRevocation(string revoke)
    {
        var fixture = Fixture.Create(requiredExtension: true, documentJson: "\"" + new string('x', 192 * 1024) + "\"");
        var binding = fixture.Binding();
        var version = fixture.DocumentDescriptor.Reference.Version;
        var revokedVersion = revoke == "extension" ? fixture.ExtensionDescriptor.Reference.Version : version;
        var denied = false;
        using var stream = new ObservedDocumentStream(fixture.DocumentBytes, () => denied = revoke != "none");
        binding.OpenOverride = target => target == version ? stream : null;
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [new ExtensionValidator("https://publisher.example.test/extensions/policy",
                static (_, _, _) => ValueTask.CompletedTask)],
            canReadVersion: pin => pin.Version != revokedVersion || !denied);
        var snapshot = await client.OpenChannelAsync(Access, ChannelResource);

        if (revoke != "none")
        {
            var error = await Assert.That(async () => await snapshot.ReadDocumentAsync(version))
                .Throws<PublicationException>();
            await Assert.That(error!.Code).IsEqualTo("policy_denied");
            await Assert.That(stream.BytesDelivered).IsEqualTo(64 * 1024);
        }
        else
        {
            var bytes = await snapshot.ReadDocumentAsync(version);
            await Assert.That(bytes.AsSpan().SequenceEqual(fixture.DocumentBytes)).IsTrue();
            await Assert.That(stream.BytesDelivered).IsEqualTo(bytes.Length);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PinnedDocumentReadCannotOutliveRequiredContextPolicy(bool revokeDuringRead)
    {
        var fixture = Fixture.Create(requiredExtension: true);
        var binding = fixture.Binding();
        var revoked = false;
        var documentVersion = fixture.DocumentDescriptor.Reference.Version;
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [new ExtensionValidator("https://publisher.example.test/extensions/policy",
                static (_, _, _) => ValueTask.CompletedTask)],
            canReadVersion: pin => !revoked || pin.Version != fixture.ExtensionDescriptor.Reference.Version);
        var snapshot = await client.OpenChannelAsync(Access, ChannelResource);
        if (revokeDuringRead)
        {
            binding.OpenOverride = version =>
            {
                if (version == documentVersion) { revoked = true; }
                return null;
            };
        }
        else
        {
            revoked = true;
        }
        var failure = await Assert.That(async () => await snapshot.ReadDocumentAsync("/groups/g/resources/r/versions/v1"))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(binding.OpenedVersions.Count(version => version == documentVersion)).IsEqualTo(revokeDuringRead ? 1 : 0);
        await Assert.That(binding.OpenedVersions.Count(version => version == fixture.ExtensionDescriptor.Reference.Version)).IsEqualTo(1);
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("missing", "object_not_found")]
    [Arguments("revoked", "policy_denied")]
    [Arguments("corrupt", "digest_mismatch")]
    public async Task PinnedReadDoesNotRetryWhenBytesBecomeUnavailable(string failureMode, string expectedCode)
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var selectedVersion = fixture.DocumentDescriptor.Reference.Version;
        using var revoked = new RevokedDocumentStream(fixture.DocumentBytes);
        binding.OpenOverride = version =>
        {
            if (version != selectedVersion) { return null; }
            if (failureMode == "revoked") { return revoked; }
            if (failureMode == "corrupt")
            {
                var corrupted = (byte[])fixture.DocumentBytes.Clone();
                corrupted[^1] ^= 1;
                return new MemoryStream(corrupted, writable: false);
            }
            throw new PublicationException("object_not_found", "", "The pinned object is no longer retained.");
        };
        var snapshot = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);

        var failure = await Assert.That(async () => await snapshot.ReadDocumentAsync("/groups/g/resources/r/versions/v1"))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo(expectedCode);
        await Assert.That(revoked.BytesDelivered).IsEqualTo(failureMode == "revoked" ? 1 : 0);
        if (failureMode == "revoked") { await Assert.That(revoked.CanRead).IsFalse(); }
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version, selectedVersion])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SnapshotRefusesCopiesAndExtensionReadsAfterManifestOrRegistryRevocation(bool manifest)
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var revoked = false;
        var selected = manifest ? fixture.ManifestDescriptor : fixture.RegistryDescriptor;
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            canReadVersion: reference => !revoked || reference.Version != selected.Reference.Version);
        var snapshot = await client.OpenSnapshotAsync(fixture.ManifestDescriptor);
        var retainedManifest = snapshot.GetExactManifestBytes();
        var retainedRegistry = snapshot.GetExactRegistryBytes();
        revoked = true;
        var manifestFailure = await Assert.That(snapshot.GetExactManifestBytes).Throws<PublicationException>();
        await Assert.That(manifestFailure!.Code).IsEqualTo("policy_denied");
        var registryFailure = await Assert.That(snapshot.GetExactRegistryBytes).Throws<PublicationException>();
        await Assert.That(registryFailure!.Code).IsEqualTo("policy_denied");
        var extensionFailure = await Assert.That(async () =>
            await snapshot.ReadExtensionAsync("https://publisher.example.test/extensions/policy")).Throws<PublicationException>();
        await Assert.That(extensionFailure!.Code).IsEqualTo("policy_denied");
        await Assert.That(retainedManifest.SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(retainedRegistry.SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CallerVersionPolicyCanRevokeAPinnedReadBeforeDispatchOrDelivery(bool revokeDuringRead)
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding();
        var selected = fixture.DocumentDescriptor.Reference.Version;
        var checks = new List<string>();
        var resolverCalls = 0;
        var armed = false;
        var permitted = true;
        var client = new PublicationReadClient((_, _) =>
        {
            resolverCalls++;
            return ValueTask.FromResult<IPublicationReadBinding>(new DisposeMutatingBinding(binding, () =>
            {
                if (armed && revokeDuringRead) { permitted = false; }
            }));
        }, canReadVersion: reference =>
        {
            checks.Add(reference.Version);
            return reference.Version != selected || permitted;
        });
        var snapshot = await client.OpenChannelAsync(Access, ChannelResource);
        var initialResolverCalls = resolverCalls;
        var initialVersions = binding.OpenedVersions.Count;
        checks.Clear();
        armed = true;
        permitted = revokeDuringRead;

        var failure = await Assert.That(async () => await snapshot.ReadDocumentAsync("/groups/g/resources/r/versions/v1"))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(resolverCalls - initialResolverCalls).IsEqualTo(revokeDuringRead ? 1 : 0);
        await Assert.That(binding.OpenedVersions.Count - initialVersions).IsEqualTo(revokeDuringRead ? 1 : 0);
        await Assert.That(checks.Take(2).SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version])).IsTrue();
        var manifestVersion = fixture.ManifestDescriptor.Reference.Version;
        var registryVersion = fixture.RegistryDescriptor.Reference.Version;
        await Assert.That(checks.All(version => version == selected || version == manifestVersion || version == registryVersion)).IsTrue();
        await Assert.That(checks[^1]).IsEqualTo(selected);
        await Assert.That(checks.Count(version => version == selected) > 1).IsEqualTo(revokeDuringRead);
    }

    [Test]
    [Arguments("resolver")]
    [Arguments("metadata")]
    public async Task ChannelOpenStopsAfterCancellationFromAnUncooperativeBinding(string phase)
    {
        var fixture = Fixture.Create();
        using var cancellation = new CancellationTokenSource();
        CancelingReadBinding? selected = null;
        var resolutions = 0;
        var client = new PublicationReadClient((_, _) =>
        {
            resolutions++;
            selected = new CancelingReadBinding(fixture, phase, cancellation);
            if (phase == "resolver") { cancellation.Cancel(); }
            return ValueTask.FromResult<IPublicationReadBinding>(selected);
        });

        var error = await Assert.That(async () =>
                await client.OpenChannelAsync(Access, ChannelResource, cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        var binding = selected ?? throw new InvalidOperationException("Expected a binding.");
        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(resolutions).IsEqualTo(1);
        await Assert.That(binding.ChannelReadCount).IsEqualTo(phase == "metadata" ? 1 : 0);
        await Assert.That(binding.OpenCount).IsZero();
        await Assert.That(binding.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("resolver", false)]
    [Arguments("resolver", true)]
    [Arguments("open", false)]
    [Arguments("open", true)]
    [Arguments("data", false)]
    [Arguments("data", true)]
    [Arguments("eof", false)]
    [Arguments("eof", true)]
    [Arguments("stream-dispose", false)]
    [Arguments("stream-dispose", true)]
    [Arguments("binding-dispose", false)]
    [Arguments("binding-dispose", true)]
    public async Task PinnedReadsObserveCancellationFromUncooperativeBindingsAndStreams(string phase, bool extension)
    {
        var fixture = Fixture.Create();
        using var cancellation = new CancellationTokenSource();
        var armed = false;
        CancelingReadBinding? selected = null;
        var client = new PublicationReadClient((_, _) =>
        {
            var binding = new CancelingReadBinding(fixture, armed ? phase : "none", cancellation);
            if (armed)
            {
                selected = binding;
                if (phase == "resolver") { cancellation.Cancel(); }
            }
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });
        var opened = await client.OpenChannelAsync(Access, ChannelResource);
        armed = true;

        var error = await Assert.That(async () =>
                extension
                    ? await opened.ReadExtensionAsync("https://publisher.example.test/extensions/policy", cancellation.Token)
                    : await opened.ReadDocumentAsync("/groups/g/resources/r/versions/v1", cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        var binding = selected ?? throw new InvalidOperationException("Expected a binding.");
        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(binding.DisposeCount).IsEqualTo(1);
        await Assert.That(binding.ChannelReadCount).IsZero();
        if (phase == "resolver")
        {
            await Assert.That(binding.OpenCount).IsZero();
            await Assert.That(binding.Stream is null).IsTrue();
        }
        else
        {
            var stream = binding.Stream ?? throw new InvalidOperationException("Expected a document stream.");
            await Assert.That(binding.OpenCount).IsEqualTo(1);
            await Assert.That(stream.Disposed).IsTrue();
            await Assert.That(stream.ReadCount).IsEqualTo(phase switch
            {
                "open" => 0,
                "data" => 1,
                _ => 2
            });
        }
    }

    [Test]
    public async Task NullDocumentStreamReportsTheInvalidBindingAndDisposesIt()
    {
        var fixture = Fixture.Create();
        using var cancellation = new CancellationTokenSource();
        var armed = false;
        CancelingReadBinding? selected = null;
        var client = new PublicationReadClient((_, _) =>
        {
            var binding = new CancelingReadBinding(fixture, armed ? "null-stream" : "none", cancellation);
            if (armed) { selected = binding; }
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });
        var opened = await client.OpenChannelAsync(Access, ChannelResource);
        armed = true;

        var error = await Assert.That(async () =>
                await opened.ReadDocumentAsync("/groups/g/resources/r/versions/v1"))
            .Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected an invalid binding.");

        await Assert.That(error.Message).Contains("no readable Version document stream");
        await Assert.That(selected!.OpenCount).IsEqualTo(1);
        await Assert.That(selected.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CanceledChannelOpenRetainsBindingDisposalFailure(bool duringResolution)
    {
        var fixture = Fixture.Create();
        using var cancellation = new CancellationTokenSource();
        CancelingReadBinding? selected = null;
        var client = new PublicationReadClient((_, _) =>
        {
            selected = new CancelingReadBinding(fixture, "metadata-with-dispose-failure", cancellation);
            if (duringResolution) { cancellation.Cancel(); }
            return ValueTask.FromResult<IPublicationReadBinding>(selected);
        });

        var error = await Assert.That(async () =>
                await client.OpenChannelAsync(Access, ChannelResource, cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That((error.Data["Publication.BindingDisposeFailure"] as IOException)?.Message)
            .IsEqualTo("binding disposal failed");
        await Assert.That(selected!.ChannelReadCount).IsEqualTo(duringResolution ? 0 : 1);
        await Assert.That(selected.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PinnedReadRetainsBothDisposalFailuresOnTheOriginalError(bool canceled)
    {
        var fixture = Fixture.Create();
        using var cancellation = new CancellationTokenSource();
        var armed = false;
        CancelingReadBinding? selected = null;
        var client = new PublicationReadClient((_, _) =>
        {
            var phase = armed
                ? canceled ? "data-with-dispose-failures" : "read-with-dispose-failures"
                : "none";
            var binding = new CancelingReadBinding(fixture, phase, cancellation);
            if (armed) { selected = binding; }
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });
        var opened = await client.OpenChannelAsync(Access, ChannelResource);
        armed = true;

        Exception error;
        if (canceled)
        {
            var canceledError = await Assert.That(async () =>
                    await opened.ReadDocumentAsync("/groups/g/resources/r/versions/v1", cancellation.Token))
                .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");
            await Assert.That(canceledError.CancellationToken).IsEqualTo(cancellation.Token);
            error = canceledError;
        }
        else
        {
            var readError = await Assert.That(async () =>
                    await opened.ReadDocumentAsync("/groups/g/resources/r/versions/v1", cancellation.Token))
                .Throws<IOException>() ?? throw new InvalidOperationException("Expected the read failure.");
            await Assert.That(readError.Message).IsEqualTo("document read failed");
            error = readError;
        }

        await Assert.That((error.Data["Publication.StreamDisposeFailure"] as IOException)?.Message)
            .IsEqualTo("stream disposal failed");
        await Assert.That((error.Data["Publication.BindingDisposeFailure"] as IOException)?.Message)
            .IsEqualTo("binding disposal failed");
        await Assert.That(selected!.DisposeCount).IsEqualTo(1);
        await Assert.That(selected.Stream!.Disposed).IsTrue();
        await Assert.That(selected.Stream.ReadCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("stream-dispose-failure", "stream disposal failed")]
    [Arguments("binding-dispose-failure", "binding disposal failed")]
    [Arguments("both-dispose-failures", "stream disposal failed")]
    public async Task PinnedReadReportsDisposalFailuresAfterSuccessfulContentReads(string phase, string message)
    {
        var fixture = Fixture.Create();
        using var cancellation = new CancellationTokenSource();
        var armed = false;
        CancelingReadBinding? selected = null;
        var client = new PublicationReadClient((_, _) =>
        {
            var binding = new CancelingReadBinding(fixture, armed ? phase : "none", cancellation);
            if (armed) { selected = binding; }
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });
        var opened = await client.OpenChannelAsync(Access, ChannelResource);
        armed = true;

        var error = await Assert.That(async () =>
                await opened.ReadDocumentAsync("/groups/g/resources/r/versions/v1"))
            .Throws<IOException>() ?? throw new InvalidOperationException("Expected a disposal failure.");

        await Assert.That(error.Message).IsEqualTo(message);
        await Assert.That(selected!.DisposeCount).IsEqualTo(1);
        await Assert.That(selected.Stream!.Disposed).IsTrue();
        await Assert.That(selected.Stream.ReadCount).IsEqualTo(2);
        if (phase == "both-dispose-failures")
        {
            await Assert.That((error.Data["Publication.BindingDisposeFailure"] as IOException)?.Message)
                .IsEqualTo("binding disposal failed");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PinnedReadsObserveCancellationAtEmptyOrOversizedEof(bool oversized)
    {
        var fixture = Fixture.Create(emptyDocument: !oversized);
        using var cancellation = new CancellationTokenSource();
        var armed = false;
        CancelingReadBinding? selected = null;
        var client = new PublicationReadClient((_, _) =>
        {
            var binding = new CancelingReadBinding(fixture, armed ? oversized ? "extra" : "eof" : "none",
                cancellation);
            if (armed) { selected = binding; }
            return ValueTask.FromResult<IPublicationReadBinding>(binding);
        });
        var opened = await client.OpenChannelAsync(Access, ChannelResource);
        if (oversized)
        {
            fixture.Objects[fixture.DocumentDescriptor.Reference.Version] = [.. fixture.DocumentBytes, 0];
        }
        armed = true;

        var error = await Assert.That(async () =>
                await opened.ReadDocumentAsync("/groups/g/resources/r/versions/v1", cancellation.Token))
            .Throws<OperationCanceledException>() ?? throw new InvalidOperationException("Expected cancellation.");

        await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(selected!.DisposeCount).IsEqualTo(1);
        await Assert.That(selected.Stream!.Disposed).IsTrue();
        await Assert.That(selected.Stream.ReadCount).IsEqualTo(oversized ? 2 : 1);
    }

    [Test]
    public async Task OpenChannelReadsDescriptorsAcrossPartialStreamReads()
    {
        var fixture = Fixture.Create();
        var binding = fixture.Binding(maxReadSize: 3);

        var snapshot = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);

        await Assert.That(snapshot.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(snapshot.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
    }

    [Test]
    public async Task PinnedReadsRejectMissingLookupsAndOpenMaterializedSnapshotsWithSources()
    {
        var fixture = Fixture.Create();
        var snapshot = await fixture.Client().OpenChannelAsync(Access, ChannelResource);
        var missingDocument = await Assert.That(async () =>
                await snapshot.ReadDocumentAsync("/groups/g/resources/absent/versions/v1"))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing document.");
        await Assert.That(missingDocument.Code).IsEqualTo("object_not_found");
        var missingExtension = await Assert.That(async () =>
                await snapshot.ReadExtensionAsync("https://publisher.example.test/extensions/missing"))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected missing extension.");
        await Assert.That(missingExtension.Code).IsEqualTo("object_not_found");

        var sourceAccess = new PublicationRegistryAccess("http", "https://source.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var sourceSnapshot = fixture.ManifestDescriptor with
        {
            Reference = new PublicationVersionReference(sourceAccess, "/publications/source/snapshots/pinned/versions/manifest")
        };
        var source = new PublicationSnapshotSource(sourceAccess, sourceSnapshot);
        var withSources = PublicationOpenRecordTests.ParseWithSource("urn:example:release", fixture.ManifestDescriptor,
            fixture.RegistryDescriptor, "offline-complete", source);
        var sourceBinding = fixture.Binding();
        var opened = await fixture.Client(sourceBinding).OpenRecordAsync(withSources);

        await Assert.That(opened.OpenRecord.Sources.Count).IsEqualTo(1);
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(sourceBinding.ChannelReadCount).IsZero();
        await Assert.That(sourceBinding.OpenedVersions).Contains(fixture.ManifestDescriptor.Reference.Version);
        await Assert.That(sourceBinding.OpenedVersions).Contains(fixture.RegistryDescriptor.Reference.Version);
        await Assert.That(sourceBinding.OpenedVersions.Count).IsEqualTo(2);
    }

    [Test]
    public async Task OpenChannelRejectsDescriptorSizesOutsideTheConfiguredBudget()
    {
        var fixture = Fixture.Create();
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding()), maxDocumentBytes: 4);

        var error = await Assert.That(async () => await client.OpenChannelAsync(Access, ChannelResource))
            .Throws<PublicationException>() ?? throw new InvalidOperationException("Expected document limit rejection.");
        await Assert.That(error.Code).IsEqualTo("object_limit");

        var exactBudgetFixture = Fixture.Create();
        var exactBudgetClient = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(exactBudgetFixture.Binding()),
            maxDocumentBytes: exactBudgetFixture.ManifestBytes.Length);
        var exactBudgetSnapshot = await exactBudgetClient.OpenChannelAsync(Access, ChannelResource);
        await Assert.That(exactBudgetSnapshot.GetExactManifestBytes()
            .SequenceEqual(exactBudgetFixture.ManifestBytes)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompositionChecksJsonByteBudgetBeforeFetchingTheAffectedPin(bool constituent)
    {
        var fixture = Fixture.Create();
        var limit = new RegistryJsonLimits().MaxBytes;
        var second = Fixture.Create(capture: "live-observation");
        var compositionBytes = PublicationComposition.Encode(
            [new(Access, fixture.ManifestDescriptor), new(Access, second.ManifestDescriptor with { Size = limit + 1 })],
            fixture.RegistryDescriptor, fixture.RegistryDescriptor);
        var composition = PublicationComposition.Parse(compositionBytes);
        fixture = Fixture.Create(additionalOptionalExtension: PublicationComposition.ExtensionUri,
            extensionJson: constituent ? Encoding.UTF8.GetString(compositionBytes) : new string(' ', limit + 1));
        var binding = fixture.Binding();
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            maxDocumentBytes: limit + 1);
        var opened = await client.OpenChannelAsync(Access, ChannelResource);
        var openedBefore = binding.OpenedVersions.Count;

        var failure = await Assert.That(async () =>
        {
            if (constituent) { _ = await opened.OpenCompositionSourcesAsync(composition, limit + 1, CancellationToken.None); }
            else { _ = await opened.ReadCompositionAsync(); }
        }).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("byte_limit");
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(openedBefore);
    }

    [Test]
    public async Task CompositionRejectsAnOversizedModelBeforeFetchingThePolicy()
    {
        const int maxBytes = 8192;
        var fixture = Fixture.Create();
        var model = fixture.RegistryDescriptor with
        {
            Reference = new(Access, "/publications/team/objects/model/versions/1"),
            Size = maxBytes + 1
        };
        var composition = PublicationComposition.Encode(
            [new(Access, fixture.ManifestDescriptor)], fixture.RegistryDescriptor, model);
        fixture = Fixture.Create(additionalOptionalExtension: PublicationComposition.ExtensionUri,
            extensionJson: Encoding.UTF8.GetString(composition));
        var binding = fixture.Binding();
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            maxDocumentBytes: maxBytes);
        var opened = await client.OpenChannelAsync(Access, ChannelResource);

        var failure = await Assert.That(async () => await opened.OpenCompositionInputsAsync())
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("object_limit");
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
            fixture.ExtensionDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompositionPreflightsAuthorizationBeforeOpeningItsDefinitionOrSourceBatch(bool denyModel)
    {
        var first = Fixture.Create(capture: "live-observation");
        var second = Fixture.Create(documentJson: """{"payload":"another"}""");
        var policy = "{}"u8.ToArray();
        var model = """{"groups":{}}"""u8.ToArray();
        var policyDescriptor = Fixture.Descriptor("/publications/team/objects/policy/versions/1", policy);
        var modelDescriptor = Fixture.Descriptor("/publications/team/objects/model/versions/1", model);
        var composition = PublicationComposition.Encode(
            [new(Access, first.ManifestDescriptor), new(Access, second.ManifestDescriptor)], policyDescriptor, modelDescriptor);
        var fixture = Fixture.Create(additionalOptionalExtension: PublicationComposition.ExtensionUri,
            extensionJson: Encoding.UTF8.GetString(composition));
        fixture.Objects.Add(policyDescriptor.Reference.Version, policy);
        fixture.Objects.Add(modelDescriptor.Reference.Version, model);
        var binding = fixture.Binding();
        var denied = denyModel ? modelDescriptor.Reference.Version : second.ManifestDescriptor.Reference.Version;
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            canReadVersion: pin => pin.Version != denied);
        var opened = await client.OpenChannelAsync(Access, ChannelResource);

        var failure = await Assert.That(async () => await opened.OpenCompositionInputsAsync())
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        string[] expected =
        [
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
            fixture.ExtensionDescriptor.Reference.Version
        ];
        await Assert.That(binding.OpenedVersions.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    [Arguments(1, "object_limit", "/sources")]
    [Arguments(2, "missing_property", "/sources/0/registry")]
    public async Task CompositionRejectsExcessSourceCountBeforeDecodingSourceDescriptors(int maximum, string code, string path)
    {
        const string composition = """{"format":"xregistry-publication-composition/1","sources":[{},{}]}""";
        var fixture = Fixture.Create(additionalOptionalExtension: PublicationComposition.ExtensionUri, extensionJson: composition);
        var binding = fixture.Binding();
        var opened = await fixture.Client(binding).OpenChannelAsync(Access, ChannelResource);

        var failure = await Assert.That(async () =>
                await opened.OpenCompositionInputsAsync(maximum, CancellationToken.None)).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo(code);
        await Assert.That(failure.Path).IsEqualTo(path);
        await Assert.That(binding.OpenedVersions.SequenceEqual([
            fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
            fixture.ExtensionDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    public async Task OpenRecordCreationVerifiesBothPinsBeforeRepeatingCompositionSources()
    {
        var first = Fixture.Create();
        var second = Fixture.Create(capture: "live-observation");
        var bytes = PublicationComposition.Encode(
            [new(Access, first.ManifestDescriptor), new(Access, second.ManifestDescriptor)],
            first.RegistryDescriptor, first.RegistryDescriptor);
        var fixture = Fixture.Create(additionalOptionalExtension: PublicationComposition.ExtensionUri,
            extensionJson: Encoding.UTF8.GetString(bytes));
        var manifest = PublicationManifest.Parse(fixture.ManifestBytes);
        var open = PublicationOpenRecord.CreateWithSources(manifest, fixture.ManifestDescriptor, bytes);
        await Assert.That(open.Sources.Select(source => source.Snapshot.Digest)
            .SequenceEqual([first.ManifestDescriptor.Digest, second.ManifestDescriptor.Digest])).IsTrue();
        var wrongManifest = await Assert.That(() => PublicationOpenRecord.CreateWithSources(
            manifest, fixture.ManifestDescriptor with { Size = 0 }, bytes)).Throws<PublicationException>();
        await Assert.That(wrongManifest!.Code).IsEqualTo("size_mismatch");
        var truncated = await Assert.That(() => PublicationOpenRecord.CreateWithSources(
            manifest, fixture.ManifestDescriptor, bytes.AsSpan(1))).Throws<PublicationException>();
        await Assert.That(truncated!.Code).IsEqualTo("size_mismatch");
        bytes[0] ^= 1;
        var corrupt = await Assert.That(() => PublicationOpenRecord.CreateWithSources(
            manifest, fixture.ManifestDescriptor, bytes)).Throws<PublicationException>();
        await Assert.That(corrupt!.Code).IsEqualTo("digest_mismatch");
    }

    [Test]
    [Arguments("matching")]
    [Arguments("size")]
    [Arguments("endpoint")]
    [Arguments("empty")]
    public async Task CompositionReadUsesCheckedSourcesAndRejectsDifferentRepeatedSources(string variation)
    {
        const string composition = """
            {
              "format":"xregistry-publication-composition/1",
              "sources":[{
                "registry":{"binding":"http","endpoint":"https://source.example.test"},
                "snapshot":{
                  "reference":{"registry":{"binding":"http","endpoint":"https://objects.example.test"},
                    "version":"/publications/team/snapshots/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/versions/manifest"},
                  "digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":12
                }
              }],
              "policy":{
                "reference":{"registry":{"binding":"http","endpoint":"https://objects.example.test"},
                  "version":"/publications/team/objects/policy/versions/1"},
                "digest":"sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","size":10
              },
              "model":{
                "reference":{"registry":{"binding":"http","endpoint":"https://objects.example.test"},
                  "version":"/publications/team/objects/model/versions/1"},
                "digest":"sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc","size":20
              }
            }
            """;
        var fixture = Fixture.Create(additionalOptionalExtension: PublicationComposition.ExtensionUri, extensionJson: composition);
        var binding = fixture.Binding();
        var source = PublicationComposition.Parse(Encoding.UTF8.GetBytes(composition)).Sources.Single();
        var repeated = variation switch
        {
            "size" => source with { Snapshot = source.Snapshot with { Size = 13 } },
            "endpoint" => source with { Registry = source.Registry with { Endpoint = "https://different.example.test" } },
            _ => source
        };
        var context = PublicationOpenRecordTests.ParseWithSource("urn:example:release", fixture.ManifestDescriptor,
            fixture.RegistryDescriptor, "offline-complete", repeated);
        if (variation == "empty")
        {
            var json = JsonNode.Parse(context.GetExactBytes())!.AsObject();
            json["sources"] = new JsonArray();
            context = PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(json.ToJsonString()));
        }
        var opened = await fixture.Client(binding).OpenRecordAsync(context);
        if (variation != "matching")
        {
            var failure = await Assert.That(async () => await opened.ReadCompositionAsync())
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("inconsistent_snapshot");
            await Assert.That(failure.Path).IsEqualTo(variation == "empty" ? "/sources" : "/sources/0");
        }
        else
        {
            var result = await opened.ReadCompositionAsync();
            await Assert.That(result.Sources.Single().Registry.Endpoint).IsEqualTo("https://source.example.test");
            await Assert.That(result.Sources.Single().Snapshot.Reference.Registry.Endpoint)
                .IsEqualTo("https://objects.example.test");
            await Assert.That(result.Policy.Reference.Version).IsEqualTo("/publications/team/objects/policy/versions/1");
            await Assert.That(result.Model.Reference.Version).IsEqualTo("/publications/team/objects/model/versions/1");
        }
        await Assert.That(binding.OpenedVersions.ToArray()).IsEquivalentTo(
            [fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
             fixture.ExtensionDescriptor.Reference.Version], StringComparer.Ordinal);
    }

    [Test]
    public async Task CompositionEncoderEnforcesTheExactByteLimitWithoutBufferingOversizedPins()
    {
        var fixture = Fixture.Create();
        PublicationSnapshotSource[] sources = [new(Access, fixture.ManifestDescriptor)];
        var expected = PublicationComposition.Encode(sources, fixture.ExtensionDescriptor, fixture.RegistryDescriptor);
        var exact = PublicationComposition.Encode(sources, fixture.ExtensionDescriptor, fixture.RegistryDescriptor,
            new RegistryJsonLimits { MaxBytes = expected.Length });
        await Assert.That(exact.AsSpan().SequenceEqual(expected)).IsTrue();
        var over = await Assert.That(() => PublicationComposition.Encode(sources, fixture.ExtensionDescriptor,
            fixture.RegistryDescriptor, new RegistryJsonLimits { MaxBytes = expected.Length - 1 })).Throws<RegistryException>();
        await Assert.That(over!.Diagnostic.Code).IsEqualTo("byte_limit");

        var endpoint = "https://example.test/" + new string('x', 1024 * 1024);
        sources[0] = new(Access with { Endpoint = endpoint }, fixture.ManifestDescriptor);
        var limits = new RegistryJsonLimits { MaxBytes = expected.Length };
        var before = GC.GetAllocatedBytesForCurrentThread();
        RegistryException? rejection = null;
        try { PublicationComposition.Encode(sources, fixture.ExtensionDescriptor, fixture.RegistryDescriptor, limits); }
        catch (RegistryException exception) { rejection = exception; }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(rejection?.Diagnostic.Code).IsEqualTo("byte_limit");
        await Assert.That(allocated).IsLessThan(endpoint.Length / 2L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompositionCannotEncodeNonDigestNamedOrConflictingSourcePins(bool conflicting)
    {
        var fixture = Fixture.Create();
        var manifest = fixture.ManifestDescriptor;
        var invalid = conflicting
            ? manifest with { Size = manifest.Size + 1 }
            : manifest with { Reference = manifest.Reference with { Version = "/publications/team/snapshots/old/versions/manifest" } };
        var error = await Assert.That(() => PublicationComposition.Encode([new(Access, manifest), new(Access, invalid)],
                fixture.ExtensionDescriptor, fixture.RegistryDescriptor))
            .Throws<PublicationException>();
        await Assert.That(error!.Code).IsEqualTo(conflicting ? "descriptor_conflict" : "snapshot_identity_mismatch");
        await Assert.That(error.Path).IsEqualTo("/sources/1/snapshot");
    }

    [Test]
    [Arguments("object")]
    [Arguments("total")]
    [Arguments("exact")]
    public async Task CompositionConstituentReservesMandatoryExtensionsBeforeOpeningItsRegistry(string bound)
    {
        const string extensionUri = "https://publisher.example.test/extensions/policy";
        var fixture = Fixture.Create(requiredExtension: true, extensionJson: """{"policy":"exact"}""" + new string(' ', 128));
        var binding = fixture.Binding();
        var validator = new ExtensionValidator(extensionUri);
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            extensionValidators: [validator]);
        var exactBytes = fixture.RegistryBytes.Length + fixture.ExtensionBytes.Length;
        var maxObjectBytes = bound == "object" ? fixture.ExtensionBytes.Length - 1 : fixture.ExtensionBytes.Length;
        var reservations = new List<(long Bytes, int Requests)>();
        var open = () => client.OpenConstituentAsync(fixture.ManifestDescriptor, null, maxObjectBytes,
            CancellationToken.None, Reserve);

        if (bound == "object")
        {
            var failure = await Assert.That(async () => await open()).Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("object_limit");
            await Assert.That(failure.Path).IsEqualTo("/requiredExtensions/0");
            await Assert.That(reservations).IsEmpty();
        }
        else if (bound == "total")
        {
            await Assert.That(async () => await open()).Throws<InvalidOperationException>();
            await Assert.That(reservations.SequenceEqual([(exactBytes, 2)])).IsTrue();
        }
        else
        {
            var result = await open();
            await Assert.That(result.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            await Assert.That(reservations.SequenceEqual([(exactBytes, 2)])).IsTrue();
        }

        var expected = bound == "exact"
            ? new[] { fixture.ManifestDescriptor.Reference.Version, fixture.RegistryDescriptor.Reference.Version,
                fixture.ExtensionDescriptor.Reference.Version }
            : [fixture.ManifestDescriptor.Reference.Version];
        await Assert.That(binding.OpenedVersions.SequenceEqual(expected)).IsTrue();
        await Assert.That(validator.Calls).IsEqualTo(bound == "exact" ? 1 : 0);

        void Reserve(long bytes, int requests)
        {
            reservations.Add((bytes, requests));
            if (bound == "total" && bytes > exactBytes - 1) { throw new InvalidOperationException("Fixture byte limit."); }
        }
    }

    [Test]
    public async Task CompositionRechecksEarlierPinsAfterCheckingTheLastConstituentManifest()
    {
        var first = Fixture.Create(documentJson: """{"payload":"first"}""");
        var second = Fixture.Create(documentJson: """{"payload":"second"}""");
        var last = Fixture.Create(documentJson: """{"payload":"last"}""");
        var policy = Fixture.Descriptor("/publications/team/objects/policy/versions/1", "{}"u8.ToArray());
        var model = Fixture.Descriptor("/publications/team/objects/model/versions/1", "{}"u8.ToArray());
        var composition = PublicationComposition.Encode(
            [new(Access, first.ManifestDescriptor), new(Access, second.ManifestDescriptor), new(Access, last.ManifestDescriptor)],
            policy, model);
        var fixture = Fixture.Create(additionalOptionalExtension: PublicationComposition.ExtensionUri,
            extensionJson: Encoding.UTF8.GetString(composition));
        fixture.Objects.Add(policy.Reference.Version, "{}"u8.ToArray());
        fixture.Objects.Add(model.Reference.Version, "{}"u8.ToArray());
        foreach (var constituent in new[] { first, second, last })
        {
            fixture.Objects.Add(constituent.ManifestDescriptor.Reference.Version, constituent.ManifestBytes);
        }
        var revoked = false;
        var binding = fixture.Binding();
        binding.OpenOverride = version =>
        {
            if (version == last.ManifestDescriptor.Reference.Version) { revoked = true; }
            return null;
        };
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            canReadVersion: pin => !revoked || pin.Version != second.ManifestDescriptor.Reference.Version);
        var snapshot = await client.OpenChannelAsync(Access, ChannelResource);
        var before = binding.OpenedVersions.Count;

        var failure = await Assert.That(async () => await snapshot.OpenCompositionInputsAsync())
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(binding.OpenedVersions.Skip(before).SequenceEqual([
            fixture.ExtensionDescriptor.Reference.Version, policy.Reference.Version, model.Reference.Version,
            first.ManifestDescriptor.Reference.Version, second.ManifestDescriptor.Reference.Version,
            last.ManifestDescriptor.Reference.Version])).IsTrue();
    }

    [Test]
    [Arguments("valid")]
    [Arguments("required-profile")]
    [Arguments("corrupt-model")]
    [Arguments("oversized-later-constituent")]
    [Arguments("denied-later-constituent")]
    [Arguments("corrupt-later-constituent")]
    public async Task CompositionInputsVerifyExactModelBeforeOpeningPinnedConstituent(string variation)
    {
        var source = Fixture.Create(capture: "live-observation");
        var policy = Encoding.UTF8.GetBytes("""{"precedence":["source"]}""");
        var model = Encoding.UTF8.GetBytes("""{"groups":{}}""");
        var policyDescriptor = Fixture.Descriptor("/publications/team/objects/policy/versions/1", policy);
        var modelDescriptor = Fixture.Descriptor("/publications/team/objects/model/versions/1", model);
        var composition = new JsonObject
        {
            ["format"] = "xregistry-publication-composition/1",
            ["sources"] = new JsonArray(new JsonObject
            {
                ["registry"] = new JsonObject { ["binding"] = "http", ["endpoint"] = "https://origin.example.test" },
                ["snapshot"] = Fixture.ToJson(source.ManifestDescriptor)
            }),
            ["policy"] = Fixture.ToJson(policyDescriptor),
            ["model"] = Fixture.ToJson(modelDescriptor)
        };
        const int maxBytes = 8192;
        string? deniedPin = null;
        var corruptLater = variation == "corrupt-later-constituent"
            ? Fixture.Create(documentJson: """{"payload":"another"}""") : null;
        if (variation is "oversized-later-constituent" or "denied-later-constituent")
        {
            var laterDigest = new string('b', 64);
            var later = new PublicationByteDescriptor(new(Access,
                "/publications/team/snapshots/" + laterDigest + "/versions/manifest"),
                "sha256:" + laterDigest, variation == "oversized-later-constituent" ? maxBytes + 1 : 100);
            if (variation == "denied-later-constituent") { deniedPin = later.Reference.Version; }
            composition["sources"]!.AsArray().Add((JsonNode)new JsonObject
            {
                ["registry"] = new JsonObject { ["binding"] = "http", ["endpoint"] = "https://later.example.test" },
                ["snapshot"] = Fixture.ToJson(later)
            });
        }
        if (corruptLater is not null)
        {
            composition["sources"]!.AsArray().Add((JsonNode)new JsonObject
            {
                ["registry"] = new JsonObject { ["binding"] = "http", ["endpoint"] = "https://later.example.test" },
                ["snapshot"] = Fixture.ToJson(corruptLater.ManifestDescriptor)
            });
        }
        var requiresProfile = variation == "required-profile";
        var fixture = Fixture.Create(requiredExtension: requiresProfile,
            additionalOptionalExtension: PublicationComposition.ExtensionUri, extensionJson: composition.ToJsonString());
        fixture.Objects.Add(policyDescriptor.Reference.Version, policy);
        fixture.Objects.Add(modelDescriptor.Reference.Version, variation == "corrupt-model" ? new byte[model.Length] : model);
        fixture.Objects.Add(source.ManifestDescriptor.Reference.Version, source.ManifestBytes);
        if (corruptLater is not null)
        {
            fixture.Objects.Add(corruptLater.ManifestDescriptor.Reference.Version, new byte[corruptLater.ManifestBytes.Length]);
        }
        var binding = fixture.Binding();
        var validator = new ExtensionValidator("https://publisher.example.test/extensions/policy");
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            maxDocumentBytes: maxBytes, extensionValidators: requiresProfile ? [validator] : [],
            requiredProfileExtensions: requiresProfile ? [validator.ExtensionUri] : [],
            canReadVersion: deniedPin is null ? null : reference => reference.Version != deniedPin);
        var opened = await client.OpenChannelAsync(Access, ChannelResource);
        if (corruptLater is not null)
        {
            var before = binding.OpenedVersions.Count;
            var failure = await Assert.That(async () => await opened.OpenCompositionInputsAsync())
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("digest_mismatch");
            await Assert.That(binding.OpenedVersions.Skip(before).SequenceEqual([
                fixture.ExtensionDescriptor.Reference.Version, policyDescriptor.Reference.Version,
                modelDescriptor.Reference.Version, source.ManifestDescriptor.Reference.Version,
                corruptLater.ManifestDescriptor.Reference.Version])).IsTrue();
        }
        else if (variation is "corrupt-model" or "oversized-later-constituent" or "denied-later-constituent")
        {
            var failure = await Assert.That(async () => await opened.OpenCompositionInputsAsync())
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo(variation switch
            {
                "corrupt-model" => "digest_mismatch",
                "denied-later-constituent" => "policy_denied",
                _ => "object_limit"
            });
            if (variation != "corrupt-model")
            {
                await Assert.That(binding.OpenedVersions.Contains(policyDescriptor.Reference.Version)).IsFalse();
                await Assert.That(binding.OpenedVersions.Contains(modelDescriptor.Reference.Version)).IsFalse();
            }
            await Assert.That(binding.OpenedVersions.Contains(source.ManifestDescriptor.Reference.Version)).IsFalse();
        }
        else
        {
            var checkedComposition = await opened.ReadCompositionAsync();
            var registryReads = binding.OpenedVersions.Count(version => version == source.RegistryDescriptor.Reference.Version);
            var limit = await Assert.That(async () => await opened.OpenCompositionSourcesAsync(checkedComposition,
                (int)source.RegistryDescriptor.Size - 1, CancellationToken.None)).Throws<PublicationException>();
            await Assert.That(limit!.Code).IsEqualTo("object_limit");
            await Assert.That(limit.Path).IsEqualTo("/registry");
            await Assert.That(binding.OpenedVersions.Contains(source.ManifestDescriptor.Reference.Version)).IsTrue();
            await Assert.That(binding.OpenedVersions.Count(version => version == source.RegistryDescriptor.Reference.Version))
                .IsEqualTo(registryReads);

            var inputs = await opened.OpenCompositionInputsAsync();
            await Assert.That(inputs.PolicyBytes.ToArray().SequenceEqual(policy)).IsTrue();
            await Assert.That(inputs.ModelBytes.ToArray().SequenceEqual(model)).IsTrue();
            await Assert.That(inputs.Sources.Single().Manifest.Capture).IsEqualTo("live-observation");
            await Assert.That(inputs.Sources.Single().OpenRecord.Channel is null).IsTrue();
            await Assert.That(binding.OpenedVersions.Contains(source.ManifestDescriptor.Reference.Version)).IsTrue();
            if (requiresProfile)
            {
                await Assert.That(validator.Calls).IsEqualTo(1);
                var missing = await Assert.That(async () => await client.OpenSnapshotAsync(source.ManifestDescriptor))
                    .Throws<PublicationException>();
                await Assert.That(missing!.Code).IsEqualTo("missing_profile_extension");
            }
        }
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("policy-during-model")]
    [Arguments("policy-during-model-chunk")]
    [Arguments("policy-during-source")]
    [Arguments("policy-during-first-source-chunk")]
    [Arguments("earlier-source")]
    [Arguments("original-during-policy")]
    [Arguments("original-during-first-source")]
    [Arguments("original-during-second-source")]
    public async Task CompositionInputsRejectRevocationAcrossTheWholeRead(string phase)
    {
        var first = Fixture.Create(capture: "live-observation");
        var second = Fixture.Create(documentJson: """{"payload":"another"}""");
        var policy = "{}"u8.ToArray();
        var midModel = phase == "policy-during-model-chunk";
        var midSource = phase == "policy-during-first-source-chunk";
        var model = midModel ? Encoding.UTF8.GetBytes("""{"groups":{}}""" + new string(' ', 128 * 1024)) :
            """{"groups":{}}"""u8.ToArray();
        var firstBytes = midSource
            ? [.. first.ManifestBytes, .. Encoding.UTF8.GetBytes(new string(' ', 128 * 1024))]
            : first.ManifestBytes;
        var firstVersion = "/publications/team/snapshots/" +
            Convert.ToHexString(SHA256.HashData(firstBytes)).ToLowerInvariant() + "/versions/manifest";
        var firstDescriptor = Fixture.Descriptor(firstVersion, firstBytes);
        var policyDescriptor = Fixture.Descriptor("/publications/team/objects/policy/versions/1", policy);
        var modelDescriptor = Fixture.Descriptor("/publications/team/objects/model/versions/1", model);
        var composition = PublicationComposition.Encode(
            [new(Access, firstDescriptor), new(Access, second.ManifestDescriptor)], policyDescriptor, modelDescriptor);
        var fixture = Fixture.Create(additionalOptionalExtension: PublicationComposition.ExtensionUri,
            extensionJson: Encoding.UTF8.GetString(composition));
        fixture.Objects.Add(policyDescriptor.Reference.Version, policy);
        fixture.Objects.Add(modelDescriptor.Reference.Version, model);
        fixture.Objects.Add(firstVersion, firstBytes);
        fixture.Objects.Add(second.ManifestDescriptor.Reference.Version, second.ManifestBytes);
        var binding = fixture.Binding();
        var revoked = false;
        var sourceTrigger = phase switch
        {
            "policy-during-model" or "policy-during-model-chunk" => modelDescriptor.Reference.Version,
            "original-during-policy" => policyDescriptor.Reference.Version,
            "original-during-first-source" or "policy-during-first-source-chunk" => firstVersion,
            _ => second.ManifestDescriptor.Reference.Version
        };
        var revokedVersion = phase switch
        {
            "earlier-source" => firstVersion,
            "policy-during-model" or "policy-during-model-chunk" or "policy-during-source" or
                "policy-during-first-source-chunk" => policyDescriptor.Reference.Version,
            _ => fixture.ManifestDescriptor.Reference.Version
        };
        using var chunkedStream = midModel || midSource
            ? new ObservedDocumentStream(midModel ? model : firstBytes, () => revoked = true)
            : null;
        binding.OpenOverride = version =>
        {
            if (version == sourceTrigger && chunkedStream is not null) { return chunkedStream; }
            if (version == sourceTrigger) { revoked = true; }
            return null;
        };
        var client = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding),
            canReadVersion: reference => !revoked || reference.Version != revokedVersion);
        var snapshot = await client.OpenChannelAsync(Access, ChannelResource);
        var failure = await Assert.That(async () => await snapshot.OpenCompositionInputsAsync()).Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        await Assert.That(revoked).IsTrue();
        if (chunkedStream is not null) { await Assert.That(chunkedStream.BytesDelivered).IsEqualTo(64 * 1024); }
        await Assert.That(binding.ChannelReadCount).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.Count(version => version == policyDescriptor.Reference.Version)).IsEqualTo(1);
        await Assert.That(binding.OpenedVersions.Count(version => version == modelDescriptor.Reference.Version))
            .IsEqualTo(phase == "original-during-policy" ? 0 : 1);
        await Assert.That(binding.OpenedVersions.Count(version => version == firstVersion))
            .IsEqualTo(phase is "policy-during-model" or "policy-during-model-chunk" or "original-during-policy" ? 0 : 1);
        await Assert.That(binding.OpenedVersions.Count(version => version == second.ManifestDescriptor.Reference.Version))
            .IsEqualTo(phase is "policy-during-model" or "policy-during-model-chunk" or "original-during-policy" or
                "original-during-first-source" or "policy-during-first-source-chunk" ? 0 : 1);
    }

    [Test]
    [Arguments(null, 4)]
    [Arguments("registry", 1)]
    [Arguments("document", 2)]
    [Arguments("wrong-key", 0)]
    [Arguments("unpinned-version", 0)]
    public async Task AlternateBindingMustMatchEveryExactManifestAssociation(string? mismatch, int attemptedReads)
    {
        const string alternateRegistry = "/packages/p/objects/registry/versions/v2";
        const string alternateDocument = "/packages/p/objects/document/versions/v3";
        var fixture = Fixture.Create(
            registryJson: """{"registryid":"captured"}""" + new string(' ', 150_003),
            documentJson: """{"payload":"pinned"}""" + new string(' ', 150_003));
        var access = Access with { Endpoint = "https://alternate.example.test/" };
        var original = fixture.Binding();
        var alternate = new FakeBinding(access, fixture.ChannelMetadata, new Dictionary<string, byte[]>
        {
            [alternateRegistry] = mismatch == "registry" ? Changed(fixture.RegistryBytes) : fixture.RegistryBytes,
            [alternateDocument] = mismatch == "document" ? Changed(fixture.DocumentBytes) : fixture.DocumentBytes
        }, int.MaxValue);
        var client = new PublicationReadClient((selected, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(selected.Endpoint == access.Endpoint ? alternate : original));
        var opened = await client.OpenSnapshotAsync(fixture.ManifestDescriptor);
        var document = opened.Manifest.Documents.Single();
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [mismatch == "wrong-key" ? document.ViewVersion.ToUpperInvariant() : document.ViewVersion] =
                mismatch == "unpinned-version" ? "/packages/p/objects/document" : alternateDocument
        };
        if (mismatch is null)
        {
            var mapped = await opened.OpenAlternateBindingAsync(access, alternateRegistry, mapping);
            await Assert.That(mapped.GetExactManifestBytes().AsSpan().SequenceEqual(fixture.ManifestBytes)).IsTrue();
            await Assert.That(mapped.GetExactRegistryBytes().AsSpan().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            await Assert.That(mapped.Manifest.Documents.Single().Content.Reference.Version)
                .IsEqualTo(fixture.DocumentDescriptor.Reference.Version);
            await Assert.That(mapped.OpenRecord).IsSameReferenceAs(opened.OpenRecord);
            mapping[document.ViewVersion] = alternateRegistry;
            var bytes = await mapped.ReadDocumentAsync(document.ViewVersion);
            await Assert.That(bytes.AsSpan().SequenceEqual(fixture.DocumentBytes)).IsTrue();
            alternate.OpenOverride = _ => new MemoryStream(Changed(fixture.DocumentBytes));
            var failedReplay = await Assert.That(async () => await mapped.ReadDocumentAsync(document.ViewVersion))
                .Throws<PublicationException>();
            await Assert.That(failedReplay!.Code).IsEqualTo("digest_mismatch");
            await Assert.That(alternate.OpenedVersions[2]).IsEqualTo(alternateDocument);
            await Assert.That(alternate.OpenedVersions[3]).IsEqualTo(alternateDocument);
            await Assert.That(original.OpenedVersions.Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await opened.OpenAlternateBindingAsync(access, alternateRegistry, mapping))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo(mismatch switch
            {
                "wrong-key" => "invalid_access_mapping",
                "unpinned-version" => "invalid_version_xid",
                _ => "digest_mismatch"
            });
        }
        await Assert.That(alternate.OpenedVersions.Count).IsEqualTo(attemptedReads);
        if (attemptedReads > 0) { await Assert.That(alternate.OpenedVersions[0]).IsEqualTo(alternateRegistry); }
        if (attemptedReads > 1) { await Assert.That(alternate.OpenedVersions[1]).IsEqualTo(alternateDocument); }
        await Assert.That(alternate.ChannelReadCount + original.ChannelReadCount).IsEqualTo(0);

        static byte[] Changed(byte[] original)
        {
            var changed = (byte[])original.Clone();
            changed[^2] ^= 1;
            return changed;
        }
    }

    [Test]
    [Arguments("none", 2)]
    [Arguments("alternate", 2)]
    [Arguments("alternate-before", 0)]
    [Arguments("original-before", 0)]
    [Arguments("original-during-registry", 1)]
    [Arguments("original-during-document", 2)]
    [Arguments("alternate-during-chunk", 2)]
    [Arguments("alternate-after-mapping", 2)]
    public async Task AlternateBindingDoesNotOpenIfAnAlreadyVerifiedVersionIsRevoked(string revoke, int alternateOpens)
    {
        const string alternateRegistry = "/packages/p/objects/registry/versions/v2";
        const string alternateDocument = "/packages/p/objects/document/versions/v3";
        var fixture = Fixture.Create(documentJson: "\"" + new string('x', 192 * 1024) + "\"");
        var access = Access with { Endpoint = "https://alternate.example.test/" };
        var original = fixture.Binding();
        var alternate = new FakeBinding(access, fixture.ChannelMetadata, new Dictionary<string, byte[]>
        {
            [alternateRegistry] = fixture.RegistryBytes,
            [alternateDocument] = fixture.DocumentBytes
        }, int.MaxValue);
        var revoked = false;
        using var stream = new ObservedDocumentStream(fixture.DocumentBytes, () => revoked = true);
        alternate.OpenOverride = version =>
        {
            if (version == alternateDocument && revoke == "alternate-during-chunk") { return stream; }
            if (version == alternateRegistry && revoke == "original-during-registry" ||
                version == alternateDocument && revoke is "alternate" or "original-during-document")
            {
                revoked = true;
            }
            return null;
        };
        var client = new PublicationReadClient((selected, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(selected.Endpoint == access.Endpoint ? alternate : original),
            canReadVersion: reference => revoke switch
            {
                "alternate-before" => reference.Registry.Endpoint != access.Endpoint || reference.Version != alternateDocument,
                "alternate" or "alternate-during-chunk" or "alternate-after-mapping" =>
                    !revoked || reference.Registry.Endpoint != access.Endpoint || reference.Version != alternateRegistry,
                _ => !revoked || reference.Version != fixture.ManifestDescriptor.Reference.Version
            });
        var opened = await client.OpenSnapshotAsync(fixture.ManifestDescriptor);
        var view = opened.Manifest.Documents.Single().ViewVersion;
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal) { [view] = alternateDocument };
        if (revoke == "original-before") { revoked = true; }
        if (revoke is "none" or "alternate-after-mapping")
        {
            var mapped = await opened.OpenAlternateBindingAsync(access, alternateRegistry, mapping);
            await Assert.That(mapped.OpenRecord).IsSameReferenceAs(opened.OpenRecord);
            if (revoke == "alternate-after-mapping")
            {
                revoked = true;
                var failure = await Assert.That(async () => await mapped.ReadDocumentAsync(view))
                    .Throws<PublicationException>();
                await Assert.That(failure!.Code).IsEqualTo("policy_denied");
                await Assert.That(mapped.GetExactRegistryBytes().AsSpan().SequenceEqual(fixture.RegistryBytes)).IsTrue();
            }
        }
        else
        {
            var failure = await Assert.That(async () => await opened.OpenAlternateBindingAsync(access, alternateRegistry, mapping))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("policy_denied");
        }
        await Assert.That(alternate.OpenedVersions.SequenceEqual(new[] { alternateRegistry, alternateDocument }.Take(alternateOpens)))
            .IsTrue();
        await Assert.That(original.OpenedVersions.Count).IsEqualTo(2);
        await Assert.That(alternate.ChannelReadCount + original.ChannelReadCount).IsEqualTo(0);
        if (revoke == "alternate-during-chunk") { await Assert.That(stream.BytesDelivered).IsEqualTo(64 * 1024); }
    }

    [Test]
    public async Task IndependentlyPinnedRegistryMustFitJsonBudgetBeforeOpeningTheAlternateBinding()
    {
        var fixture = Fixture.Create();
        var limit = new RegistryJsonLimits().MaxBytes;
        var access = Access with { Endpoint = "https://alternate.example.test/" };
        var alternate = fixture.RegistryDescriptor with
        {
            Reference = new(access, "/packages/p/objects/registry/versions/v2"),
            Size = limit + 1
        };
        var alternateOpens = 0;
        var client = new PublicationReadClient((selected, _) =>
        {
            if (selected.Endpoint == access.Endpoint) { alternateOpens++; }
            return ValueTask.FromResult<IPublicationReadBinding>(fixture.Binding());
        }, maxDocumentBytes: limit + 1);
        var opened = await client.OpenSnapshotAsync(fixture.ManifestDescriptor);
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [opened.Manifest.Documents.Single().ViewVersion] = "/packages/p/objects/document/versions/v3"
        };

        var failure = await Assert.That(async () => await opened.OpenAlternateBindingAsync(alternate, mapping))
            .Throws<PublicationException>();
        await Assert.That(failure!.Code).IsEqualTo("invalid_access_mapping");
        await Assert.That(failure.Path).IsEqualTo("/accessMapping/registry");
        await Assert.That(alternateOpens).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"model":{"n":9007199254740993.0},"path":["a","b"],"registryid":"captured"}""", null)]
    [Arguments("""{"model":{"n":9007199254740992},"path":["a","b"],"registryid":"captured"}""", "registry_mapping_mismatch")]
    [Arguments("""{"model":{"n":9007199254740993},"path":["b","a"],"registryid":"captured"}""", "registry_mapping_mismatch")]
    [Arguments("""{"model":{"n":9007199254740993},"path":["a","b"],"registryid":"captured","registryid":"captured"}""", "invalid_access_mapping")]
    public async Task AlternateRegistryJsonMustPreserveExactValuesEvenWhenIndependentlyPinned(string registry, string? error)
    {
        const string alternateRegistry = "/packages/p/objects/registry/versions/v2";
        const string alternateDocument = "/packages/p/objects/document/versions/v3";
        var fixture = Fixture.Create(registryJson: """{"registryid":"captured","path":["a","b"],"model":{"n":9007199254740993}}""");
        var access = Access with { Endpoint = "https://alternate.example.test/" };
        var bytes = Encoding.UTF8.GetBytes(registry);
        var descriptor = Fixture.Descriptor(alternateRegistry, bytes) with { Reference = new(access, alternateRegistry) };
        var alternate = new FakeBinding(access, fixture.ChannelMetadata, new Dictionary<string, byte[]>
        {
            [alternateRegistry] = bytes,
            [alternateDocument] = fixture.DocumentBytes
        }, int.MaxValue);
        var origin = fixture.Binding();
        var client = new PublicationReadClient((selected, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(selected.Endpoint == access.Endpoint ? alternate : origin));
        var opened = await client.OpenSnapshotAsync(fixture.ManifestDescriptor);
        var viewVersion = opened.Manifest.Documents.Single().ViewVersion;
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal) { [viewVersion] = alternateDocument };
        if (error is not null)
        {
            var failure = await Assert.That(async () => await opened.OpenAlternateBindingAsync(descriptor, mapping))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo(error);
            await Assert.That(alternate.OpenedVersions.Single()).IsEqualTo(alternateRegistry);
            return;
        }
        var mapped = await opened.OpenAlternateBindingAsync(descriptor, mapping);
        await Assert.That(mapped.GetExactRegistryBytes().AsSpan().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(mapped.Manifest.SnapshotId).IsEqualTo(opened.Manifest.SnapshotId);
        await Assert.That((await mapped.ReadDocumentAsync(viewVersion)).AsSpan().SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(alternate.ChannelReadCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EquivalentAlternateVersionReferencesMustAgreeOnOneBytePin(bool identical)
    {
        const string alternateVersion = "/packages/p/objects/item%3Aone/versions/v2";
        const string equivalentVersion = "/packages/p/objects/item:one/versions/v2";
        var fixture = Fixture.Create(documentJson: identical ? """{"registryid":"captured"}""" : null);
        var access = Access with { Endpoint = "https://alternate.example.test/" };
        var alternate = new FakeBinding(access, fixture.ChannelMetadata,
            new Dictionary<string, byte[]> { [alternateVersion] = fixture.RegistryBytes }, int.MaxValue);
        var origin = fixture.Binding();
        var client = new PublicationReadClient((selected, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(selected.Endpoint == access.Endpoint ? alternate : origin));
        var opened = await client.OpenSnapshotAsync(fixture.ManifestDescriptor);
        var viewVersion = opened.Manifest.Documents.Single().ViewVersion;
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal) { [viewVersion] = equivalentVersion };
        if (!identical)
        {
            var failure = await Assert.That(async () => await opened.OpenAlternateBindingAsync(access, alternateVersion, mapping))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("invalid_access_mapping");
            await Assert.That(alternate.OpenedVersions.Count).IsEqualTo(0);
            return;
        }
        var verified = await opened.OpenAlternateBindingAsync(access, alternateVersion, mapping);
        await Assert.That(alternate.OpenedVersions.Single()).IsEqualTo(alternateVersion);
        var document = await verified.ReadDocumentAsync(viewVersion);
        await Assert.That(document.AsSpan().SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(alternate.OpenedVersions.Count).IsEqualTo(2);
        await Assert.That(alternate.OpenedVersions[^1]).IsEqualTo(alternateVersion);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AlternateBindingChecksEveryObjectSizeBeforeOpeningTheBinding(bool exceedsLimit)
    {
        var fixture = Fixture.Create(documentJson: "\"" + new string('x', 4094) + "\"");
        var limit = fixture.DocumentBytes.Length - (exceedsLimit ? 1 : 0);
        var access = Access with { Endpoint = "https://alternate.example.test/" };
        var alternate = fixture.Binding(access);
        var origin = fixture.Binding();
        var alternateOpens = 0;
        var client = new PublicationReadClient((selected, _) =>
        {
            if (selected.Endpoint != access.Endpoint) { return ValueTask.FromResult<IPublicationReadBinding>(origin); }
            alternateOpens++;
            return ValueTask.FromResult<IPublicationReadBinding>(alternate);
        }, maxDocumentBytes: limit);
        var opened = await client.OpenSnapshotAsync(fixture.ManifestDescriptor);
        var document = opened.Manifest.Documents.Single();
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [document.ViewVersion] = fixture.DocumentDescriptor.Reference.Version
        };
        ValueTask<PublicationOpenedSnapshot> OpenAlternateAsync() => opened.OpenAlternateBindingAsync(access,
            fixture.RegistryDescriptor.Reference.Version, mapping);
        if (exceedsLimit)
        {
            var failure = await Assert.That(async () => await OpenAlternateAsync()).Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("object_limit");
            await Assert.That(alternateOpens).IsEqualTo(0);
            return;
        }
        var mapped = await OpenAlternateAsync();
        await Assert.That(alternateOpens).IsEqualTo(2);
        var bytes = await mapped.ReadDocumentAsync(document.ViewVersion);
        await Assert.That(bytes.AsSpan().SequenceEqual(fixture.DocumentBytes)).IsTrue();
    }

    private sealed class Fixture
    {
        private Fixture(byte[] manifestBytes, byte[] registryBytes, byte[] documentBytes, byte[] extensionBytes,
            PublicationByteDescriptor manifestDescriptor, PublicationByteDescriptor registryDescriptor,
            PublicationByteDescriptor documentDescriptor, PublicationByteDescriptor extensionDescriptor)
        {
            ManifestBytes = manifestBytes;
            RegistryBytes = registryBytes;
            DocumentBytes = documentBytes;
            ExtensionBytes = extensionBytes;
            ManifestDescriptor = manifestDescriptor;
            RegistryDescriptor = registryDescriptor;
            DocumentDescriptor = documentDescriptor;
            ExtensionDescriptor = extensionDescriptor;
            ChannelMetadata = new("urn:example:release", manifestDescriptor, new BigInteger(7));
            Objects = new(StringComparer.Ordinal)
            {
                [manifestDescriptor.Reference.Version] = manifestBytes,
                [registryDescriptor.Reference.Version] = registryBytes,
                [documentDescriptor.Reference.Version] = documentBytes,
                [extensionDescriptor.Reference.Version] = extensionBytes
            };
        }

        internal byte[] ManifestBytes { get; }
        internal byte[] RegistryBytes { get; }
        internal byte[] DocumentBytes { get; }
        internal byte[] ExtensionBytes { get; }
        internal PublicationByteDescriptor ManifestDescriptor { get; }
        internal PublicationByteDescriptor RegistryDescriptor { get; }
        internal PublicationByteDescriptor DocumentDescriptor { get; }
        internal PublicationByteDescriptor ExtensionDescriptor { get; }
        internal PublicationChannelMetadata ChannelMetadata { get; set; }
        internal Dictionary<string, byte[]> Objects { get; }

        internal static Fixture Create(bool requiredExtension = false, string? additionalRequiredExtension = null,
            string capture = "assembled", string? additionalOptionalExtension = null, string? extensionJson = null,
            bool emptyDocument = false, string? registryJson = null, string? documentJson = null)
        {
            var registry = Encoding.UTF8.GetBytes(registryJson ?? """{"registryid":"captured"}""");
            var document = emptyDocument ? [] : Encoding.UTF8.GetBytes(documentJson ?? """{"payload":"pinned"}""");
            var extension = Encoding.UTF8.GetBytes(extensionJson ?? """{"policy":"exact"}""");
            var registryDescriptor = Descriptor("/publications/team/objects/registry/versions/content", registry);
            var documentDescriptor = Descriptor("/groups/g/resources/r/versions/v1", document);
            var extensionDescriptor = Descriptor("/publications/team/extensions/policy/versions/v1", extension);
            var root = new JsonObject
            {
                ["format"] = "xregistry-publication/1",
                ["scope"] = "urn:example:release",
                ["capture"] = capture,
                ["completeness"] = "offline-complete",
                ["registry"] = ToJson(registryDescriptor),
                ["documents"] = new JsonArray(new JsonObject
                {
                    ["viewVersion"] = "/groups/g/resources/r/versions/v1",
                    ["originRegistry"] = "https://origin.example.test",
                    ["originVersion"] = "/groups/g/resources/r/versions/v1",
                    ["base"] = "https://origin.example.test",
                    ["content"] = ToJson(documentDescriptor)
                }),
                ["extensions"] = new JsonObject
                {
                    ["https://publisher.example.test/extensions/policy"] = ToJson(extensionDescriptor)
                }
            };
            if (requiredExtension)
            {
                root["requiredExtensions"] = new JsonArray(
                    JsonValue.Create("https://publisher.example.test/extensions/policy"));
                if (additionalRequiredExtension is not null)
                {
                    root["extensions"]!.AsObject()[additionalRequiredExtension] = ToJson(extensionDescriptor);
                    root["requiredExtensions"]!.AsArray().Add((JsonNode?)JsonValue.Create(additionalRequiredExtension));
                }
            }
            if (additionalOptionalExtension is not null)
            {
                root["extensions"]!.AsObject()[additionalOptionalExtension] = ToJson(extensionDescriptor);
            }
            var manifestBytes = Encoding.UTF8.GetBytes(root.ToJsonString());
            var snapshotId = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
            var manifestDescriptor = Descriptor($"/publications/team/snapshots/{snapshotId}/versions/manifest",
                manifestBytes);
            return new(manifestBytes, registry, document, extension, manifestDescriptor,
                registryDescriptor, documentDescriptor, extensionDescriptor);
        }

        internal FakeBinding Binding(PublicationRegistryAccess? access = null, int maxReadSize = int.MaxValue) =>
            new(access ?? Access, ChannelMetadata, Objects, maxReadSize);

        internal PublicationReadClient Client(FakeBinding? binding = null)
        {
            binding ??= Binding();
            return new((_, _) => ValueTask.FromResult<IPublicationReadBinding>(binding));
        }

        internal static PublicationByteDescriptor Descriptor(string version, byte[] bytes) =>
            new(new(Access, version),
                "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);

        internal static JsonObject ToJson(PublicationByteDescriptor descriptor) => new()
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

    private sealed class FakeBinding(PublicationRegistryAccess access, PublicationChannelMetadata metadata,
        IReadOnlyDictionary<string, byte[]> objects, int maxReadSize) : IPublicationReadBinding
    {
        internal int ChannelReadCount { get; private set; }
        internal int DisposeCount { get; private set; }
        internal List<string> OpenedVersions { get; } = [];
        internal Func<string, Stream?>? OpenOverride { get; set; }
        public PublicationRegistryAccess Access { get; } = access;

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ChannelReadCount++;
            if (channelResource != ChannelResource)
            {
                throw new InvalidOperationException("Unexpected channel selected by the test.");
            }
            return ValueTask.FromResult(metadata);
        }

        public ValueTask<Stream> OpenVersionDocumentAsync(string version, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OpenedVersions.Add(version);
            if (OpenOverride?.Invoke(version) is { } overridden) { return ValueTask.FromResult(overridden); }
            var document = objects[version];
            Stream stream = maxReadSize == int.MaxValue
                ? new MemoryStream(document, writable: false)
                : new ChunkedReadStream(document, maxReadSize);
            return ValueTask.FromResult(stream);
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MutatingDisposeStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        private Memory<byte> _firstReadBuffer;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read != 0 && _firstReadBuffer.IsEmpty) { _firstReadBuffer = buffer[..read]; }
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _firstReadBuffer.Span.Clear(); }
            base.Dispose(disposing);
        }
    }

    private sealed class ObservedDocumentStream(byte[] bytes, Action onRead) : MemoryStream(bytes, writable: false)
    {
        internal int BytesDelivered { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            BytesDelivered += read;
            onRead();
            return read;
        }
    }

    private sealed class RevokedDocumentStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        internal int BytesDelivered { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BytesDelivered != 0)
            {
                return ValueTask.FromException<int>(new PublicationException("policy_denied", "",
                    "Access to the pinned object was revoked during streaming."));
            }
            BytesDelivered = Read(buffer.Span[..1]);
            return ValueTask.FromResult(BytesDelivered);
        }
    }

    private sealed class MutatingBinding(FakeBinding inner, Action mutate) : IPublicationReadBinding
    {
        public PublicationRegistryAccess Access => inner.Access;

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default)
        {
            mutate();
            return inner.ReadChannelMetadataAsync(channelResource, cancellationToken);
        }

        public ValueTask<Stream> OpenVersionDocumentAsync(string version, CancellationToken cancellationToken = default) =>
            inner.OpenVersionDocumentAsync(version, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class DisposeMutatingBinding(FakeBinding inner, Action mutate) : IPublicationReadBinding
    {
        public PublicationRegistryAccess Access => inner.Access;

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default) =>
            inner.ReadChannelMetadataAsync(channelResource, cancellationToken);

        public ValueTask<Stream> OpenVersionDocumentAsync(string version, CancellationToken cancellationToken = default) =>
            inner.OpenVersionDocumentAsync(version, cancellationToken);

        public ValueTask DisposeAsync()
        {
            mutate();
            return inner.DisposeAsync();
        }
    }

    private sealed class ChunkedReadStream(byte[] document, int maxReadSize) : MemoryStream(document, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, maxReadSize)], cancellationToken);
    }

    private sealed class CancelingReadBinding(Fixture fixture, string phase, CancellationTokenSource cancellation)
        : IPublicationReadBinding
    {
        public PublicationRegistryAccess Access => PublicationReadClientTests.Access;
        internal int ChannelReadCount { get; private set; }
        internal int OpenCount { get; private set; }
        internal int DisposeCount { get; private set; }
        internal CancelingReadStream? Stream { get; private set; }

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default)
        {
            ChannelReadCount++;
            if (phase is "metadata" or "metadata-with-dispose-failure") { cancellation.Cancel(); }
            return ValueTask.FromResult(fixture.ChannelMetadata);
        }

        public ValueTask<Stream> OpenVersionDocumentAsync(string version, CancellationToken cancellationToken = default)
        {
            OpenCount++;
            if (phase == "null-stream") { return ValueTask.FromResult<Stream>(null!); }
            Stream = new CancelingReadStream(fixture.Objects[version], phase, cancellation);
            if (phase == "open") { cancellation.Cancel(); }
            return ValueTask.FromResult<Stream>(Stream);
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            if (phase == "binding-dispose") { cancellation.Cancel(); }
            if (phase is "metadata-with-dispose-failure" or "data-with-dispose-failures" or "read-with-dispose-failures"
                or "binding-dispose-failure" or "both-dispose-failures")
            {
                throw new IOException("binding disposal failed");
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CancelingReadStream(byte[] bytes, string phase, CancellationTokenSource cancellation)
        : MemoryStream(bytes, writable: false)
    {
        internal int ReadCount { get; private set; }
        internal bool Disposed { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            if (phase == "read-with-dispose-failures") { throw new IOException("document read failed"); }
            var read = Read(buffer.Span);
            if ((phase is "data" or "data-with-dispose-failures") && read > 0 ||
                phase == "eof" && read == 0 || phase == "extra" && ReadCount == 2)
            {
                cancellation.Cancel();
            }
            return ValueTask.FromResult(read);
        }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            if (phase == "stream-dispose") { cancellation.Cancel(); }
            if (phase is "data-with-dispose-failures" or "read-with-dispose-failures"
                or "stream-dispose-failure" or "both-dispose-failures")
            {
                throw new IOException("stream disposal failed");
            }
            return base.DisposeAsync();
        }
    }

    [Test]
    public async Task MaterializedReadsRetainUnavailableSourceWithoutResolvingOrOpeningIt()
    {
        var fixture = Fixture.Create();
        var sourceAccess = new PublicationRegistryAccess("vendor", "https://source.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "blue" });
        var sourceDescriptor = new PublicationByteDescriptor(new(sourceAccess,
            "/publications/source/snapshots/" + new string('b', 64) + "/versions/manifest"),
            "sha256:" + new string('b', 64), 37);
        var context = PublicationOpenRecordTests.ParseWithSource("urn:example:release", fixture.ManifestDescriptor,
            fixture.RegistryDescriptor, "offline-complete", new(sourceAccess, sourceDescriptor));
        var binding = fixture.Binding();
        var requests = new List<PublicationVersionReference>();
        var resolutions = new List<PublicationRegistryAccess>();
        var client = new PublicationReadClient((access, _) =>
        {
            resolutions.Add(access);
            if (access.Endpoint != Access.Endpoint)
            {
                throw new InvalidOperationException("Constituent source resolution is forbidden.");
            }
            return ValueTask.FromResult<IPublicationReadBinding>(new RecordingBinding(binding, requests));
        });

        await Assert.That(fixture.Objects.ContainsKey(sourceDescriptor.Reference.Version)).IsFalse();
        var opened = await client.OpenRecordAsync(context);

        await Assert.That(opened.OpenRecord.Sources.Count).IsEqualTo(1);
        var retained = opened.OpenRecord.Sources[0];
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
        await Assert.That(retained.Snapshot.Size).IsEqualTo(new BigInteger(37));
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.ManifestBytes)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.RegistryBytes)).IsTrue();
        await Assert.That(requests.SequenceEqual(new[]
        {
            fixture.ManifestDescriptor.Reference, fixture.RegistryDescriptor.Reference
        })).IsTrue();
        await Assert.That(resolutions.Count).IsEqualTo(2);
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(2);

        var document = await opened.ReadDocumentAsync(fixture.DocumentDescriptor.Reference.Version);

        await Assert.That(document.SequenceEqual(fixture.DocumentBytes)).IsTrue();
        await Assert.That(requests.SequenceEqual(new[]
        {
            fixture.ManifestDescriptor.Reference, fixture.RegistryDescriptor.Reference,
            fixture.DocumentDescriptor.Reference
        })).IsTrue();
        await Assert.That(resolutions.Count).IsEqualTo(3);
        await Assert.That(resolutions.All(access => access.Binding == "http" &&
            access.Endpoint == "https://publisher.example.test" && access.Parameters.Count == 0)).IsTrue();
        await Assert.That(binding.OpenedVersions.Count).IsEqualTo(3);
        await Assert.That(binding.ChannelReadCount).IsZero();
    }

    private sealed class RecordingBinding(FakeBinding inner,
        List<PublicationVersionReference> requests) : IPublicationReadBinding
    {
        public PublicationRegistryAccess Access => inner.Access;

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default) =>
            inner.ReadChannelMetadataAsync(channelResource, cancellationToken);

        public ValueTask<Stream> OpenVersionDocumentAsync(string version,
            CancellationToken cancellationToken = default)
        {
            requests.Add(new(Access, version));
            return inner.OpenVersionDocumentAsync(version, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
