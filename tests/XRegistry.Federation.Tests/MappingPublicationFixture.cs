// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using XRegistry.Publication;

namespace XRegistry.Federation.Tests;

internal sealed record MappingPublicationFixture(
    Dictionary<string, byte[]> Files, byte[] Manifest, byte[] Registry, byte[] Document, string SnapshotVersion)
{
    internal const string Channel = "/documents/main/channels/stable";
    internal const string DocumentVersion = "/documents/main/assets/item/versions/v1";
    internal const string RegistryVersion = "/documents/main/objects/capture/versions/content";
    internal const string ViewVersion = "/sets/manual/documents/intro/versions/1";
    private const string Time = "2026-09-04T00:00:00Z";

    internal static MappingPublicationFixture Create(
        PublicationRegistryAccess manifestAccess, PublicationRegistryAccess contentAccess)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping");
        var files = MappingUriFixture.Load(fixture);
        var document = files["documents/n1.bin"];
        var registry = """{"registryid":"captured"}"""u8.ToArray();
        var manifest = Encoding.UTF8.GetBytes(new JsonObject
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
                ["content"] = Descriptor(contentAccess, DocumentVersion, document)
            })
        }.ToJsonString());
        var snapshotId = Digest(manifest)[7..];
        var snapshotVersion = "/documents/main/snapshots/" + snapshotId + "/versions/manifest";
        var model = Read("registry.json");
        var resourceModels = model["entity"]!["modelsource"]!["groups"]!["documents"]!["resources"]!;
        resourceModels["channels"] =
            JsonNode.Parse("""
                {"singular":"channel","hasdocument":false,"maxversions":1,
                 "metaattributes":{"scope":"uri","head":{"type":"object","attributes":{
                   "reference":"any","digest":"string","size":"uinteger"}}}}
                """);
        resourceModels["objects"] = JsonNode.Parse("""{"singular":"object"}""");
        resourceModels["snapshots"] = JsonNode.Parse("""{"singular":"snapshot"}""");
        Store("registry.json", model);

        AddDocumentResource("objects", "object", "capture", "content", registry);
        AddDocumentResource("snapshots", "snapshot", snapshotId, "manifest", manifest);
        var meta = Ordinary(Channel + "/meta");
        meta["channelid"] = "stable";
        meta["epoch"] = 17;
        meta["readonly"] = true;
        meta["defaultversionid"] = "v1";
        meta["defaultversionsticky"] = false;
        meta["scope"] = "urn:example:scope";
        meta["head"] = Descriptor(manifestAccess, snapshotVersion, manifest);
        Store("records/channel-meta.json", Record("meta", meta));

        var version = Ordinary(Channel + "/versions/v1");
        version["channelid"] = "stable";
        version["versionid"] = "v1";
        version["ancestorid"] = "v1";
        version["isdefault"] = true;
        var versionRecord = Record("version", version);
        versionRecord["document"] = new JsonObject { ["kind"] = "none" };
        Store("records/channel-version.json", versionRecord);
        Store("indexes/channel-versions.json", Collection(Channel + "/versions",
            Reference("version", Channel + "/versions/v1", "records/channel-version.json")));
        var resource = Record("resource", new JsonObject { ["xid"] = Channel, ["channelid"] = "stable" });
        resource["meta"] = Reference("meta", Channel + "/meta", "records/channel-meta.json");
        resource["collections"] = new JsonArray(Reference("collection", Channel + "/versions", "indexes/channel-versions.json"));
        Store("records/channel.json", resource);
        Store("indexes/channels.json", Collection("/documents/main/channels",
            Reference("resource", Channel, "records/channel.json")));

        var group = Read("records/n4.json");
        var collections = group["collections"]!.AsArray();
        collections.Add((JsonNode)Reference("collection", "/documents/main/channels", "indexes/channels.json"));
        collections.Add((JsonNode)Reference("collection", "/documents/main/objects", "indexes/publication-objects.json"));
        collections.Add((JsonNode)Reference("collection", "/documents/main/snapshots", "indexes/publication-snapshots.json"));
        group["collections"] = new JsonArray(collections.OrderBy(
            item => item!["xid"]!.GetValue<string>(), StringComparer.Ordinal).Select(item => item!.DeepClone()).ToArray());
        Store("records/n4.json", group);
        files = MappingUriFixture.Rewrite(files, _ => { });
        return new(files, manifest, registry, document, snapshotVersion);

        JsonObject Read(string path) => JsonNode.Parse(files[path])!.AsObject();
        void Store(string path, JsonObject value) => files[path] = Encoding.UTF8.GetBytes(value.ToJsonString());
        void AddDocumentResource(string plural, string singular, string id, string versionId, byte[] bytes)
        {
            var xid = "/documents/main/" + plural + "/" + id;
            var prefix = "publication-" + plural;
            var versionXid = xid + "/versions/" + versionId;
            var metadata = Ordinary(xid + "/meta");
            metadata[singular + "id"] = id;
            metadata["readonly"] = true;
            metadata["defaultversionid"] = versionId;
            metadata["defaultversionsticky"] = true;
            Store("records/" + prefix + "-meta.json", Record("meta", metadata));
            var version = Ordinary(versionXid);
            version[singular + "id"] = id;
            version["versionid"] = versionId;
            version["ancestorid"] = versionId;
            version["isdefault"] = true;
            var documentRecord = Record("version", version);
            var documentPath = "documents/" + prefix + ".bin";
            files[documentPath] = bytes;
            documentRecord["document"] = new JsonObject
            {
                ["kind"] = "local",
                ["href"] = documentPath,
                ["size"] = bytes.Length,
                ["sha256"] = Digest(bytes)[7..]
            };
            Store("records/" + prefix + "-version.json", documentRecord);
            Store("indexes/" + prefix + "-versions.json", Collection(xid + "/versions",
                Reference("version", versionXid, "records/" + prefix + "-version.json")));
            var resource = Record("resource", new JsonObject { ["xid"] = xid, [singular + "id"] = id });
            resource["meta"] = Reference("meta", xid + "/meta", "records/" + prefix + "-meta.json");
            resource["collections"] = new JsonArray(Reference("collection", xid + "/versions",
                "indexes/" + prefix + "-versions.json"));
            Store("records/" + prefix + ".json", resource);
            Store("indexes/" + prefix + ".json", Collection("/documents/main/" + plural,
                Reference("resource", xid, "records/" + prefix + ".json")));
        }
    }

    internal void WriteTo(DirectoryInfo root)
    {
        foreach (var pair in Files)
        {
            var path = Path.Combine(root.FullName, pair.Key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllBytes(path, pair.Value);
        }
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
                    ["parameters"] = parameters
                },
                ["version"] = version
            },
            ["digest"] = Digest(bytes),
            ["size"] = bytes.Length
        };
    }

    private static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static JsonObject Ordinary(string xid) => new()
    {
        ["xid"] = xid,
        ["epoch"] = 1,
        ["createdat"] = Time,
        ["modifiedat"] = Time
    };

    private static JsonObject Record(string kind, JsonObject entity) => new()
    {
        ["format"] = "xregistry-document-tree",
        ["formatversion"] = "1",
        ["kind"] = kind,
        ["entity"] = entity
    };

    private static JsonObject Collection(string xid, JsonObject entry) => new()
    {
        ["format"] = "xregistry-document-tree",
        ["formatversion"] = "1",
        ["kind"] = "collection",
        ["xid"] = xid,
        ["count"] = 1,
        ["entries"] = new JsonArray(entry)
    };

    private static JsonObject Reference(string kind, string xid, string href) => new()
    {
        ["kind"] = kind,
        ["xid"] = xid,
        ["href"] = href,
        ["size"] = 0,
        ["sha256"] = new string('0', 64)
    };
}
