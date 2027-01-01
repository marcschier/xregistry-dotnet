// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class EndpointDefinitionAuthorizationTests
{
    [Test]
    public async Task SelectionUsesApprovedProviderMetadataAndValidatesEveryAlternative()
    {
        const string authority = "https://issuer.example/.well-known/oauth-authorization-server";
        var approved = new Dictionary<string, RegistryJson>(StringComparer.Ordinal)
        {
            [authority] = RegistryJson.Parse("""
                {"issuer":"https://issuer.example","authorization_endpoint":"https://issuer.example/authorize",
                 "token_endpoint":"https://issuer.example/token","response_types_supported":["code"]}
                """)
        };
        var calls = new List<string>();
        EndpointAuthorizationDecision Evaluate(System.Text.Json.JsonElement option)
        {
            var type = option.GetProperty("type").GetString()!;
            calls.Add(type);
            if (type == "Vendor/1" && option.TryGetProperty("profile", out var profile))
            {
                return profile.ValueEquals("allowed") ? EndpointAuthorizationDecision.Supported : EndpointAuthorizationDecision.Unsupported;
            }
            if (type == "OAuth2" && option.TryGetProperty("authorityuri", out var location) &&
                approved.TryGetValue(location.GetString()!, out var document) &&
                document.RootElement.GetProperty("issuer").ValueEquals("https://issuer.example"))
            {
                return EndpointAuthorizationDecision.Supported;
            }
            return EndpointAuthorizationDecision.Invalid;
        }
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[
             {"type":"Vendor/1","profile":"unsupported"},
             {"type":"OAuth2","authorityuri":"https://issuer.example/.well-known/oauth-authorization-server"},
             {"type":"Vendor/1","profile":"allowed"}]}}
            """));
        var selected = endpoint.SelectAuthorization(Evaluate);
        await Assert.That(selected.GetProperty("authorityuri").GetString()).IsEqualTo(authority);
        await Assert.That(calls.SequenceEqual(["Vendor/1", "OAuth2", "Vendor/1"])).IsTrue();
        var invalid = EndpointDefinition.Materialize(RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[
             {"type":"Vendor/1","profile":"allowed"},{"type":"Vendor/1","unrelated":"not a provider"}]}}
            """));
        var error = await Assert.That(() => invalid.SelectAuthorization(Evaluate)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/protocoloptions/authorization/1");
        var unavailable = await Assert.That(() => endpoint.SelectAuthorization(_ => EndpointAuthorizationDecision.Unsupported))
            .Throws<RegistryException>();
        await Assert.That(unavailable!.Diagnostic.Code).IsEqualTo("unsupported_operation");
        var absent = EndpointDefinition.Materialize(RegistryJson.Parse("""{"usage":["producer"]}"""));
        await Assert.That(absent.SelectAuthorization(Evaluate).ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Undefined);
    }

    [Test]
    public async Task AuthorizationMembersRejectEveryInvalidNativeKindAndEmptyDeclaration()
    {
        foreach (var value in new[] { "null", "true", "42", "\"entry\"", "{}" })
        {
            await Rejects($$"""{"authorization":{{value}}}""", "/protocoloptions/authorization", "invalid_attribute");
        }
        foreach (var value in new[] { "null", "true", "42", "\"entry\"", "[]" })
        {
            await Rejects($$"""{"authorization":[{{value}}]}""", "/protocoloptions/authorization/0", "invalid_attribute");
        }
        foreach (var field in new[] { "type", "mechanism", "resourceuri", "authorityuri" })
        {
            foreach (var value in new[] { "null", "true", "42", "{}", "[]", "\"\"" })
            {
                var member = field == "type" ? "" : "\"type\":\"SASL\",";
                await Rejects($$"""{"authorization":[{ {{member}}"{{field}}":{{value}} }]}""",
                    "/protocoloptions/authorization/0/" + field, "invalid_attribute");
            }
        }
        foreach (var field in new[] { "resourceuri", "authorityuri" })
        {
            foreach (var value in new[] { "bad uri", "https://example.com/%ZZ", "https://[bad]/auth" })
            {
                await Rejects($$"""{"authorization":[{"{{field}}":"{{value}}"}]}""",
                    "/protocoloptions/authorization/0/" + field, "invalid_attribute");
            }
        }
        await Rejects("""{"authorization":[{"type":"sasl","mechanism":"PLAIN"}]}""",
            "/protocoloptions/authorization/0/mechanism", "invalid_attribute");
    }

    [Test]
    public async Task AuthorizationAlternativesKeepOptionalSelectorsExtensionsAndPreferenceOrder()
    {
        var empty = EndpointDefinition.Materialize(RegistryJson.Parse(
            """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[]}}"""));
        await Assert.That(empty.GetProtocolOption("authorization").GetArrayLength()).IsEqualTo(0);
        await Assert.That(empty.DeferredChecks.Count(check => check.Code == "authorization_configuration")).IsEqualTo(0);
        var input = RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[
             {"type":"OAuth2","resourceuri":"urn:orders:west","authorityuri":"../issuer"},
             {"type":"SASL"},{"vendor-selection":{"profile":"corporate"}},
             {"type":"Vendor/2","authorityuri":"/auth/vendor"}]}}
            """);
        var before = input.RootElement.GetRawText();
        var result = EndpointDefinition.Materialize(input);
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.GetProtocolOption("authorization").GetRawText()),
            JsonNode.Parse(input.RootElement.GetProperty("protocoloptions").GetProperty("authorization").GetRawText()))).IsTrue();
        await Assert.That(result.GetProtocolOption("authorization")[1].TryGetProperty("mechanism", out _)).IsFalse();
        await Assert.That(result.GetProtocolOption("authorization")[2].TryGetProperty("type", out _)).IsFalse();
        await Assert.That(result.DeferredChecks.Where(check => check.Code == "authorization_configuration")
            .Select(check => check.Path).ToArray()).IsEquivalentTo([
                "/protocoloptions/authorization/0", "/protocoloptions/authorization/1",
                "/protocoloptions/authorization/2", "/protocoloptions/authorization/3"
            ], StringComparer.Ordinal);
        await Assert.That(input.RootElement.GetRawText()).IsEqualTo(before);
    }

    [Test]
    public async Task AuthorizationTemplatesRemainMetadataAndRelativeReferencesAreNotAcquired()
    {
        var input = RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","protocoloptions":{"endpoints":[{"uri":"https://192.0.2.1:1/{tenant}"}],
             "authorization":[{"type":"{type}","mechanism":"SCRAM-SHA-256","resourceuri":"urn:orders:{tenant}","authorityuri":"../auth/{tenant}"},
              {"authorityuri":"/auth/custom","vendor-mechanism":"corporate"}]}}
            """);
        var result = EndpointDefinition.Materialize(input, RegistryJson.Parse("""{"type":"SASL","tenant":"west"}"""));
        await Assert.That(result.GetProtocolOption("authorization")[0].GetProperty("resourceuri").GetString()).IsEqualTo("urn:orders:west");
        await Assert.That(result.GetProtocolOption("authorization")[0].GetProperty("authorityuri").GetString()).IsEqualTo("../auth/west");
        await Assert.That(result.GetProtocolOption("authorization")[1].TryGetProperty("type", out _)).IsFalse();
        await Assert.That(result.DeferredChecks.Count(check => check.Code == "authorization_configuration")).IsEqualTo(2);
    }

    [Test]
    [Arguments("""{"authorization":null}""", "/protocoloptions/authorization")]
    [Arguments("""{"authorization":[{}]}""", "/protocoloptions/authorization/0")]
    [Arguments("""{"authorization":[{"type":""}]}""", "/protocoloptions/authorization/0/type")]
    [Arguments("""{"authorization":[{"type":"Plain","mechanism":"PLAIN"}]}""", "/protocoloptions/authorization/0/mechanism")]
    [Arguments("""{"authorization":[{"mechanism":"PLAIN"}]}""", "/protocoloptions/authorization/0/mechanism")]
    [Arguments("""{"authorization":[{"type":"SASL","mechanism":""}]}""", "/protocoloptions/authorization/0/mechanism")]
    [Arguments("""{"authorization":[{"type":"OAuth2","resourceuri":""}]}""", "/protocoloptions/authorization/0/resourceuri")]
    [Arguments("""{"authorization":[{"type":"OAuth2","authorityuri":"bad uri"}]}""", "/protocoloptions/authorization/0/authorityuri")]
    public Task AuthorizationUsesOnlyItsActualRequiredAndConditionalConstraints(string options, string path) =>
        Rejects(options, path, "invalid_attribute");

    [Test]
    public async Task OptionalAuthorizationSelectorsAndPathTextAreNotInventedCredentials()
    {
        var input = RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[
             {"type":"SASL"},{"authorityuri":"docs/http://alice@example.com/info","vendor-mechanism":"custom"}]}}
            """);
        var result = EndpointDefinition.Materialize(input);
        await Assert.That(result.GetProtocolOption("authorization")[0].TryGetProperty("mechanism", out _)).IsFalse();
        await Assert.That(result.GetProtocolOption("authorization")[1].GetProperty("authorityuri").GetString())
            .IsEqualTo("docs/http://alice@example.com/info");
        await Assert.That(result.DeferredChecks.Count(check => check.Code == "authorization_configuration")).IsEqualTo(2);
    }

    [Test]
    [Arguments("""{"username":"alice"}""", "/protocoloptions/username")]
    [Arguments("""{"authorization":[{"type":"Plain","password":"secret"}]}""", "/protocoloptions/authorization/0/password")]
    [Arguments("""{"sasl.jaas.config":"credential configuration"}""", "/protocoloptions/sasl.jaas.config")]
    [Arguments("""{"headers":[{"name":"Authorization","value":"Bearer secret"}]}""", "/protocoloptions/headers/0/value")]
    [Arguments("""{"headers":[{"name":"Cookie","value":"session=secret"}]}""", "/protocoloptions/headers/0/value")]
    [Arguments("""{"apikeyname":"x-token","headers":[{"name":"X-Token","value":"secret"}],"authorization":[{"type":"APIKey"}]}""",
        "/protocoloptions/headers/0/value")]
    [Arguments("""{"apikeyname":"key","apikeyin":"query","query":{"key":"secret"},"authorization":[{"type":"APIKey"}]}""",
        "/protocoloptions/query/key")]
    [Arguments("""{"plainscheme":"query","plainusernamefield":"user","query":{"user":"alice"},"authorization":[{"type":"Plain"}]}""",
        "/protocoloptions/query/user")]
    [Arguments("""{"endpoints":[{"uri":"https://alice:secret@example.com"}]}""", "/protocoloptions/endpoints/0/uri")]
    [Arguments("""{"endpoints":[{"uri":"https://example.com?access_token=secret"}]}""", "/protocoloptions/endpoints/0/uri")]
    [Arguments("""{"endpoints":[{"uri":"https://example.com?%61ccess_token=secret"}]}""", "/protocoloptions/endpoints/0/uri")]
    public Task RecognizedCredentialCarriersAreNeverReturnedAsEndpointConfiguration(string options, string path) =>
        Rejects(options, path, "endpoint_credentials");

    [Test]
    [Arguments("""{"authorization":[{}]}""", "authorization/0")]
    [Arguments("""{"authorization":[{"type":"Plain","mechanism":"PLAIN"}]}""", "authorization/0/mechanism")]
    [Arguments("""{"authorization":[{"mechanism":"PLAIN"}]}""", "authorization/0/mechanism")]
    [Arguments("""{"authorization":[{"authorityuri":"not an authority"}]}""", "authorization/0/authorityuri")]
    [Arguments("""{"authorization":[{"resourceuri":"https://user:private-value@example.test/resource"}]}""", "authorization/0/resourceuri")]
    [Arguments("""{"authorization":[{"authorityuri":"https://example.test/{tenant}?%74oken=private-value"}]}""", "authorization/0/authorityuri")]
    [Arguments("""{"authorization":[{"type":"Vendor","config":{"credential":"private-value"}}]}""", "authorization/0/config/credential")]
    [Arguments("""{"headers":[{"name":"Authorization","value":"Bearer private-value"}]}""", "headers/0/value")]
    [Arguments("""{"apikeyname":"X-Vendor","headers":[{"name":"x-vendor","value":"private-value"}]}""", "headers/0/value")]
    [Arguments("""{"apikeyname":"k","apikeyin":"query","query":{"k":"private-value"}}""", "query/k")]
    [Arguments("""{"apikeyname":"k","apikeyin":"query","endpoints":[{"uri":"https://example.test/?%6B=private-value"}]}""", "endpoints/0/uri")]
    [Arguments("""{"endpoints":[{"uri":"https://example.test/?%61ccess_token=private-value"}]}""", "endpoints/0/uri")]
    [Arguments("""{"endpoints":[{"uri":"https://example.test/{tenant}?%61ccess_token=private-value"}]}""", "endpoints/0/uri")]
    [Arguments("""{"endpoints":[{"uri":"https://example.test/?bad%=value"}]}""", "endpoints/0/uri")]
    public async Task AuthoredConfigurationRejectsLiteralCredentialCarriersAndInvalidSelectors(string options, string path)
    {
        var input = RegistryJson.Parse($$$"""{"usage":["producer"],"protocol":"HTTP","protocoloptions":{{{options}}}}""");
        var failure = await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(input.RootElement))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/" + path);
        await Assert.That(failure.Message).DoesNotContain("private-value");
    }

    [Test]
    public async Task TemplatedAuthorizationChecksTheResolvedTypeWithoutAssumingACredential()
    {
        var input = RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","protocoloptions":{
              "authorization":[{"type":"{kind}","mechanism":"PLAIN","authorityuri":"../{tenant}/issuer"}]}}
            """);
        await Assert.That(() => EndpointDefinition.ValidateAuthored(input)).ThrowsNothing();
        var result = EndpointDefinition.Materialize(input, RegistryJson.Parse("""{"kind":"SASL","tenant":"devices"}"""));
        await Assert.That(result.GetProtocolOption("authorization")[0].GetProperty("authorityuri").GetString())
            .IsEqualTo("../devices/issuer");
        var failure = await Assert.That(() => EndpointDefinition.Materialize(input,
            RegistryJson.Parse("""{"kind":"Plain","tenant":"devices"}"""))).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/protocoloptions/authorization/0/mechanism");
    }

    [Test]
    public async Task SuppliedCredentialValuesDoNotLeakThroughFailuresOrMutateAuthoredInput()
    {
        var input = RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","protocoloptions":{"headers":[{"name":"Authorization","value":"Bearer {credential}"}]}}
            """);
        var failure = await Assert.That(() => EndpointDefinition.Materialize(input,
            RegistryJson.Parse("""{"credential":"TOP-SECRET"}"""))).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected a credential diagnostic.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("endpoint_credentials");
        await Assert.That(failure.Message.Contains("TOP-SECRET", StringComparison.Ordinal)).IsFalse();
        await Assert.That(input.RootElement.GetProperty("protocoloptions").GetProperty("headers")[0].GetProperty("value").GetString())
            .IsEqualTo("Bearer {credential}");
    }

    [Test]
    public async Task CloudEventsFormatsCheckDeclaredHttpContentTypesAndDeferRuntimeEvidence()
    {
        var valid = RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","envelope":"CloudEvents/1.0",
             "envelopeoptions":{"mode":"structured","format":"application/cloudevents+json"},
             "protocoloptions":{"headers":[{"name":"Content-Type","value":"application/cloudevents+json"}]}}
            """);
        var result = EndpointDefinition.Materialize(valid);
        await Assert.That(result.DeferredChecks.Any(check => check.Code == "envelope_content_type")).IsTrue();
        var invalid = RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","envelope":"CloudEvents/1.0",
             "envelopeoptions":{"mode":"structured","format":"application/cloudevents+json"},
             "protocoloptions":{"headers":[{"name":"Content-Type","value":"application/xml"}]}}
            """);
        var failure = await Assert.That(() => EndpointDefinition.Materialize(invalid)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected an envelope contract diagnostic.");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/headers/0/value");
    }

    private static async Task Rejects(string options, string path, string code)
    {
        var input = RegistryJson.Parse($$$"""{"usage":["producer"],"protocol":"HTTP","protocoloptions":{{{options}}}}""");
        var failure = await Assert.That(() => EndpointDefinition.Materialize(input)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected an authorization diagnostic.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo(code);
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
    }
}
