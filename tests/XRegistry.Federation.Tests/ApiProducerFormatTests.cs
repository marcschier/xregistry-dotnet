// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class ApiProducerFormatTests
{
    private const string Item = "/gs/g/items/item";
    private const string Version = Item + "/versions/v1";
    private const string Alias = "/refs/a/items/alias";
    private const string Target = "/targets/t/items/real";

    [Test]
    [Arguments("group", "api", null, null, false)]
    [Arguments("group", "api", "OpenAPI/3.1", null, false)]
    [Arguments("group", "api", "OpenAPI/3.1", null, true)]
    [Arguments("group", "api", "OpenAPI/3.1", "AsyncAPI/3.1", true)]
    [Arguments("apigroup", "artifact", "OpenAPI/3.1", "AsyncAPI/3.1", true)]
    public async Task ProducerNonApiFormatsDoNotImposeApiRule(
        string groupKind, string resourceKind, string? first, string? second, bool secondPresent)
    {
        var model = OneGroupModel(groupKind, resourceKind);
        var source = OneGroupSource(model, first, second, secondPresent);
        await using var view = View(model, source);
        var result = await view.ReadAsync(RegistryPath.Parse(Item + "/versions"));
        var versions = result.Metadata;
        await Assert.That(model.Groups["gs"].Singular).IsEqualTo(groupKind);
        await Assert.That(model.Groups["gs"].Resources["items"].Singular).IsEqualTo(resourceKind);
        await Assert.That(source.Entities["/gs/g"][groupKind + "id"]!.GetValue<string>()).IsEqualTo("g");
        await Assert.That(versions.GetProperty("v1").GetProperty(resourceKind + "id").GetString()).IsEqualTo("item");
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(versions.GetProperty("v1").GetProperty("xid").GetString()).IsEqualTo(Version);
        await Assert.That(versions.GetProperty("v2").GetProperty("xid").GetString()).IsEqualTo(Item + "/versions/v2");
        await Assert.That(versions.GetProperty("v1").TryGetProperty("format", out var left)).IsEqualTo(first is not null);
        if (first is not null) { await Assert.That(left.GetString()).IsEqualTo(first); }
        await Assert.That(source.Entities[Item + "/versions/v2"].ContainsKey("format")).IsEqualTo(secondPresent);
        if (secondPresent && second is null)
        {
            await Assert.That(source.Entities[Item + "/versions/v2"]["format"] is null).IsTrue();
        }
        await Assert.That(versions.GetProperty("v2").TryGetProperty("format", out var right)).IsEqualTo(second is not null);
        if (second is not null) { await Assert.That(right.GetString()).IsEqualTo(second); }
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments("openapi/3.1", true)]
    [Arguments("OpenAPI/3.1", true)]
    [Arguments("AsyncAPI/3.1", false)]
    [Arguments("OpenAPI/3.0", false)]
    public async Task ProducerApiVersionIdentityUsesSingularsNotPlurals(string second, bool accepted)
    {
        var model = OneGroupModel("apigroup", "api");
        var source = OneGroupSource(model, "OpenAPI/3.1", second, true);
        await using var view = View(model, source);
        await Assert.That(model.Groups["gs"].Singular).IsEqualTo("apigroup");
        await Assert.That(model.Groups["gs"].Resources["items"].Singular).IsEqualTo("api");
        if (!accepted)
        {
            var error = await Check.Error(() => view.ReadAsync(RegistryPath.Parse(Item + "/versions")).AsTask(),
                FederationErrorCode.InvalidPackage);
            await Assert.That(error.Diagnostic).IsEqualTo("api_format_mismatch");
            await Assert.That(error.Message).IsEqualTo(
                "The selected API Resource's Versions do not use one case-insensitively equal format identifier.");
            return;
        }

        var result = await view.ReadAsync(RegistryPath.Parse(Item + "/versions"));
        await Assert.That(result.Metadata.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(result.Metadata.GetProperty("v1").GetProperty("xid").GetString()).IsEqualTo(Version);
        await Assert.That(result.Metadata.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(result.Metadata.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo(second);
        await Assert.That(source.Entities["/gs/g"]["apigroupid"]!.GetValue<string>()).IsEqualTo("g");
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProducerApiVersionsRejectMissingAndNullFormats(bool explicitNull)
    {
        var model = OneGroupModel("apigroup", "api");
        var source = OneGroupSource(model, "OpenAPI/3.1", null, explicitNull);
        await using var view = View(model, source);
        var error = await Check.Error(() => view.ReadAsync(RegistryPath.Parse(Item + "/versions")).AsTask(),
            FederationErrorCode.InvalidPackage);
        await CheckApiFormatError(error, "must declare a format identifier");
        await Assert.That(source.Entities[Item + "/versions/v2"].ContainsKey("format")).IsEqualTo(explicitNull);
        if (explicitNull) { await Assert.That(source.Entities[Item + "/versions/v2"]["format"] is null).IsTrue(); }
        await Assert.That(source.Reads.Any(read =>
            read.Operation == FederationOperation.Collection && read.Target == Item + "/versions")).IsTrue();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments("OpenAPI/3.1", true)]
    [Arguments("openapi/3.1", true)]
    [Arguments("OpenAPI/3.0", false)]
    public async Task ProducerNonApiFormatMatchVersionsIgnoresCase(string second, bool accepted)
    {
        var model = OneGroupModel("group", "api", matchFormat: true);
        var source = OneGroupSource(model, "OpenAPI/3.1", second, true);
        await using var view = View(model, source);
        if (!accepted)
        {
            var error = await Check.Error(() => view.ReadAsync(RegistryPath.Parse(Version + "$details")).AsTask(),
                FederationErrorCode.InvalidPackage);
            await Assert.That(error.Diagnostic).IsEqualTo("matchversions_failure");
            await Assert.That(error.Message).IsEqualTo("The selected Resource's Versions violate a static matchversions rule.");
            return;
        }
        var result = await view.ReadAsync(RegistryPath.Parse(Version + "$details"));
        await Assert.That(result.SelectedXid).IsEqualTo(Version);
        await Assert.That(result.Metadata.GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(source.Reads.Any(read =>
            read.Operation == FederationOperation.Collection && read.Target == Item + "/versions")).IsTrue();
    }

    [Test]
    [Arguments("openapi/3.1", true)]
    [Arguments("AsyncAPI/3.1", false)]
    public async Task ProducerSelectedVersionChecksOwningGroupApiFormats(string second, bool accepted)
    {
        var model = OneGroupModel("apigroup", "api");
        var source = OneGroupSource(model, "OpenAPI/3.1", second, true);
        var later = new ApiFormatSource("later", model);
        await using var view = View(model, source, later);
        var before = source.Reads.Count;
        if (accepted)
        {
            var result = await view.ReadAsync(RegistryPath.Parse(Version + "$details"));
            await Assert.That(result.SelectedXid).IsEqualTo(Version);
            await Assert.That(result.Metadata.GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
            await Assert.That(result.Metadata.GetProperty("apiid").GetString()).IsEqualTo("item");
        }
        else
        {
            var error = await Check.Error(() => view.ReadAsync(RegistryPath.Parse(Version + "$details")).AsTask(),
                FederationErrorCode.InvalidPackage);
            await Assert.That(error.Diagnostic).IsEqualTo("api_format_mismatch");
            await Assert.That(error.Message).IsEqualTo(
                "The selected API Resource's Versions do not use one case-insensitively equal format identifier.");
        }
        await Assert.That(source.Reads.Skip(before).Any(read =>
            read.Operation == FederationOperation.Collection && read.Target == Item + "/versions")).IsTrue();
        await Assert.That(source.Entities[Item + "/versions/v2"]["format"]!.GetValue<string>()).IsEqualTo(second);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        await Assert.That(later.Reads.Select(read => read.Target).Distinct().Single()).IsEqualTo("/gs");
        await Assert.That(later.Reads.All(read => read.Operation == FederationOperation.Collection)).IsTrue();
    }

    [Test]
    [Arguments("apigroup", "OpenAPI/3.1", true)]
    [Arguments("apigroup", "OpenAPI//3", false)]
    [Arguments("group", "OpenAPI//3", true)]
    public async Task ProducerSingleApiVersionValidatesFormatSyntax(string groupKind, string format, bool accepted)
    {
        var model = OneGroupModel(groupKind, "api");
        var source = OneGroupSource(model, format, null, false, singleton: true);
        var later = new ApiFormatSource("later", model);
        await using var view = View(model, source, later);
        await Assert.That(model.Groups["gs"].Resources["items"].Attributes["format"].Required).IsFalse();
        await Assert.That(source.Entities["/gs/g"].ContainsKey("format")).IsFalse();
        if (!accepted)
        {
            var error = await Check.Error(() => view.ReadAsync(RegistryPath.Parse(Version + "$details")).AsTask(),
                FederationErrorCode.InvalidPackage);
            await CheckApiFormatError(error, "API format must be a non-empty identifier");
        }
        else
        {
            var result = await view.ReadAsync(RegistryPath.Parse(Version + "$details"));
            await Assert.That(result.SelectedXid).IsEqualTo(Version);
            await Assert.That(result.Metadata.GetProperty("format").GetString()).IsEqualTo(format);
            await Assert.That(result.Metadata.GetProperty("versionid").GetString()).IsEqualTo("v1");
        }
        await Assert.That(source.Entities.ContainsKey(Item + "/versions/v2")).IsFalse();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        await Assert.That(later.Reads.Select(read => read.Target).Distinct().Single()).IsEqualTo("/gs");
        await Assert.That(later.Reads.All(read => read.Operation == FederationOperation.Collection)).IsTrue();
    }

    [Test]
    [Arguments("apigroup", "OpenAPI/3.1", true)]
    [Arguments("apigroup", "Open API/3", false)]
    [Arguments("group", "Open API/3", true)]
    public async Task ProducerApiGroupValidatesFormatSyntax(string groupKind, string format, bool accepted)
    {
        var model = OneGroupModel(groupKind, "api");
        var source = new ApiFormatSource("selected", model);
        source.AddGroup("gs", "g", format);
        await using var view = View(model, source);
        if (!accepted)
        {
            var error = await Check.Error(() => view.ReadAsync(RegistryPath.Parse("/gs/g")).AsTask(),
                FederationErrorCode.InvalidPackage);
            await CheckApiFormatError(error, "API format must be a non-empty identifier");
        }
        else
        {
            var result = await view.ReadAsync(RegistryPath.Parse("/gs/g"));
            await Assert.That(result.SelectedXid).IsEqualTo("/gs/g");
            await Assert.That(result.Metadata.GetProperty(groupKind + "id").GetString()).IsEqualTo("g");
            await Assert.That(result.Metadata.GetProperty("format").GetString()).IsEqualTo(format);
            await Assert.That(result.Metadata.GetProperty("itemscount").GetInt32()).IsEqualTo(0);
        }
        await Assert.That(source.Entities.Keys.Any(path => path.StartsWith("/gs/g/items/", StringComparison.Ordinal))).IsFalse();
        await Assert.That(source.Entities.Keys.Any(path => path.Contains("/versions/", StringComparison.Ordinal))).IsFalse();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments("case")]
    [Arguments("restriction-case")]
    [Arguments("different")]
    [Arguments("syntax")]
    [Arguments("missing")]
    [Arguments("null")]
    [Arguments("restriction")]
    [Arguments("sibling-restriction")]
    public async Task ProducerApiAliasProjectionChecksEveryTargetVersion(string scenario)
    {
        var model = SharedModel();
        var source = SharedSource(model, scenario);
        var later = new ApiFormatSource("later", model);
        await using var view = View(model, source, later);
        await Assert.That(model.Groups["targets"].Singular).IsEqualTo("group");
        await Assert.That(model.Groups["refs"].Singular).IsEqualTo("apigroup");
        await Assert.That(model.Groups["targets"].Resources["items"].Singular).IsEqualTo("api");
        await Assert.That(ReferenceEquals(model.Groups["targets"].Resources["items"],
            model.Groups["refs"].Resources["items"])).IsTrue();
        if (scenario is "case" or "restriction-case")
        {
            var result = await view.ReadAsync(RegistryPath.Parse(Alias + "$details"));
            await Assert.That(result.SelectedXid).IsEqualTo(Alias);
            await Assert.That(result.Metadata.GetProperty("xid").GetString()).IsEqualTo(Alias);
            await Assert.That(result.Metadata.GetProperty("apiid").GetString()).IsEqualTo("alias");
            await Assert.That(result.Metadata.GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
            await Assert.That(result.Metadata.GetProperty("versionscount").GetInt32()).IsEqualTo(2);
            await Assert.That(source.Entities[Target + "/versions/v2"]["format"]!.GetValue<string>())
                .IsEqualTo("openapi/3.1");
        }
        else
        {
            var error = await Check.Error(() => view.ReadAsync(RegistryPath.Parse(Alias + "$details")).AsTask(),
                FederationErrorCode.InvalidPackage);
            if (scenario == "different")
            {
                await Assert.That(error.Diagnostic).IsEqualTo("api_format_mismatch");
                await Assert.That(error.Message).IsEqualTo(
                    "The selected API alias's Versions do not use one case-insensitively equal format identifier.");
            }
            else
            {
                await CheckApiFormatError(error, scenario switch
                {
                    "syntax" => "API format must be a non-empty identifier",
                    "restriction" or "sibling-restriction" => "differs from its owning Group's format",
                    _ => "must declare a format identifier",
                });
            }
        }
        await Assert.That(source.Reads.Any(read =>
            read.Operation == FederationOperation.Collection && read.Target == Target + "/versions")).IsTrue();
        await Assert.That(source.Entities.ContainsKey(Target + "/versions/v2")).IsTrue();
        if (scenario is "missing" or "null")
        {
            var raw = source.Entities[Target + "/versions/v2"];
            await Assert.That(raw.ContainsKey("format")).IsEqualTo(scenario == "null");
            if (scenario == "null") { await Assert.That(raw["format"] is null).IsTrue(); }
        }
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        await Assert.That(later.Reads.Any(read => read.Target == "/refs")).IsTrue();
        await Assert.That(later.Reads.All(read => read.Operation == FederationOperation.Collection &&
            read.Target is "/refs" or "/targets")).IsTrue();
    }

    [Test]
    [Arguments("dangling")]
    [Arguments("chain")]
    public async Task ProducerApiAliasDoesNotResolveMissingOrSecondHopTargets(string scenario)
    {
        var model = SharedModel();
        var source = SharedSource(model, "case");
        source.AddAlias("targets", "t", "other", scenario == "chain" ? Target : "/targets/t/items/missing");
        source.AddAlias("refs", "a", "unresolved", scenario == "chain"
            ? "/targets/t/items/other" : "/targets/t/items/missing");
        await using var view = View(model, source);
        await Assert.That(model.Groups["targets"].Singular).IsEqualTo("group");
        await Assert.That(model.Groups["refs"].Singular).IsEqualTo("apigroup");
        await Assert.That(model.Groups["targets"].Resources["items"].Singular).IsEqualTo("api");
        await Assert.That(ReferenceEquals(model.Groups["targets"].Resources["items"],
            model.Groups["refs"].Resources["items"])).IsTrue();
        var result = await view.ReadAsync(RegistryPath.Parse("/refs/a/items/unresolved$details"));
        await Assert.That(result.SelectedXid).IsEqualTo("/refs/a/items/unresolved");
        await Assert.That(result.Metadata.GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo(scenario == "chain" ? "/targets/t/items/other" : "/targets/t/items/missing");
        await Assert.That(result.Metadata.TryGetProperty("format", out _)).IsFalse();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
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
    public async Task ProducerImportedResourceUsesOwningGroupInBothAccessOrders(
        bool apiFirst, bool invalidApi, bool reverseModel)
    {
        var model = SharedModel(reverseModel);
        var source = new ApiFormatSource("selected", model);
        source.AddGroup("targets", "t");
        source.AddGroup("refs", "a");
        source.AddResource("targets", "t", "real", "OpenAPI/3.1", "AsyncAPI/3.1", true);
        source.AddResource("refs", "a", "owned", "OpenAPI/3.1",
            invalidApi ? "AsyncAPI/3.1" : "openapi/3.1", true);
        await using var view = View(model, source);
        await Assert.That(ReferenceEquals(model.Groups["targets"].Resources["items"],
            model.Groups["refs"].Resources["items"])).IsTrue();
        var declaredOrder = model.Source.RootElement.GetProperty("groups").EnumerateObject()
            .Select(property => property.Name).ToArray();
        await Assert.That(declaredOrder.SequenceEqual(reverseModel
            ? new[] { "refs", "targets" } : new[] { "targets", "refs" })).IsTrue();
        var api = "/refs/a/items/owned/versions";
        var generic = Target + "/versions";
        foreach (var path in apiFirst ? new[] { api, generic } : new[] { generic, api })
        {
            if (path == api && invalidApi)
            {
                var error = await Check.Error(() => view.ReadAsync(RegistryPath.Parse(path)).AsTask(),
                    FederationErrorCode.InvalidPackage);
                await Assert.That(error.Diagnostic).IsEqualTo("api_format_mismatch");
                break;
            }
            var result = await view.ReadAsync(RegistryPath.Parse(path));
            await Assert.That(result.Metadata.EnumerateObject().Count()).IsEqualTo(2);
            await Assert.That(result.Metadata.GetProperty("v1").GetProperty("xid").GetString())
                .IsEqualTo(path + "/v1");
            await Assert.That(result.Metadata.GetProperty("v2").GetProperty("format").GetString())
                .IsEqualTo(path == api ? "openapi/3.1" : "AsyncAPI/3.1");
        }
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    private static RegistryModel OneGroupModel(string groupKind, string resourceKind, bool matchFormat = false)
    {
        var resource = new JsonObject
        {
            ["singular"] = resourceKind,
            ["versionmode"] = "manual",
            ["singleversionroot"] = false,
            ["attributes"] = new JsonObject
            {
                ["format"] = new JsonObject { ["type"] = "string" },
            },
        };
        if (matchFormat) { resource["attributes"]!["format"]!["matchversions"] = true; }
        var model = new JsonObject
        {
            ["groups"] = new JsonObject
            {
                ["gs"] = new JsonObject
                {
                    ["singular"] = groupKind,
                    ["attributes"] = new JsonObject { ["format"] = "string" },
                    ["resources"] = new JsonObject { ["items"] = resource },
                },
            },
        };
        return RegistryModel.Compile(RegistryJson.Parse(model.ToJsonString()));
    }

    private static RegistryModel SharedModel(bool reverseModel = false)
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
        return RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString()));
    }

    private static ApiFormatSource OneGroupSource(RegistryModel model, string? first, string? second,
        bool secondPresent, bool singleton = false)
    {
        var source = new ApiFormatSource("selected", model);
        source.AddGroup("gs", "g");
        source.AddResource("gs", "g", "item", first, second, secondPresent, singleton);
        return source;
    }

    private static ApiFormatSource SharedSource(RegistryModel model, string scenario)
    {
        var source = new ApiFormatSource("selected", model);
        source.AddGroup("targets", "t");
        source.AddGroup("refs", "a", scenario switch
        {
            "restriction" => "AsyncAPI/3.1",
            "restriction-case" => "openapi/3.1",
            "sibling-restriction" => "OpenAPI/3.1",
            _ => null,
        });
        source.AddResource("targets", "t", "real", "OpenAPI/3.1", scenario switch
        {
            "different" or "sibling-restriction" => "AsyncAPI/3.1",
            "syntax" => "OpenAPI//3",
            "missing" or "null" => null,
            _ => "openapi/3.1",
        }, scenario != "missing");
        source.AddAlias("refs", "a", "alias", Target);
        return source;
    }

    private static ProducerRegistryView View(RegistryModel model, ApiFormatSource source, ApiFormatSource? later = null) =>
        new(model, new("https://view.test/registry"), "view",
            later is null ? [source.Registration()] : [source.Registration(), later.Registration()]);

    private static async Task CheckApiFormatError(FederationException error, string message)
    {
        await Assert.That(error.Diagnostic).IsEqualTo("invalid_attribute");
        await Assert.That(error.Message.Contains(message, StringComparison.Ordinal)).IsTrue();
        var cause = error.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected an API domain diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/format");
    }
}

internal sealed class ApiFormatSource(string name, RegistryModel model) : IFederationReadSource
{
    internal Dictionary<string, JsonObject> Entities { get; } = new(StringComparer.Ordinal);
    internal List<FederationReadRequest> Reads { get; } = [];
    internal int Opens { get; private set; }
    public RegistryModel Model { get; } = model;
    public NativeRegistryContext Context { get; } = new("http", "https://" + name + ".test/registry");
    public JsonElement Capabilities => RegistryJson.Parse("{}").RootElement;

    internal FederationSourceRegistration Registration() => new(name, FederationRepresentation.ApiView, (_, _) =>
    {
        Opens++;
        return ValueTask.FromResult(new FederationSourceLease(this, static () => ValueTask.CompletedTask));
    });

    internal void AddGroup(string type, string id, string? format = null)
    {
        var path = "/" + type + "/" + id;
        var group = Common(path, Model.Groups[type].Singular + "id", id);
        if (format is not null) { group["format"] = format; }
        foreach (var collection in Model.Groups[type].Resources.Keys)
        {
            group[collection + "url"] = Context.Source + path + "/" + collection;
            group[collection + "count"] = 0;
        }
        Entities.Add(path, group);
    }

    internal void AddResource(string type, string group, string id, string? first, string? second,
        bool secondPresent, bool singleton = false)
    {
        var owner = "/" + type + "/" + group + "/items/" + id;
        var idName = Model.Groups[type].Resources["items"].Singular + "id";
        var resource = new JsonObject
        {
            [idName] = id,
            ["xid"] = owner,
            ["self"] = Context.Source + owner + "$details",
            ["metaurl"] = Context.Source + owner + "/meta",
            ["versionsurl"] = Context.Source + owner + "/versions",
            ["versionscount"] = singleton ? 1 : 2,
        };
        Entities.Add(owner, resource);
        var meta = Common(owner + "/meta", idName, id);
        meta["readonly"] = false;
        meta["defaultversionsticky"] = !singleton;
        meta["defaultversionid"] = "v1";
        meta["defaultversionurl"] = Context.Source + owner + "/versions/v1$details";
        Entities.Add(owner + "/meta", meta);
        AddVersion("v1", first, first is not null);
        if (!singleton) { AddVersion("v2", second, secondPresent); }
        Entities["/" + type + "/" + group]["itemscount"] =
            Entities["/" + type + "/" + group]["itemscount"]!.GetValue<int>() + 1;

        void AddVersion(string versionId, string? format, bool present)
        {
            var value = Common(owner + "/versions/" + versionId, idName, id);
            value["versionid"] = versionId;
            value["ancestorid"] = "v1";
            value["isdefault"] = versionId == "v1";
            value["contenttype"] = "application/octet-stream";
            if (present) { value["format"] = format; }
            Entities.Add(owner + "/versions/" + versionId, value);
        }
    }

    internal void AddAlias(string type, string group, string id, string target)
    {
        var owner = "/" + type + "/" + group + "/items/" + id;
        var idName = Model.Groups[type].Resources["items"].Singular + "id";
        Entities.Add(owner, new JsonObject
        {
            [idName] = id,
            ["xid"] = owner,
            ["self"] = Context.Source + owner + "$details",
            ["metaurl"] = Context.Source + owner + "/meta",
        });
        Entities.Add(owner + "/meta", new JsonObject
        {
            [idName] = id,
            ["xid"] = owner + "/meta",
            ["self"] = Context.Source + owner + "/meta",
            ["xref"] = target,
        });
        Entities["/" + type + "/" + group]["itemscount"] =
            Entities["/" + type + "/" + group]["itemscount"]!.GetValue<int>() + 1;
    }

    public ValueTask<FederationReadResult> ReadAsync(
        FederationReadRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.Add(request);
        if (request.Operation == FederationOperation.Collection)
        {
            var entities = new JsonObject();
            foreach (var path in Entities.Keys.Where(path => path.StartsWith(request.Target + "/", StringComparison.Ordinal) &&
                path.Count(character => character == '/') == request.Target.Count(character => character == '/') + 1))
            {
                entities[path[(path.LastIndexOf('/') + 1)..]] = Entity(path);
            }
            return ValueTask.FromResult(Metadata(request.Target, new JsonObject
            {
                ["complete"] = true,
                ["xid"] = request.Target,
                ["entities"] = entities,
            }));
        }
        if (request.Operation == FederationOperation.Document)
        {
            throw new InvalidOperationException("These metadata-only tests must not open a document.");
        }
        return ValueTask.FromResult(Metadata(request.Target,
            new JsonObject { ["entity"] = Entity(request.Target) }));
    }

    private JsonObject Entity(string target)
    {
        if (target == "/")
        {
            var root = Common("/", "registryid", name);
            root["specversion"] = "1.0-rc4";
            foreach (var type in Model.Groups.Keys)
            {
                root[type + "url"] = Context.Source + "/" + type;
                root[type + "count"] = Entities.Keys.Count(path =>
                    path.StartsWith("/" + type + "/", StringComparison.Ordinal) && path.Count(character => character == '/') == 2);
            }
            return root;
        }
        if (!Entities.TryGetValue(target, out var stored))
        {
            throw new FederationException(FederationErrorCode.NotFound, "No exact source entity exists.");
        }
        var value = stored.DeepClone().AsObject();
        if (RegistryPath.Parse(target).Kind != RegistryPathKind.Resource) { return value; }
        var meta = Entities[target + "/meta"];
        if (meta.ContainsKey("xref"))
        {
            value["meta"] = meta.DeepClone();
            return value;
        }
        var version = Entities[target + "/versions/" + meta["defaultversionid"]!.GetValue<string>()];
        foreach (var property in version)
        {
            if (property.Key is not ("self" or "xid")) { value[property.Key] = property.Value?.DeepClone(); }
        }
        return value;
    }

    private JsonObject Common(string path, string idName, string id) => new()
    {
        ["xid"] = path,
        [idName] = id,
        ["self"] = Context.Source + (path == "/" ? "" : path),
        ["epoch"] = 1,
        ["createdat"] = "2026-09-14T00:00:00Z",
        ["modifiedat"] = "2026-09-14T00:00:00Z",
    };

    private FederationReadResult Metadata(string target, JsonObject value) =>
        FederationReadResult.FromMetadata(target, Context, RegistryJson.Parse(value.ToJsonString()).RootElement);
}
