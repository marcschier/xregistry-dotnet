// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.OpcUa.Tests;

public sealed class OpcUaWotRefreshTests
{
    private const string Entry = "/sets/site/things/lamp/versions/1.0.0";
    private const string Child = "/sets/site/things/bulb/versions/1.0.0";
    private const string Context = "https://www.w3.org/2022/wot/td/v1.1";
    private const string Channel = "/publications/site/channels/current";
    private const string Line = "urn:example:line";

    [Test]
    [Arguments("semver")]
    [Arguments("long-floor")]
    [Arguments("incremental")]
    [Arguments("wrong-line")]
    [Arguments("above-floor")]
    [Arguments("missing-line")]
    [Arguments("number")]
    [Arguments("null")]
    public async Task DecodedDependencyKeepsTheStringFloorAndAppliesTheTrustedProfile(string scenario)
    {
        var increment = scenario is not ("semver" or "long-floor");
        var version = increment ? "100000000000000000001" : "1.2.0";
        var resource = new WotVersionResource("urn:model", WotReferenceTargetKind.ThingModel, version, false,
            [new(version, "sha256:fixture", "origin", version) { CompatibilityLine = increment ? Line : null }])
        {
            Profile = increment ? WotVersionProfile.Incremental : WotVersionProfile.SemVer
        };
        var floor = scenario switch
        {
            "long-floor" => "1.2.0-" + new string('x', 128),
            "above-floor" => "100000000000000000002",
            _ => increment ? "100000000000000000000" : "1.1.0"
        };
        var selectors = OpcUaWotRefresh.EncodeDependencySelectors(floor,
            !increment || scenario == "missing-line" ? null : scenario == "wrong-line" ? "urn:example:other" : Line);
        await Assert.That(selectors.Value.GetProperty("RequiredVersion").GetString()).IsEqualTo(floor);
        await Assert.That(selectors.Value.TryGetProperty("RequiredCompatibilityLine", out _))
            .IsEqualTo(increment && scenario != "missing-line");
        var fields = JsonNode.Parse(selectors.Value.GetRawText())!.AsObject();
        if (scenario == "number") { fields["RequiredVersion"] = 1; }
        if (scenario == "null") { fields["RequiredCompatibilityLine"] = null; }
        var dependency = new OpcUaJsonValue(RegistryJson.Parse(fields.ToJsonString()).RootElement,
            BuiltInType.ExtensionObject, "WoTDependencyDataType");
        WotResolvedVersion Select() => OpcUaWotRefresh.ResolveDependency(dependency, resource, WotReferenceOperator.ThingModel);
        if (scenario is "wrong-line" or "missing-line" or "above-floor")
        {
            var failure = await Assert.That(Select).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo(scenario == "missing-line" ? "compatibility-required" : "unsatisfied");
        }
        else if (scenario is "number" or "null")
        {
            var failure = await Assert.That(Select).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        else
        {
            var selection = Select();
            await Assert.That(selection.VersionId).IsEqualTo(version);
            await Assert.That(selection.Profile).IsEqualTo(resource.Profile);
            await Assert.That(selection.CompatibilityLine).IsEqualTo(increment ? Line : null);
        }
    }

    [Test]
    [Arguments("channel")]
    [Arguments("pin")]
    [Arguments("mismatch")]
    [Arguments("missing-closure")]
    [Arguments("missing-content")]
    [Arguments("missing-binding")]
    [Arguments("missing-marker")]
    [Arguments("wrong-target")]
    [Arguments("unsupported-marker")]
    [Arguments("unsupported-binding")]
    [Arguments("corrupt-content")]
    [Arguments("denied")]
    [Arguments("live")]
    public async Task RefreshUsesExactlyOneSelectionWithoutFallback(string scenario)
    {
        var store = new Store(scenario);
        var contexts = new Dictionary<Uri, FederationDocument>
        {
            [new(Context)] = new("""
                {"@context":{"td":"https://www.w3.org/2019/wot/td#","h":"https://www.w3.org/2019/wot/hypermedia#",
                 "links":"td:hasLink","href":{"@id":"h:hasTarget","@type":"@id"},"rel":"h:hasRelationType"}}
                """u8)
        };
        var validator = WotPublicationGraphValidator.ForBoundSources((opened, budget, token) =>
            WotPublicationGraphInputs.FromSnapshotAsync(opened, [Entry], contexts, budget: budget, cancellationToken: token));
        var reader = new PublicationReadClient((_, _) => ValueTask.FromResult<IPublicationReadBinding>(store),
            extensionValidators: validator.ProfileValidators);
        var body = new JsonObject();
        var pinned = scenario is "pin" or "mismatch";
        var uri = pinned ? "urn:example:pinned" : "urn:example:channel";
        if (scenario != "live")
        {
            var context = new JsonObject { ["Uri"] = uri };
            if (pinned) { context["ManifestDigest"] = scenario == "mismatch" ? "sha256:" + new string('0', 64) : store.Head.Digest; }
            body["PublicationContext"] = context;
        }
        var options = new OpcUaJsonValue(RegistryJson.Parse(body.ToJsonString()).RootElement,
            BuiltInType.ExtensionObject, "WoTRefreshOptionsDataType");
        var liveCalls = 0;
        var manifestCalls = 0;
        var channelCalls = 0;
        if (scenario == "missing-content") { store.RemoveDocument(); }
        ValueTask<OpcUaWotRefreshResult> Refresh() => OpcUaWotRefresh.RefreshAsync(options, _ =>
        {
            liveCalls++;
            return ValueTask.FromResult(new WotCapturedDependencyGraph([], [], [], contexts));
        }, (location, token) =>
        {
            channelCalls++;
            if (location.OriginalString != uri) { throw new InvalidOperationException("Changed URI."); }
            if (scenario == "denied") { throw new FederationException(FederationErrorCode.PolicyDenied, "Fixture denial."); }
            if (scenario == "unsupported-binding") { throw new PublicationException("unsupported_binding", "", "Unavailable binding."); }
            return reader.OpenChannelAsync(store.Access, Channel, token);
        }, (location, digest, token) =>
        {
            manifestCalls++;
            if (location.OriginalString != uri || digest != body["PublicationContext"]!["ManifestDigest"]!.GetValue<string>())
            {
                throw new InvalidOperationException("Changed manifest selection.");
            }
            return reader.OpenSnapshotAsync(store.Head, token);
        }, [Entry], contexts);

        if (scenario is "channel" or "pin" or "live")
        {
            var result = await Refresh();
            await Assert.That(result.Summary.DataTypeName).IsEqualTo("WoTRefreshSummaryDataType");
            var hasDigest = result.Summary.Value.TryGetProperty("ManifestDigest", out var digest);
            await Assert.That(hasDigest).IsEqualTo(scenario != "live");
            if (hasDigest)
            {
                await Assert.That(digest.GetString()).IsEqualTo(store.Head.Digest);
                await Assert.That(result.Graph.Entries.Single().VersionXid).IsEqualTo(Entry);
                await Assert.That(result.Graph.Entries.Single().Document.Version.WotId).IsEqualTo("urn:lamp");
                await Assert.That(result.Graph.Edges.Single().Target.VersionXid).IsEqualTo(Child);
            }
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await Refresh());
            if (scenario == "denied") { await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied); }
            else if (scenario == "corrupt-content")
            {
                await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
                await Assert.That((failure.InnerException as PublicationException)?.Code).IsEqualTo("digest_mismatch");
            }
            else { await Assert.That(failure!.Diagnostic).IsEqualTo("closure-incomplete"); }
        }
        await Assert.That(liveCalls).IsEqualTo(scenario == "live" ? 1 : 0);
        await Assert.That(manifestCalls).IsEqualTo(pinned ? 1 : 0);
        await Assert.That(channelCalls).IsEqualTo(!pinned && scenario != "live" ? 1 : 0);
        await Assert.That(store.ChannelReads).IsEqualTo(!pinned && scenario is not ("live" or "denied" or "unsupported-binding") ? 1 : 0);
    }

    private sealed class Store : IPublicationReadBinding
    {
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
        public PublicationRegistryAccess Access { get; } = new("http", "https://storage.example", new Dictionary<string, string>());
        internal PublicationByteDescriptor Head { get; }
        internal int ChannelReads { get; private set; }

        internal Store(string scenario)
        {
            var captured = JsonNode.Parse("""
                {"registryid":"site","specversion":"1.0-rc4","wotversionprofile":"semver","xid":"/","self":"#",
                 "epoch":1,"createdat":"2026-01-01T00:00:00Z","modifiedat":"2026-01-01T00:00:00Z",
                 "modelsource":{"attributes":{"wotversionprofile":{"type":"string","required":true,"readonly":true,
                  "strict":true,"enum":["semver"],"default":"semver"}},"groups":{"sets":{"singular":"set","resources":{
                  "things":{"singular":"thingdescription","versionmode":"semver","singleversionroot":true,"attributes":{"wotid":"uri"}}}}}},
                 "capabilities":{"available":{"entities":{"mutable":false},"model":{"mutable":false},"capabilities":{"mutable":false}},
                   "federation":{"resolution":"producer"}},"setscount":1,"setsurl":"#/sets",
                 "sets":{"site":{"setid":"site","xid":"/sets/site","self":"#/sets/site","epoch":1,
                  "createdat":"2026-01-01T00:00:00Z","modifiedat":"2026-01-01T00:00:00Z",
                  "thingscount":2,"thingsurl":"#/sets/site/things","things":{"lamp":{
                   "thingdescriptionid":"lamp","xid":"/sets/site/things/lamp","self":"#/sets/site/things/lamp",
                   "metaurl":"#/sets/site/things/lamp/meta","meta":{"thingdescriptionid":"lamp",
                    "xid":"/sets/site/things/lamp/meta","self":"#/sets/site/things/lamp/meta","epoch":1,
                    "createdat":"2026-01-01T00:00:00Z","modifiedat":"2026-01-01T00:00:00Z","readonly":false,
                    "defaultversionid":"1.0.0","defaultversionsticky":true,"defaultversionurl":"#/sets/site/things/lamp/versions/1.0.0"},
                   "versionscount":1,"versionsurl":"#/sets/site/things/lamp/versions","versions":{"1.0.0":{
                    "thingdescriptionid":"lamp","versionid":"1.0.0","xid":"/sets/site/things/lamp/versions/1.0.0",
                    "self":"#/sets/site/things/lamp/versions/1.0.0","wotid":"urn:lamp","isdefault":true,
                    "ancestorid":"1.0.0","epoch":1,"createdat":"2026-01-01T00:00:00Z","modifiedat":"2026-01-01T00:00:00Z"}}}}}}}
                """)!;
            var things = captured["sets"]!["site"]!["things"]!;
            things["bulb"] = JsonNode.Parse(things["lamp"]!.ToJsonString().Replace("lamp", "bulb", StringComparison.Ordinal));
            var registry = Object("registry", captured.ToJsonString());
            var document = Object("td", """
                {"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:lamp","version":{"instance":"1.0.0"},
                 "links":[{"rel":"td:subthing","href":"https://original.example/bulb.json"}],
                 "title":"Lamp","security":"none","securityDefinitions":{"none":{"scheme":"nosec"}}}
                """);
            var child = Object("bulb", scenario == "missing-marker" ? """{"id":"urn:bulb","version":{"instance":"1.0.0"}}""" : """
                {"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:bulb","version":{"instance":"1.0.0"},
                 "title":"Bulb","security":"none","securityDefinitions":{"none":{"scheme":"nosec"}}}
                """);
            var manifest = new JsonObject
            {
                ["format"] = "xregistry-publication/1", ["scope"] = "urn:site", ["capture"] = "assembled",
                ["completeness"] = "linked", ["registry"] = registry,
                ["documents"] = new JsonArray(new JsonObject
                {
                    ["viewVersion"] = Entry, ["originRegistry"] = "urn:site", ["originVersion"] = Entry,
                    ["base"] = "https://original.example/lamp.json", ["content"] = document
                }, new JsonObject
                {
                    ["viewVersion"] = Child, ["originRegistry"] = "urn:site", ["originVersion"] = Child,
                    ["base"] = "https://original.example/bulb.json", ["content"] = child
                })
            };
            if (scenario != "missing-closure")
            {
                var bindings = scenario == "missing-binding" ? "[]" : $$"""
                    [{"source":"{{Entry}}","pointer":"/links/0","operator":"td:subthing",
                      "href":"https://original.example/bulb.json","target":"{{(scenario == "wrong-target" ? Entry : Child)}}"}]
                    """;
                var format = scenario == "unsupported-marker" ? "wot-publication-closure/2" : WotPublicationClosure.Format;
                manifest["requiredExtensions"] = new JsonArray(WotPublicationClosure.ExtensionUri, WotPublicationClosure.DocumentIdentitiesUri);
                manifest["extensions"] = new JsonObject
                {
                    [WotPublicationClosure.ExtensionUri] = Object("closure",
                        $$"""{"format":"{{format}}","entries":["{{Entry}}"],"bindings":{{bindings}} }"""),
                    [WotPublicationClosure.DocumentIdentitiesUri] = Object("identities",
                        $$"""{"format":"wot-publication-document-identities/1","identities":[{"uri":"https://original.example/bulb.json","version":"{{Child}}"}]}""")
                };
            }
            var bytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            var hash = Digest(bytes);
            var version = "/publications/site/snapshots/" + hash + "/versions/manifest";
            _objects.Add(version, bytes);
            Head = new(new(Access, version), "sha256:" + hash, bytes.Length);
            if (scenario == "corrupt-content") { _objects["/publications/site/objects/bulb/versions/fixed"][0] ^= 1; }
        }

        private JsonObject Object(string id, string json)
        {
            var version = "/publications/site/objects/" + id + "/versions/fixed";
            var bytes = Encoding.UTF8.GetBytes(json);
            _objects.Add(version, bytes);
            return new JsonObject
            {
                ["reference"] = new JsonObject
                {
                    ["registry"] = new JsonObject { ["binding"] = Access.Binding, ["endpoint"] = Access.Endpoint },
                    ["version"] = version
                },
                ["digest"] = "sha256:" + Digest(bytes), ["size"] = bytes.Length
            };
        }

        private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        internal void RemoveDocument() => _objects.Remove("/publications/site/objects/bulb/versions/fixed");

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default)
        {
            if (channelResource != Channel) { throw new InvalidOperationException("Wrong channel."); }
            ChannelReads++;
            return ValueTask.FromResult(new PublicationChannelMetadata("urn:site", Head, 0));
        }

        public ValueTask<Stream> OpenVersionDocumentAsync(string version, CancellationToken cancellationToken = default) =>
            _objects.TryGetValue(version, out var bytes) ? ValueTask.FromResult<Stream>(new MemoryStream(bytes, false)) :
                throw new PublicationException("object_not_found", "", "Missing retained object.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
