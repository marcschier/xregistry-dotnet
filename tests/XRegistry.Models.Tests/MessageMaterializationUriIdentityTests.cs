// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Models.Tests.MessageMaterializationTraversalTests;

namespace XRegistry.Models.Tests;

public class MessageMaterializationUriIdentityTests
{
    [Test]
    [Arguments("127.1")]
    [Arguments("2130706433")]
    [Arguments("0x7f000001")]
    [Arguments("0177.0.0.1")]
    public async Task NumericRegisteredNameDoesNotBecomeAFalseIpv4Cycle(string host)
    {
        const string reference = "https://127.0.0.1/messages/child";
        var source = new MessageDefinition(Json(reference), new Uri($"https://{host}/messages/child"));
        var calls = 0;
        var result = await MessageDefinitionMaterializer.MaterializeAsync(source, (request, _) =>
        {
            calls++;
            return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
        });

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(result.IsComplete).IsFalse();
        await Assert.That(result.UnresolvedStatus).IsEqualTo(MessageDefinitionSourceStatus.NotFound);
        var unresolved = result.UnresolvedBase
            ?? throw new InvalidOperationException("Expected an unresolved Message base.");
        await Assert.That(unresolved.ReferenceText).IsEqualTo(reference);
        await Assert.That(unresolved.TargetUri.OriginalString).IsEqualTo(reference);
        await Assert.That(result.Original.Location.OriginalString).IsEqualTo($"https://{host}/messages/child");
    }

