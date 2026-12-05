// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingApiIntegrityTests
{
    private const string Resource = "/apigroups/g/apis/a";
    private const string Version = Resource + "/versions/1";
    private static byte[] Bytes => """{"openapi":"3.1.1","paths":{}}"""u8.ToArray();

    [Test]
    [Arguments(false, "exact")]
    [Arguments(false, "absent")]
    [Arguments(false, "wrong-size")]
    [Arguments(false, "wrong-hash")]
    [Arguments(true, "exact")]
    [Arguments(true, "absent")]
    [Arguments(true, "wrong-size")]
    [Arguments(true, "wrong-hash")]
    public async Task AcquirerChecksIntegrityFromAnActualMappingDescriptor(bool useDefault, string change)
    {
        var tree = CapturedApi(change);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var calls = 0;
        ValueTask<FederationDocument?> Resolve(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls++;
            if (uri.AbsoluteUri != "https://source.example/contracts/api.json")
            {
                throw new InvalidOperationException("The selected external API locator changed.");
            }
            return ValueTask.FromResult<FederationDocument?>(new(Bytes, "application/json",
                documentOrigin: "https://effective.example/api.json"));
        }
        ValueTask<ApiAcquiredDocument> Acquire() => useDefault
            ? ApiRegistryDocumentAcquirer.AcquireDefaultAsync(mapping, Resource, resolveExternal: Resolve)
            : ApiRegistryDocumentAcquirer.AcquireAsync(mapping, Version, resolveExternal: Resolve);

        if (change is "exact" or "absent")
        {
            var result = await Acquire();
            await Assert.That(result.VersionXid).IsEqualTo(Version);
            await Assert.That(result.Document.Origin).IsEqualTo("https://effective.example/api.json");
            await Assert.That(result.ContentDigest).IsEqualTo(
                "sha256:" + Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant());
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document)).IsEqualTo(Convert.ToHexString(Bytes));
        }
        else
        {
            await Check.Error(async () => await Acquire(), FederationErrorCode.IntegrityError);
        }
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    public async Task AnExternalMappingDescriptorDoesNotAuthorizeItsOwnRetrieval()
    {
        var tree = CapturedApi("exact");
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(mapping, Version),
            FederationErrorCode.Unavailable);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    private static MemoryTreeReader CapturedApi(string change)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!.AsObject();
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Api);
        root["entity"]!.AsObject().Remove("fixture");
        root["entity"]!["modelsource"] = JsonNode.Parse(model.Source.RootElement.GetRawText());
        root["snapshot"]!["completeness"] = "linked";

        var version = Record("version", Entity(Version, "apiid", "a"));
        version["entity"]!["versionid"] = "1";
        version["entity"]!["isdefault"] = true;
        version["entity"]!["ancestorid"] = "1";
        version["entity"]!["format"] = "openapi/3.1";
        version["entity"]!["contenttype"] = "application/json";
        version["entity"]!["apiurl"] = "api.json";
        var document = new JsonObject
        {
            ["kind"] = "external",
            ["uri"] = "api.json",
            ["base"] = "https://source.example/contracts/"
        };
        if (change != "absent")
        {
            document["size"] = Bytes.Length + (change == "wrong-size" ? 1 : 0);
            document["sha256"] = change == "wrong-hash"
                ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant();
        }
        version["document"] = document;
        var versions = Collection(Resource + "/versions", Reference("version", Version, version));
        var meta = Record("meta", Entity(Resource + "/meta", "apiid", "a"));
        meta["entity"]!["readonly"] = true;
        meta["entity"]!["defaultversionid"] = "1";
        meta["entity"]!["defaultversionsticky"] = false;
        var resource = Record("resource", new JsonObject { ["xid"] = Resource, ["apiid"] = "a" });
        resource["meta"] = Reference("meta", Resource + "/meta", meta);
        resource["collections"] = new JsonArray(Reference("collection", Resource + "/versions", versions));
        var resources = Collection("/apigroups/g/apis", Reference("resource", Resource, resource));
        var group = Record("group", Entity("/apigroups/g", "apigroupid", "g"));
        group["entity"]!["format"] = "openapi/3.1";
        group["collections"] = new JsonArray(Reference("collection", "/apigroups/g/apis", resources));
        var groups = Collection("/apigroups", Reference("group", "/apigroups/g", group));
        root["collections"] = new JsonArray(Reference("collection", "/apigroups", groups));
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
        return tree;
    }

    private static JsonObject Reference(string kind, string xid, JsonObject target) =>
        new() { ["kind"] = kind, ["xid"] = xid, ["inline"] = target };

    private static JsonObject Record(string kind, JsonObject entity) =>
        new() { ["format"] = "xregistry-document-tree", ["formatversion"] = "1", ["kind"] = kind, ["entity"] = entity };

    private static JsonObject Collection(string xid, JsonObject entry) =>
        new()
        {
            ["format"] = "xregistry-document-tree",
            ["formatversion"] = "1",
            ["kind"] = "collection",
            ["xid"] = xid,
            ["count"] = 1,
            ["entries"] = new JsonArray(entry)
        };

    private static JsonObject Entity(string xid, string idName, string id) =>
        new()
        {
            ["epoch"] = 1,
            ["createdat"] = "2026-09-04T00:00:00Z",
            ["modifiedat"] = "2026-09-04T00:00:00Z",
            ["xid"] = xid,
            [idName] = id
        };
}
