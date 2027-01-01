// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Publication.Server;
using XRegistry.Storage.File;

namespace XRegistry.Federation.Tests;

public class WotRegistryResolverTests
{
    private const string DescriptorUrl = "https://registry.example/descriptorgroups/events/descriptors/pump/versions/1";

    [Test]
    public async Task HostCompletionBoundsTheCombinedEncodedOutput()
    {
        var partial = RegistryJson.Parse("""
            { "title": "Pump", "security": "public", "securityDefinitions": { "public": { "scheme": "nosec" } },
              "properties": { "level": { "type": "number" } } }
            """);
        var host = RegistryJson.Parse("""
            {"properties":{"level":{"forms":[{"href":"https://device.example/level"}]}}}
            """);
        const string expected = """
            {"title":"Pump","security":"public","securityDefinitions":{"public":{"scheme":"nosec"}},"properties":{"level":{"type":"number","forms":[{"href":"https://device.example/level"}]}}}
            """;

        var completed = WotThingDescriptionCompletion.Complete(partial, host, new(new(maxResultBytes: expected.Length)));
        await Assert.That(completed.RootElement.GetRawText()).IsEqualTo(expected);
        var failure = await Assert.That(() => WotThingDescriptionCompletion.Complete(
            partial, host, new(new(maxResultBytes: expected.Length - 1)))).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task HostCompletionRejectsOversizeBeforeValidatingCompletedSecurity()
    {
        var partial = RegistryJson.Parse("""{"title":"Pump","security":"unknown"}""");
        var host = RegistryJson.Parse("""{"securityDefinitions":{"public":{"scheme":"nosec"}}}""");
        var failure = await Assert.That(() => WotThingDescriptionCompletion.Complete(
            partial, host, new(new(maxResultBytes: 64)))).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments("zone", "channel", null)]
    [Arguments("unit", "channel", "must not replace 'unit'")]
    [Arguments("zone", "port", "must not replace 'port'")]
    public async Task HostCompletionAddsUriVariablesToAuthoredMaps(string thingVariable, string localVariable, string? error)
    {
        var partial = RegistryJson.Parse("""
            {"title":"Pump","security":"public","securityDefinitions":{"public":{"scheme":"nosec"}},
             "uriVariables":{"unit":{"type":"string"}},
             "properties":{"level":{"uriVariables":{"port":{"type":"integer"}}}}}
            """);
        var host = RegistryJson.Parse($$$$"""
            {"uriVariables":{"{{{{thingVariable}}}}":{"type":"integer"}},
             "properties":{"level":{"uriVariables":{"{{{{localVariable}}}}":{"type":"boolean"}},
              "forms":[{"href":"https://device.example/{unit}/{port}{?zone,channel}"}]}}}
            """);
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host);
        if (error is not null)
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
            return;
        }

        var completed = Complete().RootElement;
        var shared = completed.GetProperty("uriVariables");
        var local = completed.GetProperty("properties").GetProperty("level").GetProperty("uriVariables");
        await Assert.That(shared.GetProperty("unit").GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(shared.GetProperty("zone").GetProperty("type").GetString()).IsEqualTo("integer");
        await Assert.That(local.GetProperty("port").GetProperty("type").GetString()).IsEqualTo("integer");
        await Assert.That(local.GetProperty("channel").GetProperty("type").GetString()).IsEqualTo("boolean");
    }

