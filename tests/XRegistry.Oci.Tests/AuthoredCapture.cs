// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Oci.Tests;

internal static class AuthoredCapture
{
    internal const string Offline = "sha256:e614a981e2c52d9e4cb40b7765ee5c59333b3efa34094911dd08ec0bf76aa118";
    internal const string Linked = "sha256:dde0a57e2af30a9cb7d068e0053b7f7ac4f713b1cc98772a5dbcc5e704a13eb4";

    // Keep the upstream corpus intact. Only the Registry config and its three ancestors
    // change when the full model is authored with the current Core navigation fields.
    internal static Dictionary<string, byte[]> LoadLayout(string source)
    {
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(source, path).Replace('\\', '/'), System.IO.File.ReadAllBytes, StringComparer.Ordinal);
        var index = JsonNode.Parse(files["index.json"])!;
        foreach (var entry in index["manifests"]!.AsArray())
        {
            var root = Read(entry!);
            var metadata = root["manifests"]![0]!;
            var manifest = Read(metadata);
            var config = manifest["config"]!;
            var record = Read(config);
            foreach (var group in record["entity"]!["model"]!["groups"]!.AsObject())
            {
                foreach (var resource in group.Value!["resources"]!.AsObject())
                {
                    var definition = resource.Value!;
                    definition["metaattributes"]!["xref"]!["type"] = "url";
                    if (!definition["hasdocument"]!.GetValue<bool>()) { continue; }
                    var attributes = definition["attributes"]!;
                    attributes[definition["singular"]!.GetValue<string>() + "url"]!["type"] = "uri";
                    attributes["documenturl"] = JsonNode.Parse("""{"name":"documenturl","readonly":true,"type":"uri"}""");
                }
            }
            Store(config, record);
            Store(metadata, manifest);
            Store(entry!, root);
        }
        files["index.json"] = Encode(index);
        return files;

        JsonNode Read(JsonNode descriptor)
        {
            var path = "blobs/sha256/" + descriptor["digest"]!.GetValue<string>()[7..];
            var node = JsonNode.Parse(files[path])!;
            files.Remove(path);
            return node;
        }

        void Store(JsonNode descriptor, JsonNode value)
        {
            var bytes = Encode(value);
            var hex = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            files.Add("blobs/sha256/" + hex, bytes);
            descriptor["size"] = bytes.LongLength;
            descriptor["digest"] = "sha256:" + hex;
        }

        static byte[] Encode(JsonNode node)
        {
            using var bytes = new MemoryStream();
            using (var writer = new Utf8JsonWriter(bytes, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                node.WriteTo(writer);
            }
            return bytes.ToArray();
        }
    }

    internal static List<RegistryJson> Groups(int count, int idLength = 5)
    {
        var source = RegistryJson.Parse("""{"groups":{"items":{"singular":"item"}}}""");
        var result = new List<RegistryJson> { Registry(source) };
        for (var i = 0; i < count; i++)
        {
            var id = "g" + i.ToString("D4", CultureInfo.InvariantCulture);
            id = id.PadRight(idLength, 'x');
            result.Add(RegistryJson.Parse(new JsonObject
            {
                ["formatversion"] = 1,
                ["kind"] = "group",
                ["entity"] = new JsonObject
                {
                    ["xid"] = "/items/" + id,
                    ["itemid"] = id,
                    ["epoch"] = 1,
                    ["createdat"] = "2026-09-01T12:00:00Z",
                    ["modifiedat"] = "2026-09-01T12:00:00Z",
                },
            }.ToJsonString()));
        }
        return result;
    }

    internal static RegistryJson Registry(RegistryJson source)
    {
        var model = RegistryModel.Compile(source);
        return RegistryJson.Parse(new JsonObject
        {
            ["formatversion"] = 1,
            ["kind"] = "registry",
            ["snapshot"] = "offline-complete",
            ["modelresolved"] = JsonNode.Parse(source.RootElement.GetRawText()),
            ["entity"] = new JsonObject
            {
                ["registryid"] = "authored",
                ["xid"] = "/",
                ["specversion"] = "1.0-rc4",
                ["epoch"] = 1,
                ["createdat"] = "2026-09-01T12:00:00Z",
                ["modifiedat"] = "2026-09-01T12:00:00Z",
                ["modelsource"] = JsonNode.Parse(source.RootElement.GetRawText()),
                ["model"] = JsonNode.Parse(model.EffectiveModel.RootElement.GetRawText()),
                ["capabilities"] = JsonNode.Parse("""
                    {"available":{"entities":{"mutable":false},"model":{"mutable":false},"modelsource":{"mutable":false},
                      "capabilities":{"mutable":false}},"flags":[],"mutable":[],"pagination":false}
                    """),
            },
        }.ToJsonString());
    }
}
