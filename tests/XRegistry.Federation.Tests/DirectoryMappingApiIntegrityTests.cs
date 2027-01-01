// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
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
    [Arguments(true)]
    [Arguments(false)]
    public async Task PreparedExternalVersionRetainsOnlyAvailableIntegrityEvidence(bool known)
    {
        var tree = CapturedApi(known ? "exact" : "absent");
        var prepared = await DirectoryMapping.PreparePublicationAsync(tree);
        tree.Files.Clear();
        await using var mapping = await DirectoryMapping.OpenAsync(prepared);
        var result = await mapping.ReadAsync(new(FederationOperation.Document, Version));
        var descriptor = result.ExternalDocument;
        await Assert.That(descriptor.GetProperty("uri").GetString()).IsEqualTo("api.json");
        await Assert.That(descriptor.GetProperty("base").GetString()).IsEqualTo("https://source.example/contracts/");
        await Assert.That(descriptor.TryGetProperty("size", out var size)).IsEqualTo(known);
        await Assert.That(descriptor.TryGetProperty("sha256", out var digest)).IsEqualTo(known);
        if (known)
        {
            await Assert.That(size.GetInt64()).IsEqualTo(Bytes.LongLength);
            await Assert.That(digest.GetString()).IsEqualTo(Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant());
        }
        await Assert.That(result.Document).IsNull();
    }

    [Test]
    public async Task ExternalMappingChecksDestinationBeforeSendingDocumentCredentials()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(System.Net.IPAddress.Loopback, 0));
        await using var documents = builder.Build();
        var requests = 0;
        documents.MapGet("/contracts/api.json", (HttpContext context) =>
        {
            Interlocked.Increment(ref requests);
            return context.Request.Headers.Authorization.ToString() == "Fixture document-reader"
                ? Results.Bytes(Bytes, "application/json")
                : Results.StatusCode(StatusCodes.Status403Forbidden);
        });
        await documents.StartAsync();
        var origin = documents.Urls.Single();
        var allowed = new Uri(origin + "/contracts/api.json");
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false
        }) { MaxResponseContentBufferSize = 4096, Timeout = TimeSpan.FromSeconds(10) };
        async ValueTask<FederationDocument?> Resolve(Uri uri, CancellationToken token)
        {
            if (uri.AbsoluteUri != allowed.AbsoluteUri) { throw new UnauthorizedAccessException(); }
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new("Fixture", "document-reader");
            using var response = await http.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            return new(await response.Content.ReadAsByteArrayAsync(token), "application/json", documentOrigin: uri.AbsoluteUri);
        }
        await using (var denied = await DirectoryMapping.OpenAsync(CapturedApi("exact")))
        {
            await Check.Error(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(denied, Version,
                resolveExternal: Resolve), FederationErrorCode.PolicyDenied);
        }
        await Assert.That(Volatile.Read(ref requests)).IsZero();
        var tree = CapturedApi("exact", origin + "/contracts/");
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(mapping, Version, resolveExternal: Resolve);
        await Assert.That(await DirectoryMappingTests.ReadHex(acquired.Document)).IsEqualTo(Convert.ToHexString(Bytes));
        await Assert.That(Volatile.Read(ref requests)).IsEqualTo(1);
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

    private static MemoryTreeReader CapturedApi(string change, string documentBase = "https://source.example/contracts/")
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
            ["base"] = documentBase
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
