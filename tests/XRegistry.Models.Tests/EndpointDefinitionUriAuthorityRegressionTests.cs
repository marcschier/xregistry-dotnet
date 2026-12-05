// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class EndpointDefinitionUriAuthorityRegressionTests
{
    private const string IpvFuture = "https://[Vf.authority:~]/oauth";
    private const string ConcreteEndpoint = "https://192.0.2.1:1/events";

    [Test]
    [Arguments("resourceuri")]
    [Arguments("authorityuri")]
    public async Task MaterializeAuthorizationPreservesAbsoluteIpvFutureNativeMetadata(string field)
    {
        var input = Input(field, IpvFuture, ConcreteEndpoint);
        var before = input.RootElement.GetRawText();

        var result = EndpointDefinition.Materialize(input);
        var authorization = result.GetProtocolOption("authorization");
        await Assert.That(authorization.GetArrayLength()).IsEqualTo(1);
        await Assert.That(authorization[0].GetProperty("type").GetString()).IsEqualTo("OAuth2");
        await Assert.That(authorization[0].GetProperty(field).GetString()).IsEqualTo(IpvFuture);
        var otherField = field == "resourceuri" ? "authorityuri" : "resourceuri";
        await Assert.That(authorization[0].TryGetProperty(otherField, out _)).IsFalse();

        var endpoints = result.GetProtocolOption("endpoints");
        await Assert.That(endpoints.GetArrayLength()).IsEqualTo(1);
        await Assert.That(endpoints[0].GetProperty("uri").GetString()).IsEqualTo(ConcreteEndpoint);
        await Assert.That(result.DeferredChecks.Count(check => check.Code == "authorization_configuration")).IsEqualTo(1);
        await Assert.That(result.DeferredChecks.Any(check =>
            check.Code == "authorization_configuration" && check.Path == "/protocoloptions/authorization/0")).IsTrue();
        await Assert.That(result.DeferredChecks.Any(check => check.Code == "endpoint_address")).IsFalse();
        await Assert.That(input.RootElement.GetRawText()).IsEqualTo(before);
    }

    [Test]
    [Arguments("resourceuri", "/protocoloptions/authorization/0/resourceuri")]
    [Arguments("authorityuri", "/protocoloptions/authorization/0/authorityuri")]
    public async Task MaterializeAuthorizationRejectsNumericIpv6AuthorityScope(string field, string path)
    {
        var input = Input(field, "https://[fe80::1%253]/auth", ConcreteEndpoint);
        await Rejects(input, "invalid_attribute", path);
    }

    [Test]
    [Arguments("resourceuri", "/protocoloptions/authorization/0/resourceuri", "invalid_attribute")]
    [Arguments("authorityuri", "/protocoloptions/authorization/0/authorityuri", "invalid_attribute")]
    [Arguments("uri", "/protocoloptions/endpoints/0/uri", "invalid_endpoint_address")]
    public async Task MaterializePreservesApplicableNonemptyAndCredentialRules(string field, string path, string emptyCode)
    {
        var empty = AddressInput(field, "");
        await Rejects(empty, emptyCode, path);

        var userInfo = string.Concat("user", ":", "pass");
        var credentialAddress = string.Concat("https://", userInfo, "@example.test/oauth");
        var withCredentials = AddressInput(field, credentialAddress);
        var failure = await Rejects(withCredentials, "endpoint_credentials", path);
        await Assert.That(failure.Message.Contains(userInfo, StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task MaterializeKeepsTransportAddressesConcreteAndIndependent()
    {
        var valid = Input("authorityuri", IpvFuture, ConcreteEndpoint);
        var result = EndpointDefinition.Materialize(valid);
        await Assert.That(result.GetProtocolOption("endpoints")[0].GetProperty("uri").GetString())
            .IsEqualTo(ConcreteEndpoint);
        await Assert.That(result.GetProtocolOption("authorization")[0].GetProperty("authorityuri").GetString())
            .IsEqualTo(IpvFuture);
        await Assert.That(result.DeferredChecks.Count(check =>
            check.Code == "authorization_configuration" && check.Path == "/protocoloptions/authorization/0")).IsEqualTo(1);
        await Assert.That(result.DeferredChecks.Any(check => check.Code == "endpoint_address")).IsFalse();

        var relativeTransport = Input("authorityuri", IpvFuture, "/relative");
        await Rejects(relativeTransport, "invalid_endpoint_address", "/protocoloptions/endpoints/0/uri");
    }

    private static RegistryJson AddressInput(string field, string value) =>
        field == "uri"
            ? Input("authorityuri", IpvFuture, value)
            : Input(field, value, ConcreteEndpoint);

    private static RegistryJson Input(string field, string value, string endpoint) =>
        RegistryJson.Parse($$$"""
            {"usage":["producer"],"protocol":"HTTP",
             "protocoloptions":{"endpoints":[{"uri":"{{{endpoint}}}"}],
                                "authorization":[{"type":"OAuth2","{{{field}}}":"{{{value}}}"}]}}
            """);

    private static async Task<RegistryException> Rejects(RegistryJson input, string code, string path)
    {
        var before = input.RootElement.GetRawText();
        var failure = await Assert.That(() => EndpointDefinition.Materialize(input)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected an Endpoint diagnostic.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo(code);
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
        await Assert.That(input.RootElement.GetRawText()).IsEqualTo(before);
        return failure;
    }
}
