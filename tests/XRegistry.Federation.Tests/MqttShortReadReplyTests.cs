// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class MqttShortReadReplyTests
{
    private const string Version = "/gs/g/rs/r/versions/1";
    private const string Origin = """{"source":"broker-local","selectedxid":"/gs/g/rs/r/versions/1","revision":null}""";

    [Test]
    [Arguments("result")]
    [Arguments("origin")]
    [Arguments("catalog")]
    [Arguments("value")]
    public async Task OnlyMetadataAcceptsExtraMembersAmongReadWrappers(string location)
    {
        var payload = JsonNode.Parse("""
            {"result":{"value":{"xid":"/gs/g/rs/r/versions/1"},
             "origin":{"source":"broker","selectedxid":"/gs/g/rs/r/versions/1","revision":null,
             "catalog":{"source":"public","selectedxid":"/categories/public/registries/schemas/versions/v1",
             "advertisement":{"binding":"http","endpoint":"https://target.example/"}}}}}
            """)!;
        var result = payload["result"]!;
        var target = location switch
        {
            "result" => result,
            "catalog" => result["origin"]!["catalog"]!,
            _ => result[location]!
        };
        target["vendor"] = 42;
        var request = new MqttShortReadRequest("entity", RegistryPath.Parse(Version), null, null);
        MqttShortReadReply Parse() => MqttShortReadReply.Parse(Encoding.UTF8.GetBytes(payload.ToJsonString()), request, new());
        if (location == "value")
        {
            await Assert.That(Parse().Result.GetProperty("value").GetProperty("vendor").GetInt32()).IsEqualTo(42);
            return;
        }
        var failure = await Assert.That(Parse).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments("model", """{"model":{"groups":false}}""")]
    [Arguments("model", """{"model":{},"modelsource":{"attributes":[]}}""")]
    [Arguments("capabilities", """{"shortself":null}""")]
    public async Task ShortReadsValidateTheContentsOfServiceObjects(string operation, string value)
    {
        var request = new MqttShortReadRequest(operation, RegistryPath.Parse("/"), null, null);
        var payload = Encoding.UTF8.GetBytes("""
            {"result":{"origin":{"source":"local","selectedxid":"/","revision":null},"value":
            """ + value + "}}");
        var failure = await Assert.That(() => MqttShortReadReply.Parse(payload, request, new())).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments("""{"flags":{"doc":true,"\u0064oc":false}}""")]
    [Arguments("""{"page":{"next":"one","\u006eext":"two"}}""")]
    [Arguments("""{"document":{"base64":"AA==","\u0062ase64":"AQ=="}}""")]
    [Arguments("""{"origin":{"source":"first","\u0073ource":"second"}}""")]
    [Arguments("""{"result":{"value":{},"\u0076alue":{}}}""")]
    [Arguments("""{"error":{"code":"not_found","\u0063ode":"other"}}""")]
    public async Task EscapedDuplicateNamesFailBeforeInterpretingRequestOrReplyWrappers(string wrapper)
    {
        var request = Encoding.UTF8.GetBytes("""{"operation":"document","target":"/gs/g/rs/r/versions/1","nested":""" + wrapper + "}");
        var invalid = await Assert.That(() => MqttShortReadRequest.Parse(request, new())).Throws<RegistryException>();
        await Assert.That(invalid!.Diagnostic.Code).IsEqualTo("invalid_package");
        await Assert.That((invalid.InnerException as RegistryException)?.Diagnostic.Code).IsEqualTo("duplicate_member");
        var read = new MqttShortReadRequest("document", RegistryPath.Parse(Version), null, null);
        var duplicate = await Assert.That(() => MqttShortReadReply.Parse(Encoding.UTF8.GetBytes(wrapper), read, new(), Resource(true)))
            .Throws<RegistryException>();
        await Assert.That(duplicate!.Diagnostic.Code).IsEqualTo("duplicate_member");
    }

    [Test]
    [Arguments("""{"base64":""}""", 0)]
    [Arguments("""{"base64":"AP8=","contenttype":"application/octet-stream"}""", 2)]
    public async Task DocumentBytesRequireAnApplicableModel(string value, int length)
    {
        var payload = EncodeResult(value);
        var request = new MqttShortReadRequest("document", RegistryPath.Parse(Version), null, null);
        await Assert.That(() => MqttShortReadReply.Parse(payload, request, new())).Throws<RegistryException>();

        var reply = MqttShortReadReply.Parse(payload, request, new(), Resource(true));
        await Assert.That(reply.Document!.Length).IsEqualTo((long)length);
        if (length > 0)
        {
            using var stream = reply.Document.OpenRead();
            await Assert.That(stream.ReadByte()).IsEqualTo(0);
            await Assert.That(stream.ReadByte()).IsEqualTo(255);
        }
    }

    [Test]
    [Arguments("""{"base64":"AP8=\n"}""")]
    [Arguments("""{"base64":"AP9="}""")]
    [Arguments("""{"base64":"AP8=","contenttype":null}""")]
    [Arguments("""{"base64":"AP8=","contenttype":"application/*"}""")]
    [Arguments("""{"base64":"AP8=","contenttype":"text/plain; charset"}""")]
    [Arguments("""{"base64":"AP8=","contenttype":"text/plain; charset=utf-8; CHARSET=utf-16"}""")]
    [Arguments("""{"url":"https://example.test/document"}""")]
    public async Task ByteResultsRejectNonCanonicalOrNonByteRepresentations(string value)
    {
        var request = new MqttShortReadRequest("document", RegistryPath.Parse(Version), null, null);
        var payload = EncodeResult(value);
        await Assert.That(() => MqttShortReadReply.Parse(payload, request, new(), Resource(true)))
            .Throws<RegistryException>();
    }

    [Test]
    [Arguments(Version, "\"opaque:Snapshot/V1\"", true)]
    [Arguments(Version, "null", true)]
    [Arguments(Version, "\"\"", false)]
    [Arguments(Version, "17", false)]
    [Arguments("/gs/g/rs/r/versions/%zz", "null", false)]
    public async Task OriginRequiresAValidXidAndAUsableOpaqueRevision(string xid, string revision, bool accepted)
    {
        var request = new MqttShortReadRequest("entity", RegistryPath.Parse(Version), null, null);
        var payload = Encoding.UTF8.GetBytes($$$$"""
            {"result":{"value":{"versionid":"1"},"origin":{"source":"local","selectedxid":"{{{{xid}}}}","revision":{{{{revision}}}}
            }}}
            """);
        if (accepted)
        {
            var reply = MqttShortReadReply.Parse(payload, request, new());
            await Assert.That(reply.Result.GetProperty("origin").GetProperty("revision").GetRawText()).IsEqualTo(revision);
        }
        else
        {
            var error = await Assert.That(() => MqttShortReadReply.Parse(payload, request, new())).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments("match", true)]
    [Arguments("missing", false)]
    [Arguments("unexpected", false)]
    [Arguments("wrong-version", false)]
    [Arguments("wrong-advertisement", false)]
    [Arguments("omitted-native-origin", true)]
    public async Task KnownCatalogEvidenceChecksReportedOriginsWithoutTrustingLabels(string scenario, bool accepted)
    {
        const string xid = "/categories/public/registries/schemas/versions/v1";
        var catalog = CatalogDescription.Parse(
            """{"federationprofiles":[{"binding":"http","endpoint":"https://target.example/"}]}"""u8.ToArray());
        var expected = MqttCatalogOriginExpectation.ForCatalog(xid, catalog.Select(new(["http"])));
        var origin = new JsonObject
        {
            ["source"] = "untrusted-label",
            ["selectedxid"] = Version,
            ["revision"] = null
        };
        if (scenario != "missing")
        {
            origin["catalog"] = new JsonObject
            {
                ["source"] = "different-untrusted-label",
                ["selectedxid"] = scenario == "wrong-version" ? xid[..^1] + "2" : xid[..^2] + "%761",
                ["advertisement"] = new JsonObject
                {
                    ["endpoint"] = scenario == "wrong-advertisement" ? "https://other.example/" : "https://target.example/",
                    ["binding"] = "http"
                }
            };
        }
        var result = new JsonObject();
        if (scenario != "omitted-native-origin")
        {
            result["memberorigins"] = new JsonObject { ["item"] = origin };
        }
        var actual = RegistryJson.Parse(result.ToJsonString()).RootElement;
        var checkedMembers = new List<string?>();
        void Validate() => MqttCatalogOriginExpectation.Validate(actual, RegistryPath.Parse("/gs/g/rs"),
            (_, member) =>
            {
                checkedMembers.Add(member);
                return scenario == "unexpected" ? MqttCatalogOriginExpectation.NoCatalog : expected;
            }, CancellationToken.None);
        if (accepted)
        {
            Validate();
        }
        else
        {
            var failure = await Assert.That(Validate).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        await Assert.That(checkedMembers.SequenceEqual(scenario == "omitted-native-origin" ? [] : ["item"])).IsTrue();
    }

    [Test]
    [Arguments("/source/team/items/alias/versions/other", true)]
    [Arguments("/source/team/items/alias", false)]
    public async Task MetadataOriginMustMatchTheEntityKindWithoutAssumingTheSameRegistryPath(string origin, bool valid)
    {
        var request = new MqttShortReadRequest("entity", RegistryPath.Parse(Version), null, null);
        var payload = Encoding.UTF8.GetBytes($$$$"""
            {"result":{"value":{"versionid":"1"},"origin":{"source":"broker-local","selectedxid":"{{{{origin}}}}","revision":null}}}
            """);
        if (valid)
        {
            var reply = MqttShortReadReply.Parse(payload, request, new());
            await Assert.That(reply.Result.GetProperty("origin").GetProperty("selectedxid").GetString()).IsEqualTo(origin);
        }
        else
        {
            var error = await Assert.That(() => MqttShortReadReply.Parse(payload, request, new())).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(error.Message).Contains("requested kind of entity");
        }
    }

    [Test]
    [Arguments("entity")]
    [Arguments("document")]
    public async Task ShortExactVersionMetadataCannotContradictTheRequestedVersion(string operation)
    {
        var request = new MqttShortReadRequest(operation, RegistryPath.Parse(Version), null, null);
        var schema = operation == "document" ? Resource(false) : null;
        var valid = MqttShortReadReply.Parse(EncodeResult("""{"xid":"/gs/g/rs/r/versions/%31","versionid":"1"}"""),
            request, new(), schema);
        await Assert.That(valid.Result.GetProperty("value").GetProperty("versionid").GetString()).IsEqualTo("1");
        var error = await Assert.That(() =>
            MqttShortReadReply.Parse(EncodeResult("""{"xid":"/gs/g/rs/r/versions/2","versionid":"1"}"""),
                request, new(), schema)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        await Assert.That(error.Message).Contains("different Version");
    }

    [Test]
    public async Task DocumentlessMetadataDoesNotTreatBase64ExtensionAsBytes()
    {
        var request = new MqttShortReadRequest("document", RegistryPath.Parse(Version), null, null);
        var reply = MqttShortReadReply.Parse(EncodeResult("""{"base64":"extension"}"""), request, new(), Resource(false));
        await Assert.That(reply.Document).IsNull();
        await Assert.That(reply.Result.GetProperty("value").GetProperty("base64").GetString()).IsEqualTo("extension");
    }

    [Test]
    public async Task CollectionOriginsMustMatchTheReturnedMemberKeys()
    {
        const string collectionOrigin = """{"source":"broker-local","selectedxid":"/gs/g/rs","revision":null}""";
        var request = new MqttShortReadRequest("collection", RegistryPath.Parse("/gs/g/rs"), null, null);
        var wrongKey = Encoding.UTF8.GetBytes(
            $$$"""{"result":{"value":{"r":{}},"origin":{{{collectionOrigin}}},"memberorigins":{"R":{{{Origin}}} } } }""");
        await Assert.That(() => MqttShortReadReply.Parse(wrongKey, request, new())).Throws<RegistryException>();
        const string member = """{"source":"broker-local","selectedxid":"/gs/g/rs/r","revision":null}""";
        var duplicate = Encoding.UTF8.GetBytes(
            $$$"""{"result":{"value":{"r":{},"R":{}},"origin":{{{collectionOrigin}}},"memberorigins":{"r":{{{member}}},"R":{{{member}}} } } }""");
        await Assert.That(() => MqttShortReadReply.Parse(duplicate, request, new())).Throws<RegistryException>();
    }

    [Test]
    public async Task SelectedCollectionRequiresOneMemberAndTheRightOriginKinds()
    {
        const string collectionOrigin = """{"source":"broker-local","selectedxid":"/gs/g/rs","revision":null}""";
        const string memberOrigin = """{"source":"broker-local","selectedxid":"/gs/g/rs/r","revision":null}""";
        var request = new MqttShortReadRequest("collection", RegistryPath.Parse("/gs/g/rs"), "area", "west");
        var valid = Encoding.UTF8.GetBytes(
            $$$"""{"result":{"value":{"r":{}},"origin":{{{collectionOrigin}}},"memberorigins":{"r":{{{memberOrigin}}} } } }""");
        var reply = MqttShortReadReply.Parse(valid, request, new());
        await Assert.That(reply.Result.GetProperty("value").TryGetProperty("r", out _)).IsTrue();

        var wrongKind = Encoding.UTF8.GetBytes(
            $$$"""{"result":{"value":{"r":{}},"origin":{{{collectionOrigin}}},"memberorigins":{"r":{{{Origin}}} } } }""");
        var empty = Encoding.UTF8.GetBytes(
            $$$"""{"result":{"value":{},"origin":{{{collectionOrigin}}},"memberorigins":{} } }""");
        await Assert.That(() => MqttShortReadReply.Parse(wrongKind, request, new())).Throws<RegistryException>();
        await Assert.That(() => MqttShortReadReply.Parse(empty, request, new())).Throws<RegistryException>();
    }

    [Test]
    [Arguments(false, "/gs/g/rs/r", true)]
    [Arguments(true, "/gs/g/rs/r", true)]
    [Arguments(false, "/gs/other/rs/r", false)]
    [Arguments(true, "/gs/g/rs/other", false)]
    public async Task ShortReplyChecksExposedMetadataIdentitySeparatelyFromOrigin(bool collection, string xid, bool accepted)
    {
        const string memberOrigin = """{"source":"remote","selectedxid":"/gs/source/rs/upstream","revision":null}""";
        const string collectionOrigin = """{"source":"view","selectedxid":"/gs/g/rs","revision":null}""";
        var target = collection ? "/gs/g/rs" : "/gs/g/rs/r";
        var request = new MqttShortReadRequest(collection ? "collection" : "entity", RegistryPath.Parse(target), null, null);
        var payload = Encoding.UTF8.GetBytes(collection
            ? $$$"""{"result":{"value":{"r":{"xid":"{{{xid}}}"}},"origin":{{{collectionOrigin}}},"memberorigins":{"r":{{{memberOrigin}}} } } }"""
            : $$$"""{"result":{"value":{"xid":"{{{xid}}}"},"origin":{{{memberOrigin}}} } }""");

        if (accepted)
        {
            var result = MqttShortReadReply.Parse(payload, request, new()).Result;
            var origin = collection ? result.GetProperty("memberorigins").GetProperty("r") : result.GetProperty("origin");
            await Assert.That(origin.GetProperty("selectedxid").GetString()).IsEqualTo("/gs/source/rs/upstream");
        }
        else
        {
            var error = await Assert.That(() => MqttShortReadReply.Parse(payload, request, new())).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    private static byte[] EncodeResult(string value) =>
        Encoding.UTF8.GetBytes($$"""{"result":{"value":{{value}},"origin":{{Origin}}} }""");

    private static RegistryResourceDefinition Resource(bool hasDocument) =>
        RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":""" +
            (hasDocument ? "true" : "false") + "}}}}}")).Groups["gs"].Resources["rs"];
}
