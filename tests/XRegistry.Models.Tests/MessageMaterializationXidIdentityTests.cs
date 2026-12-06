// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Models.Tests.MessageMaterializationTraversalTests;

namespace XRegistry.Models.Tests;

public class MessageMaterializationXidIdentityTests
{
    private const string RegistryRoot = "https://registry.example/registry";

    [Test]
    [Arguments("/messagegroups/g/messages/msg:one", "/messagegroups/g/messages/msg:one", false)]
    [Arguments("/messagegroups/g/messages/msg:one", "/messagegroups/g/messages/msg:one", true)]
    [Arguments("/messagegroups/g:one/messages/msg", "/messagegroups/g%3Aone/messages/msg", false)]
    [Arguments("/messagegroups/g:one/messages/msg", "/messagegroups/g%3Aone/messages/msg", true)]
    [Arguments("/messagegroups/g%3Aone/messages/msg", "/messagegroups/g:one/messages/msg", false)]
    [Arguments("/messagegroups/g%3Aone/messages/msg", "/messagegroups/g:one/messages/msg", true)]
    [Arguments("/messagegroups/g/messages/msg@host", "/messagegroups/g/messages/msg%40host", false)]
    [Arguments("/messagegroups/g/messages/msg@host", "/messagegroups/g/messages/msg%40host", true)]
    [Arguments("/messagegroups/g/messages/msg%40host", "/messagegroups/g/messages/msg@host", false)]
    [Arguments("/messagegroups/g/messages/msg%40host", "/messagegroups/g/messages/msg@host", true)]
    [Arguments("/messagegroups/g:one/messages/msg@host/versions/v:1", "/messagegroups/g%3aone/messages/msg%40host/versions/v%3A1", false)]
    [Arguments("/messagegroups/g:one/messages/msg@host/versions/v:1", "/messagegroups/g%3aone/messages/msg%40host/versions/v%3A1", true)]
    [Arguments("/messagegroups/g/messages/msg/versions/v%3A1", "/messagegroups/g/messages/msg/versions/v:1", false)]
    [Arguments("/messagegroups/g/messages/msg/versions/v%3A1", "/messagegroups/g/messages/msg/versions/v:1", true)]
    [Arguments("/messagegroups/g/messages/msg%3aone", "/messagegroups/g/messages/msg%3Aone", false)]
    [Arguments("/messagegroups/g/messages/msg%3aone", "/messagegroups/g/messages/msg%3Aone", true)]
    public async Task EquivalentLocalXidCyclesAreRejectedBeforeAcquisition(
        string sourceXid, string reference, bool includePath)
    {
        var calls = 0;
        var original = Definition(reference, sourceXid, includePath);
        var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(original, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
        })).Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a Message cycle.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("message_cycle");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/basemessage");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("/messagegroups/g/messages/msg:one", "/messagegroups/g/messages/msg%3Aone")]
    [Arguments("/messagegroups/g/messages/msg@host", "/messagegroups/g/messages/msg%40host")]
    public async Task EquivalentLocalXidCyclesAreRejectedWithoutAConfiguredSource(
        string sourceXid, string reference)
    {
        var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(
            Definition(reference, sourceXid, includePath: true)))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a Message cycle.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("message_cycle");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/basemessage");
    }

    [Test]
    [Arguments("/messagegroups/g/messages/m:one", "/messagegroups/g/messages/m%40one")]
    [Arguments("/messagegroups/G/messages/m:one", "/messagegroups/g/messages/m%3Aone")]
    [Arguments("/messagegroups/g/messages/M:one", "/messagegroups/g/messages/m%3Aone")]
    [Arguments("/messagegroups/g/messages/m:one/versions/V:1", "/messagegroups/g/messages/m%3Aone/versions/v%3A1")]
    [Arguments("/messagegroups/g/messages/m:one", "/messagegroups/g/messages/m%3Aone/versions/v1")]
    [Arguments("/messagegroups/g/messages/m:one/versions/v1", "/messagegroups/g/messages/m%3Aone")]
    public async Task DistinctLocalXidsRemainAcquirable(string sourceXid, string reference)
    {
        var calls = 0;
        MessageDefinitionReference? observed = null;
        var result = await MessageDefinitionMaterializer.MaterializeAsync(
            Definition(reference, sourceXid, includePath: true), (request, _) =>
            {
                calls++;
                observed = request;
                return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
            });

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(result.IsComplete).IsFalse();
        await Assert.That(result.UnresolvedStatus).IsEqualTo(MessageDefinitionSourceStatus.NotFound);
        var observedRequest = observed ?? throw new InvalidOperationException("Expected a Message source request.");
        await Assert.That(observedRequest.ReferenceText).IsEqualTo(reference);
        await Assert.That(observedRequest.LocalPath!.EscapedPath).IsEqualTo(reference);
    }

    [Test]
    public async Task DistinctLocalXidWithoutSourceRemainsExplicitlyUnresolved()
    {
        const string reference = "/messagegroups/g/messages/msg%40host";
        var result = await MessageDefinitionMaterializer.MaterializeAsync(
            Definition(reference, "/messagegroups/g/messages/msg:host", includePath: true));

        await Assert.That(result.IsComplete).IsFalse();
        await Assert.That(result.UnresolvedStatus).IsEqualTo(MessageDefinitionSourceStatus.SourceNotConfigured);
        var unresolved = result.UnresolvedBase ?? throw new InvalidOperationException("Expected an unresolved Message base.");
        await Assert.That(unresolved.ReferenceText).IsEqualTo(reference);
    }

    [Test]
    public async Task TransitiveLocalXidCycleIsRejectedBeforeReturningToEarlierSource()
    {
        const string sourceXid = "/messagegroups/shared/messages/msg:one";
        const string reference = "/messagegroups/shared/messages/msg%3Aone";
        var original = Definition("https://alias.example/middle", sourceXid, includePath: true);
        var calls = 0;
        var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(original, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult(calls == 1
                ? MessageDefinitionSourceResult.Found(Definition(reference, "/messagegroups/shared/messages/middle", includePath: true))
                : MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
        })).Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a transitive Message cycle.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("message_cycle");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/basemessage");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task MatchingXidsInDifferentRegistriesRemainDistinct()
    {
        const string otherRoot = "https://other.example/registry";
        const string reference = "/messagegroups/shared/messages/msg%3Aone";
        const string middleXid = "/messagegroups/shared/messages/middle";
        var original = Definition(otherRoot + middleXid, "/messagegroups/shared/messages/msg:one", includePath: true);
        var calls = 0;
        MessageDefinitionReference? observed = null;
        var result = await MessageDefinitionMaterializer.MaterializeAsync(original, (request, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return ValueTask.FromResult(MessageDefinitionSourceResult.Found(new MessageDefinition(
                    Json(reference), request.TargetUri, new Uri(otherRoot),
                    BuiltInRegistryModels.Compile(RegistryModelKind.Message), RegistryPath.Parse(middleXid))));
            }
            observed = request;
            return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(MessageDefinitionSourceStatus.NotFound));
        });

        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(result.IsComplete).IsFalse();
        await Assert.That(result.UnresolvedStatus).IsEqualTo(MessageDefinitionSourceStatus.NotFound);
        var local = observed ?? throw new InvalidOperationException("Expected a local Message source request.");
        await Assert.That(local.ReferenceText).IsEqualTo(reference);
        await Assert.That(local.LocalPath!.ResourceId!.Value).IsEqualTo("msg:one");
        await Assert.That(local.Source.RegistryRoot!.OriginalString).IsEqualTo(otherRoot);
    }

    private static MessageDefinition Definition(string reference, string sourceXid, bool includePath) =>
        new(Json(reference), new Uri(RegistryRoot + sourceXid), new Uri(RegistryRoot),
            BuiltInRegistryModels.Compile(RegistryModelKind.Message),
            includePath ? RegistryPath.Parse(sourceXid) : null);
}
