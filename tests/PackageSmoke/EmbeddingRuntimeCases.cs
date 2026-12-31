// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XRegistry;
using XRegistry.Bindings.File;
using XRegistry.Bindings.Git;
using XRegistry.Bindings.Git.Objects;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;
using XRegistry.Models;
using XRegistry.Publication;
using XRegistry.Publication.Server;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace EmbeddingConsumer;

internal static class EmbeddingRuntimeCases
{
    private const string BinaryHex = "00FF0D0A0180007B2278223A317DFE";
    private const string Offline = "sha256:e614a981e2c52d9e4cb40b7765ee5c59333b3efa34094911dd08ec0bf76aa118";
    private const string Linked = "sha256:dde0a57e2af30a9cb7d068e0053b7f7ac4f713b1cc98772a5dbcc5e704a13eb4";

    internal static async Task RunAsync(EmbeddingReport report, string fixtures, string work, RegistryModel model)
    {
        fixtures = Path.GetFullPath(fixtures);
        work = Path.GetFullPath(work);
        Program.Require(Directory.Exists(work) && !Directory.EnumerateFileSystemEntries(work).Any(), "fresh controlled runtime work directory");
        await report.CaseAsync("storage-file-initialize-commit-reopen",
            () => StorageAsync(report, Path.Combine(work, "store"))).ConfigureAwait(false);
        await report.CaseAsync("storage-file-adapter-preserves-document",
            () => StorageAdapterAsync(report, Path.Combine(work, "adapter-store"))).ConfigureAwait(false);
        var boundary = Directory.CreateDirectory(Path.Combine(work, "file-boundary")).FullName;
        var mapping = Path.Combine(boundary, "mapping");
        var oci = Path.Combine(boundary, "oci");
        CopyTree(Path.Combine(fixtures, "mapping"), mapping);
        CopyTree(Path.Combine(fixtures, "oci", "layout"), oci);
        await report.CaseAsync("file-document-tree-authorized-read",
            () => FileMappingAsync(report, mapping, boundary, work)).ConfigureAwait(false);
        await report.CaseAsync("file-oci-layout-explicit-read",
            () => FileOciAsync(report, oci, boundary)).ConfigureAwait(false);
        await report.CaseAsync("git-sha256-verified-pack-tree-blob",
            () => GitAsync(report, Path.Combine(fixtures, "git-fixtures.json"))).ConfigureAwait(false);
        using var expected = JsonDocument.Parse(System.IO.File.ReadAllBytes(Path.Combine(fixtures, "oci", "expected.json")));
        await report.CaseAsync("oci-offline-frozen-closure",
            () => OciAsync(report, oci, "offline", expected.RootElement)).ConfigureAwait(false);
        await report.CaseAsync("oci-linked-frozen-closure",
            () => OciAsync(report, oci, "linked", expected.RootElement)).ConfigureAwait(false);
        await report.CaseAsync("federation-live-http-source", () => FederationAsync(report, model)).ConfigureAwait(false);
        await report.CaseAsync("publication-manifest-integrity", () => PublicationAsync(report)).ConfigureAwait(false);
        await report.CaseAsync("federation-escaped-identities", () => EscapedFederationAsync(report, model)).ConfigureAwait(false);
        await report.CaseAsync("publication-channel-retained-replay",
            () => PublicationChannelAsync(report, Path.Combine(work, "publication-store"))).ConfigureAwait(false);
        await report.CaseAsync("wot-retained-view-cloudevent",
            () => WotEventAsync(report, Path.Combine(work, "wot-store"))).ConfigureAwait(false);
        await report.CaseAsync("rtsp-playback-control-and-interleaved-packet", () => RtspPlaybackAsync(report))
            .ConfigureAwait(false);
        await report.CaseAsync("native-dependencies-no-git-backend", () =>
        {
            using var process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
            {
                var name = module.ModuleName;
                report.NativeModules.Add(name);
                if (name.Contains("sqlite", StringComparison.OrdinalIgnoreCase))
                {
                    using var bytes = System.IO.File.OpenRead(module.FileName);
                    var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    report.SqliteModules.Add((name, hash));
                    report.RuntimeFacts["sqliteModuleSha256"] = hash;
                }
            }
            var git = report.NativeModules.Count(static name =>
                name.StartsWith("libgit2", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("git2.dll", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("git.exe", StringComparison.OrdinalIgnoreCase));
            var sqlite = report.SqliteModules.Count;
            Program.Require(git == 0 && sqlite >= 1, "real native SQLite, with no native Git backend loaded");
            report.RuntimeEvidence["gitNativeModules"] = git;
            report.RuntimeEvidence["sqliteNativeModules"] = sqlite;
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    private static Task RtspPlaybackAsync(EmbeddingReport report)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse("""
            {"usage":["consumer"],"protocol":"RTSP/2.0","protocoloptions":{
              "endpoints":[{"uri":"rtsps://media.example.test/live"}]}}
            """));
        const string sdp = "v=0\r\na=control:*\r\nm=audio 0 RTP/AVP 0\r\na=control:track%2F1\r\n";
        var wire = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"RTSP/2.0 200 OK\r\nCSeq: 1\r\nContent-Base: rtsps://media.example.test/live/\r\nContent-Type: application/sdp\r\nContent-Length: {sdp.Length}\r\n\r\n{sdp}"));
        var description = MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 1, wire);
        var controls = MediaRtspSignaling.ReadDescribeControls(endpoint, description.ContentBase, description.Sdp);
        Program.Require(controls.AggregateUri?.AbsoluteUri == "rtsps://media.example.test/live/" &&
            controls.TrackUris.Single()?.AbsoluteUri == "rtsps://media.example.test/live/track%2F1",
            "exact aggregate and track control URIs");
        var setup = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, Encoding.ASCII.GetBytes(
            "RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: peer;timeout=30\r\n" +
            "Transport: RTP/AVP/TCP;unicast;interleaved=6-7\r\nAccept-Ranges: npt, clock\r\n" +
            "Media-Properties: No-Seeking, Time-Progressing\r\n" +
            "Media-Range: npt=0-now, clock=20260101T000000Z-\r\n\r\n"));
        var play = MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, controls.AggregateUri!, 3, setup.SessionId,
            uri => uri == controls.AggregateUri);
        Program.Require(setup.SessionTimeout == TimeSpan.FromSeconds(30) && setup.RtpChannel == 6 && setup.RtcpChannel == 7 &&
            setup.MediaRange == "npt=0-now, clock=20260101T000000Z-" &&
            Encoding.ASCII.GetString(play) ==
            "PLAY rtsps://media.example.test/live/ RTSP/2.0\r\nCSeq: 3\r\nSession: peer\r\n\r\n",
            "selected RTSP session and exact PLAY request");

        const string playReply = "RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: peer\r\nRange: npt=20-\r\n";
        const string range = "npt=20-40, clock=20260101T000020Z-20260101T000040Z";
        var playback = MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, setup,
            Encoding.ASCII.GetBytes(playReply + "Media-Range: " + range + "\r\n\r\n"));
        Program.Require(playback.MediaRange == range, "retained RTSP media range for both advertised units");
        var incompleteRangeRejected = false;
        try
        {
            _ = MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, setup,
                Encoding.ASCII.GetBytes(playReply + "Media-Range: npt=20-40\r\n\r\n"));
        }
        catch (InvalidDataException)
        {
            incompleteRangeRejected = true;
        }
        Program.Require(incompleteRangeRejected, "rejected PLAY reply missing an advertised media-range unit");

        var udpSetupRequest = MediaRtspSignaling.CreatePlaybackUdpSetupRequest(endpoint, controls.TrackUris.Single()!,
            4, 3056, 3057, null, uri => uri == controls.TrackUris.Single());
        var udp = MediaRtspSignaling.ReadPlaybackUdpSetupDetails(endpoint, 4, 3056, 3057, Encoding.ASCII.GetBytes(
            "RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: udp\r\n" +
            "Transport: RTP/AVP/UDP;unicast;dest_addr=\":3056\"/\":3057\";src_addr=\"192.0.2.1:5000\"/\"192.0.2.1:5001\"\r\n" +
            "Accept-Ranges: npt\r\nMedia-Properties: Immutable\r\n\r\n"));
        var start = MediaRtspSignaling.ReadUdpPlaybackSsrcStarts(endpoint, controls.AggregateUri!, 5, udp,
            "RTSP/2.0 200 OK\r\nCSeq: 5\r\nSession: udp\r\nRange: npt=0-\r\nRTP-Info: url=\"track%2F1\" ssrc=11223344:seq=1;rtptime=8000\r\n\r\n"u8.ToArray()).Single();
        Program.Require(Encoding.ASCII.GetString(udpSetupRequest).Contains("dest_addr=\":3056\"/\":3057\"", StringComparison.Ordinal) &&
            udp.SourceRtcp == new MediaRtspUdpAddress("192.0.2.1", 5001) &&
            start.TrackUri == controls.TrackUris.Single() && start.SynchronizationSource == 0x11223344u &&
            start.SequenceNumber == 1 && start.RtpTimestamp == 8000, "UDP playback offer, selected RTCP source, and exact RTP timing");
        var senderReport = MediaRtcp.ReadSenderReport(Convert.FromHexString(
            "80C8000611223344012355667788CDEF00001F400000000500000006" +
            "81CA0003112233440103614062000000"), start.SynchronizationSource);
        Program.Require(senderReport.RtpTimestamp == start.RtpTimestamp && senderReport.LastSenderReport == 0x55667788u,
            "exact RTCP Sender Report timing for the selected RTP source");
        var reportPacket = MediaRtcp.CreateReceiverReport(0x01020304,
            new(start.SynchronizationSource, 0x7f, -2, 0x00010002, 0x10203040, senderReport.LastSenderReport, 0x99aabbcc), "a@b");
        Program.Require(Convert.ToHexString(reportPacket) ==
            "81C9000701020304112233447FFFFFFE00010002102030405566778899AABBCC81CA0003010203040103614062000000",
            "exact compound RTCP Receiver Report and CNAME bytes");

        var packet = Convert.FromHexString("8000000100000000112233448F8F8F8F");
        var frame = new byte[packet.Length + 4];
        var written = MediaRtspSignaling.WriteInterleavedPacket(setup.RtpChannel, packet, frame);
        Program.Require(frame.AsSpan(0, 4).SequenceEqual(new byte[] { 0x24, 6, 0, 16 }) &&
            !MediaRtspSignaling.TryReadInterleavedPacket(frame.AsMemory(0, written - 1), out _, out _, out _) &&
            MediaRtspSignaling.TryReadInterleavedPacket(frame, out var channel, out var payload, out var consumed) &&
            channel == setup.RtpChannel && consumed == written && payload.Span.SequenceEqual(packet),
            "exact interleaved RTP framing and truncation rejection");
        report.RuntimeEvidence["rtspInterleavedPacketBytes"] = packet.Length;
        return Task.CompletedTask;
    }

    private static FileStoreLimits StorageLimits() => new()
    {
        MaxRecords = 64, MaxMutations = 16, MaxMetadataBytesPerRecord = 64 * 1024,
        MaxMetadataBytes = 1024 * 1024, MaxDocumentBytes = 64 * 1024,
        MaxDocumentReferences = 16, MaxReferencedDocumentBytes = 1024 * 1024,
        MaxBlobFiles = 32, MaxBlobBytes = 2 * 1024 * 1024,
        MaxTemporaryFiles = 16, MaxTemporaryBytes = 1024 * 1024,
        MaxReadSnapshots = 8, MaxOpenDocumentStreams = 8, MaxDatabaseBytes = 8 * 1024 * 1024
    };

    private static Task PublicationAsync(EmbeddingReport report)
    {
        var registryBytes = "{}"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(registryBytes)).ToLowerInvariant();
        var manifestBytes = Encoding.UTF8.GetBytes($$"""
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
                "digest": "sha256:{{digest}}",
                "size": 2
              },
              "documents": []
            }
            """);
        var manifest = PublicationManifest.Parse(manifestBytes);
        PublicationIntegrity.Verify(registryBytes, manifest.Registry);
        Program.Require(manifest.Scope == "urn:example:release" && manifest.Documents.Count == 0 &&
            manifest.SnapshotId == Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant(),
            "packaged Publication parsing and exact byte integrity");
        report.RuntimeFacts["publicationSnapshotId"] = manifest.SnapshotId;
        return Task.CompletedTask;
    }

    private static async Task PublicationChannelAsync(EmbeddingReport report, string directory)
    {
        Directory.CreateDirectory(directory);
        var registryBytes = "{}"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(registryBytes)).ToLowerInvariant();
        var manifestBytes = Encoding.UTF8.GetBytes($$"""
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
                "digest": "sha256:{{digest}}",
                "size": 2
              },
              "documents": []
            }
            """);
        var manifest = PublicationManifest.Parse(manifestBytes);
        var content = new PublicationStoredObject(manifest.Registry, registryBytes);
        var registryAccess = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        using (var localStore = LocalFileStore.Initialize(directory, StorageLimits()))
        using (var persistence = new LocalRegistryPersistence(localStore))
        {
            var store = new PublicationChannelStore(persistence, registryAccess, 64 * 1024);
            var opened = await store.PublishAsync("/publications/team/channels/stable", manifestBytes,
                [content], 0).ConfigureAwait(false);
            Program.Require(opened.Channel?.Epoch == 1, "atomic publication channel epoch advances to one");
        }

        using var reopenedStore = LocalFileStore.Open(directory, StorageLimits());
        using var reopenedPersistence = new LocalRegistryPersistence(reopenedStore);
        var replay = await new PublicationChannelStore(reopenedPersistence, registryAccess, 64 * 1024)
            .ReplayOfflineBundleAsync("/publications/team/channels/stable").ConfigureAwait(false);
        Program.Require(replay.Manifest.SnapshotId == manifest.SnapshotId &&
            replay.GetExactManifestBytes().AsSpan().SequenceEqual(manifestBytes) &&
            replay.Objects.Count == 1 && replay.Objects[0].GetExactBytes().AsSpan().SequenceEqual(registryBytes),
            "durable channel reopen and byte-for-byte offline replay");
        report.RuntimeEvidence["publicationChannelEpoch"] = 1;
        report.RuntimeEvidence["publicationBundleObjects"] = replay.Objects.Count;
        report.DocumentBytesVerified += registryBytes.Length;
    }

    private static async Task WotEventAsync(EmbeddingReport report, string directory)
    {
        Directory.CreateDirectory(directory);
        const string thingId = "urn:example:pump";
        const string family = "example.pump.pressure";
        const string endpoint = "https://views.example.test";
        var view = """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:pump","version":{"instance":"1.0.0"},"title":"Pump","events":{"pressure":{"data":{"type":"number"}}}}"""u8.ToArray();
        var contract = RegistryJson.Parse("""{"envelope":"number","meaning":"pump pressure"}""");
        var closure = "sha256:" + new string('a', 64);
        var model = WotRegistryProfiles.Compile(WotVersionProfile.SemVer);
        var target = model.Groups.Values.SelectMany(group => group.Resources.Values
            .Select(resource => (Group: group, Resource: resource)))
            .Single(pair => pair.Resource.Singular == "thingdescription");
        var collection = $"/{target.Group.Plural}/devices/{target.Resource.Plural}";
        var resource = RegistryPath.Parse(collection + "/pump");
        var options = new RegistryEngineOptions { RegistryId = "views", PublicRoot = new(endpoint), Model = model };
        var authorization = new EmbeddingAuthorizationPolicy();
        var writer = new RegistryOperationContext(EmbeddingCredentials.Principal("writer"));
        var reader = new RegistryOperationContext(EmbeddingCredentials.Principal("reader"));
        RegistryPath version;
        using (var files = LocalFileStore.Initialize(directory, StorageLimits()))
        using (var persistence = new LocalRegistryPersistence(files))
        {
            var engine = new RegistryEngine(options, persistence, authorization);
            using var input = new MemoryStream(view, writable: false);
            var published = await engine.PublishResolvedWotDescriptionIfChangedAsync(resource, input, closure, writer)
                .ConfigureAwait(false);
            Program.Require(published.Published, "published new WoT view");
            version = published.Version;
            var revision = await new WotPayloadContractRevisionStore(persistence).AssignAsync(family, contract).ConfigureAwait(false);
            Program.Require(revision.IsNew && revision.Revision == 1, "committed initial WoT contract type");
        }

        using var reopenedFiles = LocalFileStore.Open(directory, StorageLimits());
        using var reopened = new LocalRegistryPersistence(reopenedFiles);
        var projection = new RegistryEngine(options, new ReadOnlyViewPersistence(reopened), authorization);
        var exported = await projection.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/export")), reader).ConfigureAwait(false);
        var stored = await projection.ExecuteAsync(new(RegistryAction.Read, version), reader).ConfigureAwait(false);
        using var inputDocument = stored.Document!.OpenRead();
        using var buffer = new MemoryStream();
        await inputDocument.CopyToAsync(buffer).ConfigureAwait(false);
        Program.Require(buffer.ToArray().AsSpan().SequenceEqual(view), "exact WoT view bytes after reopen");
        Program.Require(await projection.ReadResolvedWotDescriptionFingerprintAsync(version, reader).ConfigureAwait(false) == closure,
            "retained WoT closure fingerprint after reopen");
        var source = new CapturedRegistryReadSource(Encoding.UTF8.GetBytes(exported.Metadata!.RootElement.GetRawText()), model,
            new("core-capture", endpoint, "retained-view", isImmutable: true),
            new Dictionary<string, FederationDocument>(StringComparer.Ordinal)
            {
                [version.ToXid()] = new(buffer.ToArray(), stored.ContentType)
            });
        var assignment = await new WotPayloadContractRevisionStore(reopened).AssignAsync(family, contract).ConfigureAwait(false);
        Program.Require(!assignment.IsNew && assignment.Revision == 1, "reused retained WoT contract type");
        var query = WotCloudEventSourceQuery.ParseSource(
            WotCloudEventSourceQuery.EncodeSource("urn:example:events", thingId, version.VersionId!.Value));
        var resolved = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, collection, query).ConfigureAwait(false);
        const string describedBy = endpoint + "/descriptorgroups/devices/descriptors/pump/versions/1";
        var documentUrl = endpoint + version.ToXid();
        var descriptor = new FederationDocument(Encoding.UTF8.GetBytes($$$$"""
            {"thingdescription":{"pump":{"url":"{{{{documentUrl}}}}","affordanceselector":"/events/pressure"}}}
            """), "application/json");
        var envelope = await WotRegistryResolver.PrepareStructuredCloudEventAsync(
            resolved, "urn:example:events", "pressure", "event-1", assignment.Type, describedBy, RegistryJson.Parse("42")).ConfigureAwait(false);
        var wireEvent = RegistryJson.Parse(envelope.RootElement.GetRawText());
        var wire = wireEvent.RootElement;
        var selected = await WotRegistryResolver.AcquireStructuredCloudEventSubjectAsync(wireEvent,
            (uri, _) => ValueTask.FromResult<FederationDocument?>(uri.OriginalString == describedBy ? descriptor :
                uri.OriginalString == documentUrl ? resolved.Document : null)).ConfigureAwait(false);
        Program.Require(wire.GetProperty("type").GetString() == family + ".v1" &&
            wire.GetProperty("describedby").GetString() == describedBy && selected.DescriptorUrl.AbsoluteUri == describedBy &&
            resolved.Version.VersionId == version.VersionId.Value &&
            selected.Affordance!.Value.GetProperty("data").GetProperty("type").GetString() == "number",
            "structured event selected the retained WoT Version and affordance");
        report.RuntimeEvidence["wotRetainedContractRevision"] = assignment.Revision;
        report.RuntimeEvidence["wotRetainedViewBytes"] = buffer.Length;
        await WotThingModelCompatibilityAsync(model, writer, reader).ConfigureAwait(false);
    }

    private static async Task WotThingModelCompatibilityAsync(RegistryModel model, RegistryOperationContext writer,
        RegistryOperationContext reader)
    {
        const string endpoint = "https://models.example.test";
        var target = model.Groups.Values.SelectMany(group => group.Resources.Values
            .Select(resource => (Group: group, Resource: resource)))
            .Single(pair => pair.Resource.Singular == "thingmodel");
        var resource = $"/{target.Group.Plural}/devices/{target.Resource.Plural}/meter";
        var options = new RegistryEngineOptions { RegistryId = "models", PublicRoot = new(endpoint), Model = model };
        var persistence = new InMemoryRegistryPersistence();
        var authorization = new EmbeddingAuthorizationPolicy();
        var engine = new RegistryEngine(options, persistence, authorization);
        var documents = new Dictionary<string, FederationDocument>(StringComparer.Ordinal);
        foreach (var (version, minimum) in new[] { ("1.0.0", "10"), ("1.1.0", "0"), ("1.2.0", "5") })
        {
            var path = RegistryPath.Parse(resource + "/versions/" + version);
            var body = Encoding.UTF8.GetBytes($$$$"""
                {"@context":{"td":"https://www.w3.org/2019/wot/td#","js":"https://www.w3.org/2019/wot/json-schema#",
                "properties":{"@id":"td:hasPropertyAffordance","@container":"@index"},"minimum":"js:minimum"},
                "id":"urn:example:meter","version":{"model":"{{{{version}}}}"},
                "@type":"https://www.w3.org/2019/wot/tm#ThingModel",
                "properties":{"reading":{"@type":"js:NumberSchema","minimum":{{{{minimum}}}}}}}
                """);
            using var input = new MemoryStream(body, writable: false);
            await engine.ExecuteAsync(new(RegistryAction.Replace, path)
            {
                Document = input, ContentType = "application/tm+json", Metadata = RegistryJson.Parse("""{"wotid":"urn:example:meter"}""")
            },
                writer).ConfigureAwait(false);
            documents.Add(path.ToXid(), new(body, documentBase: endpoint + path.EscapedPath));
        }
        var projection = new RegistryEngine(options, new ReadOnlyViewPersistence(persistence), authorization);
        var exported = await projection.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/export")), reader).ConfigureAwait(false);
        var source = new CapturedRegistryReadSource(Encoding.UTF8.GetBytes(exported.Metadata!.RootElement.GetRawText()), model,
            new("core-capture", endpoint, "retained-lineage", isImmutable: true), documents);
        var identities = await WotCapturedUriIdentityIndex.CaptureRegistryAsync(source).ConfigureAwait(false);
        var contexts = new Dictionary<Uri, FederationDocument>();
        await WotRegistryResolver.ValidateCapturedThingModelVersionStructureAsync(
            source, resource + "/versions/1.1.0", contexts, identities).ConfigureAwait(false);
        try
        {
            await WotRegistryResolver.ValidateCapturedThingModelVersionStructureAsync(
                source, resource + "/versions/1.2.0", contexts, identities).ConfigureAwait(false);
        }
        catch (FederationException error) when (error.Code == FederationErrorCode.InvalidPackage &&
            error.Message.Contains("narrows the numeric range", StringComparison.Ordinal) &&
            error.Message.Contains("/versions/1.1.0", StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException("The narrowed Thing Model Version must be rejected against its retained ancestor.");
    }

    private sealed class ReadOnlyViewPersistence(IRegistryPersistence inner) : IRegistryPersistence
    {
        public bool IsReadOnly => true;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);
        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default) => throw new NotSupportedException("The view is read-only.");
    }

    private static async Task StorageAsync(EmbeddingReport report, string directory)
    {
        Directory.CreateDirectory(directory);
        var bytes = Convert.FromHexString(BinaryHex);
        string digest;
        using (var store = LocalFileStore.Initialize(directory, StorageLimits()))
        {
            Program.Require(store.ReadGeneration() == 0, "new durable store generation");
            using var input = new MemoryStream(bytes, writable: false);
            using var empty = new MemoryStream();
            using (var candidate = await store.PrepareAsync(0,
                [StorageMutation.Put("records/item", """{"revision":1}"""u8.ToArray(), input),
                 StorageMutation.Put("records/empty", "{}"u8.ToArray(), empty),
                 StorageMutation.Put("records/no-document", "{}"u8.ToArray())]).ConfigureAwait(false))
            {
                Program.Require(input.CanRead && empty.CanRead && store.ReadGeneration() == 0, "durable staging retains caller streams and has not committed");
                Program.Require(store.Commit(candidate) == 1, "durable publication");
            }
            using (var before = store.ReadSnapshot("records/item"))
            {
                digest = before.Records.Single().Document!.Sha256;
                using var content = before.OpenDocument("records/item");
                await RequireBytesAsync(content, bytes).ConfigureAwait(false);
            }
            using var preserve = await store.PrepareAsync(1,
                [StorageMutation.PutPreservingDocument("records/item", """{"revision":2}"""u8.ToArray())]).ConfigureAwait(false);
            Program.Require(store.Commit(preserve) == 2, "metadata-only durable publication preserves its Document");
        }
        using var reopened = LocalFileStore.Open(directory, StorageLimits());
        using var snapshot = reopened.ReadSnapshot();
        var item = snapshot.Records.Single(static record => record.Key == "records/item");
        Program.Require(snapshot.Generation == 2 && item.Metadata.GetProperty("revision").GetInt32() == 2 &&
            item.Document!.Sha256 == digest && item.Document.Length == bytes.Length, "reopen retains preserved metadata and exact Document identity");
        using var document = snapshot.OpenDocument("records/item");
        await RequireBytesAsync(document, bytes).ConfigureAwait(false);
        using var emptyDocument = snapshot.OpenDocument("records/empty");
        Program.Require(emptyDocument.ReadByte() == -1 &&
            snapshot.Records.Single(static record => record.Key == "records/empty").Document!.Length == 0 &&
            snapshot.Records.Single(static record => record.Key == "records/no-document").Document is null, "durable empty versus absent Documents");
        report.RuntimeEvidence["storageReopenedGeneration"] = reopened.ReadGeneration();
        report.RuntimeFacts["storageDocumentSha256"] = digest;
    }

    private static async Task StorageAdapterAsync(EmbeddingReport report, string directory)
    {
        Directory.CreateDirectory(directory);
        using var store = LocalFileStore.Initialize(directory, StorageLimits());
        using var adapter = new LocalRegistryPersistence(store, ownsStore: false, maxSnapshots: 4);
        var bytes = Convert.FromHexString(BinaryHex);
        using var input = new MemoryStream(bytes, writable: false);
        using (var candidate = await adapter.PrepareAsync(0,
            [RegistryMutation.PutDocument("application/item", RegistryJson.Parse("""{"revision":1}"""), input)]).ConfigureAwait(false))
        {
            Program.Require(await candidate.CommitAsync().ConfigureAwait(false) == 1 && input.CanRead, "actual LocalRegistryPersistence publication");
        }
        using var first = await adapter.ReadSnapshotAsync().ConfigureAwait(false);
        using var sameGeneration = await adapter.ReadSnapshotAsync().ConfigureAwait(false);
        Program.Require(first.Generation == sameGeneration.Generation &&
            first.Find("application/item")!.Metadata.RootElement.GetProperty("revision").GetInt32() == 1, "stable generation-indexed reads");
        using var oldDocument = first.OpenDocument("application/item");
        using (var candidate = await adapter.PrepareAsync(1,
            [RegistryMutation.Put("application/item", RegistryJson.Parse("""{"revision":2}"""))]).ConfigureAwait(false))
        {
            Program.Require(await candidate.CommitAsync().ConfigureAwait(false) == 2, "adapter uses Document-preserving metadata replacement");
        }
        using var updated = await adapter.ReadSnapshotAsync().ConfigureAwait(false);
        Program.Require(updated.Generation == 2 && updated.Find("application/item")!.Metadata.RootElement.GetProperty("revision").GetInt32() == 2 &&
            first.Find("application/item")!.Metadata.RootElement.GetProperty("revision").GetInt32() == 1, "old and new generation images remain independent");
        using var preserved = updated.OpenDocument("application/item");
        await RequireBytesAsync(preserved, bytes).ConfigureAwait(false);
        first.Dispose();
        sameGeneration.Dispose();
        updated.Dispose();
        adapter.Dispose();
        Program.Require(store.ReadGeneration() == 2, "the caller still owns the underlying file store");
        store.Dispose();
        await RequireBytesAsync(oldDocument, bytes).ConfigureAwait(false);
        report.RuntimeEvidence["storageAdapterGeneration"] = 2;
    }

    private static FederationReadBudget ReadBudget() => new(new FederationReadLimits(
        maxObjectBytes: 1024 * 1024, maxTotalBytes: 8 * 1024 * 1024, maxRequests: 512,
        maxObjects: 256, maxWork: 2_000_000, maxSources: 4, maxHops: 8,
        maxDepth: 64, maxJsonDepth: 64, maxResultBytes: 2 * 1024 * 1024));

    private static async Task FileMappingAsync(EmbeddingReport report, string directory, string boundary, string work)
    {
        var other = Directory.CreateDirectory(Path.Combine(work, "different-boundary")).FullName;
        await ExpectFederationAsync(() => FileRegistrySource.OpenAsync(FileUri(directory),
            FileRegistryLayout.DocumentTree, authorizedRoot: FileUri(other), budget: ReadBudget()).AsTask(),
            FederationErrorCode.PolicyDenied).ConfigureAwait(false);
        await ExpectFederationAsync(() => FileRegistrySource.OpenAsync(FileUri(directory), "automatic",
            authorizedRoot: FileUri(boundary), budget: ReadBudget()).AsTask(), FederationErrorCode.UnsupportedOperation).ConfigureAwait(false);
        var source = await FileRegistrySource.OpenAsync(FileUri(directory), FileRegistryLayout.DocumentTree,
            authorizedRoot: FileUri(boundary), budget: ReadBudget()).ConfigureAwait(false);
        FederationReadResult result;
        try
        {
            result = await ((IFederationReadSource)source).ReadAsync(new(FederationOperation.Document,
                "/documents/main/assets/item")).ConfigureAwait(false);
            Program.Require(!source.Context.IsImmutable &&
                source.Context.RootSha256 == "7e4c37ca61b2b875ee055a8fc67e5c90c48b344689823a12dc1fb0a6e33232bf" &&
                result.Context.Source == FileUri(directory).AbsoluteUri, "explicit authorized File mapping context");
        }
        finally { await source.DisposeAsync().ConfigureAwait(false); }
        using var bytes = result.Document!.OpenRead();
        await RequireBytesAsync(bytes, """{"hello":"world"}"""u8.ToArray().Concat(new byte[] { 10 }).ToArray()).ConfigureAwait(false);
        report.RuntimeEvidence["fileMappingDocumentBytes"] = result.Document.Length;
        report.RuntimeFacts["fileMappingRootSha256"] = result.Context.RootSha256!;
    }

    private static async Task FileOciAsync(EmbeddingReport report, string directory, string boundary)
    {
        await ExpectFederationAsync(() => FileRegistrySource.OpenAsync(FileUri(directory), FileRegistryLayout.OciLayout,
            authorizedRoot: FileUri(boundary), budget: ReadBudget()).AsTask(), FederationErrorCode.InvalidPackage).ConfigureAwait(false);
        var source = await FileRegistrySource.OpenAsync(FileUri(directory), FileRegistryLayout.OciLayout, "offline",
            FileUri(boundary), ReadBudget()).ConfigureAwait(false);
        FederationReadResult result;
        try
        {
            result = await ((IFederationReadSource)source).ReadAsync(new(FederationOperation.Document, "/dirs/main/files/sample")).ConfigureAwait(false);
            Program.Require(source.Layout == FileRegistryLayout.OciLayout && result.Context.IsImmutable &&
                result.Context.Revision == Offline && result.Context.RequestedRevision == "offline" &&
                result.SelectedXid == "/dirs/main/files/sample/versions/v1", "explicit File OCI selection and default Version");
        }
        finally { await source.DisposeAsync().ConfigureAwait(false); }
        using var document = result.Document!.OpenRead();
        await RequireBytesAsync(document, "{\"type\":\"string\"}\n"u8.ToArray()).ConfigureAwait(false);
        report.RuntimeEvidence["fileOciDocumentBytes"] = result.Document.Length;
    }

    private static async Task GitAsync(EmbeddingReport report, string fixture)
    {
        using var manifest = JsonDocument.Parse(System.IO.File.ReadAllBytes(fixture));
        var sha256 = manifest.RootElement.GetProperty("formats").GetProperty("sha256");
        var pack = sha256.GetProperty("packs").GetProperty("snapshot");
        var encoded = Convert.FromHexString(pack.GetProperty("hex").GetString()!);
        var digest = Convert.ToHexString(SHA256.HashData(encoded)).ToLowerInvariant();
        Program.Require(digest == pack.GetProperty("sha256").GetString() && encoded.Length == 794,
            "reference-Git-verified independent pack bytes");
        var limits = new GitReadLimits
        {
            MaxEncodedBytes = encoded.Length, MaxCompressedObjectBytes = 64 * 1024,
            MaxObjects = 32, MaxObjectBytes = 64 * 1024, MaxTotalDecompressedBytes = 256 * 1024,
            MaxInflateSymbols = 256 * 1024, MaxDeflateBlocks = 128, MaxDeltaObjects = 32,
            MaxDeltaDepth = 8, MaxDeltaWorkBytes = 256 * 1024, MaxDeltaInstructions = 4096,
            MaxRecordHeaderBytes = 4096, MaxRecordHeaders = 64, MaxTreeEntries = 32,
            MaxTreeNameBytes = 128, MaxTreeDepth = 8, MaxTagDepth = 4,
            MaxTraversalObjects = 64, MaxTraversalEntries = 128
        };
        using var stream = new MemoryStream(encoded, writable: false);
        var objects = GitObjectReader.ReadPack(stream, GitHashAlgorithm.Sha256, limits);
        var expectedObjects = sha256.GetProperty("objects");
        var snapshot = GitSnapshot.Open(objects,
            GitObjectId.Parse(GitHashAlgorithm.Sha256, expectedObjects.GetProperty("nestedTag").GetProperty("oid").GetString()!), limits);
        Program.Require(objects.Objects.Count == 11 &&
            snapshot.CommitId.ToString() == expectedObjects.GetProperty("commit").GetProperty("oid").GetString() &&
            snapshot.RootTreeId.ToString() == expectedObjects.GetProperty("root").GetProperty("oid").GetString(),
            "verified Git objects, peeled commit and root tree");
        var bytes = Convert.FromHexString("00FF0D0A62696E6172790A");
        Program.Require(snapshot.ReadBlob("nested/raw.bin").Content.SequenceEqual(bytes) &&
            snapshot.ReadBlob("empty").Length == 0, "exact independent Git tree/blob content");
        var tree = new GitDocumentTreeReader(snapshot, new Uri("https://git-fixture.invalid/repository"), "");
        using var document = await tree.OpenReadAsync("nested/raw.bin").ConfigureAwait(false);
        await RequireBytesAsync(document!, bytes).ConfigureAwait(false);
        Program.Require(tree.Context.IsImmutable && tree.Context.Revision == snapshot.CommitId.ToString(),
            "Git document-tree adapter retains the verified pin without acquiring a network source");
        report.RuntimeEvidence["gitVerifiedObjects"] = objects.Objects.Count;
        report.RuntimeEvidence["gitDocumentBytes"] = bytes.Length;
        report.RuntimeFacts["gitPackSha256"] = digest;
        report.RuntimeFacts["gitCommitSha256"] = snapshot.CommitId.ToString();
    }

    private static async Task OciAsync(EmbeddingReport report, string directory, string reference, JsonElement expected)
    {
        using var fileTree = FileDocumentTreeReader.Open(FileUri(directory), maxFileBytes: 1024 * 1024);
        var tree = new CountingTree(fileTree);
        var snapshot = await OciSnapshot.OpenLayoutAsync(tree, reference, ReadBudget()).ConfigureAwait(false);
        try
        {
            var closure = await snapshot.ValidateAsync().ConfigureAwait(false);
            var inventory = expected.GetProperty("roots").GetProperty(reference);
            Program.Require(closure.RootDigest == inventory.GetProperty("digest").GetString() &&
                closure.Objects == inventory.GetProperty("objects").GetInt32() &&
                closure.Indexes == inventory.GetProperty("indexes").GetInt32() &&
                closure.Manifests == inventory.GetProperty("manifests").GetInt32() &&
                closure.Configs == inventory.GetProperty("records").GetInt32() &&
                closure.Documents == inventory.GetProperty("documents").GetInt32() &&
                tree.Reads == closure.Objects + 2, "entire independent frozen OCI closure, not a selective read");
            var prefix = reference == "offline" ? "ociOffline" : "ociLinked";
            report.RuntimeEvidence[prefix + "Objects"] = closure.Objects;
            report.RuntimeEvidence[prefix + "Indexes"] = closure.Indexes;
            report.RuntimeEvidence[prefix + "Manifests"] = closure.Manifests;
            report.RuntimeEvidence[prefix + "Configs"] = closure.Configs;
            report.RuntimeEvidence[prefix + "Documents"] = closure.Documents;
            report.RuntimeFacts[prefix + "Root"] = closure.RootDigest;
            if (reference == "offline")
            {
                foreach (var item in expected.GetProperty("documents").EnumerateArray())
                {
                    var result = await snapshot.ReadAsync(new(FederationOperation.Document, item.GetProperty("xid").GetString()!)).ConfigureAwait(false);
                    using var content = result.Document!.OpenRead();
                    await RequireBytesAsync(content, Convert.FromBase64String(item.GetProperty("base64").GetString()!)).ConfigureAwait(false);
                    Program.Require(result.Document.Length == item.GetProperty("size").GetInt64(), "independent OCI Document length");
                }
            }
            else
            {
                var result = await ((IFederationReadSource)snapshot).ReadAsync(
                    new(FederationOperation.Document, "/dirs/main/files/sample/versions/v2")).ConfigureAwait(false);
                Program.Require(result.Document is null &&
                    result.ExternalDocument.GetProperty("uri").GetString() == "https://documents.example.org/sample-v2.json" &&
                    snapshot.RootDigest == Linked, "linked OCI returns an unfetched external descriptor, not invented bytes");
            }
        }
        finally { await snapshot.DisposeAsync().ConfigureAwait(false); }
    }

    private static async Task FederationAsync(EmbeddingReport report, RegistryModel model)
    {
        using var store = new ApplicationRecordStore();
        using var persistence = new ApplicationRegistryPersistence(store);
        using var readOnly = new ApplicationRegistryPersistence(store, readOnly: true);
        var host = await EmbeddingHost.StartAsync(model, persistence, readOnly,
            new EmbeddingAuthorizationPolicy(), advertiseBoundRoot: true).ConfigureAwait(false);
        try
        {
            using var writer = host.Client("writer");
            using (var group = await writer.SendAsync(HttpMethod.Put, "workspaces/federated",
                """{"location":"federation-fixture"}"""u8.ToArray(), "application/json").ConfigureAwait(false))
            {
                Program.Require(group.StatusCode == HttpStatusCode.Created, "federation host seed metadata: " + group.StatusCode);
            }
            var bytes = Convert.FromHexString(BinaryHex);
            using var input = new MemoryStream(bytes, writable: false);
            using (var asset = await writer.SendDocumentAsync(HttpMethod.Put, "workspaces/federated/artifacts/item",
                input, "application/octet-stream").ConfigureAwait(false))
            {
                Program.Require(asset.StatusCode == HttpStatusCode.Created, "federation host seed Document");
            }
            var start = host.HttpRequests;
            var budget = ReadBudget();
            var endpoint = new Uri(host.Origin, "/registry/");
            var description = CatalogDescription.Parse(System.Text.Encoding.UTF8.GetBytes(RegistryJson.Create(json =>
            {
                json.WriteStartObject();
                json.WriteString("versionid", "catalog-v2");
                json.WriteStartArray("federationprofiles");
                json.WriteStartObject();
                json.WriteString("binding", "http");
                json.WriteString("endpoint", endpoint.AbsoluteUri);
                json.WriteEndObject();
                json.WriteEndArray();
                json.WriteEndObject();
            }).RootElement.GetRawText()));
            HttpFederationReadSource? openedSource = null;
            var lease = await CatalogSourceSelection.OpenAsync(description,
                new("git", "https://catalog.example/native.git", "catalog-commit", true),
                "/categories/native/registries/example/versions/catalog-v2", new(["http"]),
                async (advertisement, shared, token) =>
                {
                    var opened = await HttpFederationReadSource.OpenAsync(new Uri(advertisement.Endpoint),
                        host.TransportOptions("reader"), new HttpFederationReadOptions
                        {
                            Limits = shared.Limits, Timeout = TimeSpan.FromSeconds(30)
                        }, shared, token).ConfigureAwait(false);
                    openedSource = opened;
                    return new(opened, () => { opened.Dispose(); return ValueTask.CompletedTask; });
                }, budget).ConfigureAwait(false);
            var source = openedSource ?? throw new InvalidOperationException("Catalog acquisition did not open its selected HTTP source.");
            FederationReadResult result;
            try
            {
                var selected = lease.Source;
                var metadata = await selected.ReadAsync(new(FederationOperation.Entity, "/workspaces/federated",
                    representation: FederationRepresentation.ApiView)).ConfigureAwait(false);
                Program.Require(metadata.Metadata.GetProperty("entity").GetProperty("location").GetString() == "federation-fixture",
                    "real HTTP federation metadata envelope");
                result = await selected.ReadAsync(new(FederationOperation.Document,
                    "/workspaces/federated/artifacts/item")).ConfigureAwait(false);
                Program.Require(source.SpecVersion == "1.0-rc4" && source.HasCapabilitiesEvidence &&
                    !source.Context.IsImmutable && source.Context.Revision is null &&
                    result.SelectedXid == "/workspaces/federated/artifacts/item/versions/1" &&
                    source.Observations.Count >= 6 && budget.Requests >= 6 &&
                    result.Context.CatalogOrigin is { } catalogOrigin &&
                    catalogOrigin.DescriptionVersionXid == "/categories/native/registries/example/versions/catalog-v2" &&
                    catalogOrigin.CatalogContext.Revision == "catalog-commit" &&
                    catalogOrigin.Advertisement.Endpoint == endpoint.AbsoluteUri,
                    "real source interface, separate catalog/content Versions and honest live-read context");
            }
            finally { await lease.DisposeAsync().ConfigureAwait(false); }
            using var body = result.Document!.OpenRead();
            await RequireBytesAsync(body, bytes).ConfigureAwait(false);
            report.RuntimeEvidence["federationHttpRequests"] = host.HttpRequests - start;
            report.RuntimeEvidence["federationDocumentBytes"] = result.Document.Length;
            var beforeRejected = host.HttpRequests;
            await ExpectFederationAsync(() => HttpFederationReadSource.OpenAsync(new Uri(host.Origin, "/registry/"),
                host.TransportOptions("reader"), new HttpFederationReadOptions { RequireImmutableSnapshot = true }).AsTask(),
                FederationErrorCode.UnsupportedOperation).ConfigureAwait(false);
            Program.Require(host.HttpRequests == beforeRejected, "immutable live-HTTP requirements fail before dispatch");
        }
        finally { await host.DisposeAsync().ConfigureAwait(false); }
    }

    private static Uri FileUri(string directory) =>
        new(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);

    private static async Task EscapedFederationAsync(EmbeddingReport report, RegistryModel model)
    {
        const string groupXid = "/workspaces/group%3Aone";
        const string resourceXid = groupXid + "/artifacts/item%40stable";
        const string versionXid = resourceXid + "/versions/v%3A1";
        Program.Require(RegistryId.ParseEscaped("group%3Aone").Value == "group:one" &&
            RegistryId.ParseEscaped("%69tem%40stable").Value == "item@stable" &&
            RegistryId.ParseEscaped("v%3A1").Value == "v:1", "public Core one-pass escaped ID parsing");
        using var store = new ApplicationRecordStore();
        using var persistence = new ApplicationRegistryPersistence(store);
        using var readOnly = new ApplicationRegistryPersistence(store, readOnly: true);
        var host = await EmbeddingHost.StartAsync(model, persistence, readOnly,
            new EmbeddingAuthorizationPolicy(), advertiseBoundRoot: true).ConfigureAwait(false);
        try
        {
            using var writer = host.Client("writer");
            using (var group = await writer.SendAsync(HttpMethod.Put, groupXid[1..],
                """{"location":"reserved-id-fixture"}"""u8.ToArray(), "application/json").ConfigureAwait(false))
            {
                Program.Require(group.StatusCode == HttpStatusCode.Created, "escaped Group creation");
            }
            var expectedBytes = Convert.FromHexString(BinaryHex);
            using var input = new MemoryStream(expectedBytes, writable: false);
            using (var version = await writer.SendDocumentAsync(HttpMethod.Put, versionXid[1..], input,
                "application/octet-stream").ConfigureAwait(false))
            {
                Program.Require(version.StatusCode == HttpStatusCode.Created && input.CanRead, "escaped explicit Version creation");
            }
            var before = host.HttpRequests;
            using var source = await HttpFederationReadSource.OpenAsync(new Uri(host.Origin, "/registry/"),
                host.TransportOptions("reader"), new HttpFederationReadOptions
                {
                    Limits = ReadBudget().Limits, Timeout = TimeSpan.FromSeconds(30)
                }).ConfigureAwait(false);
            IFederationReadSource selected = source;
            string[] groups =
            [
                "/workspaces/group:one",
                groupXid,
                "/workspaces/%67roup%3Aone"
            ];
            string[] resources =
            [
                "/workspaces/group:one/artifacts/item@stable",
                resourceXid,
                "/workspaces/%67roup%3Aone/artifacts/%69tem%40stable"
            ];
            string[] versions =
            [
                "/workspaces/group:one/artifacts/item@stable/versions/v:1",
                versionXid,
                "/workspaces/%67roup%3Aone/artifacts/%69tem%40stable/versions/%76%3A1"
            ];
            var metadataForms = 0;
            foreach (var target in groups)
            {
                var result = await selected.ReadAsync(new(FederationOperation.Entity, target,
                    representation: FederationRepresentation.ApiView)).ConfigureAwait(false);
                var entity = result.Metadata.GetProperty("entity");
                Program.Require(entity.GetProperty("xid").GetString() == groupXid &&
                    entity.GetProperty("workspaceid").GetString() == "group:one" &&
                    entity.GetProperty("location").GetString() == "reserved-id-fixture",
                    "Group identity is compared decoded without rewriting its wire XID");
                metadataForms++;
            }
            foreach (var target in resources)
            {
                var result = await selected.ReadAsync(new(FederationOperation.Entity, target,
                    representation: FederationRepresentation.ApiView)).ConfigureAwait(false);
                var entity = result.Metadata.GetProperty("entity");
                Program.Require(entity.GetProperty("xid").GetString() == resourceXid &&
                    entity.GetProperty("artifactid").GetString() == "item@stable",
                    "Resource raw/reserved/unreserved URI forms retain one identity and the wire XID");
                metadataForms++;
            }
            foreach (var target in versions)
            {
                var result = await selected.ReadAsync(new(FederationOperation.Entity, target,
                    representation: FederationRepresentation.ApiView)).ConfigureAwait(false);
                var entity = result.Metadata.GetProperty("entity");
                Program.Require(entity.GetProperty("xid").GetString() == versionXid &&
                    entity.GetProperty("artifactid").GetString() == "item@stable" &&
                    entity.GetProperty("versionid").GetString() == "v:1",
                    "Version raw/reserved/unreserved URI forms preserve wire metadata");
                metadataForms++;
            }
            var documentForms = 0;
            foreach (var target in resources.Concat(versions))
            {
                var result = await selected.ReadAsync(new(FederationOperation.Document, target)).ConfigureAwait(false);
                var identity = RegistryPath.Parse(result.SelectedXid);
                Program.Require(identity.GroupId!.Value == "group:one" && identity.ResourceId!.Value == "item@stable" &&
                    identity.VersionId!.Value == "v:1", "default and explicit Document reads select the exact decoded Version identity");
                using var document = result.Document!.OpenRead();
                await RequireBytesAsync(document, expectedBytes).ConfigureAwait(false);
                documentForms++;
            }
            string[] invalidTargets =
            [
                "/workspaces/group%GGone/artifacts/item%40stable",
                "/workspaces/group%253Aone/artifacts/item%40stable",
                "/workspaces/group%3Aone/artifacts/item%2Fstable",
                "/workspaces/group%3Aone/artifacts/item%5Cstable",
                "/workspaces/group%3Aone/artifacts/%2569tem",
                "/workspaces/group%3Aone/artifacts/item%40stable/versions/v%253A1"
            ];
            var beforeInvalid = host.HttpRequests;
            foreach (var target in invalidTargets)
            {
                await ExpectFederationAsync(() => selected.ReadAsync(new(FederationOperation.Entity, target)).AsTask(),
                    FederationErrorCode.InvalidPackage).ConfigureAwait(false);
            }
            Program.Require(host.HttpRequests == beforeInvalid, "malformed, double-decoded and separator IDs fail before HTTP dispatch");
            report.RuntimeEvidence["federationEscapedMetadataForms"] = metadataForms;
            report.RuntimeEvidence["federationEscapedDocumentForms"] = documentForms;
            report.RuntimeEvidence["federationEscapedDocumentBytes"] = documentForms * expectedBytes.Length;
            report.RuntimeEvidence["federationEscapedInvalidTargets"] = invalidTargets.Length;
            report.RuntimeEvidence["federationEscapedHttpRequests"] = host.HttpRequests - before;
            report.RuntimeFacts["federationEscapedWireVersionXid"] = versionXid;
        }
        finally { await host.DisposeAsync().ConfigureAwait(false); }
    }

    private static async Task RequireBytesAsync(Stream source, byte[] expected)
    {
        using var destination = new MemoryStream();
        await source.CopyToAsync(destination).ConfigureAwait(false);
        Program.Require(destination.ToArray().AsSpan().SequenceEqual(expected), "exact independent Document bytes");
    }

    private static async Task ExpectFederationAsync(Func<Task> action, FederationErrorCode expected)
    {
        try { await action().ConfigureAwait(false); }
        catch (FederationException exception)
        {
            Program.Require(exception.Code == expected, "explicit federation policy/selection failure");
            return;
        }
        throw new InvalidOperationException("Expected federation rejection: " + expected);
    }

    private static void CopyTree(string source, string destination)
    {
        Program.Require(!Directory.Exists(destination), "new controlled fixture destination");
        Directory.CreateDirectory(destination);
        Copy(source, destination, 0);
        static void Copy(string from, string to, int depth)
        {
            Program.Require(depth <= 16, "fixture copy depth");
            foreach (var entry in Directory.EnumerateFileSystemEntries(from))
            {
                var attributes = System.IO.File.GetAttributes(entry);
                Program.Require((attributes & FileAttributes.ReparsePoint) == 0, "fixture copy never follows links");
                var target = Path.Combine(to, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.CreateDirectory(target);
                    Copy(entry, target, depth + 1);
                }
                else
                {
                    Program.Require(new FileInfo(entry).Length <= 1024 * 1024, "fixture file byte limit");
                    System.IO.File.Copy(entry, target, overwrite: false);
                }
            }
        }
    }

    private sealed class CountingTree(IDocumentTreeReader reader) : IDocumentTreeReader
    {
        internal int Reads { get; private set; }
        public NativeRegistryContext Context => reader.Context;
        public ValueTask<Stream?> OpenReadAsync(string rootRelativePath, CancellationToken cancellationToken = default)
        {
            Reads++;
            return reader.OpenReadAsync(rootRelativePath, cancellationToken);
        }
    }
}
