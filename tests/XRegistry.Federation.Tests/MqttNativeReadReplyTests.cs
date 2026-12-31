// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class MqttNativeReadReplyTests
{
    [Test]
    [Arguments("404")]
    [Arguments("404 Not Found")]
    public async Task HttpStatusIsNotAnMqttErrorName(string status)
    {
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/"}"""u8, new());
        var failure = await Assert.That(() => Read(request, "{\"error\":{\"code\":\"" + status + "\"}}"))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments("""{"type":"relative"}""")]
    [Arguments("""{"type":"https://example.test/bad%"}""")]
    [Arguments("""{"title":""}""")]
    [Arguments("""{"source":""}""")]
    [Arguments("""{"subject":42}""")]
    [Arguments("""{"detail":false}""")]
    [Arguments("""{"message":null}""")]
    [Arguments("""{"txid":null}""")]
    [Arguments("""{"args":[]}""")]
    [Arguments("""{"args":{"subject":"/"}}""")]
    [Arguments("""{"args":{"bad-key":"value"}}""")]
    [Arguments("""{"args":{"name":null}}""")]
    [Arguments("""{"args":{"name":42}}""")]
    public async Task ProjectedCoreErrorFieldsAreCheckedOnBothReadPaths(string fields)
    {
        var payload = Encoding.UTF8.GetBytes("""{"error":{"code":"not_found",""" + fields[1..] + "}");
        var native = MqttNativeRequest.Parse("""{"operation":"read","target":"/"}"""u8, new());
        var read = new MqttShortReadRequest("entity", RegistryPath.Parse("/"), null, null);
        var first = await Assert.That(() => MqttNativeReadReply.Parse(payload, native, new())).Throws<RegistryException>();
        var second = await Assert.That(() => MqttShortReadReply.Parse(payload, read, new())).Throws<RegistryException>();
        await Assert.That(first!.Diagnostic.Code).IsEqualTo("invalid_package");
        await Assert.That(second!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    public async Task ProjectedErrorsRetainExtensionsAndAllowAbbreviatedDiagnostics()
    {
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/"}"""u8, new());
        var error = Read(request, """
            {"error":{"code":"vendor_missing","type":"urn:vendor:error#missing","title":"Missing pump",
             "args":{"item_1":"pump"},"source":"catalog","subject":"/gs/g","detail":"","message":"",
             "vendor":{"retry":false}}}
            """).Error;
        await Assert.That(error.GetProperty("args").GetProperty("item_1").GetString()).IsEqualTo("pump");
        await Assert.That(error.GetProperty("vendor").GetProperty("retry").GetBoolean()).IsFalse();
        await Assert.That(Read(request, """{"error":{"code":"not_found"}}""").Error.EnumerateObject().Single()
            .Value.GetString()).IsEqualTo("not_found");
    }

    [Test]
    [Arguments("model", """{"groups":[]}""")]
    [Arguments("modelsource", """{"attributes":{"name":1}}""")]
    [Arguments("modelsource", """{"attributes":{"custom":"unknown"}}""")]
    [Arguments("modelsource", """{"attributes":{"custom":"map"}}""")]
    [Arguments("capabilities", """{"pagination":"true"}""")]
    [Arguments("capabilities", """{"pagination":true}""")]
    [Arguments("capabilities", """{"pagination":true,"flags":["doc"]}""")]
    [Arguments("capabilities", """{"available":{"model":{"mutable":1}}}""")]
    [Arguments("capabilities", """{"flags":["filter",false]}""")]
    [Arguments("capabilities", """{"compatibilities":{"JsonSchema":true}}""")]
    [Arguments("capabilitiesoffered", """{"flags":["filter"]}""")]
    [Arguments("discovery", """{}""")]
    [Arguments("discovery", """{"registries":"https://example.test"}""")]
    [Arguments("discovery", """{"registries":["https://example.test",null]}""")]
    [Arguments("discovery", """{"registries":["/relative"]}""")]
    [Arguments("discovery", """{"registries":["https://user@example.test"]}""")]
    [Arguments("export", """{}""")]
    public async Task KnownServiceShapesAreCheckedWithoutInterpretingExtensions(string surface, string value)
    {
        var request = MqttNativeRequest.Parse(Encoding.UTF8.GetBytes(
            $$"""{"operation":"read","target":"/","surface":"{{surface}}"}"""), new());
        var payload = "{\"result\":{\"value\":" + value + "}}";
        var failure = await Assert.That(() => Read(request, payload)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
        if (surface is "capabilities" or "modelsource")
        {
            var mutation = await Assert.That(() => MqttNativeMutationReply.ParseServiceMutation(
                Encoding.UTF8.GetBytes(payload), surface, new())).Throws<RegistryException>();
            await Assert.That(mutation!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    public async Task DiscoveryRetainsDuplicateAbsoluteLocationsWithoutDereferencingThem()
    {
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/","surface":"discovery"}"""u8, new());
        var reply = Read(request, """
            {"result":{"value":{"registries":["mqtts://broker.example/read/","https://example.test","https://example.test"],"vendor":42}}}
            """);
        var value = reply.Result.GetProperty("value");
        await Assert.That(value.GetProperty("registries").GetArrayLength()).IsEqualTo(3);
        await Assert.That(value.GetProperty("vendor").GetInt32()).IsEqualTo(42);
        await Assert.That(Read(request, """{"result":{"value":{"registries":[]}}}""").Result
            .GetProperty("value").GetProperty("registries").GetArrayLength()).IsZero();
    }

    [Test]
    [Arguments("self", "\"https://registry.example/\"")]
    [Arguments("xid", "\"/gs/g\"")]
    [Arguments("registryid", "\"\"")]
    [Arguments("createdat", "\"invalid\"")]
    [Arguments("epoch", "-1")]
    [Arguments("modelsource", null)]
    [Arguments("capabilities", null)]
    [Arguments("capabilities", """{"flags":[false]}""")]
    public async Task ExportChecksDocumentIdentityAndDefaultConfiguration(string field, string? replacement)
    {
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/","surface":"export"}"""u8, new());
        var value = JsonNode.Parse("""
            {"registryid":"r","specversion":"1.0-rc4","xid":"/","self":"#","epoch":1,
             "createdat":"2026-01-01T00:00:00Z","modifiedat":"2026-01-01T00:00:00Z",
             "modelsource":{"attributes":{"site":"string"}},"capabilities":{},"site":"west"}
            """)!.AsObject();
        var envelope = new JsonObject { ["result"] = new JsonObject { ["value"] = value } };
        await Assert.That(Read(request, envelope.ToJsonString()).Result.GetProperty("value").GetProperty("site").GetString())
            .IsEqualTo("west");
        if (replacement is null) { value.Remove(field); }
        else { value[field] = JsonNode.Parse(replacement); }
        var failure = await Assert.That(() => Read(request, envelope.ToJsonString())).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    public async Task CollectionsOnlyExportDoesNotRequireConfigurationOrRegistryMetadata()
    {
        var request = MqttNativeRequest.Parse("""
            {"operation":"read","target":"/","surface":"export","flags":{"collections":true}}
            """u8, new());
        var result = Read(request, """{"result":{"value":{"gs":{}}}}""");
        await Assert.That(result.Result.GetProperty("value").GetProperty("gs").EnumerateObject()).IsEmpty();
        var failure = await Assert.That(() => Read(request, """{"result":{"value":{"gs":{},"epoch":1}}}"""))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    public async Task EnabledAndOfferedCapabilitiesUseDifferentRepresentations()
    {
        var read = MqttNativeRequest.Parse("""{"operation":"read","target":"/","surface":"capabilities"}"""u8, new());
        var offered = MqttNativeRequest.Parse("""{"operation":"read","target":"/","surface":"capabilitiesoffered"}"""u8, new());
        var enabled = Read(read, """{"result":{"value":{"flags":["filter"],"vendor":17}}}""");
        await Assert.That(enabled.Result.GetProperty("value").GetProperty("vendor").GetInt32()).IsEqualTo(17);
        var definitions = Read(offered, """{"result":{"value":{"flags":{"type":"array","item":{"type":"string"}}}}}""");
        await Assert.That(definitions.Result.GetProperty("value").GetProperty("flags").GetProperty("type").GetString())
            .IsEqualTo("array");
    }

    [Test]
    [Arguments("relative")]
    [Arguments("urn:example:view#fragment")]
    [Arguments("")]
    public async Task OriginIdentityMustBeAbsoluteAndFragmentFreeEvenWithoutAnExpectation(string identity)
    {
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/"}"""u8, new());
        var failure = await Assert.That(() => Read(request, $$$"""
            {"result":{"value":{},"origin":{"source":"view","selectedxid":"/","revision":null,"registryuri":"{{{identity}}}"} } }
            """)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments("urn:example:Registry", true)]
    [Arguments("urn:example:registry", false)]
    [Arguments(null, false)]
    public async Task MemberOriginChecksTheReportedRegistryIdentityExactly(string? identity, bool matches)
    {
        var result = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("value");
            writer.WriteStartObject("a");
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteStartObject("origin");
            writer.WriteString("registryuri", "urn:example:Registry");
            writer.WriteEndObject();
            writer.WriteStartObject("memberorigins");
            writer.WriteStartObject("a");
            if (identity is not null) { writer.WriteString("registryuri", identity); }
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
        void Check() => MqttCatalogOriginExpectation.ValidateIdentities(result.RootElement, RegistryPath.Parse("/gs"),
            (_, _) => "urn:example:Registry", true, default);
        if (matches) { await Assert.That(Check).ThrowsNothing(); }
        else
        {
            var failure = await Assert.That(Check).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
    }

    [Test]
    [Arguments("TEXT/PLAIN; token=Ab; CHARSET=\"Utf-8\"", true)]
    [Arguments("text/plain; charset=UTF-8; token=ab", false)]
    [Arguments("application/json", false)]
    public async Task NativeDocumentReplyRequiresConsistentMediaTypes(string metadataType, bool valid)
    {
        var payload = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WriteStartObject("value");
            writer.WriteStartObject("document");
            writer.WriteString("base64", "");
            writer.WriteString("contenttype", "text/plain; charset=utf-8; token=Ab");
            writer.WriteEndObject();
            writer.WriteStartObject("metadata");
            writer.WriteString("contenttype", metadataType);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
        var bytes = Encoding.UTF8.GetBytes(payload.RootElement.GetRawText());
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs/g/rs/r/versions/v1","view":"document"}"""u8, new());
        if (valid)
        {
            var result = MqttNativeReadReply.Parse(bytes, request, new());
            await Assert.That(result.Document!.ContentType).IsEqualTo("text/plain; charset=utf-8; token=Ab");
        }
        else
        {
            var failure = await Assert.That(() => MqttNativeReadReply.Parse(bytes, request, new()))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    private const string Target = "/gs/g/rs/r/versions/v1";
    private const string Wrapper = """{"result":{"value":{"document":{"base64":"AP8="},"metadata":{"versionid":"v1"}}}}""";

    [Test]
    [Arguments("\"text/plain; profile=one\"", true)]
    [Arguments("\"text/plain; profile=one; PROFILE=two\"", true)]
    [Arguments("null", false)]
    public async Task NativeDocumentReplyUsesValidCoreMediaTypeWhenTheWrapperOmitsIt(string mediaType, bool valid)
    {
        var json = $$$"""
            {"result":{"value":{"document":{"base64":"AP8="},"metadata":{"contenttype":{{{mediaType}}} } } } }
            """;
        if (valid)
        {
            var document = Read(DocumentRequest(), json).Document!;
            await Assert.That(document.ContentType).IsEqualTo(RegistryJson.Parse(mediaType).RootElement.GetString());
            await Assert.That(Convert.ToHexString(document.CopyBytes())).IsEqualTo("00FF");
        }
        else
        {
            var error = await Assert.That(() => Read(DocumentRequest(), json)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(error.Message).Contains("contenttype must be a string");
        }
    }

    [Test]
    [Arguments("")]
    [Arguments("invalid")]
    [Arguments("text/*")]
    [Arguments("text/plain; charset")]
    [Arguments("text/plain; p=one; P=two")]
    public async Task SingleContentTypeIsAStringButRepeatedTypesMustParse(string contentType)
    {
        var document = new JsonObject { ["base64"] = "AQ==", ["contenttype"] = contentType };
        var metadata = new JsonObject();
        var wrapper = new JsonObject
        {
            ["result"] = new JsonObject { ["value"] = new JsonObject { ["document"] = document, ["metadata"] = metadata } }
        };
        await Assert.That(Read(DocumentRequest(), wrapper.ToJsonString()).Document!.ContentType).IsEqualTo(contentType);
        metadata["contenttype"] = contentType;
        var failure = await Assert.That(() => Read(DocumentRequest(), wrapper.ToJsonString())).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NativeDocumentReplyAcceptsExactBytesWithoutInferringAModel(bool modelKnown)
    {
        var request = DocumentRequest();
        var reply = Read(request, Wrapper, modelKnown ? request.ResolveAddress(Model(hasDocument: true)) : null);
        await Assert.That(Convert.ToHexString(reply.Document!.CopyBytes())).IsEqualTo("00FF");
        await Assert.That(reply.Result.GetProperty("value").GetProperty("metadata").GetProperty("versionid").GetString())
            .IsEqualTo("v1");
    }

    [Test]
    [Arguments("""{"versionid":"v1","xid":"/gs/g/rs/r/versions/%761"}""", true)]
    [Arguments("""{"versionid":"V1"}""", false)]
    [Arguments("""{"xid":"/gs/g/rs/other/versions/v1"}""", false)]
    [Arguments("""{"xid":"/gs/g/rs/r/versions/v1$details"}""", false)]
    [Arguments("""{"xid":null}""", false)]
    public async Task NativeExactDocumentRejectsContradictoryVersionMetadata(string metadata, bool valid)
    {
        var json = $$$$"""
            {"result":{"value":{"document":{"base64":"AP8="},"metadata":{{{{metadata}}}}
            }}}
            """;
        if (valid)
        {
            await Assert.That(Convert.ToHexString(Read(DocumentRequest(), json).Document!.CopyBytes())).IsEqualTo("00FF");
        }
        else
        {
            var error = await Assert.That(() => Read(DocumentRequest(), json)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(error.Message).Contains("Version");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NativeExactVersionRejectsContradictoryDirectMetadata(bool documentView)
    {
        var request = documentView ? DocumentRequest() :
            MqttNativeRequest.Parse("""{"operation":"read","target":"/gs/g/rs/r/versions/v1"}"""u8, new());
        var valid = Read(request, """{"result":{"value":{"versionid":"v1","xid":"/gs/g/rs/r/versions/%761"}}}""");
        await Assert.That(valid.Result.GetProperty("value").GetProperty("versionid").GetString()).IsEqualTo("v1");

        var error = await Assert.That(() =>
            Read(request, """{"result":{"value":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v2"}}}"""))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        await Assert.That(error.Message).Contains("different Version");
    }

    [Test]
    public async Task NativeDocumentUrlIsNotFetchedAndDoesNotProduceBytes()
    {
        var reply = Read(DocumentRequest(), """
            {"result":{"value":{"document":{"url":"https://external.example.test/%7edata"},"metadata":{"name":"external"}}}}
            """);
        await Assert.That(reply.Document).IsNull();
        await Assert.That(reply.Result.GetProperty("value").GetProperty("document").GetProperty("url").GetString())
            .IsEqualTo("https://external.example.test/%7edata");
    }

    [Test]
    [Arguments("/gs/g/rs/r", "/source/g/rs/r/versions/v2", true)]
    [Arguments("/gs/g/rs/r", "/source/g/rs/r", false)]
    [Arguments(Target, "/source/g/rs/r/versions/v1", true)]
    [Arguments(Target, "/source/g/rs/r/versions/v2", false)]
    public async Task NativeByteReplyOriginIdentifiesTheSelectedVersion(string target, string origin, bool valid)
    {
        var request = MqttNativeRequest.Parse(
            Encoding.UTF8.GetBytes($$"""{"operation":"read","target":"{{target}}","view":"document"}"""), new());
        var json = $$$$"""
            {"result":{"value":{"document":{"base64":""},"metadata":{}},"origin":{"source":"supplier","selectedxid":"{{{{origin}}}}","revision":null}}}
            """;
        if (valid)
        {
            await Assert.That(Read(request, json).Document).IsNotNull();
        }
        else
        {
            var error = await Assert.That(() => Read(request, json)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments("""{"result":{"value":{"document":{"base64":"","url":"https://example.test/a"},"metadata":{}}}}""")]
    [Arguments("""{"result":{"value":{"document":{"base64":"AP9="},"metadata":{}}}}""")]
    [Arguments("""{"result":{"value":{"document":{"base64":"","contenttype":null},"metadata":{}}}}""")]
    [Arguments("""{"result":{"value":{"document":{"base64":"","contenttype":false},"metadata":{}}}}""")]
    [Arguments("""{"result":{"value":{"document":{"url":" https://external.example.test/data "},"metadata":{}}}}""")]
    [Arguments("""{"result":{"value":{"document":{"url":"https://external.example.test/%zz"},"metadata":{}}}}""")]
    [Arguments("""{"result":{"value":{"document":{"url":"/relative/data"},"metadata":{}}}}""")]
    [Arguments("""{"result":{"value":{"document":{"base64":"","unknown":true},"metadata":{}}}}""")]
    [Arguments("""{"result":{"value":{"document":{"base64":""},"metadata":{},"unknown":true}}}""")]
    [Arguments("""{"result":{"value":{"document":{"base64":""},"metadata":{"rbase64":""}}}}""")]
    [Arguments("""{"result":{"value":{"name":"no document"}}}""")]
    [Arguments("""{"result":{"value":{},"location":"mqtts://broker.example.test/a/"}}""")]
    public async Task InvalidNativeWrappersAndReadNavigationAreRejected(string json)
    {
        var request = DocumentRequest();
        var error = await Assert.That(() => Read(request, json, request.ResolveAddress(Model(hasDocument: true))))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    public async Task KnownNavigationUsesTheConfiguredBaseEvenWhenItEndsInDocument()
    {
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs/g/rs/r"}"""u8, new())
            with { TopicBase = "base/document" };
        var address = request.ResolveAddress(Model(true));
        var reply = Read(request, """
            {"result":{"value":{"self":"mqtts://broker.example/base/document/read/gs/g/rs/r",
              "documenturl":"mqtts://broker.example/base/document/document/read/gs/g/rs/r"}}}
            """, address);
        await Assert.That(reply.Result.GetProperty("value").GetProperty("self").GetString())
            .IsEqualTo("mqtts://broker.example/base/document/read/gs/g/rs/r");
        var failure = await Assert.That(() => Read(request, """
            {"result":{"value":{"self":"mqtts://broker.example/base/document/other/read/gs/g/rs/r"}}}
            """, address)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments("/gs/g", """{"gid":"G"}""", false)]
    [Arguments("/gs/g/rs/r", """{"rid":"R"}""", false)]
    [Arguments("/gs/g/rs/r/meta", """{"rid":null}""", false)]
    [Arguments(Target, """{"rid":"r","rbase64":"bnVsbA=="}""", true)]
    [Arguments(Target, """{"rid":"other","versionid":"v1"}""", false)]
    [Arguments(Target, """{"self":"mqtts://broker.example/base/read/gs/g/rs/r/versions/v2"}""", false)]
    [Arguments(Target, """{"self":"#"}""", false)]
    [Arguments(Target, """{"self":"mqtts://broker.example/base/document/read/gs/g/rs/r/versions/v1"}""", false)]
    [Arguments(Target, """{"self":"mqtts://broker.example/base/read/gs/g/rs/r/versions/v1"}""", true)]
    [Arguments(Target, """{"documenturl":"mqtts://broker.example/base/read/gs/g/rs/r/versions/v1"}""", false)]
    [Arguments(Target, """{"documenturl":"mqtts://broker.example/base/document/read/gs/g/rs/r/versions/v1"}""", true)]
    [Arguments(Target, """{"rbase64":"AB=="}""", false)]
    [Arguments(Target, """{"r":null}""", false)]
    [Arguments(Target, """{"r":{},"rbase64":""}""", false)]
    [Arguments(Target, """{"rurl":"https://example.test/a","documenturl":"https://example.test/b"}""", false)]
    [Arguments(Target, """{"rurl":"https://example.test/a","documenturl":"https://example.test/a"}""", true)]
    public async Task KnownMetadataMatchesTheModelDefinedEntityAndDocumentFields(string target, string metadata, bool valid)
    {
        var request = MqttNativeRequest.Parse(Encoding.UTF8.GetBytes($$"""{"operation":"read","target":"{{target}}"}"""), new());
        var json = """{"result":{"value":""" + metadata + "}}";
        var address = request.ResolveAddress(Model(true));
        if (valid)
        {
            await Assert.That(Read(request, json, address).Result.GetProperty("value").GetRawText()).IsEqualTo(metadata);
        }
        else
        {
            var error = await Assert.That(() => Read(request, json, address)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments(true, """{"rid":"r","r":{"k":1}}""", false)]
    [Arguments(true, """{"rid":"r","rbase64":""}""", true)]
    [Arguments(true, """{"rid":"r","documenturl":"https://example.test/a"}""", false)]
    [Arguments(false, """{"rid":"r","documenturl":"https://example.test/a"}""", false)]
    [Arguments(false, """{"rid":"r","rbase64":"ordinary extension"}""", true)]
    [Arguments(false, """{"rid":"other"}""", false)]
    public async Task KnownCollectionChecksEachReturnedMemberWithoutInterpretingUnrelatedExtensions(
        bool hasDocument, string metadata, bool valid)
    {
        var request = MqttNativeRequest.Parse(
            """{"operation":"read","target":"/gs/g/rs","flags":{"binary":true,"doc":true}}"""u8, new());
        var bytes = Encoding.UTF8.GetBytes("""{"result":{"value":{"r":""" + metadata + "}}}");
        MqttNativeCollectionReply Parse() => MqttNativeCollectionReply.Parse(bytes, request, new(),
            verifiedAddress: request.ResolveAddress(Model(hasDocument)));
        if (valid)
        {
            await Assert.That(Parse().Result.GetProperty("value").GetProperty("r").GetRawText()).IsEqualTo(metadata);
        }
        else
        {
            var failure = await Assert.That(Parse).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments("valid")]
    [Arguments("group-id")]
    [Arguments("resource-id")]
    [Arguments("meta-id")]
    [Arguments("version-id")]
    [Arguments("version-xid")]
    [Arguments("version-pointer")]
    [Arguments("case-sibling")]
    [Arguments("bad-member")]
    [Arguments("unknown-collection")]
    [Arguments("binary")]
    public async Task KnownCollectionsOnlyExportChecksTypedDescendantsNotOpaqueExtensions(string scenario)
    {
        var request = MqttNativeRequest.Parse("""
            {"operation":"read","target":"/","surface":"export","flags":{"collections":true,"binary":true}}
            """u8, new());
        var value = JsonNode.Parse("""
            {"gs":{"g":{"gid":"g","vendor":{"xid":"unrelated","rs":false},"rs":{"r":{
             "rid":"r","meta":{"rid":"r"},"versions":{"v1":{"rid":"r","versionid":"v1","rbase64":"","self":"#/gs/g/rs/r/versions/v1"}}
            }}}}}
            """)!;
        var group = value["gs"]!["g"]!;
        var resource = group["rs"]!["r"]!;
        var version = resource["versions"]!["v1"]!;
        switch (scenario)
        {
            case "group-id": group["gid"] = "G"; break;
            case "resource-id": resource["rid"] = "R"; break;
            case "meta-id": resource["meta"]!["rid"] = "other"; break;
            case "version-id": version["versionid"] = "v2"; break;
            case "version-xid": version["xid"] = "/gs/g/rs/other/versions/v1"; break;
            case "version-pointer": version["self"] = "#/gs/g/rs/r"; break;
            case "case-sibling": resource["versions"]!["V1"] = new JsonObject(); break;
            case "bad-member": group["rs"]!["other"] = false; break;
            case "unknown-collection": value["unknown"] = new JsonObject(); break;
            case "binary": version.AsObject().Remove("rbase64"); version["r"] = "plain"; break;
        }
        var json = new JsonObject { ["result"] = new JsonObject { ["value"] = value } }.ToJsonString();
        var address = request.ResolveAddress(Model(true));
        if (scenario == "valid")
        {
            var reply = Read(request, json, address);
            await Assert.That(reply.Result.GetProperty("value").GetProperty("gs").GetProperty("g")
                .GetProperty("vendor").GetProperty("rs").GetBoolean()).IsFalse();
        }
        else
        {
            var failure = await Assert.That(() => Read(request, json, address)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    public async Task KnownMetadataOnlyTypeRejectsTheDocumentWrapper()
    {
        var request = DocumentRequest();
        var address = request.ResolveAddress(Model(hasDocument: false));
        const string extensions = """{"result":{"value":{"xid":"/gs/g/rs/r/versions/v1","document":{"base64":"AQ=="},"metadata":{"versionid":"other"}}}}""";
        var direct = Read(request, extensions, address);
        await Assert.That(direct.Document).IsNull();
        await Assert.That(direct.Result.GetProperty("value").GetProperty("document").GetProperty("base64").GetString()).IsEqualTo("AQ==");
        await Assert.That(Read(request, extensions).Document).IsNull();
        await Assert.That(() => Read(request, extensions, request.ResolveAddress(Model(hasDocument: true)))).Throws<RegistryException>();
        await Assert.That(() => Read(request, Wrapper, address)).Throws<RegistryException>();
    }

    [Test]
    [Arguments("""{"operation":"options","target":"/","surface":"model"}""", "replace")]
    [Arguments("""{"operation":"options","target":"/gs/g/rs/r","view":"document"}""", "update")]
    [Arguments("""{"operation":"options","target":"/gs/g/rs"}""", "replace")]
    public async Task NativeOptionsRejectsOperationsForADifferentAddress(string json, string operation)
    {
        var request = MqttNativeRequest.Parse(Encoding.UTF8.GetBytes(json), new());
        var result = $$$$"""{"result":{"value":{"operations":["read","options","{{{{operation}}}}"]}}}""";
        var failure = await Assert.That(() => Read(request, result)).Throws<RegistryException>();
        await Assert.That(failure!.Message).Contains("applicable to the exact address");
    }

    [Test]
    [Arguments("""{"result":{"value":{"operations":["read","options"]}}}""", true)]
    [Arguments("""{"result":{"value":{"operations":["options"]}}}""", false)]
    [Arguments("""{"result":{"value":{"operations":["read","read","options"]}}}""", false)]
    [Arguments("""{"result":{"value":{"operations":["read","options"],"allow":"GET"}}}""", false)]
    public async Task NativeOptionsNamesDistinctOperationsWithoutHTTPHeaders(string json, bool valid)
    {
        var request = MqttNativeRequest.Parse("""{"operation":"options","target":"/gs/g/rs/r"}"""u8, new());
        if (valid)
        {
            await Assert.That(Read(request, json).Result.GetProperty("value").GetProperty("operations").GetArrayLength())
                .IsEqualTo(2);
        }
        else
        {
            await Assert.That(() => Read(request, json)).Throws<RegistryException>();
        }
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task NativeResourceReadChecksExposedIdentityInDirectAndWrappedMetadata(bool document, bool accepted)
    {
        var request = MqttNativeRequest.Parse(document
            ? """{"operation":"read","target":"/gs/g/rs/r","view":"document"}"""u8
            : """{"operation":"read","target":"/gs/g/rs/r"}"""u8, new());
        var xid = accepted ? "/gs/g/rs/%72" : "/gs/other/rs/r";
        var metadata = $$"""{"xid":"{{xid}}"}""";
        var value = document
            ? $$"""{"document":{"base64":""},"metadata":{{metadata}} }"""
            : metadata;
        var json = $$"""{"result":{"value":{{value}} } }""";

        if (accepted)
        {
            var reply = Read(request, json);
            await Assert.That(reply.Document?.Length).IsEqualTo(document ? 0L : null);
        }
        else
        {
            var error = await Assert.That(() => Read(request, json)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    private static MqttNativeReadReply Read(MqttNativeRequest request, string json, MqttNativeAddress? address = null) =>
        MqttNativeReadReply.Parse(Encoding.UTF8.GetBytes(json), request, new(), address);

    private static MqttNativeRequest DocumentRequest() =>
        MqttNativeRequest.Parse(Encoding.UTF8.GetBytes($$"""{"operation":"read","target":"{{Target}}","view":"document"}"""), new());

    private static RegistryModel Model(bool hasDocument)
    {
        var json = hasDocument
            ? """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""
            : """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}""";
        return RegistryModel.Compile(RegistryJson.Parse(json));
    }
}
