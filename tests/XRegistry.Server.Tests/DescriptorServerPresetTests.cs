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
        var metadata = RegistryJson.Parse("""
            {"entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/tm","type":"pump.read.v1"},
              "writer":{"class":"opcuawriter","opcuadatasetwriterid":17,"opcuadatasetname":"Pump"},
              "other":{"class":"opcuawriter","opcuadatasetwriterid":18},
              "schema":{"class":"schema","url":"https://assets.example/schema"}
            }}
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
                metadata, envelope, context, "UInt16", namedWriterEntry: "other")).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/identity/opcuadatasetwriterid");
            return;
        }
        var binding = RegistryDomainRules.ResolveDescriptorOpcUaWotJsonBinding(metadata, envelope, context, "UInt16",
            namedWriterEntry: "writer");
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
            {"entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/tm","type":"pump.read.v1"},
              "writer":{"class":"opcuawriter","opcuadatasetwriterid":17{{{writerMinor}}}}
            }}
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
            {"entries":{"tm":{"class":"thingmodel","url":"https://assets.example/tm","type":"pump.read.v1"}}}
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
            {"entries":{"tm":{"class":"thingmodel","url":"https://assets.example/tm","type":"pump.read.v1"}}}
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
    [Arguments(false, null, "urn:schema:pump", "/entries/writer/opcuametadataminorversion")]
    [Arguments(true, null, null, "/entries/writer/opcuametadataminorversion")]
    [Arguments(true, 0U, null, "/opcuametadatamajorversion")]
    public async Task OpcUaPublicationWithSchemaRejectsVersionFieldsOutsideThePayload(bool bundledSchema, uint? major,
        string? dataschema, string? errorPath)
    {
        var metadata = RegistryJson.Parse("""
            {"entries":{"writer":{"class":"opcuawriter","opcuametadataminorversion":0}
            """ + (bundledSchema ? ""","schema":{"class":"schema","url":"https://assets.example/schema"}""" : "") + "}}");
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
    public async Task OpcUaPublicationChecksOnlyTheNamedWriterAndHonorsExplicitSchemaPrecedence()
    {
        var metadata = RegistryJson.Parse("""
            {"entries":{
              "selected":{"class":"opcuawriter"},
              "other":{"class":"opcuawriter","opcuametadatamajorversion":4294967295},
              "first":{"class":"schema","url":"https://assets.example/a"},
              "second":{"class":"schema","url":"https://assets.example/b"}
            }}
            """);
        RegistryDomainRules.ValidateDescriptorOpcUaPublicationMetadata(metadata, dataschema: "urn:schema:pump",
            namedSchemaEntry: "not_found", namedWriterEntry: "selected");
        var failure = await Assert.That(() =>
            RegistryDomainRules.ValidateDescriptorOpcUaPublicationMetadata(metadata, namedWriterEntry: "selected"))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/entries");
    }

    [Test]
    public async Task CombinesOnlyTheSelectedWriterVersionsAcrossTheFullUInt32Range()
    {
        var metadata = RegistryJson.Parse("""
            {"entries":{
              "selected":{"class":"opcuawriter","opcuadatasetname":"Pump","opcuametadatamajorversion":4.294967295e9},
              "other":{"class":"opcuawriter","opcuadatasetname":"Other","opcuametadataminorversion":99}
            }}
            """);
        var result = RegistryDomainRules.ResolveDescriptorOpcUaDataSetMetadata(metadata,
            eventMajorVersion: uint.MaxValue, eventMinorVersion: 0, nativeDataSetName: "Pump", namedEntry: "selected");
        await Assert.That(result).IsEqualTo(new DescriptorOpcUaDataSetMetadata("Pump", uint.MaxValue, 0));
        var partial = RegistryDomainRules.ResolveDescriptorOpcUaDataSetMetadata(metadata, namedEntry: "selected");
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
            {"entries":{"writer":{"class":"opcuawriter","opcuadatasetname":"Pump",
               "opcuametadatamajorversion":4294967295,"opcuametadataminorversion":0}}}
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
        var identity = RegistryDomainRules.ResolveDescriptorOpcUaWriterIdentity(RegistryJson.Parse("""{"entries":{}}"""),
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
    public async Task ReconcilesExactNativeWriterIdentityFromOnlyTheNamedEntry()
    {
        var metadata = RegistryJson.Parse("""
            {"entries":{
              "selected":{"class":"opcuawriter","opcuapublisherid":"UInt16:12","opcuadatasetwriterid":1.7e1},
              "other":{"class":"opcuawriter","opcuapublisherid":"UInt16:99","opcuadatasetwriterid":20}
            }}
            """);
        var checkedNames = new List<string>();
        var identity = RegistryDomainRules.ResolveDescriptorOpcUaWriterIdentity(metadata,
            source: new(WriterName: "Pump"), native: new("UInt16:12", 17), namedEntry: "selected",
            matchesConfiguredWriter: (publisher, id, name) =>
            {
                checkedNames.Add(name);
                return publisher == "UInt16:12" && id == 17 && name == "Pump";
            });
        await Assert.That(identity).IsEqualTo(new DescriptorOpcUaWriterIdentity("UInt16:12", 17, "Pump"));
        await Assert.That(checkedNames.Single()).IsEqualTo("Pump");
    }

    [Test]
    [Arguments(null, "UInt16:12", 17, "Pump", "/entries")]
    [Arguments("absent", "UInt16:12", 17, "Pump", "/entries")]
    [Arguments("selected", "UInt32:12", 17, "Pump", "/identity/opcuapublisherid")]
    [Arguments("selected", "UInt16:12", 18, "Pump", "/identity/opcuadatasetwriterid")]
    [Arguments("selected", "UInt16:12", 17, "pump", "/identity/opcuadatasetwritername")]
    [Arguments("selected", "UInt16:012", 17, "Pump", "/native/opcuapublisherid")]
    public async Task RejectsAmbiguityAndMismatchedOrInvalidNativeWriterIdentity(string? entry, string publisher,
        int writerId, string name, string path)
    {
        var metadata = RegistryJson.Parse("""
            {"entries":{
              "selected":{"class":"opcuawriter","opcuapublisherid":"UInt16:12",
                          "opcuadatasetwriterid":17,"opcuadatasetwritername":"Pump"},
              "other":{"class":"opcuawriter"}
            }}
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
        var metadata = RegistryJson.Parse("""{"entries":{}}""");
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
            {"entries":{
              "first":{"class":"schema","url":"https://assets.example/schema/first"},
              "second":{"class":"schema","url":"https://assets.example/schema/second"},
              "tm":{"class":"thingmodel","url":"https://assets.example/tm","affordanceselector":"/events/reading"}
            }}
            """);
        var selected = RegistryDomainRules.SelectDescriptorWotPayloadSchema(metadata, authored, namedEntry: "not_found", required: true);
        await Assert.That(selected!.Url).IsEqualTo(authored);
        await Assert.That(selected.EntryName).IsNull();
        var malformed = RegistryJson.Parse("""
            {"entries":{"tm":{"class":"thingmodel","url":"https://assets.example/tm","affordanceselector":"#/events/reading"}}}
            """);
        var error = await Assert.That(() => RegistryDomainRules.SelectDescriptorWotPayloadSchema(malformed, authored))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/entries/tm/affordanceselector");
    }

    [Test]
    public async Task SelectsTheNamedOrSoleDescriptorSchemaWithoutRedirectingOrNormalizingItsUrl()
    {
        var one = RegistryJson.Parse("""
            {"entries":{"schema":{"class":"schema","url":"https://assets.example/schema%2Fv1"},
                        "contract":{"class":"example"}}}
            """);
        var sole = RegistryDomainRules.SelectDescriptorWotPayloadSchema(one, required: true);
        await Assert.That(sole).IsEqualTo(new DescriptorWotPayloadSchema("https://assets.example/schema%2Fv1", "schema"));

        var many = RegistryJson.Parse("""
            {"entries":{"first":{"class":"schema","url":"https://assets.example/one"},
                        "second":{"class":"schema","url":"https://assets.example/two"}}}
            """);
        var named = RegistryDomainRules.SelectDescriptorWotPayloadSchema(many, namedEntry: "second");
        await Assert.That(named).IsEqualTo(new DescriptorWotPayloadSchema("https://assets.example/two", "second"));
        await Assert.That(RegistryDomainRules.SelectDescriptorWotPayloadSchema(RegistryJson.Parse("""{"entries":{}}"""))).IsNull();
    }

    [Test]
    [Arguments(null, null, false, "entries")]
    [Arguments(null, "missing", false, "entries")]
    [Arguments(null, "FIRST", false, "entries")]
    [Arguments(null, "inline", false, "entries")]
    [Arguments(null, null, true, "entries")]
    [Arguments("relative/schema", "first", false, "dataschema")]
    [Arguments("", "first", false, "dataschema")]
    public async Task RejectsAmbiguousRequiredMissingAndInvalidSchemaInputsWithoutFallback(string? dataschema,
        string? named, bool required, string path)
    {
        var metadata = RegistryJson.Parse(required ? """{"entries":{}}""" : """
            {"entries":{"first":{"class":"schema","url":"https://assets.example/one"},
                        "second":{"class":"schema","url":"https://assets.example/two"},
                        "inline":{"class":"example"}}}
            """);
        var error = await Assert.That(() =>
            RegistryDomainRules.SelectDescriptorWotPayloadSchema(metadata, dataschema, named, required))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/" + path);
    }

    [Test]
    [Arguments("""{"entries":{"bad/name":{"class":"custom"}}}""")]
    [Arguments("""{"entries":{},"entitytype":"urn:types:pump"}""")]
    [Arguments("""{"entries":{},"entityid":"urn:assets:pump#part"}""")]
    [Arguments("""{"entries":{"record":{"class":"schema"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingdescription"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingdescription","url":"https://assets.example/td","affordanceselector":""}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingdescription","url":"https://assets.example/td","affordanceselector":"#/properties/a"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingmodel","url":"https://assets.example/tm","affordanceselector":"/actions/a~2"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingmodel","url":"https://assets.example/tm","affordanceselector":"/actions/a/b"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingmodel","url":"https://assets.example/tm","planurl":"https://assets.example/plan#part"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingmodel","url":"https://assets.example/tm","type":"models.pump.v01"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingmodel","url":"https://assets.example/tm","type":"models..pump.v1"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingmodel","url":"https://assets.example/tm","type":"models.pump-v1.v2"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"thingmodel","url":"https://assets.example/tm","type":1}}}""")]
    [Arguments("""{"entries":{"record":{"class":"usdasset"}}}""")]
    [Arguments("""{"entries":{"asset":{"class":"usdasset","url":"https://assets.example/model","fieldmode":"byname"}}}""")]
    [Arguments("""{"entries":{"asset":{"class":"usdasset","url":"https://assets.example/model","primpath":"/Root.prop"}}}""")]
    [Arguments("""{"entries":{"asset":{"class":"usdasset","url":"https://assets.example/model","primpath":"/Root{variant=x}"}}}""")]
    [Arguments("""{"entries":{"asset":{"class":"usdasset","url":"https://assets.example/model","primpath":"/Root","fieldmappings":[{"field":"/a","prim":"../Other"}]}}}""")]
    [Arguments("""{"entries":{"asset":{"class":"usdasset","url":"https://assets.example/model","primpath":"/Root","fieldmappings":[{"field":"/a~2","prim":"Gauge"}]}}}""")]
    [Arguments("""{"entries":{"asset":{"class":"usdasset","url":"https://assets.example/model","primpath":"/Root","fieldmappings":[{"field":"/a","prim":"Gauge"},{"field":"/a","prim":"Dial"}]}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","url":"https://assets.example/writer"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuapublisherid":"Byte:256"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuapublisherid":"UInt16:01"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuapublisherid":"UInt32:1\u0000"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuapublisherid":"UInt64:0"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuapublisherid":"UInt64:18446744073709551616"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuapublisherid":"String:Zg=="}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuapublisherid":"String:Zh"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuapublisherid":"String:_w"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuadatasetwriterid":0}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuadatasetwriterid":65536}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuadatasetwriterid":1.1}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuadatasetwritername":""}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuadatasetname":42}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuametadatamajorversion":4294967296}}}""")]
    [Arguments("""{"entries":{"record":{"class":"opcuawriter","opcuametadataminorversion":-1}}}""")]
    [Arguments("""{"entries":{"record":{"class":"schema","url":"ftp://assets.example/schema"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"schema","url":"https://assets.example/schema#part"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"schema","url":"https://fixture-user@assets.example/schema"}}}""")]
    [Arguments("""{"entries":{"record":{"class":"custom","url":null}}}""")]
    [Arguments("""{"entries":{"record":{"class":"custom","document":{"content":null}}}}""")]
    [Arguments("""{"entries":{"record":{"class":"custom","document":null}}}""")]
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
    [Arguments("""{"references":{"schema":"https://assets.example/schema"}}""")]
    [Arguments("""{"data":{"schema":{"class":"schema","url":"https://assets.example/schema"}}}""")]
    [Arguments("""{"affordanceselector":"/events/reading"}""")]
    [Arguments("""{"entries":{"record":{}}}""")]
    [Arguments("""{"entries":{"record":{"class":null}}}""")]
    public async Task RequiredDescriptorFieldsCannotBeOmittedOrSuppliedByLegacyFields(string payload)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store);
        using var before = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, Descriptor, payload), "required_attribute_missing");

        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
    }

    [Test]
    public async Task PortableDescriptorValidatorRejectsDuplicateEntryNames()
    {
        using var metadata = JsonDocument.Parse("""
            {"entries":{"sensor":{"class":"schema","url":"https://assets.example/one"},
                        "sensor":{"class":"schema","url":"https://assets.example/two"}}}
            """);

        var error = await Assert.That(() => RegistryDomainRules.ValidateDescriptorMetadata(metadata.RootElement))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/entries/sensor");
    }

    [Test]
    public async Task ClientBundleUrlIsIgnoredOnCreateAndPatch()
    {
        const string version = Descriptor + "/versions/1";
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var created = await Send(engine, RegistryAction.Replace, version, """
            {"entries":{},"bundleurl":"https://assets.example/client-create"}
            """);
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(created.Metadata!.RootElement.TryGetProperty("bundleurl", out _)).IsFalse();

        var updated = await Send(engine, RegistryAction.Patch, version, """
            {"description":"updated","bundleurl":"https://assets.example/client-patch"}
            """);
        await Assert.That(updated.Metadata!.RootElement.TryGetProperty("bundleurl", out _)).IsFalse();

        var stored = (await Send(engine, RegistryAction.Read, version)).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("description").GetString()).IsEqualTo("updated");
        await Assert.That(stored.TryGetProperty("bundleurl", out _)).IsFalse();
    }

    [Test]
    public async Task WoTEventBindingRequiresAnExactUniqueOrExplicitlyNamedThingModel()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var result = await Send(engine, RegistryAction.Replace, Descriptor, """
            {"entries":{
              "td":{"class":"thingdescription","url":"https://assets.example/td","type":"models.unique.v1"},
              "one":{"class":"thingmodel","url":"https://assets.example/one","type":"models.Pump.v1"},
              "two":{"class":"thingmodel","url":"https://assets.example/two","type":"models.Pump.v1",
                "affordanceselector":"/events/reading"},
              "unique":{"class":"thingmodel","url":"https://assets.example/unique","type":"models.unique.v1"}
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
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/entries");
            await Assert.That(failure.Diagnostic.Message.Contains(detail, StringComparison.Ordinal)).IsTrue();
        }
    }

    [Test]
    public async Task DescriptorPatchReplacesEntriesAndRejectsDeletingARequiredLink()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store);
        await Send(engine, RegistryAction.Replace, Descriptor, """
            {"entries":{"schema":{"class":"schema","url":"https://assets.example/schema"},
                        "inline":{"class":"custom","unit":"kPa"}}}
            """);
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, Descriptor,
            """{"entries":{"schema":{"class":"schema","url":null}}}"""), "invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);

        var updated = await Send(engine, RegistryAction.Patch, Descriptor,
            """{"entries":{"inline":{"class":"custom","unit":"Pa"}}}""");
        var entries = updated.Metadata!.RootElement.GetProperty("entries");
        await Assert.That(entries.EnumerateObject().Count()).IsEqualTo(1);
        await Assert.That(entries.GetProperty("inline").GetProperty("unit").GetString()).IsEqualTo("Pa");
    }

    [Test]
    public async Task MetadataOnlyDescriptorPreservesPortableFieldsWithoutAdvertisingABundle()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        var result = await Send(engine, RegistryAction.Replace, Descriptor, """
            {"entityid":"urn:assets:Pump","entitytype":"https://types.example/devices#Pump",
             "entries":{"record":{"class":"schema","url":"https://assets.example/schema"},
                        "td":{"class":"thingdescription","url":"https://assets.example/td","affordanceselector":"/properties/a~1b~0c"},
                        "inline":{"class":"custom","unit":"kPa"}}}
            """);

        await Assert.That(result.Kind).IsEqualTo(RegistryResultKind.Created);
        var current = (await Send(engine, RegistryAction.Read, Descriptor)).Metadata!.RootElement;
        await Assert.That(current.GetProperty("entityid").GetString()).IsEqualTo("urn:assets:Pump");
        await Assert.That(current.GetProperty("entries").GetProperty("inline").GetProperty("unit").GetString())
            .IsEqualTo("kPa");
        await Assert.That(current.GetProperty("entries").GetProperty("td").GetProperty("affordanceselector").GetString())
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
            {"entries":{"writer":{
              "class":"opcuawriter","opcuapublisherid":"{{{publisherId}}}","opcuadatasetwriterid":65535.0,
              "opcuadatasetwritername":"Writer-A","opcuadatasetname":"Pump",
              "opcuametadatamajorversion":4294967295,"opcuametadataminorversion":0
            },"optional":{"class":"opcuawriter"}} }
            """);
        var writer = result.Metadata!.RootElement.GetProperty("entries").GetProperty("writer");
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
            {"entries":{"scene":{"class":"usdasset","url":"https://assets.example/model.usda",
             "primpath":"/Factory/Pump","fieldmode":"byname",
             "fieldmappings":[{"field":"/a~1b~0c","prim":"Sensors/Gauge"}]}}}
            """);
        var asset = result.Metadata!.RootElement.GetProperty("entries").GetProperty("scene");
        await Assert.That(asset.GetProperty("primpath").GetString()).IsEqualTo("/Factory/Pump");
        var mapping = asset.GetProperty("fieldmappings")[0];
        await Assert.That(mapping.GetProperty("field").GetString()).IsEqualTo("/a~1b~0c");
        await Assert.That(mapping.GetProperty("prim").GetString()).IsEqualTo("Sensors/Gauge");
    }

    [Test]
    public async Task EntityIdentityMustMatchExactlyAcrossRetainedVersions()
    {
        var engine = CreateDescriptorEngine(new InMemoryRegistryPersistence());
        await Send(engine, RegistryAction.Replace, Descriptor + "/versions/first",
            """{"entries":{},"entityid":"urn:assets:Pump"}""");
        var error = await Assert.That(async () => await Send(engine, RegistryAction.Replace,
            Descriptor + "/versions/second", """{"entries":{},"entityid":"urn:assets:pump"}"""))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("mismatched_version_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Read, Descriptor + "/versions/second"), "not_found");
    }

    [Test]
    public async Task RequiredDescriptorDependenciesAreCheckedBeforeProtectedPublication()
    {
        var store = new InMemoryRegistryPersistence();
        const string first = Descriptor + "/versions/first";
        const string metadata = """{"entries":{"sample":{"class":"example","url":"https://assets.example/sample"}}}""";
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
        await Assert.That(checks.Single().Metadata.RootElement.GetProperty("entries").GetProperty("sample")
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
            {"versions":{"first":{"entries":{"sample":{"class":"example","value":1}}},
                         "second":{"entries":{"sample":{"class":"example","value":2}}}}}
            """;
        const string retryBatch = """
            {"versions":{"first":{"entries":{"sample":{"class":"example","value":3}}},
                         "second":{"entries":{"sample":{"class":"example","value":4}}}}}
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
        await Assert.That(first.GetProperty("entries").GetProperty("sample").GetProperty("value").GetInt32()).IsEqualTo(3);
        await Assert.That(second.GetProperty("entries").GetProperty("sample").GetProperty("value").GetInt32()).IsEqualTo(4);
    }

    [Test]
    public async Task PublicationProtectionPreservesEntrySemanticsButAllowsBookkeepingAndNewVersions()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDescriptorEngine(store, protect: true);
        const string first = Descriptor + "/versions/first";
        await Send(engine, RegistryAction.Replace, first,
            """{"entries":{"sample":{"class":"example","value":2}},"entityid":"urn:assets:pump"}""");
        await Send(engine, RegistryAction.Patch, first, """{"name":"Display name"}""");
        using var before = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Patch, first,
            """{"entries":{"sample":{"class":"example","value":3}}}"""), "invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = (await Send(engine, RegistryAction.Read, first)).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("name").GetString()).IsEqualTo("Display name");
        await Assert.That(retained.GetProperty("entries").GetProperty("sample").GetProperty("value").GetInt32()).IsEqualTo(2);

        var next = await Send(engine, RegistryAction.Replace, Descriptor + "/versions/second",
            """{"entries":{"sample":{"class":"example","value":3}},"entityid":"urn:assets:pump"}""");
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
        string Entry(string value) => """{"entries":{"sample":{"class":"example","value":""" + prefix + value + suffix + "}}}";

        await Write(engine, Entry("1.2300e+4"));
        await Send(engine, RegistryAction.Delete, Descriptor);
        engine = CreateDescriptorEngine(store, protect: true, limits: limits);

        await ExpectCode(() => Write(engine, Entry("2")), "invalid_attribute");
        var restored = await Write(engine, Entry("1.2300e+4"));
        await Assert.That(restored.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(restored.Metadata!.RootElement.GetProperty("entries").GetProperty("sample")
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
            ? """{"entries":{},"entityid":"urn:assets:pump"}"""
            : """{"entries":{}}""";
        await Send(engine, RegistryAction.Replace, first, original);
        await Send(engine, RegistryAction.Delete, Descriptor);

        engine = CreateDescriptorEngine(store, protect: true);
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, Descriptor + "/versions/another",
            """{"entries":{},"entityid":"urn:assets:other"}"""), "invalid_attribute");
        var changedVersion = hadAssociation
            ? """{"entries":{"sample":{"class":"example"}},"entityid":"urn:assets:pump"}"""
            : """{"entries":{"sample":{"class":"example"}}}""";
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
            """{"entries":{},"entityid":"urn:assets:pump"}""");
        await Send(engine, RegistryAction.Replace, other + "/versions/1",
            """{"entries":{},"entityid":"urn:assets:other"}""");
        await Send(engine, RegistryAction.Replace, alias, originalReference);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias, replacementReference), "invalid_attribute");
        await Send(engine, RegistryAction.Delete, alias);

        engine = CreateDescriptorEngine(store, protect: true);
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias, replacementReference), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias + "/versions/1",
            """{"entries":{},"entityid":"urn:assets:other"}"""), "invalid_attribute");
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
}
