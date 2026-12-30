// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciApiFormatTests
{
    private const string Item = "/groups/main/items/sample";
    private const string Version = Item + "/versions/v1";
    private const string Target = "/targets/t/items/real";
    private const string Alias = "/refs/a/items/alias";

    [Test]
    [Arguments("group", "api", null, null, false)]
    [Arguments("group", "api", "OpenAPI/3.1", null, false)]
    [Arguments("group", "api", "OpenAPI/3.1", null, true)]
    [Arguments("group", "api", "OpenAPI/3.1", "AsyncAPI/3.1", true)]
    [Arguments("apigroup", "artifact", "OpenAPI/3.1", "AsyncAPI/3.1", true)]
    public async Task OciNonApiFormatsDoNotImposeApiRule(
        string groupKind, string resourceKind, string? first, string? second, bool secondPresent)
    {
        var tree = await OneOwnerLayout(groupKind, resourceKind);
        SetFormat(tree, Version, first, first is not null);
        SetFormat(tree, Item + "/versions/v2", second, secondPresent);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var validation = await snapshot.ValidateAsync();
        var result = await snapshot.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
        await Assert.That(snapshot.Model.Groups["groups"].Singular).IsEqualTo(groupKind);
        await Assert.That(snapshot.Model.Groups["groups"].Resources["items"].Singular).IsEqualTo(resourceKind);
        await Assert.That(validation.Configs).IsEqualTo(6);
        await Assert.That(result.Value.EnumerateObject().Count()).IsEqualTo(2);
        var v1 = result.Value.GetProperty("v1");
        var v2 = result.Value.GetProperty("v2");
        var group = GraphFixture.Capture(tree).Records.Single(record =>
            record.RootElement.GetProperty("entity").GetProperty("xid").GetString() == "/groups/main")
            .RootElement.GetProperty("entity");
        await Assert.That(group.GetProperty(groupKind + "id").GetString()).IsEqualTo("main");
        await Assert.That(v1.GetProperty(resourceKind + "id").GetString()).IsEqualTo("sample");
        await Assert.That(v1.GetProperty("xid").GetString()).IsEqualTo(Version);
        await Assert.That(v2.GetProperty("xid").GetString()).IsEqualTo(Item + "/versions/v2");
        await Assert.That(v1.TryGetProperty("format", out var left)).IsEqualTo(first is not null);
        if (first is not null) { await Assert.That(left.GetString()).IsEqualTo(first); }
        await Assert.That(v2.TryGetProperty("format", out var right)).IsEqualTo(secondPresent);
        if (secondPresent && second is null) { await Assert.That(right.ValueKind).IsEqualTo(JsonValueKind.Null); }
        if (second is not null) { await Assert.That(right.GetString()).IsEqualTo(second); }
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    [Arguments("OpenAPI/3.1", true)]
    [Arguments("openapi/3.1", true)]
    [Arguments("AsyncAPI/3.1", false)]
    [Arguments("OpenAPI/3.0", false)]
    public async Task OciApiVersionIdentityUsesSingularsNotPlurals(string second, bool accepted)
    {
        var tree = await OneOwnerLayout("apigroup", "api");
        SetFormat(tree, Item + "/versions/v2", second, true);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Assert.That(snapshot.Model.Groups["groups"].Singular).IsEqualTo("apigroup");
        await Assert.That(snapshot.Model.Groups["groups"].Resources["items"].Singular).IsEqualTo("api");
        if (!accepted)
        {
            var error = await Check.Error(() => snapshot.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
            await Assert.That(error.Message).IsEqualTo(
                "Captured API Versions do not use one case-insensitively equal format identifier.");
            return;
        }
        var validation = await snapshot.ValidateAsync();
        var result = await snapshot.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
        await Assert.That(validation.Configs).IsEqualTo(6);
        await Assert.That(result.Value.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(result.Value.GetProperty("v1").GetProperty("xid").GetString()).IsEqualTo(Version);
        await Assert.That(result.Value.GetProperty("v1").GetProperty("apiid").GetString()).IsEqualTo("sample");
        await Assert.That(result.Value.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(result.Value.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo(second);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OciApiVersionsRejectMissingAndNullFormatsDuringReaderValidation(bool explicitNull)
    {
        var tree = await OneOwnerLayout("apigroup", "api");
        SetFormat(tree, Item + "/versions/v2", null, explicitNull);
        var retained = GraphFixture.Capture(tree).Records.Single(record =>
            record.RootElement.GetProperty("entity").GetProperty("xid").GetString() == Item + "/versions/v2")
            .RootElement.GetProperty("entity");
        await Assert.That(retained.TryGetProperty("format", out var format)).IsEqualTo(explicitNull);
        if (explicitNull) { await Assert.That(format.ValueKind).IsEqualTo(JsonValueKind.Null); }
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var error = await Check.Error(() => snapshot.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
        await CheckApiFormatError(error, "must declare a format identifier");
        await Assert.That(snapshot.Model.Groups["groups"].Singular).IsEqualTo("apigroup");
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    [Arguments("OpenAPI/3.1", true)]
    [Arguments("openapi/3.1", true)]
    [Arguments("OpenAPI/3.0", false)]
    public async Task OciNonApiFormatMatchVersionsIgnoresCase(string second, bool accepted)
    {
        var tree = await OneOwnerLayout("group", "api", matchFormat: true);
        SetFormat(tree, Item + "/versions/v2", second, true);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        if (!accepted)
        {
            var error = await Check.Error(() => snapshot.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
            await Assert.That(error.Message).IsEqualTo("Captured Versions violate a model matchversions constraint.");
            return;
        }
        var validation = await snapshot.ValidateAsync();
        var result = await snapshot.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
        await Assert.That(validation.Configs).IsEqualTo(6);
        await Assert.That(result.Value.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo(second);
        await Assert.That(result.Value.GetProperty("v1").GetProperty("xid").GetString()).IsEqualTo(Version);
    }

    [Test]
    [Arguments("apigroup", "OpenAPI/3.1", true)]
    [Arguments("apigroup", "OpenAPI//3", false)]
    [Arguments("group", "OpenAPI//3", true)]
    public async Task OciSingleApiVersionValidatesFormatSyntax(string groupKind, string format, bool accepted)
    {
        var tree = await OneOwnerLayout(groupKind, "api", singleton: true);
        SetFormat(tree, Version, format, true);
        var retained = GraphFixture.Capture(tree).Records;
        var versionRecords = retained.Where(record =>
            record.RootElement.GetProperty("kind").GetString() == "version").ToArray();
        await Assert.That(versionRecords.Length).IsEqualTo(1);
        await Assert.That(versionRecords[0].RootElement.GetProperty("entity").GetProperty("xid").GetString())
            .IsEqualTo(Version);
        await Assert.That(versionRecords[0].RootElement.GetProperty("entity").GetProperty("format").GetString())
            .IsEqualTo(format);
        var retainedGroup = retained.Single(record =>
            record.RootElement.GetProperty("entity").GetProperty("xid").GetString() == "/groups/main")
            .RootElement.GetProperty("entity");
        await Assert.That(retainedGroup.TryGetProperty("format", out _)).IsFalse();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Assert.That(snapshot.Model.Groups["groups"].Singular).IsEqualTo(groupKind);
        await Assert.That(snapshot.Model.Groups["groups"].Resources["items"].Singular).IsEqualTo("api");
        await Assert.That(snapshot.Model.Groups["groups"].Resources["items"].Attributes["format"].Required).IsFalse();
        if (!accepted)
        {
            var error = await Check.Error(() => snapshot.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
                FederationErrorCode.InvalidPackage);
            await CheckApiFormatError(error, "API format must be a non-empty identifier");
        }
        else
        {
            var validation = await snapshot.ValidateAsync();
            var result = await snapshot.ReadAsync(new(FederationOperation.Entity, Version));
            await Assert.That(validation.Configs).IsEqualTo(5);
            await Assert.That(result.SelectedXid).IsEqualTo(Version);
            await Assert.That(result.Value.GetProperty("format").GetString()).IsEqualTo(format);
            await Assert.That(result.Value.GetProperty("versionid").GetString()).IsEqualTo("v1");
        }
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    [Arguments("apigroup", "OpenAPI/3.1", true)]
    [Arguments("apigroup", "Open API/3", false)]
    [Arguments("group", "Open API/3", true)]
    public async Task OciApiGroupValidatesFormatSyntax(string groupKind, string format, bool accepted)
    {
        var tree = await OneOwnerLayout(groupKind, "api", emptyGroup: true, groupFormat: "OpenAPI/3.1");
        SetFormat(tree, "/groups/main", format, true);
        var retained = GraphFixture.Capture(tree).Records;
        await Assert.That(retained.Count(record => record.RootElement.GetProperty("kind").GetString() == "version"))
            .IsEqualTo(0);
        var retainedGroup = retained.Single(record =>
            record.RootElement.GetProperty("entity").GetProperty("xid").GetString() == "/groups/main")
            .RootElement.GetProperty("entity");
        await Assert.That(retainedGroup.GetProperty("format").GetString()).IsEqualTo(format);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        if (!accepted)
        {
            var error = await Check.Error(() => snapshot.ReadAsync(
                new(FederationOperation.Entity, "/groups/main")).AsTask(), FederationErrorCode.InvalidPackage);
            await CheckApiFormatError(error, "API format must be a non-empty identifier");
        }
        else
        {
            var validation = await snapshot.ValidateAsync();
            var result = await snapshot.ReadAsync(new(FederationOperation.Entity, "/groups/main"));
            await Assert.That(validation.Configs).IsEqualTo(2);
            await Assert.That(result.SelectedXid).IsEqualTo("/groups/main");
            await Assert.That(result.Value.GetProperty(groupKind + "id").GetString()).IsEqualTo("main");
            await Assert.That(result.Value.GetProperty("format").GetString()).IsEqualTo(format);
            await Assert.That(result.Value.GetProperty("itemscount").GetInt32()).IsEqualTo(0);
        }
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    [Arguments(false, "case")]
    [Arguments(true, "case")]
    [Arguments(false, "restriction-case")]
    [Arguments(true, "restriction-case")]
    [Arguments(false, "different")]
    [Arguments(true, "different")]
    [Arguments(false, "syntax")]
    [Arguments(true, "syntax")]
    [Arguments(false, "missing")]
    [Arguments(true, "missing")]
    [Arguments(false, "null")]
    [Arguments(true, "null")]
    [Arguments(false, "sibling-restriction")]
    [Arguments(true, "sibling-restriction")]
    public async Task OciApiAliasSelectedReadAndExhaustiveValidationUseTheirOwnScope(bool label, string scenario)
    {
        var tree = await SharedLayout(includeApiOwner: false, includeAliases: true);
        if (scenario is "restriction-case" or "sibling-restriction")
        {
            SetFormat(tree, "/refs/a", scenario == "restriction-case" ? "openapi/3.1" : "OpenAPI/3.1", true);
        }
        var sibling = SetFormat(tree, Target + "/versions/v2", scenario switch
        {
            "different" or "sibling-restriction" => "AsyncAPI/3.1",
            "syntax" => "OpenAPI//3",
            "missing" or "null" => null,
            _ => "openapi/3.1",
        }, scenario != "missing");
        if (scenario is "missing" or "null")
        {
            var retained = GraphFixture.Capture(tree).Records.Single(record =>
                record.RootElement.GetProperty("entity").GetProperty("xid").GetString() == Target + "/versions/v2")
                .RootElement.GetProperty("entity");
            await Assert.That(retained.TryGetProperty("format", out var format)).IsEqualTo(scenario == "null");
            if (scenario == "null") { await Assert.That(format.ValueKind).IsEqualTo(JsonValueKind.Null); }
        }
        await using (var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline"))
        {
            await Assert.That(snapshot.Model.Groups["targets"].Singular).IsEqualTo("group");
            await Assert.That(snapshot.Model.Groups["refs"].Singular).IsEqualTo("apigroup");
            await Assert.That(snapshot.Model.Groups["targets"].Resources["items"].Singular).IsEqualTo("api");
            await Assert.That(ReferenceEquals(snapshot.Model.Groups["targets"].Resources["items"],
                snapshot.Model.Groups["refs"].Resources["items"])).IsTrue();
            if (label)
            {
                var selected = await snapshot.ReadAsync(new(FederationOperation.Collection, "/refs/a/items",
                    new("stage", "production")));
                await Assert.That(selected.SelectedXid).IsEqualTo(Alias);
                await Assert.That(selected.Value.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo(Target);
                await Assert.That(tree.Reads.Contains(Blob("first document"))).IsFalse();
            }
            else
            {
                var selected = await snapshot.ReadAsync(new(FederationOperation.Document, Alias));
                await Assert.That(selected.SelectedXid).IsEqualTo(Target + "/versions/v1");
                await Assert.That(Encoding.UTF8.GetString(await Check.Bytes(selected.Document!))).IsEqualTo("first document");
            }
            await Assert.That(tree.Reads.Contains(sibling)).IsFalse();
        }

        await using var exhaustive = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        if (scenario is "case" or "restriction-case")
        {
            var result = await exhaustive.ValidateAsync();
            await Assert.That(result.RootDigest).IsEqualTo(exhaustive.RootDigest);
            await Assert.That(result.Documents).IsEqualTo(2);
        }
        else
        {
            var error = await Check.Error(() => exhaustive.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
            if (scenario == "different")
            {
                await Assert.That(error.Message).IsEqualTo(
                    "Captured API alias Versions do not use one case-insensitively equal format identifier.");
            }
            else
            {
                await CheckApiFormatError(error, scenario switch
                {
                    "syntax" => "API format must be a non-empty identifier",
                    "sibling-restriction" => "differs from its owning Group's format",
                    _ => "must declare a format identifier",
                });
            }
        }
        await Assert.That(tree.Reads.Contains(sibling)).IsTrue();
    }

    [Test]
    [Arguments(false, "syntax")]
    [Arguments(true, "syntax")]
    [Arguments(false, "missing")]
    [Arguments(true, "missing")]
    [Arguments(false, "null")]
    [Arguments(true, "null")]
    [Arguments(false, "restriction")]
    [Arguments(true, "restriction")]
    public async Task OciApiAliasSelectedVersionEnforcesSyntaxAndReferringGroup(bool label, string scenario)
    {
        var tree = await SharedLayout(includeApiOwner: false, includeAliases: true);
        if (scenario == "restriction") { SetFormat(tree, "/refs/a", "AsyncAPI/3.1", true); }
        else { SetFormat(tree, Target + "/versions/v1", scenario == "syntax" ? "OpenAPI//3" : null, scenario != "missing"); }
        if (scenario is "missing" or "null")
        {
            var retained = GraphFixture.Capture(tree).Records.Single(record =>
                record.RootElement.GetProperty("entity").GetProperty("xid").GetString() == Target + "/versions/v1")
                .RootElement.GetProperty("entity");
            await Assert.That(retained.TryGetProperty("format", out var format)).IsEqualTo(scenario == "null");
            if (scenario == "null") { await Assert.That(format.ValueKind).IsEqualTo(JsonValueKind.Null); }
        }
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Assert.That(snapshot.Model.Groups["targets"].Singular).IsEqualTo("group");
        await Assert.That(snapshot.Model.Groups["refs"].Singular).IsEqualTo("apigroup");
        await Assert.That(snapshot.Model.Groups["targets"].Resources["items"].Singular).IsEqualTo("api");
        await Assert.That(ReferenceEquals(snapshot.Model.Groups["targets"].Resources["items"],
            snapshot.Model.Groups["refs"].Resources["items"])).IsTrue();
        var request = label
            ? new FederationReadRequest(FederationOperation.Collection, "/refs/a/items", new("stage", "production"))
            : new FederationReadRequest(FederationOperation.Document, Alias);
        var error = await Check.Error(() => snapshot.ReadAsync(request).AsTask(), FederationErrorCode.InvalidPackage);
        await CheckApiFormatError(error, scenario switch
        {
            "syntax" => "API format must be a non-empty identifier",
            "restriction" => "differs from its owning Group's format",
            _ => "must declare a format identifier",
        });
        await Assert.That(tree.Reads.Contains(Blob("first document"))).IsFalse();
    }

    [Test]
    [Arguments("chain")]
    [Arguments("dangling")]
    public async Task OciApiAliasDoesNotFollowASecondHopOrDanglingTarget(string alias)
    {
        var tree = await SharedLayout(includeApiOwner: false, includeAliases: true);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Assert.That(snapshot.Model.Groups["targets"].Singular).IsEqualTo("group");
        await Assert.That(snapshot.Model.Groups["refs"].Singular).IsEqualTo("apigroup");
        await Assert.That(snapshot.Model.Groups["targets"].Resources["items"].Singular).IsEqualTo("api");
        await Assert.That(ReferenceEquals(snapshot.Model.Groups["targets"].Resources["items"],
            snapshot.Model.Groups["refs"].Resources["items"])).IsTrue();
        await Check.Error(() => snapshot.ReadAsync(new(FederationOperation.Document,
            "/refs/a/items/" + alias)).AsTask(), FederationErrorCode.NotFound);
        await Assert.That(tree.Reads.Contains(Blob("first document"))).IsFalse();
    }

    [Test]
    [Arguments(true, false, false)]
    [Arguments(true, false, true)]
    [Arguments(false, false, false)]
    [Arguments(false, false, true)]
    [Arguments(true, true, false)]
    [Arguments(true, true, true)]
    [Arguments(false, true, false)]
    [Arguments(false, true, true)]
    public async Task OciImportedResourceUsesOwningGroupInBothAccessOrders(
        bool apiFirst, bool invalidApi, bool reverseModel)
    {
        var tree = await SharedLayout(includeApiOwner: true, includeAliases: false, reverseModel: reverseModel);
        SetFormat(tree, Target + "/versions/v2", "AsyncAPI/3.1", true);
        SetFormat(tree, "/refs/a/items/owned/versions/v2", invalidApi ? "AsyncAPI/3.1" : "openapi/3.1", true);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Assert.That(ReferenceEquals(snapshot.Model.Groups["targets"].Resources["items"],
            snapshot.Model.Groups["refs"].Resources["items"])).IsTrue();
        var declaredOrder = snapshot.Model.Source.RootElement.GetProperty("groups").EnumerateObject()
            .Select(property => property.Name).ToArray();
        await Assert.That(declaredOrder.SequenceEqual(reverseModel
            ? new[] { "refs", "targets" } : new[] { "targets", "refs" })).IsTrue();
        var api = "/refs/a/items/owned/versions";
        var generic = Target + "/versions";
        foreach (var path in apiFirst ? new[] { api, generic } : new[] { generic, api })
        {
            if (path == api && invalidApi)
            {
                var error = await Check.Error(() => snapshot.ReadAsync(
                    new(FederationOperation.Collection, path)).AsTask(), FederationErrorCode.InvalidPackage);
                await Assert.That(error.Message).IsEqualTo(
                    "Captured API Versions do not use one case-insensitively equal format identifier.");
                break;
            }
            var result = await snapshot.ReadAsync(new(FederationOperation.Collection, path));
            await Assert.That(result.Value.EnumerateObject().Count()).IsEqualTo(2);
            await Assert.That(result.Value.GetProperty("v1").GetProperty("xid").GetString()).IsEqualTo(path + "/v1");
            await Assert.That(result.Value.GetProperty("v2").GetProperty("format").GetString())
                .IsEqualTo(path == api ? "openapi/3.1" : "AsyncAPI/3.1");
        }
    }

    private static async Task<MemoryLayout> OneOwnerLayout(string groupKind, string resourceKind,
        bool matchFormat = false, bool singleton = false, bool emptyGroup = false, string? groupFormat = null)
    {
        var model = new JsonObject
        {
            ["groups"] = new JsonObject
            {
                ["groups"] = new JsonObject
                {
                    ["singular"] = groupKind,
                    ["attributes"] = new JsonObject { ["format"] = "string" },
                    ["resources"] = new JsonObject
                    {
                        ["items"] = new JsonObject
                        {
                            ["singular"] = resourceKind,
                            ["hasdocument"] = false,
                            ["versionmode"] = "manual",
                            ["singleversionroot"] = false,
                            ["attributes"] = new JsonObject
                            {
                                ["format"] = new JsonObject { ["type"] = "string" },
                            },
                        },
                    },
                },
            },
        };
        if (matchFormat)
        {
            model["groups"]!["groups"]!["resources"]!["items"]!["attributes"]!["format"]!["matchversions"] = true;
        }
        var records = new List<RegistryJson> { AuthoredCapture.Registry(RegistryJson.Parse(model.ToJsonString())) };
        var group = Common("/groups/main", groupKind + "id", "main");
        if (groupFormat is not null) { group["format"] = groupFormat; }
        records.Add(Record("group", group));
        if (!emptyGroup)
        {
            AddResource(records, Item, resourceKind, "sample", singleton, embedded: false);
        }
        var package = await OciSnapshotWriter.CreateAsync(new(records));
        return await Layout(package);
    }

    private static async Task<MemoryLayout> SharedLayout(
        bool includeApiOwner, bool includeAliases, bool reverseModel = false)
    {
        var source = JsonNode.Parse("""
            {"groups":{
              "targets":{"singular":"group","resources":{"items":{"singular":"api","versionmode":"manual",
                "singleversionroot":false,"attributes":{"format":{"type":"string"}}}}},
              "refs":{"singular":"apigroup","attributes":{"format":"string"},"ximportresources":["/targets/items"]}
            }}
            """)!;
        if (reverseModel)
        {
            var groups = source["groups"]!.AsObject();
            var target = groups["targets"]!.DeepClone();
            var reference = groups["refs"]!.DeepClone();
            groups.Remove("targets");
            groups.Remove("refs");
            groups["refs"] = reference;
            groups["targets"] = target;
        }
        var inputOrder = source["groups"]!.AsObject().Select(pair => pair.Key).ToArray();
        await Assert.That(inputOrder.SequenceEqual(reverseModel
            ? new[] { "refs", "targets" } : new[] { "targets", "refs" })).IsTrue();
        var model = RegistryJson.Parse(source.ToJsonString());
        var records = new List<RegistryJson>
        {
            AuthoredCapture.Registry(model),
            Record("group", Common("/targets/t", "groupid", "t")),
            Record("group", Common("/refs/a", "apigroupid", "a")),
        };
        AddResource(records, Target, "api", "real", singleton: false, embedded: true);
        var documents = new Dictionary<string, FederationDocument>(StringComparer.Ordinal)
        {
            [Target + "/versions/v1"] = new(Encoding.UTF8.GetBytes("first document"), "application/octet-stream"),
            [Target + "/versions/v2"] = new(Encoding.UTF8.GetBytes("second document"), "application/octet-stream"),
        };
        if (includeApiOwner)
        {
            const string owner = "/refs/a/items/owned";
            AddResource(records, owner, "api", "owned", singleton: false, embedded: true);
            documents[owner + "/versions/v1"] = new(Encoding.UTF8.GetBytes("owned v1"), "application/octet-stream");
            documents[owner + "/versions/v2"] = new(Encoding.UTF8.GetBytes("owned v2"), "application/octet-stream");
        }
        if (includeAliases)
        {
            AddAlias(records, Alias, Target);
            AddAlias(records, "/refs/a/items/chain", Alias);
            AddAlias(records, "/refs/a/items/dangling", "/targets/t/items/missing");
        }
        var package = await OciSnapshotWriter.CreateAsync(new(records, documents));
        var tree = await Layout(package);
        if (includeApiOwner && !reverseModel)
        {
            // The writer sorts object members; retain the opposite source order in a rehashed valid snapshot.
            GraphFixture.Rewrite(tree, (record, media) =>
            {
                if (media == GraphFixture.Config && record["entity"]?["xid"]?.GetValue<string>() == "/")
                {
                    TargetsFirst(record["entity"]!["modelsource"]!["groups"]!.AsObject());
                    TargetsFirst(record["modelresolved"]!["groups"]!.AsObject());
                }
                return GraphFixture.Encode(record);
            });
        }
        return tree;

        static void TargetsFirst(JsonObject groups)
        {
            var target = groups["targets"]!.DeepClone();
            var reference = groups["refs"]!.DeepClone();
            groups.Remove("targets");
            groups.Remove("refs");
            groups["targets"] = target;
            groups["refs"] = reference;
        }
    }

    private static void AddResource(List<RegistryJson> records, string owner, string resourceKind,
        string id, bool singleton, bool embedded)
    {
        var idName = resourceKind + "id";
        records.Add(Record("resource", new JsonObject { ["xid"] = owner, [idName] = id }));
        var meta = Common(owner + "/meta", idName, id);
        meta["readonly"] = false;
        meta["defaultversionsticky"] = !singleton;
        meta["defaultversionid"] = "v1";
        records.Add(Record("meta", meta));
        AddVersion("v1");
        if (!singleton) { AddVersion("v2"); }

        void AddVersion(string versionId)
        {
            var entity = Common(owner + "/versions/" + versionId, idName, id);
            entity["versionid"] = versionId;
            entity["ancestorid"] = "v1";
            entity["isdefault"] = versionId == "v1";
            entity["format"] = "OpenAPI/3.1";
            if (embedded)
            {
                entity["contenttype"] = "application/octet-stream";
                entity["labels"] = new JsonObject { ["stage"] = versionId == "v1" ? "production" : "development" };
            }
            records.Add(Record("version", entity, embedded ? "embedded" : "metadata-only"));
        }
    }

    private static void AddAlias(List<RegistryJson> records, string xid, string target)
    {
        var id = xid[(xid.LastIndexOf('/') + 1)..];
        records.Add(Record("resource", new JsonObject { ["xid"] = xid, ["apiid"] = id }));
        records.Add(Record("meta", new JsonObject { ["xid"] = xid + "/meta", ["apiid"] = id, ["xref"] = target }));
    }

    private static JsonObject Common(string xid, string idName, string id) => new()
    {
        ["xid"] = xid,
        [idName] = id,
        ["epoch"] = 1,
        ["createdat"] = "2026-09-01T12:00:00Z",
        ["modifiedat"] = "2026-09-01T12:00:00Z",
    };

    private static RegistryJson Record(string kind, JsonObject entity, string? documentMode = null)
    {
        var record = new JsonObject { ["formatversion"] = 1, ["kind"] = kind, ["entity"] = entity };
        if (documentMode is not null) { record["document"] = new JsonObject { ["mode"] = documentMode }; }
        return RegistryJson.Parse(record.ToJsonString());
    }

    private static async Task<MemoryLayout> Layout(OciSnapshotPackage package)
    {
        var tree = new MemoryLayout();
        tree.Files.Add("oci-layout", Encoding.UTF8.GetBytes("""{"imageLayoutVersion":"1.0.0"}"""));
        tree.Files.Add("index.json", await Check.Bytes(package.CreateLayoutEntryPoint("offline")));
        foreach (var item in package.Objects)
        {
            await using var stream = item.OpenRead();
            using var output = new MemoryStream();
            await stream.CopyToAsync(output);
            tree.Files.Add("blobs/sha256/" + item.Digest[7..], output.ToArray());
        }
        return tree;
    }

    private static string SetFormat(MemoryLayout tree, string xid, string? value, bool present)
    {
        var configPath = "";
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media == GraphFixture.Config && record["entity"]?["xid"]?.GetValue<string>() == xid)
            {
                var entity = record["entity"]!.AsObject();
                if (present) { entity["format"] = value; }
                else { entity.Remove("format"); }
                var bytes = GraphFixture.Encode(record);
                configPath = "blobs/sha256/" + GraphFixture.Hash(bytes)[7..];
                return bytes;
            }
            return GraphFixture.Encode(record);
        });
        return configPath;
    }

    private static string Blob(string value) =>
        "blobs/sha256/" + GraphFixture.Hash(Encoding.UTF8.GetBytes(value))[7..];

    private static async Task CheckApiFormatError(FederationException error, string message)
    {
        await Assert.That(error.Diagnostic).IsEqualTo("invalid_attribute");
        await Assert.That(error.Message.Contains(message, StringComparison.Ordinal)).IsTrue();
        var cause = error.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected an API domain diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/format");
    }
}
