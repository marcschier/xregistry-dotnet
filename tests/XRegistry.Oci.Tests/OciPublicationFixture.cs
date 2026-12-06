// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;
using XRegistry.Publication;

namespace XRegistry.Oci.Tests;

internal enum OciPublicationFixtureSource
{
    Manifest,
    Content,
}

internal sealed record OciPublicationFixture(
    OciSnapshotPackage Channel,
    OciSnapshotPackage Manifest,
    OciSnapshotPackage Content,
    byte[] ManifestBytes,
    byte[] RegistryBytes,
    byte[] DocumentBytes)
{
    internal const string ChannelResource = "/publications/main/channels/stable";
    internal const string ViewVersion = "/sets/manual/documents/intro/versions/1";
    private const string RegistryVersion = "/publications/main/objects/capture/versions/content";
    private const string DocumentVersion = "/publications/main/objects/document/versions/content";
    private const string Time = "2026-09-04T00:00:00Z";

    internal static async Task<OciPublicationFixture> CreateAsync(
        Func<OciPublicationFixtureSource, string, PublicationRegistryAccess> access,
        string registryJson = """{"registryid":"captured"}""")
    {
        var source = RegistryJson.Parse("""
            {"groups":{"publications":{"singular":"publication","resources":{
              "channels":{"singular":"channel","hasdocument":false,"maxversions":1,
                "metaattributes":{"scope":"uri","head":{"type":"object","attributes":{
                  "reference":"any","digest":"string","size":"uinteger"}}}},
              "objects":{"singular":"object"},"snapshots":{"singular":"snapshot"}
            }}}}
            """);
        var registry = Encoding.UTF8.GetBytes(registryJson);
        var document = """{"type":"string"}"""u8.ToArray();
        var (contentRecords, contentDocuments) = Capture(source);
        AddDocument(contentRecords, contentDocuments, "objects", "object", "capture", "content", registry);
        AddDocument(contentRecords, contentDocuments, "objects", "object", "document", "content", document);
        var content = await OciSnapshotWriter.CreateAsync(new(contentRecords, contentDocuments));
        var contentAccess = access(OciPublicationFixtureSource.Content, content.RootDigest);
        var manifestBytes = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["format"] = "xregistry-publication/1",
            ["scope"] = "urn:example:scope",
            ["capture"] = "assembled",
            ["completeness"] = "linked",
            ["registry"] = Descriptor(contentAccess, RegistryVersion, registry),
            ["documents"] = new JsonArray(new JsonObject
            {
                ["viewVersion"] = ViewVersion,
                ["originRegistry"] = "urn:example:origin",
                ["originVersion"] = ViewVersion,
                ["base"] = "urn:example:document",
                ["content"] = Descriptor(contentAccess, DocumentVersion, document),
            }),
        }.ToJsonString());

        var snapshotId = Digest(manifestBytes)[7..];
        var snapshotVersion = "/publications/main/snapshots/" + snapshotId + "/versions/manifest";
        var (manifestRecords, manifestDocuments) = Capture(source);
        AddDocument(manifestRecords, manifestDocuments, "snapshots", "snapshot", snapshotId, "manifest", manifestBytes);
        var manifest = await OciSnapshotWriter.CreateAsync(new(manifestRecords, manifestDocuments));

        var (channelRecords, channelDocuments) = Capture(source);
        var meta = Ordinary(ChannelResource + "/meta");
        meta["channelid"] = "stable";
        meta["readonly"] = true;
        meta["defaultversionid"] = "v1";
        meta["defaultversionsticky"] = true;
        meta["scope"] = "urn:example:scope";
        meta["head"] = Descriptor(access(OciPublicationFixtureSource.Manifest, manifest.RootDigest),
            snapshotVersion, manifestBytes);
        channelRecords.Add(Record("resource", new JsonObject
        {
            ["xid"] = ChannelResource,
            ["channelid"] = "stable",
        }));
        channelRecords.Add(Record("meta", meta));
        var version = Ordinary(ChannelResource + "/versions/v1");
        version["channelid"] = "stable";
        version["versionid"] = "v1";
        version["ancestorid"] = "v1";
        version["isdefault"] = true;
        channelRecords.Add(Record("version", version, "metadata-only"));
        var channel = await OciSnapshotWriter.CreateAsync(new(channelRecords, channelDocuments));
        return new(channel, manifest, content, manifestBytes, registry, document);
    }

    private static (List<RegistryJson> Records, Dictionary<string, FederationDocument> Documents) Capture(
        RegistryJson source)
    {
        var group = Ordinary("/publications/main");
        group["publicationid"] = "main";
        return ([AuthoredCapture.Registry(source), Record("group", group)], new(StringComparer.Ordinal));
    }

    private static void AddDocument(List<RegistryJson> records, Dictionary<string, FederationDocument> documents,
        string plural, string singular, string id, string versionId, byte[] bytes)
    {
        var resource = "/publications/main/" + plural + "/" + id;
        var versionXid = resource + "/versions/" + versionId;
        records.Add(Record("resource", new JsonObject { ["xid"] = resource, [singular + "id"] = id }));
        var meta = Ordinary(resource + "/meta");
        meta[singular + "id"] = id;
        meta["readonly"] = true;
        meta["defaultversionid"] = versionId;
        meta["defaultversionsticky"] = true;
        records.Add(Record("meta", meta));
        var version = Ordinary(versionXid);
        version[singular + "id"] = id;
        version["versionid"] = versionId;
        version["ancestorid"] = versionId;
        version["isdefault"] = true;
        records.Add(Record("version", version, "embedded"));
        documents.Add(versionXid, new FederationDocument(bytes));
    }

    private static JsonObject Ordinary(string xid) => new()
    {
        ["xid"] = xid,
        ["epoch"] = 17,
        ["createdat"] = Time,
        ["modifiedat"] = Time,
    };

    private static RegistryJson Record(string kind, JsonObject entity, string? documentMode = null)
    {
        var record = new JsonObject { ["formatversion"] = 1, ["kind"] = kind, ["entity"] = entity };
        if (documentMode is not null) { record["document"] = new JsonObject { ["mode"] = documentMode }; }
        return RegistryJson.Parse(record.ToJsonString());
    }

    private static JsonObject Descriptor(PublicationRegistryAccess access, string version, byte[] bytes)
    {
        var parameters = new JsonObject();
        foreach (var parameter in access.Parameters) { parameters[parameter.Key] = parameter.Value; }
        return new JsonObject
        {
            ["reference"] = new JsonObject
            {
                ["registry"] = new JsonObject
                {
                    ["binding"] = access.Binding,
                    ["endpoint"] = access.Endpoint,
                    ["parameters"] = parameters,
                },
                ["version"] = version,
            },
            ["digest"] = Digest(bytes),
            ["size"] = bytes.Length,
        };
    }

    private static string Digest(byte[] bytes) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