    [Test]
    [Arguments("127.1")]
    [Arguments("2130706433")]
    [Arguments("0x7f000001")]
    [Arguments("0177.0.0.1")]
    [Arguments("127.0.0.1")]
    public async Task RepeatedNumericHostRemainsACycleBeforeAcquisition(string host)
    {
        var location = $"https://{host}/messages/child";
        var calls = 0;
        var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(
            new(Json(location), new Uri(location)), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
            })).Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a Message cycle.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("message_cycle");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/basemessage");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("127.1")]
    [Arguments("2130706433")]
    [Arguments("0x7f000001")]
    [Arguments("0177.0.0.1")]
    public async Task ActualSourceAliasStillDetectsANumericHostCycle(string host)
    {
        var source = new MessageDefinition(Json("https://127.0.0.1/messages/child"),
            new Uri($"https://{host}/messages/child"));
        var calls = 0;
        var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(source, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult(MessageDefinitionSourceResult.Found(
                new MessageDefinition(RegistryJson.Parse("{}"), source.Location)));
        })).Throws<RegistryException>() ?? throw new InvalidOperationException("Expected an actual-source alias cycle.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("message_cycle");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/basemessage");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments("127.1", false)]
    [Arguments("127.1", true)]
    [Arguments("2130706433", false)]
    [Arguments("2130706433", true)]
    [Arguments("0x7f000001", false)]
    [Arguments("0x7f000001", true)]
    [Arguments("0177.0.0.1", false)]
    [Arguments("0177.0.0.1", true)]
    [Arguments("127.0.0.1", false)]
    [Arguments("127.0.0.1", true)]
    [Arguments("registry.example", false)]
    [Arguments("registry.example", true)]
    public async Task LocalXidTargetRetainsTheAuthoredRegistryAuthority(string host, bool trailingSlash)
    {
        const string reference = "/messagegroups/shared/messages/base";
        var registryRoot = $"https://{host}/registry" + (trailingSlash ? "/" : "");
        var definition = new MessageDefinition(Json(reference), new Uri("https://origin.example/child"),
            new Uri(registryRoot), BuiltInRegistryModels.Compile(RegistryModelKind.Message));
        MessageDefinitionReference? observed = null;
        var calls = 0;
        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition, (request, _) =>
        {
            observed = request;
            calls++;
            return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.AccessDenied));
        });

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(result.IsComplete).IsFalse();
        await Assert.That(result.UnresolvedStatus).IsEqualTo(MessageDefinitionSourceStatus.AccessDenied);
        var requested = observed ?? throw new InvalidOperationException("Expected a Message source request.");
        await Assert.That(requested.ReferenceText).IsEqualTo(reference);
        await Assert.That(requested.LocalPath!.EscapedPath).IsEqualTo(reference);
        await Assert.That(requested.Source.RegistryRoot!.OriginalString).IsEqualTo(registryRoot);
        await Assert.That(requested.TargetUri.OriginalString).IsEqualTo($"https://{host}/registry{reference}");
    }

    [Test]
    [Arguments("https://registry.example/caf\u00E9", false)]
    [Arguments("https://registry.example/caf\u00E9", true)]
    [Arguments("https://\u00E9xample.example/base", false)]
    [Arguments("https://\u00E9xample.example/base", true)]
    [Arguments("https://registry.example/base?name=\u00E9", false)]
    [Arguments("https://registry.example/base?name=\u00E9", true)]
    [Arguments("https://registry.example/%GG", false)]
    [Arguments("https://registry.example/%GG", true)]
    [Arguments("https://[fe80::1%253]/base", false)]
    [Arguments("https://[fe80::1%253]/base", true)]
    [Arguments("https://[fe80::1%3]/base", false)]
    [Arguments("https://[fe80::1%3]/base", true)]
    public async Task InvalidCoreBaseUriIsRejectedBeforeAnyAcquisition(string reference, bool configured)
    {
        var calls = 0;
        MessageDefinitionSource? reader = configured
            ? (_, _) =>
            {
                calls++;
                return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
            }
            : null;
        var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(
            new(Json(reference), new Uri("https://origin.example/child")), reader))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected an invalid base URI.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/basemessage");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://registry.example/caf%C3%A9")]
    [Arguments("https://registry.example/base?name=%C3%A9")]
    public async Task PercentEncodedCoreBaseUriReachesTheAuthorizedSource(string reference)
    {
        var calls = 0;
        var result = await MessageDefinitionMaterializer.MaterializeAsync(
            new(Json(reference), new Uri("https://origin.example/child")), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
            });

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(result.IsComplete).IsFalse();
        await Assert.That(result.UnresolvedStatus).IsEqualTo(MessageDefinitionSourceStatus.NotFound);
        var unresolved = result.UnresolvedBase
            ?? throw new InvalidOperationException("Expected an unresolved Message base.");
        await Assert.That(unresolved.ReferenceText).IsEqualTo(reference);
    }

    [Test]
    [Arguments("https://registry.example/caf\u00E9")]
    [Arguments("https://registry.example/%GG")]
    public async Task InvalidTransitiveCoreBaseUriIsRejectedBeforeTheNextAcquisition(string reference)
    {
        var calls = 0;
        var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(
            new(Json("https://registry.example/base"), new Uri("https://origin.example/child")), (request, _) =>
            {
                calls++;
                if (calls != 1)
                {
                    throw new InvalidOperationException("An invalid transitive base must not be acquired.");
                }
                return ValueTask.FromResult(MessageDefinitionSourceResult.Found(
                    new MessageDefinition(Json(reference), request.TargetUri)));
            })).Throws<RegistryException>() ?? throw new InvalidOperationException("Expected an invalid transitive base URI.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/basemessage");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task PercentEncodedTransitiveBaseRemainsAnExplicitUnresolvedReference()
    {
        const string reference = "https://registry.example/caf%C3%A9";
        var calls = 0;
        var result = await MessageDefinitionMaterializer.MaterializeAsync(
            new(Json("https://registry.example/base"), new Uri("https://origin.example/child")), (request, _) =>
            {
                calls++;
                return ValueTask.FromResult(calls == 1
                    ? MessageDefinitionSourceResult.Found(new MessageDefinition(Json(reference), request.TargetUri))
                    : MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
            });

        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(result.IsComplete).IsFalse();
        await Assert.That(result.UnresolvedStatus).IsEqualTo(MessageDefinitionSourceStatus.NotFound);
        await Assert.That(result.Definitions.Count).IsEqualTo(2);
        var unresolved = result.UnresolvedBase
            ?? throw new InvalidOperationException("Expected an unresolved Message base.");
        await Assert.That(unresolved.ReferenceText).IsEqualTo(reference);
    }
}
