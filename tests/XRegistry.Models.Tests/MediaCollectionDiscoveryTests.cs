// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class MediaCollectionDiscoveryTests
{
    [Test]
    [Arguments("SRT", "srt://media.example.test:9000", false)]
    [Arguments("sRt", "srt://media.example.test:9000", true)]
    [Arguments("HTTP", "https://media.example.test/live", false)]
    [Arguments("HTTP", "https://media.example.test/live", true)]
    public async Task EmptyInlineMessagesPermitDiscoveryUrlWithOptionalCount(
        string protocol, string address, bool includeCount)
    {
        var value = Endpoint(protocol, address);
        if (includeCount)
        {
            value["messagescount"] = 0;
        }
        var input = RegistryJson.Parse(value.ToJsonString());
        var original = input.RootElement.GetRawText();

        EndpointDefinition.ValidateAuthored(input);
        EndpointDefinition.ValidateMediaAuthored(input);
        RegistryDomainRules.ValidateEndpointMetadata(input.RootElement);
        RegistryDomainRules.ValidateMediaEndpointMetadata(input.RootElement);
        var generic = EndpointDefinition.Materialize(input);
        var definition = EndpointDefinition.MaterializeMedia(input);

        await Assert.That(input.RootElement.GetRawText()).IsEqualTo(original);
        await Assert.That(definition.Authored.RootElement.GetRawText()).IsEqualTo(original);
        await Assert.That(definition.Resolved.RootElement.GetProperty("messagesurl").GetString())
            .IsEqualTo("https://registry.example/endpoints/media/messages");
        await Assert.That(definition.Resolved.RootElement.GetProperty("messages").EnumerateObject().Any()).IsFalse();
        await Assert.That(definition.Resolved.RootElement.TryGetProperty("messagescount", out _)).IsEqualTo(includeCount);
        await Assert.That(generic.Messages).IsEmpty();
        await Assert.That(generic.DeferredChecks.Any(check => check.Code == "message_group")).IsFalse();
        await Assert.That(definition.Messages).IsEmpty();
        await Assert.That(definition.DeferredChecks.Any(check => check.Code == "message_group")).IsFalse();
        var missing = await Assert.That(() => definition.SelectMessage("missing")).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected a missing Message.");
        await Assert.That(missing.Diagnostic.Code).IsEqualTo("message_not_found");
    }

    [Test]
    [Arguments("messages", "/messages")]
    [Arguments("count", "/messagescount")]
    [Arguments("groups", "/messagegroups")]
    public async Task DiscoveryUrlDoesNotPermitMessageAssociations(string kind, string path)
    {
        var value = Endpoint("SRT", "srt://media.example.test:9000");
        if (kind == "messages")
        {
            value["messages"]!["m"] = new JsonObject { ["messageid"] = "m" };
        }
        else if (kind == "count")
        {
            value["messagescount"] = 1;
        }
        else
        {
            value["messagegroups"] = new JsonArray("/messagegroups/g");
        }

        var input = RegistryJson.Parse(value.ToJsonString());
        var failure = await Assert.That(() => EndpointDefinition.ValidateMediaAuthored(input))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a Media association failure.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
    }

    private static JsonObject Endpoint(string protocol, string address) => new()
    {
        ["usage"] = new JsonArray("consumer"),
        ["protocol"] = protocol,
        ["protocoloptions"] = new JsonObject
        {
            ["endpoints"] = new JsonArray(new JsonObject { ["uri"] = address })
        },
        ["messages"] = new JsonObject(),
        ["messagesurl"] = "https://registry.example/endpoints/media/messages"
    };
}
