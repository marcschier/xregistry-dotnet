// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class MqttShortReadRequestTests
{
    [Test]
    [Arguments("""{"operation":"collection","operation":"collection","target":"/gs"}""", "bad_request")]
    [Arguments("""{"operation":"entity","target":"/gs/a","target":"/gs/b"}""", "invalid_package")]
    [Arguments("""{"operation":"document","target":"/gs/a"}""", "invalid_package")]
    [Arguments("""{"operation":"document","target":"/gs/a/rs/b$details"}""", "invalid_package")]
    [Arguments("""{"operation":"capabilities","target":"/capabilities"}""", "invalid_package")]
    [Arguments("""{"operation":"collection","target":"/gs","selector":{"label":"a","label":"b","value":"x"}}""", "invalid_package")]
    [Arguments("""{"operation":"unknown","target":null}""", "bad_request")]
    [Arguments("""{"operation":"unknown","target":"/"}""", "unsupported_operation")]
    public async Task MalformedShortReadsUseOperationSpecificErrors(string json, string code)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var error = await Assert.That(() => MqttShortReadRequest.Parse(bytes, new())).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo(code);
    }

    [Test]
    public async Task CollectionSelectorKeepsLiteralNamesAndValues()
    {
        var request = MqttShortReadRequest.Parse(
            """{"operation":"collection","target":"/gs/Group/rs","selector":{"label":"a:b","value":"%2F"}}"""u8.ToArray(),
            new());

        await Assert.That(request.Target.EscapedPath).IsEqualTo("/gs/Group/rs");
        await Assert.That(request.Label).IsEqualTo("a:b");
        await Assert.That(request.Value).IsEqualTo("%2F");
    }
}
