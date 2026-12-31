// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;
using XRegistry.Federation;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class DescriptorBundleHttpTests
{
    private const string Resource = "/descriptorgroups/assets/descriptors/pump";
    private const string Bundle = "application/vnd.xregistry.descriptor-bundle+json";
    private const string Linked = "https://assets.example/schema%2Fstable";
    private const string Binary = "https://assets.example/download";
    private const string Metadata = """
        {"entries":{"schema":{"class":"schema","url":"https://assets.example/schema%2Fstable"},
         "bytes":{"class":"example","url":"https://assets.example/download"},"inline":{"class":"example","value":2}}}
        """;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DescriptorCorrelationAndPlanVerificationDiscardLateCallbacks(bool verifyPlan)
    {
        var uri = new Uri("https://assets.example/descriptors/v1");
        var view = new FederationDocument("""{"title":"Original"}"""u8, "application/td+json");
        var metadata = new FederationDocument("""
            {"entries":{"view":{"class":"thingdescription","url":"https://assets.example/things/original",
              "planurl":"https://assets.example/plans/original"}}}
            """u8, "application/json");
        var late = new TaskCompletionSource<FederationDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var calls = 0;
        Task work;
        if (verifyPlan)
        {
            var correlation = await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(uri.AbsoluteUri,
                (url, _) => ValueTask.FromResult<FederationDocument?>(url == uri ? metadata : view));
            work = DescriptorBundleAcquirer.VerifyWotThingDescriptionPlanAsync(correlation,
                (_, _) => { calls++; return new(late.Task); }, cancellationToken: cancel.Token).AsTask();
        }
        else
        {
            work = DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(uri.AbsoluteUri,
                (_, _) => { calls++; return new(late.Task); }, cancellationToken: cancel.Token).AsTask();
        }
        try
        {
            await Assert.That(calls).IsEqualTo(1);
            cancel.Cancel();
            await Assert.That(async () => await work.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
        }
        finally
        {
            late.TrySetResult(verifyPlan ? view : metadata);
        }
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task BundleNegotiationTimesOutWithoutWaitingForAnUnresponsiveReader()
    {
        var late = new TaskCompletionSource<DescriptorBundleDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var host = await HttpTests.TestHost.StartAsync(
            model: BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor),
            httpOptions: new()
            {
                RequestTimeout = TimeSpan.FromSeconds(2),
                DescriptorBundleReader = (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return new(late.Task);
                }
            });
        await StoreAsync(host.Client);
        try
        {
            using var response = await GetAsync(host.Client, Bundle).WaitAsync(TimeSpan.FromSeconds(8));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestTimeout);
            await Assert.That(calls).IsEqualTo(1);
        }
        finally
        {
            late.TrySetResult(new(new RegistryDocument("42"u8.ToArray()), "application/json"));
        }
    }

    [Test]
    [Arguments("match", null)]
    [Arguments("different-bytes", FederationErrorCode.IntegrityError)]
    [Arguments("unavailable", FederationErrorCode.Unavailable)]
    [Arguments("omitted", FederationErrorCode.Unavailable)]
    public async Task VerifiesOptionalProjectionPlanOnlyOnExplicitRequest(string scenario, FederationErrorCode? expected)
    {
        const string descriptorUrl = "https://assets.example/descriptors/v1";
        const string viewUrl = "https://assets.example/things/original";
        const string planUrl = "https://assets.example/plans/original?version=1";
        var plan = scenario == "omitted" ? "" : $",\"planurl\":\"{planUrl}\"";
        var metadata = new FederationDocument(Encoding.UTF8.GetBytes($$$"""
            {"entries":{"view":{"class":"thingdescription","url":"{{{viewUrl}}}"{{{plan}}}
            }}
            }
            """), "application/json");
        var view = new FederationDocument("""{"title":"Original"}"""u8, "application/td+json");
        var calls = new List<string>();
        var correlation = await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(descriptorUrl, Read);
        await Assert.That(calls.SequenceEqual([descriptorUrl, viewUrl])).IsTrue();
        ValueTask Verify() => DescriptorBundleAcquirer.VerifyWotThingDescriptionPlanAsync(correlation, Reproduce);
        if (expected is { } code)
        {
            var error = await Assert.That(async () => await Verify()).Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(code);
        }
        else
        {
            await Verify();
        }
        string[] expectedCalls = scenario == "omitted" ? [descriptorUrl, viewUrl] : [descriptorUrl, viewUrl, planUrl];
        await Assert.That(calls.SequenceEqual(expectedCalls)).IsTrue();

        ValueTask<FederationDocument?> Read(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri.OriginalString);
            return ValueTask.FromResult<FederationDocument?>(uri.OriginalString switch
            {
                descriptorUrl => metadata,
                viewUrl => view,
                _ => throw new InvalidOperationException("Correlation must not read the optional plan.")
            });
        }

        ValueTask<FederationDocument?> Reproduce(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri.OriginalString);
            return ValueTask.FromResult<FederationDocument?>(scenario switch
            {
                "unavailable" => null,
                "different-bytes" => new FederationDocument("""{ "title": "Original" }"""u8, "application/td+json"),
                _ => view
            });
        }
    }

    [Test]
    [Arguments("json")]
    [Arguments("base64")]
    [Arguments("wrong-version")]
    [Arguments("wrong-self")]
    [Arguments("missing-bundle")]
    public async Task CorrelatesAnAdvertisedBundleWithoutFallingBackToTheLinkedView(string scenario)
    {
        const string describedBy = "https://assets.example/descriptors/v1";
        const string bundleUrl = "https://assets.example/bundles/v1";
        var metadata = new FederationDocument("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1",
             "bundleurl":"https://assets.example/bundles/v1",
             "entries":{"view":{"class":"thingdescription","url":"https://assets.example/things/original",
               "affordanceselector":"/events/reading"}}}
            """u8, "application/json");
        var viewBytes = """{ "events": { "reading": { "title": "Bundled temperature" } } }"""u8.ToArray();
        var content = scenario == "base64"
            ? $"\"contentbase64\":\"{Convert.ToBase64String(viewBytes)}\""
            : "\"content\":" + Encoding.UTF8.GetString(viewBytes);
        var version = scenario == "wrong-version" ? "2" : "1";
        var selfLink = scenario == "wrong-self" ? "https://assets.example/bundles/other" : bundleUrl;
        var bundle = new FederationDocument(Encoding.UTF8.GetBytes($$$"""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/{{{version}}}","descriptorid":"pump","versionid":"{{{version}}}",
             "bundleurl":"{{{selfLink}}}",
             "entries":{"view":{"class":"thingdescription","url":"https://assets.example/things/original",
               "affordanceselector":"/events/reading","document":{
                 "contenttype":"application/td+json","baseurl":"https://assets.example/things/effective",{{{content}}}
               }}
             }}
            """), "application/json");
        var calls = new List<string>();
        ValueTask<FederationDocument?> Read(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri.OriginalString);
            return ValueTask.FromResult<FederationDocument?>(uri.OriginalString == describedBy ? metadata :
                uri.OriginalString == bundleUrl && scenario != "missing-bundle" ? bundle : null);
        }
        ValueTask<DescriptorThingDescriptionCorrelation> Correlate() =>
            DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(describedBy, Read, useAdvertisedBundle: true);
        if (scenario is "json" or "base64")
        {
            var result = await Correlate();
            await Assert.That(result.HasExactSourceBytes).IsEqualTo(scenario == "base64");
            await Assert.That(result.Document.Base).IsEqualTo("https://assets.example/things/effective");
            await Assert.That(result.Affordance!.Value.GetProperty("title").GetString()).IsEqualTo("Bundled temperature");
        }
        else
        {
            var error = await Assert.That(async () => await Correlate()).Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(scenario == "missing-bundle" ? FederationErrorCode.Unavailable :
                FederationErrorCode.InvalidPackage);
        }
        await Assert.That(calls.SequenceEqual([describedBy, bundleUrl])).IsTrue();
    }

    [Test]
    [Arguments("https://assets.example/descriptors/v1", null, false, false, null)]
    [Arguments("https://assets.example/descriptors/v1", "view", true, false, null)]
    [Arguments("https://assets.example/descriptors/v1", "View", true, false, "entry")]
    [Arguments("https://assets.example/descriptors/v1", null, true, false, "entry")]
    [Arguments("https://assets.example/descriptors/v1", null, false, true, "unavailable")]
    [Arguments("https://assets.example/descriptors/v1#", null, false, false, "invalid-url")]
    public async Task CorrelatesOnlyTheDescriptorAndThingDescriptionSelectedByTheEvent(
        string describedBy, string? name, bool twoViews, bool missingView, string? error)
    {
        const string selectedUrl = "https://assets.example/things/original";
        var descriptor = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"entries":{"view":{"class":"thingdescription","url":"https://assets.example/things/original","affordanceselector":"/events/room~1temp"}""" +
            (twoViews ? ""","second":{"class":"thingdescription","url":"https://assets.example/things/other"}""" : "") + "}}"),
            "application/json; charset=utf-8");
        var view = new FederationDocument("""{"events":{"room/temp":{"title":"Room temperature"}}}"""u8,
            "application/td+json", "https://assets.example/things/effective");
        var calls = new List<string>();
        ValueTask<FederationDocument?> Read(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri.OriginalString);
            return ValueTask.FromResult<FederationDocument?>(uri.OriginalString == describedBy ? descriptor :
                uri.OriginalString == selectedUrl && !missingView ? view : null);
        }
        ValueTask<DescriptorThingDescriptionCorrelation> Correlate() =>
            DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(describedBy, Read, name);
        if (error == "entry")
        {
            var failure = await Assert.That(async () => await Correlate()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/entries");
            await Assert.That(calls.SequenceEqual([describedBy])).IsTrue();
        }
        else if (error is not null)
        {
            var failure = await Assert.That(async () => await Correlate()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(missingView ? FederationErrorCode.Unavailable : FederationErrorCode.InvalidPackage);
            await Assert.That(calls.Count).IsEqualTo(missingView ? 2 : 0);
        }
        else
        {
            var result = await Correlate();
            await Assert.That(result.EntryName).IsEqualTo("view");
            await Assert.That(result.DescriptorUrl.OriginalString).IsEqualTo(describedBy);
            await Assert.That(result.Document.Base).IsEqualTo("https://assets.example/things/effective");
            await Assert.That(result.Affordance!.Value.GetProperty("title").GetString()).IsEqualTo("Room temperature");
            await Assert.That(calls.SequenceEqual([describedBy, selectedUrl])).IsTrue();
        }
    }

    [Test]
    [Arguments(false, false, "Pump")]
    [Arguments(true, false, "Pump")]
    [Arguments(false, true, "Pump")]
    [Arguments(true, true, "Pump")]
    [Arguments(false, false, "pump")]
    [Arguments(false, true, "pump")]
    [Arguments(false, false, "Pump", true)]
    [Arguments(false, true, "Pump", true)]
    public async Task ValidatesTheSamePayloadUsedToReconcileTheCombinedBinding(bool mismatch, bool payloadOnly,
        string configuredName, bool wrongBundle = false)
    {
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/tm","type":"pump.read.v1","affordanceselector":"/events/reading"},
              "writer":{"class":"opcuawriter","opcuadatasetwriterid":17,"opcuadatasetname":"Pump"},
              "schema":{"class":"schema","url":"https://assets.example/schema"}
            }}
            """);
        var bundle = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/tm","type":"pump.read.v1","affordanceselector":"/events/reading",
                "document":{"contenttype":"application/tm+json","content":{"events":{"reading":{}}}}},
              "writer":{"class":"opcuawriter","opcuadatasetwriterid":17,"opcuadatasetname":"Pump"},
              "schema":{"class":"schema","url":"https://assets.example/schema",
                "document":{"contenttype":"application/schema+json","content":{"type":"object"}}}
            }}
            """);
        var payload = new FederationDocument(payloadOnly ? """
            {"value":42,"PublisherId":"not-a-native-header","Messages":[]}
            """u8 : """
            {"MessageId":"1","MessageType":"ua-data","PublisherId":"12",
                "Messages":[{"MessageType":"ua-event","SequenceNumber":3,"DataSetWriterId":17,"Payload":{"value":42}}]}
            """u8, "application/json");
        if (wrongBundle)
        {
            bundle = RegistryJson.Parse(bundle.RootElement.GetRawText()
                .Replace("/versions/1", "/versions/2", StringComparison.Ordinal)
                .Replace("\"versionid\":\"1\"", "\"versionid\":\"2\"", StringComparison.Ordinal));
        }
        var context = new DescriptorOpcUaWotEventContext("pump.read.v1",
            payloadOnly && !mismatch ? "opcuapublisherid=UInt16:12" : "",
            mismatch && !payloadOnly ? "4" : "3")
        {
            OpcUaMessageType = payloadOnly ? "ua-event" : null
        };
        var calls = 0;
        var lookedUp = new List<DescriptorOpcUaWriterIdentity>();
        ValueTask<DescriptorOpcUaWotBinding> Validate() => DescriptorBundleAcquirer.ValidateBundledOpcUaWotJsonPayloadAsync(
            metadata, bundle, payload, context,
            (_, _) => throw new InvalidOperationException("The selected schema is bundled."),
            async (schema, document, wire, token) =>
            {
                calls++;
                await Assert.That(schema.EntryName).IsEqualTo("schema");
                await Assert.That(document.ContentType).IsEqualTo("application/schema+json");
                await Assert.That(wire).IsSameReferenceAs(payload);
                using var bytes = wire.OpenRead();
                using var json = await JsonDocument.ParseAsync(bytes, cancellationToken: token);
                var fields = payloadOnly ? json.RootElement : json.RootElement.GetProperty("Messages")[0].GetProperty("Payload");
                return fields.GetProperty("value").GetInt32() == 42;
            }, new()
            {
                PublisherType = "UInt16",
                PayloadOnly = payloadOnly,
                ReadConfiguredDataSetName = writer =>
                {
                    lookedUp.Add(writer);
                    return configuredName;
                }
            });
        var wrongName = configuredName != "Pump";
        if (wrongBundle)
        {
            var failure = await Assert.That(async () => await Validate()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        else if (mismatch || wrongName)
        {
            var failure = await Assert.That(async () => await Validate()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo(wrongName ? "/metadata/opcuadatasetname" :
                payloadOnly ? "/identity" : "/opcuasequence");
        }
        else
        {
            var binding = await Validate();
            await Assert.That(binding.ThingModelEntryName).IsEqualTo("tm");
            await Assert.That(binding.Writer.WriterId).IsEqualTo((ushort?)17);
            await Assert.That(binding.Writer.PublisherId).IsEqualTo("UInt16:12");
            await Assert.That(binding.Message.SequenceNumber).IsEqualTo(3U);
            await Assert.That(binding.DataSet.Name).IsEqualTo("Pump");
        }
        await Assert.That(calls).IsEqualTo(mismatch || wrongName || wrongBundle ? 0 : 1);
        if (mismatch || wrongBundle) { await Assert.That(lookedUp).IsEmpty(); }
        else { await Assert.That(lookedUp.Single()).IsEqualTo(new DescriptorOpcUaWriterIdentity("UInt16:12", 17)); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AcquiresOnlyTheSelectedExternalSchemaAndDoesNotFallback(bool unavailable)
    {
        const string input = "https://schemas.example/Versions%2F2#/$defs/Reading";
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "schema":{"class":"schema","url":"https://assets.example/schema"}
            }}
            """);
        var bundle = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{
              "schema":{"class":"schema","url":"https://assets.example/schema",
                "document":{"contenttype":"application/json","content":{}}}
            }}
            """);
        var requests = new List<string>();
        var expected = new FederationDocument("{}"u8, "application/schema+json", "https://cdn.example/schema", input);
        ValueTask<FederationDocument?> Read(string uri, CancellationToken _)
        {
            requests.Add(uri);
            return ValueTask.FromResult(unavailable ? null : expected);
        }
        if (unavailable)
        {
            var failure = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireWotPayloadSchemaAsync(
                metadata, Read, bundle, dataschema: input)).Throws<FederationException>();
            await Assert.That(failure!.Message).IsEqualTo("The selected WoT payload schema is unavailable.");
        }
        else
        {
            var result = await DescriptorBundleAcquirer.AcquireWotPayloadSchemaAsync(metadata, Read, bundle, dataschema: input);
            await Assert.That(result).IsEqualTo(expected);
        }
        await Assert.That(requests.Single()).IsEqualTo(input);
    }

    [Test]
    [Arguments(null, null, "https://schemas.example/a%2Fb?rev=2")]
    [Arguments(null, "https://cdn.example/schema", "https://cdn.example/schema")]
    [Arguments("https://models.example/base", "https://cdn.example/schema", "https://models.example/base")]
    [Arguments("https://models.example/base#invalid", "https://cdn.example/schema", null)]
    public async Task AcquiredExternalSchemaRetainsTheEffectiveDocumentBase(string? suppliedBase, string? origin, string? expectedBase)
    {
        const string selector = "https://schemas.example/a%2Fb?rev=2#Reading";
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "schema":{"class":"schema","url":"https://assets.example/schema"}
            }}
            """);
        ValueTask<FederationDocument?> Acquire() => DescriptorBundleAcquirer.AcquireWotPayloadSchemaAsync(
            metadata, (uri, _) => uri == selector
                ? ValueTask.FromResult<FederationDocument?>(new("""{"$ref":"other.json"}"""u8,
                    "application/schema+json", suppliedBase, origin))
                : throw new InvalidOperationException("Unexpected schema request."),
            dataschema: selector);

        if (expectedBase is null)
        {
            var error = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(error.Message).Contains("fragment-free");
            return;
        }
        var acquired = await Acquire();
        await Assert.That(acquired!.Base).IsEqualTo(expectedBase);
        await Assert.That(acquired.Origin).IsEqualTo(origin);
        using var bytes = acquired.OpenRead();
        using var reader = new StreamReader(bytes);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("""{"$ref":"other.json"}""");
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task ValidatesExactWirePayloadWithOnlyTheSelectedSchema(bool external, bool valid)
    {
        const string url = "https://assets.example/schema";
        const string explicitUrl = "urn:schemas:reading";
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "schema":{"class":"schema","url":"https://assets.example/schema"}
            }}
            """);
        var bundle = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{
              "schema":{"class":"schema","url":"https://assets.example/schema",
                "document":{"contenttype":"application/octet-stream","contentbase64":"AQ=="}}
            }}
            """);
        var payload = new FederationDocument(valid ? [42] : [41], "application/octet-stream");
        var requests = new List<string>();
        var validations = 0;
        ValueTask<FederationDocument?> Read(string requested, CancellationToken _)
        {
            requests.Add(requested);
            return ValueTask.FromResult<FederationDocument?>(new FederationDocument([2], "application/octet-stream"));
        }
        async ValueTask<bool> Validate(DescriptorWotPayloadSchema selection, FederationDocument schema,
            FederationDocument wirePayload, CancellationToken _)
        {
            validations++;
            await Assert.That(selection.Url).IsEqualTo(external ? explicitUrl : url);
            await Assert.That(selection.EntryName).IsEqualTo(external ? null : "schema");
            await Assert.That(wirePayload).IsSameReferenceAs(payload);
            using var schemaStream = schema.OpenRead();
            await Assert.That(schemaStream.ReadByte()).IsEqualTo(external ? 2 : 1);
            using var wire = wirePayload.OpenRead();
            return wire.ReadByte() == 42;
        }
        if (valid)
        {
            await DescriptorBundleAcquirer.ValidateBundledWotPayloadAsync(metadata, bundle, payload, Read, Validate,
                dataschema: external ? explicitUrl : null);
        }
        else
        {
            var failure = await Assert.That(async () => await DescriptorBundleAcquirer.ValidateBundledWotPayloadAsync(
                metadata, bundle, payload, Read, Validate, dataschema: explicitUrl)).Throws<FederationException>();
            await Assert.That(failure!.Message).IsEqualTo("The WoT event payload does not conform to the selected schema.");
        }
        await Assert.That(validations).IsEqualTo(1);
        await Assert.That(requests.Count).IsEqualTo(external ? 1 : 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PayloadValidationStopsWaitingForALateSchemaOrValidationResult(bool duringValidation)
    {
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{}}
            """);
        var bundle = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{}}
            """);
        var schema = new FederationDocument([1], "application/octet-stream");
        var read = new TaskCompletionSource<FederationDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var validation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validations = 0;
        using var cancellation = new CancellationTokenSource();
        var pending = DescriptorBundleAcquirer.ValidateBundledWotPayloadAsync(metadata, bundle, schema,
            (_, _) =>
            {
                if (duringValidation) { return ValueTask.FromResult<FederationDocument?>(schema); }
                entered.SetResult();
                return new(read.Task);
            }, (_, _, _, _) =>
            {
                Interlocked.Increment(ref validations);
                entered.SetResult();
                return new(validation.Task);
            }, dataschema: "urn:schemas:reading", cancellationToken: cancellation.Token).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)))
                .Throws<OperationCanceledException>();
            await Assert.That(pending.IsCanceled).IsTrue();
        }
        finally
        {
            read.TrySetResult(schema);
            validation.TrySetResult(true);
        }
        await Assert.That(validations).IsEqualTo(duringValidation ? 1 : 0);
    }

    [Test]
    public async Task BundledWoTSchemaPreservesTheSelectedBytesButNeverSubstitutesThemForDataschema()
    {
        const string schemaUrl = "https://assets.example/schema%2Freading";
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "schema":{"class":"schema","url":"https://assets.example/schema%2Freading"}
            }}
            """);
        var bundle = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{
              "schema":{"class":"schema","url":"https://assets.example/schema%2Freading",
                "document":{"contenttype":"application/octet-stream","baseurl":"https://cdn.example/schema","contentbase64":"AP8="}}
            }}
            """);
        var embedded = DescriptorBundleAcquirer.ReadBundledWotPayloadSchema(metadata, bundle, required: true)!;
        await Assert.That(embedded.DescriptorVersionXid).IsEqualTo(Resource + "/versions/1");
        await Assert.That(embedded.Selection.EntryName).IsEqualTo("schema");
        await Assert.That(embedded.Document!.Origin).IsEqualTo(schemaUrl);
        await Assert.That(embedded.Document!.Base).IsEqualTo("https://cdn.example/schema");
        await Assert.That(embedded.HasExactSourceBytes).IsTrue();
        using var stream = embedded.Document!.OpenRead();
        await Assert.That(stream.ReadByte()).IsEqualTo(0);
        await Assert.That(stream.ReadByte()).IsEqualTo(255);
        await Assert.That(stream.ReadByte()).IsEqualTo(-1);
        var overBudget = await Assert.That(() => DescriptorBundleAcquirer.ReadBundledWotPayloadSchema(metadata, bundle,
            limits: new RegistryJsonLimits { MaxBytes = 1 })).Throws<FederationException>();
        await Assert.That(overBudget!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var external = DescriptorBundleAcquirer.ReadBundledWotPayloadSchema(metadata, bundle, dataschema: schemaUrl,
            namedEntry: "not_found", required: true)!;
        await Assert.That(external.Selection.Url).IsEqualTo(schemaUrl);
        await Assert.That(external.Selection.EntryName).IsNull();
        await Assert.That(external.Document).IsNull();
        await Assert.That(external.HasExactSourceBytes).IsFalse();
        var acquired = await DescriptorBundleAcquirer.AcquireWotPayloadSchemaAsync(metadata,
            (_, _) => throw new InvalidOperationException("The selected bundled schema must not be fetched."), bundle);
        await Assert.That(acquired!.Length).IsEqualTo(2L);
    }

    [Test]
    public async Task EventDataschemaStillRejectsABundleWithAnInvalidLinkedAffordance()
    {
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/tm","affordanceselector":"/events/reading"}
            }}
            """);
        var bundle = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/tm","affordanceselector":"/events/reading",
                "document":{"contenttype":"application/tm+json","content":{"events":{}}}}
            }}
            """);
        var error = await Assert.That(() => DescriptorBundleAcquirer.ReadBundledWotPayloadSchema(metadata, bundle,
            dataschema: "https://schemas.example/reading")).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/entries/tm/affordanceselector");
        var validationError = await Assert.That(async () => await DescriptorBundleAcquirer.ValidateBundledWotPayloadAsync(
            metadata, bundle, new FederationDocument("{}"u8),
            (_, _) => throw new InvalidOperationException("The invalid bundle must not acquire a schema."),
            (_, _, _, _) => throw new InvalidOperationException("The invalid bundle must not validate the payload."),
            dataschema: "https://schemas.example/reading")).Throws<RegistryException>();
        await Assert.That(validationError!.Diagnostic.Path).IsEqualTo("/entries/tm/affordanceselector");
    }

    [Test]
    [Arguments(false, "application/json; charset=utf-16")]
    [Arguments(false, "application/json; charset=utf-8; CHARSET=utf-8")]
    [Arguments(true, "application/json; charset=utf-16")]
    [Arguments(true, "application/json; charset=utf-8; CHARSET=utf-8")]
    public async Task DescriptorCorrelationRejectsAmbiguousCallbackMediaBeforeInterpretingBytes(
        bool fromBundle, string malformedType)
    {
        const string describedBy = "https://registry.example/descriptorgroups/assets/descriptors/pump/versions/1";
        const string bundleUrl = "https://registry.example/bundle?pin=one";
        var metadata = new FederationDocument("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "bundleurl":"https://registry.example/bundle?pin=one",
             "entries":{"view":{"class":"thingdescription","url":"https://assets.example/view"}}}
            """u8, fromBundle ? "application/json" : malformedType);
        var bundle = new FederationDocument("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "entries":{"view":{"class":"thingdescription","url":"https://assets.example/view",
               "document":{"contenttype":"application/td+json","content":{"title":"Pump"}}}}}
            """u8, malformedType);
        var calls = new List<string>();
        ValueTask<FederationDocument?> Read(Uri address, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(address.AbsoluteUri);
            return ValueTask.FromResult<FederationDocument?>(address.AbsoluteUri == describedBy ? metadata : bundle);
        }

        var failure = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(
            describedBy, Read, useAdvertisedBundle: fromBundle)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("UTF-8 application/json");
        await Assert.That(calls.SequenceEqual(fromBundle ? [describedBy, bundleUrl] : [describedBy])).IsTrue();
    }

    [Test]
    [Arguments(false, "application/octet-stream; charset=utf-16", false)]
    [Arguments(true, "text/plain; charset=utf-16", false)]
    [Arguments(false, "application/octet-stream", true)]
    [Arguments(true, "application/tm+json; charset=UTF-8", true)]
    public async Task WoTCorrelationChecksEncodingEvenForAlternateMediaTypes(bool model, string contentType, bool valid)
    {
        const string describedBy = "https://registry.example/descriptorgroups/assets/descriptors/pump/versions/1";
        const string linked = "https://assets.example/view";
        var entry = model ? """{"class":"thingmodel","url":"https://assets.example/view","type":"pump.read.v1"}""" :
            """{"class":"thingdescription","url":"https://assets.example/view"}""";
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{"view":
            """ + entry + "}}");
        var document = new FederationDocument("""{"title":"Pump"}"""u8, contentType);
        async Task<RegistryJson> ReadAsync()
        {
            var result = model
                ? (await DescriptorBundleAcquirer.AcquireThingModelAsync(metadata, "pump.read.v1", ReadLinked)).Document
                : (await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(describedBy, (uri, token) =>
                    uri.AbsoluteUri == describedBy
                        ? ValueTask.FromResult<FederationDocument?>(new FederationDocument(
                            Encoding.UTF8.GetBytes(metadata.RootElement.GetRawText()), "application/json"))
                        : ReadLinked(uri.AbsoluteUri, token))).Document;
            using var stream = result.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            return RegistryJson.Parse(bytes.ToArray());
        }

        ValueTask<FederationDocument?> ReadLinked(string url, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (url != linked) { throw new InvalidOperationException("Unexpected linked URL."); }
            return ValueTask.FromResult<FederationDocument?>(document);
        }

        if (valid)
        {
            await Assert.That((await ReadAsync()).RootElement.GetProperty("title").GetString()).IsEqualTo("Pump");
        }
        else
        {
            var failure = await Assert.That(async () => await ReadAsync()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains("UTF-8 JSON");
        }
    }

    [Test]
    [Arguments(null, true)]
    [Arguments("/events/read~1done", true)]
    [Arguments("/events/missing", false)]
    public async Task AcquiresOnlyTheExplicitThingModelAndChecksItsDeclaration(string? selector, bool valid)
    {
        const string url = "https://assets.example/models/pump%2Frevision";
        const string baseUrl = "https://cdn.example/models/revision.json";
        var field = selector is null ? "" : ",\"affordanceselector\":\"" + JsonEncodedText.Encode(selector) + "\"";
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/models/pump%2Frevision","type":"pump.read.v1"
            """ + field + "}}}");
        var requests = new List<string>();
        ValueTask<FederationDocument?> Read(string requested, CancellationToken _)
        {
            requests.Add(requested);
            return ValueTask.FromResult<FederationDocument?>(new FederationDocument(
                """{"events":{"read/done":{"data":{"type":"integer"}}}}"""u8, "application/tm+json", documentOrigin: baseUrl));
        }
        if (valid)
        {
            var result = await DescriptorBundleAcquirer.AcquireThingModelAsync(metadata, "pump.read.v1", Read);
            await Assert.That(result.DescriptorVersionXid).IsEqualTo(Resource + "/versions/1");
            await Assert.That(result.Document.Base).IsEqualTo(baseUrl);
            await Assert.That(result.Document.Origin).IsEqualTo(baseUrl);
            await Assert.That(result.HasExactSourceBytes).IsTrue();
            await Assert.That(result.Declaration?.GetProperty("data").GetProperty("type").GetString())
                .IsEqualTo(selector is null ? null : "integer");
        }
        else
        {
            var error = await Assert.That(async () =>
                await DescriptorBundleAcquirer.AcquireThingModelAsync(metadata, "pump.read.v1", Read)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Path).IsEqualTo("/affordanceselector");
        }
        await Assert.That(requests.Single()).IsEqualTo(url);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadsExactThingModelEntryAndItsEffectiveDocumentBase(bool base64)
    {
        const string model = "{ \"events\": { \"read/done\": { \"data\": { \"type\": \"integer\" } } } }\n";
        const string origin = "https://assets.example/models/pump";
        const string redirected = "https://cdn.example/revisions/pump.json";
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/models/pump",
                    "type":"pump.read.v1","affordanceselector":"/events/read~1done",
                    "planurl":"https://assets.example/plans/pump"},
              "other":{"class":"example"}
            } }
            """);
        var document = base64
            ? $$"""{"contenttype":"application/tm+json","baseurl":"{{redirected}}","contentbase64":"{{Convert.ToBase64String(Encoding.UTF8.GetBytes(model))}}"}"""
            : $$"""{"contenttype":"application/tm+json","content":{{model}}}""";
        var bundle = RegistryJson.Parse($$"""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/models/pump",
                    "type":"pump.read.v1","affordanceselector":"/events/read~1done",
                    "planurl":"https://assets.example/plans/pump","document":{{document}}},
              "other":{"class":"example"}
            } }
            """);
        var result = DescriptorBundleAcquirer.ReadBundledThingModel(metadata, bundle, "pump.read.v1", namedEntry: "tm");
        await Assert.That(result.DescriptorVersionXid).IsEqualTo(Resource + "/versions/1");
        await Assert.That(result.EntryName).IsEqualTo("tm");
        await Assert.That(result.AffordanceSelector).IsEqualTo("/events/read~1done");
        await Assert.That(result.Declaration!.Value.GetProperty("data").GetProperty("type").GetString()).IsEqualTo("integer");
        await Assert.That(result.Document.ContentType).IsEqualTo("application/tm+json");
        await Assert.That(result.Document.Origin).IsEqualTo(origin);
        await Assert.That(result.Document.Base).IsEqualTo(base64 ? redirected : origin);
        await Assert.That(result.HasExactSourceBytes).IsEqualTo(base64);
        await Assert.That(result.PlanUrl?.OriginalString).IsEqualTo("https://assets.example/plans/pump");
        var reproductions = new List<string>();
        ValueTask<FederationDocument?> Reproduce(Uri url, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            reproductions.Add(url.OriginalString);
            return ValueTask.FromResult<FederationDocument?>(new(Encoding.UTF8.GetBytes(model), "application/tm+json"));
        }
        if (base64)
        {
            await DescriptorBundleAcquirer.VerifyWotThingModelPlanAsync(result, Reproduce);
            await Assert.That(reproductions.Single()).IsEqualTo("https://assets.example/plans/pump");
        }
        else
        {
            var failure = await Assert.That(async () => await DescriptorBundleAcquirer.VerifyWotThingModelPlanAsync(result, Reproduce))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(reproductions).IsEmpty();
        }
        using var stream = result.Document.OpenRead();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(base64 ? model : model.TrimEnd());
        var limited = await Assert.That(() => DescriptorBundleAcquirer.ReadBundledThingModel(metadata, bundle, "pump.read.v1",
            limits: new RegistryJsonLimits { MaxDepth = 2 })).Throws<FederationException>();
        await Assert.That(limited!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(limited.Diagnostic).IsEqualTo("depth_limit");
    }

    [Test]
    [Arguments("2", "https://assets.example/models/pump")]
    [Arguments("1", "https://assets.example/models/substitute")]
    public async Task RejectsAThingModelBundleThatChangesTheVersionOrEntryMetadata(string version, string url)
    {
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","entries":{
              "tm":{"class":"thingmodel","url":"https://assets.example/models/pump","type":"pump.read.v1"}
            }}
            """);
        var bundle = RegistryJson.Parse($$"""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/{{version}}","descriptorid":"pump","versionid":"{{version}}","entries":{
              "tm":{"class":"thingmodel","url":"{{url}}","type":"pump.read.v1",
                    "document":{"contenttype":"application/tm+json","content":{ } } }
            } }
            """);
        await Assert.That(() => DescriptorBundleAcquirer.ReadBundledThingModel(metadata, bundle, "pump.read.v1"))
            .Throws<FederationException>();
    }

    [Test]
    public async Task NegotiationEmbedsCompleteLinkedDocumentsWithoutChangingMetadata()
    {
        var urls = new List<string>();
        await using var host = await StartAsync((request, _) =>
        {
            urls.Add(request.Url);
            return ValueTask.FromResult(request.Url == Linked
                ? new DescriptorBundleDocument(new RegistryDocument("null"u8.ToArray()), "application/schema+json",
                    "https://cdn.example/schema")
                : new DescriptorBundleDocument(new RegistryDocument(new byte[] { 0, 255 })));
        });
        await StoreAsync(host.Client);

        using var ordinary = await GetAsync(host.Client, "*/*");
        var original = await ordinary.Content.ReadAsStringAsync();
        await Assert.That(ordinary.Headers.Vary.Contains("Accept")).IsTrue();
        await Assert.That(urls.Count).IsEqualTo(0);
        using var response = await GetAsync(host.Client, Bundle + ", application/json;q=0.5");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo(Bundle);
        await Assert.That(response.Headers.Vary.Contains("Accept")).IsTrue();
        await Assert.That(response.Headers.Vary.Contains("Origin")).IsTrue();
        await Assert.That(response.Headers.CacheControl?.NoStore).IsTrue();
        var bundle = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync());
        RegistryDomainRules.ValidateDescriptorBundle(bundle);
        var entries = bundle.RootElement.GetProperty("entries");
        var schema = entries.GetProperty("schema");
        await Assert.That(schema.GetProperty("url").GetString()).IsEqualTo(Linked);
        await Assert.That(schema.GetProperty("document").GetProperty("content").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(schema.GetProperty("document").GetProperty("baseurl").GetString()).IsEqualTo("https://cdn.example/schema");
        var bytes = entries.GetProperty("bytes").GetProperty("document");
        await Assert.That(bytes.GetProperty("contentbase64").GetString()).IsEqualTo("AP8=");
        await Assert.That(bytes.GetProperty("contenttype").GetString()).IsEqualTo("application/octet-stream");
        await Assert.That(entries.GetProperty("inline").TryGetProperty("document", out _)).IsFalse();
        await Assert.That(urls.ToArray()).IsEquivalentTo([Linked, Binary], StringComparer.Ordinal);

        using var unchanged = await GetAsync(host.Client, Bundle + ";q=0, */*;q=1");
        await Assert.That(await unchanged.Content.ReadAsStringAsync()).IsEqualTo(original);
        await Assert.That(urls.Count).IsEqualTo(2);

        using var noPreference = await host.Client.GetAsync(Resource + "/versions/1");
        await Assert.That(noPreference.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(noPreference.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(await noPreference.Content.ReadAsStringAsync()).IsEqualTo(original);
        await Assert.That(urls.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments("""{"entries":{"e":{"class":"schema","url":"https://assets.example/schema"}}}""", "/entries/e/document")]
    [Arguments("""{"entries":{"e":{"class":"example","document":{"contenttype":"application/json","content":null}}}}""",
        "/entries/e/document")]
    [Arguments("""{"entries":{"e":{"class":"schema","url":"https://assets.example/schema","document":{"content":null}}}}""",
        "/entries/e/document/contenttype")]
    [Arguments("""{"entries":{"e":{"class":"schema","url":"https://assets.example/schema","document":{"contenttype":"application/*","content":null}}}}""",
        "/entries/e/document/contenttype")]
    [Arguments("""{"entries":{"e":{"class":"schema","url":"https://assets.example/schema","document":{"contenttype":"application/json","content":null,"contentbase64":"bnVsbA=="}}}}""",
        "/entries/e/document")]
    [Arguments("""{"entries":{"e":{"class":"example","url":"https://assets.example/data","document":{"contenttype":"application/octet-stream","content":null}}}}""",
        "/entries/e/document")]
    [Arguments("""{"entries":{"e":{"class":"example","url":"https://assets.example/data","document":{"contenttype":"application/octet-stream","contentbase64":"AB=="}}}}""",
        "/entries/e/document/contentbase64")]
    [Arguments("""{"entries":{"e":{"class":"example","url":"https://assets.example/data","document":{"contenttype":"application/octet-stream","contentbase64":"","baseurl":"https://assets.example/data#part"}}}}""",
        "/entries/e/document/baseurl")]
    [Arguments("""{"entries":{"e":{"class":"example","url":"https://assets.example/data","document":{"contenttype":"application/octet-stream","contentbase64":"","baseurl":"https://fixture-user@assets.example/data"}}}}""",
        "/entries/e/document/baseurl")]
    [Arguments("""{"entries":{"e":{"class":"schema","url":"https://assets.example/schema","document":{"contenttype":"application/json","contentbase64":"AA=="}}}}""",
        "/entries/e/document/contentbase64")]
    [Arguments("""{"entries":{"e":{"class":"thingdescription","url":"https://assets.example/td","affordanceselector":"/properties/missing","document":{"contenttype":"application/td+json","content":{"properties":{}}}}}}""",
        "/entries/e/affordanceselector")]
    public async Task BundleValidationRejectsIncompleteOrInvalidEmbeddedRepresentations(string body, string path)
    {
        var error = await Assert.That(() => RegistryDomainRules.ValidateDescriptorBundle(RegistryJson.Parse(body)))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments(""" "contenttype":"application/json","contentbase64":"bnVsbA==" """, "contentbase64")]
    [Arguments(""" "contenttype":"application/octet-stream","contentbase64":"AQIDBA==" """, "contentbase64")]
    [Arguments(""" "contenttype":"application/json","content":null """, "content")]
    public async Task BundleValidationBoundsTheDecodedDocumentAndAcceptsItsExactBoundary(string fields, string member)
    {
        var bundle = RegistryJson.Parse($$$$$"""
            {"entries":{"payload":{"class":"example","url":"https://assets.example/json",
            "document":{ {{{{{fields}}}}} }}}}
            """);
        RegistryDomainRules.ValidateDescriptorBundle(bundle, new() { MaxBytes = 4 });
        var error = await Assert.That(() => RegistryDomainRules.ValidateDescriptorBundle(bundle, new() { MaxBytes = 3 }))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("byte_limit");
        await Assert.That(error.Diagnostic.Path).IsEqualTo("/entries/payload/document/" + member);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BundleValidationChecksEveryEmbeddedJsonDocumentAgainstItsStructureBudget(bool base64)
    {
        const string content = """{"outer":{"inner":[1,2,3]}}""";
        var field = base64
            ? "\"contentbase64\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) + "\""
            : "\"content\":" + content;
        var bundle = RegistryJson.Parse($$$$$"""
            {"entries":{"payload":{"class":"example","url":"https://assets.example/json",
            "document":{"contenttype":"application/json",{{{{{field}}}}} }}}}
            """);
        RegistryDomainRules.ValidateDescriptorBundle(bundle, new() { MaxNodes = 6 });
        var failure = await Assert.That(() => RegistryDomainRules.ValidateDescriptorBundle(bundle, new() { MaxNodes = 5 }))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("node_limit");
        await Assert.That(failure.Diagnostic.Path).StartsWith(
            base64 ? "/entries/payload/document/contentbase64" : "/entries/payload/document/content");
    }

    [Test]
    [Arguments("application/json;q=1;charset=iso-8859-1", HttpStatusCode.NotAcceptable, null)]
    [Arguments("application/json;q=0.9;charset=utf-8, application/vnd.xregistry.descriptor-bundle+json;q=0.8",
        HttpStatusCode.OK, "application/json")]
    [Arguments("application/vnd.xregistry.descriptor-bundle+json;q=1;profile=unsupported, application/json;q=0.5",
        HttpStatusCode.OK, "application/json")]
    public async Task DescriptorNegotiationChecksMediaRangeParametersAfterQuality(
        string accept, HttpStatusCode status, string? mediaType)
    {
        var linkedReads = 0;
        await using var host = await StartAsync((_, _) =>
        {
            linkedReads++;
            return ValueTask.FromResult(new DescriptorBundleDocument(new RegistryDocument("{}"u8.ToArray()), "application/json"));
        });
        await StoreAsync(host.Client);

        using var response = await GetAsync(host.Client, accept);
        await Assert.That(response.StatusCode).IsEqualTo(status);
        if (mediaType is not null)
        {
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo(mediaType);
        }
        await Assert.That(linkedReads).IsEqualTo(0);
    }

    [Test]
    public async Task UnacceptableOrUnavailableBundleNeverFallsBackToOrdinaryJson()
    {
        var calls = 0;
        await using var host = await StartAsync((request, _) =>
        {
            calls++;
            return request.Url == Linked
                ? ValueTask.FromResult(new DescriptorBundleDocument(new RegistryDocument("{}"u8.ToArray()), "application/json"))
                : ValueTask.FromException<DescriptorBundleDocument>(
                    new RegistryException(new("forbidden", "", "The linked document is not accessible.")));
        });
        await StoreAsync(host.Client);
        using var unacceptable = await GetAsync(host.Client, "text/plain");
        await Assert.That(unacceptable.StatusCode).IsEqualTo(HttpStatusCode.NotAcceptable);
        await Assert.That(calls).IsEqualTo(0);

        using var denied = await GetAsync(host.Client, Bundle + ", application/json;q=0.1");
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var body = JsonDocument.Parse(await denied.Content.ReadAsByteArrayAsync());
        await Assert.That(body.RootElement.TryGetProperty("entries", out _)).IsFalse();
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DoesNotSerializeUserInfoFromABundleRedirect()
    {
        await using var host = await StartAsync((_, _) => ValueTask.FromResult(new DescriptorBundleDocument(
            new RegistryDocument("{}"u8.ToArray()), "application/json", "https://fixture-user@cdn.example/schema")));
        await StoreAsync(host.Client);
        using var response = await GetAsync(host.Client, Bundle + ", application/json;q=0.1");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        var body = await response.Content.ReadAsStringAsync();
        await Assert.That(body.Contains("fixture-user", StringComparison.Ordinal)).IsFalse();
        await Assert.That(body.Contains("\"entries\"", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task NegotiatedAcquisitionAppliesTheCallerByteLimitBeforeParsing()
    {
        await using var host = await StartAsync((_, _) => ValueTask.FromResult(new DescriptorBundleDocument(
            new RegistryDocument(new byte[1024]), "application/octet-stream")));
        await StoreAsync(host.Client);
        using var metadataResponse = await GetAsync(host.Client, "application/json");
        var selected = RegistryJson.Parse(await metadataResponse.Content.ReadAsByteArrayAsync());
        using var bundleResponse = await GetAsync(host.Client, Bundle);
        var size = (await bundleResponse.Content.ReadAsByteArrayAsync()).Length;
        var uri = new Uri(host.Client.BaseAddress!, Resource + "/versions/1");
        using var consumer = new XRegistryHttpClient(host.Client.BaseAddress!, new() { AllowLoopbackHttp = true });

        var exact = await DescriptorBundleAcquirer.AcquireNegotiatedAsync(consumer, uri, selected,
            new RegistryJsonLimits { MaxBytes = size });
        await Assert.That(exact.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        var error = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireNegotiatedAsync(
            consumer, uri, selected, new RegistryJsonLimits { MaxBytes = size - 1 })).Throws<InvalidDataException>();
        await Assert.That(error!.Message).Contains("byte limit");
    }

    [Test]
    public async Task BundlePreconditionsUseTheAuthorizedRepresentationNotTheMetadataTag()
    {
        var version = 1;
        var calls = 0;
        await using var host = await StartAsync((request, _) =>
        {
            calls++;
            return ValueTask.FromResult(new DescriptorBundleDocument(
                new RegistryDocument(new[] { checked((byte)version) })));
        });
        await StoreAsync(host.Client);
        using var ordinary = await GetAsync(host.Client, "application/json");
        using var first = await GetAsync(host.Client, Bundle, ordinary.Headers.ETag!.ToString());
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var bundleTag = first.Headers.ETag!.ToString();
        await Assert.That(bundleTag).IsNotEqualTo(ordinary.Headers.ETag.ToString());
        using var unchanged = await GetAsync(host.Client, Bundle, "W/" + bundleTag);
        await Assert.That(unchanged.StatusCode).IsEqualTo(HttpStatusCode.NotModified);
        await Assert.That(await unchanged.Content.ReadAsByteArrayAsync()).IsEmpty();
        await Assert.That(unchanged.Headers.Vary.Contains("Accept")).IsTrue();
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, Resource + "/versions/1");
        headRequest.Headers.Accept.ParseAdd(Bundle);
        using var head = await host.Client.SendAsync(headRequest);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(head.Headers.ETag?.ToString()).IsEqualTo(bundleTag);
        await Assert.That(head.Headers.Vary.Contains("Accept")).IsTrue();
        await Assert.That(head.Headers.Vary.Contains("Origin")).IsTrue();
        await Assert.That(head.Content.Headers.ContentType?.MediaType).IsEqualTo(Bundle);
        await Assert.That(await head.Content.ReadAsByteArrayAsync()).IsEmpty();
        using var rejected = await GetAsync(host.Client, Bundle, ifMatch: ordinary.Headers.ETag.ToString());
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.PreconditionFailed);
        using var rejectedWeak = await GetAsync(host.Client, Bundle, ifMatch: "W/" + bundleTag);
        await Assert.That(rejectedWeak.StatusCode).IsEqualTo(HttpStatusCode.PreconditionFailed);
        version++;
        using var changed = await GetAsync(host.Client, Bundle, bundleTag);
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(changed.Headers.ETag!.ToString()).IsNotEqualTo(bundleTag);
        await Assert.That(calls).IsEqualTo(12);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DescriptorResponsePolicyDeniesInlineAndCoreDisclosureBeforeLinkedReadsOrConditionals(bool direct)
    {
        var deny = false;
        var revokeOnRetrieval = false;
        var restrictContent = false;
        var linkedReads = 0;
        var policyCalls = 0;
        DescriptorResponseAuthorization? selected = null;
        await using var host = await StartAsync((_, _) =>
        {
            linkedReads++;
            if (revokeOnRetrieval && linkedReads == 4) { deny = true; }
            var bytes = restrictContent ? """{"classification":"restricted"}"""u8.ToArray() : "{}"u8.ToArray();
            return ValueTask.FromResult(new DescriptorBundleDocument(new RegistryDocument(bytes), "application/json"));
        }, advertiseDirect: direct, authorize: (request, _) =>
        {
            selected = request;
            policyCalls++;
            var containsRestrictedSchema = request.AssembledBundle is { } bundle &&
                bundle.RootElement.GetProperty("entries").GetProperty("schema").GetProperty("document")
                    .GetProperty("content").TryGetProperty("classification", out var classification) &&
                classification.ValueEquals("restricted");
            return ValueTask.FromResult(!deny && !containsRestrictedSchema);
        });
        await StoreAsync(host.Client);
        using var ordinary = await GetAsync(host.Client, "application/json");
        await Assert.That(ordinary.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(ordinary.Headers.CacheControl!.NoStore).IsTrue();
        await Assert.That(selected!.IsBundle).IsFalse();
        await Assert.That(selected.AssembledBundle).IsNull();
        using var metadata = JsonDocument.Parse(await ordinary.Content.ReadAsByteArrayAsync());
        var path = direct ? metadata.RootElement.GetProperty("bundleurl").GetString()! : Resource + "/versions/1";

        using var allowed = await Fetch(null);
        await Assert.That(allowed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(linkedReads).IsEqualTo(2);
        await Assert.That(selected!.IsBundle).IsTrue();
        await Assert.That(selected.Caller.Identity!.IsAuthenticated).IsTrue();
        await Assert.That(selected.Metadata.RootElement.GetProperty("entries").GetProperty("inline").GetProperty("value").GetInt32())
            .IsEqualTo(2);
        await Assert.That(selected.Metadata.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(selected.AssembledBundle!.RootElement.GetRawText())
            .IsEqualTo(await allowed.Content.ReadAsStringAsync());

        deny = true;
        using var blocked = await Fetch(allowed.Headers.ETag!.ToString());
        await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(blocked.Headers.ETag).IsNull();
        using var problem = JsonDocument.Parse(await blocked.Content.ReadAsByteArrayAsync());
        await Assert.That(problem.RootElement.TryGetProperty("entries", out _)).IsFalse();
        using var blockedMetadata = await GetAsync(host.Client, "application/json", ordinary.Headers.ETag!.ToString());
        await Assert.That(blockedMetadata.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(blockedMetadata.Headers.ETag).IsNull();
        await Assert.That(linkedReads).IsEqualTo(2);
        await Assert.That(policyCalls).IsEqualTo(5);

        deny = false;
        revokeOnRetrieval = true;
        using var revoked = await Fetch(allowed.Headers.ETag.ToString());
        await Assert.That(revoked.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(revoked.Headers.ETag).IsNull();
        using var revokedProblem = JsonDocument.Parse(await revoked.Content.ReadAsByteArrayAsync());
        await Assert.That(revokedProblem.RootElement.TryGetProperty("entries", out _)).IsFalse();
        await Assert.That(linkedReads).IsEqualTo(4);
        await Assert.That(policyCalls).IsEqualTo(7);

        deny = false;
        revokeOnRetrieval = false;
        restrictContent = true;
        using var contentDenied = await Fetch("*");
        await Assert.That(contentDenied.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(contentDenied.Headers.ETag).IsNull();
        var problemText = await contentDenied.Content.ReadAsStringAsync();
        await Assert.That(problemText.Contains("restricted", StringComparison.Ordinal)).IsFalse();
        await Assert.That(policyCalls).IsEqualTo(9);

        async Task<HttpResponseMessage> Fetch(string? tag)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (!direct) { request.Headers.Accept.ParseAdd(Bundle); }
            if (tag is not null) { request.Headers.IfNoneMatch.ParseAdd(tag); }
            return await host.Client.SendAsync(request);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BundleConsumerStrongPreconditionDetectsChangedLinkedBytes(bool negotiated)
    {
        byte value = 1;
        var linkedReads = 0;
        await using var host = await StartAsync((_, _) =>
        {
            linkedReads++;
            return ValueTask.FromResult(new DescriptorBundleDocument(new RegistryDocument(new[] { value })));
        }, advertiseDirect: true);
        await StoreAsync(host.Client);
        var selectedUri = new Uri(host.Client.BaseAddress!, Resource + "/versions/1");
        using var ordinary = await GetAsync(host.Client, "application/json");
        var selected = RegistryJson.Parse(await ordinary.Content.ReadAsByteArrayAsync());
        var bundleUri = new Uri(selected.RootElement.GetProperty("bundleurl").GetString()!);
        var requests = new List<Uri>();
        using var consumer = new XRegistryHttpClient(host.Client.BaseAddress!, new()
        {
            AllowLoopbackHttp = true,
            AuthorizationProvider = (destination, _) =>
            {
                requests.Add(destination);
                return ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(null);
            }
        });
        var initial = negotiated
            ? await DescriptorBundleAcquirer.AcquireNegotiatedWithEvidenceAsync(consumer, selectedUri, selected)
            : await DescriptorBundleAcquirer.AcquireAdvertisedWithEvidenceAsync(consumer, selectedUri, selected);
        var expectedUri = negotiated ? selectedUri.AbsoluteUri : bundleUri.AbsoluteUri;
        await Assert.That(initial.RequestUri.AbsoluteUri).IsEqualTo(expectedUri);
        await Assert.That(requests.Single().AbsoluteUri).IsEqualTo(expectedUri);
        var tag = initial.StrongEntityTag ?? throw new InvalidOperationException("The selected bundle must return an ETag.");
        requests.Clear();
        ValueTask<RegistryJson> Acquire(string validator) => negotiated
            ? DescriptorBundleAcquirer.AcquireNegotiatedIfMatchAsync(consumer, selectedUri, selected, validator)
            : DescriptorBundleAcquirer.AcquireAdvertisedIfMatchAsync(consumer, selectedUri, selected, validator);
        var count = linkedReads;
        await Assert.That(async () => await Acquire("W/" + tag)).Throws<ArgumentException>();
        await Assert.That(linkedReads).IsEqualTo(count);
        await Assert.That(requests).IsEmpty();
        var accepted = await Acquire(tag);
        await Assert.That(accepted.RootElement.GetProperty("entries").GetProperty("schema").GetProperty("document")
            .GetProperty("contentbase64").GetString()).IsEqualTo("AQ==");
        value = 2;
        var rejected = await Assert.That(async () => await Acquire(tag)).Throws<FederationException>();
        await Assert.That(rejected!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(rejected.HttpStatusCode).IsEqualTo(412);
        await Assert.That(requests.Select(uri => uri.AbsoluteUri).SequenceEqual([expectedUri, expectedUri])).IsTrue();
    }

    [Test]
    [Arguments("""{"properties":{"a/b~1%2F":{}}}""", HttpStatusCode.OK)]
    [Arguments("""{"properties":{"a/b~1/":{}}}""", HttpStatusCode.BadGateway)]
    [Arguments("""{"properties":{"A/b~1%2F":{}}}""", HttpStatusCode.BadGateway)]
    [Arguments("""{"properties":{"a/b~1%2F":null}}""", HttpStatusCode.BadGateway)]
    [Arguments("""{"properties":{"a/b~1%2F":null}}""", HttpStatusCode.BadGateway, true)]
    [Arguments("""{"properties":""", HttpStatusCode.BadGateway, true)]
    public async Task BundleChecksWoTSelectorAgainstTheAuthorizedLinkedJson(string document, HttpStatusCode status,
        bool preserveBytes = false)
    {
        await using var host = await StartAsync((_, _) => ValueTask.FromResult(
            new DescriptorBundleDocument(new RegistryDocument(Encoding.UTF8.GetBytes(document)), "application/td+json")
            { PreserveExactBytes = preserveBytes }));
        await StoreAsync(host.Client, """
            {"entries":{"sensor":{"class":"thingdescription","url":"https://assets.example/sensor",
             "affordanceselector":"/properties/a~1b~01%2F"}}}
            """);

        using var bundled = await GetAsync(host.Client, Bundle);
        await Assert.That(bundled.StatusCode).IsEqualTo(status);
        using var ordinary = await GetAsync(host.Client, "application/json");
        await Assert.That(ordinary.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await ordinary.Content.ReadAsByteArrayAsync());
        var entry = body.RootElement.GetProperty("entries").GetProperty("sensor");
        await Assert.That(entry.GetProperty("affordanceselector").GetString()).IsEqualTo("/properties/a~1b~01%2F");
        await Assert.That(entry.TryGetProperty("document", out _)).IsFalse();
    }

    [Test]
    public async Task WoTSelectorCanBeVerifiedWhenTheReaderSuppliesNoMediaType()
    {
        const string td = """{"properties":{"reading":{}}}""";
        await using var host = await StartAsync((_, _) => ValueTask.FromResult(
            new DescriptorBundleDocument(new RegistryDocument(Encoding.UTF8.GetBytes(td)))));
        await StoreAsync(host.Client, """
            {"entries":{"sensor":{"class":"thingdescription","url":"https://assets.example/sensor",
             "affordanceselector":"/properties/reading"}}}
            """);

        using var bundled = await GetAsync(host.Client, Bundle);
        await Assert.That(bundled.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var parsed = RegistryJson.Parse(await bundled.Content.ReadAsByteArrayAsync());
        RegistryDomainRules.ValidateDescriptorBundle(parsed);
        var document = parsed.RootElement.GetProperty("entries").GetProperty("sensor").GetProperty("document");
        await Assert.That(document.GetProperty("contenttype").GetString()).IsEqualTo("application/octet-stream");
        await Assert.That(Encoding.UTF8.GetString(document.GetProperty("contentbase64").GetBytesFromBase64())).IsEqualTo(td);
    }

    [Test]
    public async Task OversizedLinkedDocumentStopsAssemblyBeforeTheNextEntry()
    {
        var calls = 0;
        await using var host = await StartAsync((request, _) =>
        {
            calls++;
            return ValueTask.FromResult(new DescriptorBundleDocument(
                new RegistryDocument(new byte[request.MaxBytes + 1])));
        }, new RegistryLimits { MaxResponseBytes = 64 * 1024 });
        await StoreAsync(host.Client);
        using var response = await GetAsync(host.Client, Bundle);
        await Assert.That((int)response.StatusCode).IsGreaterThanOrEqualTo(400);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        await Assert.That(body.RootElement.GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(null, true)]
    [Arguments("https://registry.example/bundle?pin=one", true)]
    [Arguments("https://registry.example/bundle?pin=two", false)]
    public async Task DirectBundleSelfLinkMustIdentifyTheRetrievedBundle(string? selfLink, bool valid)
    {
        var root = new Uri("https://registry.example/");
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1",
             "bundleurl":"https://registry.example/bundle?pin=one","entries":{}}
            """);
        var bundle = """{"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{}"""
            + (selfLink is null ? "}" : ",\"bundleurl\":\"" + selfLink + "\"}");
        using var handler = new StaticBundleHandler(bundle);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        ValueTask<RegistryJson> Acquire() => DescriptorBundleAcquirer.AcquireAdvertisedAsync(client, new Uri(root, Resource), metadata);

        if (valid)
        {
            await Assert.That((await Acquire()).RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(handler.Requests.Single()).IsEqualTo("https://registry.example/bundle?pin=one");
    }

    [Test]
    [Arguments(false, "", true)]
    [Arguments(true, "; charset=\"UTF-8\"", true)]
    [Arguments(false, "; charset=utf-16", false)]
    [Arguments(true, "; charset=utf-8; CHARSET=utf-8", false)]
    [Arguments(false, "repeat", false)]
    [Arguments(true, "repeat", false)]
    public async Task BundleAcquisitionRequiresAnUnambiguousUtf8MediaType(bool negotiated, string parameter, bool valid)
    {
        var root = new Uri("https://registry.example/");
        const string bundleUrl = "https://registry.example/bundle?pin=one";
        const string body = """
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","entries":{}}
            """;
        var metadata = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "bundleurl":"https://registry.example/bundle?pin=one","entries":{}}
            """);
        var mediaType = negotiated ? "application/vnd.xregistry.descriptor-bundle+json" : "application/json";
        using var handler = new StaticBundleHandler(body, parameter == "repeat" ? [mediaType, mediaType] : [mediaType + parameter]);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        var versionUri = new Uri(root, Resource + "/versions/1");
        ValueTask<RegistryJson> Acquire() => negotiated
            ? DescriptorBundleAcquirer.AcquireNegotiatedAsync(client, versionUri, metadata)
            : DescriptorBundleAcquirer.AcquireAdvertisedAsync(client, versionUri, metadata);
        if (valid)
        {
            await Assert.That((await Acquire()).RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains("Content-Type");
        }
        await Assert.That(handler.Requests.Single()).IsEqualTo(negotiated ? versionUri.AbsoluteUri : bundleUrl);
    }

    [Test]
    [Arguments("metadata")]
    [Arguments("direct")]
    [Arguments("negotiated")]
    public async Task DescriptorAcquisitionRejectsARangeMarkedResponseWithoutFallback(string mode)
    {
        var root = new Uri("https://registry.example/");
        const string bundleUrl = "https://registry.example/bundle?pin=one";
        const string body = """
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "bundleurl":"https://registry.example/bundle?pin=one","entries":{}}
            """;
        var metadata = RegistryJson.Parse(body);
        var mediaType = mode == "negotiated" ? Bundle : "application/json";
        using var handler = new StaticBundleHandler(body, [mediaType], contentRange: true);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        var versionUri = new Uri(root, Resource + "/versions/1");

        var failure = await Assert.That(async () => await (mode switch
        {
            "metadata" => DescriptorBundleAcquirer.AcquireMetadataAsync(client, versionUri),
            "direct" => DescriptorBundleAcquirer.AcquireAdvertisedAsync(client, versionUri, metadata),
            _ => DescriptorBundleAcquirer.AcquireNegotiatedAsync(client, versionUri, metadata)
        })).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        await Assert.That(handler.Requests.Single()).IsEqualTo(mode == "direct" ? bundleUrl : versionUri.AbsoluteUri);
    }

    [Test]
    [Arguments(null)]
    [Arguments("W/\"selected\"")]
    [Arguments("*")]
    public async Task BundleEvidenceNeverPromotesMissingWeakOrWildcardTags(string? responseTag)
    {
        var root = new Uri("https://registry.example/");
        const string metadata = """
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "bundleurl":"https://registry.example/bundle?pin=one","entries":{}}
            """;
        using var handler = new StaticBundleHandler(metadata, responseTag: responseTag);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        var result = await DescriptorBundleAcquirer.AcquireAdvertisedWithEvidenceAsync(
            client, new Uri(root, Resource + "/versions/1"), RegistryJson.Parse(metadata));
        await Assert.That(result.Bundle.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(result.StrongEntityTag).IsNull();
    }

    [Test]
    [Arguments(null)]
    [Arguments("\"other\"")]
    [Arguments("W/\"selected\"")]
    public async Task BundleConsumerRejectsA200ThatDoesNotConfirmTheStrongTag(string? responseTag)
    {
        var root = new Uri("https://registry.example/");
        const string bundleUrl = "https://registry.example/bundle?pin=one";
        const string metadata = """
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "bundleurl":"https://registry.example/bundle?pin=one","entries":{}}
            """;
        using var handler = new StaticBundleHandler(metadata, responseTag: responseTag);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        var failure = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireAdvertisedIfMatchAsync(
            client, new Uri(root, Resource + "/versions/1"), RegistryJson.Parse(metadata), "\"selected\"")).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        await Assert.That(handler.Requests.Single()).IsEqualTo(bundleUrl);
    }

    private sealed class StaticBundleHandler(string body, string[]? contentTypes = null, string? responseTag = null,
        bool contentRange = false) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!.AbsoluteUri);
            var content = new StringContent(body, Encoding.UTF8, "application/json");
            if (contentRange)
            {
                var size = Encoding.UTF8.GetByteCount(body);
                content.Headers.ContentRange = new(0, size - 1, size + 10);
            }
            if (contentTypes is not null)
            {
                content.Headers.ContentType = null;
                content.Headers.TryAddWithoutValidation("Content-Type", contentTypes);
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = content
            };
            if (responseTag is not null) { response.Headers.TryAddWithoutValidation("ETag", responseTag); }
            return Task.FromResult(response);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task OrdinaryDescriptorAliasResponsesDoNotPermitCachedDefaultSelections(bool bundleSupport, bool head)
    {
        await using var host = await StartAsync(bundleSupport
            ? (_, _) => throw new InvalidOperationException("Ordinary metadata must not acquire linked bytes.")
            : null);
        await StoreAsync(host.Client);
        using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, Resource);
        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.CacheControl?.Private).IsTrue();
        await Assert.That(response.Headers.CacheControl?.NoStore).IsTrue();
        if (response.Headers.ETag is { } tag)
        {
            using var conditional = new HttpRequestMessage(request.Method, Resource);
            conditional.Headers.IfNoneMatch.Add(tag);
            using var revalidated = await host.Client.SendAsync(conditional);
            await Assert.That(revalidated.StatusCode).IsEqualTo(HttpStatusCode.NotModified);
            await Assert.That(revalidated.Headers.CacheControl?.NoStore).IsTrue();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DescribedByCorrelationAcceptsANegotiatedBundleWithoutAnAdvertisedUrl(bool preserveBytes)
    {
        var viewBytes = """{ "events": { "reading": { "title": "Negotiated view" } } }"""u8.ToArray();
        var links = 0;
        await using var host = await StartAsync((_, _) =>
        {
            links++;
            return ValueTask.FromResult(new DescriptorBundleDocument(
                new RegistryDocument(viewBytes), "application/td+json")
            { PreserveExactBytes = preserveBytes });
        });
        await StoreAsync(host.Client, """
            {"entries":{"view":{"class":"thingdescription","url":"https://assets.example/views/pump",
              "affordanceselector":"/events/reading","planurl":"https://assets.example/plans/pump"}}}
            """);
        var describedBy = new Uri(host.Client.BaseAddress!, Resource);
        using var selected = await ReadJsonAsync(host.Client, Resource);
        await Assert.That(selected.RootElement.TryGetProperty("bundleurl", out _)).IsFalse();
        var metadata = RegistryJson.FromElement(selected.RootElement);
        using var client = new XRegistryHttpClient(host.Client.BaseAddress!, new() { AllowLoopbackHttp = true });
        var bundle = await DescriptorBundleAcquirer.AcquireNegotiatedAsync(client, describedBy, metadata);
        var result = DescriptorBundleAcquirer.ReadBundledThingDescription(describedBy.AbsoluteUri, metadata, bundle);
        await Assert.That(result.DescriptorUrl).IsEqualTo(describedBy);
        await Assert.That(result.EntryName).IsEqualTo("view");
        await Assert.That(result.Affordance!.Value.GetProperty("title").GetString()).IsEqualTo("Negotiated view");
        await Assert.That(result.HasExactSourceBytes).IsEqualTo(preserveBytes);
        var linked = bundle.RootElement.GetProperty("entries").GetProperty("view").GetProperty("document");
        if (preserveBytes)
        {
            await Assert.That(linked.GetProperty("contentbase64").GetString()).IsEqualTo(Convert.ToBase64String(viewBytes));
            await DescriptorBundleAcquirer.VerifyWotThingDescriptionPlanAsync(result,
                (uri, _) => ValueTask.FromResult<FederationDocument?>(uri.AbsoluteUri == "https://assets.example/plans/pump"
                    ? new(viewBytes, "application/td+json") : null));
        }
        else
        {
            await Assert.That(linked.TryGetProperty("content", out _)).IsTrue();
        }
        await Assert.That(links).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DescribedByBundleCorrelationNeverSubstitutesTheNewDefault(bool deleteSelected, bool crossReference = false)
    {
        const string linkedView = "https://assets.example/views/pump";
        var view = """{"events":{"reading":{"title":"Retained Version view"}}}"""u8.ToArray();
        var linkedReads = new List<string>();
        await using var host = await StartAsync((request, token) =>
        {
            token.ThrowIfCancellationRequested();
            linkedReads.Add(request.Url);
            return ValueTask.FromResult(new DescriptorBundleDocument(new RegistryDocument(view), "application/td+json"));
        }, advertiseDirect: true);
        await StoreAsync(host.Client, """
            {"entries":{"view":{"class":"thingdescription","url":"https://assets.example/views/pump",
              "affordanceselector":"/events/reading"}}}
            """);
        const string alias = "/descriptorgroups/assets/descriptors/alias";
        var selectedPath = crossReference ? alias : Resource;
        if (crossReference)
        {
            using var aliasCreated = await host.Client.PutAsync(alias, new StringContent(
                """{"meta":{"xref":"/descriptorgroups/assets/descriptors/pump"}}""", Encoding.UTF8, "application/json"));
            await Assert.That(aliasCreated.StatusCode).IsEqualTo(HttpStatusCode.Created)
                .Because(await aliasCreated.Content.ReadAsStringAsync());
        }
        var describedBy = new Uri(host.Client.BaseAddress!, selectedPath);
        var requests = new List<Uri>();
        ValueTask<DescriptorThingDescriptionCorrelation> Correlate() =>
            DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(describedBy.AbsoluteUri, Read, useAdvertisedBundle: true);
        if (deleteSelected)
        {
            var error = await Assert.That(async () => await Correlate()).Throws<HttpRequestException>();
            await Assert.That(error!.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(linkedReads).IsEmpty();
        }
        else
        {
            var correlation = await Correlate();
            await Assert.That(correlation.Affordance!.Value.GetProperty("title").GetString()).IsEqualTo("Retained Version view");
            await Assert.That(linkedReads.Single()).IsEqualTo(linkedView);
        }
        await Assert.That(requests.Select(static uri => uri.AbsolutePath).SequenceEqual([selectedPath, selectedPath + "/versions/1"])).IsTrue();
        using var latest = await ReadJsonAsync(host.Client, Resource);
        await Assert.That(latest.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");

        async ValueTask<FederationDocument?> Read(Uri uri, CancellationToken token)
        {
            if (uri.GetLeftPart(UriPartial.Authority) != describedBy.GetLeftPart(UriPartial.Authority))
            {
                throw new InvalidOperationException("Correlation must not fetch the linked view directly.");
            }
            requests.Add(uri);
            using var response = await host.Client.GetAsync(uri, token);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            if (requests.Count == 1)
            {
                using var published = await host.Client.PutAsync(Resource + "/versions/2?setdefaultversionid=2",
                    new StringContent("""{"entries":{"second":{"class":"example"}}}""", Encoding.UTF8, "application/json"), token);
                await Assert.That(published.StatusCode).IsEqualTo(HttpStatusCode.Created)
                    .Because(await published.Content.ReadAsStringAsync(token));
                if (deleteSelected)
                {
                    using var deleted = await host.Client.DeleteAsync(Resource + "/versions/1", token);
                    await Assert.That(deleted.IsSuccessStatusCode).IsTrue()
                        .Because(await deleted.Content.ReadAsStringAsync(token));
                }
            }
            return new FederationDocument(bytes, response.Content.Headers.ContentType?.ToString());
        }
    }

    [Test]
    public async Task AdvertisedDirectBundlePinsTheVersionAcrossDefaultChanges()
    {
        var calls = 0;
        await using var host = await StartAsync((request, _) =>
        {
            calls++;
            var bytes = request.Url == Linked ? new byte[] { 1 } : new byte[] { 2 };
            return ValueTask.FromResult(new DescriptorBundleDocument(new RegistryDocument(bytes)));
        }, advertiseDirect: true);
        await StoreAsync(host.Client);
        using var first = await ReadJsonAsync(host.Client, Resource);
        var url = first.RootElement.GetProperty("bundleurl").GetString()!;
        await Assert.That(new Uri(url).AbsolutePath).IsEqualTo(Resource + "/versions/1");
        await Assert.That(calls).IsEqualTo(0);

        using var published = await host.Client.PutAsync(Resource + "/versions/2?setdefaultversionid=2",
            new StringContent("""{"entries":{"second":{"class":"example"}}}""", Encoding.UTF8, "application/json"));
        await Assert.That(published.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await published.Content.ReadAsStringAsync());
        using var updated = await ReadJsonAsync(host.Client, Resource);
        await Assert.That(updated.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(updated.RootElement.GetProperty("bundleurl").GetString()).IsNotEqualTo(url);

        var metadataUri = new Uri(host.Client.BaseAddress!, Resource);
        using var consumer = new XRegistryHttpClient(host.Client.BaseAddress!, new() { AllowLoopbackHttp = true });
        var selectedMetadata = RegistryJson.FromElement(first.RootElement);
        var replayed = await DescriptorBundleAcquirer.AcquireAdvertisedAsync(consumer, metadataUri, selectedMetadata);
        await Assert.That(replayed.RootElement.GetProperty("bundleurl").GetString()).IsEqualTo(url);
        await Assert.That(replayed.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(replayed.RootElement.GetProperty("entries").GetProperty("schema").GetProperty("document")
            .GetProperty("contentbase64").GetString()).IsEqualTo("AQ==");
        await Assert.That(calls).IsEqualTo(2);

        var incompatibleMetadata = RegistryJson.Parse(selectedMetadata.RootElement.GetRawText()
            .Replace("schema%2Fstable", "different", StringComparison.Ordinal));
        var mismatch = await Assert.That(async () =>
            await DescriptorBundleAcquirer.AcquireAdvertisedAsync(consumer, metadataUri, incompatibleMetadata))
            .Throws<FederationException>();
        await Assert.That(mismatch!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(calls).IsEqualTo(4);

        await StoreAsync(host.Client, """{"entries":{"different":{"class":"example"}}}""",
            expected: HttpStatusCode.OK);
        var stale = await Assert.That(async () =>
            await DescriptorBundleAcquirer.AcquireAdvertisedAsync(consumer, metadataUri, selectedMetadata))
            .Throws<HttpRequestException>();
        await Assert.That(stale!.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(calls).IsEqualTo(4);
    }

    [Test]
    public async Task NegotiatedAcquisitionKeepsTheSelectedUrlAndRejectsADifferentDefault()
    {
        var calls = 0;
        await using var host = await StartAsync((_, _) =>
        {
            calls++;
            return ValueTask.FromResult(new DescriptorBundleDocument(new RegistryDocument("null"u8.ToArray()), "application/json"));
        }, advertiseDirect: true);
        await StoreAsync(host.Client, """{"entries":{"schema":{"class":"schema","url":"https://assets.example/schema"}}}""");
        var selectionUri = new Uri(host.Client.BaseAddress!, Resource);
        using var ordinary = await ReadJsonAsync(host.Client, Resource);
        var selected = RegistryJson.FromElement(ordinary.RootElement);
        var requests = 0;
        using var consumer = new XRegistryHttpClient(host.Client.BaseAddress!, new()
        {
            AllowLoopbackHttp = true,
            AuthorizationProvider = (destination, _) =>
            {
                requests++;
                if (destination.OriginalString != selectionUri.OriginalString)
                {
                    throw new InvalidOperationException("The negotiated request did not retain the selected Descriptor URL.");
                }
                return ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(null);
            }
        });

        var result = await DescriptorBundleAcquirer.AcquireNegotiatedAsync(consumer, selectionUri, selected);
        await Assert.That(result.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(result.RootElement.GetProperty("entries").GetProperty("schema").GetProperty("document")
            .GetProperty("content").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(calls).IsEqualTo(1);

        using var second = await host.Client.PutAsync(Resource + "/versions/2?setdefaultversionid=2",
            new StringContent("""{"entries":{}}""", Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var mismatch = await Assert.That(async () =>
            await DescriptorBundleAcquirer.AcquireNegotiatedAsync(consumer, selectionUri, selected)).Throws<FederationException>();
        await Assert.That(mismatch!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(requests).IsEqualTo(2);
    }

    [Test]
    public async Task DottedPortablePropertyIsNotARegistryVersionAttribute()
    {
        const string json = """
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "acme.servicekind":"sensor","thingdescription":{"view":{"url":"https://assets.example/td"}}}
            """;
        var selected = RegistryDomainRules.SelectDescriptorThingDescription(RegistryJson.Parse(json));
        await Assert.That(selected.Name).IsEqualTo("view");
        var root = new Uri("https://registry.example/");
        using var handler = new StaticBundleHandler(json, ["application/json"]);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        var failure = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireMetadataAsync(
            client, new Uri(root, Resource + "/versions/1"))).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/acme.servicekind");
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task OrdinaryDescriptorConsumerChecksTheSelectedVersionWithoutFallingBack()
    {
        await using var host = await StartAsync(null);
        await StoreAsync(host.Client);
        var root = host.Client.BaseAddress!;
        var alias = new Uri(root, Resource);
        var exact = new Uri(root, Resource + "/versions/1");
        var missing = new Uri(root, Resource + "/versions/missing");
        var version = RegistryPath.Parse(Resource + "/versions/1");
        var requests = new List<Uri>();
        using var consumer = new XRegistryHttpClient(root, new()
        {
            AllowLoopbackHttp = true,
            AuthorizationProvider = (destination, _) =>
            {
                requests.Add(destination);
                return ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(null);
            }
        });
        var initial = await DescriptorBundleAcquirer.AcquireMetadataAsync(consumer, alias, version);
        await Assert.That(initial.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(initial.RootElement.GetProperty("entries").GetProperty("schema").TryGetProperty("document", out _)).IsFalse();
        using var updated = await host.Client.PutAsync(Resource + "/versions/2?setdefaultversionid=2",
            new StringContent("""{"entries":{}}""", Encoding.UTF8, "application/json"));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var changed = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireMetadataAsync(consumer, alias, version))
            .Throws<FederationException>();
        await Assert.That(changed!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        var retained = await DescriptorBundleAcquirer.AcquireMetadataAsync(consumer, exact, version);
        await Assert.That(retained.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        var unavailable = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireMetadataAsync(consumer, missing))
            .Throws<HttpRequestException>();
        await Assert.That(unavailable!.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(string.Join('|', requests.Select(uri => uri.AbsoluteUri))).IsEqualTo(
            string.Join('|', new[] { alias, alias, exact, missing }.Select(uri => uri.AbsoluteUri)));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OrdinaryDescriptorConsumerRejectsBundleMediaOrBundledEntryShape(bool wrongMedia)
    {
        var root = new Uri("https://registry.example/");
        var media = wrongMedia ? Bundle : "application/json";
        const string bundled = """
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "entries":{"view":{"class":"thingdescription","url":"https://assets.example/view",
               "document":{"contenttype":"application/td+json","content":{"title":"Pump"}}}}}
            """;
        using var handler = new StaticBundleHandler(bundled, [media]);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        ValueTask<RegistryJson> Acquire() => DescriptorBundleAcquirer.AcquireMetadataAsync(
            client, new Uri(root, Resource + "/versions/1"));
        if (wrongMedia)
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains("Content-Type");
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/entries/view/document");
        }
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("/endpoints/assets/descriptors/pump/versions/1")]
    [Arguments("/descriptorgroups/assets/messages/pump/versions/1")]
    [Arguments("/descriptorgroup/assets/descriptors/pump/versions/1")]
    public async Task DescriptorResponseIdentityMustUseThePinnedDescriptorCollections(string xid)
    {
        var root = new Uri("https://registry.example/");
        var json = $$"""
            {"xid":"{{xid}}","descriptorid":"pump","versionid":"1","entries":{},
             "bundleurl":"https://registry.example/bundle?pin=one"}
            """;
        using var handler = new StaticBundleHandler(json);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        var metadataUri = new Uri(root, Resource + "/versions/1");
        var ordinary = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireMetadataAsync(client, metadataUri))
            .Throws<FederationException>();
        await Assert.That(ordinary!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var wrongSelection = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireMetadataAsync(
            client, metadataUri, RegistryPath.Parse(xid))).Throws<ArgumentException>();
        await Assert.That(wrongSelection!.ParamName).IsEqualTo("expectedVersion");
        var bundle = await Assert.That(async () =>
            await DescriptorBundleAcquirer.AcquireAdvertisedAsync(client, metadataUri, RegistryJson.Parse(json)))
            .Throws<FederationException>();
        await Assert.That(bundle!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(handler.Requests.Single()).IsEqualTo(metadataUri.AbsoluteUri);
    }

    [Test]
    [Arguments("application/json; charset=\"UTF-8\"", "example", true)]
    [Arguments("application/json; charset=utf-16", "example", false)]
    [Arguments("application/json; profile=one; PROFILE=two", "example", false)]
    [Arguments("application/octet-stream; name=a; NAME=b", "example", false)]
    [Arguments("application/octet-stream; charset=utf-16", "thingdescription", false)]
    public async Task LinkedBundleMediaDeclarationsAreValidatedByBothProducerAndConsumer(string contentType, string entryClass, bool valid)
    {
        await using var host = await StartAsync((_, _) => ValueTask.FromResult(
            new DescriptorBundleDocument(new RegistryDocument("null"u8.ToArray()), contentType)));
        await StoreAsync(host.Client,
            $$$"""{"entries":{"sample":{"class":"{{{entryClass}}}","url":"https://assets.example/sample"}} }""");
        using var response = await GetAsync(host.Client, Bundle);
        await Assert.That(response.StatusCode).IsEqualTo(valid ? HttpStatusCode.OK : HttpStatusCode.BadGateway);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        if (valid)
        {
            var linked = body.RootElement.GetProperty("entries").GetProperty("sample").GetProperty("document");
            await Assert.That(linked.GetProperty("contenttype").GetString()).IsEqualTo(contentType);
            await Assert.That(linked.GetProperty("content").ValueKind).IsEqualTo(JsonValueKind.Null);
        }
        else
        {
            await Assert.That(body.RootElement.GetProperty("code").GetString()).IsEqualTo("descriptor_bundle_unavailable");
        }

        var representation = new JsonObject
        {
            ["entries"] = new JsonObject
            {
                ["sample"] = new JsonObject
                {
                    ["class"] = entryClass,
                    ["url"] = "https://assets.example/sample",
                    ["document"] = new JsonObject { ["contenttype"] = contentType, ["contentbase64"] = "bnVsbA==" }
                }
            }
        };
        var bundled = RegistryJson.Parse(representation.ToJsonString());
        if (valid)
        {
            RegistryDomainRules.ValidateDescriptorBundle(bundled);
        }
        else
        {
            var failure = await Assert.That(() => RegistryDomainRules.ValidateDescriptorBundle(bundled)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/entries/sample/document/contenttype");
        }
    }

    [Test]
    public async Task WithoutAReaderDescriptorServingRemainsMetadataOnly()
    {
        await using var host = await StartAsync(null);
        await StoreAsync(host.Client);
        using var response = await GetAsync(host.Client, Bundle);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(response.Headers.Vary.Contains("Accept")).IsFalse();
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        await Assert.That(body.RootElement.GetProperty("entries").GetProperty("schema").TryGetProperty("document", out _)).IsFalse();
        using var consumer = new XRegistryHttpClient(host.Client.BaseAddress!, new() { AllowLoopbackHttp = true });
        var failure = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireNegotiatedAsync(
            consumer, new Uri(host.Client.BaseAddress!, Resource + "/versions/1"), RegistryJson.FromElement(body.RootElement)))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MetadataOnlyDescriptorHostCanAuthorizeDisclosureWithoutEnablingBundles(bool documentView)
    {
        var deny = false;
        var calls = 0;
        await using var host = await StartAsync(reader: null, authorize: (request, _) =>
        {
            calls++;
            var inline = request.Metadata.RootElement.GetProperty("entries").GetProperty("inline");
            return ValueTask.FromResult(!request.IsBundle && inline.GetProperty("value").GetInt32() == 2 && !deny);
        });
        await StoreAsync(host.Client);
        using var allowed = await Fetch(Bundle);
        await Assert.That(allowed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(allowed.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(allowed.Headers.ETag).IsNull();
        await Assert.That(allowed.Headers.CacheControl!.NoStore).IsTrue();
        using var body = JsonDocument.Parse(await allowed.Content.ReadAsByteArrayAsync());
        await Assert.That(body.RootElement.GetProperty("self").GetString()!.StartsWith('#')).IsEqualTo(documentView);
        await Assert.That(body.RootElement.TryGetProperty("bundleurl", out _)).IsFalse();
        await Assert.That(body.RootElement.GetProperty("entries").GetProperty("schema").GetProperty("url").GetString())
            .IsEqualTo(Linked);

        deny = true;
        using var blocked = await Fetch("application/json");
        await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var problem = JsonDocument.Parse(await blocked.Content.ReadAsByteArrayAsync());
        await Assert.That(problem.RootElement.TryGetProperty("entries", out _)).IsFalse();
        await Assert.That(calls).IsEqualTo(2);

        async Task<HttpResponseMessage> Fetch(string accept)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                Resource + "/versions/1" + (documentView ? "$doc" : ""));
            request.Headers.Accept.ParseAdd(accept);
            request.Headers.IfNoneMatch.ParseAdd("*");
            return await host.Client.SendAsync(request);
        }
    }

    [Test]
    public async Task DescriptorDisclosureChecksInlinedEntitiesAndRechecksOnlyTheRequestedCursorPage()
    {
        string? deniedXid = null;
        var observed = new List<string>();
        await using var host = await StartAsync(reader: null, authorize: (request, _) =>
        {
            var xid = request.Metadata.RootElement.GetProperty("xid").GetString()!;
            if (request.IsBundle || request.Path.ToXid() != xid)
            {
                throw new InvalidOperationException("The disclosure policy must receive the rendered Descriptor's exact identity.");
            }
            observed.Add(xid);
            return ValueTask.FromResult(xid != deniedXid);
        }, enablePaginationUpdates: true);
        await StoreAsync(host.Client);
        using var storeSecond = await host.Client.PutAsync(Resource + "/versions/2",
            new StringContent(Metadata, Encoding.UTF8, "application/json"));
        await Assert.That(storeSecond.StatusCode).IsEqualTo(HttpStatusCode.Created);

        deniedXid = Resource;
        using var inline = await host.Client.GetAsync("/descriptorgroups/assets$doc?inline=descriptors");
        await Assert.That(inline.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var inlineProblem = JsonDocument.Parse(await inline.Content.ReadAsByteArrayAsync());
        await Assert.That(inlineProblem.RootElement.TryGetProperty("descriptors", out _)).IsFalse();
        await Assert.That(observed.Single()).IsEqualTo(Resource);

        deniedXid = null;
        observed.Clear();
        using var capabilities = await host.Client.PatchAsync("/capabilities",
            new StringContent("""{"pagination":true}""", Encoding.UTF8, "application/json"));
        capabilities.EnsureSuccessStatusCode();
        using var first = await host.Client.GetAsync(Resource + "/versions$doc?limit=1");
        first.EnsureSuccessStatusCode();
        await Assert.That(first.Headers.CacheControl!.NoStore).IsTrue();
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsByteArrayAsync());
        var firstId = firstBody.RootElement.EnumerateObject().Single().Name;
        await Assert.That(observed.Single()).IsEqualTo(Resource + "/versions/" + firstId);
        deniedXid = Resource + "/versions/" + (firstId == "1" ? "2" : "1");
        var field = first.Headers.GetValues("Link").Single();
        var next = field.Split(',').Single(link => link.Contains("rel=next", StringComparison.Ordinal)).Trim();
        var cursorPath = new Uri(next[1..next.IndexOf('>')]).PathAndQuery;

        observed.Clear();
        using var blocked = await host.Client.GetAsync(cursorPath);
        await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(blocked.Headers.GetValues("Link").Single().Contains("cursor=", StringComparison.Ordinal)).IsFalse();
        using var blockedBody = JsonDocument.Parse(await blocked.Content.ReadAsByteArrayAsync());
        await Assert.That(blockedBody.RootElement.TryGetProperty(firstId == "1" ? "2" : "1", out _)).IsFalse();
        await Assert.That(observed.Single()).IsEqualTo(deniedXid);

        var expected = deniedXid;
        deniedXid = null;
        observed.Clear();
        using var allowed = await host.Client.GetAsync(cursorPath);
        allowed.EnsureSuccessStatusCode();
        using var allowedBody = JsonDocument.Parse(await allowed.Content.ReadAsByteArrayAsync());
        await Assert.That(allowedBody.RootElement.EnumerateObject().Single().Value.GetProperty("xid").GetString())
            .IsEqualTo(expected);
        await Assert.That(observed.Single()).IsEqualTo(expected);
    }

    private static Task<HttpTests.TestHost> StartAsync(
        Func<DescriptorBundleRequest, CancellationToken, ValueTask<DescriptorBundleDocument>>? reader,
        RegistryLimits? limits = null, bool advertiseDirect = false,
        Func<DescriptorResponseAuthorization, CancellationToken, ValueTask<bool>>? authorize = null,
        bool enablePaginationUpdates = false) =>
        HttpTests.TestHost.StartAsync(model: BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor),
            limits: limits, useBoundPublicRoot: advertiseDirect || enablePaginationUpdates,
            allowCapabilityUpdates: enablePaginationUpdates,
            httpOptions: new()
            {
                DescriptorBundleReader = reader,
                AdvertiseDescriptorBundleUrls = advertiseDirect,
                AuthorizeDescriptorResponse = authorize
            },
            started: context => context.Response.Headers.Vary = "Origin");

    private static async Task StoreAsync(HttpClient client, string metadata = Metadata,
        HttpStatusCode expected = HttpStatusCode.Created)
    {
        using var response = await client.PutAsync(Resource + "/versions/1",
            new StringContent(metadata, Encoding.UTF8, "application/json"));
        await Assert.That(response.StatusCode).IsEqualTo(expected)
            .Because(await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string accept,
        string? ifNoneMatch = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Resource + "/versions/1");
        request.Headers.Accept.ParseAdd(accept);
        if (ifNoneMatch is not null) { request.Headers.IfNoneMatch.ParseAdd(ifNoneMatch); }
        if (ifMatch is not null) { request.Headers.IfMatch.ParseAdd(ifMatch); }
        return await client.SendAsync(request);
    }

    [Test]
    [Arguments(@"https://types.example/\u0050ump#motor", true)]
    [Arguments("https://types.example/pump#motor", false)]
    [Arguments("https://TYPES.example/Pump#motor", false)]
    [Arguments("https://types.example/%50ump#motor", false)]
    [Arguments("https://types.example/Pump#Motor", false)]
    [Arguments("https://types.example/Pump", false)]
    public async Task NegotiatedMetadataComparesDecodedEntityTypeOrdinally(string supplied, bool matches)
    {
        const string metadata = """
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "entityid":"urn:pump","entitytype":"https://types.example/Pump#motor",
             "entries":{"label":{"class":"example","value":"fixed"}}}
            """;
        var root = new Uri("https://registry.example/");
        var version = new Uri(root, Resource + "/versions/1");
        var body = metadata.Replace("https://types.example/Pump#motor", supplied, StringComparison.Ordinal);
        using var handler = new StaticBundleHandler(body, [Bundle]);
        using var http = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(root, http);
        ValueTask<RegistryJson> Acquire() =>
            DescriptorBundleAcquirer.AcquireNegotiatedAsync(client, version, RegistryJson.Parse(metadata));
        if (matches)
        {
            var result = await Acquire();
            await Assert.That(result.RootElement.GetProperty("entitytype").GetString()).IsEqualTo("https://types.example/Pump#motor");
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains("selected Descriptor Version");
        }
        await Assert.That(handler.Requests.Single()).IsEqualTo(version.AbsoluteUri);
    }

    private const string EventUrl = "https://registry.example" + Resource + "/versions/1";
    private const string ViewUrl = "https://assets.example/views/selected";
    private const string EventMetadata = """
        {"descriptorid":"pump","versionid":"1","entityid":"urn:pump","entries":{
          "alternate":{"class":"thingdescription","url":"https://assets.example/views/default"},
          "selected":{"class":"thingdescription","url":"https://assets.example/views/selected",
                      "affordanceselector":"/events/reading"}}}
        """;
    private const string EventView = """
        {"@context":"https://www.w3.org/2022/wot/td/v1.1","title":"Pump","security":["nosec_sc"],
         "securityDefinitions":{"nosec_sc":{"scheme":"nosec"}},
         "events":{"reading":{"title":"Pressure","forms":[{"href":"https://assets.example/pressure"}]}}}
        """;

    [Test]
    [Arguments(true, "/entityid")]
    [Arguments(false, "/entries")]
    public async Task MissingDescriptorFieldsStopLinkedReads(bool missingIdentity, string path)
    {
        var root = JsonNode.Parse(EventMetadata)!.AsObject();
        root["name"] = "urn:pump";
        root["description"] = ViewUrl;
        root["documentation"] = ViewUrl;
        if (missingIdentity) { root.Remove("entityid"); }
        else
        {
            root["entries"]!.AsObject().Remove("alternate");
            root["entries"]!["selected"]!["class"] = "example";
        }
        var calls = new List<string>();
        ValueTask<FederationDocument?> Read(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri.OriginalString);
            var bytes = Encoding.UTF8.GetBytes(root.ToJsonString());
            if (uri.OriginalString == EventUrl)
            {
                // The event profile designates this Descriptor as the source identity.
                if (!RegistryDomainRules.MatchesDescriptorEventSource(RegistryJson.Parse(bytes).RootElement, "urn:pump", token))
                {
                    throw new InvalidDataException("Wrong event source.");
                }
            }
            return ValueTask.FromResult<FederationDocument?>(new(bytes, "application/json"));
        }
        var failure = await Assert.That(async () =>
            await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(EventUrl, Read, "selected")).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
        await Assert.That(calls.SequenceEqual([EventUrl])).IsTrue();
    }

    [Test]
    [Arguments("descriptor", "descriptor")]
    [Arguments("media", "descriptor")]
    [Arguments("shape", "descriptor")]
    [Arguments("selection", "descriptor")]
    [Arguments("unavailable", "descriptor,view")]
    [Arguments("selector", "descriptor,view")]
    [Arguments("invalid", "descriptor,view,validate")]
    [Arguments("valid", "descriptor,view,validate,use:Pressure")]
    public async Task AcquisitionStopsAtFirstFailedStageWithoutRetry(string scenario, string expected)
    {
        var trace = new List<string>();
        var urls = new List<string>();
        var metadata = scenario == "shape" ? EventMetadata.Replace(ViewUrl, "relative", StringComparison.Ordinal) : EventMetadata;
        var view = scenario switch
        {
            "selector" => EventView.Replace("\"reading\"", "\"other\"", StringComparison.Ordinal),
            "invalid" => EventView.Replace("\"nosec_sc\":", "\"unrelated\":", StringComparison.Ordinal),
            _ => EventView
        };
        ValueTask<FederationDocument?> Read(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            urls.Add(uri.OriginalString);
            var descriptor = uri.OriginalString == EventUrl;
            trace.Add(descriptor ? "descriptor" : "view");
            var unavailable = descriptor ? scenario == "descriptor" : scenario == "unavailable";
            return ValueTask.FromResult<FederationDocument?>(unavailable ? null :
                new(Encoding.UTF8.GetBytes(descriptor ? metadata : view),
                    descriptor ? scenario == "media" ? "text/plain" : "application/json" : "application/td+json"));
        }
        async Task Process()
        {
            var result = await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(EventUrl, Read,
                scenario == "selection" ? "missing" : "selected");
            await Assert.That(result.EntryName).IsEqualTo("selected");
            trace.Add("validate");
            using var stream = result.Document.OpenRead();
            using var td = await JsonDocument.ParseAsync(stream);
            // Caller profile: a resolving selector does not establish that the TD's security references resolve.
            var definitions = td.RootElement.GetProperty("securityDefinitions");
            foreach (var scheme in td.RootElement.GetProperty("security").EnumerateArray())
            {
                if (!definitions.TryGetProperty(scheme.GetString()!, out _))
                {
                    throw new InvalidDataException("Undefined security scheme: " + scheme.GetString());
                }
            }
            var title = result.Affordance!.Value.GetProperty("title").GetString();
            await Assert.That(title).IsEqualTo("Pressure");
            trace.Add("use:" + title);
        }
        if (scenario is "shape" or "selection" or "selector")
        {
            var failure = await Assert.That(Process).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo(scenario switch
            {
                "shape" => "/entries/selected/url",
                "selection" => "/entries",
                _ => "/affordanceselector"
            });
        }
        else if (scenario == "invalid")
        {
            var failure = await Assert.That(Process).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).IsEqualTo("Undefined security scheme: nosec_sc");
        }
        else if (scenario == "valid") { await Process(); }
        else
        {
            var failure = await Assert.That(Process).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(scenario == "media" ? FederationErrorCode.InvalidPackage : FederationErrorCode.Unavailable);
            await Assert.That(failure.Message).Contains(scenario == "unavailable" ? "Thing Description" : "Descriptor");
        }
        await Assert.That(string.Join(',', trace)).IsEqualTo(expected);
        await Assert.That(urls.SequenceEqual(expected == "descriptor" ? [EventUrl] : new[] { EventUrl, ViewUrl })).IsTrue();
    }

    [Test]
    [Arguments(EventUrl, "authorize", 1)]
    [Arguments(EventUrl, "outbound", 2)]
    [Arguments(EventUrl, "accept", 4)]
    [Arguments(ViewUrl, "authorize", 5)]
    [Arguments(ViewUrl, "outbound", 6)]
    [Arguments(ViewUrl, "accept", 8)]
    [Arguments(null, null, 9)]
    public async Task CallerPolicyGatesFetchAndCorrelation(string? deniedUrl, string? decision, int steps)
    {
        var trace = new List<string>();
        var permitted = new HashSet<string>([EventUrl, ViewUrl], StringComparer.Ordinal);
        var destinations = new HashSet<string>(["registry.example", "assets.example"], StringComparer.Ordinal);
        var metadata = decision == "accept" && deniedUrl == EventUrl
            ? EventMetadata.Replace("urn:pump", "urn:other", StringComparison.Ordinal) : EventMetadata;
        var view = decision == "accept" && deniedUrl == ViewUrl
            ? EventView.Replace("\"nosec_sc\":", "\"unrelated\":", StringComparison.Ordinal) : EventView;
        if (decision == "authorize") { permitted.Remove(deniedUrl!); }
        if (decision == "outbound") { destinations.Remove(new Uri(deniedUrl!).Host); }

        ValueTask<FederationDocument?> Read(Uri url, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var key = url.OriginalString;
            trace.Add("authorize:" + key);
            if (!permitted.Contains(key)) { throw new UnauthorizedAccessException("authorize"); }
            trace.Add("outbound:" + key);
            if (!destinations.Contains(url.Host)) { throw new UnauthorizedAccessException("outbound"); }
            trace.Add("fetch:" + key);
            var document = key == EventUrl ? new FederationDocument(Encoding.UTF8.GetBytes(metadata), "application/json")
                : new FederationDocument(Encoding.UTF8.GetBytes(view), "application/td+json");
            trace.Add("accept:" + key);
            using var bytes = document.OpenRead();
            using var json = JsonDocument.Parse(bytes);
            var content = json.RootElement;
            var accepted = key == EventUrl
                ? RegistryDomainRules.MatchesDescriptorEventSource(content, "urn:pump", token)
                : content.GetProperty("security").EnumerateArray().All(scheme =>
                    content.GetProperty("securityDefinitions").TryGetProperty(scheme.GetString()!, out _));
            if (!accepted) { throw new UnauthorizedAccessException("accept"); }
            return ValueTask.FromResult<FederationDocument?>(document);
        }
        async Task Process()
        {
            var result = await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(EventUrl, Read, "selected");
            trace.Add("use:" + result.Affordance!.Value.GetProperty("title").GetString());
        }
        if (decision is null) { await Process(); }
        else
        {
            var error = await Assert.That(Process).Throws<UnauthorizedAccessException>();
            await Assert.That(error!.Message).IsEqualTo(decision);
        }
        string[] allowed = ["authorize:" + EventUrl, "outbound:" + EventUrl, "fetch:" + EventUrl, "accept:" + EventUrl,
            "authorize:" + ViewUrl, "outbound:" + ViewUrl, "fetch:" + ViewUrl, "accept:" + ViewUrl, "use:Pressure"];
        await Assert.That(trace.SequenceEqual(allowed.Take(steps))).IsTrue();
    }

    [Test]
    public async Task RequiredLinkAvailabilityAndByteStabilityAreIndependent()
    {
        var calls = new List<string>();
        string? current = EventView;
        ValueTask<FederationDocument?> Read(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri.OriginalString);
            var content = uri.OriginalString == EventUrl ? EventMetadata : current;
            return ValueTask.FromResult<FederationDocument?>(content is null ? null : new(Encoding.UTF8.GetBytes(content), "application/json"));
        }
        async Task<byte[]> Acquire()
        {
            var result = await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(EventUrl, Read, "selected");
            await Assert.That(result.HasExactSourceBytes).IsTrue();
            using var stream = result.Document.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            return bytes.ToArray();
        }
        var first = await Acquire();
        await Assert.That(first.SequenceEqual(Encoding.UTF8.GetBytes(EventView))).IsTrue();
        await Assert.That((await Acquire()).SequenceEqual(first)).IsTrue();
        current = EventView.Replace("Pressure", "Flow", StringComparison.Ordinal);
        var changed = await Acquire();
        await Assert.That(changed.SequenceEqual(first)).IsFalse();
        await Assert.That(changed.SequenceEqual(Encoding.UTF8.GetBytes(current))).IsTrue();
        current = null;
        var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(calls.SequenceEqual(Enumerable.Repeat(new[] { EventUrl, ViewUrl }, 4).SelectMany(pair => pair))).IsTrue();
    }
}