    [Test]
    [Arguments(false, "problem", null)]
    [Arguments(true, "problem", null)]
    [Arguments(true, "existing", "must not replace")]
    public async Task HostCompletionSuppliesNewResponseSchemaWithoutReplacingAuthoredSchemas(
        bool hasAuthoredMap, string schemaName, string? error)
    {
        var source = JsonNode.Parse("""
            {"title":"Pump","security":"public","securityDefinitions":{"public":{"scheme":"nosec"}},
             "schemaDefinitions":{"existing":{"type":"number"}},"properties":{"level":{"type":"number"}}}
            """)!.AsObject();
        if (!hasAuthoredMap) { source.Remove("schemaDefinitions"); }
        var partial = RegistryJson.Parse(source.ToJsonString());
        var host = RegistryJson.Parse($$$$"""
            {"schemaDefinitions":{"{{{{schemaName}}}}":{"type":"string"}},
             "properties":{"level":{"forms":[{"href":"https://device.example/level",
              "additionalResponses":[{"schema":"{{{{schemaName}}}}"}]}]}}}
            """);
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host);
        if (error is not null)
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
            return;
        }

        var completed = Complete().RootElement;
        var schemas = completed.GetProperty("schemaDefinitions");
        await Assert.That(schemas.GetProperty("problem").GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(schemas.TryGetProperty("existing", out var existing)).IsEqualTo(hasAuthoredMap);
        if (hasAuthoredMap)
        {
            await Assert.That(existing.GetProperty("type").GetString()).IsEqualTo("number");
        }
        var response = completed.GetProperty("properties").GetProperty("level").GetProperty("forms")[0]
            .GetProperty("additionalResponses")[0];
        await Assert.That(response.GetProperty("schema").GetString()).IsEqualTo("problem");
    }

    [Test]
    [Arguments("""{"response":{"contentType":"text/plain"},"additionalResponses":[{"schema":"problem","success":false}]}""", null)]
    [Arguments("""{"response":{}}""", "response must be an object with a contentType")]
    [Arguments("""{"response":{"contentType":"text/*"}}""", "concrete media type")]
    [Arguments("""{"additionalResponses":{"schema":"problem"}}""", "array of objects")]
    [Arguments("""{"additionalResponses":[{"schema":"Problem"}]}""", "name an entry in schemaDefinitions")]
    [Arguments("""{"additionalResponses":[{"success":"true"}]}""", "must be Boolean")]
    public async Task HostCompletionChecksResponseMediaAndNamedSchemas(string fields, string? error)
    {
        var partial = RegistryJson.Parse("""
            {"title":"Pump","security":"public","securityDefinitions":{"public":{"scheme":"nosec"}},
             "schemaDefinitions":{"problem":{"type":"object"}},"properties":{"level":{"type":"number"}}}
            """);
        var host = JsonNode.Parse("""{"properties":{"level":{"forms":[]}}}""")!;
        var form = JsonNode.Parse(fields)!.AsObject();
        form["href"] = "/level";
        host["properties"]!["level"]!["forms"]!.AsArray().Add((JsonNode)form);
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, RegistryJson.Parse(host.ToJsonString()));
        if (error is not null)
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
            return;
        }
        var completed = Complete().RootElement.GetProperty("properties").GetProperty("level").GetProperty("forms")[0];
        await Assert.That(completed.GetProperty("response").GetProperty("contentType").GetString()).IsEqualTo("text/plain");
        var additional = completed.GetProperty("additionalResponses")[0];
        await Assert.That(additional.GetProperty("schema").GetString()).IsEqualTo("problem");
        await Assert.That(additional.GetProperty("success").GetBoolean()).IsFalse();
    }

    [Test]
    [Arguments("""{"model":"1.0"}""", """{"instance":"build-1"}""", null)]
    [Arguments("""{"model":"1.0"}""", null, "requires a string instance")]
    [Arguments("""{"instance":"original"}""", """{"instance":"new"}""", "must not replace")]
    [Arguments("""{"model":"1.0"}""", """{"model":"2.0"}""", "may only add version.instance")]
    [Arguments("""{"model":"1.0"}""", """{"instance":42}""", "requires a string instance")]
    public async Task HostCompletionAddsOnlyTheMissingInstanceVersion(string authored, string? supplied, string? error)
    {
        var partial = RegistryJson.Parse($$"""{"title":"Pump","version":{{authored}} }""");
        var suppliedVersion = supplied is null ? "" : ",\"version\":" + supplied;
        var host = RegistryJson.Parse($$$"""
            {"security":"public","securityDefinitions":{"public":{"scheme":"nosec"}}{{{suppliedVersion}}} }
            """);
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host);
        if (error is not null)
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
            return;
        }
        var version = Complete().RootElement.GetProperty("version");
        await Assert.That(version.GetProperty("model").GetString()).IsEqualTo("1.0");
        await Assert.That(version.GetProperty("instance").GetString()).IsEqualTo("build-1");
    }

    [Test]
    [Arguments("""{"title":"Pump","id":"urn:example:pump#sensor"}""", null)]
    [Arguments("""{"title":"Pump","id":"https://caf\u00e9.example/pompe#d\u00e9bit"}""", null)]
    [Arguments("""{"title":"Pump"}""", null)]
    [Arguments("""{"title":42}""", "string title")]
    [Arguments("""{"id":"urn:example:pump"}""", "string title")]
    [Arguments("""{"title":"Pump","id":"pumps/first"}""", "absolute URI")]
    [Arguments("""{"title":"Pump","id":"pompes/d\u00e9bit"}""", "absolute URI")]
    [Arguments("""{"title":"Pump","id":null}""", "absolute URI")]
    public async Task HostCompletionChecksTitleAndAnOptionalAbsoluteIdentity(string source, string? error)
    {
        var partial = RegistryJson.Parse(source);
        var host = RegistryJson.Parse("""{"security":"public","securityDefinitions":{"public":{"scheme":"nosec"}}}""");
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host);
        if (error is not null)
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
            return;
        }
        var result = Complete().RootElement;
        await Assert.That(result.GetProperty("title").GetString()).IsEqualTo("Pump");
        var expected = partial.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
        await Assert.That(result.TryGetProperty("id", out var actual) ? actual.GetString() : null).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""[{"href":"../manual#setup","anchor":"#pump","rel":"service-doc","hreflang":["en","fr"],"type":"text/html"},{"href":"urn:model:1","rel":"type"},{"href":"urn:model:2","rel":"type"},{"href":"https://device.example/caf\u00e9","hreflang":"fr"}]""", null)]
    [Arguments("""[{"href":"../caf\u00e9"}]""", null)]
    [Arguments("""[{"href":"//caf\u00e9.example/manual?variant=\ue000"}]""", null)]
    [Arguments("""[{"href":"caf\u00e9:manual"}]""", "link href must be a URI or IRI reference")]
    [Arguments("""[{"href":"/manual#\ue000"}]""", "link href must be a URI or IRI reference")]
    [Arguments("""[{"href":"/caf\u00e9%zz"}]""", "link href must be a URI or IRI reference")]
    [Arguments("""{"href":"/manual"}""", "array of Link objects")]
    [Arguments("""[null]""", "link must be an object")]
    [Arguments("""[{"rel":"icon"}]""", "link href must be a URI or IRI reference")]
    [Arguments("""[{"href":"https://device.example/{id}"}]""", "link href must be a URI or IRI reference")]
    [Arguments("""[{"href":"/manual","anchor":"bad path"}]""", "link anchor must be a URI or IRI reference")]
    [Arguments("""[{"href":"/manual","rel":["service-doc"]}]""", "link rel must be a string")]
    [Arguments("""[{"href":"/manual","type":"text/html; charset=utf-8"}]""", null)]
    [Arguments("""[{"href":"/manual","type":"text/*"}]""", "link type must be a concrete media type")]
    [Arguments("""[{"href":"/manual","type":"text/html; charset=utf-8; Charset=ascii"}]""",
        "link type requires distinct, valued media type parameters")]
    [Arguments("""[{"href":"/icon","rel":"icon","sizes":"16x16  32x64"}]""", null)]
    [Arguments("""[{"href":"/icon","rel":"icon","sizes":"   "}]""", "sizes member requires one or more dimensions")]
    [Arguments("""[{"href":"/icon","rel":"icon","sizes":"16x16 32x0"}]""", "sizes member requires positive dimensions")]
    [Arguments("""[{"href":"/icon","rel":"icon","sizes":"16x16,32x32"}]""", "sizes member requires positive dimensions")]
    [Arguments("""[{"href":"/manual","rel":"service-doc","sizes":"16x16"}]""", "sizes member applies only to icon links")]
    [Arguments("""[{"href":"/manual","hreflang":["en",42]}]""", "hreflang must be a string or an array of strings")]
    [Arguments("""[{"href":"/manual","hreflang":"en_US"}]""", "link hreflang language tag must be well-formed BCP 47")]
    [Arguments("""[{"href":"/manual","hreflang":["zh-Hant-TW","i-klingon","de-DE-u-co-phonebk-x-demo"]}]""", null)]
    public async Task HostCompletionChecksAuthoredWebLinks(string links, string? error)
    {
        var partial = RegistryJson.Parse($$$"""{"title":"Pump","links":{{{links}}}}""");
        var host = RegistryJson.Parse("""{"security":"public","securityDefinitions":{"public":{"scheme":"nosec"}}}""");
        var budget = new FederationReadBudget();
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host, budget);
        if (error is null)
        {
            var completed = Complete().RootElement.GetProperty("links");
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(completed.GetRawText()), JsonNode.Parse(links))).IsTrue();
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("""{"created":"2024-02-29T04:05:06.123456789+02:00","modified":"2024-03-01T04:05:06Z","support":"mailto:operator@example.test","profile":["https://example.test/profile","/profil\u00e9"]}""", null)]
    [Arguments("""{"profile":"https://example.test/profile"}""", null)]
    [Arguments("""{"@context":["https://www.w3.org/2022/wot/td/v1.1",{"@language":"de-AT","ex":"https://example.test/"}],"@type":"ex:Pump"}""", null)]
    [Arguments("""{"@context":{"@language":null,"ex":"https://example.test/"}}""", null)]
    [Arguments("""{"@context":["https://www.w3.org/2022/wot/td/v1.1",{"@base":"./caf\u00e9","@direction":"rtl","@version":11e-1}]}""", null)]
    [Arguments("""{"@context":{"@base":null,"@direction":null}}""", null)]
    [Arguments("""{"@context":{"@base":"","@direction":"ltr","@version":1.1}}""", null)]
    [Arguments("""{"@context":{"@import":"./context.jsonld","@propagate":false,"@protected":true}}""", null)]
    [Arguments("""{"@context":{"@import":null}}""", "context @import must be an IRI reference")]
    [Arguments("""{"@context":{"@import":"./bad%zz"}}""", "context @import must be an IRI reference")]
    [Arguments("""{"@context":{"@propagate":"false"}}""", "context @propagate must be Boolean")]
    [Arguments("""{"@context":{"@protected":null}}""", "context @protected must be Boolean")]
    [Arguments("""{"@context":{"@base":"../bad%zz"}}""", "context @base must be an IRI reference or null")]
    [Arguments("""{"@context":{"@direction":"auto"}}""", "context @direction must be ltr, rtl, or null")]
    [Arguments("""{"@context":{"@version":"1.1"}}""", "context @version must be the number 1.1")]
    [Arguments("""{"@context":{"@version":1.10000000000000000000000000000001}}""", "context @version must be the number 1.1")]
    [Arguments("""{"@context":["https://www.w3.org/2022/wot/td/v1.1",false]}""", "context entry must be an object or URI or IRI reference")]
    [Arguments("""{"@context":["/bad%zz"]}""", "context entry must be an object or URI or IRI reference")]
    [Arguments("""{"@context":{"@language":"en_US"}}""", "context @language language tag must be well-formed BCP 47")]
    [Arguments("""{"@type":["ex:Pump","https://example.test/Equipment"]}""", null)]
    [Arguments("""{"@type":{"@id":"ex:Pump"}}""", "@type must be a nonempty string")]
    [Arguments("""{"actions":{"start":{"@type":["ex:Start",false],"forms":[{"href":"/start"}]}}}""", "@type must be a nonempty string")]
    [Arguments("""{"schemaDefinitions":{"measure":{"type":"number","@type":null}}}""", "@type must be a nonempty string")]
    [Arguments("""{"created":"2023-02-29T04:05:06Z"}""", "created must be an RFC 3339 timestamp")]
    [Arguments("""{"modified":"2024-03-01T04:05:06"}""", "modified must be an RFC 3339 timestamp")]
    [Arguments("""{"support":"/bad%zz"}""", "support must contain a URI or IRI reference")]
    [Arguments("""{"profile":["https://example.test/profile",false]}""", "profile must contain a URI or IRI reference")]
    public async Task HostCompletionChecksAuthoredThingMetadataWithoutRewritingIt(string fields, string? error)
    {
        var source = JsonNode.Parse(fields)!.AsObject();
        source["title"] = "Pump";
        var partial = RegistryJson.Parse(source.ToJsonString());
        var host = RegistryJson.Parse("""{"security":"public","securityDefinitions":{"public":{"scheme":"nosec"}}}""");
        var budget = new FederationReadBudget();
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host, budget);
        if (error is null)
        {
            var completed = Complete().RootElement;
            foreach (var member in partial.RootElement.EnumerateObject())
            {
                await Assert.That(completed.GetProperty(member.Name).GetRawText()).IsEqualTo(member.Value.GetRawText());
            }
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("""{"titles":{"es-419":"Bomba","en-GB-oed":"Pump","x-demo":"Test"}}""", null)]
    [Arguments("""{"titles":[]}""", "titles member must be a language map")]
    [Arguments("""{"titles":{"en":null}}""", "titles language map must contain string values")]
    [Arguments("""{"descriptions":{"de-1901-1901":"Pumpe"}}""", "descriptions language tag must be well-formed BCP 47")]
    [Arguments("""{"schemaDefinitions":{"value":{"descriptions":{"en-a-foo-A-bar":"Value"}}}}""",
        "descriptions language tag must be well-formed BCP 47")]
    [Arguments("""{"events":{"error":{"forms":[{"href":"https://device.example/error"}],"title":10}}}""",
        "title or description must be a string")]
    public async Task HostCompletionChecksLocalizedPresentation(string fields, string? error)
    {
        var source = JsonNode.Parse(fields)!.AsObject();
        source["title"] = "Pump";
        var partial = RegistryJson.Parse(source.ToJsonString());
        var host = RegistryJson.Parse("""{"security":"public","securityDefinitions":{"public":{"scheme":"nosec"}}}""");
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host);
        if (error is null)
        {
            var completed = Complete().RootElement.GetProperty("titles");
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(completed.GetRawText()), source["titles"])).IsTrue();
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
    }

    [Test]
    [Arguments("""{"schemaDefinitions":{"message":{"type":"array","items":[{"type":"object","properties":{"topic":{"type":"string"}}},{"oneOf":[{"type":"integer"},{"type":"null"}]}]}}}""", null)]
    [Arguments("""{"schemaDefinitions":{"n":{"type":"integer","minimum":-1.0,"multipleOf":2e0},"s":{"type":"string","minLength":1e1},"v":{"type":"number","multipleOf":1e-400}}}""", null)]
    [Arguments("""{"schemaDefinitions":[]}""", "schemaDefinitions member must be a map")]
    [Arguments("""{"schemaDefinitions":{"unused":false}}""", "DataSchema must be an object")]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"array","minItems":-1}}}""", "minItems must be an unsigned integer")]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"array","minItems":4294967295,"maxItems":4.294967295e9},"s":{"type":"string","maxLength":4294967295.0}}}""", null)]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"array","maxItems":4294967296}}}""", "maxItems must be an unsigned integer in the 32-bit range")]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"string","minLength":4.294967296e9}}}""", "minLength must be an unsigned integer in the 32-bit range")]
    [Arguments("""{"schemaDefinitions":{"s":{"type":"string","maxLength":1.5}}}""", "maxLength must be an unsigned integer")]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"object","required":["id",null]}}}""", "required must be an array of strings")]
    [Arguments("""{"schemaDefinitions":{"a":{"enum":"id"}}}""", "enum must be an array")]
    [Arguments("""{"schemaDefinitions":{"a":{"readOnly":"true"}}}""", "readOnly must be Boolean")]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"number","exclusiveMaximum":"2"}}}""", "exclusiveMaximum must be a number")]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"integer","minimum":-0.5}}}""", "Integer DataSchema minimum must be an integer")]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"integer","multipleOf":0.5}}}""", "Integer DataSchema multipleOf must be an integer")]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"number","multipleOf":-1e-400}}}""", "multipleOf must be a positive number")]
    [Arguments("""{"schemaDefinitions":{"message":{"type":"array","items":[{"oneOf":[{"type":["string","null"]}]}]}}}""", "DataSchema has an invalid type")]
    [Arguments("""{"properties":{"state":{"forms":[{"href":"https://device.example/state"}],"type":"object","properties":[]}}}""",
        "DataSchema properties member must be a map")]
    [Arguments("""{"actions":{"run":{"forms":[{"href":"https://device.example/run"}],"input":{"type":"array","items":null}}}}""",
        "DataSchema must be an object")]
    [Arguments("""{"schemaDefinitions":{"message":{"type":"array","items":{"type":"number","minimum":9007199254740993,"maximum":9007199254740992}}}}""",
        "minimum and maximum define an inverted or empty range")]
    [Arguments("""{"schemaDefinitions":{"n":{"type":"number","exclusiveMinimum":0.1,"maximum":1e-1}}}""",
        "exclusiveMinimum and maximum define an inverted or empty range")]
    [Arguments("""{"schemaDefinitions":{"n":{"type":"number","minimum":0.1,"maximum":1e-1}}}""", null)]
    [Arguments("""{"schemaDefinitions":{"a":{"type":"array","minItems":2,"maxItems":1}}}""",
        "minItems and maxItems define an inverted or empty range")]
    [Arguments("""{"schemaDefinitions":{"s":{"type":"string","minLength":1,"maxLength":0}}}""",
        "minLength and maxLength define an inverted or empty range")]
    public async Task HostCompletionChecksNestedDataSchemaStructure(string fields, string? error)
    {
        var source = JsonNode.Parse(fields)!.AsObject();
        source["title"] = "Pump";
        var partial = RegistryJson.Parse(source.ToJsonString());
        var host = RegistryJson.Parse("""{"security":"public","securityDefinitions":{"public":{"scheme":"nosec"}}}""");
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host);
        if (error is null)
        {
            var completed = Complete().RootElement.GetProperty("schemaDefinitions");
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(completed.GetRawText()), source["schemaDefinitions"])).IsTrue();
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
    }

    [Test]
    [Arguments("properties", """{"observable":false}""", null)]
    [Arguments("properties", """{"observable":"true"}""", "observable must be Boolean")]
    [Arguments("actions", """{"safe":true,"idempotent":false,"input":{"type":"object"},"output":{}}""", null)]
    [Arguments("actions", """{"safe":0}""", "safe must be Boolean")]
    [Arguments("actions", """{"synchronous":null}""", "synchronous must be Boolean")]
    [Arguments("actions", """{"output":true}""", "output must be a DataSchema object")]
    [Arguments("events", """{"data":{"type":"array"},"dataResponse":{},"cancellation":{}}""", null)]
    [Arguments("events", """{"subscription":[]}""", "subscription must be a DataSchema object")]
    [Arguments("events", """{"dataResponse":null}""", "dataResponse must be a DataSchema object")]
    public async Task HostCompletionChecksAffordanceMetadata(string category, string fields, string? error)
    {
        var affordance = JsonNode.Parse(fields)!.AsObject();
        affordance["forms"] = JsonNode.Parse("""[{"href":"https://device.example/"}]""");
        var partial = RegistryJson.Parse($$$$"""{"title":"Pump","{{{{category}}}}":{"operation":{{{{affordance}}}}}}""");
        var host = RegistryJson.Parse("""{"security":"public","securityDefinitions":{"public":{"scheme":"nosec"}}}""");
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host);
        if (error is null)
        {
            var completed = Complete().RootElement.GetProperty(category).GetProperty("operation");
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(completed.GetRawText()), affordance)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
    }

    [Test]
    [Arguments("""{"scheme":"digest","in":"header","qop":"auth-int"}""", null)]
    [Arguments("""{"scheme":"apikey","in":"query","name":"key"}""", null)]
    [Arguments("""{"scheme":"vendor","in":"vendor-location"}""", null)]
    [Arguments("""{"scheme":"vendor","@type":"ex:VendorAuth"}""", null)]
    [Arguments("""{"scheme":"vendor","proxy":"https://proxy.example/","description":"Forwarded","descriptions":{"de":"Weitergeleitet"}}""", null)]
    [Arguments("""{"scheme":"basic","proxy":"https://proxy.example/%zz"}""", "security scheme proxy must contain a URI or IRI reference")]
    [Arguments("""{"scheme":"nosec","description":false}""", "description must be a string")]
    [Arguments("""{"scheme":"vendor","descriptions":{"en":null}}""", "descriptions language map must contain string values")]
    [Arguments("""{"scheme":"bearer","@type":["ex:Auth",17]}""", "@type must be a nonempty string")]
    [Arguments("""{"scheme":"bearer","alg":"Vendor-Algorithm","format":"vendor-token","authorization":"/authorize"}""", null)]
    [Arguments("""{"scheme":"psk","identity":"device-01"}""", null)]
    [Arguments("""{"scheme":"basic","in":"uri","name":"key"}""", "basic security scheme has an invalid credential placement")]
    [Arguments("""{"scheme":"bearer","in":null}""", "bearer security scheme has an invalid credential placement")]
    [Arguments("""{"scheme":"apikey","in":"fragment"}""", "apikey security scheme has an invalid credential placement")]
    [Arguments("""{"scheme":"digest","qop":"unknown"}""", "qop must be auth or auth-int")]
    [Arguments("""{"scheme":"apikey","name":17}""", "apikey security scheme name must be a string")]
    [Arguments("""{"scheme":"bearer","format":null}""", "bearer security scheme format must be a string")]
    [Arguments("""{"scheme":"bearer","alg":[]}""", "bearer security scheme alg must be a string")]
    [Arguments("""{"scheme":"bearer","authorization":"/bad%zz"}""", "bearer authorization endpoint must be a URI reference")]
    [Arguments("""{"scheme":"psk","identity":false}""", "psk security scheme identity must be a string")]
    public async Task HostCompletionChecksStandardCredentialPlacement(string scheme, string? error)
    {
        var partial = RegistryJson.Parse("""{"title":"Pump","forms":[{"href":"https://device.example/","op":"readallproperties"}]}""");
        var host = RegistryJson.Parse($$$"""{"security":"access","securityDefinitions":{"access":{{{scheme}}}}}""");
        var budget = new FederationReadBudget();
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host, budget);
        if (error is null)
        {
            var completed = Complete().RootElement.GetProperty("securityDefinitions").GetProperty("access");
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(completed.GetRawText()), JsonNode.Parse(scheme))).IsTrue();
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("""{"flow":"code","authorization":"https://auth.example/authorize","token":"/token","refresh":"/refresh"}""", null)]
    [Arguments("""{"flow":"client","token":"https://auth.example/token"}""", null)]
    [Arguments("""{"flow":"client","token":"../jeton/s\u00e9curit\u00e9"}""", null)]
    [Arguments("""{"flow":"client","token":"/token","scopes":"read"}""", null)]
    [Arguments("""{"flow":"client","token":"/token","scopes":["read","write"]}""", null)]
    [Arguments("""{"flow":"client","token":"/token","scopes":["read",null]}""", "OAuth2 security scheme scopes member")]
    [Arguments("""{"flow":"vendor-flow"}""", null)]
    [Arguments("""{"token":"/token"}""", "requires a flow")]
    [Arguments("""{"flow":"code","token":"/token"}""", "requires authorization and token endpoints")]
    [Arguments("""{"flow":"client"}""", "requires a token endpoint")]
    [Arguments("""{"flow":"client","authorization":null,"token":"/token"}""", "must omit authorization")]
    [Arguments("""{"flow":"code","authorization":"not a URI","token":"/token"}""", "authorization endpoint must be a URI")]
    [Arguments("""{"flow":"client","token":null}""", "token endpoint must be a URI")]
    [Arguments("""{"flow":"client","token":"/token","refresh":42}""", "refresh endpoint must be a URI")]
    [Arguments("""{"flow":"client","token":"../s\u00e9curit\u00e9%zz"}""", "token endpoint must be a URI")]
    public async Task HostCompletionChecksOAuth2FlowEndpoints(string fields, string? error)
    {
        var partial = RegistryJson.Parse("""{"title":"Pump","base":"https://device.example/"}""");
        var oauth = JsonNode.Parse(fields)!.AsObject();
        oauth["scheme"] = "oauth2";
        var host = RegistryJson.Parse($$$"""{"security":"access","securityDefinitions":{"access":{{{oauth}}}}}""");
        var budget = new FederationReadBudget();
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host, budget);
        if (error is null)
        {
            var definition = Complete().RootElement.GetProperty("securityDefinitions").GetProperty("access");
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(definition.GetRawText()), oauth)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("""{"scheme":"combo","allOf":["a","b"]}""", null)]
    [Arguments("""{"scheme":"combo","allOf":["nested","a"]}""", "dependency cycle")]
    [Arguments("""{"scheme":"combo","allOf":["a","missing"]}""", "declared security definition")]
    [Arguments("""{"scheme":"combo","allOf":["a","a"]}""", "distinct dependencies")]
    [Arguments("""{"scheme":"combo","allOf":["a","b"],"oneOf":["a","b"]}""", "one list")]
    public async Task HostCompletionChecksNestedComboSecurityDependencies(string combo, string? error)
    {
        var partial = RegistryJson.Parse("""
            {"title":"Pump","forms":[{"href":"https://device.example/","op":"readallproperties","security":"nested"}]}
            """);
        var host = RegistryJson.Parse($$$$"""
            {"security":"nested","securityDefinitions":{
              "a":{"scheme":"basic"},"b":{"scheme":"bearer"},
              "nested":{"scheme":"combo","oneOf":["selected","b"]},"selected":{{{{combo}}}} }}
            """);
        var budget = new FederationReadBudget();
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host, budget);
        if (error is null)
        {
            var completed = Complete().RootElement;
            await Assert.That(completed.GetProperty("forms")[0].GetProperty("security").GetString()).IsEqualTo("nested");
            await Assert.That(completed.GetProperty("securityDefinitions").GetProperty("selected")
                .GetProperty("allOf")[1].GetString()).IsEqualTo("b");
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("""{"href":"/{channel:2}{?shared*,token}"}""", "channel", null)]
    [Arguments("""{"href":"../d\u00e9bit","security":"public"}""", "channel", null)]
    [Arguments("""{"href":"../d\u00e9bit/{channel}","security":"public"}""", "channel", null)]
    [Arguments("""{"href":"../d\u00e9bit%zz","security":"public"}""", "channel", "form href must be a URI reference or URI template")]
    [Arguments("""{"href":"/{channel:2}{?shared*,token}","security":"public"}""", "channel", "matching uriVariables")]
    [Arguments("""{"href":"/{channel}{?shared}"}""", "channel", "must include the variables")]
    [Arguments("""{"href":"/{channel}{?missing,token}","uriVariables":{"missing":{}}}""", "channel", "matching uriVariables")]
    [Arguments("""{"href":"/{?shared,token}"}""", "token", "both data and security")]
    public async Task HostCompletionChecksEffectiveFormTemplateVariables(string form, string localVariable, string? error)
    {
        var partial = RegistryJson.Parse($$$$"""
            {"title":"Pump","uriVariables":{"shared":{"type":"string"}},
             "properties":{"level":{"uriVariables":{"{{{{localVariable}}}}":{"type":"integer"}},"forms":[{{{{form}}}}]}}}
            """);
        var host = RegistryJson.Parse("""
            {"security":"auth","securityDefinitions":{
              "public":{"scheme":"nosec"},"key":{"scheme":"apikey","in":"uri","name":"token"},
              "auth":{"scheme":"combo","allOf":["public","key"]}}}
            """);
        var budget = new FederationReadBudget();
        RegistryJson Complete() => WotThingDescriptionCompletion.Complete(partial, host, budget);
        if (error is null)
        {
            var href = Complete().RootElement.GetProperty("properties").GetProperty("level")
                .GetProperty("forms")[0].GetProperty("href");
            await Assert.That(href.GetString()).IsEqualTo(RegistryJson.Parse(form).RootElement.GetProperty("href").GetString());
        }
        else
        {
            var failure = await Assert.That(Complete).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task HostCompletesAStandalonePartialDescriptionWithoutReplacingAuthoredMetadata()
    {
        var partial = RegistryJson.Parse("""
            {"title":"Pump","properties":{"level":{"type":"number","minimum":2}},
             "actions":{"reset":{"forms":[{"href":"https://device.example/reset"}]}}}
            """);
        var host = RegistryJson.Parse("""
            {"base":"https://device.example/pump/","security":"public","securityDefinitions":{"public":{"scheme":"nosec"}},
             "properties":{"level":{"uriVariables":{"channel":{"oneOf":[{"type":"string"},{"type":"integer"}]}},
              "forms":[{"href":"{channel}/level","security":["public"],
              "contentType":"application/example+json; profile=\"sensor\"","contentCoding":"gzip","subprotocol":"vendor-observe"}]}}}
            """);
        var budget = new FederationReadBudget();
        var completed = WotThingDescriptionCompletion.Complete(partial, host, budget).RootElement;
        var level = completed.GetProperty("properties").GetProperty("level");
        await Assert.That(level.GetProperty("forms")[0].GetProperty("href").GetString())
            .IsEqualTo("{channel}/level");
        await Assert.That(completed.GetProperty("base").GetString()).IsEqualTo("https://device.example/pump/");
        await Assert.That(level.GetProperty("uriVariables").GetProperty("channel").GetProperty("oneOf")[1]
            .GetProperty("type").GetString()).IsEqualTo("integer");
        var form = level.GetProperty("forms")[0];
        await Assert.That(form.GetProperty("contentType").GetString()).IsEqualTo("application/example+json; profile=\"sensor\"");
        await Assert.That(form.GetProperty("contentCoding").GetString()).IsEqualTo("gzip");
        await Assert.That(form.GetProperty("subprotocol").GetString()).IsEqualTo("vendor-observe");
        await Assert.That(level.GetProperty("minimum").GetInt32()).IsEqualTo(2);
        await Assert.That(completed.GetProperty("actions").GetProperty("reset").GetProperty("forms")[0]
            .GetProperty("href").GetString()).IsEqualTo("https://device.example/reset");
        await Assert.That(completed.GetProperty("securityDefinitions").GetProperty("public").GetProperty("scheme").GetString())
            .IsEqualTo("nosec");
        await Assert.That(partial.RootElement.TryGetProperty("security", out _)).IsFalse();
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HostCompletionCanAddButNotReplaceNamedSecurityDefinitions(bool overwrite)
    {
        var partial = RegistryJson.Parse("""
            {"title":"Pump","security":"authored","securityDefinitions":{"authored":{"scheme":"basic"}},
             "properties":{"level":{}}}
            """);
        var host = RegistryJson.Parse(overwrite ? """
            {"securityDefinitions":{"authored":{"scheme":"nosec"}}}
            """ : """
            {"securityDefinitions":{"reader":{"scheme":"bearer"}},
             "properties":{"level":{"forms":[{"href":"/level","security":"reader"}]}}}
            """);
        if (overwrite)
        {
            var failure = await Assert.That(() => WotThingDescriptionCompletion.Complete(partial, host))
                .Throws<FederationException>();
            await Assert.That(failure!.Message).Contains("must not replace");
        }
        else
        {
            var completed = WotThingDescriptionCompletion.Complete(partial, host).RootElement;
            await Assert.That(completed.GetProperty("security").GetString()).IsEqualTo("authored");
            await Assert.That(completed.GetProperty("securityDefinitions").GetProperty("authored").GetProperty("scheme").GetString())
                .IsEqualTo("basic");
            await Assert.That(completed.GetProperty("securityDefinitions").GetProperty("reader").GetProperty("scheme").GetString())
                .IsEqualTo("bearer");
        }
    }

    [Test]
    [Arguments("""{"properties":{"missing":{"forms":[{"href":"/x"}]}}}""", "existing affordance")]
    [Arguments("""{"actions":{"reset":{"forms":[{"href":"/x"}]}}}""", "must not replace")]
    [Arguments("""{"properties":{"level":{"forms":[]}}}""", "nonempty array")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"not a URI"}]}}}""", "URI reference or URI template")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"/level","security":"unknown"}]}}}""", "declared security definition")]
    [Arguments("""{"forms":[{"href":"/level"}]}""", "requires an explicit op")]
    [Arguments("""{"forms":[{"href":"/level","op":"readproperty"}]}""", "not defined for its Thing or affordance owner")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"/level","op":["readproperty","invokeaction"]}]}}}""", "not defined for its Thing or affordance owner")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"/level","op":[]}]}}}""", "nonempty array")]
    [Arguments("""{"base":"https://device.example/#fragment"}""", "without a fragment")]
    [Arguments("""{"base":"relative/path"}""", "absolute URI")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"/level","contentType":"application/*"}]}}}""", "concrete media type")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"/level","contentType":"application/json; charset=utf-8; CHARSET=ascii"}]}}}""", "distinct, valued")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"/level","contentCoding":false}]}}}""", "contentCoding")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"/level","subprotocol":[]}]}}}""", "subprotocol")]
    [Arguments("""{"properties":{"level":{"forms":[{"href":"/level","scopes":{"read":true}}]}}}""", "form scopes member")]
    [Arguments("""{"uriVariables":[]}""", "map of DataSchemas")]
    [Arguments("""{"uriVariables":{"channel":{"type":"array"}}}""", "non-scalar DataSchema")]
    [Arguments("""{"properties":{"level":{"uriVariables":{"channel":{"oneOf":[{"type":"string"},{"type":"object"}]}}}}}""",
        "non-scalar DataSchema")]
    [Arguments("""{"uriVariables":{"channel":{"oneOf":[]}}}""", "oneOf must be a nonempty array")]
    public async Task HostCompletionRejectsInvalidOrOverwritingCommunicationMetadata(string fields, string error)
    {
        var partial = RegistryJson.Parse("""
            {"title":"Pump","security":"public","securityDefinitions":{"public":{"scheme":"nosec"}},
             "properties":{"level":{"type":"number"}},"actions":{"reset":{"forms":[{"href":"/reset"}]}}}
            """);
        var failure = await Assert.That(() => WotThingDescriptionCompletion.Complete(partial, RegistryJson.Parse(fields)))
            .Throws<FederationException>();
        await Assert.That(failure!.Message).Contains(error);
    }

    [Test]
    [Arguments("\"read\"")]
    [Arguments("""["read","device:observe"]""")]
    public async Task HostCompletionPreservesFormScopeRepresentations(string scopes)
    {
        var partial = RegistryJson.Parse("""
            {"title":"Pump","security":"access","securityDefinitions":{"access":{"scheme":"oauth2","flow":"client",
             "token":"/token","scopes":["read","device:observe"]}},"properties":{"level":{"type":"number"}}}
            """);
        var host = RegistryJson.Parse($$$$"""{"properties":{"level":{"forms":[{"href":"/level","scopes":{{{{scopes}}}}}]}}}""");
        var result = WotThingDescriptionCompletion.Complete(partial, host).RootElement;
        var retained = result.GetProperty("properties").GetProperty("level").GetProperty("forms")[0].GetProperty("scopes");
        await Assert.That(retained.GetRawText()).IsEqualTo(scopes);
    }

    [Test]
    public async Task ThingModelPlaceholdersPreserveTypesAndDoNotInterpretReplacementText()
    {
        var template = RegistryJson.Parse("""
            {"title":"Thermostat {{zone}}-{{unit}}","version":"{{version}}","properties":{
              "temperature":{"observable":"{{observable}}","maximum":"{{limit}}",
                "forms":[{"href":"https://device.example/{id}/{{unit}}"}]}}}
            """);
        var values = RegistryJson.Parse("""
            {"zone":"{{unexpanded}}","unit":4,"version":{"instance":"1.0.1"},"observable":true,
             "limit":47.70000000000000000001}
            """);
        var budget = new FederationReadBudget();
        var result = WotThingModelTemplate.SubstitutePlaceholders(template, values, budget).RootElement;
        var temperature = result.GetProperty("properties").GetProperty("temperature");
        await Assert.That(result.GetProperty("title").GetString()).IsEqualTo("Thermostat {{unexpanded}}-4");
        await Assert.That(result.GetProperty("version").GetProperty("instance").GetString()).IsEqualTo("1.0.1");
        await Assert.That(temperature.GetProperty("observable").GetBoolean()).IsTrue();
        await Assert.That(temperature.GetProperty("maximum").GetRawText()).IsEqualTo("47.70000000000000000001");
        await Assert.That(temperature.GetProperty("forms")[0].GetProperty("href").GetString())
            .IsEqualTo("https://device.example/{id}/4");
        await Assert.That(template.RootElement.GetProperty("version").GetString()).IsEqualTo("{{version}}");
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("""{"value":"{{missing}}"}""", "no supplied instance value")]
    [Arguments("""{"value":"{{}}"}""", "nonempty printable ASCII")]
    [Arguments("""{"value":"{{unclosed"}""", "nonempty printable ASCII")]
    [Arguments("""{"value":"prefix {{object}}"}""", "entire string")]
    [Arguments("""{"{{object}}":1}""", "cannot appear in a member name")]
    public async Task ThingModelPlaceholdersRejectMissingOrUnrepresentableSubstitutions(string source, string error)
    {
        var template = RegistryJson.Parse(source);
        var values = RegistryJson.Parse("""{"object":{"version":1}}""");
        var failure = await Assert.That(() => WotThingModelTemplate.SubstitutePlaceholders(template, values))
            .Throws<FederationException>();
        await Assert.That(failure!.Message).Contains(error);
    }

    [Test]
    public async Task ThingModelPlaceholderResultCannotExceedItsByteBudget()
    {
        var template = RegistryJson.Parse("""{"a":"{{id}}-{{id}}"}""");
        var values = RegistryJson.Parse("""{"id":"abc"}""");
        var budget = new FederationReadBudget(new FederationReadLimits(maxResultBytes: 14));
        var failure = await Assert.That(() => WotThingModelTemplate.SubstitutePlaceholders(template, values, budget))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ProjectionSourceClassificationUsesDiscoveredMediaKindAndCapturedIdentityScope(bool description, bool exact)
    {
        var source = ClassificationSource(description ? "thingdescription" : "thingmodel");
        var plan = new JsonObject
        {
            ["@context"] = JsonNode.Parse("""
                {"Thing":"https://www.w3.org/2019/wot/td#Thing",
                 "p":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#"}
                """),
            ["@type"] = new JsonArray("Thing", "p:projection"),
            ["p:projects"] = new JsonArray(new JsonObject
            {
                ["p:sourceName"] = "captured",
                ["href"] = "./definition.td.json",
                ["type"] = description ? "application/td+json" : "application/tm+json"
            })
        };
        var occurrences = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
            new(Encoding.UTF8.GetBytes(plan.ToJsonString())), new Uri("https://example.test/plan.json"),
            WotReferenceTargetKind.ThingDescription, new Dictionary<Uri, FederationDocument>());
        await Assert.That(occurrences.Count).IsEqualTo(1);
        var occurrence = occurrences[0];
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + (exact ? "/versions/2.0.0" : ""))]);
        var reads = source.Reads.Count;
        var budget = new FederationReadBudget();
        var target = index.ClassifyProjectionSource(occurrence, budget) ??
            throw new InvalidOperationException("Expected an external projection source.");

        await Assert.That(target.ResourceKind).IsEqualTo(description ? "thingdescription" : "thingmodel");
        await Assert.That(target.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(target.VersionId).IsEqualTo(exact ? "2.0.0" : null);
        await Assert.That(ReferenceEquals(target.Source, source)).IsTrue();
        await Assert.That(occurrence.SourceName).IsEqualTo("captured");
        await Assert.That(occurrence.Reference.SourcePointer).IsEqualTo("/p:projects/0");
        await Assert.That(occurrence.Reference.PropertyName).IsEqualTo("href");
        await Assert.That(occurrence.Reference.Operator).IsEqualTo(WotJsonLdBaseResolver.ProjectionVocabulary + "projects");
        await Assert.That(occurrence.Reference.Href).IsEqualTo("./definition.td.json");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false, "thingdescription")]
    [Arguments(false, "schema")]
    [Arguments(false, "message")]
    [Arguments(true, "thingmodel")]
    [Arguments(true, "schema")]
    [Arguments(true, "endpoint")]
    public async Task ProjectionSourceClassificationRejectsDeclaredAndCapturedKindMismatch(bool description, string kind)
    {
        var source = ClassificationSource(kind);
        var occurrence = ProjectionClassificationReference(description);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var reads = source.Reads.Count;
        var failure = await Assert.That(() => index.ClassifyProjectionSource(occurrence))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a declared/captured kind mismatch.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionSourceClassificationCannotFilterAmbiguousUrisByDeclaredKind(bool description)
    {
        var first = ClassificationSource("thingmodel");
        var second = ClassificationSource("thingdescription");
        var occurrence = ProjectionClassificationReference(description);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(first, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView, first.Resource),
             new(second, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView, second.Resource)]);
        var failure = await Assert.That(() => index.ClassifyProjectionSource(occurrence))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected ambiguous projection source identities.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ProjectionSourceClassificationSeparatesEquivalentRecordsFromResourceVersionAmbiguity(
        bool description, bool competingScope)
    {
        var source = ClassificationSource(description ? "thingdescription" : "thingmodel");
        var occurrence = ProjectionClassificationReference(description);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/1.0.0"),
             new(source, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentBase,
                source.Resource + (competingScope ? "" : "/versions/1.0.0"))]);
        if (competingScope)
        {
            var failure = await Assert.That(() => index.ClassifyProjectionSource(occurrence))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected competing captured scopes.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        }
        else
        {
            var target = index.ClassifyProjectionSource(occurrence) ??
                throw new InvalidOperationException("Expected one deduplicated projection target.");
            await Assert.That(target.VersionId).IsEqualTo("1.0.0");
            await Assert.That(target.ResourceKind).IsEqualTo(description ? "thingdescription" : "thingmodel");
        }
    }

    [Test]
    [Arguments(false, "")]
    [Arguments(false, "plan.json")]
    [Arguments(true, "")]
    [Arguments(true, "plan.json")]
    public async Task LocalProjectionSourceClassificationDoesNotConsultCapturedIdentities(bool description, string href)
    {
        var source = ClassificationSource("thingmodel");
        var other = ClassificationSource("thingdescription");
        var occurrence = ProjectionClassificationReference(description, href);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView, source.Resource),
             new(other, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView, other.Resource)]);
        var reads = source.Reads.Count + other.Reads.Count;
        source.Model = null;
        other.Model = null;
        var budget = new FederationReadBudget();
        await Assert.That(index.ClassifyProjectionSource(occurrence, budget)).IsNull();
        await Assert.That(budget.Work).IsEqualTo(1L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
        await Assert.That(source.Reads.Count + other.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionSourceClassificationReportsMissingIdentityWithoutAcquisition(bool description)
    {
        var index = new WotCapturedUriIdentityIndex([]);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(() => index.ClassifyProjectionSource(ProjectionClassificationReference(description), budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a missing captured projection identity.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("tm:ref", "definition.json")]
    [Arguments("p:projects", "definition.json")]
    [Arguments("projects", "definition.json")]
    [Arguments("http://example.test/projection#projects", "definition.json")]
    [Arguments("", "definition.json")]
    [Arguments(WotJsonLdBaseResolver.ProjectionVocabulary + "Projects", "definition.json")]
    [Arguments(WotJsonLdBaseResolver.ProjectionVocabulary + "projects", "definition.json#")]
    [Arguments(WotJsonLdBaseResolver.ProjectionVocabulary + "projects", "definition.json#/properties/a")]
    [Arguments("p:projects", "")]
    [Arguments(WotJsonLdBaseResolver.ProjectionVocabulary + "projects", "#")]
    public async Task ProjectionSourceClassificationRejectsWrongOperatorsAndFragmentsBeforeLookup(string operation, string href)
    {
        var original = ProjectionClassificationReference(false, href);
        var occurrence = original with { Reference = original.Reference with { Operator = operation } };
        var index = new WotCapturedUriIdentityIndex([]);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(() => index.ClassifyProjectionSource(occurrence, budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an invalid projection source occurrence.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(-1, false)]
    [Arguments(0, false)]
    [Arguments(1, false)]
    [Arguments(-1, true)]
    [Arguments(0, true)]
    [Arguments(1, true)]
    public async Task ProjectionSourceClassificationSharesInclusiveWorkBoundaries(int delta, bool local)
    {
        var source = ClassificationSource("thingmodel");
        var occurrence = ProjectionClassificationReference(false, local ? "" : "definition.json");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var required = local ? 2L : 4L + occurrence.Reference.Target.DocumentUri.OriginalString.Length;
        var budget = new FederationReadBudget(new FederationReadLimits(maxWork: required + delta));
        budget.ChargeWork();
        if (delta < 0)
        {
            var failure = await Assert.That(() => index.ClassifyProjectionSource(occurrence, budget))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative work exhaustion.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var target = index.ClassifyProjectionSource(occurrence, budget);
            await Assert.That(target?.VersionId).IsEqualTo(local ? null : "2.0.0");
            await Assert.That(budget.Work).IsEqualTo(required);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task ProjectionSourceClassificationChecksSourceDriftCancellationAndInvalidDeclaredKind()
    {
        var source = ClassificationSource("thingmodel");
        var occurrence = ProjectionClassificationReference(false);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, occurrence.Reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var reads = source.Reads.Count;
        source.Model = null;
        var failure = await Assert.That(() => index.ClassifyProjectionSource(occurrence))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected captured source drift.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var budget = new FederationReadBudget();
        await Assert.That(() => index.ClassifyProjectionSource(occurrence, budget, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(() => index.ClassifyProjectionSource(occurrence with { TargetKind = (WotReferenceTargetKind)42 }, budget))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    private static WotProjectionSourceOccurrence ProjectionClassificationReference(bool description, string href = "definition.json")
    {
        var uri = new Uri("https://example.test/plan.json");
        return new(new("/p:projects/0", "href", WotJsonLdBaseResolver.ProjectionVocabulary + "projects", href,
            WotReferenceUriResolver.Resolve(href, uri, uri)), "captured",
            description ? WotReferenceTargetKind.ThingDescription : WotReferenceTargetKind.ThingModel);
    }

    [Test]
    [Arguments("tm:extends", "thingmodel", false)]
    [Arguments("tm:extends", "thingmodel", true)]
    [Arguments("tm:submodel", "thingmodel", false)]
    [Arguments("tm:submodel", "thingmodel", true)]
    [Arguments("td:extends", "thingdescription", false)]
    [Arguments("td:extends", "thingdescription", true)]
    [Arguments("td:subthing", "thingdescription", false)]
    [Arguments("td:subthing", "thingdescription", true)]
    [Arguments("type", "thingmodel", false)]
    [Arguments("type", "thingmodel", true)]
    public async Task DependencyLinkClassificationComposesAuthoredDiscoveryWithCapturedKindsAndScope(
        string operation, string kind, bool exact)
    {
        var source = ClassificationSource(kind);
        var plan = new JsonObject
        {
            ["@context"] = JsonNode.Parse("""
                {"edges":"https://www.w3.org/2019/wot/td#hasLink",
                 "relation":"https://www.w3.org/2019/wot/hypermedia#hasRelationType",
                 "target":{"@id":"https://www.w3.org/2019/wot/hypermedia#hasTarget","@type":"@id"}}
                """),
            ["edges"] = new JsonArray(new JsonObject
            {
                ["relation"] = operation,
                ["target"] = "./definition.json#/properties/a%2Fb"
            })
        };
        var occurrences = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(
            new(Encoding.UTF8.GetBytes(plan.ToJsonString())), new Uri("https://example.test/plan.json"),
            WotReferenceTargetKind.ThingDescription, new Dictionary<Uri, FederationDocument>());
        await Assert.That(occurrences.Count).IsEqualTo(1);
        var occurrence = occurrences[0];
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, occurrence.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + (exact ? "/versions/2.0.0" : ""))]);
        var reads = source.Reads.Count;
        var budget = new FederationReadBudget();
        var target = index.ClassifyDependencyLink(occurrence, WotReferenceTargetKind.ThingDescription, budget) ??
            throw new InvalidOperationException("Expected an external dependency link.");

        await Assert.That(target.ResourceKind).IsEqualTo(kind);
        await Assert.That(target.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(target.VersionId).IsEqualTo(exact ? "2.0.0" : null);
        await Assert.That(ReferenceEquals(target.Source, source)).IsTrue();
        await Assert.That(occurrence.SourcePointer).IsEqualTo("/edges/0");
        await Assert.That(occurrence.PropertyName).IsEqualTo("target");
        await Assert.That(occurrence.Operator).IsEqualTo(operation);
        await Assert.That(occurrence.Href).IsEqualTo("./definition.json#/properties/a%2Fb");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("tm:extends", false)]
    [Arguments("tm:extends", true)]
    [Arguments("tm:submodel", false)]
    [Arguments("tm:submodel", true)]
    [Arguments("td:extends", true)]
    [Arguments("td:subthing", true)]
    [Arguments("type", true)]
    public async Task DependencyLinksResolveCapturedWotIdsFromTmAndTdSources(string operation, bool description)
    {
        var kind = operation.StartsWith("td:", StringComparison.Ordinal) ? "thingdescription" : "thingmodel";
        var source = ClassificationSource(kind);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)]);
        var uri = new Uri("https://example.test/plan.json");
        var href = Source.Identity + "#/properties/a";
        var reference = new WotAuthoredReferenceOccurrence("/links/0", "href", operation, href,
            WotReferenceUriResolver.Resolve(href, uri, uri));
        var reads = source.Reads.Count;
        var target = index.ClassifyDependencyLink(reference, description
            ? WotReferenceTargetKind.ThingDescription : WotReferenceTargetKind.ThingModel) ??
            throw new InvalidOperationException("Expected a captured wotid target.");

        await Assert.That(target.WotId).IsEqualTo(Source.Identity);
        await Assert.That(target.ResourceKind).IsEqualTo(kind);
        await Assert.That(target.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(target.VersionId).IsNull();
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("tm:extends", "thingdescription")]
    [Arguments("tm:extends", "schema")]
    [Arguments("tm:submodel", "thingdescription")]
    [Arguments("tm:submodel", "schema")]
    [Arguments("td:extends", "thingmodel")]
    [Arguments("td:extends", "schema")]
    [Arguments("td:subthing", "thingmodel")]
    [Arguments("td:subthing", "schema")]
    [Arguments("type", "thingdescription")]
    [Arguments("type", "schema")]
    [Arguments("type", "message")]
    public async Task DependencyLinkClassificationRejectsWrongKindsIncludingSchema(string operation, string kind)
    {
        var source = ClassificationSource(kind);
        var reference = ClassificationReference(operation);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var reads = source.Reads.Count;
        var failure = await Assert.That(() =>
            index.ClassifyDependencyLink(reference, WotReferenceTargetKind.ThingDescription))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected the wrong captured kind.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("tm:extends", "thingmodel")]
    [Arguments("tm:submodel", "thingmodel")]
    [Arguments("td:extends", "thingdescription")]
    [Arguments("td:subthing", "thingdescription")]
    [Arguments("type", "thingmodel")]
    public async Task DependencyLinkClassificationCannotUseKindToDisambiguateUris(string operation, string kind)
    {
        var first = ClassificationSource(kind);
        var second = ClassificationSource("schema");
        var reference = ClassificationReference(operation);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(first, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                first.Resource + "/versions/2.0.0"),
             new(second, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                second.Resource + "/versions/2.0.0")]);
        var failure = await Assert.That(() =>
            index.ClassifyDependencyLink(reference, WotReferenceTargetKind.ThingDescription))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected competing captured identities.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments("tm:extends")]
    [Arguments("tm:submodel")]
    [Arguments("td:extends")]
    [Arguments("td:subthing")]
    [Arguments("type")]
    public async Task LocalDependencyLinksDoNotConsultCapturedIdentities(string operation)
    {
        var first = ClassificationSource("thingmodel");
        var second = ClassificationSource("thingdescription");
        var reference = ClassificationReference(operation, local: true);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(first, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView, first.Resource),
             new(second, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView, second.Resource)]);
        var reads = first.Reads.Count + second.Reads.Count;
        first.Model = null;
        second.Model = null;
        var budget = new FederationReadBudget();

        await Assert.That(index.ClassifyDependencyLink(reference, WotReferenceTargetKind.ThingDescription, budget)).IsNull();
        await Assert.That(budget.Work).IsEqualTo(1L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
        await Assert.That(first.Reads.Count + second.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("tm:extends")]
    [Arguments("tm:submodel")]
    [Arguments("td:extends")]
    [Arguments("td:subthing")]
    [Arguments("type")]
    public async Task DependencyLinksReportMissingCapturedIdentities(string operation)
    {
        var index = new WotCapturedUriIdentityIndex([]);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(() => index.ClassifyDependencyLink(ClassificationReference(operation),
            WotReferenceTargetKind.ThingDescription, budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a missing captured identity.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("tm:extends", "thingmodel", false)]
    [Arguments("tm:submodel", "thingmodel", false)]
    [Arguments("td:extends", "thingdescription", false)]
    [Arguments("td:subthing", "thingdescription", false)]
    [Arguments("type", "thingmodel", false)]
    [Arguments("tm:extends", "thingmodel", true)]
    [Arguments("tm:submodel", "thingmodel", true)]
    [Arguments("td:extends", "thingdescription", true)]
    [Arguments("td:subthing", "thingdescription", true)]
    [Arguments("type", "thingmodel", true)]
    public async Task DependencyLinkClassificationDistinguishesDuplicateRecordsFromCompetingScopes(
        string operation, string kind, bool competingScope)
    {
        var source = ClassificationSource(kind);
        var reference = ClassificationReference(operation);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/1.0.0"),
             new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentBase,
                source.Resource + (competingScope ? "" : "/versions/1.0.0"))]);
        if (competingScope)
        {
            var failure = await Assert.That(() =>
                index.ClassifyDependencyLink(reference, WotReferenceTargetKind.ThingDescription))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected ambiguous recorded scopes.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        }
        else
        {
            var target = index.ClassifyDependencyLink(reference, WotReferenceTargetKind.ThingDescription) ??
                throw new InvalidOperationException("Expected one deduplicated identity.");
            await Assert.That(target.VersionId).IsEqualTo("1.0.0");
            await Assert.That(target.ResourceKind).IsEqualTo(kind);
        }
    }

    [Test]
    [Arguments("describedby", false)]
    [Arguments("describedby", true)]
    [Arguments("tm:ref", false)]
    [Arguments("tm:ref", true)]
    [Arguments("TM:extends", false)]
    [Arguments("TM:extends", true)]
    [Arguments("https://www.w3.org/2019/wot/td#type", false)]
    [Arguments("https://www.w3.org/2019/wot/td#type", true)]
    [Arguments("type", false)]
    [Arguments("type", true)]
    [Arguments("", false)]
    [Arguments("", true)]
    public async Task DependencyLinkClassificationRejectsInvalidRelationsAndTmTypeSourcesBeforeLookup(
        string operation, bool local)
    {
        var index = new WotCapturedUriIdentityIndex([]);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(() => index.ClassifyDependencyLink(ClassificationReference(operation, local),
            WotReferenceTargetKind.ThingModel, budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an invalid dependency relation.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(-1, false)]
    [Arguments(0, false)]
    [Arguments(1, false)]
    [Arguments(-1, true)]
    [Arguments(0, true)]
    [Arguments(1, true)]
    public async Task DependencyLinkClassificationSharesInclusiveWorkBoundaries(int delta, bool local)
    {
        var source = ClassificationSource("thingmodel");
        var reference = ClassificationReference("type", local);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var required = local ? 2L : 4L + reference.Target.DocumentUri.OriginalString.Length;
        var budget = new FederationReadBudget(new FederationReadLimits(maxWork: required + delta));
        budget.ChargeWork();
        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                index.ClassifyDependencyLink(reference, WotReferenceTargetKind.ThingDescription, budget))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative work exhaustion.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var target = index.ClassifyDependencyLink(reference, WotReferenceTargetKind.ThingDescription, budget);
            await Assert.That(target?.VersionId).IsEqualTo(local ? null : "2.0.0");
            await Assert.That(budget.Work).IsEqualTo(required);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task DependencyLinkClassificationChecksSourceDriftCancellationAndInvalidSourceKind()
    {
        var source = ClassificationSource("thingmodel");
        var reference = ClassificationReference("tm:extends");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var reads = source.Reads.Count;
        source.Model = null;
        var failure = await Assert.That(() =>
            index.ClassifyDependencyLink(reference, WotReferenceTargetKind.ThingModel))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected captured source drift.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var budget = new FederationReadBudget();
        await Assert.That(() => index.ClassifyDependencyLink(reference,
            WotReferenceTargetKind.ThingModel, budget, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(() => index.ClassifyDependencyLink(reference,
            (WotReferenceTargetKind)42, budget)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("tm:ref", "thingmodel", false)]
    [Arguments("tm:ref", "thingmodel", true)]
    [Arguments("tm:ref", "schema", false)]
    [Arguments("tm:ref", "schema", true)]
    [Arguments("td:ref", "thingdescription", false)]
    [Arguments("td:ref", "thingdescription", true)]
    public async Task OrdinaryReferenceClassificationUsesCapturedKindsAndRetainsResourceOrVersionScope(
        string operation, string kind, bool exact)
    {
        var source = ClassificationSource(kind);
        var uri = new Uri("https://example.test/definition.td.json");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, uri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + (exact ? "/versions/2.0.0" : ""))]);
        var plan = new JsonObject
        {
            ["@context"] = new JsonObject
            {
                ["data"] = "https://example.test/data",
                ["authoredRef"] = "https://www.w3.org/2019/wot/" +
                    (operation == "tm:ref" ? "tm" : "td") + "#ref"
            },
            ["data"] = new JsonObject { ["authoredRef"] = "./definition.td.json#/definitions/a" }
        };
        var occurrences = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(
            new(Encoding.UTF8.GetBytes(plan.ToJsonString())), new Uri("https://example.test/plan.json"),
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(occurrences.Count).IsEqualTo(1);
        var reads = source.Reads.Count;
        var budget = new FederationReadBudget();
        var target = index.ClassifyOrdinaryReference(occurrences[0], budget) ??
            throw new InvalidOperationException("Expected an external captured target.");

        await Assert.That(target.ResourceKind).IsEqualTo(kind);
        await Assert.That(target.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(target.GroupXid).IsEqualTo("/thingmodelgroups/tenant");
        await Assert.That(target.VersionId).IsEqualTo(exact ? "2.0.0" : null);
        await Assert.That(target.WotId).IsEqualTo(kind == "schema" ? null : Source.Identity);
        await Assert.That(ReferenceEquals(target.Source, source)).IsTrue();
        await Assert.That(occurrences[0].SourcePointer).IsEqualTo("/data");
        await Assert.That(occurrences[0].PropertyName).IsEqualTo("authoredRef");
        await Assert.That(occurrences[0].Operator).IsEqualTo(operation);
        await Assert.That(occurrences[0].Href).IsEqualTo("./definition.td.json#/definitions/a");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("tm:ref", "#/properties/a")]
    [Arguments("td:ref", "")]
    [Arguments("td:ref", "plan.json#/properties/a")]
    public async Task OrdinaryLocalClassificationDoesNotConsultAnAmbiguousOrUnavailableIndex(
        string operation, string href)
    {
        var first = ClassificationSource("thingmodel");
        var second = ClassificationSource("schema");
        var uri = new Uri("https://example.test/plan.json");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(first, uri, WotCapturedUriIdentityKind.DocumentView, first.Resource + "/versions/1.0.0"),
             new(second, uri, WotCapturedUriIdentityKind.DocumentView, second.Resource + "/versions/1.0.0")]);
        var reads = first.Reads.Count + second.Reads.Count;
        first.Model = null;
        second.Model = null;
        var reference = new WotAuthoredReferenceOccurrence("/data", "ref", operation, href,
            WotReferenceUriResolver.Resolve(href, uri, uri));
        var budget = new FederationReadBudget();

        await Assert.That(index.ClassifyOrdinaryReference(reference, budget)).IsNull();
        await Assert.That(budget.Work).IsEqualTo(1L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
        await Assert.That(first.Reads.Count + second.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("tm:ref", "thingdescription")]
    [Arguments("tm:ref", "message")]
    [Arguments("td:ref", "thingmodel")]
    [Arguments("td:ref", "schema")]
    [Arguments("td:ref", "endpoint")]
    public async Task OrdinaryReferenceClassificationRejectsKindsNotDefinedForItsOperator(string operation, string kind)
    {
        var source = ClassificationSource(kind);
        var reference = ClassificationReference(operation);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var reads = source.Reads.Count;
        var failure = await Assert.That(() => index.ClassifyOrdinaryReference(reference))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an unsupported target kind.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("tm:ref", "thingmodel", "schema")]
    [Arguments("td:ref", "thingdescription", "thingmodel")]
    public async Task OrdinaryClassificationCannotResolveAmbiguityByFilteringForAnOperatorKind(
        string operation, string firstKind, string secondKind)
    {
        var first = ClassificationSource(firstKind);
        var second = ClassificationSource(secondKind);
        var reference = ClassificationReference(operation);
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(first, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                first.Resource + "/versions/1.0.0"),
             new(second, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                second.Resource + "/versions/1.0.0")]);
        var reads = first.Reads.Count + second.Reads.Count;
        var failure = await Assert.That(() => index.ClassifyOrdinaryReference(reference))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected ambiguous captured identities.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(first.Reads.Count + second.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("thingmodel")]
    [Arguments("schema")]
    public async Task OrdinaryClassificationAcceptsDuplicateRecordsOnlyForTheSameCapturedIdentity(string kind)
    {
        var source = ClassificationSource(kind);
        var reference = ClassificationReference("tm:ref");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0"),
             new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentBase,
                source.Resource + "/versions/2.0.0")]);
        var target = index.ClassifyOrdinaryReference(reference) ??
            throw new InvalidOperationException("Expected one deduplicated target.");
        await Assert.That(target.ResourceKind).IsEqualTo(kind);
        await Assert.That(target.VersionId).IsEqualTo("2.0.0");
        await Assert.That(ReferenceEquals(target.Source, source)).IsTrue();
    }

    [Test]
    public async Task OrdinaryClassificationDoesNotConflateResourceScopeWithItsDefaultVersion()
    {
        var source = ClassificationSource("thingmodel");
        var reference = ClassificationReference("tm:ref");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView, source.Resource),
             new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/1.0.0")]);
        var failure = await Assert.That(() => index.ClassifyOrdinaryReference(reference))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected ambiguous URI scopes.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments("tm:ref")]
    [Arguments("td:ref")]
    public async Task OrdinaryClassificationReportsMissingIdentityWithoutLookingUpARegistry(string operation)
    {
        var index = new WotCapturedUriIdentityIndex([]);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(() => index.ClassifyOrdinaryReference(ClassificationReference(operation), budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a missing captured identity.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("model:ref", false)]
    [Arguments("TM:ref", false)]
    [Arguments("tm:extends", false)]
    [Arguments("describedby", false)]
    [Arguments("", false)]
    [Arguments("model:ref", true)]
    [Arguments("TM:ref", true)]
    [Arguments("tm:extends", true)]
    [Arguments("describedby", true)]
    [Arguments("", true)]
    public async Task OrdinaryClassificationRejectsNoncanonicalOrNonordinaryOperatorsBeforeLookup(
        string operation, bool local)
    {
        var index = new WotCapturedUriIdentityIndex([]);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(() => index.ClassifyOrdinaryReference(ClassificationReference(operation, local), budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an invalid ordinary operator.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(budget.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments("#/a", "#/z")]
    [Arguments("#/items/0", "#/items/2")]
    public async Task FragmentWorkBudgetAccountsForTheMembersTraversed(string first, string last)
    {
        var source = new Source { SecondBytes = """{"a":1,"z":1,"items":[1,1,1]}"""u8.ToArray() };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var measured = new FederationReadBudget();
        await Assert.That((await WotRegistryResolver.SelectFragmentAsync(selected, first, measured)).Value.GetInt32())
            .IsEqualTo(1);
        var failure = await Assert.That(async () => await WotRegistryResolver.SelectFragmentAsync(selected, last,
            new(new FederationReadLimits(maxWork: measured.Work)))).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That((await WotRegistryResolver.SelectFragmentAsync(selected, last)).Value.GetInt32()).IsEqualTo(1);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task OrdinaryClassificationUsesTheSameInclusiveWorkBudgetAsIdentityMatching(int delta)
    {
        var source = ClassificationSource("thingmodel");
        var reference = ClassificationReference("tm:ref");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var required = 3L + reference.Target.DocumentUri.OriginalString.Length;
        var budget = new FederationReadBudget(new FederationReadLimits(maxWork: required + delta));
        if (delta < 0)
        {
            var failure = await Assert.That(() => index.ClassifyOrdinaryReference(reference, budget))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative work exhaustion.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            await Assert.That(index.ClassifyOrdinaryReference(reference, budget)?.VersionId).IsEqualTo("2.0.0");
            await Assert.That(budget.Work).IsEqualTo(required);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task OrdinaryClassificationObservesCaptureDriftAndCancellation()
    {
        var source = ClassificationSource("thingmodel");
        var reference = ClassificationReference("tm:ref");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, reference.Target.DocumentUri, WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/2.0.0")]);
        var reads = source.Reads.Count;
        source.Model = null;
        var failure = await Assert.That(() => index.ClassifyOrdinaryReference(reference))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected captured source drift.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var budget = new FederationReadBudget();
        await Assert.That(() => index.ClassifyOrdinaryReference(reference, budget, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    private static Source ClassificationSource(string kind)
    {
        var model = JsonNode.Parse("""
            {"groups":{"thingmodelgroups":{"singular":"thingmodelgroup",
            "resources":{"thingmodels":{"singular":"thingmodel"}}}}}
            """)!;
        model["groups"]!["thingmodelgroups"]!["resources"]!["thingmodels"]!["singular"] = kind;
        return new() { Model = RegistryModel.Compile(RegistryJson.Parse(model.ToJsonString())) };
    }

    private static WotAuthoredReferenceOccurrence ClassificationReference(string operation, bool local = false)
    {
        var href = local ? "#/definitions/a" : "definition.json#/definitions/a";
        var uri = new Uri("https://example.test/plan.json");
        return new("/data", "ref", operation, href, WotReferenceUriResolver.Resolve(href, uri, uri));
    }

    [Test]
    [Arguments(false, "properties")]
    [Arguments(false, "actions")]
    [Arguments(false, "events")]
    [Arguments(true, "properties")]
    [Arguments(true, "actions")]
    [Arguments(true, "events")]
    public async Task ProjectionAffordancesUseCapturedKindAndRetainTheExactSelectedRevision(
        bool description, string category)
    {
        var bytes = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["id"] = Source.Identity,
            [category] = new JsonObject
            {
                ["a/b~c%2F"] = new JsonObject { ["description"] = "captured", ["type"] = "number" }
            }
        }.ToJsonString());
        var source = new Source(description) { SecondBytes = bytes };
        var plan = new JsonObject
        {
            ["@context"] = JsonNode.Parse("""
                {"Thing":"https://www.w3.org/2019/wot/td#Thing",
                 "tm":"https://www.w3.org/2019/wot/tm#",
                 "properties":{"@id":"https://www.w3.org/2019/wot/td#hasPropertyAffordance","@container":"@index"},
                 "actions":{"@id":"https://www.w3.org/2019/wot/td#hasActionAffordance","@container":"@index"},
                 "events":{"@id":"https://www.w3.org/2019/wot/td#hasEventAffordance","@container":"@index"},
                 "href":{"@id":"https://www.w3.org/2019/wot/td#hasTarget","@type":"@id"}}
                """),
            ["@type"] = new JsonArray("Thing", "p:projection"),
            ["p:projects"] = new JsonArray(new JsonObject
            {
                ["p:sourceName"] = "captured",
                ["href"] = "source.json",
                ["type"] = description ? "application/td+json" : "application/tm+json"
            }),
            [category] = new JsonObject
            {
                ["renamed"] = new JsonObject { ["tm:ref"] = "source.json#/" + category + "/a~1b~0c%252F" }
            }
        };
        plan["@context"]!["p"] = WotJsonLdBaseResolver.ProjectionVocabulary;
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(
            new(Encoding.UTF8.GetBytes(plan.ToJsonString())), new Uri("https://example.test/plan.json"),
            WotReferenceTargetKind.ThingDescription, new Dictionary<Uri, FederationDocument>());
        await Assert.That(selectors.Count).IsEqualTo(1);
        await Assert.That(selectors[0].Reference.SourcePointer).IsEqualTo("/" + category + "/renamed");
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        source.Context = new("test", "urn:test:replaced");
        source.Model = null;
        source.Change = (_, _) => throw new InvalidOperationException("The selected source must not be reopened.");

        var selected = await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired,
            selectors[0].Source.TargetKind, selectors[0].TargetPointer);

        await Assert.That(ReferenceEquals(selected.ContainingDocument, acquired)).IsTrue();
        await Assert.That(selected.Value.GetProperty("description").GetString()).IsEqualTo("captured");
        await Assert.That(selected.Value.GetProperty("type").GetString()).IsEqualTo("number");
        await Assert.That(selected.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(selected.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(bytes));
        await Assert.That(selected.ContainingDocument.Context.Source).IsEqualTo("urn:test:authorized");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        using var retained = acquired.Document.OpenRead();
        using var copied = new MemoryStream();
        await retained.CopyToAsync(copied);
        await Assert.That(copied.ToArray().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ProjectionAffordancesRejectAManifestKindMismatchBeforeParsing(bool description, bool malformed)
    {
        var source = new Source(description)
        {
            SecondBytes = malformed ? [] : Encoding.UTF8.GetBytes("""{"properties":{"a":{}}}""")
        };
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, description
                ? WotReferenceTargetKind.ThingModel : WotReferenceTargetKind.ThingDescription,
                "/properties/a", budget)).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected a captured target-kind mismatch.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(budget.BytesRead).IsEqualTo(0L);
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"properties":{}}""")]
    [Arguments("""{"properties":{"A":{}}}""")]
    public async Task ProjectionAffordancesRejectMissingMapsAndCaseSensitiveNamesWithoutFallback(string json)
    {
        var source = new Source
        {
            FirstBytes = Encoding.UTF8.GetBytes("""{"properties":{"a":{}}}"""),
            SecondBytes = Encoding.UTF8.GetBytes(json)
        };
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, acquired.Kind, "/properties/a"))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a missing target.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("not-found");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document &&
            read.Target.EndsWith("/1.0.0", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("""{"properties":[{}]}""", "/properties/0")]
    [Arguments("""{"properties":null}""", "/properties/a")]
    [Arguments("""{"properties":{"a":null}}""", "/properties/a")]
    [Arguments("""{"properties":{"a":[]}}""", "/properties/a")]
    [Arguments("""{"properties":{"a":true}}""", "/properties/a")]
    [Arguments("""{"properties":{"a":1}}""", "/properties/a")]
    [Arguments("""{"properties":{"a":"text"}}""", "/properties/a")]
    [Arguments("""{"properties":{"a":{},"a":{}}}""", "/properties/a")]
    [Arguments("""{"id":"urn:test:wrong","properties":{"a":{}}}""", "/properties/a")]
    public async Task ProjectionAffordancesRejectNonobjectsAndInvalidCapturedDocuments(string json, string target)
    {
        var source = new Source { SecondBytes = Encoding.UTF8.GetBytes(json) };
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, acquired.Kind, target))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid captured target.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("")]
    [Arguments("#/properties/a")]
    [Arguments("/properties")]
    [Arguments("/properties/a/type")]
    [Arguments("/Properties/a")]
    [Arguments("/definitions/a")]
    [Arguments("/properties/a~2b")]
    [Arguments("/properties/a~")]
    public async Task ProjectionAffordancesRequireOneDecodedRootAffordancePointer(string target)
    {
        var source = new Source { SecondBytes = Encoding.UTF8.GetBytes("""{"properties":{"a":{}}}""") };
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, acquired.Kind, target))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected an invalid target pointer.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid-fragment");
    }

    [Test]
    [Arguments("")]
    [Arguments("0")]
    [Arguments("a\u00e4")]
    public async Task ProjectionAffordancesTreatMapKeysAsObjectNamesIncludingEmptyAndUnicode(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["properties"] = new JsonObject { [name] = new JsonObject { ["description"] = name } }
        }.ToJsonString());
        var source = new Source { SecondBytes = bytes };
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var selected = await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, acquired.Kind,
            "/properties/" + name);
        await Assert.That(selected.Value.GetProperty("description").GetString()).IsEqualTo(name);
    }

    [Test]
    [Arguments(0, -1)]
    [Arguments(0, 0)]
    [Arguments(0, 1)]
    [Arguments(1, -1)]
    [Arguments(1, 0)]
    [Arguments(1, 1)]
    [Arguments(2, -1)]
    [Arguments(2, 0)]
    [Arguments(2, 1)]
    [Arguments(3, -1)]
    [Arguments(3, 0)]
    [Arguments(3, 1)]
    [Arguments(4, -1)]
    [Arguments(4, 0)]
    [Arguments(4, 1)]
    [Arguments(5, -1)]
    [Arguments(5, 0)]
    [Arguments(5, 1)]
    [Arguments(6, -1)]
    [Arguments(6, 0)]
    [Arguments(6, 1)]
    public async Task ProjectionAffordanceLimitsHaveInclusiveBoundaries(int boundary, int delta)
    {
        var bytes = Encoding.UTF8.GetBytes("""{"properties":{"a":{"description":"captured"}}}""");
        var source = new Source { SecondBytes = bytes };
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        const string target = "/properties/a";
        var baseline = new FederationReadBudget();
        var selected = await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, acquired.Kind,
            target, baseline);
        var limits = boundary switch
        {
            0 => new FederationReadLimits(maxWork: baseline.Work + delta),
            1 => new FederationReadLimits(maxObjectBytes: bytes.Length + delta),
            2 => new FederationReadLimits(maxResultBytes: Encoding.UTF8.GetByteCount(selected.Value.GetRawText()) + delta),
            3 => new FederationReadLimits(maxDepth: 2 + delta),
            4 => new FederationReadLimits(maxTotalBytes: Encoding.UTF8.GetByteCount(target) + delta),
            5 => new FederationReadLimits(maxObjects: 2 + delta),
            _ => new FederationReadLimits(maxJsonDepth: 3 + delta)
        };
        var budget = new FederationReadBudget(limits);
        if (boundary == 5) { budget.ChargeObject(); }
        if (delta < 0)
        {
            var failure = await Assert.That(async () =>
                await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, acquired.Kind, target, budget))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a target limit failure.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var result = await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, acquired.Kind, target, budget);
            await Assert.That(result.Value.GetProperty("description").GetString()).IsEqualTo("captured");
        }
        await Assert.That(budget.BytesRead).IsEqualTo(boundary == 4 && delta < 0
            ? 0L : Encoding.UTF8.GetByteCount(target));
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task ProjectionAffordanceCancellationDoesNotReadOrReturnTheCapturedTarget()
    {
        var source = new Source();
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var budget = new FederationReadBudget();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () => await WotRegistryResolver.SelectProjectionAffordanceAsync(
            acquired, acquired.Kind, "/properties/a", budget, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionPointerWorkIsReservedBeforeInputAndTokenProcessing(bool exhaustDuringToken)
    {
        var source = new Source { SecondBytes = Encoding.UTF8.GetBytes("""{"properties":{"a":{}}}""") };
        var acquired = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        var name = new string('x', 2048);
        var pointer = "/properties/" + name;
        var workLimit = exhaustDuringToken ? (long)pointer.Length + name.Length - 1 : pointer.Length - 1;
        var budget = new FederationReadBudget(new(maxWork: workLimit));

        var failure = await Assert.That(async () =>
                await WotRegistryResolver.SelectProjectionAffordanceAsync(acquired, acquired.Kind, pointer, budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded projection pointer work.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(exhaustDuringToken ? (long)pointer.Length : 0L);
        await Assert.That(budget.BytesRead).IsEqualTo(exhaustDuringToken ? (long)pointer.Length : 0L);
        await Assert.That(budget.ObjectsRead).IsEqualTo(exhaustDuringToken ? 1L : 0L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments(false, "1.0.0")]
    [Arguments(true, "1.0.0")]
    [Arguments(false, "2.0.0-alpha")]
    [Arguments(true, "2.0.0-alpha")]
    public async Task CloudEventsUsesTheCoreDefaultIncludingLowerAndPrereleaseStickyDefaults(
        bool sticky, string defaultId)
    {
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                metadata["entity"]!["defaultversionid"] = defaultId;
                metadata["entity"]!["defaultversionsticky"] = sticky;
            }
            if (request.Target == source.Resource + "/versions" && defaultId != "1.0.0")
            {
                metadata["entities"]![defaultId] = new JsonObject
                {
                    ["xid"] = request.Target + "/" + defaultId,
                    ["versionid"] = defaultId,
                    ["wotid"] = Source.Identity
                };
            }
        };
        var sourceUri = WotCloudEventSourceQuery.EncodeSource("urn:factory:line?vendor=%25not-interpreted#",
            Source.Identity);
        var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.ParseSource(sourceUri));
        var bytes = defaultId == "1.0.0" ? Source.First : Source.Second;
        await Assert.That(result.Kind).IsEqualTo(WotReferenceTargetKind.ThingDescription);
        await Assert.That(result.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(result.Version.VersionId).IsEqualTo(defaultId);
        await Assert.That(result.Version.WotId).IsEqualTo(Source.Identity);
        await Assert.That(result.Version.Profile).IsEqualTo(WotVersionProfile.SemVer);
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(bytes));
        await Assert.That(result.Context).IsEqualTo(source.Context);
        await Assert.That(result.Version.Origin).IsEqualTo(source.Context.Source);
        using var stored = result.Document.OpenRead();
        using var copied = new MemoryStream();
        await stored.CopyToAsync(copied);
        await Assert.That(copied.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/" + defaultId);
        await Assert.That(source.Reads.Count).IsEqualTo(5);
    }

    [Test]
    [Arguments("1.0.0", false)]
    [Arguments("2.0.0", false)]
    [Arguments("2.0.0-alpha", false)]
    [Arguments("1.0.0", true)]
    [Arguments("2.0.0", true)]
    [Arguments("2.0.0-alpha", true)]
    public async Task CloudEventsExactVersionsDoNotRequireADefaultOrApplyPrereleaseSelection(
        string version, bool missingDefault)
    {
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta" && missingDefault)
            {
                metadata["entity"]!.AsObject().Remove("defaultversionid");
            }
            if (request.Target == source.Resource + "/versions")
            {
                metadata["entities"]!["2.0.0-alpha"] = new JsonObject
                {
                    ["xid"] = request.Target + "/2.0.0-alpha",
                    ["versionid"] = "2.0.0-alpha",
                    ["wotid"] = Source.Identity
                };
            }
        };
        var sourceUri = WotCloudEventSourceQuery.EncodeSource("../line?site=north#", Source.Identity, version);
        var query = WotCloudEventSourceQuery.ParseSource(sourceUri);
        var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query);
        await Assert.That(result.Version.VersionId).IsEqualTo(version);
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(version == "1.0.0" ? Source.First : Source.Second));
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last().Target).IsEqualTo(source.Resource + "/versions/" + version);
    }

    [Test]
    [Arguments("2.0.0", "2.0.0", "second")]
    [Arguments(null, "1.0.0", "first")]
    public async Task CloudEventsSubjectSelectsFromTheSelectedPublishedViewVersion(
        string? pin, string selectedVersion, string expectedType)
    {
        var firstView = Encoding.UTF8.GetBytes(
            """{"id":"urn:test:device:v1","events":{"overheated":{"type":"first"}}}""");
        var secondView = Encoding.UTF8.GetBytes(
            """{"id":"urn:test:device:v1","events":{"overheated":{"type":"second"}}}""");
        var source = new Source(true) { FirstBytes = firstView, SecondBytes = secondView };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, pin));
        var selectedBytes = pin is null ? firstView : secondView;

        var result = await WotRegistryResolver.AcquireCloudEventSubjectAsync(source, source.Collection,
            query, "#/events/overheated");

        await Assert.That(result.Value.GetProperty("type").GetString()).IsEqualTo(expectedType);
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo(selectedVersion);
        await Assert.That(result.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(selectedBytes));
        await Assert.That(source.Reads.Last(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/" + selectedVersion);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    [Arguments("#/events/pressure~1bar")]
    [Arguments("#")]
    public async Task PreparedCloudEventAddressRoundTripsAnExactPublishedViewThroughStructuredJson(string subject)
    {
        var firstView = """{"events":{"pressure/bar":{"marker":"default"}}}"""u8.ToArray();
        var publishedView = """{"events":{"pressure/bar":{"marker":"selected"}}}"""u8.ToArray();
        var source = new Source(true) { FirstBytes = firstView, SecondBytes = publishedView };
        var published = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=2.0.0"));
        var readCount = source.Reads.Count;
        var address = await WotRegistryResolver.PrepareCloudEventAddressAsync(published, "../line?site=north#", subject, DescriptorUrl);
        await Assert.That(source.Reads.Count).IsEqualTo(readCount);

        var contract = RegistryDomainRules.FingerprintDescriptorWotPayloadContract(
            RegistryJson.Parse("""{"envelope":"scalar","type":"integer","meaning":"pressure reading"}"""));
        var type = RegistryDomainRules.AssignDescriptorWotEventType("com.example.pressure", contract, [contract]);
        var envelope = await WotRegistryResolver.PrepareStructuredCloudEventAsync(
            published, "../line?site=north#", subject, "observation-1", type.Type, DescriptorUrl, RegistryJson.Parse("42"));
        var wire = RegistryJson.Parse(envelope.RootElement.GetRawText()).RootElement;
        await Assert.That(wire.GetProperty("specversion").GetString()).IsEqualTo("1.0");
        await Assert.That(wire.GetProperty("id").GetString()).IsEqualTo("observation-1");
        await Assert.That(wire.GetProperty("type").GetString()).IsEqualTo("com.example.pressure.v1");
        await Assert.That(wire.GetProperty("datacontenttype").GetString()).IsEqualTo("application/json");
        await Assert.That(wire.GetProperty("data").GetInt32()).IsEqualTo(42);
        await Assert.That(wire.GetProperty("subject").GetString()).IsEqualTo(address.Subject);
        await Assert.That(wire.GetProperty("source").GetString())
            .IsEqualTo(address.Source);
        await Assert.That(address.Source).IsEqualTo("../line?site=north#");
        await Assert.That(wire.GetProperty("describedby").GetString()).IsEqualTo(DescriptorUrl);
        var resolved = await WotRegistryResolver.AcquireStructuredCloudEventSubjectAsync(envelope,
            (uri, _) => ValueTask.FromResult<FederationDocument?>(uri.OriginalString switch
            {
                DescriptorUrl => new FederationDocument("""
                    {"thingdescription":{"pump":{"url":"https://assets.example/td","affordanceselector":"/events/pressure~1bar"}}}
                    """u8, "application/json"),
                "https://assets.example/td" => published.Document,
                _ => throw new InvalidOperationException("Unexpected alternate read.")
            }));
        await Assert.That(resolved.Affordance!.Value.GetProperty("marker").GetString()).IsEqualTo("selected");
        await Assert.That(resolved.EntryName).IsEqualTo("pump");
    }

    [Test]
    [Arguments("specversion", "\"2.0\"")]
    [Arguments("id", "\"\"")]
    [Arguments("id", "\"bad\\nidentifier\"")]
    [Arguments("type", "\"com.example.pressure.v01\"")]
    [Arguments("subject", "\"invalid\\nsubject\"")]
    [Arguments("subject", "null")]
    public async Task StructuredCloudEventRejectsInvalidRoutingAttributesBeforeOpeningAnyView(string name, string value)
    {
        var envelope = JsonNode.Parse("""
            {"specversion":"1.0","id":"observation-1","type":"com.example.pressure.v1",
             "source":"https://events.example/line?wotid=urn:test:device:v1;wotversion=2.0.0",
             "describedby":"https://example.test/descriptor",
             "subject":"#/events/reading"}
            """)!;
        envelope[name] = JsonNode.Parse(value);
        await Assert.That(async () => await WotRegistryResolver.AcquireStructuredCloudEventSubjectAsync(
            RegistryJson.Parse(envelope.ToJsonString()), (_, _) => throw new InvalidOperationException())).Throws<FederationException>();
    }

    [Test]
    [Arguments("#events")]
    [Arguments("#/events/%ZZ")]
    [Arguments("#/events/%C3")]
    [Arguments("#/events/bad~2escape")]
    public async Task StructuredCloudEventSubjectIsNotAnAffordancePointer(string fragment)
    {
        var envelope = RegistryJson.Parse($$"""
            {"specversion":"1.0","id":"observation-1","type":"com.example.pressure.v1",
             "describedby":"https://example.test/descriptor",
             "source":"urn:test:events?wotid=urn:test:device:v1;wotversion=2.0.0","subject":"{{fragment}}"}
            """);
        var result = await WotRegistryResolver.AcquireStructuredCloudEventSubjectAsync(envelope,
            (uri, _) => ValueTask.FromResult<FederationDocument?>(uri.OriginalString switch
            {
                "https://example.test/descriptor" => new("""{"thingdescription":{"pump":{"url":"https://example.test/view"}}}"""u8, "application/json"),
                "https://example.test/view" => new("""{"title":"Pump"}"""u8, "application/td+json"),
                _ => throw new InvalidOperationException()
            }));
        await Assert.That(result.Affordance).IsNull();
        await Assert.That(result.EntryName).IsEqualTo("pump");
    }

    [Test]
    [Arguments("selected", null)]
    [Arguments("whole", null)]
    [Arguments("ambiguous", null)]
    [Arguments("missing-affordance", null)]
    [Arguments("invalid-selector", null)]
    [Arguments("missing", FederationErrorCode.Unavailable)]
    [Arguments("invalid-descriptor", FederationErrorCode.InvalidPackage)]
    [Arguments("other-url", FederationErrorCode.IntegrityError)]
    [Arguments("wrong-version", FederationErrorCode.IntegrityError)]
    [Arguments("wrong-id", FederationErrorCode.IntegrityError)]
    [Arguments("bad-security", FederationErrorCode.InvalidPackage)]
    [Arguments("unresolved", FederationErrorCode.InvalidPackage)]
    public async Task PublishedDescriptorCorrelationNeverSubstitutesTheDefaultOrUnresolvedSource(
        string scenario, FederationErrorCode? expected)
    {
        const string url = "https://registry.test/thingdescriptiongroups/tenant/thingdescriptions/assigned/versions/2.0.0";
        var view = JsonNode.Parse("""
            {"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:test:device:v1","title":"Pump",
             "version":{"instance":"2.0.0"},"security":"public","securityDefinitions":{"public":{"scheme":"nosec"}},
             "events":{"reading":{"title":"Pressure","forms":[{"href":"https://pump.test/reading"}]}}}
            """)!;
        if (scenario == "wrong-version") { view["version"]!["instance"] = "1.0.0"; }
        if (scenario == "wrong-id") { view["id"] = "urn:other"; }
        if (scenario == "bad-security") { view["security"] = "missing"; }
        if (scenario == "unresolved") { view["events"]!["reading"]!["td:ref"] = "https://unavailable.test/td"; }
        var bytes = Encoding.UTF8.GetBytes(" " + view.ToJsonString() + "\n");
        var source = new Source(true) { SecondBytes = bytes };
        var published = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=2.0.0"));
        var reads = source.Reads.Count;
        var envelope = RegistryJson.Parse($$"""
            {"specversion":"1.0","id":"event-1","type":"com.example.pressure.v1",
             "describedby":"{{DescriptorUrl}}","source":"https://other.test/default","subject":"#/events/other"}
            """);
        var contacts = new List<string>();
        var entry = new JsonObject { ["url"] = scenario == "other-url" ? url.Replace("2.0.0", "1.0.0", StringComparison.Ordinal) : url };
        if (scenario != "whole") { entry["affordanceselector"] = "/events/reading"; }
        var descriptor = new JsonObject { ["thingdescription"] = new JsonObject { ["pump"] = entry } };
        if (scenario == "ambiguous") { descriptor["thingdescription"]!["other"] = entry.DeepClone(); }
        if (scenario == "missing-affordance") { entry["affordanceselector"] = "/events/absent"; }
        if (scenario == "invalid-selector") { entry["affordanceselector"] = "#/events/reading"; }
        ValueTask<DescriptorThingDescriptionCorrelation> Select() =>
            WotRegistryResolver.AcquirePublishedCloudEventSubjectAsync(envelope, (uri, _) =>
            {
                contacts.Add(uri.OriginalString);
                return ValueTask.FromResult<FederationDocument?>(scenario == "missing" ? null :
                    new(Encoding.UTF8.GetBytes(descriptor.ToJsonString()), "application/json"));
            }, url, published, metadata => scenario != "invalid-descriptor" && metadata.RootElement.TryGetProperty("thingdescription", out _),
                td => !td.RootElement.GetProperty("events").GetProperty("reading").TryGetProperty("td:ref", out _));

        if (scenario is "ambiguous" or "missing-affordance" or "invalid-selector")
        {
            var failure = await Assert.ThrowsAsync<RegistryException>(async () => await Select());
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo(scenario switch
            {
                "ambiguous" => "/thingdescription",
                "invalid-selector" => "/thingdescription/pump/affordanceselector",
                _ => "/affordanceselector"
            });
        }
        else if (expected is { } code)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await Select());
            await Assert.That(error!.Code).IsEqualTo(code);
        }
        else
        {
            var selected = await Select();
            await Assert.That(selected.Document.ExactBytes.SequenceEqual(bytes)).IsTrue();
            if (scenario == "whole") { await Assert.That(selected.Affordance).IsNull(); }
            else { await Assert.That(selected.Affordance!.Value.GetProperty("title").GetString()).IsEqualTo("Pressure"); }
        }
        await Assert.That(contacts.Single()).IsEqualTo(DescriptorUrl);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    public async Task StructuredCloudEventRequiresDescribedByAndNeverUsesSourceAsFallback()
    {
        var envelope = RegistryJson.Parse("""
            {"specversion":"1.0","id":"observation-1","type":"com.example.pressure.v1",
             "source":"https://events.example/line?wotid=urn:test:device:v1",
             "subject":"#"}
            """);
        await Assert.That(async () => await WotRegistryResolver.AcquireStructuredCloudEventSubjectAsync(
            envelope, (_, _) => throw new InvalidOperationException())).Throws<FederationException>();
    }

    [Test]
    [Arguments("relative")]
    [Arguments("https://example.test/descriptor#fragment")]
    public async Task CloudEventAddressPreparationRequiresAnAbsoluteFragmentFreeDescriptor(string describedBy)
    {
        var source = new Source(true) { FirstBytes = """{"events":{"available":{}}}"""u8.ToArray() };
        var published = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=1.0.0"));
        await Assert.That(async () =>
            await WotRegistryResolver.PrepareCloudEventAddressAsync(published, "urn:test:events", "event", describedBy))
            .Throws<FederationException>();
    }

    [Test]
    public async Task CloudEventAddressPreparationRejectsThingModels()
    {
        var source = new Source();
        var model = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.PrepareCloudEventAddressAsync(model, "urn:test:events", "#", DescriptorUrl))
            .Throws<ArgumentException>();
        await Assert.That(failure!.ParamName).IsEqualTo("publishedView");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StructuredCloudEventDistinguishesAbsentDataFromJsonNull(bool explicitNull)
    {
        var source = new Source(true);
        var published = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=1.0.0"));
        var result = await WotRegistryResolver.PrepareStructuredCloudEventAsync(
            published, "urn:test:events", "#", "observation", "test.pressure.v1", DescriptorUrl, explicitNull ? RegistryJson.Parse("null") : null);
        var envelope = result.RootElement;
        await Assert.That(envelope.TryGetProperty("data", out var data)).IsEqualTo(explicitNull);
        await Assert.That(envelope.TryGetProperty("datacontenttype", out _)).IsEqualTo(explicitNull);
        if (explicitNull) { await Assert.That(data.ValueKind).IsEqualTo(JsonValueKind.Null); }
    }

    [Test]
    [Arguments("""{"members":{"pressure":{"type":"number"}}}""")]
    [Arguments("""{"members":{"pressure":{"type":"number"},"quality":{"type":"string","optional":true},"source":{"type":"string","optional":true}}}""")]
    [Arguments("""{"members":{"pressure":{"type":"integer"},"quality":{"type":"string","optional":true}}}""")]
    [Arguments("""{"members":{"pressure":{"type":"number","meaning":"gauge"},"quality":{"type":"string","optional":true}}}""")]
    [Arguments("""{"envelope":"array","members":{"pressure":{"type":"number"},"quality":{"type":"string","optional":true}}}""")]
    public async Task DurableContractRevisionChangesIndependentlyOfPublishedViewAndEventData(string changedContract)
    {
        const string family = "example.pressure";
        const string initialSchema = "https://schemas.example/pressure/1";
        const string movedSchema = "https://schemas.example/moved/pressure";
        var source = new Source(true);
        var firstView = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=1.0.0"));
        var secondView = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=2.0.0"));
        var directory = Directory.CreateTempSubdirectory("xregistry-wot-contract-event-");
        try
        {
            var contract = RegistryJson.Parse("""{"members":{"pressure":{"type":"number"},"quality":{"type":"string","optional":true}}}""");
            string originalType;
            using (var files = LocalFileStore.Initialize(directory.FullName))
            using (var persistence = new LocalRegistryPersistence(files))
            {
                var store = new WotPayloadContractRevisionStore(persistence);
                var assignment = await store.AssignAsync(family, contract);
                var original = await WotRegistryResolver.PrepareStructuredCloudEventAsync(
                    firstView, "urn:test:events", "#", "1", assignment.Type, DescriptorUrl,
                    RegistryJson.Parse("""{"pressure":42,"quality":"good"}"""), initialSchema);
                originalType = original.RootElement.GetProperty("type").GetString()!;
                await Assert.That(originalType).IsEqualTo(family + ".v1");
                await Assert.That(original.RootElement.GetProperty("dataschema").GetString()).IsEqualTo(initialSchema);
                await Assert.That(original.RootElement.GetProperty("describedby").GetString()).IsEqualTo(DescriptorUrl);
            }

            using var reopenedFiles = LocalFileStore.Open(directory.FullName);
            using var reopenedPersistence = new LocalRegistryPersistence(reopenedFiles);
            var reopened = new WotPayloadContractRevisionStore(reopenedPersistence);
            var retained = await reopened.AssignAsync(family, contract);
            var moved = await WotRegistryResolver.PrepareStructuredCloudEventAsync(secondView, "urn:test:events",
                "#", "2", retained.Type, DescriptorUrl + "2", RegistryJson.Parse("""{"pressure":43}"""), movedSchema);
            await Assert.That(retained.IsNew).IsFalse();
            await Assert.That(moved.RootElement.GetProperty("type").GetString()).IsEqualTo(originalType);
            await Assert.That(moved.RootElement.GetProperty("dataschema").GetString()).IsEqualTo(movedSchema);
            await Assert.That(moved.RootElement.GetProperty("data").TryGetProperty("quality", out _)).IsFalse();
            await Assert.That(moved.RootElement.GetProperty("describedby").GetString()).IsEqualTo(DescriptorUrl + "2");

            var changedDefinition = RegistryJson.Parse(changedContract);
            var changed = await reopened.AssignAsync(family, changedDefinition);
            var revisedData = changedDefinition.RootElement.TryGetProperty("envelope", out _)
                ? RegistryJson.Parse("""[43,"good"]""") : RegistryJson.Parse("""{"pressure":43}""");
            var revised = await WotRegistryResolver.PrepareStructuredCloudEventAsync(secondView, "urn:test:events",
                "#", "3", changed.Type, DescriptorUrl + "2", revisedData, movedSchema);
            await Assert.That(changed.IsNew).IsTrue();
            await Assert.That(revised.RootElement.GetProperty("type").GetString()).IsEqualTo(family + ".v2");
            await Assert.That(revised.RootElement.GetProperty("source").GetString()).IsEqualTo("urn:test:events");
            await Assert.That((await reopened.AssignAsync(family, contract)).Type).IsEqualTo(originalType);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

    }

    [Test]
    public async Task StructuredCloudEventRejectsRelativeDataSchema()
    {
        var source = new Source(true);
        var published = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=1.0.0"));
        var failure = await Assert.That(async () => await WotRegistryResolver.PrepareStructuredCloudEventAsync(
            published, "urn:test:events", "#", "observation", "test.pressure.v1", DescriptorUrl, dataSchema: "../schema.json"))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid-event-schema");
    }

    [Test]
    [Arguments("", "test.pressure.v1", "invalid-event-id")]
    [Arguments("a\u0001b", "test.pressure.v1", "invalid-event-id")]
    [Arguments("x", "test.pressure.v01", "invalid-event-type")]
    [Arguments("x", "test.pressure", "invalid-event-type")]
    public async Task StructuredCloudEventRejectsInvalidIdOrPayloadContractType(string id, string type, string expected)
    {
        var source = new Source(true);
        var published = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=1.0.0"));
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.PrepareStructuredCloudEventAsync(published, "urn:test:events", "#", id, type, DescriptorUrl))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task StructuredCloudEventDoesNotReturnAnEnvelopeBeyondTheResultBudget()
    {
        var source = new Source(true);
        var published = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse("wotid=urn:test:device:v1;wotversion=1.0.0"));
        var budget = new FederationReadBudget(new FederationReadLimits(maxResultBytes: 128));
        var failure = await Assert.That(async () => await WotRegistryResolver.PrepareStructuredCloudEventAsync(
            published, "urn:test:events", "#", "observation", "test.pressure.v1", DescriptorUrl, budget: budget)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(null, "1.0.0", "default")]
    [Arguments("2.0.0", "2.0.0", "pinned")]
    public async Task CloudEventsRootSubjectSelectsTheWholePublishedView(
        string? pin, string selectedVersion, string expectedRevision)
    {
        var firstView = Encoding.UTF8.GetBytes("""{"id":"urn:test:device:v1","revision":"default"}""");
        var secondView = Encoding.UTF8.GetBytes("""{"id":"urn:test:device:v1","revision":"pinned"}""");
        var source = new Source(true) { FirstBytes = firstView, SecondBytes = secondView };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, pin));
        var selectedBytes = pin is null ? firstView : secondView;

        var result = await WotRegistryResolver.AcquireCloudEventSubjectAsync(source, source.Collection, query, "#");

        await Assert.That(result.Value.ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(result.Value.GetProperty("id").GetString()).IsEqualTo(Source.Identity);
        await Assert.That(result.Value.GetProperty("revision").GetString()).IsEqualTo(expectedRevision);
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo(selectedVersion);
        await Assert.That(result.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(selectedBytes));
        await Assert.That(result.ContainingDocument.Context).IsEqualTo(source.Context);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/" + selectedVersion);
    }

    [Test]
    [Arguments("#/events/pressure~1bar", "slash")]
    [Arguments("#/events/heat~0rise", "tilde")]
    [Arguments("#/events/%C3%A9", "unicode")]
    [Arguments("#/events/%252F", "percent")]
    [Arguments("#%2Fevents%2Fa+b", "plus")]
    [Arguments("#/events/%7E01", "tilde-once")]
    public async Task CloudEventsSubjectDecodesPointersAgainstThePinnedPublishedView(string subject, string expected)
    {
        var firstView = Encoding.UTF8.GetBytes(
            """{"id":"urn:test:device:v1","events":{"pressure/bar":{"marker":"stale"}}}""");
        var secondView = Encoding.UTF8.GetBytes(
            """{"id":"urn:test:device:v1","events":{"pressure/bar":{"marker":"slash"},"heat~rise":{"marker":"tilde"},"\u00e9":{"marker":"unicode"},"%2F":{"marker":"percent"},"a+b":{"marker":"plus"},"~1":{"marker":"tilde-once"}}}""");
        var source = new Source(true) { FirstBytes = firstView, SecondBytes = secondView };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, "2.0.0"));

        var result = await WotRegistryResolver.AcquireCloudEventSubjectAsync(source, source.Collection, query, subject);

        await Assert.That(result.Value.GetProperty("marker").GetString()).IsEqualTo(expected);
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(result.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(secondView));
        await Assert.That(result.ContainingDocument.Context).IsEqualTo(source.Context);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last().Target).IsEqualTo(source.Resource + "/versions/2.0.0");
    }

    [Test]
    [Arguments("#/properties/status", "online")]
    [Arguments("#/actions/reset", "reset device")]
    [Arguments("#/events/pressure~1bar", "pressure")]
    public async Task ThingDescriptionPointersSelectAffordancesFromTheExactPublishedVersion(string fragment, string title)
    {
        var bytes = Encoding.UTF8.GetBytes("""
            {"id":"urn:test:device:v1","properties":{"status":{"title":"online"}},
             "actions":{"reset":{"title":"reset device"}},"events":{"pressure/bar":{"title":"pressure"}}}
            """);
        var source = new Source(true) { SecondBytes = bytes };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "2.0.0" });
        var result = await WotRegistryResolver.SelectFragmentAsync(selected, fragment);
        await Assert.That(result.Value.GetProperty("title").GetString()).IsEqualTo(title);
        await Assert.That(result.ContainingDocument.Kind).IsEqualTo(WotReferenceTargetKind.ThingDescription);
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(result.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(bytes));
        await Assert.That(source.Reads.Single(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/2.0.0");
    }

    [Test]
    public async Task CloudEventsSubjectCanSelectAnExplicitNullValue()
    {
        var view = Encoding.UTF8.GetBytes(
            """{"id":"urn:test:device:v1","events":{"alarm":{"data":{"const":null}}}}""");
        var source = new Source(true) { FirstBytes = view, SecondBytes = view };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));

        var result = await WotRegistryResolver.AcquireCloudEventSubjectAsync(
            source, source.Collection, query, "#/events/alarm/data/const");

        await Assert.That(result.Value.ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(result.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(view));
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    [Arguments("#events/alarm")]
    [Arguments("#/events/alarm~")]
    [Arguments("#/events/alarm~2")]
    [Arguments("#/events/%C3%28")]
    [Arguments("#/events/%")]
    public async Task CloudEventsSubjectRejectsMalformedEncodedPointersAfterVersionSelection(string subject)
    {
        var view = Encoding.UTF8.GetBytes("""{"id":"urn:test:device:v1","events":{"alarm":{}}}""");
        var source = new Source(true) { FirstBytes = view, SecondBytes = view };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, "2.0.0"));

        var failure = await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSubjectAsync(source, source.Collection, query, subject))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected invalid subject syntax.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid-fragment");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last().Target).IsEqualTo(source.Resource + "/versions/2.0.0");
    }

    [Test]
    [Arguments("#/events/missing", "not-found")]
    [Arguments("", "invalid-fragment")]
    public async Task CloudEventsSubjectRejectsMissingOrInvalidPointers(string subject, string expectedCode)
    {
        var view = Encoding.UTF8.GetBytes("""{"id":"urn:test:device:v1","events":{"overheated":{"type":"test"}}}""");
        var source = new Source(true) { FirstBytes = view, SecondBytes = view };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSubjectAsync(source, source.Collection, query, subject))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected subject selection failure.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo(expectedCode);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/1.0.0");
    }

    [Test]
    public async Task CloudEventsSubjectUsesOneReadBudgetForVersionAcquisitionAndPointerSelection()
    {
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        var view = Encoding.UTF8.GetBytes("""{"id":"urn:test:device:v1","events":{"overheated":{"type":"test"}}}""");
        var acquisition = new Source(true) { FirstBytes = view, SecondBytes = view };
        var acquisitionBudget = new FederationReadBudget();
        await WotRegistryResolver.AcquireCloudEventSourceAsync(acquisition, acquisition.Collection, query,
            acquisitionBudget);

        var source = new Source(true) { FirstBytes = view, SecondBytes = view };
        var sharedBudget = new FederationReadBudget(new FederationReadLimits(maxWork: acquisitionBudget.Work));
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSubjectAsync(source, source.Collection, query,
                "#/events/overheated", sharedBudget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected the shared work budget to be exhausted.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    public async Task CloudEventsSubjectUsesCapturedWotIdWhenDocumentOmitsId()
    {
        var view = Encoding.UTF8.GetBytes("""{"events":{"overheated":{"type":"test"}}}""");
        var source = new Source(true) { FirstBytes = view, SecondBytes = view };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));

        var result = await WotRegistryResolver.AcquireCloudEventSubjectAsync(source, source.Collection, query,
            "#/events/overheated");

        await Assert.That(result.Value.GetProperty("type").GetString()).IsEqualTo("test");
        await Assert.That(result.ContainingDocument.Version.WotId).IsEqualTo(Source.Identity);
        await Assert.That(result.ContainingDocument.Document.Length).IsEqualTo(view.Length);
    }

    [Test]
    public async Task CloudEventsSubjectRejectsDocumentIdThatConflictsWithCapturedWotId()
    {
        var view = Encoding.UTF8.GetBytes("""{"id":"urn:test:other","events":{"overheated":{"type":"test"}}}""");
        var source = new Source(true) { FirstBytes = view, SecondBytes = view };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));

        var failure = await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSubjectAsync(source, source.Collection, query,
                "#/events/overheated"))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected conflicting WoT identity rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(null, true)]
    [Arguments(null, false)]
    [Arguments("1.0.1", true)]
    [Arguments("1.0.1", false)]
    [Arguments("2.0.0+build", false)]
    [Arguments("../outside", false)]
    public async Task CloudEventsMissingVersionOrDefaultIsNotFoundWithoutFallback(string? version, bool missingDefault)
    {
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target != source.Resource + "/meta") { return; }
            if (missingDefault) { metadata["entity"]!.AsObject().Remove("defaultversionid"); }
            else { metadata["entity"]!["defaultversionid"] = "absent"; }
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, version));
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a missing TD selection.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo(version is "../outside" or "2.0.0+build" ? "invalid-pin" : "not-found");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    public async Task CloudEventsVersionLookupKeepsCoreCaseSensitivity()
    {
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target != source.Resource + "/versions") { return; }
            metadata["entities"]!["2.0.0-alpha"] = new JsonObject
            {
                ["xid"] = request.Target + "/2.0.0-alpha",
                ["versionid"] = "2.0.0-alpha",
                ["wotid"] = Source.Identity
            };
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, "2.0.0-ALPHA"));
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a case-sensitive Version miss.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("not-found");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedAssociationsDeriveResourceKindAndIdentityFromModelAndDefaultMetadata()
    {
        var source = new Source();
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
        [
            new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource),
            new(source, new Uri("https://example.test/model.json"), WotCapturedUriIdentityKind.DocumentView, source.Resource)
        ]);
        var target = index.Resolve(new Uri(Source.Identity));
        var byView = index.Resolve(new Uri("https://example.test/model.json"));

        await Assert.That(target.ResourceKind).IsEqualTo("thingmodel");
        await Assert.That(target.WotId).IsEqualTo(Source.Identity);
        await Assert.That(target.GroupXid).IsEqualTo("/thingmodelgroups/tenant");
        await Assert.That(target.ResourceCollection).IsEqualTo(source.Collection);
        await Assert.That(target.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(target.VersionId).IsNull();
        await Assert.That(byView).IsEqualTo(target);
        await Assert.That(source.Reads.Count).IsEqualTo(4);
        await Assert.That(source.Reads.All(read => read.Operation == FederationOperation.Entity)).IsTrue();
        await Assert.That(source.Reads.Count(read => read.Target == source.Resource + "/meta")).IsEqualTo(2);
        await Assert.That(source.Reads.Count(read => read.Target == source.Resource + "/versions/1.0.0")).IsEqualTo(2);
    }

    [Test]
    public async Task CapturedExactVersionAssociationDoesNotReadOrRequireAResourceDefault()
    {
        var source = new Source { Context = new("test", "urn:test:authorized", "revision", true) };
        source.Change = (request, _) =>
        {
            if (!request.Target.EndsWith("/versions/2.0.0", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("An exact association must not inspect a Resource default.");
            }
        };
        var uri = new Uri("https://example.test/model-2.json");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
        [
            new(source, uri, WotCapturedUriIdentityKind.DocumentBase, source.Resource + "/versions/2.0.0")
        ]);
        var target = index.Resolve(uri);

        await Assert.That(target.VersionId).IsEqualTo("2.0.0");
        await Assert.That(target.ResourceKind).IsEqualTo("thingmodel");
        await Assert.That(target.WotId).IsEqualTo(Source.Identity);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
        await Assert.That(source.Reads[0].Operation).IsEqualTo(FederationOperation.Entity);
    }

    [Test]
    public async Task CapturedAssociationKindComesFromTheModelRatherThanTheXidOrVersionFields()
    {
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"thingmodelgroups":{"singular":"g",
                "resources":{"thingmodels":{"singular":"schema"}}}}}
                """))
        };
        var uri = new Uri("https://example.test/schema.json");
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
        [
            new(source, uri, WotCapturedUriIdentityKind.DocumentBase, source.Resource + "/versions/1.0.0")
        ]);
        var target = index.Resolve(uri);

        await Assert.That(target.ResourceKind).IsEqualTo("schema");
        await Assert.That(target.WotId).IsNull();
        await Assert.That(target.VersionId).IsEqualTo("1.0.0");
        await Assert.That(source.Reads.All(read => read.Operation == FederationOperation.Entity)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapturedAssociationsRejectMissingOrDocumentlessModelTypesBeforeReads(bool documentless)
    {
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse(documentless
                ? """{"groups":{"thingmodelgroups":{"singular":"g","resources":{"thingmodels":{"singular":"tm","hasdocument":false}}}}}"""
                : """{"groups":{}}"""))
        };
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.DocumentView, source.Resource)]))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a model association rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WotIdAssociationsCannotInventIdentityOrAssignItToAnExactVersion(bool exactVersion)
    {
        var source = new Source();
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(exactVersion ? Source.Identity : "urn:test:invented"),
                WotCapturedUriIdentityKind.WotId, source.Resource + (exactVersion ? "/versions/1.0.0" : ""))]))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid wotid association.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.All(read => read.Operation == FederationOperation.Entity)).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task CapturedAssociationMetadataMustRetainItsPathVersionAndWotIdentity(int invalid)
    {
        var source = new Source();
        source.Change = (_, metadata) =>
        {
            var entity = metadata["entity"]!.AsObject();
            if (invalid == 0) { entity["xid"] = source.Resource + "/versions/other"; }
            if (invalid == 1) { entity["versionid"] = "other"; }
            if (invalid == 2) { entity.Remove("wotid"); }
            if (invalid == 3) { entity["wotid"] = "not an absolute URI"; }
        };
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/1.0.0")]))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected inconsistent Version metadata.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CapturedAssociationsRecheckMutableMetadataWithoutSelectingANewerDefault()
    {
        var source = new Source();
        var metaReads = 0;
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta" && ++metaReads == 2)
            {
                metadata["entity"]!["defaultversionid"] = "2.0.0";
            }
        };
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)]))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected changed capture rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(3);
        await Assert.That(source.Reads.Any(read => read.Target.EndsWith("/versions/2.0.0", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(false, FederationErrorCode.NotFound, FederationErrorCode.InconsistentSnapshot)]
    [Arguments(true, FederationErrorCode.Unavailable, FederationErrorCode.InconsistentSnapshot)]
    [Arguments(false, FederationErrorCode.PolicyDenied, FederationErrorCode.PolicyDenied)]
    [Arguments(true, FederationErrorCode.PolicyDenied, FederationErrorCode.PolicyDenied)]
    public async Task CapturedIdentityRecheckRejectsLostEvidenceButPreservesPolicyDenial(
        bool exact, FederationErrorCode sourceCode, FederationErrorCode expected)
    {
        var source = new Source();
        var version = source.Resource + "/versions/1.0.0";
        var rechecked = exact ? version : source.Resource + "/meta";
        var matchingReads = 0;
        source.Change = (request, _) =>
        {
            if (request.Target == rechecked && ++matchingReads == 2)
            {
                throw new FederationException(sourceCode, "The selected identity evidence could not be read.");
            }
        };
        var association = exact
            ? new WotCapturedUriAssociation(source, new("https://example.test/first.json"),
                WotCapturedUriIdentityKind.DocumentView, version)
            : new WotCapturedUriAssociation(source, new(Source.Identity),
                WotCapturedUriIdentityKind.WotId, source.Resource);
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync([association]))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(expected);
        if (expected != sourceCode)
        {
            await Assert.That((failure.InnerException as FederationException)?.Code).IsEqualTo(sourceCode);
        }
        await Assert.That(source.Reads.Select(read => read.Target).SequenceEqual(
            exact ? [version, version] : [rechecked, version, rechecked])).IsTrue();
        await Assert.That(source.Reads.All(read => read.Operation == FederationOperation.Entity)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapturedAssociationReadsPropagateCancellationAndSourceErrors(bool cancel)
    {
        var source = new Source();
        using var cancellation = new CancellationTokenSource();
        source.AfterRead = () =>
        {
            if (cancel) { cancellation.Cancel(); }
        };
        source.Change = (_, _) =>
        {
            if (!cancel) { throw new FederationException(FederationErrorCode.PolicyDenied, "Selected capture denied."); }
        };
        WotCapturedUriAssociation[] associations =
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)];
        if (cancel)
        {
            await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
                associations, cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
        }
        else
        {
            var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(associations))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected original capture error.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        }
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CapturedResourceAliasUsesItsSameTypedCapturedTargetAndRetainsAliasIdentity()
    {
        var source = new Source();
        var target = source.Collection + "/target";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                var meta = metadata["entity"]!.AsObject();
                meta["xref"] = target;
                meta.Remove("defaultversionid");
            }
        };
        var index = await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)]);
        var identity = index.Resolve(new Uri(Source.Identity));

        await Assert.That(identity.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(identity.WotId).IsEqualTo(Source.Identity);
        await Assert.That(identity.VersionId).IsNull();
        await Assert.That(source.Reads.Count(read => read.Target == source.Resource + "/meta")).IsEqualTo(2);
        await Assert.That(source.Reads.Count(read => read.Target == target + "/meta")).IsEqualTo(2);
        await Assert.That(source.Reads.Count(read => read.Target == target + "/versions/1.0.0")).IsEqualTo(2);
        await Assert.That(source.Reads.Any(read => read.Target == source.Resource + "/versions/1.0.0")).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapturedResourceAliasRejectsDifferentTypesAndSecondHopsWithoutDocumentReads(bool secondHop)
    {
        var source = new Source();
        var target = source.Collection + "/target";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                metadata["entity"]!["xref"] = secondHop ? target
                    : "/thingdescriptiongroups/tenant/thingdescriptions/other";
            }
            if (request.Target == target + "/meta") { metadata["entity"]!["xref"] = source.Resource; }
        };
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)]))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid alias capture.");

        await Assert.That(failure.Code).IsEqualTo(secondHop
            ? FederationErrorCode.UnsupportedOperation : FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count).IsEqualTo(secondHop ? 2 : 1);
        await Assert.That(source.Reads.All(read => read.Operation == FederationOperation.Entity)).IsTrue();
    }

    [Test]
    public async Task CapturedAssociationEnumerationIsCancellableEmptyAndNullChecked()
    {
        var empty = await WotCapturedUriIdentityIndex.CaptureAsync([]);
        var absent = await Assert.That(() => empty.Resolve(new Uri(Source.Identity)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an empty captured index.");
        await Assert.That(absent.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync([null!])).Throws<ArgumentException>();

        var source = new Source { Context = new("test", "urn:test:authorized", "revision", true) };
        using var cancellation = new CancellationTokenSource();
        IEnumerable<WotCapturedUriAssociation> Associations()
        {
            yield return new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.DocumentView,
                source.Resource + "/versions/1.0.0");
            cancellation.Cancel();
        }
        await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            Associations(), cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CapturedAssociationBuilderRejectsSourceEvidenceDriftOnTheFirstRead(int changed)
    {
        var source = new Source();
        source.AfterRead = () =>
        {
            if (changed == 0) { source.Context = new("test", "urn:test:changed"); }
            if (changed == 1) { source.Model = LoadModel(); }
            if (changed == 2) { source.Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement; }
        };
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)]))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected changed capture evidence.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CapturedAssociationBuilderRequiresACapturedModelAndRejectsEnumerationWorkExhaustion()
    {
        var source = new Source { Model = null };
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)]))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected missing captured model.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Count).IsEqualTo(0);

        source = new Source();
        var budget = new FederationReadBudget(new(maxWork: 1));
        budget.ChargeWork();
        failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)], budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected enumeration work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedAssociationReadsShareRequestWorkAndSourceLimits()
    {
        var source = new Source();
        var budget = new FederationReadBudget(new(maxRequests: 1));
        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(source, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, source.Resource)], budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative request exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
        await Assert.That(budget.Requests).IsEqualTo(1);

        var other = new Source();
        budget = new(new(maxSources: 1));
        budget.ChargeSource();
        failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync(
            [new(other, new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, other.Resource)], budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative source exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(other.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("/thingmodelgroups/tenant/meta")]
    [Arguments("/thingmodelgroups/tenant/thingmodels")]
    [Arguments("/thingmodelgroups/tenant/thingmodels/assigned$details")]
    [Arguments("/thingmodelgroups/tenant/thingmodels/assigned/meta")]
    public async Task CapturedAssociationRejectsNonDocumentScopes(string target)
    {
        await Assert.That(() => new WotCapturedUriAssociation(new Source(), new Uri(Source.Identity),
            WotCapturedUriIdentityKind.DocumentView, target)).Throws<ArgumentException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CloudEventsLookupUsesExactIdentityAndCompleteVersionMetadata(int missing)
    {
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target == (missing == 0 ? source.Collection : source.Resource + "/versions") && missing < 2)
            {
                metadata["entities"]!.AsObject().Clear();
            }
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(
            missing == 2 ? Source.Identity.ToUpperInvariant() : Source.Identity));
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a scoped WoT miss.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("not-found");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CloudEventsIncompleteCollectionsCannotProveAbsenceOrUniqueness(bool versions)
    {
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target == (versions ? source.Resource + "/versions" : source.Collection))
            {
                metadata["complete"] = false;
            }
        };
        var failure = await CloudEventFailure(source);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    public async Task CloudEventsCompetingResourcesAreRejectedBeforeAcquiringAnyDocument()
    {
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target != source.Collection) { return; }
            metadata["entities"]!["competitor"] = new JsonObject { ["xid"] = source.Collection + "/competitor" };
        };
        var failure = await CloudEventFailure(source);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(source.Reads.Count).IsEqualTo(5);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    public async Task CloudEventsRejectsInconsistentVersionOrDefaultMetadata(int change)
    {
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                if (change == 3) { metadata["entity"]!["defaultversionsticky"] = null; }
            }
            if (request.Target == source.Resource + "/versions")
            {
                if (change == 1) { metadata["entities"]!["1.0.0"]!["wotid"] = "urn:test:other"; }
                if (change == 2) { metadata["entities"]!["1.0.0"]!["versionid"] = "another"; }
                if (change == 4) { metadata["entities"]!["1.0.0"]!["xid"] = request.Target + "/another"; }
                if (change == 5) { metadata["xid"] = source.Collection + "/other/versions"; }
            }
        };
        var failure = await CloudEventFailure(source);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CloudEventsIgnoresUnresolvableAliasesAlongsideTheMatchingResource(bool secondHop)
    {
        var source = new Source(true);
        var alias = source.Collection + "/alias";
        var target = source.Collection + "/target";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = alias };
            }
            if (request.Target == alias + "/meta") { metadata["entity"]!["xref"] = target; }
            if (request.Target == target + "/meta")
            {
                if (!secondHop) { throw new FederationException(FederationErrorCode.NotFound, "Missing alias target."); }
                metadata["entity"]!["xref"] = source.Resource;
            }
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query);

        await Assert.That(result.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(result.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/1.0.0");
    }

    [Test]
    [Arguments(null, "1.0.0")]
    [Arguments("2.0.0", "2.0.0")]
    public async Task CloudEventsSelectsOneHopAliasUsingTheTargetsCoreVersion(string? pin, string selectedVersion)
    {
        var source = new Source(true);
        var alias = source.Collection + "/alias";
        const string target = "/thingdescriptiongroups/other/thingdescriptions/actual";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!.AsObject().Remove("assigned");
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = alias };
            }
            if (request.Target == alias + "/meta") { metadata["entity"]!["xref"] = target; }
            if (request.Target == target + "/meta") { metadata["entity"]!["defaultversionsticky"] = true; }
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, pin));
        var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query);

        await Assert.That(result.ResourceXid).IsEqualTo(alias);
        await Assert.That(result.Version.VersionId).IsEqualTo(selectedVersion);
        await Assert.That(source.Reads.Where(read => read.Operation == FederationOperation.Document)
            .Select(read => read.Target).SequenceEqual([target + "/versions/" + selectedVersion])).IsTrue();
        await Assert.That(source.Reads.TakeLast(2).Select(read => read.Target)
            .SequenceEqual([alias + "/meta", target + "/meta"])).IsTrue();
    }

    [Test]
    public async Task CloudEventsReportsAmbiguousAliasAndTargetWithoutAcquiringAView()
    {
        var source = new Source(true);
        var alias = source.Collection + "/alias";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = alias };
            }
            if (request.Target == alias + "/meta") { metadata["entity"]!["xref"] = source.Resource; }
        };
        var failure = await CloudEventFailure(source);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(FederationErrorCode.PolicyDenied)]
    [Arguments(FederationErrorCode.NotFound)]
    [Arguments(FederationErrorCode.Unavailable)]
    public async Task CloudEventsDocumentFailuresDoNotTryAnotherVersionOrSource(FederationErrorCode code)
    {
        var source = new Source(true) { DocumentFailure = code };
        var failure = await CloudEventFailure(source);
        await Assert.That(failure.Code).IsEqualTo(code);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last().Target).IsEqualTo(source.Resource + "/versions/1.0.0");
    }

    [Test]
    public async Task CloudEventsMetadataDenialDoesNotBecomeNotFound()
    {
        var source = new Source(true);
        source.Change = (request, _) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                throw new FederationException(FederationErrorCode.PolicyDenied, "Metadata access denied.");
            }
        };
        var failure = await CloudEventFailure(source);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(source.Reads.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CloudEventsChangedContextOwnerOrModelRejectsDependentReads(int change)
    {
        var source = new Source(true);
        source.AfterRead = () =>
        {
            if (change == 0) { source.Context = new("test", "urn:test:changed"); }
            if (change == 1) { source.Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement; }
            if (change == 2) { source.Model = LoadModel(); }
        };
        var failure = await CloudEventFailure(source);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CloudEventsWrongDocumentOriginOrVersionCannotReturnBytes(bool wrongOrigin)
    {
        var source = new Source(true)
        {
            WrongDocumentOrigin = wrongOrigin,
            WrongDocumentPath = !wrongOrigin
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, "2.0.0"));
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected substituted document rejection.");
        await Assert.That(failure.Code).IsEqualTo(wrongOrigin
            ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(null, false)]
    [Arguments("1.0.0", false)]
    [Arguments(null, true)]
    public async Task CloudEventsChecksMutableDefaultAfterAcquisitionOnlyWhenUnpinned(string? pin, bool immutable)
    {
        var source = new Source(true);
        if (immutable) { source.Context = new("test", "urn:test:authorized", "revision", true); }
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta" &&
                source.Reads.Any(read => read.Operation == FederationOperation.Document))
            {
                metadata["entity"]!["defaultversionid"] = "2.0.0";
            }
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, pin));
        if (pin is null && !immutable)
        {
            var failure = await Assert.That(async () =>
                await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a changing Core default to reject.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(source.Reads.Last().Target).IsEqualTo(source.Resource + "/meta");
        }
        else
        {
            var resolved = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query);
            await Assert.That(resolved.Version.VersionId).IsEqualTo("1.0.0");
            await Assert.That(source.Reads.Last().Operation).IsEqualTo(FederationOperation.Document);
        }
        await Assert.That(source.Reads.Where(read => read.Operation == FederationOperation.Document)
            .Select(read => read.Target).SequenceEqual([source.Resource + "/versions/1.0.0"])).IsTrue();
    }

    [Test]
    public async Task CloudEventsExternalDescriptorsAreNotFetched()
    {
        var source = new Source(true) { External = true };
        var failure = await CloudEventFailure(source);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(source.Reads.Count).IsEqualTo(4);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    public async Task CloudEventsAcquisitionHonorsInclusiveSharedBudgetBoundaries(int bound)
    {
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        var reference = new Source(true);
        var observed = new FederationReadBudget();
        await WotRegistryResolver.AcquireCloudEventSourceAsync(reference, reference.Collection, query, observed);
        var limit = bound switch
        {
            0 => observed.Requests,
            1 => observed.ObjectsRead,
            2 => observed.BytesRead,
            3 => observed.Work,
            4 => Source.First.Length,
            _ => Math.Max(reference.LargestMetadataBytes, Source.First.Length)
        };
        for (var delta = -1; delta <= 1; delta++)
        {
            var limits = bound switch
            {
                0 => new FederationReadLimits(maxRequests: limit + delta),
                1 => new FederationReadLimits(maxObjects: limit + delta),
                2 => new FederationReadLimits(maxTotalBytes: limit + delta),
                3 => new FederationReadLimits(maxWork: limit + delta),
                4 => new FederationReadLimits(maxResultBytes: checked((int)(limit + delta))),
                _ => new FederationReadLimits(maxObjectBytes: checked((int)(limit + delta)))
            };
            var source = new Source(true);
            if (delta < 0)
            {
                var failure = await CloudEventFailure(source, new(limits));
                await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            }
            else
            {
                var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query, new(limits));
                await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.First));
            }
        }
    }

    [Test]
    public async Task CloudEventsRepeatedAcquisitionCannotResetTheSharedBudget()
    {
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        var reference = new Source(true);
        var observed = new FederationReadBudget();
        await WotRegistryResolver.AcquireCloudEventSourceAsync(reference, reference.Collection, query, observed);
        var source = new Source(true);
        var shared = new FederationReadBudget(new(maxRequests: observed.Requests));
        var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query, shared);
        var failure = await CloudEventFailure(source, shared);
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.First));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count).IsEqualTo(5);
        await Assert.That(shared.Requests).IsEqualTo(observed.Requests);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(4)]
    public async Task CloudEventsCancellationBeforeOrAfterUncooperativeReadsCannotReturnSuccess(int afterRead)
    {
        using var cancellation = new CancellationTokenSource();
        var source = new Source(true);
        if (afterRead == 0) { cancellation.Cancel(); }
        else { source.AfterRead = () => { if (source.Reads.Count == afterRead) { cancellation.Cancel(); } }; }
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        await Assert.That(async () => await WotRegistryResolver.AcquireCloudEventSourceAsync(source,
            source.Collection, query, cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(source.Reads.Count).IsEqualTo(afterRead);
    }

    [Test]
    public async Task CloudEventsDefaultChangesDoNotChangeAnExplicitVersionOrPreviouslyAcquiredBytes()
    {
        var source = new Source(true);
        var defaultId = "1.0.0";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta") { metadata["entity"]!["defaultversionid"] = defaultId; }
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        var first = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query);
        defaultId = "2.0.0";
        var second = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query);
        var pinned = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, "1.0.0")));
        await Assert.That(first.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(second.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(pinned.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(pinned.Version.ContentDigest).IsEqualTo(first.Version.ContentDigest);
        using var retained = first.Document.OpenRead();
        await Assert.That("sha256:" + Convert.ToHexString(SHA256.HashData(retained)).ToLowerInvariant()).IsEqualTo(Digest(Source.First));
    }

    [Test]
    [Arguments(null, "1")]
    [Arguments("1", "1")]
    [Arguments("2", "2")]
    public async Task CloudEventsIncrementalSourcesUseExactCoreSelectionWithoutACompatibilityLineFloor(
        string? pin, string selected)
    {
        var source = new Source(true) { Model = WotRegistryProfiles.Compile(WotVersionProfile.Incremental) };
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta") { metadata["entity"]!["defaultversionid"] = "1"; }
            if (request.Target != source.Resource + "/versions") { return; }
            var versions = metadata["entities"]!.AsObject();
            versions.Clear();
            foreach (var id in new[] { "1", "2" })
            {
                versions[id] = new JsonObject
                {
                    ["xid"] = request.Target + "/" + id,
                    ["versionid"] = id,
                    ["wotid"] = Source.Identity,
                    ["compatibilityline"] = "urn:test:line:" + id
                };
            }
        };
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, pin));
        var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query);
        await Assert.That(result.Version.Profile).IsEqualTo(WotVersionProfile.Incremental);
        await Assert.That(result.Version.VersionId).IsEqualTo(selected);
        await Assert.That(result.Version.CompatibilityLine).IsEqualTo("urn:test:line:" + selected);
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.Second));
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/" + selected);
    }

    [Test]
    public async Task CloudEventsRequiresAnExplicitTdCollectionAndCapturedModelBeforeReads()
    {
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        var source = new Source(true);
        await Assert.That(async () =>
            await WotRegistryResolver.AcquireCloudEventSourceAsync(source, "/thingdescriptiongroups", query))
            .Throws<ArgumentException>();
        var modelSource = new Source();
        var wrongKind = await CloudEventFailure(modelSource);
        await Assert.That(wrongKind.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        source.Model = null;
        var missingModel = await CloudEventFailure(source);
        await Assert.That(missingModel.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Count + modelSource.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CloudEventsDirectoryAcquisitionRetainsAuthoredBytesAfterSourceDisposal()
    {
        var tree = CreateDirectoryTree(description: true, defaultVersionId: "1.0.0");
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity));
        var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(mapping, "/gs/tenant/models", query);
        await mapping.DisposeAsync();
        await Assert.That(result.Kind).IsEqualTo(WotReferenceTargetKind.ThingDescription);
        await Assert.That(result.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.First));
        using var retained = result.Document.OpenRead();
        await Assert.That("sha256:" + Convert.ToHexString(SHA256.HashData(retained)).ToLowerInvariant()).IsEqualTo(Digest(Source.First));
    }

    private static async Task<FederationException> CloudEventFailure(Source source, FederationReadBudget? budget = null) =>
        await Assert.That(async () => await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
            WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity)), budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an explicit CloudEvents source failure.");

    private static readonly byte[] FragmentBytes = Encoding.UTF8.GetBytes("""
        {"id":"urn:test:device:v1","version":{"model":"2.0.0"},
        "properties":{"a/b":{"~name":42},"":null,"~1":true,"%2F":"once","a+b":"plus",
        "\u00e9":"unicode","#":"hash","01":"object-key","a b":"space","-":"dash"},
        "items":[{"x":1},false,null],"empty":[]}
        """);

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task FragmentDecodeReservesWorkForTheCompleteEncodedInput(int delta)
    {
        const string fragment = "#/%C3%A9~1x";
        var requiredWork = (long)fragment.Length - 1;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    WotRegistryResolver.DecodeFragment(fragment, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded fragment decoding.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(0L);
        }
        else
        {
            var pointer = WotRegistryResolver.DecodeFragment(fragment, budget, CancellationToken.None);
            await Assert.That(pointer).IsEqualTo("/\u00e9~1x");
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task FragmentDecodeObservesCancellationBeforeReservingWork()
    {
        var budget = new FederationReadBudget();

        await Assert.That(() =>
                WotRegistryResolver.DecodeFragment("#/" + new string('x', 2048), budget, new CancellationToken(true)))
            .Throws<OperationCanceledException>();

        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("#/properties/a~1b/~0name", "42")]
    [Arguments("#%2Fproperties%2Fa~1b%2F~0name", "42")]
    [Arguments("#/properties/", "null")]
    [Arguments("#/properties/~01", "true")]
    [Arguments("#/properties/%252F", "\"once\"")]
    [Arguments("#/properties/a+b", "\"plus\"")]
    [Arguments("#/properties/%C3%A9", "\"unicode\"")]
    [Arguments("#/properties/%23", "\"hash\"")]
    [Arguments("#/properties/01", "\"object-key\"")]
    [Arguments("#/properties/a%20b", "\"space\"")]
    [Arguments("#/properties/-", "\"dash\"")]
    [Arguments("#/items/0/x", "1")]
    [Arguments("#/items/1", "false")]
    [Arguments("#/items/2", "null")]
    [Arguments("#/empty", "[]")]
    public async Task FragmentsDecodeOnceAndSelectExactJsonValuesWithoutChangingProvenance(string fragment, string expected)
    {
        var source = new Source { SecondBytes = FragmentBytes };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        var result = await WotRegistryResolver.SelectFragmentAsync(selected, fragment);
        await Assert.That(result.Value.GetRawText()).IsEqualTo(expected);
        await Assert.That(ReferenceEquals(result.ContainingDocument, selected)).IsTrue();
        await Assert.That(result.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(FragmentBytes));
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(result.ContainingDocument.Version.Origin).IsEqualTo(source.Context.Source);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    public async Task RootAndNestedFragmentsRemainOwnedAfterNativeSourceDisposal()
    {
        var tree = CreateDirectoryTree(FragmentBytes);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var request = new WotVersionResolutionRequest(Source.Identity,
            WotReferenceTargetKind.ThingModel, WotReferenceOperator.ThingModel);
        var selected = await WotRegistryResolver.ResolveAsync(mapping, "/gs/tenant/models", request);
        await mapping.DisposeAsync();
        var reads = tree.Reads.Count;
        var root = await WotRegistryResolver.SelectFragmentAsync(selected, "#");
        var nested = await WotRegistryResolver.SelectFragmentAsync(selected, "#/items/0");
        await Assert.That(root.Value.GetProperty("id").GetString()).IsEqualTo(Source.Identity);
        await Assert.That(nested.Value.GetProperty("x").GetInt32()).IsEqualTo(1);
        await Assert.That(ReferenceEquals(root.ContainingDocument, nested.ContainingDocument)).IsTrue();
        await Assert.That(tree.Reads.Count).IsEqualTo(reads);
        using var content = selected.Document.OpenRead();
        await Assert.That("sha256:" + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant())
            .IsEqualTo(nested.ContainingDocument.Version.ContentDigest);
    }

    [Test]
    [Arguments("")]
    [Arguments("/properties")]
    [Arguments("#anchor")]
    [Arguments("##/properties")]
    [Arguments("#/%")]
    [Arguments("#/%0")]
    [Arguments("#/%GG")]
    [Arguments("#/% A")]
    [Arguments("#/%C3%28")]
    [Arguments("#/%C0%AF")]
    [Arguments("#/%ED%A0%80")]
    [Arguments("#/%FF")]
    [Arguments("#/raw space")]
    [Arguments("#/\u00e9")]
    [Arguments("#/a\\b")]
    [Arguments("#/a\nb")]
    [Arguments("#/a~")]
    [Arguments("#/a~2")]
    [Arguments("#/a%7E2")]
    public async Task InvalidFragmentSyntaxFailsBeforeParsingTheAcquiredDocument(string fragment)
    {
        var source = new Source { SecondBytes = [] };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.SelectFragmentAsync(selected, fragment)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected invalid fragment syntax.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid-fragment");
    }

    [Test]
    [Arguments("#/absent")]
    [Arguments("#/Properties")]
    [Arguments("#/items/-")]
    [Arguments("#/items/01")]
    [Arguments("#/items/+1")]
    [Arguments("#/items/-1")]
    [Arguments("#/items/3")]
    [Arguments("#/items/2147483648")]
    [Arguments("#/items/%D9%A1")]
    [Arguments("#/items/1/x")]
    [Arguments("#/items/2/x")]
    [Arguments("#/empty/0")]
    public async Task MissingFragmentTargetsCannotFallbackOrChangeTheSelectedVersion(string fragment)
    {
        var source = new Source { SecondBytes = FragmentBytes };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.SelectFragmentAsync(selected, fragment)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected an unresolved fragment.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid-fragment");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(selected.Version.VersionId).IsEqualTo("2.0.0");
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task FragmentResultsAreBoundedByTheirOwnOutputAndCumulativeParsingWork(int bound)
    {
        var source = new Source { SecondBytes = FragmentBytes };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var baseline = new FederationReadBudget();
        var first = await WotRegistryResolver.SelectFragmentAsync(selected, "#/items/0/x", baseline);
        await Assert.That(first.Value.GetInt32()).IsEqualTo(1);
        await Assert.That(baseline.Requests).IsEqualTo(0L);
        await Assert.That(baseline.ObjectsRead).IsEqualTo(1L);
        await Assert.That(baseline.BytesRead).IsEqualTo((long)"#/items/0/x".Length);
        for (var delta = -1; delta <= 1; delta++)
        {
            var limits = bound switch
            {
                0 => new FederationReadLimits(maxWork: baseline.Work + delta),
                1 => new FederationReadLimits(maxDepth: 3 + delta),
                _ => new FederationReadLimits(maxTotalBytes: baseline.BytesRead + delta)
            };
            if (delta < 0)
            {
                var failure = await Assert.That(async () => await WotRegistryResolver.SelectFragmentAsync(
                    selected, "#/items/0/x", new(limits))).Throws<FederationException>()
                    ?? throw new InvalidOperationException("Expected an exhausted fragment budget.");
                await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            }
            else
            {
                var result = await WotRegistryResolver.SelectFragmentAsync(selected, "#/items/0/x", new(limits));
                await Assert.That(result.Value.GetInt32()).IsEqualTo(1);
            }
        }
        var tinyOutput = await WotRegistryResolver.SelectFragmentAsync(selected, "#/items/0/x",
            new(new(maxResultBytes: 1)));
        await Assert.That(tinyOutput.Value.GetRawText()).IsEqualTo("1");
        var tooLarge = await Assert.That(async () => await WotRegistryResolver.SelectFragmentAsync(
            selected, "#/items/0", new(new(maxResultBytes: 1)))).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a fragment result limit.");
        await Assert.That(tooLarge.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task FragmentOutputLimitsApplyToExactEncodedSelectedValueBytes(int delta)
    {
        var source = new Source { SecondBytes = FragmentBytes };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        const string fragment = "#/properties/a%20b";
        const string expected = "\"space\"";
        var budget = new FederationReadBudget(new(maxResultBytes: Encoding.UTF8.GetByteCount(expected) + delta));
        if (delta < 0)
        {
            var failure = await Assert.That(async () =>
                await WotRegistryResolver.SelectFragmentAsync(selected, fragment, budget)).Throws<FederationException>()
                ?? throw new InvalidOperationException("Expected an output-byte boundary failure.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var result = await WotRegistryResolver.SelectFragmentAsync(selected, fragment, budget);
            await Assert.That(result.Value.GetRawText()).IsEqualTo(expected);
            await Assert.That(result.ContainingDocument.Document.Length).IsGreaterThan((long)expected.Length);
        }
    }

    [Test]
    public async Task FragmentInputAndDocumentLimitsCannotBeBypassedByASmallSelectedValue()
    {
        var source = new Source { SecondBytes = FragmentBytes };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var documentFailure = await Assert.That(async () => await WotRegistryResolver.SelectFragmentAsync(
            selected, "#/items/0/x", new(new(maxObjectBytes: FragmentBytes.Length - 1))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected the input-document limit.");
        await Assert.That(documentFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var oversizedFragment = "#" + new string('/', FragmentBytes.Length);
        var inputBudget = new FederationReadBudget(new(maxObjectBytes: FragmentBytes.Length));
        var inputFailure = await Assert.That(async () =>
            await WotRegistryResolver.SelectFragmentAsync(selected, oversizedFragment, inputBudget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected the input-fragment limit.");
        await Assert.That(inputFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(inputBudget.BytesRead).IsEqualTo(0L);
    }

    [Test]
    [Arguments("{")]
    [Arguments("""{"id":"urn:wrong","value":1}""")]
    [Arguments("""{"id":"urn:test:device:v1","value":1,"value":2}""")]
    public async Task FragmentSelectionValidatesTheCompleteDocumentBeforeReturningAMatch(string json)
    {
        var source = new Source { SecondBytes = Encoding.UTF8.GetBytes(json) };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var failure = await Assert.That(async () => await WotRegistryResolver.SelectFragmentAsync(selected, "#/value"))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid retained JSON.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task FragmentCancellationAndRepeatedWorkDoNotReopenTheSource()
    {
        var source = new Source { SecondBytes = FragmentBytes };
        var selected = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var baseline = new FederationReadBudget();
        await WotRegistryResolver.SelectFragmentAsync(selected, "#/items/0/x", baseline);
        var shared = new FederationReadBudget(new(maxWork: baseline.Work));
        await WotRegistryResolver.SelectFragmentAsync(selected, "#/items/0/x", shared);
        var reads = source.Reads.Count;
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.SelectFragmentAsync(selected, "#/items/0/x", shared))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var cancelledBudget = new FederationReadBudget();
        await Assert.That(async () => await WotRegistryResolver.SelectFragmentAsync(selected, "#",
            cancelledBudget, new CancellationToken(true))).Throws<OperationCanceledException>();
        await Assert.That(cancelledBudget.Work).IsEqualTo(0L);
        await Assert.That(cancelledBudget.BytesRead).IsEqualTo(0L);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    public async Task LocalRevisionSurvivesNativeSourceDisposalWithoutReopeningOrRechargingBytes()
    {
        var bytes = LocalBytes("""{"model":"2.0.0"}""");
        var tree = CreateDirectoryTree(bytes);
        var budget = new FederationReadBudget(new(maxSources: 1));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        var request = new WotVersionResolutionRequest(Source.Identity,
            WotReferenceTargetKind.ThingModel, WotReferenceOperator.ThingModel);
        var containing = await WotRegistryResolver.ResolveAsync(mapping, "/gs/tenant/models", request, budget);
        await mapping.DisposeAsync();
        var bytesBefore = budget.BytesRead;
        var requestsBefore = budget.Requests;
        var objectsBefore = budget.ObjectsRead;
        var workBefore = budget.Work;
        var readsBefore = tree.Reads.Count;
        var local = await WotRegistryResolver.ResolveLocalAsync(containing,
            request with { IsDocumentLocal = true, MinimumVersion = "1.0.0" }, budget);

        await Assert.That(ReferenceEquals(local, containing)).IsTrue();
        await Assert.That(local.Kind).IsEqualTo(WotReferenceTargetKind.ThingModel);
        await Assert.That(local.Version.ContentDigest).IsEqualTo(Digest(bytes));
        await Assert.That(budget.BytesRead).IsEqualTo(bytesBefore);
        await Assert.That(budget.Requests).IsEqualTo(requestsBefore);
        await Assert.That(budget.ObjectsRead).IsEqualTo(objectsBefore);
        await Assert.That(budget.Work).IsEqualTo(workBefore + LocalModelWork);
        await Assert.That(tree.Reads.Count).IsEqualTo(readsBefore);
    }

    [Test]
    public async Task LocalReferenceResolutionAppliesBaseLocalityFloorAndFragmentWithoutAnotherRead()
    {
        var bytes = Encoding.UTF8.GetBytes(
            """{"version":{"model":"2.0.0"},"properties":{"status":{"type":"string"}}}""");
        var source = new Source { SecondBytes = bytes };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "2.0.0" });
        var request = source.Request with
        {
            MinimumVersion = "2.0.0",
            MinimumVersionKind = WotMinimumVersionKind.ThingModel
        };
        var reads = source.Reads.Count;
        var budget = new FederationReadBudget();

        var result = await WotRegistryResolver.ResolveLocalReferenceAsync(containing,
            "#/properties/status", new Uri("https://example.test/models/model.json"),
            new Uri("https://example.test/models/model.json"), request, budget);

        await Assert.That(result.Value.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(result.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(bytes));
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(budget.Requests).IsEqualTo(0);
    }

    [Test]
    public async Task JsonLdReferenceResolutionUsesTheCapturedDocumentAndContextSet()
    {
        var bytes = Encoding.UTF8.GetBytes(
            """{"ref":"#/properties/status","properties":{"status":{"type":"string"}}}""");
        var source = new Source { FirstBytes = bytes, SecondBytes = bytes };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "1.0.0" });
        var documentUri = new Uri("https://example.test/models/model.json");
        var reads = source.Reads.Count;

        var result = await WotRegistryResolver.ResolveReferenceAsync(source, source.Collection, containing,
            "", "ref", "#/properties/status", documentUri,
            new Dictionary<Uri, FederationDocument>(), source.Request);

        await Assert.That(result.Value.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OnlyTdReferencesMayOmitTheFragment(bool description)
    {
        var bytes = Encoding.UTF8.GetBytes("""{"properties":{"status":{"type":"string"}}}""");
        var source = new Source(description) { FirstBytes = bytes };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "1.0.0" });
        var documentUri = new Uri("https://example.test/models/model.json");

        if (!description)
        {
            var invalid = await Assert.That(async () => await WotRegistryResolver.ResolveLocalReferenceAsync(containing,
                "", documentUri, documentUri, source.Request)).Throws<RegistryException>();
            await Assert.That(invalid!.Diagnostic.Code).IsEqualTo("invalid-fragment");
            return;
        }
        var result = await WotRegistryResolver.ResolveLocalReferenceAsync(containing,
            "", documentUri, documentUri, source.Request);

        await Assert.That(result.Value.GetProperty("properties").GetProperty("status")
            .GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("1.0.0");
    }

    [Test]
    public async Task LocalReferenceResolverRejectsExternalTargetsBeforeSourceReads()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;

        await Assert.That(async () => await WotRegistryResolver.ResolveLocalReferenceAsync(containing,
            "other.json#/properties/status", new Uri("https://example.test/models/model.json"),
            new Uri("https://example.test/models/model.json"), source.Request))
            .Throws<ArgumentException>();

        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    public async Task ExternalReferenceResolutionSelectsWotIdAndAppliesFragmentUnderOneBudget()
    {
        var bytes = Encoding.UTF8.GetBytes("""{"properties":{"status":{"type":"string"}}}""");
        var source = new Source { FirstBytes = bytes, SecondBytes = bytes };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        var budget = new FederationReadBudget();

        var result = await WotRegistryResolver.ResolveReferenceAsync(source, source.Collection, containing,
            "urn:test:device:v1#/properties/status", new Uri("https://example.test/models/consumer.json"),
            new Uri("https://example.test/models/consumer.json"), source.Request, budget);

        await Assert.That(result.Value.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(result.ContainingDocument.Version.WotId).IsEqualTo(Source.Identity);
        await Assert.That(result.ContainingDocument.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(source.Reads.Skip(reads).Any(read =>
            read.Target.StartsWith(source.Collection + "/successor", StringComparison.Ordinal))).IsFalse();
        await Assert.That(result.ContainingDocument.Version.ContentDigest).IsEqualTo(Digest(bytes));
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(2);
        await Assert.That(source.Reads.Count).IsGreaterThan(reads);
        await Assert.That(budget.Requests).IsGreaterThan(0);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DocumentUrlAloneCannotStartAWotIdSearch(bool expanded, bool replay)
    {
        const string reference = "https://example.test/model/versions/one#/revision";
        var source = new Source { SecondBytes = Encoding.UTF8.GetBytes($$"""{"ref":"{{reference}}"}""") };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source(groupXid: "/thingmodelgroups/other");
        var uri = new Uri("https://example.test/consumer.json");
        var request = target.Request with { VersionIdPin = replay ? "2.0.0" : null };
        var error = await Assert.That(async () =>
        {
            if (expanded)
            {
                await WotRegistryResolver.ResolveReferenceAsync(target, target.Collection, containing, "", "ref",
                    reference, uri, new Dictionary<Uri, FederationDocument>(), request);
            }
            else
            {
                await WotRegistryResolver.ResolveReferenceAsync(target, target.Collection, containing, reference,
                    uri, uri, request);
            }
        }).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("not-found");
        await Assert.That(target.Reads.Count).IsZero();
    }

    [Test]
    [Arguments("http://[fe80::1%251]/api/model.json", true)]
    [Arguments("http://[fe80::1%252]/api/model.json", false)]
    [Arguments("http://[fe80::1]/api/model.json", false)]
    public async Task DirectWotIdLookupDoesNotDropIpv6Scope(string targetUri, bool matches)
    {
        const string scopedWotId = "http://[fe80::1%251]/api/model.json";
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source(groupXid: "/thingmodelgroups/other")
        { Context = new("test", "urn:test:other") };
        target.Change = (request, metadata) =>
        {
            if (request.Target == target.Resource + "/versions")
            {
                foreach (var version in metadata["entities"]!.AsObject())
                {
                    version.Value!["wotid"] = scopedWotId;
                }
            }
            else if (request.Target.StartsWith(target.Resource + "/versions/", StringComparison.Ordinal))
            {
                metadata["entity"]!["wotid"] = scopedWotId;
            }
        };
        var containingUri = new Uri("https://example.test/consumer.json");
        var budget = new FederationReadBudget();

        if (matches)
        {
            var result = await WotRegistryResolver.ResolveReferenceAsync(target, target.Collection, containing,
                targetUri + "#/revision", containingUri, containingUri, target.Request with { TargetWotId = scopedWotId }, budget);
            await Assert.That(result.ContainingDocument.Version.WotId).IsEqualTo(scopedWotId);
            await Assert.That(result.Value.GetInt32()).IsEqualTo(2);
            await Assert.That(target.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        }
        else
        {
            var failure = await Assert.That(async () =>
                    await WotRegistryResolver.ResolveReferenceAsync(target, target.Collection, containing,
                        targetUri + "#/revision", containingUri, containingUri, target.Request with { TargetWotId = scopedWotId }, budget))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a scoped wotid miss.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("not-found");
            await Assert.That(target.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        }
    }

    [Test]
    public async Task JsonLdScopedBaseCannotSelectAnUnscopedWotId()
    {
        var source = new Source
        {
            SecondBytes = Encoding.UTF8.GetBytes("""
                {"@context":{"@base":"http://[fe80::1%251]/api/model.json"},"ref":"#/revision"}
                """)
        };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source(groupXid: "/thingmodelgroups/other")
        { Context = new("test", "urn:test:other") };
        target.Change = (request, metadata) =>
        {
            if (request.Target == target.Resource + "/versions")
            {
                foreach (var version in metadata["entities"]!.AsObject())
                {
                    version.Value!["wotid"] = "http://[fe80::1]/api/model.json";
                }
            }
            else if (request.Target.StartsWith(target.Resource + "/versions/", StringComparison.Ordinal))
            {
                metadata["entity"]!["wotid"] = "http://[fe80::1]/api/model.json";
            }
        };

        var failure = await Assert.That(async () =>
                await WotRegistryResolver.ResolveReferenceAsync(target, target.Collection, containing,
                    "", "ref", "#/revision", new Uri("https://example.test/consumer.json"),
                    new Dictionary<Uri, FederationDocument>(), target.Request))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected scoped JSON-LD base rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(target.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedExactVersionUriPinsTheMappedResourceAndAppliesFragment()
    {
        var bytes = """
            {"@context":{"ref":"https://www.w3.org/2019/wot/tm#ref","floor":"https://www.w3.org/2019/wot/tm#minVersion",
                         "import":"urn:example:import"},
             "import":{"ref":"https://example.test/models/model-2.json#/properties/status","floor":"99.0.0"},
             "properties":{"status":{"type":"string"}}}
            """u8.ToArray();
        var source = new Source { FirstBytes = bytes, SecondBytes = bytes };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                metadata["entity"]!.AsObject().Remove("defaultversionid");
                metadata["entity"]!.AsObject().Remove("defaultversionsticky");
            }
        };
        var mapped = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant",
            source.Collection, source.Resource, "thingmodel", Source.Identity, "2.0.0");
        var uri = new Uri("https://example.test/models/model-2.json");
        var identities = new WotCapturedUriIdentityIndex(
        [
            new WotCapturedUriIdentity(uri, WotCapturedUriIdentityKind.DocumentView, mapped),
            new WotCapturedUriIdentity(uri, WotCapturedUriIdentityKind.DocumentBase, mapped)
        ]);

        var result = await WotRegistryResolver.ResolveCapturedReferenceAsync(containing,
            "https://example.test/models/model-2.json#/properties/status",
            new Uri("https://example.test/models/consumer.json"),
            new Uri("https://example.test/models/consumer.json"), identities, source.Request);

        await Assert.That(result.Value.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(result.ContainingDocument.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(source.Reads.Last().Target).IsEqualTo(source.Resource + "/versions/2.0.0");

        var consumerUri = new Uri("https://example.test/models/consumer.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var inventory = await WotJsonLdBaseResolver.DiscoverCapturedReferenceInventoryAsync(containing.Document,
            consumerUri, containing.Kind, contexts, identities);
        var dependency = inventory.Dependencies.Single();
        await Assert.That(dependency.Target.VersionId).IsEqualTo("2.0.0");
        var expanded = await WotRegistryResolver.ResolveCapturedDependencyAsync(containing, dependency.Reference,
            consumerUri, contexts, identities);
        await Assert.That(expanded.ContainingDocument.Version.ContentDigest).IsEqualTo(result.ContainingDocument.Version.ContentDigest);
        await Assert.That(expanded.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(expanded.Value.GetProperty("type").GetString()).IsEqualTo("string");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapturedAliasIdentityDoesNotFallBackToAnotherResource(bool secondHop)
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var alias = source.Collection + "/alias";
        var target = source.Collection + "/target";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = alias };
            }
            if (request.Target == alias + "/meta") { metadata["entity"]!["xref"] = target; }
            if (request.Target == target + "/meta")
            {
                if (!secondHop) { throw new FederationException(FederationErrorCode.NotFound, "Missing alias target."); }
                metadata["entity"]!["xref"] = source.Resource;
            }
        };
        var uri = new Uri("https://example.test/models/alias");
        var mapped = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant",
            source.Collection, alias, "thingmodel", Source.Identity);
        var identities = new WotCapturedUriIdentityIndex(
        [
            new WotCapturedUriIdentity(uri, WotCapturedUriIdentityKind.DocumentView, mapped)
        ]);
        var firstRead = source.Reads.Count;
        var containingUri = new Uri("https://example.test/models/containing");
        var failure = await Assert.That(async () =>
                await WotRegistryResolver.ResolveCapturedReferenceAsync(containing, uri.AbsoluteUri,
                    containingUri, containingUri, identities, source.Request))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected the pinned alias to remain unavailable.");

        await Assert.That(failure.Code).IsEqualTo(secondHop
            ? FederationErrorCode.UnsupportedOperation : FederationErrorCode.NotFound);
        await Assert.That(source.Reads.Skip(firstRead).Any(read => read.Target == source.Resource + "/meta")).IsFalse();
        await Assert.That(source.Reads.Skip(firstRead).Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task CapturedIdentityResolvesAcrossAnAuthorizedRegistryAndGroup()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var targetSource = new Source(groupXid: "/thingmodelgroups/other")
        {
            Context = new("test", "urn:test:other")
        };
        var mapped = new WotCapturedResourceIdentity(targetSource, "/thingmodelgroups/other",
            targetSource.Collection, targetSource.Resource, "thingmodel", Source.Identity, "2.0.0");
        var uri = new Uri("https://example.test/other/model.json");
        var identities = new WotCapturedUriIdentityIndex(
        [
            new WotCapturedUriIdentity(uri, WotCapturedUriIdentityKind.DocumentView, mapped)
        ]);

        var result = await WotRegistryResolver.ResolveCapturedReferenceAsync(containing,
            "https://example.test/other/model.json", new Uri("https://example.test/models/consumer.json"),
            new Uri("https://example.test/models/consumer.json"), identities, source.Request);

        await Assert.That(result.ContainingDocument.ResourceXid).IsEqualTo(targetSource.Resource);
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(result.ContainingDocument.Version.Origin).IsEqualTo("urn:test:other");
        await Assert.That(targetSource.Reads.Last().Target).IsEqualTo(targetSource.Resource + "/versions/2.0.0");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    public async Task CapturedResourceUriUsesTheMappedViewsDefaultVersion()
    {
        var source = new Source { FirstBytes = Source.Second, SecondBytes = Source.Second };
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                metadata["entity"]!["defaultversionid"] = "2.0.0";
            }
        };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var mapped = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant",
            source.Collection, source.Resource, "thingmodel", Source.Identity);
        var identities = new WotCapturedUriIdentityIndex(
        [
            new WotCapturedUriIdentity(new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId, mapped)
        ]);

        var result = await WotRegistryResolver.ResolveCapturedReferenceAsync(containing,
            Source.Identity + "#/revision", new Uri("https://example.test/models/consumer.json"),
            new Uri("https://example.test/models/consumer.json"), identities, source.Request);

        await Assert.That(result.Value.GetInt32()).IsEqualTo(2);
        await Assert.That(result.ContainingDocument.Version.VersionId).IsEqualTo("2.0.0");
    }

    [Test]
    public async Task CapturedUriIdentityMustBeUniqueBeforeAnyTargetAcquisition()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        var first = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant",
            source.Collection, source.Resource, "thingmodel", Source.Identity);
        var secondSource = new Source { Context = new("test", "urn:test:other") };
        var second = new WotCapturedResourceIdentity(secondSource, "/thingmodelgroups/tenant",
            secondSource.Collection, secondSource.Resource, "thingmodel", Source.Identity);
        var uri = new Uri(Source.Identity);
        var identities = new WotCapturedUriIdentityIndex(
        [
            new WotCapturedUriIdentity(uri, WotCapturedUriIdentityKind.WotId, first),
            new WotCapturedUriIdentity(uri, WotCapturedUriIdentityKind.WotId, second)
        ]);

        var failure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveCapturedReferenceAsync(containing, Source.Identity,
                new Uri("https://example.test/models/consumer.json"),
                new Uri("https://example.test/models/consumer.json"), identities, source.Request))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an ambiguous identity failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(secondSource.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedUriIndexDistinguishesIpv6ScopesAndUnscopedDocuments()
    {
        var first = new Source { Context = new("test", "urn:test:first") };
        var second = new Source(groupXid: "/thingmodelgroups/second")
        { Context = new("test", "urn:test:second") };
        var unscoped = new Source(groupXid: "/thingmodelgroups/unscoped")
        { Context = new("test", "urn:test:unscoped") };
        var entries = new[]
        {
            (Uri: "http://[fe80::1%251]/api/model.json", Source: first),
            (Uri: "http://[fe80::1%252]/api/model.json", Source: second),
            (Uri: "http://[fe80::1]/api/model.json", Source: unscoped)
        };
        var identities = entries.Select(entry => new WotCapturedUriIdentity(new Uri(entry.Uri),
            WotCapturedUriIdentityKind.DocumentView,
            new(entry.Source, entry.Source.Collection[..entry.Source.Collection.LastIndexOf('/')],
                entry.Source.Collection, entry.Source.Resource, "thingmodel", Source.Identity))).ToArray();
        var index = new WotCapturedUriIdentityIndex(identities);

        foreach (var entry in entries)
        {
            await Assert.That(ReferenceEquals(index.Resolve(new Uri(entry.Uri)).Source, entry.Source)).IsTrue();
        }
        var missing = await Assert.That(() => index.Resolve(new Uri("http://[fe80::1%253]/api/model.json")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a missing scoped identity.");
        await Assert.That(missing.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(first.Reads.Count + second.Reads.Count + unscoped.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("http://[fe80::1%251]/api/model.json", false, true)]
    [Arguments("http://[fe80::1%252]/api/model.json", false, false)]
    [Arguments("http://[fe80::1]/api/model.json", false, false)]
    [Arguments("http://[fe80::1%251]/api/model.json", true, false)]
    public async Task CapturedWotIdAssociationsRequireTheSameFragmentFreeScopedIdentity(
        string associationUri, bool storedFragment, bool matches)
    {
        var source = new Source();
        const string wotId = "http://[fe80::1%251]/api/model.json";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/versions/1.0.0")
            {
                metadata["entity"]!["wotid"] = storedFragment ? wotId + "#part" : wotId;
            }
        };
        var association = new WotCapturedUriAssociation(source, new Uri(associationUri),
            WotCapturedUriIdentityKind.WotId, source.Resource);

        if (matches)
        {
            var index = await WotCapturedUriIdentityIndex.CaptureAsync([association]);
            var target = index.Resolve(new Uri(associationUri));
            await Assert.That(ReferenceEquals(target.Source, source)).IsTrue();
            await Assert.That(target.WotId).IsEqualTo(wotId);
        }
        else
        {
            var failure = await Assert.That(async () =>
                    await WotCapturedUriIdentityIndex.CaptureAsync([association]))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a wotid association mismatch.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments("http://127.1/api/model.json")]
    [Arguments("http://2130706433/api/model.json")]
    [Arguments("http://0x7f000001/api/model.json")]
    [Arguments("http://0177.0.0.1/api/model.json")]
    public async Task CapturedIdentitiesRejectReinterpretedNumericHostsAtAdmissionAndLookup(string authored)
    {
        var source = new Source();
        var target = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant",
            source.Collection, source.Resource, "thingmodel", Source.Identity);
        var numeric = new Uri(authored);
        var admission = await Assert.That(() =>
                new WotCapturedUriIdentity(numeric, WotCapturedUriIdentityKind.DocumentView, target))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric identity rejection.");
        var association = await Assert.That(() =>
                new WotCapturedUriAssociation(source, numeric, WotCapturedUriIdentityKind.DocumentView, source.Resource))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric association rejection.");
        var index = new WotCapturedUriIdentityIndex(
        [
            new(new Uri("http://127.0.0.1/api/model.json"), WotCapturedUriIdentityKind.DocumentView, target)
        ]);
        var lookup = await Assert.That(() => index.Resolve(numeric))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric lookup rejection.");

        await Assert.That(admission.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(association.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(lookup.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedWotIdAssociationDoesNotEquateANumericRegisteredNameWithIpv4()
    {
        var source = new Source();
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/versions/1.0.0")
            {
                metadata["entity"]!["wotid"] = "http://127.1/api/model.json";
            }
        };
        var association = new WotCapturedUriAssociation(source, new Uri("http://127.0.0.1/api/model.json"),
            WotCapturedUriIdentityKind.WotId, source.Resource);

        var failure = await Assert.That(async () => await WotCapturedUriIdentityIndex.CaptureAsync([association]))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected stored wotid rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task CapturedIpv4IdentityLookupReservesWorkBeforeComparingTargets()
    {
        var source = new Source();
        var target = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant",
            source.Collection, source.Resource, "thingmodel", Source.Identity);
        var canonical = new Uri("http://127.0.0.1/api/model.json");
        var index = new WotCapturedUriIdentityIndex(
        [
            new(canonical, WotCapturedUriIdentityKind.DocumentView, target)
        ]);
        var required = 2L * canonical.OriginalString.Length + 2;
        var exact = new FederationReadBudget(new(maxWork: required));

        await Assert.That(ReferenceEquals(index.Resolve(canonical, exact), target)).IsTrue();
        await Assert.That(exact.Work).IsEqualTo((long)required);
        var adjacent = new FederationReadBudget(new(maxWork: required - 1));
        var adjacentFailure = await Assert.That(() => index.Resolve(canonical, adjacent))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected adjacent lookup work exhaustion.");
        await Assert.That(adjacentFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(adjacent.Work).IsEqualTo(required - 1);
        var below = new FederationReadBudget(new(maxWork: canonical.OriginalString.Length - 1));
        var failure = await Assert.That(() => index.Resolve(canonical, below))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected URI work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(below.Work).IsEqualTo(0L);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedReferenceDoesNotSelectCanonicalIpv4ForANumericRegisteredName()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source(groupXid: "/thingmodelgroups/other")
        { Context = new("test", "urn:test:other") };
        var mapped = new WotCapturedResourceIdentity(target, "/thingmodelgroups/other",
            target.Collection, target.Resource, "thingmodel", Source.Identity);
        var identities = new WotCapturedUriIdentityIndex(
        [
            new(new Uri("http://127.0.0.1/api/model.json"), WotCapturedUriIdentityKind.DocumentView, mapped)
        ]);
        var reads = source.Reads.Count;

        var failure = await Assert.That(async () =>
                await WotRegistryResolver.ResolveCapturedReferenceAsync(containing,
                    "http://127.1/api/model.json#/revision",
                    new Uri("http://example.test/consumer.json"), new Uri("http://example.test/consumer.json"),
                    identities, source.Request))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric reference rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(target.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NumericRegisteredNameReferenceCannotSelectTheContainingOrAnExternalIpv4Document(bool local)
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source(groupXid: "/thingmodelgroups/other")
        { Context = new("test", "urn:test:other") };
        var containingReads = source.Reads.Count;
        var containingUri = new Uri(local
            ? "http://127.0.0.1/api/model.json" : "http://example.test/consumer.json");
        var baseUri = new Uri("http://example.test/consumer.json");

        var failure = await Assert.That(async () =>
        {
            if (local)
            {
                await WotRegistryResolver.ResolveLocalReferenceAsync(containing,
                    "http://127.1/api/model.json#/revision", baseUri, containingUri, source.Request);
            }
            else
            {
                await WotRegistryResolver.ResolveReferenceAsync(target, target.Collection, containing,
                    "http://127.1/api/model.json#/revision", baseUri, containingUri, target.Request);
            }
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric reference rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Count).IsEqualTo(containingReads);
        await Assert.That(target.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedReferenceDoesNotTreatAnUnscopedContainingDocumentAsTheScopedTarget()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source(groupXid: "/thingmodelgroups/other")
        { Context = new("test", "urn:test:other") };
        var targetUri = new Uri("http://[fe80::1%251]/api/root.json");
        var mapped = new WotCapturedResourceIdentity(target, "/thingmodelgroups/other",
            target.Collection, target.Resource, "thingmodel", Source.Identity);
        var identities = new WotCapturedUriIdentityIndex(
            [new(targetUri, WotCapturedUriIdentityKind.DocumentView, mapped)]);
        var reads = source.Reads.Count;

        var result = await WotRegistryResolver.ResolveCapturedReferenceAsync(containing, "#/revision",
            targetUri, new Uri("http://[fe80::1]/api/root.json"), identities, source.Request);

        await Assert.That(result.Value.GetInt32()).IsEqualTo(2);
        await Assert.That(result.ContainingDocument.ResourceXid).IsEqualTo(target.Resource);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(target.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CapturedIdentityRejectsContextOwnerOrModelDriftBeforeAcquisition(int change)
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source();
        var index = new WotCapturedUriIdentityIndex([CapturedIdentity(target)]);
        if (change == 0) { target.Context = new("test", target.Context.Source, revision: "changed"); }
        if (change == 1) { target.Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement; }
        if (change == 2) { target.Model = LoadModel(); }
        var reads = source.Reads.Count;

        var failure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveCapturedReferenceAsync(containing, Source.Identity,
                new Uri("https://example.test/consumer.json"), new Uri("https://example.test/consumer.json"),
                index, source.Request)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected captured source drift rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(target.Reads.Count).IsEqualTo(0);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapturedIdentityCaptureChecksFinalEnumerationDriftAndCancellation(bool cancel)
    {
        var source = new Source();
        using var cancellation = new CancellationTokenSource();
        IEnumerable<WotCapturedUriIdentity> Identities()
        {
            yield return CapturedIdentity(source);
            if (cancel) { cancellation.Cancel(); }
            else { source.Model = LoadModel(); }
        }

        if (cancel)
        {
            await Assert.That(() => new WotCapturedUriIdentityIndex(Identities(),
                cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
        }
        else
        {
            var failure = await Assert.That(() => new WotCapturedUriIdentityIndex(Identities()))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected capture drift rejection.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DistinctSourceObjectsRequireEquivalentImmutableCapturesToCollapse(bool immutable)
    {
        var context = new NativeRegistryContext("test", "urn:test:authorized", "revision", immutable);
        var first = new Source { Context = context };
        var second = new Source { Context = context, Model = LoadModel() };
        var firstIdentity = CapturedIdentity(first);
        var budget = new FederationReadBudget(new(maxSources: immutable ? 1 : 2));
        var index = new WotCapturedUriIdentityIndex([firstIdentity, CapturedIdentity(second)], budget);

        if (immutable)
        {
            var selected = index.Resolve(new Uri(Source.Identity), budget);
            await Assert.That(ReferenceEquals(selected, firstIdentity.Target)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(() => index.Resolve(new Uri(Source.Identity), budget))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected distinct mutable captures.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        }
        await Assert.That(first.Reads.Count + second.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task SameLocatorCannotCollapseDifferentCapturedRevisionsRootsOrStoragePaths(int difference)
    {
        var first = new Source
        {
            Context = new("test", "urn:test:authorized", "revision", true, new string('a', 64))
        };
        var second = new Source
        {
            Context = difference switch
            {
                0 => new("test", "urn:test:authorized", "other", true, new string('a', 64)),
                1 => new("test", "urn:test:authorized", "revision", true, new string('b', 64)),
                _ => first.Context with { RootPath = "other" }
            }
        };
        var index = new WotCapturedUriIdentityIndex([CapturedIdentity(first), CapturedIdentity(second)]);

        var failure = await Assert.That(() => index.Resolve(new Uri(Source.Identity)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected distinct captured views.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(first.Reads.Count + second.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EquivalentImmutableSourceEvidenceCannotDisagreeAboutModelsOrOwnership(bool owner)
    {
        var context = new NativeRegistryContext("test", "urn:test:authorized", "revision", true);
        var first = new Source { Context = context };
        var second = new Source { Context = context };
        if (owner) { second.Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement; }
        else { second.Model = RegistryModel.Compile(RegistryJson.Parse("""{"groups":{}}""")); }
        var index = new WotCapturedUriIdentityIndex([CapturedIdentity(first), CapturedIdentity(second)]);

        var failure = await Assert.That(() => index.Resolve(new Uri(Source.Identity)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected inconsistent immutable evidence.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(first.Reads.Count + second.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DuplicateCapturedXidsCompareDecodedPathsButPreserveVersionCase()
    {
        var source = new Source();
        var first = CapturedIdentity(source, "v1");
        var escaped = new WotCapturedResourceIdentity(source, "/thingmodelgroups/t%65nant",
            "/thingmodelgroups/t%65nant/thingmodels", "/thingmodelgroups/t%65nant/thingmodels/ass%69gned",
            "thingmodel", Source.Identity, "v1");
        var index = new WotCapturedUriIdentityIndex(
        [
            first, new(new Uri(Source.Identity), WotCapturedUriIdentityKind.DocumentView, escaped)
        ]);
        await Assert.That(ReferenceEquals(index.Resolve(new Uri(Source.Identity)), first.Target)).IsTrue();

        var distinctVersion = new WotCapturedUriIdentityIndex([first, CapturedIdentity(source, "V1")]);
        var failure = await Assert.That(() => distinctVersion.Resolve(new Uri(Source.Identity)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected case-sensitive Version identities.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapturedXidIdentityDistinguishesGroupAndResourceCase(bool group)
    {
        var source = new Source();
        var first = CapturedIdentity(source, "v1");
        var groupXid = group ? "/thingmodelgroups/Tenant" : "/thingmodelgroups/tenant";
        var collection = groupXid + "/thingmodels";
        var resource = collection + (group ? "/assigned" : "/Assigned");
        var other = new WotCapturedResourceIdentity(source, groupXid, collection, resource,
            "thingmodel", Source.Identity, "v1");
        var index = new WotCapturedUriIdentityIndex(
        [
            first, new(new Uri(Source.Identity), WotCapturedUriIdentityKind.DocumentView, other)
        ]);

        var failure = await Assert.That(() => index.Resolve(new Uri(Source.Identity)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected distinct captured identities.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedIdentityEnumerationAndLookupShareInclusiveWorkBudgets()
    {
        var source = new Source();
        var identity = CapturedIdentity(source);
        var uriWork = 1L + identity.Uri.OriginalString.Length;
        var captureWork = 3L + 2L * (1 + Source.Identity.Length + uriWork);
        var captureBudget = new FederationReadBudget(new(maxWork: captureWork));
        var index = new WotCapturedUriIdentityIndex([identity, identity], captureBudget);
        await Assert.That(captureBudget.Work).IsEqualTo(captureWork);
        var captureFailure = await Assert.That(() => new WotCapturedUriIdentityIndex(
            Enumerable.Repeat(identity, int.MaxValue), new(new(maxWork: 2))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded enumeration.");
        await Assert.That(captureFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var lookupBudget = new FederationReadBudget(new(maxWork: 3 + uriWork));
        lookupBudget.ChargeWork();
        await Assert.That(ReferenceEquals(index.Resolve(identity.Uri, lookupBudget), identity.Target)).IsTrue();
        await Assert.That(lookupBudget.Work).IsEqualTo(3 + uriWork);
        var exhausted = new FederationReadBudget(new(maxWork: 2 + uriWork));
        exhausted.ChargeWork();
        var lookupFailure = await Assert.That(() => index.Resolve(identity.Uri, exhausted))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a shared traversal limit.");
        await Assert.That(lookupFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedExactDocumentLookupDoesNotScanUnrelatedBasesOrUseAnotherSource()
    {
        var source = new Source();
        var other = new Source();
        var first = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant", source.Collection,
            source.Resource, "thingmodel", Source.Identity, "1.0.0");
        var second = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant", source.Collection,
            source.Resource, "thingmodel", Source.Identity, "2.0.0");
        var unrelated = Enumerable.Range(0, 256).Select(index => new WotCapturedUriIdentity(
            new Uri("https://example.test/unrelated/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            WotCapturedUriIdentityKind.DocumentBase, first));
        var index = new WotCapturedUriIdentityIndex(unrelated.Append(
            new(new("https://example.test/selected"), WotCapturedUriIdentityKind.DocumentBase, second)));
        var xid = source.Resource + "/versions/2.0.0";
        var budget = new FederationReadBudget(new(maxWork: 1L + 8L * xid.Length));
        await Assert.That(index.GetExactDocumentVersion(source, xid, budget, CancellationToken.None)).IsEqualTo(second);
        var missing = await Assert.That(() =>
            index.GetExactDocumentVersion(other, xid, new FederationReadBudget(), CancellationToken.None))
            .Throws<FederationException>();
        await Assert.That(missing!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count + other.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedUriLookupDoesNotScanUnrelatedIdentities()
    {
        var source = new Source();
        var target = CapturedIdentity(source);
        var unrelated = Enumerable.Range(0, 256).Select(index => new WotCapturedUriIdentity(
            new Uri("https://example.test/unrelated/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            WotCapturedUriIdentityKind.DocumentView, target.Target));
        var index = new WotCapturedUriIdentityIndex(unrelated.Append(target));
        var lookupWork = 2L + target.Uri.OriginalString.Length;
        var budget = new FederationReadBudget(new(maxWork: lookupWork));
        await Assert.That(index.Resolve(target.Uri, budget)).IsEqualTo(target.Target);
        await Assert.That(budget.Work).IsEqualTo(lookupWork);
        var absent = new Uri("https://example.test/absent");
        var missing = await Assert.That(() => index.Resolve(absent,
            new(new(maxWork: 1L + absent.OriginalString.Length)))).Throws<FederationException>();
        await Assert.That(missing!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CapturedIdentityModelEquivalenceHonorsWorkByteAndDepthBudgets(int limit)
    {
        var context = new NativeRegistryContext("test", "urn:test:authorized", "revision", true);
        var first = new Source { Context = context };
        var second = new Source { Context = context, Model = LoadModel() };
        var index = new WotCapturedUriIdentityIndex([CapturedIdentity(first), CapturedIdentity(second)]);
        var budget = new FederationReadBudget(limit switch
        {
            0 => new(maxWork: 3L + Source.Identity.Length),
            1 => new(maxObjectBytes: 1),
            _ => new(maxJsonDepth: 1)
        });

        var failure = await Assert.That(() => index.Resolve(new Uri(Source.Identity), budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded model comparison.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(first.Reads.Count + second.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedReferenceLookupConsumesTheResolversSharedWorkBudgetBeforeAcquisition()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source();
        var identity = CapturedIdentity(target);
        var index = new WotCapturedUriIdentityIndex([identity, identity]);
        var reads = source.Reads.Count;
        var budget = new FederationReadBudget(new(maxWork: 2));
        budget.ChargeWork();

        var failure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveCapturedReferenceAsync(containing, Source.Identity,
                new Uri("https://example.test/consumer.json"), new Uri("https://example.test/consumer.json"),
                index, source.Request, budget)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected shared lookup budget exhaustion.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(target.Reads.Count).IsEqualTo(0);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(budget.Requests).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedIdentitySourceLimitsApplyDuringCaptureAndLookup()
    {
        var source = new Source();
        var identity = CapturedIdentity(source);
        var captureFailure = await Assert.That(() => new WotCapturedUriIdentityIndex(
            [identity, CapturedIdentity(new Source())], new(new(maxSources: 1))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a capture source limit.");
        await Assert.That(captureFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var index = new WotCapturedUriIdentityIndex([identity]);
        var budget = new FederationReadBudget(new(maxSources: 1));
        await Assert.That(ReferenceEquals(index.Resolve(identity.Uri, budget), identity.Target)).IsTrue();
        var lookupFailure = await Assert.That(() => index.Resolve(identity.Uri, budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative source accounting.");
        await Assert.That(lookupFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedIdentityCancellationIsPerOperationRatherThanRetainedByTheIndex()
    {
        var source = new Source();
        var identity = CapturedIdentity(source);
        using var cancellation = new CancellationTokenSource();
        var index = new WotCapturedUriIdentityIndex([identity], cancellationToken: cancellation.Token);
        cancellation.Cancel();
        await Assert.That(() => index.Resolve(identity.Uri, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(() => new WotCapturedUriIdentityIndex([], cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(ReferenceEquals(index.Resolve(identity.Uri), identity.Target)).IsTrue();
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedIdentityOwnsItsAssociationListAndRejectsNullEntries()
    {
        var source = new Source();
        var identity = CapturedIdentity(source);
        var associations = new List<WotCapturedUriIdentity> { identity };
        var index = new WotCapturedUriIdentityIndex(associations);
        associations.Clear();
        associations.Add(CapturedIdentity(new Source()));
        await Assert.That(ReferenceEquals(index.Resolve(identity.Uri), identity.Target)).IsTrue();
        await Assert.That(() => new WotCapturedUriIdentityIndex([null!])).Throws<ArgumentException>();
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CapturedReferenceRejectsSourceDriftDuringAcquisitionWithoutFallback()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source();
        var index = new WotCapturedUriIdentityIndex([CapturedIdentity(target)]);
        target.AfterRead = () => target.Context = new("test", "urn:test:changed");
        var reads = source.Reads.Count;

        var failure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveCapturedReferenceAsync(containing, Source.Identity,
                new Uri("https://example.test/consumer.json"), new Uri("https://example.test/consumer.json"),
                index, source.Request)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected captured source drift during acquisition.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(target.Reads.Count).IsEqualTo(1);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    public async Task CapturedLocalReferenceBypassesADriftedExternalIdentityIndex()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var target = new Source();
        var index = new WotCapturedUriIdentityIndex([CapturedIdentity(target)]);
        target.Model = LoadModel();
        var reads = source.Reads.Count;
        var documentUri = new Uri("https://example.test/consumer.json");
        var budget = new FederationReadBudget(new(maxSources: 1));
        budget.ChargeSource();

        var result = await WotRegistryResolver.ResolveCapturedReferenceAsync(containing, "#/revision",
            documentUri, documentUri, index, source.Request, budget);

        await Assert.That(result.Value.GetInt32()).IsEqualTo(2);
        await Assert.That(ReferenceEquals(result.ContainingDocument, containing)).IsTrue();
        await Assert.That(target.Reads.Count).IsEqualTo(0);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    private static WotCapturedUriIdentity CapturedIdentity(Source source, string? versionId = null) =>
        new(new Uri(Source.Identity), WotCapturedUriIdentityKind.WotId,
            new(source, "/thingmodelgroups/tenant", source.Collection, source.Resource,
                "thingmodel", Source.Identity, versionId));

    [Test]
    public async Task MissingCapturedUriIdentityDoesNotReadAnotherRegistryView()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        var identities = new WotCapturedUriIdentityIndex([]);

        var failure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveCapturedReferenceAsync(containing,
                "https://example.test/models/not-captured.json",
                new Uri("https://example.test/models/consumer.json"),
                new Uri("https://example.test/models/consumer.json"), identities, source.Request))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an uncaptured identity failure.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    public async Task CapturedIdentityMustMatchTheRequestedResourceKindAndExactVersionPin()
    {
        var source = new Source();
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var reads = source.Reads.Count;
        var uri = new Uri("https://example.test/models/model-2.json");
        var wrongKind = new WotCapturedResourceIdentity(source, "/thingdescriptiongroups/tenant",
            "/thingdescriptiongroups/tenant/thingdescriptions",
            "/thingdescriptiongroups/tenant/thingdescriptions/assigned", "thingdescription",
            Source.Identity, "2.0.0");
        var wrongKindIndex = new WotCapturedUriIdentityIndex(
        [
            new WotCapturedUriIdentity(uri, WotCapturedUriIdentityKind.DocumentView, wrongKind)
        ]);
        var kindFailure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveCapturedReferenceAsync(containing,
                "https://example.test/models/model-2.json",
                new Uri("https://example.test/models/consumer.json"),
                new Uri("https://example.test/models/consumer.json"), wrongKindIndex, source.Request))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a kind mismatch.");

        await Assert.That(kindFailure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var mapped = new WotCapturedResourceIdentity(source, "/thingmodelgroups/tenant",
            source.Collection, source.Resource, "thingmodel", Source.Identity, "2.0.0");
        var exactVersionIndex = new WotCapturedUriIdentityIndex(
        [
            new WotCapturedUriIdentity(uri, WotCapturedUriIdentityKind.DocumentView, mapped)
        ]);
        var pinFailure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveCapturedReferenceAsync(containing,
                "https://example.test/models/model-2.json",
                new Uri("https://example.test/models/consumer.json"),
                new Uri("https://example.test/models/consumer.json"), exactVersionIndex,
                source.Request with { VersionIdPin = "1.0.0" }))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a conflicting Version pin.");

        await Assert.That(pinFailure.Diagnostic.Code).IsEqualTo("invalid-pin");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments(false, "2.0.0", null)]
    [Arguments(false, "1.0.0", null)]
    [Arguments(false, "0.1.0", null)]
    [Arguments(false, "2.0.0-alpha", null)]
    [Arguments(false, "2.0.1", "unsatisfied")]
    [Arguments(true, "2.0.0", null)]
    [Arguments(true, "2.0.0-alpha", null)]
    [Arguments(true, "1.0.0", "unsatisfied")]
    [Arguments(true, "0.1.0", "unsatisfied")]
    [Arguments(true, "2.0.1", "unsatisfied")]
    public async Task LocalFloorsReadTheKindSpecificAuthoredVersionAndKeepTheTdMajorCap(
        bool description, string floor, string? expectedError)
    {
        var source = new Source(description)
        {
            SecondBytes = LocalBytes(description
                ? """{"instance":"2.0.0","model":"invalid"}"""
                : """{"model":"2.0.0","instance":"invalid"}""")
        };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "2.0.0" });
        var request = source.Request with { IsDocumentLocal = true, MinimumVersion = floor };
        var reads = source.Reads.Count;
        if (expectedError is null)
        {
            var result = await WotRegistryResolver.ResolveLocalAsync(containing, request);
            await Assert.That(ReferenceEquals(result, containing)).IsTrue();
            await Assert.That(result.Version.VersionId).IsEqualTo("2.0.0");
        }
        else
        {
            var failure = await Assert.That(async () =>
                await WotRegistryResolver.ResolveLocalAsync(containing, request)).Throws<RegistryException>()
                ?? throw new InvalidOperationException("Expected a local floor failure.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo(expectedError);
        }
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    public async Task LocalReferencesCannotSelectAnotherVersionOrTrustCallerAuthoredVersionClaims()
    {
        var source = new Source
        {
            FirstBytes = LocalBytes("""{"model":"1.0.0","instance":"9.0.0"}"""),
            SecondBytes = LocalBytes("""{"model":"2.0.0"}""")
        };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "1.0.0" });
        var request = source.Request with
        {
            IsDocumentLocal = true,
            MinimumVersion = "2.0.0",
            ContainingRevision = new("9.0.0", "sha256:forged", "urn:forged", "9.0.0")
        };
        var reads = source.Reads.Count;
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveLocalAsync(containing, request)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected the retained revision to fail its floor.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("unsatisfied");
        var withoutFloor = await WotRegistryResolver.ResolveLocalAsync(containing, request with { MinimumVersion = null });
        await Assert.That(ReferenceEquals(withoutFloor, containing)).IsTrue();
        await Assert.That(withoutFloor.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(withoutFloor.Version.ContentDigest).IsEqualTo(Digest(source.FirstBytes));
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document &&
            read.Target.EndsWith("/2.0.0", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(null, "unsatisfied")]
    [Arguments("{}", "unsatisfied")]
    [Arguments("""{"instance":"2.0.0"}""", "unsatisfied")]
    [Arguments("""{"model":"vendor-release"}""", "invalid-version")]
    [Arguments("""{"model":""}""", "invalid-version")]
    [Arguments("""{"model":2}""", "invalid-version")]
    [Arguments("""{"model":null}""", "invalid-version")]
    public async Task LocalFloorsRejectMissingOrInvalidAuthoredVersions(string? version, string error)
    {
        var source = new Source { SecondBytes = LocalBytes(version) };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveLocalAsync(containing,
            source.Request with { IsDocumentLocal = true, MinimumVersion = "1.0.0" })).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected an authored-version failure.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo(error);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LocalFloorsPreserveWrongKindAndInvalidFloorDiagnostics(bool description)
    {
        var source = new Source(description)
        {
            SecondBytes = LocalBytes("""{"model":"2.0.0","instance":"2.0.0"}""")
        };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "2.0.0" });
        var request = source.Request with
        {
            IsDocumentLocal = true,
            MinimumVersion = "1.0.0",
            MinimumVersionKind = description ? WotMinimumVersionKind.ThingModel : WotMinimumVersionKind.ThingDescription
        };
        var wrongKind = await Assert.That(async () =>
            await WotRegistryResolver.ResolveLocalAsync(containing, request)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected a wrong-kind floor.");
        await Assert.That(wrongKind.Diagnostic.Code).IsEqualTo("invalid-floor");
        foreach (var floor in new[] { ">=1.0.0", "1.0.0+build", "0.0.0-1" })
        {
            var invalid = await Assert.That(async () => await WotRegistryResolver.ResolveLocalAsync(containing,
                request with { MinimumVersion = floor, MinimumVersionKind = null })).Throws<RegistryException>()
                ?? throw new InvalidOperationException("Expected invalid floor syntax.");
            await Assert.That(invalid.Diagnostic.Code).IsEqualTo("invalid-version");
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("""{"model":"vendor-release"}""")]
    public async Task LocalReferencesWithoutFloorsDoNotRequireAnAuthoredSemVer(string? version)
    {
        var source = new Source { SecondBytes = LocalBytes(version) };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var result = await WotRegistryResolver.ResolveLocalAsync(containing,
            source.Request with { IsDocumentLocal = true });
        await Assert.That(ReferenceEquals(result, containing)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LocalPinsAreRejectedBeforeParsingOrReturningAnyDocument(bool digest)
    {
        var source = new Source { SecondBytes = [] };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveLocalAsync(containing,
            source.Request with
            {
                IsDocumentLocal = true,
                MinimumVersion = "invalid",
                VersionIdPin = digest ? null : "2.0.0",
                DigestPin = digest ? containing.Version.ContentDigest : null
            }, budget)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected a forbidden local pin.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid-pin");
        await Assert.That(budget.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments("[]")]
    [Arguments("""{"id":"urn:other"}""")]
    [Arguments("""{"id":"urn:test:device:v1","id":"urn:test:device:v1"}""")]
    [Arguments("""{"id":"urn:test:device:v1","version":{"model":"2.0.0","model":"3.0.0"}}""")]
    [Arguments("""{"id":"urn:test:device:v1","version":null}""")]
    [Arguments("{")]
    public async Task LocalParsingRejectsMalformedOrMisidentifiedContainingDocuments(string document)
    {
        var source = new Source { SecondBytes = Encoding.UTF8.GetBytes(document) };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveLocalAsync(containing,
            source.Request with { IsDocumentLocal = true, MinimumVersion = "1.0.0" }))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid retained JSON.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task LocalParsingUsesCapturedWotIdWhenDocumentOmitsId()
    {
        var source = new Source { SecondBytes = Encoding.UTF8.GetBytes("""{"version":{"model":"2.0.0"}}""") };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);

        var result = await WotRegistryResolver.ResolveLocalAsync(containing,
            source.Request with { IsDocumentLocal = true, MinimumVersion = "1.0.0" });

        await Assert.That(ReferenceEquals(result, containing)).IsTrue();
        await Assert.That(result.Version.WotId).IsEqualTo(Source.Identity);
    }

    [Test]
    [Arguments(0, -1)]
    [Arguments(0, 0)]
    [Arguments(0, 1)]
    [Arguments(1, -1)]
    [Arguments(1, 0)]
    [Arguments(1, 1)]
    [Arguments(2, -1)]
    [Arguments(2, 0)]
    [Arguments(2, 1)]
    [Arguments(3, -1)]
    [Arguments(3, 0)]
    [Arguments(3, 1)]
    public async Task LocalParsingAndOutputBudgetsHaveInclusiveExactBoundaries(int bound, int delta)
    {
        var bytes = LocalBytes("""{"model":"2.0.0"}""");
        var source = new Source { SecondBytes = bytes };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var limits = bound switch
        {
            0 => new FederationReadLimits(maxObjectBytes: bytes.Length + delta),
            1 => new FederationReadLimits(maxResultBytes: bytes.Length + delta),
            2 => new FederationReadLimits(maxWork: LocalModelWork + delta),
            _ => new FederationReadLimits(maxJsonDepth: 2 + delta)
        };
        var budget = new FederationReadBudget(limits);
        var request = source.Request with { IsDocumentLocal = true, MinimumVersion = "2.0.0" };
        if (delta < 0)
        {
            var failure = await Assert.That(async () =>
                await WotRegistryResolver.ResolveLocalAsync(containing, request, budget)).Throws<FederationException>()
                ?? throw new InvalidOperationException("Expected the exhausted local bound to fail.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var result = await WotRegistryResolver.ResolveLocalAsync(containing, request, budget);
            await Assert.That(ReferenceEquals(result, containing)).IsTrue();
            await Assert.That(budget.Work).IsEqualTo(LocalModelWork);
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
        await Assert.That(budget.BytesRead).IsEqualTo(0L);
    }

    [Test]
    public async Task RepeatedLocalParsingChargesCumulativeWorkAndCancellationPrecedesParsing()
    {
        var source = new Source { SecondBytes = LocalBytes("""{"model":"2.0.0"}""") };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var request = source.Request with { IsDocumentLocal = true };
        var budget = new FederationReadBudget(new(maxWork: LocalModelWork));
        var first = await WotRegistryResolver.ResolveLocalAsync(containing, request, budget);
        await Assert.That(ReferenceEquals(first, containing)).IsTrue();
        var failure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveLocalAsync(containing, request, budget)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected cumulative work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var cancelledBudget = new FederationReadBudget();
        await Assert.That(async () => await WotRegistryResolver.ResolveLocalAsync(containing, request,
            cancelledBudget, new CancellationToken(true))).Throws<OperationCanceledException>();
        await Assert.That(cancelledBudget.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task LocalResolutionRequiresTheContainingIdentityKindAndParsedLocalOperator(int change)
    {
        var source = new Source { SecondBytes = LocalBytes(null) };
        var containing = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        var request = source.Request with { IsDocumentLocal = true };
        request = change switch
        {
            0 => request with { IsDocumentLocal = false },
            1 => request with { Operator = WotReferenceOperator.ThingModelTypeLink },
            2 => request with { TargetWotId = "urn:other" },
            _ => request with
            {
                TargetKind = WotReferenceTargetKind.ThingDescription,
                Operator = WotReferenceOperator.ThingDescription
            }
        };
        if (change < 2)
        {
            await Assert.That(async () =>
                await WotRegistryResolver.ResolveLocalAsync(containing, request)).Throws<ArgumentException>();
        }
        else
        {
            var failure = await Assert.That(async () =>
                await WotRegistryResolver.ResolveLocalAsync(containing, request)).Throws<RegistryException>()
                ?? throw new InvalidOperationException("Expected an incompatible local target.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo(change == 2 ? "not-found" : "invalid-floor");
        }
    }

    // Four JSON values plus the ordinal comparison of the authored and captured identities.
    private static long LocalModelWork => 4L + 1 + 2L * Source.Identity.Length;

    private static byte[] LocalBytes(string? version) => Encoding.UTF8.GetBytes(
        "{\"id\":\"" + Source.Identity + "\"" + (version is null ? "" : ",\"version\":" + version) + "}");

    [Test]
    public async Task NativeDirectoryMappingResolvesWithoutInventingAResourceProjection()
    {
        var tree = CreateDirectoryTree();
        var budget = new FederationReadBudget(new(maxSources: 1));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        var result = await WotRegistryResolver.ResolveAsync(mapping, "/gs/tenant/models",
            new(Source.Identity, WotReferenceTargetKind.ThingModel, WotReferenceOperator.ThingModel), budget);
        await mapping.DisposeAsync();
        await Assert.That(result.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.Second));
        await Assert.That(result.Version.Origin).IsEqualTo(tree.Context.Source);
        await Assert.That(tree.Reads.Contains("second.bin")).IsTrue();
        await Assert.That(tree.Reads.Contains("first.bin")).IsFalse();
        using var content = result.Document.OpenRead();
        await Assert.That(Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant())
            .IsEqualTo(result.Version.ContentDigest["sha256:".Length..]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AcquiresTheSelectedScopedVersionAndHashesItsExactBytes(bool description)
    {
        var source = new Source(description);
        var request = source.Request with { MinimumVersion = "1.0.0" };
        var result = await WotRegistryResolver.ResolveAsync(source, source.Collection, request);

        await Assert.That(result.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(result.Version.WotId).IsEqualTo(Source.Identity);
        await Assert.That(result.Version.VersionId).IsEqualTo(description ? "1.0.0" : "2.0.0");
        await Assert.That(result.Version.Origin).IsEqualTo("urn:test:authorized");
        await Assert.That(result.Context).IsEqualTo(source.Context);
        using var stream = result.Document.OpenRead();
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        var expected = description ? Source.First : Source.Second;
        await Assert.That(output.ToArray().SequenceEqual(expected)).IsTrue();
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(expected));
        await Assert.That(source.Reads.Where(read => read.Operation == FederationOperation.Document)
            .Select(read => read.Target).SequenceEqual([source.Resource + "/versions/" + result.Version.VersionId])).IsTrue();
        await Assert.That(source.Reads.All(read => read.Target.StartsWith(source.Collection, StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingStickyMetadataDoesNotSelectAnUnpinnedVersion(bool description)
    {
        var source = new Source(description);
        OmitStickyMetadata(source);

        var failure = await FederationFailure(source, source.Request);

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(failure.Diagnostic).IsEqualTo("defaultversionsticky");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingStickyMetadataPreservesFloorErrors(bool ambiguous)
    {
        var source = new Source();
        OmitStickyMetadata(source);
        var request = ambiguous ? source.Request with
        {
            Operator = WotReferenceOperator.ThingModelTypeLink,
            ReferencingThingDescriptionModelVersion = "1.0.0",
            ThingModelTypeLinkCount = 2,
            AllThingModelTypeLinksHaveMinimumVersion = false
        } : source.Request with { MinimumVersion = "not-a-version" };

        var failure = await Assert.That(async () =>
            await WotRegistryResolver.ResolveAsync(source, source.Collection, request)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected a floor error.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo(ambiguous ? "invalid-type-link" : "invalid-version");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingStickyMetadataAllowsVersionAndDigestPins(bool digestPin)
    {
        var source = new Source { SecondBytes = Source.First };
        OmitStickyMetadata(source);
        var request = digestPin
            ? source.Request with { DigestPin = Digest(Source.First), MinimumVersion = "not-a-version" }
            : source.Request with { VersionIdPin = "1.0.0", MinimumVersion = "not-a-version" };

        var result = await WotRegistryResolver.ResolveAsync(source, source.Collection, request);

        await Assert.That(result.Version.VersionId).IsEqualTo(digestPin ? "2.0.0" : "1.0.0");
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.First));
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document))
            .IsEqualTo(digestPin ? 2 : 1);
    }

    [Test]
    [Arguments(null, "1.0.0")]
    [Arguments("2.0.0", "2.0.0")]
    public async Task MissingStickyMetadataAllowsCloudEventDefaultAndVersion(string? pin, string expected)
    {
        var source = new Source(true);
        OmitStickyMetadata(source);
        var query = WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity, pin));

        var result = await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection, query);

        await Assert.That(result.Version.VersionId).IsEqualTo(expected);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/" + expected);
    }

    [Test]
    public async Task MissingStickyMetadataPreservesConflictingPinError()
    {
        var source = new Source();
        OmitStickyMetadata(source);

        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "1.0.0", DigestPin = Digest(Source.First) }))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a pin error.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid-pin");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    public async Task ExactVersionPinsBypassFloorsWithoutAcquiringAnotherVersion()
    {
        var source = new Source();
        var result = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "1.0.0", MinimumVersion = "not-a-version" });
        await Assert.That(result.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.First));
        await Assert.That(source.Reads.Last().Target).IsEqualTo(source.Resource + "/versions/1.0.0");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    public async Task DigestPinsHashActualBytesAndChooseTheHighestDuplicate()
    {
        var source = new Source { SecondBytes = Source.First };
        source.Change = (_, metadata) =>
        {
            if (metadata["entity"] is JsonObject meta) { meta["defaultversionsticky"] = true; }
        };
        var result = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { DigestPin = Digest(Source.First), MinimumVersion = "invalid-floor" });
        await Assert.That(result.Version.VersionId).IsEqualTo("2.0.0");
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.First));
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(2);
    }

    [Test]
    public async Task ResultBudgetDoesNotLimitNonmatchingDigestCandidateInputs()
    {
        var source = new Source { SecondBytes = new byte[100] };
        var result = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { DigestPin = Digest(Source.First) },
            new(new FederationReadLimits(maxResultBytes: Source.First.Length)));
        await Assert.That(result.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(result.Document.Length).IsEqualTo((long)Source.First.Length);
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.First));
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(2);
    }

    [Test]
    public async Task AdvisoryDigestsCannotSatisfyAPinWithoutMatchingBytes()
    {
        var source = new Source();
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { DigestPin = Digest("advisory"u8.ToArray()) })).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected a byte-pin mismatch.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("pin-mismatch");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(2);
    }

    [Test]
    public async Task PresentEmptyDocumentHasTheWellKnownEmptySha256()
    {
        var source = new Source { SecondBytes = [] };
        var result = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
        await Assert.That(result.Document.Length).IsEqualTo(0L);
        await Assert.That(result.Version.ContentDigest)
            .IsEqualTo("sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvalidOrMissingPinsCannotCauseDocumentAcquisition(bool both)
    {
        var source = new Source();
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "9.0.0", DigestPin = both ? Digest(Source.First) : null }))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a pin failure.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo(both ? "invalid-pin" : "not-found");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(true, "1.0.0", "1.1.0-rc.1", null)]
    [Arguments(true, "1.1.0", null, "unsatisfied")]
    [Arguments(true, "0.9.0", null, "unsatisfied")]
    [Arguments(false, "1.0.0", "1.0.0", null)]
    [Arguments(false, "1.1.0-rc.1", "1.1.0-rc.1", null)]
    public async Task LiveStickyPrereleaseBypassesOnlyThePrereleaseFilter(
        bool sticky, string floor, string? selected, string? error)
    {
        const string prerelease = "1.1.0-rc.1";
        var source = new Source(true);
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                metadata["entity"]!["defaultversionid"] = prerelease;
                metadata["entity"]!["defaultversionsticky"] = sticky;
            }
            if (request.Target == source.Resource + "/versions")
            {
                metadata["entities"]![prerelease] = new JsonObject
                {
                    ["xid"] = request.Target + "/" + prerelease,
                    ["versionid"] = prerelease,
                    ["wotid"] = Source.Identity
                };
            }
        };
        var request = source.Request with { MinimumVersion = floor, MinimumVersionKind = WotMinimumVersionKind.ThingDescription };
        if (error is not null)
        {
            var failure = await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source, source.Collection, request))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo(error);
            await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
            return;
        }
        var result = await WotRegistryResolver.ResolveAsync(source, source.Collection, request);
        await Assert.That(result.Version.VersionId).IsEqualTo(selected);
        await Assert.That(source.Reads.Single(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/" + selected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplayIntegrityFailureNeverChangesVersionOrFallsBackToLiveSelection(bool digest)
    {
        var tree = CreateDirectoryTree(Source.First, defaultVersionId: "1.0.0");
        var corrupted = Source.First.ToArray();
        corrupted[0] ^= 1;
        tree.Files["second.bin"] = corrupted;
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var request = new WotVersionResolutionRequest(Source.Identity, WotReferenceTargetKind.ThingModel,
            WotReferenceOperator.ThingModel, MinimumVersion: "not-a-floor",
            VersionIdPin: digest ? null : "2.0.0", DigestPin: digest ? Digest(Source.First) : null);
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveAsync(mapping, "/gs/tenant/models", request))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        await Assert.That(tree.Reads.Count(file => file == "second.bin")).IsEqualTo(1);
        await Assert.That(tree.Reads.Count(file => file == "first.bin")).IsEqualTo(digest ? 1 : 0);
        await Assert.That(tree.Reads[^1]).IsEqualTo("second.bin");
    }

    [Test]
    public async Task StickyFloorFailureDoesNotAcquireOrDowngrade()
    {
        var source = new Source();
        source.Change = (_, metadata) =>
        {
            if (metadata["entity"] is JsonObject meta) { meta["defaultversionsticky"] = true; }
        };
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { MinimumVersion = "2.0.0" })).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected a sticky floor failure.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("unsatisfied");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    public async Task CompetingResourceMatchesAreRejectedBeforeVersionSelection()
    {
        var source = new Source();
        source.Change = (request, metadata) =>
        {
            if (request.Target != source.Collection) { return; }
            metadata["entities"]!["competitor"] = new JsonObject
            {
                ["xid"] = source.Collection + "/competitor",
                ["wotid"] = Source.Identity
            };
        };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(source.Reads.Count).IsEqualTo(5);
    }

    [Test]
    [Arguments("untrusted-first")]
    [Arguments("untrusted-last")]
    [Arguments("trusted")]
    [Arguments("tie")]
    [Arguments("incomplete")]
    public async Task PreferredThingModelChecksWriterTrustBeforeRankingAcrossGroups(string scenario)
    {
        const string other = "/thingmodelgroups/other/thingmodels";
        var source = new Source { OtherCollection = other };
        var competitor = other + "/assigned";
        source.Change = (request, metadata) =>
        {
            if (request.Target == other && scenario == "incomplete") { metadata["complete"] = false; }
            if (request.Target == source.Resource + "/versions/1.0.0") { metadata["entity"]!["maturity"] = "Vendor"; }
            if (request.Target == competitor + "/versions/1.0.0")
            {
                metadata["entity"]!["maturity"] = scenario == "tie" ? "Vendor" : "Standard";
                metadata["entity"]!["standardsbody"] = "Self-asserted";
            }
        };
        string[] collections = scenario == "untrusted-first" ? [other, source.Collection] : [source.Collection, other];
        var checkedWriters = new List<string>();
        ValueTask<WotResolvedDocument> Resolve() => WotRegistryResolver.ResolvePreferredThingModelAcrossGroupsAsync(
            source, collections, source.Request, (context, xid) =>
            {
                checkedWriters.Add(xid);
                return context == source.Context && (xid == source.Resource || scenario is "trusted" or "tie");
            });
        if (scenario is "tie" or "incomplete")
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await Resolve());
            await Assert.That(failure!.Code).IsEqualTo(scenario == "tie"
                ? FederationErrorCode.Ambiguous : FederationErrorCode.LimitExceeded);
            await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
            return;
        }
        var selected = await Resolve();
        var winner = scenario == "trusted" ? competitor : source.Resource;
        await Assert.That(selected.ResourceXid).IsEqualTo(winner);
        await Assert.That(checkedWriters).IsEquivalentTo([competitor, source.Resource], StringComparer.Ordinal);
        await Assert.That(source.Reads.Single(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(winner + "/versions/2.0.0");
        await Assert.That(source.Reads.Any(read => read.Target == competitor + "/meta")).IsEqualTo(scenario == "trusted");
    }

    [Test]
    [Arguments("/thingmodelgroups/%74enant/thingmodels")]
    [Arguments("/thingdescriptiongroups/second/thingdescriptions")]
    [Arguments("/thingmodelgroups/second/other")]
    public async Task MultiGroupScopeRejectsDuplicateAndIncompatibleCollectionsBeforeReading(string other)
    {
        var source = new Source();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await WotRegistryResolver.ResolvePreferredThingModelAcrossGroupsAsync(source, [source.Collection, other],
                source.Request, static (_, _) => true));
        await Assert.That(source.Reads).IsEmpty();
    }

    [Test]
    [Arguments("Standard", "Consortium", "Vendor", false, "assigned")]
    [Arguments("Standard", null, "Vendor", false, null)]
    [Arguments("Standard", null, "Vendor", true, "competitor")]
    [Arguments("Vendor", null, "Community", true, "assigned")]
    [Arguments("Community", null, "Future", true, "assigned")]
    [Arguments("Experimental", null, "Future", false, null)]
    [Arguments(null, null, "Experimental", false, "competitor")]
    public async Task PreferredThingModelRanksTrustedWritersAndLeavesUnbrokenTiesAmbiguous(
        string? maturity, string? standardsBody, string competitorMaturity, bool trustCanonical, string? winner)
    {
        const string canonical = "https://canonical.example/model";
        var source = new Source();
        var competitor = source.Collection + "/competitor";
        var excluded = source.Collection + "/excluded";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["competitor"] = new JsonObject { ["xid"] = competitor };
                metadata["entities"]!["excluded"] = new JsonObject { ["xid"] = excluded };
            }
            if (request.Target == source.Resource + "/versions/1.0.0" && metadata["entity"] is JsonObject assigned)
            {
                if (maturity is not null) { assigned["maturity"] = maturity; }
                if (standardsBody is not null) { assigned["standardsbody"] = standardsBody; }
            }
            if (request.Target == competitor + "/versions/1.0.0")
            {
                metadata["entity"]!["maturity"] = competitorMaturity;
                metadata["entity"]!["canonicalurl"] = canonical;
            }
        };
        var canonicalChecks = 0;
        ValueTask<WotResolvedDocument> Resolve() => WotRegistryResolver.ResolvePreferredThingModelAsync(source,
            source.Collection, source.Request, (context, xid) => context == source.Context && xid != excluded,
            url =>
            {
                canonicalChecks++;
                return trustCanonical && url == canonical;
            });
        if (winner is null)
        {
            var failure = await Assert.That(async () => await Resolve()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
            await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        }
        else
        {
            var expected = source.Collection + "/" + winner;
            var resolved = await Resolve();
            await Assert.That(resolved.ResourceXid).IsEqualTo(expected);
            await Assert.That(source.Reads.Single(read => read.Operation == FederationOperation.Document).Target)
                .IsEqualTo(expected + "/versions/2.0.0");
        }
        await Assert.That(source.Reads.Any(read => read.Target.StartsWith(excluded, StringComparison.Ordinal))).IsFalse();
        if (maturity is "Community" or "Vendor")
        {
            await Assert.That(canonicalChecks).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PreferredThingModelDoesNotFollowTrustedAliasToUntrustedWriter(bool allowAlias)
        => await CheckWriterScope(allowAlias, true);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OrdinaryLookupChecksBothWritersBeforeReadingTheirMetadata(bool allowAlias)
        => await CheckWriterScope(allowAlias, false);

    private static async Task CheckWriterScope(bool allowAlias, bool preferred)
    {
        var source = new Source();
        var untrusted = source.Collection + "/other";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta" && allowAlias)
            {
                metadata["entity"] = new JsonObject { ["xid"] = request.Target, ["xref"] = untrusted };
            }
            if (request.Target == untrusted + "/meta" || request.Target == source.Resource + "/meta" && !allowAlias)
            {
                metadata["entity"]!["maturity"] = "Standard";
                metadata["entity"]!["standardsbody"] = "Claimed authority";
            }
        };
        bool Trusted(NativeRegistryContext context, string xid) => context == source.Context && allowAlias && xid == source.Resource;
        var failure = await Assert.That(async () => await (preferred
            ? WotRegistryResolver.ResolvePreferredThingModelAsync(source, source.Collection, source.Request, Trusted)
            : WotRegistryResolver.ResolveTrustedAsync(source, source.Collection, source.Request, Trusted)))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("not-found");
        string[] expectedReads = allowAlias ? [source.Collection, source.Resource + "/meta"] : [source.Collection];
        await Assert.That(source.Reads.Select(read => read.Target).Order(StringComparer.Ordinal)
            .SequenceEqual(expectedReads.Order(StringComparer.Ordinal))).IsTrue();
    }

    [Test]
    public async Task TrustedLookupFiltersBeforeSelectionButNeverBreaksTiesByMaturity()
    {
        var source = new Source();
        var competitor = source.Collection + "/competitor";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["competitor"] = new JsonObject { ["xid"] = competitor };
            }
            if (request.Target == competitor + "/versions/1.0.0")
            {
                metadata["entity"]!["maturity"] = "Vendor";
            }
        };
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveTrustedAsync(
            source, source.Collection, source.Request, (_, _) => true)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        var resolved = await WotRegistryResolver.ResolveTrustedAsync(source, source.Collection, source.Request,
            (context, xid) => context == source.Context && xid == source.Resource);
        await Assert.That(resolved.ResourceXid).IsEqualTo(source.Resource);
        await Assert.That(source.Reads.Single(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(source.Resource + "/versions/2.0.0");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EmptyOrDifferentlyCasedIdentitiesAreNotFound(bool empty)
    {
        var source = new Source();
        if (empty) { source.Change = (_, metadata) => (metadata["entities"] as JsonObject)?.Clear(); }
        var failure = await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { TargetWotId = empty ? Source.Identity : Source.Identity.ToUpperInvariant() }))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a scoped miss.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("not-found");
        await Assert.That(source.Reads.Count).IsEqualTo(empty ? 1 : 3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IncompleteCollectionsNeverEstablishAbsenceOrUniqueness(bool versions)
    {
        var source = new Source();
        source.Change = (request, metadata) =>
        {
            if (request.Target == (versions ? source.Resource + "/versions" : source.Collection))
            {
                metadata["complete"] = false;
            }
        };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(FederationErrorCode.PolicyDenied)]
    [Arguments(FederationErrorCode.NotFound)]
    [Arguments(FederationErrorCode.Unavailable)]
    public async Task AcquisitionFailuresDoNotRetryOtherVersionsOrSuccessors(FederationErrorCode code)
    {
        var source = new Source { DocumentFailure = code };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(code);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Last().Target).IsEqualTo(source.Resource + "/versions/2.0.0");
    }

    [Test]
    public async Task ExternalDescriptorsAreNotAcquiredAsDocuments()
    {
        var source = new Source { External = true };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(source.Reads.Count).IsEqualTo(5);
    }

    [Test]
    [Arguments(false, "rank")]
    [Arguments(false, "pin")]
    [Arguments(false, "digest")]
    [Arguments(true, "event")]
    public async Task DeclaredExternalWoTVersionsCannotBeResolvedFromSubstitutedBytes(bool description, string selection)
    {
        var source = new Source(description);
        var selected = description || selection == "digest" ? "1.0.0" : "2.0.0";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/versions")
            {
                var name = description ? "thingdescriptionurl" : "thingmodelurl";
                metadata["entities"]![selected]![name] = "https://external.example/document";
            }
        };
        var failure = selection == "event"
            ? await CloudEventFailure(source)
            : await FederationFailure(source, selection switch
            {
                "pin" => source.Request with { VersionIdPin = selected },
                "digest" => source.Request with { DigestPin = Digest(Source.First) },
                _ => source.Request
            });
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Where(request => request.Operation == FederationOperation.Document)
            .Select(request => request.Target).SequenceEqual([source.Resource + "/versions/" + selected])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WoTResolutionKeepsExternalFormObservedDuringDefaultIdentityLookup(bool selectDefault)
    {
        var source = new Source();
        var defaultPath = source.Resource + "/versions/1.0.0";
        const string externalUrl = "https://external.example/document";
        source.Change = (request, metadata) =>
        {
            if (request.Target == defaultPath)
            {
                metadata["entity"]!["thingmodelurl"] = externalUrl;
            }
        };
        if (selectDefault)
        {
            var failure = await FederationFailure(source, source.Request with { VersionIdPin = "1.0.0" });
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var resolved = await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
            await Assert.That(resolved.Version.VersionId).IsEqualTo("2.0.0");
        }
        await Assert.That(source.Reads.Where(request => request.Operation == FederationOperation.Document)
            .Select(request => request.Target)
            .SequenceEqual([selectDefault ? defaultPath : source.Resource + "/versions/2.0.0"])).IsTrue();
    }

    [Test]
    public async Task MetadataPolicyDenialCannotBecomeAScopedMiss()
    {
        var source = new Source();
        source.Change = (request, _) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                throw new FederationException(FederationErrorCode.PolicyDenied, "Metadata access denied.");
            }
        };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(source.Reads.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AliasesAndMalformedStickyFlagsFailWithoutAcquisition(bool alias)
    {
        var source = new Source();
        source.Change = (request, metadata) =>
        {
            if (request.Target != source.Resource + "/meta") { return; }
            if (alias) { metadata["entity"]!["xref"] = source.Collection + "/other"; }
            else { metadata["entity"]!["defaultversionsticky"] = null; }
        };
        if (alias)
        {
            source.Change += (request, metadata) =>
            {
                if (request.Target == source.Collection + "/other/meta")
                {
                    metadata["entity"]!["xref"] = source.Resource;
                }
            };
        }
        if (alias)
        {
            var failure = await Assert.That(async () =>
                    await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected no retrievable Resource.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("not-found");
        }
        else
        {
            var failure = await FederationFailure(source, source.Request);
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(FederationErrorCode.NotFound, false, false)]
    [Arguments(FederationErrorCode.PolicyDenied, false, false)]
    [Arguments(FederationErrorCode.Unavailable, false, false)]
    [Arguments(FederationErrorCode.LimitExceeded, false, false)]
    [Arguments(FederationErrorCode.NotFound, true, false)]
    [Arguments(FederationErrorCode.NotFound, false, true)]
    [Arguments(FederationErrorCode.PolicyDenied, false, true)]
    [Arguments(FederationErrorCode.Unavailable, false, true)]
    [Arguments(FederationErrorCode.LimitExceeded, false, true)]
    [Arguments(FederationErrorCode.NotFound, true, true)]
    public async Task WoTLookupSkipsOnlyAnUnchangedMissingAliasTarget(
        FederationErrorCode failureCode, bool changeContext, bool cloudEvent)
    {
        var source = new Source(cloudEvent);
        var alias = source.Collection + "/alias";
        var target = source.Collection + "/missing";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = alias };
            }
            if (request.Target == alias + "/meta") { metadata["entity"]!["xref"] = target; }
            if (request.Target == target + "/meta")
            {
                if (changeContext) { source.Context = new("test", "urn:test:changed"); }
                throw new FederationException(failureCode, "The alias target read failed.");
            }
        };
        if (failureCode == FederationErrorCode.NotFound && !changeContext)
        {
            var result = cloudEvent
                ? await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
                    WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity)))
                : await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request);
            await Assert.That(result.ResourceXid).IsEqualTo(source.Resource);
            await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        }
        else
        {
            var failure = cloudEvent ? await CloudEventFailure(source) : await FederationFailure(source, source.Request);
            await Assert.That(failure.Code).IsEqualTo(changeContext
                ? FederationErrorCode.InconsistentSnapshot : failureCode);
            await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WoTLookupDoesNotSuppressCancellationWhenAnAliasTargetIsMissing(bool cloudEvent)
    {
        var source = new Source(cloudEvent);
        var alias = source.Collection + "/alias";
        var target = source.Collection + "/missing";
        using var cancellation = new CancellationTokenSource();
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = alias };
            }
            if (request.Target == alias + "/meta") { metadata["entity"]!["xref"] = target; }
            if (request.Target == target + "/meta")
            {
                cancellation.Cancel();
                throw new FederationException(FederationErrorCode.NotFound, "Missing alias target.");
            }
        };
        await Assert.That(async () =>
        {
            if (cloudEvent)
            {
                await WotRegistryResolver.AcquireCloudEventSourceAsync(source, source.Collection,
                    WotCloudEventSourceQuery.Parse(WotCloudEventSourceQuery.Encode(Source.Identity)),
                    cancellationToken: cancellation.Token);
            }
            else
            {
                await WotRegistryResolver.ResolveAsync(source, source.Collection, source.Request,
                    cancellationToken: cancellation.Token);
            }
        }).Throws<OperationCanceledException>();
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    public async Task SameRegistryAliasSelectsAndReturnsItsAuthorizedTargetVersion()
    {
        var source = new Source();
        var aliasXid = source.Collection + "/alias";
        var targetXid = source.Collection + "/other";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = aliasXid };
            }
            if (request.Target == source.Resource + "/versions/1.0.0")
            {
                metadata["entity"]!["wotid"] = "urn:test:other";
            }
            if (request.Target == aliasXid + "/meta")
            {
                metadata["entity"]!["xref"] = targetXid;
            }
        };

        var result = await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request with { VersionIdPin = "1.0.0" });

        await Assert.That(result.ResourceXid).IsEqualTo(aliasXid);
        await Assert.That(result.Version.WotId).IsEqualTo(Source.Identity);
        await Assert.That(result.Version.VersionId).IsEqualTo("1.0.0");
        await Assert.That(source.Reads.Any(read => read.Target == targetXid + "/meta")).IsTrue();
        await Assert.That(source.Reads.Last(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(targetXid + "/versions/1.0.0");
    }

    [Test]
    public async Task SameRegistryAliasRejectsTargetOfAnotherResourceType()
    {
        var source = new Source();
        var aliasXid = source.Collection + "/alias";
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = aliasXid };
            }
            if (request.Target == aliasXid + "/meta")
            {
                metadata["entity"]!["xref"] = "/thingdescriptiongroups/tenant/thingdescriptions/other";
            }
        };

        var failure = await FederationFailure(source, source.Request);

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Any(read =>
            read.Target == "/thingdescriptiongroups/tenant/thingdescriptions/other/meta")).IsFalse();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task SameRegistryAliasChangeDuringSelectionIsRejectedBeforeDocumentAcquisition()
    {
        var source = new Source();
        var aliasXid = source.Collection + "/alias";
        var targetXid = source.Collection + "/other";
        var aliasMetaReads = 0;
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = aliasXid };
            }
            if (request.Target == source.Resource + "/versions/1.0.0")
            {
                metadata["entity"]!["wotid"] = "urn:test:other";
            }
            if (request.Target == aliasXid + "/meta")
            {
                metadata["entity"]!["xref"] = ++aliasMetaReads == 1 ? targetXid : source.Resource;
            }
        };

        var failure = await FederationFailure(source, source.Request with { VersionIdPin = "1.0.0" });

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments("unchanged", true)]
    [Arguments("unchanged", false)]
    [Arguments("retargeted", false)]
    [Arguments("target-default", false)]
    [Arguments("target-missing", false)]
    public async Task WoTAliasRechecksMutableSelectionAfterReadingTheDocument(string change, bool immutable)
    {
        var source = new Source();
        if (immutable) { source.Context = new("test", "urn:test:authorized", "revision", true); }
        var aliasXid = source.Collection + "/alias";
        var targetXid = source.Collection + "/other";
        var aliasMeta = aliasXid + "/meta";
        var targetMeta = targetXid + "/meta";
        var documentPath = targetXid + "/versions/1.0.0";
        source.Change = (request, metadata) =>
        {
            var readDocument = source.Reads.Any(read => read.Operation == FederationOperation.Document);
            if (request.Target == source.Collection)
            {
                metadata["entities"]!.AsObject().Clear();
                metadata["entities"]!["alias"] = new JsonObject { ["xid"] = aliasXid };
            }
            if (request.Target == aliasMeta)
            {
                metadata["entity"]!["xref"] = readDocument && change == "retargeted" ? source.Resource : targetXid;
            }
            if (request.Target == targetMeta && readDocument)
            {
                if (change == "target-missing")
                {
                    throw new FederationException(FederationErrorCode.NotFound, "The selected target disappeared.");
                }
                if (change == "target-default") { metadata["entity"]!["defaultversionid"] = "2.0.0"; }
            }
        };
        var request = source.Request with { VersionIdPin = "1.0.0" };
        if (change == "unchanged")
        {
            var resolved = await WotRegistryResolver.ResolveAsync(source, source.Collection, request);
            await Assert.That(resolved.ResourceXid).IsEqualTo(aliasXid);
            await Assert.That(resolved.DocumentResourceXid).IsEqualTo(targetXid);
        }
        else
        {
            var failure = await FederationFailure(source, request);
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            if (change == "target-missing")
            {
                await Assert.That((failure.InnerException as FederationException)?.Code).IsEqualTo(FederationErrorCode.NotFound);
            }
        }
        await Assert.That(source.Reads.Where(read => read.Operation == FederationOperation.Document)
            .Select(read => read.Target).SequenceEqual([documentPath])).IsTrue();
        var afterDocument = source.Reads.SkipWhile(read => read.Operation != FederationOperation.Document).Skip(1);
        await Assert.That(afterDocument.Select(read => read.Target)
            .SequenceEqual(immutable ? [] : new[] { aliasMeta, targetMeta })).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task ChangedContextOwnerOrModelAbortsDependentReads(int change)
    {
        var source = new Source();
        source.AfterRead = () =>
        {
            if (change == 0) { source.Context = new("test", "urn:test:substituted"); }
            if (change == 1) { source.Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement; }
            if (change == 2) { source.Model = LoadModel(); }
        };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WrongDocumentOriginOrSelectedVersionIsRejected(bool wrongOrigin)
    {
        var source = new Source { WrongDocumentOrigin = wrongOrigin, WrongDocumentPath = !wrongOrigin };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(wrongOrigin
            ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task WrongCollectionMemberOrVersionIdentityIsRejected(int change)
    {
        var source = new Source();
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Collection)
            {
                if (change == 0) { metadata["xid"] = "/thingmodelgroups/other/thingmodels"; }
                if (change == 1) { metadata["entities"]!["assigned"]!["xid"] = source.Collection + "/different"; }
                if (change == 4)
                {
                    metadata["entities"]!["ASSIGNED"] = metadata["entities"]!["assigned"]!.DeepClone();
                    metadata["entities"]!["ASSIGNED"]!["xid"] = source.Collection + "/ASSIGNED";
                }
            }
            if (request.Target == source.Resource + "/versions")
            {
                if (change == 2) { metadata["entities"]!["1.0.0"]!["wotid"] = "urn:test:another"; }
                if (change == 3) { metadata["entities"]!["1.0.0"]!["versionid"] = "3.0.0"; }
            }
        };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequestAndObjectBudgetsAcceptTheExactBoundaryAndRejectOneBelow(bool objects)
    {
        var success = new Source();
        var exact = new FederationReadBudget(objects
            ? new FederationReadLimits(maxObjects: 5) : new FederationReadLimits(maxRequests: 5));
        var selected = await WotRegistryResolver.ResolveAsync(success, success.Collection, success.Request, exact);
        await Assert.That(selected.Version.VersionId).IsEqualTo("2.0.0");
        var limited = new Source();
        var budget = new FederationReadBudget(objects
            ? new FederationReadLimits(maxObjects: 4) : new FederationReadLimits(maxRequests: 4));
        var failure = await FederationFailure(limited, limited.Request, budget);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(objects ? budget.ObjectsRead : budget.Requests).IsEqualTo(4L);
        await Assert.That(limited.Reads.Count).IsEqualTo(4);
        await Assert.That(limited.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task ByteBudgetsAcceptTheExactTotalAndRejectOneByteBelow()
    {
        var reference = new Source();
        var observed = new FederationReadBudget();
        await WotRegistryResolver.ResolveAsync(reference, reference.Collection, reference.Request, observed);
        var exact = new Source();
        var result = await WotRegistryResolver.ResolveAsync(exact, exact.Collection, exact.Request,
            new(new FederationReadLimits(maxTotalBytes: observed.BytesRead)));
        await Assert.That(result.Version.ContentDigest).IsEqualTo(Digest(Source.Second));
        var limited = new Source();
        var failure = await FederationFailure(limited, limited.Request,
            new(new FederationReadLimits(maxTotalBytes: observed.BytesRead - 1)));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WorkAndResultBudgetsAcceptTheExactBoundaryAndRejectOneBelow(bool work)
    {
        var reference = new Source();
        var observed = new FederationReadBudget();
        await WotRegistryResolver.ResolveAsync(reference, reference.Collection, reference.Request, observed);
        var exact = new Source();
        await WotRegistryResolver.ResolveAsync(exact, exact.Collection, exact.Request,
            new(work ? new FederationReadLimits(maxWork: observed.Work)
                : new FederationReadLimits(maxResultBytes: Source.Second.Length)));
        var limited = new Source();
        var failure = await FederationFailure(limited, limited.Request,
            new(work ? new FederationReadLimits(maxWork: observed.Work - 1)
                : new FederationReadLimits(maxResultBytes: Source.Second.Length - 1)));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(5)]
    public async Task CancellationBeforeOrAfterAnUncooperativeReadCannotReturnSuccess(int afterRead)
    {
        using var cancellation = new CancellationTokenSource();
        var source = new Source();
        if (afterRead > 0) { source.AfterRead = () => { if (source.Reads.Count == afterRead) { cancellation.Cancel(); } }; }
        else { cancellation.Cancel(); }
        await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source, source.Collection,
            source.Request, cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(source.Reads.Count).IsEqualTo(afterRead);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnsupportedModelsFailBeforeAnyRead(bool missing)
    {
        var source = new Source
        {
            Model = missing ? null : RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"thingmodelgroups":{"singular":"thingmodelgroup","resources":{"thingmodels":{"singular":"thingmodel"}}}}}"""))
        };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task NonSemVerResourceControlsAndUnknownProfilesFailBeforeReads(int change)
    {
        var model = JsonNode.Parse(LoadModel().Source.RootElement.GetRawText())!.AsObject();
        var resource = model["groups"]!["thingmodelgroups"]!["resources"]!["thingmodels"]!;
        if (change == 0) { resource["versionmode"] = "manual"; }
        if (change == 1) { resource["singular"] = "asset"; }
        if (change == 2) { resource["hasdocument"] = false; }
        if (change >= 3)
        {
            model["attributes"] ??= new JsonObject();
            model["attributes"]!["wotversionprofile"] = new JsonObject
            {
                ["type"] = "string",
                ["required"] = true,
                ["readonly"] = change == 3,
                ["default"] = change == 3 ? "incremental" : "semver"
            };
        }
        var source = new Source { Model = RegistryModel.Compile(RegistryJson.Parse(model.ToJsonString())) };
        var failure = await FederationFailure(source, source.Request);
        await Assert.That(failure.Code).IsEqualTo(change >= 3
            ? FederationErrorCode.UnsupportedVersion : FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LocalReferencesAndUnscopedCollectionsCannotPerformRegistryReads(bool local)
    {
        var source = new Source();
        await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source,
            local ? source.Collection : "/thingmodelgroups",
            source.Request with { IsDocumentLocal = local })).Throws<ArgumentException>();
        await Assert.That(source.Reads.Count).IsEqualTo(0);
    }

    private static async Task<FederationException> FederationFailure(Source source,
        WotVersionResolutionRequest request, FederationReadBudget? budget = null) =>
        await Assert.That(async () => await WotRegistryResolver.ResolveAsync(source, source.Collection, request, budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an explicit source failure.");

    private static void OmitStickyMetadata(Source source) =>
        source.Change = (request, metadata) =>
        {
            if (request.Target == source.Resource + "/meta")
            {
                metadata["entity"]!.AsObject().Remove("defaultversionsticky");
            }
        };

    private static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static RegistryModel LoadModel()
    {
        using var document = BuiltInRegistryModels.LoadSource(RegistryModelKind.Wot);
        return RegistryModel.Compile(RegistryJson.FromElement(document.RootElement));
    }

    private static MemoryTreeReader CreateDirectoryTree(byte[]? secondBytes = null, bool description = false,
        string defaultVersionId = "2.0.0")
    {
        var tree = new MemoryTreeReader();
        const string resource = "/gs/tenant/models/assigned";
        var idName = description ? "thingdescriptionid" : "thingmodelid";
        JsonNode Put(string file, JsonObject record)
        {
            record["format"] = "xregistry-document-tree";
            record["formatversion"] = "1";
            var bytes = Encoding.UTF8.GetBytes(record.ToJsonString());
            tree.Files.Add(file, bytes);
            return new JsonObject
            {
                ["kind"] = record["kind"]!.DeepClone(),
                ["xid"] = (record["xid"] ?? record["entity"]!["xid"])!.DeepClone(),
                ["href"] = file,
                ["size"] = bytes.Length,
                ["sha256"] = Digest(bytes)["sha256:".Length..]
            };
        }
        static JsonObject Entity(string xid, string idName, string id) => new()
        {
            ["xid"] = xid,
            [idName] = id,
            ["epoch"] = 1,
            ["createdat"] = "2026-09-04T00:00:00Z",
            ["modifiedat"] = "2026-09-04T00:00:00Z"
        };
        var versionReferences = new JsonArray();
        foreach (var (id, file, bytes) in new[] { ("1.0.0", "first.bin", Source.First), ("2.0.0", "second.bin", secondBytes ?? Source.Second) })
        {
            tree.Files.Add(file, bytes);
            var entity = Entity(resource + "/versions/" + id, idName, "assigned");
            entity["versionid"] = id;
            entity["ancestorid"] = "1.0.0";
            entity["isdefault"] = id == defaultVersionId;
            entity["wotid"] = Source.Identity;
            entity["contenttype"] = "application/json";
            versionReferences.Add(Put(id + ".json", new JsonObject
            {
                ["kind"] = "version",
                ["entity"] = entity,
                ["document"] = new JsonObject
                {
                    ["kind"] = "local",
                    ["href"] = file,
                    ["size"] = bytes.Length,
                    ["sha256"] = Digest(bytes)["sha256:".Length..]
                }
            }));
        }
        var versions = Put("versions.json", new JsonObject
        {
            ["kind"] = "collection",
            ["xid"] = resource + "/versions",
            ["count"] = 2,
            ["entries"] = versionReferences
        });
        var meta = Entity(resource + "/meta", idName, "assigned");
        meta["readonly"] = false;
        meta["defaultversionid"] = defaultVersionId;
        meta["defaultversionsticky"] = defaultVersionId == "1.0.0";
        var metaReference = Put("meta.json", new JsonObject { ["kind"] = "meta", ["entity"] = meta });
        var resourceReference = Put("resource.json", new JsonObject
        {
            ["kind"] = "resource",
            ["entity"] = new JsonObject { ["xid"] = resource, [idName] = "assigned" },
            ["meta"] = metaReference,
            ["collections"] = new JsonArray(versions)
        });
        var resources = Put("resources.json", new JsonObject
        {
            ["kind"] = "collection",
            ["xid"] = "/gs/tenant/models",
            ["count"] = 1,
            ["entries"] = new JsonArray(resourceReference)
        });
        var group = Put("group.json", new JsonObject
        {
            ["kind"] = "group",
            ["entity"] = Entity("/gs/tenant", "gid", "tenant"),
            ["collections"] = new JsonArray(resources)
        });
        var groups = Put("groups.json", new JsonObject
        {
            ["kind"] = "collection",
            ["xid"] = "/gs",
            ["count"] = 1,
            ["entries"] = new JsonArray(group)
        });
        var root = Entity("/", "registryid", "wot");
        root["specversion"] = "1.0-rc4";
        root["wotversionprofile"] = "semver";
        root["capabilities"] = JsonNode.Parse("""
            {"available":{"capabilities":{"mutable":false},"entities":{"mutable":false},"model":{"mutable":false}}}
            """);
        root["modelsource"] = JsonNode.Parse("""
            {"attributes":{"wotversionprofile":{"type":"string","required":true,"readonly":true,
            "strict":true,"enum":["semver"],"default":"semver"}},
            "groups":{"gs":{"singular":"g","resources":{"models":{"singular":"thingmodel",
            "versionmode":"semver","singleversionroot":true,
            "attributes":{"wotid":{"type":"uri","required":true,"matchversions":true}}}}}}}
            """);
        if (description) { root["modelsource"]!["groups"]!["gs"]!["resources"]!["models"]!["singular"] = "thingdescription"; }
        Put("registry.json", new JsonObject
        {
            ["kind"] = "registry",
            ["entity"] = root,
            ["collections"] = new JsonArray(groups),
            ["snapshot"] = new JsonObject { ["scope"] = "/", ["completeness"] = "offline-complete" }
        });
        return tree;
    }

    private sealed class Source : IFederationReadSource
    {
        internal const string Identity = "urn:test:device:v1";
        internal static readonly byte[] First = Encoding.UTF8.GetBytes(" { \"revision\": 1 }\r\n");
        internal static readonly byte[] Second = Encoding.UTF8.GetBytes("{\"revision\":2}\n");
        private static readonly RegistryModel CapturedModel = LoadModel();

        internal Source(bool description = false, string? groupXid = null)
        {
            groupXid ??= description ? "/thingdescriptiongroups/tenant" : "/thingmodelgroups/tenant";
            Collection = groupXid + (description ? "/thingdescriptions" : "/thingmodels");
            Request = new(Identity, description ? WotReferenceTargetKind.ThingDescription : WotReferenceTargetKind.ThingModel,
                description ? WotReferenceOperator.ThingDescription : WotReferenceOperator.ThingModel);
        }

        internal string Collection { get; }
        internal string? OtherCollection { get; init; }
        internal string Resource => Collection + "/assigned";
        internal WotVersionResolutionRequest Request { get; }
        internal List<FederationReadRequest> Reads { get; } = [];
        internal int LargestMetadataBytes { get; private set; }
        internal byte[] FirstBytes { get; init; } = First;
        internal byte[] SecondBytes { get; init; } = Second;
        internal Action<FederationReadRequest, JsonObject>? Change { get; set; }
        internal Action? AfterRead { get; set; }
        internal FederationErrorCode? DocumentFailure { get; init; }
        internal bool External { get; init; }
        internal bool WrongDocumentOrigin { get; init; }
        internal bool WrongDocumentPath { get; init; }
        public NativeRegistryContext Context { get; set; } = new("test", "urn:test:authorized");
        public JsonElement Capabilities { get; set; } = RegistryJson.Parse("{}").RootElement;
        public RegistryModel? Model { get; set; } = CapturedModel;

        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request,
            CancellationToken cancellationToken = default)
        {
            Reads.Add(request);
            FederationReadResult result;
            if (request.Operation == FederationOperation.Document)
            {
                if (DocumentFailure is { } failure) { throw new FederationException(failure, "Selected source failure."); }
                var context = WrongDocumentOrigin ? new NativeRegistryContext("test", "urn:test:other") : Context;
                var target = WrongDocumentPath ? Resource + "/versions/1.0.0" : request.Target;
                result = External ? FederationReadResult.FromExternalDocument(target, context,
                    RegistryJson.Parse("""{"kind":"external","uri":"https://untrusted.invalid/document"}""").RootElement)
                    : FederationReadResult.FromDocument(target, context, new FederationDocument(
                        request.Target.EndsWith("/1.0.0", StringComparison.Ordinal) ? FirstBytes : SecondBytes,
                        "application/json", documentOrigin: "urn:test:advisory-original-location"));
            }
            else
            {
                var metadata = Metadata(request);
                Change?.Invoke(request, metadata);
                var json = metadata.ToJsonString();
                LargestMetadataBytes = Math.Max(LargestMetadataBytes, Encoding.UTF8.GetByteCount(json));
                result = FederationReadResult.FromMetadata(request.Target, Context,
                    RegistryJson.Parse(json).RootElement);
            }
            AfterRead?.Invoke();
            return ValueTask.FromResult(result);
        }

        private JsonObject Metadata(FederationReadRequest request)
        {
            var path = RegistryPath.Parse(request.Target);
            if (path.Kind == RegistryPathKind.Version &&
                path.VersionId!.Value is "1.0.0" or "2.0.0" or "1.1.0-rc.1")
            {
                var versionId = path.VersionId.Value;
                return new JsonObject
                {
                    ["entity"] = new JsonObject
                    {
                        ["xid"] = request.Target,
                        ["versionid"] = versionId,
                        ["wotid"] = Identity
                    }
                };
            }
            if (path.Kind == RegistryPathKind.Meta)
            {
                return new JsonObject
                {
                    ["entity"] = new JsonObject
                    {
                        ["xid"] = request.Target,
                        ["defaultversionid"] = "1.0.0",
                        ["defaultversionsticky"] = false,
                        ["deprecated"] = new JsonObject { ["alternative"] = Collection + "/successor" }
                    }
                };
            }
            var entities = new JsonObject();
            if (request.Target == Collection || request.Target == OtherCollection)
            {
                entities["assigned"] = new JsonObject { ["xid"] = request.Target + "/assigned" };
            }
            else if (path.Kind == RegistryPathKind.VersionCollection)
            {
                foreach (var id in new[] { "1.0.0", "2.0.0" })
                {
                    entities[id] = new JsonObject
                    {
                        ["xid"] = request.Target + "/" + id,
                        ["versionid"] = id,
                        ["wotid"] = Identity,
                        ["contentdigest"] = "sha256:advisory"
                    };
                }
            }
            else { throw new InvalidOperationException("Unexpected source read."); }
            return new JsonObject
            {
                ["kind"] = "collection",
                ["xid"] = request.Target,
                ["complete"] = true,
                ["entities"] = entities
            };
        }
    }
}
