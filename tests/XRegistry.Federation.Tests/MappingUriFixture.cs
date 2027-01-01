// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace XRegistry.Federation.Tests;

internal static class MappingUriFixture
{
    private static readonly string[] VersionFields = ["versionid", "ancestorid", "defaultversionid"];
    private static readonly string[] ReferenceFields = ["collections", "entries"];

    internal static Dictionary<string, byte[]> Load(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(root, path).Replace('\\', '/'), System.IO.File.ReadAllBytes, StringComparer.Ordinal);

    internal static Dictionary<string, byte[]> ReadFailure(string scenario)
    {
        var files = Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
        switch (scenario)
        {
            case "absent":
            case "unknown-type":
                break;
            case "missing":
                files.Remove("records/na.json");
                break;
            case "digest":
                files["documents/n1.bin"][0] ^= 1;
                break;
            case "length":
                files["documents/n1.bin"] = [];
                break;
            case "kind":
            case "default":
                return Rewrite(files, record =>
                {
                    if (record["entity"]?["xid"]?.GetValue<string>() != "/documents/main/assets/item/versions/v1") { return; }
                    if (scenario == "kind") { record["kind"] = "meta"; }
                    else { record["entity"]!["isdefault"] = false; }
                });
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        return files;
    }

    internal static FederationReadRequest FailureRequest(string scenario) => new(FederationOperation.Document, scenario switch
    {
        "absent" => "/documents/main/assets/ITEM/versions/v1",
        "unknown-type" => "/documents/main/unknown/item/versions/v1",
        _ => "/documents/main/assets/item/versions/v1"
    });

    internal static Dictionary<string, byte[]> Renamed(string root, bool escaped) =>
        Rewrite(Load(root), node =>
        {
            if (node["entity"] is JsonObject entity)
            {
                var original = entity["xid"]!.GetValue<string>();
                entity["xid"] = Map(original, escaped);
                if (entity["xref"] is JsonNode xref) { entity["xref"] = Map(xref.GetValue<string>(), escaped); }
                if (original == "/documents/main") { entity["documentid"] = "group:one"; }
                if (original.StartsWith("/documents/main/assets/item", StringComparison.Ordinal) &&
                    entity["assetid"]?.GetValue<string>() == "item")
                {
                    entity["assetid"] = "item@stable";
                }
                foreach (var name in VersionFields)
                {
                    if (entity[name] is JsonNode value)
                    {
                        entity[name] = value.GetValue<string>().Replace("v1", "v:1", StringComparison.Ordinal)
                            .Replace("v2", "v:2", StringComparison.Ordinal);
                    }
                }
            }
            else { node["xid"] = Map(node["xid"]!.GetValue<string>(), escaped); }
            foreach (var name in ReferenceFields)
            {
                if (node[name] is not JsonArray values) { continue; }
                foreach (var reference in values)
                {
                    reference!["xid"] = Map(reference["xid"]!.GetValue<string>(), false);
                }
                node[name] = new JsonArray(values.OrderBy(value => value!["xid"]!.GetValue<string>(), StringComparer.Ordinal)
                    .Select(value => value!.DeepClone()).ToArray());
            }
            if (node["meta"] is JsonNode meta) { meta["xid"] = Map(meta["xid"]!.GetValue<string>(), false); }
        });

    internal static Dictionary<string, byte[]> Rewrite(IReadOnlyDictionary<string, byte[]> original, Action<JsonObject> transform)
    {
        var result = original.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        Visit("registry.json");
        return result;

        void Visit(string path)
        {
            if (!visited.Add(path)) { return; }
            var node = JsonNode.Parse(original[path])!.AsObject();
            foreach (var name in ReferenceFields)
            {
                if (node[name] is JsonArray references)
                {
                    foreach (var reference in references) { Update(reference!.AsObject()); }
                }
            }
            if (node["meta"] is JsonObject meta) { Update(meta); }
            transform(node);
            result[path] = Encoding.UTF8.GetBytes(node.ToJsonString());
        }

        void Update(JsonObject reference)
        {
            var path = reference["href"]!.GetValue<string>();
            Visit(path);
            reference["size"] = result[path].LongLength;
            reference["sha256"] = Convert.ToHexString(SHA256.HashData(result[path])).ToLowerInvariant();
        }
    }

    internal static Dictionary<string, byte[]> Inline(IReadOnlyDictionary<string, byte[]> original,
        Func<string, bool> inline, Action<JsonObject>? transform = null)
    {
        var result = original.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        result["registry.json"] = Encode(Visit("registry.json"));
        return result;

        JsonObject Visit(string path)
        {
            var node = JsonNode.Parse(original[path])!.AsObject();
            foreach (var name in ReferenceFields)
            {
                if (node[name] is JsonArray values)
                {
                    foreach (var value in values) { Replace(value!.AsObject()); }
                }
            }
            if (node["meta"] is JsonObject meta) { Replace(meta); }
            transform?.Invoke(node);
            return node;
        }

        void Replace(JsonObject reference)
        {
            var path = reference["href"]!.GetValue<string>();
            var target = Visit(path);
            if (inline(path))
            {
                reference.Remove("href");
                reference.Remove("size");
                reference.Remove("sha256");
                reference["inline"] = target;
                result.Remove(path);
            }
            else
            {
                var bytes = Encode(target);
                result[path] = bytes;
                reference["size"] = bytes.Length;
                reference["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            }
        }

        static byte[] Encode(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());
    }

    private static string Map(string value, bool escaped)
    {
        value = value.Replace("/documents/main", "/documents/group:one", StringComparison.Ordinal)
            .Replace("/documents/group:one/assets/item", "/documents/group:one/assets/item@stable", StringComparison.Ordinal)
            .Replace("/versions/v1", "/versions/v:1", StringComparison.Ordinal)
            .Replace("/versions/v2", "/versions/v:2", StringComparison.Ordinal);
        if (!escaped || value == "/") { return value; }
        return "/" + string.Join('/', value[1..].Split('/').Select((part, index) =>
            index is 0 or 2 or 4 ? "%" + ((int)part[0]).ToString("x2", System.Globalization.CultureInfo.InvariantCulture) +
                Uri.EscapeDataString(part[1..]) : Uri.EscapeDataString(part)));
    }
}
