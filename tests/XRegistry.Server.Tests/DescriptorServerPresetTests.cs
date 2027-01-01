// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class DescriptorServerPresetTests
{
    private const string Descriptor = "/descriptorgroups/assets/descriptors/pump";

    [Test]
    [Arguments(null, "com.example.models.tm.Pump.v1")]
    [Arguments("/events/room~1temp", "com.example.models.tm.Pump.events.room.temp.v1")]
    [Arguments("/events/Room~1temp", null)]
    [Arguments("/actions/room~1temp", null)]
    public async Task DerivesEventTypeOnlyFromAnExistingModelDeclaration(string? selector, string? expected)
    {
        var model = RegistryJson.Parse("""
            {"id":"https://Models.Example.COM/tm/Pump","events":{"room/temp":{}},
             "actions":{"room/temp":"not a declaration"}}
            """);
        if (expected is not null)
        {
            await Assert.That(RegistryDomainRules.DeriveDescriptorWotEventType(model, "1", selector)).IsEqualTo(expected);
        }
        else
        {
            var failure = await Assert.That(() => RegistryDomainRules.DeriveDescriptorWotEventType(model, "1", selector))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/affordanceselector");
        }
    }

    [Test]
    public async Task WotEventTypeDerivationDoesNotUseARetrievalOrLinkUriAsTheModelId()
    {
        var model = RegistryJson.Parse("""{"links":[{"rel":"self","href":"https://models.example.com/tm/pump"}]}""");
        var error = await Assert.That(() => RegistryDomainRules.DeriveDescriptorWotEventType(model, "1"))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/id");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CombinesTheModelWriterAndSchemaFromOneProcessingDescriptor(bool conflictingWriter)
    {
        var metadata = RegistryJson.Parse($$$"""
            {"thingmodel":{"tm":{"url":"https://assets.example/tm","type":"pump.read.v1"}},
             "opcua":{"opcuadatasetwriterid":{{{(conflictingWriter ? 18 : 17)}}},"opcuadatasetname":"Pump"},
             "schema":{"schema":{"url":"https://assets.example/schema"}} }
            """);
        var envelope = RegistryJson.Parse("""
            {"MessageId":"1","MessageType":"ua-data","PublisherId":"12",
              "Messages":[{"MessageType":"ua-keyframe","DataSetWriterId":17,"SequenceNumber":0,"Payload":{}}]}
            """);
        var context = new DescriptorOpcUaWotEventContext("pump.read.v1", "opcuapublisherid=UInt16:12", "0")
        {
            DataSchema = "urn:schemas:pump"
        };
        if (conflictingWriter)
        {
            var failure = await Assert.That(() => RegistryDomainRules.ResolveDescriptorOpcUaWotJsonBinding(
                metadata, envelope, context, "UInt16")).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/identity/opcuadatasetwriterid");
            return;
        }
        var binding = RegistryDomainRules.ResolveDescriptorOpcUaWotJsonBinding(metadata, envelope, context, "UInt16");
        await Assert.That(binding.ThingModelEntryName).IsEqualTo("tm");
        await Assert.That(binding.Writer).IsEqualTo(new DescriptorOpcUaWriterIdentity("UInt16:12", 17));
        await Assert.That(binding.Message).IsEqualTo(new DescriptorOpcUaWotMessageContext("ua-keyframe", 0));
        await Assert.That(binding.PayloadSchema).IsEqualTo(new DescriptorWotPayloadSchema("urn:schemas:pump", null));
        await Assert.That(binding.DataSet).IsEqualTo(new DescriptorOpcUaDataSetMetadata("Pump", null, null));
    }

    [Test]
    [Arguments("\"MetaDataVersion\":{\"MajorVersion\":4294967295,\"MinorVersion\":1}", true, null, null, uint.MaxValue, 1U, null)]
    [Arguments("\"MetaDataVersion\":{\"MajorVersion\":2}", false, null, null, 2U, 0U, null)]
    [Arguments("\"MinorVersion\":17", false, 17U, 17U, null, 17U, null)]
    [Arguments("\"MinorVersion\":17", false, 18U, null, null, null, "/opcuametadataminorversion")]
    [Arguments("\"MinorVersion\":17", false, null, 18U, null, null, "/metadata/opcuametadataminorversion")]
    [Arguments("\"MetaDataVersion\":{\"MajorVersion\":1,\"MinorVersion\":4294967296}", false, null, null, null, null,
        "/native/Messages/0/MetaDataVersion/MinorVersion")]
    [Arguments("\"MetaDataVersion\":{},\"MinorVersion\":0", false, null, null, null, null, "/native/Messages/0/MinorVersion")]
    public async Task ReconcilesNativeDataSetMetadataVersionsWithoutNarrowingOrLeakingSchemaContext(
        string native, bool schema, uint? eventMinor, uint? descriptorMinor, uint? expectedMajor, uint? expectedMinor,
        string? error)
    {
        var writerMinor = descriptorMinor.HasValue ? FormattableString.Invariant($",\"opcuametadataminorversion\":{descriptorMinor.Value}") : "";
        var metadata = RegistryJson.Parse($$$"""
            {"thingmodel":{"tm":{"url":"https://assets.example/tm","type":"pump.read.v1"}},
             "opcua":{"opcuadatasetwriterid":17{{{writerMinor}}}}
            }
            """);
        var envelope = RegistryJson.Parse($$"""
            {"MessageId":"1","MessageType":"ua-data","PublisherId":"12",
              "Messages":[{"MessageType":"ua-keyframe","DataSetWriterId":17,"SequenceNumber":0,"Payload":{},{{native}}}]}
            """);
        var context = new DescriptorOpcUaWotEventContext("pump.read.v1", "", "0")
        {
            DataSchema = schema ? "urn:schemas:pump" : null,
            MetadataMinorVersion = eventMinor
        };
        DescriptorOpcUaWotBinding Bind() =>
            RegistryDomainRules.ResolveDescriptorOpcUaWotJsonBinding(metadata, envelope, context, "UInt16");

        if (error is not null)
        {
            var failure = await Assert.That(() => Bind()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo(error);
        }
        else
        {
            await Assert.That(Bind().DataSet).IsEqualTo(new DescriptorOpcUaDataSetMetadata(null, expectedMajor, expectedMinor));
        }
    }

    [Test]
    [Arguments("""{"MessageType":"ua-data","PublisherId":"12","Messages":{"DataSetWriterId":17,"Payload":{}}}""", "/native/MessageId")]
    [Arguments("""{"MessageId":"1","MessageType":"ua-metadata","PublisherId":"12","Messages":{"DataSetWriterId":17,"Payload":{}}}""", "/native/MessageType")]
    [Arguments("""{"MessageId":"1","MessageType":"ua-data","PublisherId":"12","Messages":{"DataSetWriterId":17,"Payload":[]}}""", "/native/Messages/Payload")]
    [Arguments("""{"MessageId":"1","MessageType":"ua-data","PublisherId":"12","Messages":{"DataSetWriterId":17,"Payload":{}}}""", null)]
    public async Task RetainedOpcUaNetworkEnvelopeAcceptsASingleMessageObjectAndChecksItsHeaders(string json, string? invalidPath)
    {
        var metadata = RegistryJson.Parse("""
            {"thingmodel":{"tm":{"url":"https://assets.example/tm","type":"pump.read.v1"}}}
            """);
        var envelope = RegistryJson.Parse(json);
        var context = new DescriptorOpcUaWotEventContext("pump.read.v1", "", "3") { OpcUaMessageType = "ua-event" };
        DescriptorOpcUaWotBinding Bind() => RegistryDomainRules.ResolveDescriptorOpcUaWotJsonBinding(metadata, envelope, context, "UInt16");
        if (invalidPath is not null)
        {
            var failure = await Assert.That(() => Bind()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo(invalidPath);
        }
        else
        {
            await Assert.That(Bind().Writer).IsEqualTo(new DescriptorOpcUaWriterIdentity("UInt16:12", 17));
        }
    }

    [Test]
    [Arguments("", null, null, null)]
    [Arguments("", 2147483647U, 2147483647U, null)]
    [Arguments("", 2147483648U, null, "/opcuastatus")]
    [Arguments(",\"Status\":{}", 0U, 0U, null)]
    [Arguments(",\"Status\":{\"Code\":2147483648,\"Symbol\":\"Bad\"}", null, 2147483648U, null)]
    [Arguments(",\"Status\":{\"Code\":1}", 2U, null, "/opcuastatus")]
    [Arguments(",\"Status\":{\"Code\":4294967296}", null, null, "/native/Messages/Status/Code")]
    public async Task ReconcilesOpcUaStatusWithoutNarrowingNativeCodes(string native, uint? attribute, uint? expected,
        string? error)
    {
        var metadata = RegistryJson.Parse("""
            {"thingmodel":{"tm":{"url":"https://assets.example/tm","type":"pump.read.v1"}}}
            """);
        var envelope = RegistryJson.Parse($$$"""
            {"MessageId":"1","MessageType":"ua-data","PublisherId":"12",
              "Messages":{"DataSetWriterId":17,"Payload":{"Status":{"Code":41}} {{{native}}}}}
            """);
        var context = new DescriptorOpcUaWotEventContext("pump.read.v1", "", "3")
        {
            OpcUaMessageType = "ua-event",
            OpcUaStatus = attribute
        };
        DescriptorOpcUaWotBinding Bind() => RegistryDomainRules.ResolveDescriptorOpcUaWotJsonBinding(metadata, envelope, context, "UInt16");
        if (error is not null)
        {
            var failure = await Assert.That(() => Bind()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo(error);
        }
        else
        {
            await Assert.That(Bind().Message.StatusCode).IsEqualTo(expected);
        }
    }

    [Test]
    [Arguments(null, """{"MessageType":"ua-event","SequenceNumber":4294967295}""")]
    [Arguments("ua-event", """{"SequenceNumber":4294967295,"Payload":{"MessageType":"ua-keyframe","SequenceNumber":0}}""")]
    public async Task ReconcilesOnlyTheRetainedDataSetMessageHeader(string? type, string header)
    {
        var envelope = RegistryJson.Parse("""{"MessageType":"ua-data","Messages":[""" + header + "]}");
        var result = RegistryDomainRules.ResolveDescriptorOpcUaWotJsonNetworkContext(envelope, type, "4294967295");
        await Assert.That(result).IsEqualTo(new DescriptorOpcUaWotMessageContext("ua-event", uint.MaxValue));
    }

    [Test]
    [Arguments("""{"Messages":[{"MessageType":null}]}""", "ua-event", "/data/MessageType")]
    [Arguments("""{"Messages":[{"SequenceNumber":"1"}]}""", "ua-event", "/data/SequenceNumber")]
    [Arguments("""{"Messages":[{"SequenceNumber":4294967296}]}""", "ua-event", "/data/SequenceNumber")]
    [Arguments("""{"Messages":[{"MessageType":"ua-event","SequenceNumber":0}]}""", null, "/opcuasequence")]
    [Arguments("""{"MessageType":"ua-event","Messages":[{}]}""", null, "/opcuamessagetype")]
    [Arguments("""{"Messages":[{},{}]}""", "ua-event", "/native/Messages")]
    public async Task RejectsInvalidRetainedHeadersWithoutUsingOtherFieldsAsFallback(string json, string? type, string path)
    {
        var error = await Assert.That(() =>
            RegistryDomainRules.ResolveDescriptorOpcUaWotJsonNetworkContext(RegistryJson.Parse(json), type, "1"))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments(null, "ua-event", "0", 0U, "ua-event", 0U)]
    [Arguments("ua-keyframe", null, "4294967295", uint.MaxValue, "ua-keyframe", uint.MaxValue)]
    [Arguments("ua-deltaframe", null, "17", null, "ua-deltaframe", 17U)]
    public async Task ResolvesCombinedOpcUaWotTypeAndNativeCounter(string? attribute, string? retained,
        string sequence, uint? retainedSequence, string expectedType, uint expectedSequence)
    {
        var resolved = RegistryDomainRules.ResolveDescriptorOpcUaWotMessageContext(attribute, sequence, retained, retainedSequence);
        await Assert.That(resolved).IsEqualTo(new DescriptorOpcUaWotMessageContext(expectedType, expectedSequence));
    }

    [Test]
    [Arguments("ua-event", "ua-event", "1", 1U, "/opcuamessagetype")]
    [Arguments(null, null, "1", null, "/opcuamessagetype")]
    [Arguments(null, "ua-data", "1", 1U, "/data/MessageType")]
    [Arguments("UA-EVENT", null, "1", null, "/opcuamessagetype")]
    [Arguments(null, "ua-event", null, 1U, "/opcuasequence")]
    [Arguments("ua-event", null, "01", null, "/opcuasequence")]
    [Arguments("ua-event", null, "+1", null, "/opcuasequence")]
    [Arguments("ua-event", null, "4294967296", null, "/opcuasequence")]
    [Arguments("ua-event", null, "1", 0U, "/opcuasequence")]
    public async Task RejectsMissingDuplicateOrConflictingCombinedOpcUaWotContext(string? attribute, string? retained,
        string? sequence, uint? retainedSequence, string path)
    {
        var failure = await Assert.That(() =>
            RegistryDomainRules.ResolveDescriptorOpcUaWotMessageContext(attribute, sequence, retained, retainedSequence))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments(false, null, null, null)]
    [Arguments(false, 2147483648U, null, "/opcuametadatamajorversion")]
    [Arguments(false, null, "urn:schema:pump", "/opcua/opcuametadataminorversion")]
    [Arguments(true, null, null, "/opcua/opcuametadataminorversion")]
    [Arguments(true, 0U, null, "/opcuametadatamajorversion")]
    public async Task OpcUaPublicationWithSchemaRejectsVersionFieldsOutsideThePayload(bool bundledSchema, uint? major,
        string? dataschema, string? errorPath)
    {
        var metadata = RegistryJson.Parse("""
            {"opcua":{"opcuametadataminorversion":0}
            """ + (bundledSchema ? ""","schema":{"sample":{"url":"https://assets.example/schema"}}""" : "") + "}");
        if (errorPath is null)
        {
            RegistryDomainRules.ValidateDescriptorOpcUaPublicationMetadata(metadata, dataschema, eventMajorVersion: major);
        }
        else
        {
            var failure = await Assert.That(() =>
                RegistryDomainRules.ValidateDescriptorOpcUaPublicationMetadata(metadata, dataschema, eventMajorVersion: major))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo(errorPath);
        }
    }

    [Test]
    public async Task OpcUaStreamEventPinsTheSelectedDescriptorDespiteDefaultChanges()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence(), protect: true);
        const string writer = """{"opcua":{"opcuapublisherid":"UInt16:12","opcuadatasetwriterid":17}}""";
        await Send(engine, RegistryAction.Replace, SelectedVersion, writer);
        await Send(engine, RegistryAction.Replace, Descriptor + "/versions/newer", writer);
        await Send(engine, RegistryAction.Patch, Descriptor + "/meta", """{"defaultversionid":"newer"}""");
        var input = RegistryJson.Parse("""
            {"specversion":"1.0","id":"event-1","type":"com.example.measurement.v1",
             "source":"urn:pump","data":{"value":9007199254740993}}
            """);
        var exact = RegistryPath.Parse(SelectedVersion);
        var bound = await engine.BindOpcUaStreamDescriptorAsync(input, exact, Writer());
        await Assert.That(bound.RootElement.GetProperty("describedby").GetString()).IsEqualTo("https://registry.example" + SelectedVersion);
        await Assert.That(bound.RootElement.GetProperty("data").GetProperty("value").GetInt64()).IsEqualTo(9007199254740993L);
        await Assert.That(input.RootElement.TryGetProperty("describedby", out _)).IsFalse();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await engine.BindOpcUaStreamDescriptorAsync(input, RegistryPath.Parse(Descriptor), Writer()));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await engine.BindOpcUaStreamDescriptorAsync(input, RegistryPath.Parse(SelectedVersion + "$doc"), Writer()));
        var denied = await Assert.ThrowsAsync<RegistryException>(async () =>
            await engine.BindOpcUaStreamDescriptorAsync(input, exact, Reader()));
        await Assert.That(denied!.Diagnostic.Code).IsEqualTo("unauthorized");
        const string alias = "/descriptorgroups/assets/descriptors/alias";
        await Send(engine, RegistryAction.Replace, alias, """{"meta":{"xref":"/descriptorgroups/assets/descriptors/pump"}}""");
        var indirect = await Assert.ThrowsAsync<RegistryException>(async () =>
            await engine.BindOpcUaStreamDescriptorAsync(input, RegistryPath.Parse(alias + "/versions/selected"), Writer()));
        await Assert.That(indirect!.Diagnostic.Code).IsEqualTo("cannot_doc_xref");
        var incorrect = RegistryJson.Parse("""{"describedby":"https://registry.example/descriptorgroups/assets/descriptors/pump"}""");
        var conflict = await Assert.ThrowsAsync<RegistryException>(async () =>
            await engine.BindOpcUaStreamDescriptorAsync(incorrect, exact, Writer()));
        await Assert.That(conflict!.Diagnostic.Path).IsEqualTo("/describedby");
        await Send(engine, RegistryAction.Delete, SelectedVersion);
        var missing = await Assert.ThrowsAsync<RegistryException>(async () =>
            await engine.BindOpcUaStreamDescriptorAsync(bound, exact, Writer()));
        await Assert.That(missing!.Diagnostic.Code).IsEqualTo("not_found");
    }

    [Test]
    public async Task OpcUaPublicationHonorsExplicitSchemaPrecedence()
    {
        var metadata = RegistryJson.Parse("""
            {"opcua":{}, "schema":{
              "first":{"url":"https://assets.example/a"},
              "second":{"url":"https://assets.example/b"}
            }}
            """);
        RegistryDomainRules.ValidateDescriptorOpcUaPublicationMetadata(metadata, dataschema: "urn:schema:pump",
            namedSchemaEntry: "not_found");
        var failure = await Assert.That(() =>
            RegistryDomainRules.ValidateDescriptorOpcUaPublicationMetadata(metadata))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/schema");
    }

    [Test]
    public async Task CombinesOnlyTheSelectedWriterVersionsAcrossTheFullUInt32Range()
    {
        var metadata = RegistryJson.Parse("""
            {"opcua":{"opcuadatasetname":"Pump","opcuametadatamajorversion":4.294967295e9}}
            """);
        var result = RegistryDomainRules.ResolveDescriptorOpcUaDataSetMetadata(metadata,
            eventMajorVersion: uint.MaxValue, eventMinorVersion: 0, nativeDataSetName: "Pump");
        await Assert.That(result).IsEqualTo(new DescriptorOpcUaDataSetMetadata("Pump", uint.MaxValue, 0));
        var partial = RegistryDomainRules.ResolveDescriptorOpcUaDataSetMetadata(metadata);
        await Assert.That(partial.MinorVersion).IsNull();
    }

    [Test]
    [Arguments(0U, 0U, "Pump", "/metadata/opcuametadatamajorversion")]
    [Arguments(uint.MaxValue, 1U, "Pump", "/metadata/opcuametadataminorversion")]
    [Arguments(uint.MaxValue, 0U, "pump", "/metadata/opcuadatasetname")]
    public async Task ReportsConflictsBetweenEventVersionsOrNativeNamesAndTheDescriptor(uint major, uint minor,
        string nativeName, string path)
    {
        var metadata = RegistryJson.Parse("""
            {"opcua":{"opcuadatasetname":"Pump",
               "opcuametadatamajorversion":4294967295,"opcuametadataminorversion":0}}
            """);
        var failure = await Assert.That(() =>
            RegistryDomainRules.ResolveDescriptorOpcUaDataSetMetadata(metadata, major, minor, nativeName))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("UInt16", "UInt16:12")]
    [Arguments("String", "String:MTI")]
    public async Task ReconcilesPart14JsonPublisherTextUsingTheConfiguredNativeType(string kind, string expected)
    {
        var network = RegistryJson.Parse("""
            {"MessageType":"ua-data","PublisherId":"12",
             "Messages":[{"DataSetWriterId":17,"DataSetWriterName":"Pump","Payload":{"Speed":1500}}]}
            """);
        var native = RegistryDomainRules.ReadDescriptorOpcUaJsonNetworkIdentity(network, kind);
        await Assert.That(native).IsEqualTo(new DescriptorOpcUaWriterIdentity(expected, 17, "Pump"));
        var identity = RegistryDomainRules.ResolveDescriptorOpcUaWriterIdentity(RegistryJson.Parse("{}"),
            source: RegistryDomainRules.ParseDescriptorOpcUaSourceQuery("opcuadatasetwriterid=17"),
            native: native, matchesConfiguredWriter: (publisher, id, name) => publisher == expected && id == 17 && name == "Pump");
        await Assert.That(identity).IsEqualTo(native);
    }

    [Test]
    [Arguments("""{"PublisherId":"12","Messages":[{}]}""", null, "/native/PublisherId")]
    [Arguments("""{"PublisherId":12,"Messages":[{}]}""", "UInt16", "/native/PublisherId")]
    [Arguments("""{"PublisherId":"256","Messages":[{}]}""", "Byte", "/native/PublisherId")]
    [Arguments("""{"Messages":[{},{}]}""", null, "/native/Messages")]
    [Arguments("""{"Messages":[{"DataSetWriterId":"17"}]}""", null, "/native/Messages/0/DataSetWriterId")]
    [Arguments("""{"Messages":[{"DataSetWriterId":0}]}""", null, "/native/Messages/0/DataSetWriterId")]
    [Arguments("""{"Messages":[{"DataSetWriterName":""}]}""", null, "/native/Messages/0/DataSetWriterName")]
    public async Task RejectsMalformedNativeJsonIdentityWithoutGuessingItsPublisherType(string json, string? kind, string path)
    {
        var failure = await Assert.That(() =>
            RegistryDomainRules.ReadDescriptorOpcUaJsonNetworkIdentity(RegistryJson.Parse(json), kind)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task EncodesNativeOpcUaSourceValuesCanonicallyAndOnlyWhenSupplied()
    {
        var identity = new DescriptorOpcUaWriterIdentity("UInt64:18446744073709551615", 65535, "Pump& +%;=#/\u00e9");
        var query = RegistryDomainRules.EncodeDescriptorOpcUaSourceQuery(identity);
        await Assert.That(query).IsEqualTo("opcuapublisherid=UInt64:18446744073709551615;opcuadatasetwriterid=65535;" +
            "opcuadatasetwritername=Pump%26%20%2B%25%3B%3D%23/%C3%A9");
        await Assert.That(RegistryDomainRules.ParseDescriptorOpcUaSourceQuery(query)).IsEqualTo(identity);
        await Assert.That(RegistryDomainRules.EncodeDescriptorOpcUaSourceQuery(new(WriterId: 7)))
            .IsEqualTo("opcuadatasetwriterid=7");
        await Assert.That(RegistryDomainRules.EncodeDescriptorOpcUaSourceQuery(new())).IsEqualTo("");
    }

    [Test]
    public async Task BoundsTheEncodedQueryIncludingItsParameterName()
    {
        const string prefix = "opcuadatasetwritername=";
        const int limit = 16_384;
        var length = (limit - prefix.Length) / 3;
        var allowed = RegistryDomainRules.EncodeDescriptorOpcUaSourceQuery(new(WriterName: new string(' ', length)));
        await Assert.That(allowed.Length).IsEqualTo(prefix.Length + length * 3);
        var failure = await Assert.That(() =>
            RegistryDomainRules.EncodeDescriptorOpcUaSourceQuery(new(WriterName: new string(' ', length + 1))))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("limit.source-query");
    }

    [Test]
    public async Task DecodesOpcUaSourceQueryOnceAndIgnoresUnrecognizedParameters()
    {
        var result = RegistryDomainRules.ParseDescriptorOpcUaSourceQuery(
            "wotid=urn:pump;opcuadatasetwritername=Pump%26Process%2520%2B%C3%A9;" +
            "OPCUADATASETWRITERID=other;opcuadatasetwriterid=65535;opcuapublisherid=UInt16:12");
        await Assert.That(result).IsEqualTo(new DescriptorOpcUaWriterIdentity("UInt16:12", 65535, "Pump&Process%20+é"));
        await Assert.That(RegistryDomainRules.ParseDescriptorOpcUaSourceQuery("site=north"))
            .IsEqualTo(new DescriptorOpcUaWriterIdentity());
    }

    [Test]
    [Arguments("opcuadatasetwritername=Pump+One", "opcuadatasetwritername")]
    [Arguments("opcuadatasetwritername=Pump%FF", "opcuadatasetwritername")]
    [Arguments("opcuadatasetwritername=Pump%", "opcuadatasetwritername")]
    [Arguments("opcuadatasetwritername=Pump&One", "opcuadatasetwritername")]
    [Arguments("opcuadatasetwritername=", "opcuadatasetwritername")]
    [Arguments("opcuadatasetwritername", "opcuadatasetwritername")]
    [Arguments("opcuadatasetwriterid=17;opcuadatasetwriterid=17", "opcuadatasetwriterid")]
    [Arguments("opcuadatasetwriterid=65536", "opcuadatasetwriterid")]
    [Arguments("opcuadatasetwriterid=017", "opcuadatasetwriterid")]
    [Arguments("opcuapublisherid=UInt16:0", "opcuapublisherid")]
    public async Task RejectsMalformedRecognizedOpcUaSourceParameters(string query, string field)
    {
        var result = await Assert.That(() => RegistryDomainRules.ParseDescriptorOpcUaSourceQuery(query)).Throws<RegistryException>();
        await Assert.That(result!.Diagnostic.Path).IsEqualTo("/source/" + field);
    }

    [Test]
    public async Task ReconcilesExactNativeWriterIdentityFromTheOpcUaObject()
    {
        var metadata = RegistryJson.Parse("""
            {"opcua":{"opcuapublisherid":"UInt16:12","opcuadatasetwriterid":1.7e1}}
            """);
        var checkedNames = new List<string>();
        var identity = RegistryDomainRules.ResolveDescriptorOpcUaWriterIdentity(metadata,
            source: new(WriterName: "Pump"), native: new("UInt16:12", 17),
            matchesConfiguredWriter: (publisher, id, name) =>
            {
                checkedNames.Add(name);
                return publisher == "UInt16:12" && id == 17 && name == "Pump";
            });
        await Assert.That(identity).IsEqualTo(new DescriptorOpcUaWriterIdentity("UInt16:12", 17, "Pump"));
        await Assert.That(checkedNames.Single()).IsEqualTo("Pump");
    }

    [Test]
    [Arguments("absent", "UInt16:12", 17, "Pump", "/opcua")]
    [Arguments(null, "UInt32:12", 17, "Pump", "/identity/opcuapublisherid")]
    [Arguments(null, "UInt16:12", 18, "Pump", "/identity/opcuadatasetwriterid")]
    [Arguments(null, "UInt16:12", 17, "pump", "/identity/opcuadatasetwritername")]
    [Arguments(null, "UInt16:012", 17, "Pump", "/native/opcuapublisherid")]
    public async Task RejectsAmbiguityAndMismatchedOrInvalidNativeWriterIdentity(string? entry, string publisher,
        int writerId, string name, string path)
    {
        var metadata = RegistryJson.Parse("""
            {"opcua":{"opcuapublisherid":"UInt16:12",
                      "opcuadatasetwriterid":17,"opcuadatasetwritername":"Pump"}}
            """);
        var failure = await Assert.That(() => RegistryDomainRules.ResolveDescriptorOpcUaWriterIdentity(metadata,
            native: new(publisher, (ushort)writerId, name), namedEntry: entry,
            matchesConfiguredWriter: (_, _, _) => throw new InvalidOperationException("Invalid identities must not reach configuration.")))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task AcceptsIdOnlyButRequiresConfigurationEvidenceWhenAWriterNameIsPresent()
    {
        var metadata = RegistryJson.Parse("{}");
        var identity = RegistryDomainRules.ResolveDescriptorOpcUaWriterIdentity(metadata, native: new("Byte:12", 17));
        await Assert.That(identity).IsEqualTo(new DescriptorOpcUaWriterIdentity("Byte:12", 17));
        foreach (var native in new DescriptorOpcUaWriterIdentity[] { new("Byte:12"), new("Byte:12", 17, "Pump") })
        {
            var failure = await Assert.That(() => RegistryDomainRules.ResolveDescriptorOpcUaWriterIdentity(metadata, native: native))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/identity");
        }
    }

    [Test]
    [Arguments("HTTPS://Models.Example.COM/tm/Pump", "2", "/properties/processData", "com.example.models.tm.Pump.properties.processData.v2")]
    [Arguments("https://models.example.com/tm/pump", "1", null, "com.example.models.tm.pump.v1")]
    [Arguments("https://models.example.com", "9", "/events/read~1done", "com.example.models.events.read.done.v9")]
    public async Task DerivesEventTypeFromAuthoredModelIdAndDecodedAffordance(string id, string revision, string? selector, string expected)
    {
        await Assert.That(RegistryDomainRules.DeriveDescriptorWotEventType(id, revision, selector)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("https://models.example.com:443/tm/pump", "1", null, "/id")]
    [Arguments("https://models.example.com./tm/pump", "1", null, "/id")]
    [Arguments("https://127.0.0.1/tm/pump", "1", null, "/id")]
    [Arguments("https://user@models.example.com/tm/pump", "1", null, "/id")]
    [Arguments("https://models.example.com/tm/pump?", "1", null, "/id")]
    [Arguments("https://models.example.com/tm/../pump", "1", null, "/type")]
    [Arguments("https://models.example.com/tm/%70ump", "1", null, "/type")]
    [Arguments("https://models.example.com/tm/pump", "01", null, "/revision")]
    [Arguments("https://models.example.com/tm/pump", "1", "/events/read~0name", "/type")]
    [Arguments("https://models.example.com/tm/pump", "1", "/events/read~2name", "/affordanceselector")]
    public async Task RejectsIneligibleIdsAndDoesNotNormalizeAnInvalidDerivedSymbol(string id, string revision, string? selector, string path)
    {
        var failure = await Assert.That(() => RegistryDomainRules.DeriveDescriptorWotEventType(id, revision, selector))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task EventDataschemaTakesPrecedenceWithoutSkippingDescriptorSelectorChecks()
    {
        const string authored = "https://schemas.example/Versions%2F2#/$defs/Reading";
        var metadata = RegistryJson.Parse("""
            {"schema":{
              "first":{"url":"https://assets.example/schema/first"},
              "second":{"url":"https://assets.example/schema/second"}},
             "thingmodel":{"tm":{"url":"https://assets.example/tm","affordanceselector":"/events/reading"}
            }}
            """);
        var selected = RegistryDomainRules.SelectDescriptorWotPayloadSchema(metadata, authored, namedEntry: "not_found", required: true);
        await Assert.That(selected!.Url).IsEqualTo(authored);
        await Assert.That(selected.EntryName).IsNull();
        var malformed = RegistryJson.Parse("""
            {"thingmodel":{"tm":{"url":"https://assets.example/tm","affordanceselector":"#/events/reading"}}}
            """);
        var error = await Assert.That(() => RegistryDomainRules.SelectDescriptorWotPayloadSchema(malformed, authored))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/thingmodel/tm/affordanceselector");
    }

    [Test]
    public async Task SelectsTheNamedOrSoleDescriptorSchemaWithoutRedirectingOrNormalizingItsUrl()
    {
        var one = RegistryJson.Parse("""
            {"schema":{"schema":{"url":"https://assets.example/schema%2Fv1"}},"contract":"example"}
            """);
        var sole = RegistryDomainRules.SelectDescriptorWotPayloadSchema(one, required: true);
        await Assert.That(sole).IsEqualTo(new DescriptorWotPayloadSchema("https://assets.example/schema%2Fv1", "schema"));

        var many = RegistryJson.Parse("""
            {"schema":{"first":{"url":"https://assets.example/one"},
                       "second":{"url":"https://assets.example/two"}}}
            """);
        var named = RegistryDomainRules.SelectDescriptorWotPayloadSchema(many, namedEntry: "second");
        await Assert.That(named).IsEqualTo(new DescriptorWotPayloadSchema("https://assets.example/two", "second"));
        await Assert.That(RegistryDomainRules.SelectDescriptorWotPayloadSchema(RegistryJson.Parse("{}"))).IsNull();
    }

    [Test]
    [Arguments(null, null, false, "schema")]
    [Arguments(null, "missing", false, "schema")]
    [Arguments(null, "FIRST", false, "schema")]
    [Arguments(null, "inline", false, "schema")]
    [Arguments(null, null, true, "schema")]
    [Arguments("relative/schema", "first", false, "dataschema")]
    [Arguments("", "first", false, "dataschema")]
    public async Task RejectsAmbiguousRequiredMissingAndInvalidSchemaInputsWithoutFallback(string? dataschema,
        string? named, bool required, string path)
    {
        var metadata = RegistryJson.Parse(required ? "{}" : """
            {"schema":{"first":{"url":"https://assets.example/one"},
                       "second":{"url":"https://assets.example/two"}},"inline":"example"}
            """);
        var error = await Assert.That(() =>
            RegistryDomainRules.SelectDescriptorWotPayloadSchema(metadata, dataschema, named, required))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/" + path);
    }

    [Test]
    [Arguments("""{"entitytype":"urn:types:pump"}""")]
    [Arguments("""{"entityid":"urn:assets:pump#part"}""")]
    [Arguments("""{"entityid":"urn:assets:pump","entitytype":"relative"}""")]
    [Arguments("""{"endpoint":"ftp://assets.example/endpoint"}""")]
    [Arguments("""{"message":"https://assets.example/message#part"}""")]
    [Arguments("""{"thingdescription":[] }""")]
    [Arguments("""{"thingdescription":{"record":{}}}""")]
    [Arguments("""{"thingdescription":{"record":{"url":"https://assets.example/td","affordanceselector":""}}}""")]
    [Arguments("""{"thingdescription":{"record":{"url":"https://assets.example/td","affordanceselector":"#/properties/a"}}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"https://assets.example/tm","affordanceselector":"/actions/a~2"}}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"https://assets.example/tm","affordanceselector":"/actions/a/b"}}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"https://assets.example/tm","planurl":"https://assets.example/plan#part"}}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"https://assets.example/tm","type":"models.pump.v01"}}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"https://assets.example/tm","type":"models..pump.v1"}}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"https://assets.example/tm","type":"models.pump-v1.v2"}}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"https://assets.example/tm","type":1}}}""")]
    [Arguments("""{"usdasset":{"record":{}}}""")]
    [Arguments("""{"usdasset":{"asset":{"url":"https://assets.example/model","fieldmode":"byname"}}}""")]
    [Arguments("""{"usdasset":{"asset":{"url":"https://assets.example/model","primpath":"/Root.prop"}}}""")]
    [Arguments("""{"usdasset":{"asset":{"url":"https://assets.example/model","primpath":"/Root{variant=x}"}}}""")]
    [Arguments("""{"usdasset":{"asset":{"url":"https://assets.example/model","primpath":"/Root","fieldmappings":[{"field":"/a","prim":"../Other"}]}}}""")]
    [Arguments("""{"usdasset":{"asset":{"url":"https://assets.example/model","primpath":"/Root","fieldmappings":[{"field":"/a~2","prim":"Gauge"}]}}}""")]
    [Arguments("""{"usdasset":{"asset":{"url":"https://assets.example/model","primpath":"/Root","fieldmappings":[{"field":"/a","prim":"Gauge"},{"field":"/a","prim":"Dial"}]}}}""")]
    [Arguments("""{"opcua":[]}""")]
    [Arguments("""{"opcua":{"opcuapublisherid":"Byte:256"}}""")]
    [Arguments("""{"opcua":{"opcuapublisherid":"UInt16:01"}}""")]
    [Arguments("""{"opcua":{"opcuapublisherid":"UInt32:1\u0000"}}""")]
    [Arguments("""{"opcua":{"opcuapublisherid":"UInt64:0"}}""")]
    [Arguments("""{"opcua":{"opcuapublisherid":"UInt64:18446744073709551616"}}""")]
    [Arguments("""{"opcua":{"opcuapublisherid":"String:Zg=="}}""")]
    [Arguments("""{"opcua":{"opcuapublisherid":"String:Zh"}}""")]
    [Arguments("""{"opcua":{"opcuapublisherid":"String:_w"}}""")]
    [Arguments("""{"opcua":{"opcuadatasetwriterid":0}}""")]
    [Arguments("""{"opcua":{"opcuadatasetwriterid":65536}}""")]
    [Arguments("""{"opcua":{"opcuadatasetwriterid":1.1}}""")]
    [Arguments("""{"opcua":{"opcuadatasetwritername":""}}""")]
    [Arguments("""{"opcua":{"opcuadatasetname":42}}""")]
    [Arguments("""{"opcua":{"opcuametadatamajorversion":4294967296}}""")]
    [Arguments("""{"opcua":{"opcuametadataminorversion":-1}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"ftp://assets.example/schema"}}}""")]
    [Arguments("""{"thingdescription":{"record":{"url":"https://assets.example/schema#part"}}}""")]
    [Arguments("""{"usdasset":{"record":{"url":"https://fixture-user@assets.example/schema"}}}""")]
    [Arguments("""{"usdasset":{"record":{"url":null}}}""")]
    [Arguments("""{"thingmodel":{"record":{"url":"https://assets.example/tm","document":{"content":null}}}}""")]
    [Arguments("""{"endpoint":"mqtts://broker.example/topic"}""")]
    [Arguments("""{"endpoint":"https://registry.example/endpointgroups/g#part"}""")]
    public async Task InvalidPortableMetadataDoesNotCommit(string payload)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store);
        using var before = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, Descriptor, payload), "invalid_attribute");

        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
    }

    [Test]
    public async Task DescriptorEndpointRetainsTheEndpointGroupMetadataAddress()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        await Send(engine, RegistryAction.Replace, Descriptor, """{"endpoint":"https://registry.example/endpointgroups/g"}""");
        var stored = await Send(engine, RegistryAction.Read, Descriptor);
        await Assert.That(stored.Metadata!.RootElement.GetProperty("endpoint").GetString())
            .IsEqualTo("https://registry.example/endpointgroups/g");
    }

    [Test]
    public async Task OnlyTheOptInBundleTransportInterpretsEntries()
    {
        var metadata = RegistryJson.Parse("""{"entries":{"record":{"class":"thingdescription"}}}""").RootElement;
        RegistryDomainRules.ValidateDescriptorMetadata(metadata);
        var failure = await Assert.That(() => RegistryDomainRules.ValidateDescriptorBundleMetadata(metadata))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/entries/record/url");
    }

    [Test]
    public async Task ThingDescriptionSelectionUsesOnlyTheNamedMapAndPreservesCase()
    {
        var metadata = RegistryJson.Parse("""
            {"thingdescription":{"Pump":{"url":"https://example.org/one"},"pump":{"url":"https://example.org/two"}},
             "thingmodel":{"Pump":{"url":"https://example.org/other"}}}
            """);
        await Assert.That(() => RegistryDomainRules.SelectDescriptorThingDescription(metadata)).Throws<RegistryException>();
        var selected = RegistryDomainRules.SelectDescriptorThingDescription(metadata, "Pump");
        await Assert.That(selected.Entry.GetProperty("url").GetString()).IsEqualTo("https://example.org/one");
        var unrelated = RegistryJson.Parse("""{"entries":{"Pump":{"class":"thingdescription","url":"https://example.org/old"}}}""");
        await Assert.That(() => RegistryDomainRules.SelectDescriptorThingDescription(unrelated)).Throws<RegistryException>();
    }

    [Test]
    public async Task PortableDescriptorValidatorRejectsDuplicateEntryNames()
    {
        using var metadata = JsonDocument.Parse("""
            {"thingdescription":{"sensor":{"url":"https://assets.example/one"},
                                 "sensor":{"url":"https://assets.example/two"}}}
            """);

        var error = await Assert.That(() => RegistryDomainRules.ValidateDescriptorMetadata(metadata.RootElement))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/thingdescription/sensor");
    }

    [Test]
    [Arguments("acme.servicekind")]
    [Arguments("Acme_servicekind")]
    [Arguments("1acme_servicekind")]
    [Arguments("acme-servicekind")]
    public async Task InvalidDescriptorPropertyNamesCannotBePublishedOrValidatedAsVersionMetadata(string name)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store);
        var metadata = $$"""{"{{name}}":"sensor"}""";
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, Descriptor, metadata), "unknown_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);

        var error = await Assert.That(() => RegistryDomainRules.ValidateDescriptorMetadata(RegistryJson.Parse(metadata).RootElement))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/" + name);
    }

    [Test]
    public async Task DescriptorPrefixIsOptionalAndCountsTowardTheCompleteAttributeName()
    {
        var name = "acme_" + new string('a', 58);
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var result = await Send(engine, RegistryAction.Replace, Descriptor, $$$"""
            {"age":18,"acme_servicekind":"sensor","{{{name}}}":{"local.key":true}}
            """);
        var version = result.Metadata!.RootElement;
        await Assert.That(version.GetProperty("age").GetInt32()).IsEqualTo(18);
        await Assert.That(version.GetProperty("acme_servicekind").GetString()).IsEqualTo("sensor");
        await Assert.That(version.GetProperty(name).GetProperty("local.key").GetBoolean()).IsTrue();
        RegistryDomainRules.ValidateDescriptorMetadata(version);
        var invalid = $$"""{"{{name}}x":null}""";
        var error = await Assert.That(() => RegistryDomainRules.ValidateDescriptorMetadata(RegistryJson.Parse(invalid).RootElement))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/" + name + "x");
    }

    [Test]
    public async Task ArbitraryTopLevelPropertiesNeedNoEntriesMapAndCanBePatched()
    {
        const string version = Descriptor + "/versions/1";
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var created = await Send(engine, RegistryAction.Replace, version, """
            {"age":18,"sample":[true,"one"]}
            """);
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(created.Metadata!.RootElement.GetProperty("age").GetInt32()).IsEqualTo(18);

        var updated = await Send(engine, RegistryAction.Patch, version, """
            {"description":"updated","age":null}
            """);
        await Assert.That(updated.Metadata!.RootElement.TryGetProperty("age", out _)).IsFalse();

        var stored = (await Send(engine, RegistryAction.Read, version)).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("description").GetString()).IsEqualTo("updated");
        await Assert.That(stored.GetProperty("sample")[1].GetString()).IsEqualTo("one");
    }

    [Test]
    public async Task WoTEventBindingRequiresAnExactUniqueOrExplicitlyNamedThingModel()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var result = await Send(engine, RegistryAction.Replace, Descriptor, """
            {"thingdescription":{"td":{"url":"https://assets.example/td","type":"models.unique.v1"}},
             "thingmodel":{
              "one":{"url":"https://assets.example/one","type":"models.Pump.v1"},
              "two":{"url":"https://assets.example/two","type":"models.Pump.v1",
                "affordanceselector":"/events/reading"},
              "unique":{"url":"https://assets.example/unique","type":"models.unique.v1"}
            }}
            """);
        var metadata = result.Metadata!;
        var selected = RegistryDomainRules.SelectDescriptorThingModel(metadata, "models.unique.v1");
        await Assert.That(selected.Name).IsEqualTo("unique");
        var named = RegistryDomainRules.SelectDescriptorThingModel(metadata, "models.Pump.v1", "two");
        await Assert.That(named.Name).IsEqualTo("two");
        await Assert.That(named.Entry.GetProperty("affordanceselector").GetString()).IsEqualTo("/events/reading");

        foreach (var (eventType, entry, detail) in new (string, string?, string)[]
        {
            ("models.Pump.v1", null, "More than one"),
            ("models.pump.v1", null, "No Thing Model"),
            ("models.unique.v1", "one", "named Thing Model"),
            ("models.unique.v1", "absent", "named Thing Model")
        })
        {
            var failure = await Assert.That(() => RegistryDomainRules.SelectDescriptorThingModel(metadata, eventType, entry))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/thingmodel");
            await Assert.That(failure.Diagnostic.Message.Contains(detail, StringComparison.Ordinal)).IsTrue();
        }
    }

    [Test]
    public async Task DescriptorPatchReplacesEntriesAndRejectsDeletingARequiredLink()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store);
        await Send(engine, RegistryAction.Replace, Descriptor, """
            {"thingdescription":{"first":{"url":"https://assets.example/first"},
                                 "second":{"url":"https://assets.example/second"}}}
            """);
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, Descriptor,
            """{"thingdescription":{"first":{"url":null}}}"""), "invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);

        var updated = await Send(engine, RegistryAction.Patch, Descriptor,
            """{"thingdescription":{"second":{"url":"https://assets.example/replacement"}}}""");
        var entries = updated.Metadata!.RootElement.GetProperty("thingdescription");
        await Assert.That(entries.EnumerateObject().Count()).IsEqualTo(1);
        await Assert.That(entries.GetProperty("second").GetProperty("url").GetString()).IsEqualTo("https://assets.example/replacement");
    }

    [Test]
    public async Task MetadataOnlyDescriptorPreservesPortableFieldsWithoutAdvertisingABundle()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var result = await Send(engine, RegistryAction.Replace, Descriptor, """
            {"entityid":"urn:assets:Pump","entitytype":"https://types.example/devices#Pump",
             "message":"https://assets.example/message",
             "thingdescription":{"td":{"url":"https://assets.example/td","affordanceselector":"/properties/a~1b~0c"}},
             "sample":{"unit":"kPa"}}
            """);

        await Assert.That(result.Kind).IsEqualTo(RegistryResultKind.Created);
        var current = (await Send(engine, RegistryAction.Read, Descriptor)).Metadata!.RootElement;
        await Assert.That(current.GetProperty("entityid").GetString()).IsEqualTo("urn:assets:Pump");
        await Assert.That(current.GetProperty("sample").GetProperty("unit").GetString())
            .IsEqualTo("kPa");
        await Assert.That(current.GetProperty("thingdescription").GetProperty("td").GetProperty("affordanceselector").GetString())
            .IsEqualTo("/properties/a~1b~0c");
        await Assert.That(current.TryGetProperty("bundleurl", out _)).IsFalse();
    }

    [Test]
    [Arguments("Byte:255")]
    [Arguments("UInt16:65535")]
    [Arguments("UInt32:4294967295")]
    [Arguments("UInt64:18446744073709551615")]
    [Arguments("String:8J-YgA")]
    public async Task InlineOpcUaWriterRetainsTypedIdentityAndVersionFields(string publisherId)
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var result = await Send(engine, RegistryAction.Replace, Descriptor, $$$"""
            {"opcua":{
              "opcuapublisherid":"{{{publisherId}}}","opcuadatasetwriterid":65535.0,
              "opcuadatasetwritername":"Writer-A","opcuadatasetname":"Pump",
              "opcuametadatamajorversion":4294967295,"opcuametadataminorversion":0
            }}
            """);
        var writer = result.Metadata!.RootElement.GetProperty("opcua");
        await Assert.That(writer.GetProperty("opcuapublisherid").GetString()).IsEqualTo(publisherId);
        await Assert.That(writer.GetProperty("opcuadatasetwriterid").GetDecimal()).IsEqualTo(65535m);
        await Assert.That(writer.GetProperty("opcuadatasetwritername").GetString()).IsEqualTo("Writer-A");
        await Assert.That(writer.GetProperty("opcuadatasetname").GetString()).IsEqualTo("Pump");
        await Assert.That(writer.GetProperty("opcuametadatamajorversion").GetUInt32()).IsEqualTo(uint.MaxValue);
        await Assert.That(writer.GetProperty("opcuametadataminorversion").GetUInt32()).IsEqualTo(0u);
        await Assert.That(writer.TryGetProperty("url", out _)).IsFalse();
    }

    [Test]
    public async Task OpenUsdDescriptorPreservesAuthoredMappingsWithoutResolvingAnAsset()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var result = await Send(engine, RegistryAction.Replace, Descriptor + "/versions/1", """
            {"usdasset":{"scene":{"url":"https://assets.example/model.usda",
             "primpath":"/Factory/Pump","fieldmode":"byname",
             "fieldmappings":[{"field":"/a~1b~0c","prim":"Sensors/Gauge"}]}}}
            """);
        var asset = result.Metadata!.RootElement.GetProperty("usdasset").GetProperty("scene");
        await Assert.That(asset.GetProperty("primpath").GetString()).IsEqualTo("/Factory/Pump");
        var mapping = asset.GetProperty("fieldmappings")[0];
        await Assert.That(mapping.GetProperty("field").GetString()).IsEqualTo("/a~1b~0c");
        await Assert.That(mapping.GetProperty("prim").GetString()).IsEqualTo("Sensors/Gauge");
    }

    [Test]
    public async Task DescriptorCatalogHitsRequireExactDecodedIdentities()
    {
        var metadata = RegistryJson.Parse("""
            {"entityid":"urn:assets:\u0050ump","usdasset":{
              "diagram":{"url":"https://assets.example/diagram"},
              "geometry":{"url":"https://assets.example/%7E"} }}
            """).RootElement;
        await Assert.That(RegistryDomainRules.MatchesDescriptorEntity(metadata, "urn:assets:Pump")).IsTrue();
        await Assert.That(RegistryDomainRules.MatchesDescriptorEntity(metadata, "urn:assets:pump")).IsFalse();
        await Assert.That(RegistryDomainRules.MatchesDescriptorAssetUrl(metadata, "https://assets.example/%7E")).IsTrue();
        await Assert.That(RegistryDomainRules.MatchesDescriptorAssetUrl(metadata, "https://assets.example/~")).IsFalse();
    }

    [Test]
    public async Task DesignatedDescriptorComparesOnlyValidCloudEventSourcesWithoutNormalization()
    {
        var metadata = RegistryJson.Parse("""{"entityid":"https://EXAMPLE.test/\u0070ump%37"}""").RootElement;
        await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(metadata, "https://EXAMPLE.test/pump%37")).IsTrue();
        await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(metadata, "https://example.test/pump%37")).IsFalse();
        await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(metadata, "https://EXAMPLE.test/pump7")).IsFalse();
        await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(metadata, "pump7")).IsFalse();
    }

    [Test]
    [Arguments("{}", "urn:pump", "/entityid")]
    [Arguments("""{"entityid":null}""", "urn:pump", "/entityid")]
    [Arguments("""{"entityid":"urn:pump#part"}""", "urn:pump", "/entityid")]
    [Arguments("""{"entityid":"urn:pump","message":"relative"}""", "urn:other", "/message")]
    [Arguments("""{"entityid":"urn:pump"}""", "", "/source")]
    [Arguments("""{"entityid":"urn:pump"}""", "urn:bad%zz", "/source")]
    public async Task UnusableDescriptorOrEventSourceCannotEstablishAMismatch(string json, string source, string path)
    {
        var error = await Assert.That(() =>
            RegistryDomainRules.MatchesDescriptorEventSource(RegistryJson.Parse(json).RootElement, source))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task EntityIdentityMustMatchExactlyAcrossRetainedVersions()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        await Send(engine, RegistryAction.Replace, Descriptor + "/versions/first",
            """{"entityid":"urn:assets:Pump"}""");
        var error = await Assert.That(async () => await Send(engine, RegistryAction.Replace,
            Descriptor + "/versions/second", """{"entityid":"urn:assets:pump"}"""))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("mismatched_version_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Read, Descriptor + "/versions/second"), "not_found");
    }

    [Test]
    public async Task RequiredDescriptorDependenciesAreCheckedBeforeProtectedPublication()
    {
        var store = new InMemoryRegistryPersistence();
        const string first = Descriptor + "/versions/first";
        const string metadata = """{"thingdescription":{"sample":{"url":"https://assets.example/sample"}}}""";
        var checks = new List<RegistryDescriptorPublicationCheck>();
        var available = false;
        var engine = CreateDescriptorEngine(store, protect: true, validate: (input, token) =>
        {
            token.ThrowIfCancellationRequested();
            checks.Add(input);
            return ValueTask.FromResult(available);
        });

        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, first, metadata), "invalid_attribute");
        using var rejected = await store.ReadSnapshotAsync();
        await Assert.That(rejected.Generation).IsEqualTo(before.Generation);
        await ExpectCode(() => Send(engine, RegistryAction.Read, first), "not_found");
        await Assert.That(checks.Single().Version.ToXid()).IsEqualTo(first);
        await Assert.That(checks.Single().Metadata.RootElement.GetProperty("thingdescription").GetProperty("sample")
            .GetProperty("url").GetString()).IsEqualTo("https://assets.example/sample");

        available = true;
        await Assert.That((await Send(engine, RegistryAction.Replace, first, metadata)).Kind).IsEqualTo(RegistryResultKind.Created);
        available = false;
        await Send(engine, RegistryAction.Patch, first, """{"name":"Bookkeeping only"}""");
        await Assert.That(checks.Count).IsEqualTo(2);
        await Send(engine, RegistryAction.Delete, Descriptor);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, first, metadata), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Read, first), "not_found");
        await Assert.That(checks.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DescriptorDependencyFailureOrCancellationLeavesNoPartialBatch(bool cancel)
    {
        var store = new InMemoryRegistryPersistence();
        using var cancellation = new CancellationTokenSource();
        var checkedVersions = new List<string>();
        var retry = false;
        var engine = CreateDescriptorEngine(store, protect: true, validate: (input, token) =>
        {
            token.ThrowIfCancellationRequested();
            checkedVersions.Add(input.Version.VersionId!.Value);
            if (retry || checkedVersions.Count == 1) { return ValueTask.FromResult(true); }
            if (cancel) { cancellation.Cancel(); }
            return ValueTask.FromResult(cancel);
        });
        const string firstBatch = """
            {"versions":{"first":{"sample":1},"second":{"sample":2}}}
            """;
        const string retryBatch = """
            {"versions":{"first":{"sample":3},"second":{"sample":4}}}
            """;
        using var before = await store.ReadSnapshotAsync();
        ValueTask<RegistryResult> Attempt() => engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(Descriptor))
        {
            Metadata = RegistryJson.Parse(firstBatch)
        }, Writer(), cancellation.Token);
        if (cancel)
        {
            await Assert.That(async () => await Attempt()).Throws<OperationCanceledException>();
        }
        else
        {
            await ExpectCode(Attempt, "invalid_attribute");
        }
        await Assert.That(checkedVersions.OrderBy(static id => id, StringComparer.Ordinal).SequenceEqual(["first", "second"])).IsTrue();
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await ExpectCode(() => Send(engine, RegistryAction.Read, Descriptor + "/versions/first"), "not_found");
        await ExpectCode(() => Send(engine, RegistryAction.Read, Descriptor + "/versions/second"), "not_found");

        checkedVersions.Clear();
        retry = true;
        await Send(engine, RegistryAction.Patch, Descriptor, retryBatch);
        await Assert.That(checkedVersions.Count).IsEqualTo(2);
        var first = (await Send(engine, RegistryAction.Read, Descriptor + "/versions/first")).Metadata!.RootElement;
        var second = (await Send(engine, RegistryAction.Read, Descriptor + "/versions/second")).Metadata!.RootElement;
        await Assert.That(first.GetProperty("sample").GetInt32()).IsEqualTo(3);
        await Assert.That(second.GetProperty("sample").GetInt32()).IsEqualTo(4);
    }

    [Test]
    public async Task PublicationProtectionPreservesEntrySemanticsButAllowsBookkeepingAndNewVersions()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store, protect: true);
        const string first = Descriptor + "/versions/first";
        await Send(engine, RegistryAction.Replace, first,
            """{"sample":2,"entityid":"urn:assets:pump"}""");
        await Send(engine, RegistryAction.Patch, first, """{"name":"Display name"}""");
        using var before = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Patch, first,
            """{"sample":3}"""), "invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = (await Send(engine, RegistryAction.Read, first)).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("name").GetString()).IsEqualTo("Display name");
        await Assert.That(retained.GetProperty("sample").GetInt32()).IsEqualTo(2);

        var next = await Send(engine, RegistryAction.Replace, Descriptor + "/versions/second",
            """{"sample":3,"entityid":"urn:assets:pump"}""");
        await Assert.That(next.Kind).IsEqualTo(RegistryResultKind.Created);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, Descriptor, """
            {"versions":{"first":{"entityid":"urn:assets:other"},"second":{"entityid":"urn:assets:other"}}}
            """), "invalid_attribute");
        var current = (await Send(engine, RegistryAction.Read, Descriptor)).Metadata!.RootElement;
        await Assert.That(current.GetProperty("entityid").GetString()).IsEqualTo("urn:assets:pump");
    }

    [Test]
    public async Task PublicationHistoryRetainsDeepDescriptorEntriesAcrossDeletionAndReopen()
    {
        var store = new InMemoryRegistryPersistence();
        var limits = new RegistryLimits { Json = new RegistryJsonLimits { MaxDepth = 96 } };
        var engine = CreateDescriptorEngine(store, protect: true, limits: limits);
        const string first = Descriptor + "/versions/first";
        var prefix = new string('[', 70);
        var suffix = new string(']', 70);
        string Entry(string value) => """{"sample":{"value":""" + prefix + value + suffix + "}}";

        await Write(engine, Entry("1.2300e+4"));
        await Send(engine, RegistryAction.Delete, Descriptor);
        engine = CreateDescriptorEngine(store, protect: true, limits: limits);

        await ExpectCode(() => Write(engine, Entry("2")), "invalid_attribute");
        var restored = await Write(engine, Entry("1.2300e+4"));
        await Assert.That(restored.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(restored.Metadata!.RootElement.GetProperty("sample")
            .GetProperty("value").GetRawText()).IsEqualTo(prefix + "1.2300e+4" + suffix);

        ValueTask<RegistryResult> Write(RegistryEngine target, string metadata) =>
            target.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(first))
            { Metadata = RegistryJson.Parse(metadata, limits.Json) }, Writer());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PublicationHistorySurvivesDeletionAndEngineReopen(bool hadAssociation)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store, protect: true);
        const string first = Descriptor + "/versions/first";
        var original = hadAssociation
            ? """{"entityid":"urn:assets:pump"}"""
            : "{}";
        await Send(engine, RegistryAction.Replace, first, original);
        await Send(engine, RegistryAction.Delete, Descriptor);

        engine = CreateDescriptorEngine(store, protect: true);
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, Descriptor + "/versions/another",
            """{"entityid":"urn:assets:other"}"""), "invalid_attribute");
        var changedVersion = hadAssociation
            ? """{"sample":"changed","entityid":"urn:assets:pump"}"""
            : """{"sample":"changed"}""";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, first, changedVersion), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Read, Descriptor), "not_found");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var restored = await Send(engine, RegistryAction.Replace, first, original);
        await Assert.That(restored.Kind).IsEqualTo(RegistryResultKind.Created);
    }

    [Test]
    public async Task PublishedDescriptorCrossReferenceCannotPointToAnotherEntityAfterDeletion()
    {
        const string alias = "/descriptorgroups/assets/descriptors/alias";
        const string other = "/descriptorgroups/assets/descriptors/other";
        const string originalReference = """{"meta":{"xref":"/descriptorgroups/assets/descriptors/pump"}}""";
        const string replacementReference = """{"meta":{"xref":"/descriptorgroups/assets/descriptors/other"}}""";
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store, protect: true);
        await Send(engine, RegistryAction.Replace, Descriptor + "/versions/1",
            """{"entityid":"urn:assets:pump"}""");
        await Send(engine, RegistryAction.Replace, other + "/versions/1",
            """{"entityid":"urn:assets:other"}""");
        await Send(engine, RegistryAction.Replace, alias, originalReference);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias, replacementReference), "invalid_attribute");
        await Send(engine, RegistryAction.Delete, alias);

        engine = CreateDescriptorEngine(store, protect: true);
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias, replacementReference), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias + "/versions/1",
            """{"entityid":"urn:assets:other"}"""), "invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Send(engine, RegistryAction.Replace, alias, originalReference);
        var result = await Send(engine, RegistryAction.Read, alias);
        await Assert.That(result.Metadata!.RootElement.GetProperty("entityid").GetString()).IsEqualTo("urn:assets:pump");
    }

    private static RegistryEngine CreateDescriptorEngine(IRegistryPersistence store, bool protect = false,
        Func<RegistryDescriptorPublicationCheck, CancellationToken, ValueTask<bool>>? validate = null,
        RegistryLimits? limits = null) => new(new()
        {
            RegistryId = "descriptor-server-preset",
            PublicRoot = new Uri("https://registry.example"),
            Model = BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor),
            Limits = limits ?? new(),
            ProtectPublishedDescriptors = protect,
            DescriptorPublicationValidator = validate
        }, store, new PermitPolicy());

    [Test]
    [Arguments("""{"entityid":"urn:pump","entitytype":"https://types.example/Pump#motor"}""", null)]
    [Arguments("""{"entityid":"urn:pump","entitytype":null}""", null)]
    [Arguments("""{"entityid":"urn:pump","entitytype":"Pump#motor"}""", "/entitytype")]
    [Arguments("""{"entityid":"urn:pump","entitytype":42}""", "/entitytype")]
    [Arguments("""{"entitytype":"urn:machine"}""", "/entitytype")]
    [Arguments("""{"entityid":null,"entitytype":"urn:machine"}""", "/entitytype")]
    public async Task ValidatesDescriptorIdentityAndEntityType(string json, string? path)
    {
        var metadata = RegistryJson.Parse(json).RootElement;
        if (path is null)
        {
            await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(metadata, "urn:pump")).IsTrue();
            await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(metadata, "urn:Pump")).IsFalse();
            return;
        }
        var failure = await Assert.That(() => RegistryDomainRules.MatchesDescriptorEventSource(metadata, "urn:pump"))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CoreFieldsCannotReplaceDesignatedIdentity(bool explicitNull)
    {
        var metadata = RegistryJson.Parse("""
            {"descriptorid":"pump","versionid":"1","name":"urn:pump","description":"urn:pump",
             "documentation":"https://assets.example/pump","thingdescription":{"view":{"url":"https://assets.example/pump"}}
            """ + (explicitNull ? ""","entityid":null}""" : "}"));
        var failure = await Assert.That(() => RegistryDomainRules.MatchesDescriptorEventSource(metadata.RootElement, "urn:pump"))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/entityid");
        await Assert.That(RegistryDomainRules.MatchesDescriptorEntity(metadata.RootElement, "urn:pump")).IsFalse();
    }

    private const string SelectedVersion = Descriptor + "/versions/selected";
    private const string ViewVersion = "/thingdescriptiongroups/assets/thingdescriptions/pump/versions/1.0.0";
    private const string ViewUrl = "https://registry.example" + ViewVersion;
    private const string SelectedMetadata = """
        {"entityid":"urn:pump","entitytype":"urn:machine#pump","thingdescription":{"view":{
          "url":"https://registry.example/thingdescriptiongroups/assets/thingdescriptions/pump/versions/1.0.0",
          "affordanceselector":"/events/reading"}},"entries":{"manual":{"class":"example","url":"https://assets.example/manual"}}}
        """;
    private const string ViewJson = """
        {"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:pump","version":{"instance":"1.0.0"},
         "title":"Pump","securityDefinitions":{"nosec_sc":{"scheme":"nosec"}},"security":["nosec_sc"],
         "events":{"reading":{"forms":[{"href":"https://assets.example/readings"}]}}}
        """;

    private static RegistryEngine CompositeEngine(InMemoryRegistryPersistence store, StagedViews? views = null,
        Func<RegistryDescriptorPublicationCheck, CancellationToken, ValueTask<bool>>? validate = null,
        Func<RegistryDescriptorPublicationCheck, CancellationToken, ValueTask<RegistryDescriptorRetention?>>? retain = null,
        TimeProvider? clock = null)
    {
        using var descriptors = BuiltInRegistryModels.LoadSource(RegistryModelKind.Descriptor);
        using var wot = BuiltInRegistryModels.LoadSource(RegistryModelKind.Wot);
        var model = System.Text.Json.Nodes.JsonObject.Create(wot.RootElement)!;
        var groups = model["groups"]!;
        groups["descriptorgroups"] = System.Text.Json.Nodes.JsonObject.Create(
            descriptors.RootElement.GetProperty("groups").GetProperty("descriptorgroups"));
        var resource = groups["descriptorgroups"]!["resources"]!["descriptors"]!;
        resource["modelcompatiblewith"] = RegistryDomainRules.DescriptorModelUri;
        resource["maxversions"] = 2;
        return new(new()
        {
            RegistryId = "descriptor-composite",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model.ToJsonString())),
            ProtectPublishedDescriptors = true,
            ResourceValidator = views,
            DescriptorRetention = retain,
            TimeProvider = clock ?? TimeProvider.System,
            DescriptorPublicationValidator = validate
        }, store, new PermitPolicy());
    }

    // One root operation per validator: only engine-supplied candidate bytes are visible to the check.
    private sealed class StagedViews : IRegistryResourceValidator
    {
        internal Dictionary<string, RegistryJson> Documents { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<string> Formats => ["JSON-LD/1.1"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>();

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            var outcomes = new Dictionary<string, RegistryVersionValidation>(StringComparer.Ordinal);
            foreach (var version in context.Versions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var stream = version.Document.OpenRead();
                using var json = JsonDocument.Parse(stream);
                var document = json.RootElement;
                var valid = document.GetProperty("@context").ValueEquals("https://www.w3.org/2022/wot/td/v1.1") &&
                    document.GetProperty("version").GetProperty("instance").ValueEquals(version.VersionId) &&
                    document.GetProperty("title").ValueKind == JsonValueKind.String;
                if (valid)
                {
                    var group = context.GroupMetadata.RootElement.GetProperty("thingdescriptiongroupid").GetString();
                    var id = version.Metadata.RootElement.GetProperty("thingdescriptionid").GetString();
                    Documents.Add($"https://registry.example/thingdescriptiongroups/{group}/thingdescriptions/{id}/versions/{version.VersionId}",
                        RegistryJson.FromElement(document));
                }
                outcomes.Add(version.VersionId, new(valid ? RegistryValidationStatus.Valid : RegistryValidationStatus.Invalid,
                    RegistryValidationStatus.NotRequested));
            }
            return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(outcomes);
        }
    }

    private static string Publication(string metadata, string view, string version = "selected") =>
        $$$"""
        {
          "descriptorgroups":{"assets":{
            "descriptors":{"pump":{
              "versions":{"{{{version}}}":{{{metadata}}}}
            }}
          }},
          "thingdescriptiongroups":{"assets":{
            "thingdescriptions":{"pump":{
              "versions":{"1.0.0":{
                "wotid":"urn:pump","contenttype":"application/td+json","thingdescription":{{{view}}}
              }}
            }}
          }}
        }
        """;

    [Test]
    [Arguments("extension", "/entries/manual/url")]
    [Arguments("dependency", "/thingdescription/view/url")]
    [Arguments("selector", "/affordanceselector")]
    public async Task RootPostChecksWholeDescriptorAndStagedAffordanceBeforeAtomicPublication(string fault, string path)
    {
        var store = new InMemoryRegistryPersistence();
        using var initial = await store.ReadSnapshotAsync();
        var trace = new List<string>();
        string? diagnostic = null;
        async ValueTask<RegistryResult> Publish(string metadata, string view)
        {
            var views = new StagedViews();
            var engine = CompositeEngine(store, views, async (input, token) =>
            {
                using var snapshot = await store.ReadSnapshotAsync(token);
                await Assert.That(snapshot.Generation).IsEqualTo(initial.Generation);
                await Assert.That(snapshot.Find(SelectedVersion)).IsNull();
                await Assert.That(snapshot.Find(ViewVersion)).IsNull();
                await Assert.That(input.Version.ToXid()).IsEqualTo(SelectedVersion);
                await Assert.That(views.Documents.Keys.Single()).IsEqualTo(ViewUrl);
                try
                {
                    trace.Add("extension");
                    RegistryDomainRules.ValidateDescriptorBundleMetadata(input.Metadata.RootElement, token);
                    var entry = RegistryDomainRules.SelectDescriptorThingDescription(input.Metadata, "view", token).Entry;
                    trace.Add("dependency");
                    if (!views.Documents.TryGetValue(entry.GetProperty("url").GetString()!, out var td))
                    {
                        diagnostic = "/thingdescription/view/url";
                        return false;
                    }
                    trace.Add("selector");
                    RegistryDomainRules.ValidateDescriptorAffordance(entry, td.RootElement);
                    return true;
                }
                catch (RegistryException error)
                {
                    diagnostic = error.Diagnostic.Path;
                    return false;
                }
            });
            return await Send(engine, RegistryAction.Post, "/", Publication(metadata, view));
        }

        var invalid = fault switch
        {
            "extension" => SelectedMetadata.Replace("https://assets.example/manual", "relative", StringComparison.Ordinal),
            "dependency" => SelectedMetadata.Replace("1.0.0", "2.0.0", StringComparison.Ordinal),
            _ => SelectedMetadata
        };
        var candidate = fault == "selector" ? ViewJson.Replace("reading\"", "other\"", StringComparison.Ordinal) : ViewJson;
        await ExpectCode(() => Publish(invalid, candidate), "invalid_attribute");
        await Assert.That(diagnostic).IsEqualTo(path);
        await Assert.That(string.Join(',', trace)).IsEqualTo(fault switch
        {
            "extension" => "extension",
            "dependency" => "extension,dependency",
            _ => "extension,dependency,selector"
        });
        using var rejected = await store.ReadSnapshotAsync();
        await Assert.That(rejected.Generation).IsEqualTo(initial.Generation);
        var reader = CompositeEngine(store);
        await ExpectCode(() => Send(reader, RegistryAction.Read, SelectedVersion), "not_found");
        await ExpectCode(() => Send(reader, RegistryAction.Read, ViewVersion), "not_found");

        trace.Clear();
        await Publish(SelectedMetadata, ViewJson);
        await Assert.That(trace.SequenceEqual(["extension", "dependency", "selector"])).IsTrue();
        var published = (await Send(reader, RegistryAction.Read, SelectedVersion)).Metadata!;
        var selected = RegistryDomainRules.SelectDescriptorThingDescription(published);
        await Assert.That(selected.Entry.GetProperty("url").GetString()).IsEqualTo(ViewUrl);
        using var bytes = (await Send(reader, RegistryAction.Read, ViewVersion)).Document!.OpenRead();
        using var td = await JsonDocument.ParseAsync(bytes);
        var reading = RegistryDomainRules.SelectDescriptorAffordance(selected.Entry, td.RootElement);
        await Assert.That(reading!.Value.GetProperty("forms")[0].GetProperty("href").GetString())
            .IsEqualTo("https://assets.example/readings");
    }

    [Test]
    public async Task EnrolledDescriptorProtectsExactLocalDocumentsAndPublisherPinsUntilExpiry()
    {
        var clock = new RegistryDeprecationLifecycleTests.RemovalClock();
        var until = clock.Utc.AddDays(7);
        var store = new InMemoryRegistryPersistence();
        const string models = "/thingmodelgroups/assets/thingmodels";
        static string ModelVersion(string id) => models + "/" + id + "/versions/1.0.0";
        var dependencies = new[] { RegistryPath.Parse(ModelVersion("direct")), RegistryPath.Parse(ModelVersion("transitive")) };
        var engine = CompositeEngine(store, clock: clock, retain: (check, _) =>
            ValueTask.FromResult<RegistryDescriptorRetention?>(check.Version.ToXid() == SelectedVersion
                ? new(until, dependencies) : null));
        foreach (var id in new[] { "direct", "transitive", "listed", "unpinned" })
        {
            await Send(engine, RegistryAction.Replace, ModelVersion(id) + "$details", $$$"""
                {"wotid":"urn:{{{id}}}","contenttype":"application/tm+json","thingmodel":{
                 "@context":"https://www.w3.org/2022/wot/td/v1.1","@type":"tm:ThingModel",
                 "id":"urn:{{{id}}}","version":{"model":"1.0.0"},"title":"Pump"}}
                """);
        }
        await Send(engine, RegistryAction.Patch, models + "/unpinned/meta", """{"defaultversionid":"1.0.0"}""");
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(SelectedMetadata)!;
        metadata["thingmodel"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"floating":{"url":"https://registry.example/thingmodelgroups/assets/thingmodels/unpinned"},
             "remote":{"url":"https://remote.example/thingmodelgroups/assets/thingmodels/remote/versions/1.0.0"}}
            """);
        metadata["entries"]!["listed"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"class":"thingmodel","url":"https://REGISTRY.example:443/thingmodelgroups/assets/thingmodels/listed/versions/1.0.0"}
            """);
        await Send(engine, RegistryAction.Post, "/", Publication(metadata.ToJsonString(), ViewJson));
        var bytes = (await Send(engine, RegistryAction.Read, ViewVersion)).Document!;
        using var original = bytes.OpenRead();
        using var baseline = new MemoryStream();
        await original.CopyToAsync(baseline);
        engine = CompositeEngine(store, clock: clock);
        using var before = await store.ReadSnapshotAsync();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var path in new[] { SelectedVersion, Descriptor, ViewVersion, "/thingdescriptiongroups/assets",
            ModelVersion("direct"), ModelVersion("transitive"), ModelVersion("listed"), models + "/direct" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Delete, path), "policy_denied");
        }
        await ExpectCode(() => Send(engine, RegistryAction.Delete, models, """{"unpinned":{},"transitive":{}}"""), "policy_denied");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, ViewVersion + "$details",
            """{"thingdescription":{"id":"urn:pump","version":{"instance":"1.0.0"},"title":"Changed"}}"""), "policy_denied");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, ViewVersion + "$details",
            """{"contenttype":"application/td+json; charset=utf-8"}"""), "policy_denied");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var inventory = after.Find("$descriptor-retention" + SelectedVersion)!.Metadata.RootElement;
        await Assert.That(inventory.GetProperty("registry").GetString()).IsEqualTo("https://registry.example");
        await Assert.That(inventory.GetProperty("versions").EnumerateArray().Select(item => item.GetString()!))
            .IsEquivalentTo([ViewVersion, ModelVersion("direct"), ModelVersion("transitive"), ModelVersion("listed")], StringComparer.Ordinal);
        await Send(engine, RegistryAction.Delete, models + "/unpinned");
        clock.Utc = until.AddTicks(-1);
        await ExpectCode(() => Send(engine, RegistryAction.Delete, ViewVersion), "policy_denied");
        using var replay = (await Send(engine, RegistryAction.Read, ViewVersion)).Document!.OpenRead();
        using var retained = new MemoryStream();
        await replay.CopyToAsync(retained);
        await Assert.That(retained.ToArray().SequenceEqual(baseline.ToArray())).IsTrue();
        clock.Utc = until;
        await Send(engine, RegistryAction.Delete, SelectedVersion);
        await Send(engine, RegistryAction.Delete, ViewVersion);
        await Send(engine, RegistryAction.Delete, models);
    }

    [Test]
    [Arguments("missing")]
    [Arguments("resource")]
    [Arguments("wrong-kind")]
    [Arguments("expired")]
    [Arguments("missing-direct")]
    public async Task InvalidRetentionInventoryAbortsBothDescriptorAndStagedThingDescription(string scenario)
    {
        var store = new InMemoryRegistryPersistence();
        var clock = new RegistryDeprecationLifecycleTests.RemovalClock();
        RegistryPath[] dependencies = scenario switch
        {
            "missing" => [RegistryPath.Parse("/thingmodelgroups/assets/thingmodels/absent/versions/1.0.0")],
            "resource" => [RegistryPath.Parse("/thingmodelgroups/assets/thingmodels/absent")],
            "wrong-kind" => [RegistryPath.Parse(ViewVersion)],
            _ => []
        };
        var engine = CompositeEngine(store, clock: clock, retain: (_, _) =>
            ValueTask.FromResult<RegistryDescriptorRetention?>(new(
                scenario == "expired" ? clock.Utc : clock.Utc.AddDays(1), dependencies)));
        var metadata = scenario == "missing-direct"
            ? SelectedMetadata.Replace("1.0.0", "2.0.0", StringComparison.Ordinal) : SelectedMetadata;
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/", Publication(metadata, ViewJson)), "invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(after.Find(SelectedVersion)).IsNull();
        await Assert.That(after.Find(ViewVersion)).IsNull();
        await Assert.That(after.Find("$descriptor-pin" + ViewVersion)).IsNull();
        await Assert.That(await engine.ReadEventBatchesAsync(Writer())).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SharedPinUsesTheLatestDeadlineAndBlocksDescriptorPruning(bool shorterFirst)
    {
        var store = new InMemoryRegistryPersistence();
        var clock = new RegistryDeprecationLifecycleTests.RemovalClock();
        var start = clock.Utc;
        var engine = CompositeEngine(store, clock: clock, retain: (input, _) =>
            ValueTask.FromResult<RegistryDescriptorRetention?>(new(start.AddDays(
                (input.Version.ToXid() == SelectedVersion) == shorterFirst ? 1 : 2), [])));
        await Send(engine, RegistryAction.Post, "/", Publication(SelectedMetadata, ViewJson));
        await Send(engine, RegistryAction.Replace, Descriptor + "/versions/second", SelectedMetadata);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, Descriptor + "/versions/third", SelectedMetadata), "policy_denied");
        await ExpectCode(() => Send(engine, RegistryAction.Read, Descriptor + "/versions/third"), "not_found");
        clock.Utc = start.AddDays(1);
        await Send(engine, RegistryAction.Delete, shorterFirst ? SelectedVersion : Descriptor + "/versions/second");
        await ExpectCode(() => Send(engine, RegistryAction.Delete, ViewVersion), "policy_denied");
        clock.Utc = start.AddDays(2);
        await Send(engine, RegistryAction.Delete, ViewVersion);
    }

    [Test]
    public async Task ReplayPreservesSelectedEvidenceAcrossLifecycle()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CompositeEngine(store);
        const string other = """{"entityid":"urn:pump","entitytype":"urn:machine#other"}""";
        await Send(engine, RegistryAction.Post, "/", Publication(other, ViewJson, "old"));
        await Send(engine, RegistryAction.Replace, SelectedVersion, SelectedMetadata);
        var original = await Replay();
        await Assert.That(original.Type).IsEqualTo("urn:machine#pump");
        await Assert.That(original.Bytes.Length).IsGreaterThan(0);
        await Send(engine, RegistryAction.Patch, Descriptor + "/meta", """{"defaultversionid":"old"}""");
        var changed = (await Send(engine, RegistryAction.Read, Descriptor)).Metadata!.RootElement;
        await Assert.That(changed.GetProperty("versionid").GetString()).IsEqualTo("old");
        await CheckReplay();
        await Send(engine, RegistryAction.Patch, Descriptor + "/meta", """{"defaultversionsticky":false}""");
        await Send(engine, RegistryAction.Replace, Descriptor + "/versions/latest", other);
        await ExpectCode(() => Send(engine, RegistryAction.Read, Descriptor + "/versions/old"), "not_found");
        var latest = (await Send(engine, RegistryAction.Read, Descriptor)).Metadata!.RootElement;
        await Assert.That(latest.GetProperty("versionid").GetString()).IsEqualTo("latest");
        await CheckReplay();
        await Send(engine, RegistryAction.Delete, Descriptor + "/versions/latest");
        await CheckReplay();
        engine = CompositeEngine(store);
        await CheckReplay();
        await Send(engine, RegistryAction.Delete, Descriptor);
        engine = CompositeEngine(store);
        await ExpectCode(() => Send(engine, RegistryAction.Read, SelectedVersion), "not_found");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, SelectedVersion, other), "invalid_attribute");

        async Task CheckReplay()
        {
            var replay = await Replay();
            await Assert.That(replay.Type).IsEqualTo(original.Type);
            await Assert.That(replay.Entry).IsEqualTo(original.Entry);
            await Assert.That(replay.Bytes.SequenceEqual(original.Bytes)).IsTrue();
        }

        async Task<(string Type, string Entry, byte[] Bytes)> Replay()
        {
            var metadata = (await Send(engine, RegistryAction.Read, SelectedVersion)).Metadata!;
            await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(metadata.RootElement, "urn:pump")).IsTrue();
            var entry = RegistryDomainRules.SelectDescriptorThingDescription(metadata, "view").Entry;
            var url = entry.GetProperty("url").GetString()!;
            await Assert.That(url).IsEqualTo(ViewUrl);
            using var stream = (await Send(engine, RegistryAction.Read, new Uri(url).AbsolutePath)).Document!.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            var document = RegistryJson.Parse(bytes.ToArray());
            RegistryDomainRules.ValidateDescriptorAffordance(entry, document.RootElement);
            return (metadata.RootElement.GetProperty("entitytype").GetString()!, entry.GetRawText(), bytes.ToArray());
        }
    }
}
