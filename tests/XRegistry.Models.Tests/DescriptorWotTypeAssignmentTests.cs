// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class DescriptorWotTypeAssignmentTests
{
    [Test]
    public async Task FingerprintHasAStableFramingAndIgnoresPresentationDifferences()
    {
        await Assert.That(Contract("""{"kind":"integer"}"""))
            .IsEqualTo("sha256:cf3752d893a4b2972396965c368d0afd8b7158fdb3544c0e15e5379ae5551b89");
        const string authored = """
            {"envelope":"object","members":{"temp":{"meaning":"caf\u00e9","scale":-0.00,"limit":1000}}}
            """;
        const string reordered = """
            { "members": { "temp": { "limit": 1e3, "scale": 0, "meaning": "caf\u00E9" } },
              "envelope": "\u006fbject" }
            """;
        await Assert.That(Contract(authored)).IsEqualTo(Contract(reordered));
    }

    [Test]
    [Arguments("""{"envelope":"tuple","members":{"pressure":{"type":"number","optional":true,"meaning":"absolute"}}}""")]
    [Arguments("""{"envelope":"object","members":{}}""")]
    [Arguments("""{"envelope":"object","members":{"pressure":{"type":"number","optional":true,"meaning":"absolute"},"quality":{"type":"string","optional":true,"meaning":"confidence"}}}""")]
    [Arguments("""{"envelope":"object","members":{"pressure":{"type":"integer","optional":true,"meaning":"absolute"}}}""")]
    [Arguments("""{"envelope":"object","members":{"pressure":{"type":"number","optional":false,"meaning":"absolute"}}}""")]
    [Arguments("""{"envelope":"object","members":{"pressure":{"type":"number","optional":true,"meaning":"relative"}}}""")]
    public async Task ChangedDeclaredContractGetsItsOwnRevision(string changed)
    {
        const string original = """
            {"envelope":"object","members":{"pressure":{"type":"number","optional":true,"meaning":"absolute"}}}
            """;
        var first = Contract(original);
        var next = RegistryDomainRules.AssignDescriptorWotEventType("example.pressure", Contract(changed), [first]);
        await Assert.That(next).IsEqualTo(new DescriptorWotTypeAssignment("example.pressure.v2", 2, true));
    }

    [Test]
    public async Task FingerprintPreservesArrayOrderAndRejectsNonObjectContracts()
    {
        await Assert.That(Contract("""{"envelope":["label","amount"]}"""))
            .IsNotEqualTo(Contract("""{"envelope":["amount","label"]}"""));
        var failure = await Assert.That(() => Contract("""["payload"]""")).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/contract");
    }

    [Test]
    public async Task AssignsNewContractRevisionsAndReusesPreviousExactFingerprints()
    {
        const string family = "com.example.pressure";
        var first = Fingerprint('a');
        var second = Fingerprint('b');
        var history = new List<string>();
        await Assert.That(RegistryDomainRules.AssignDescriptorWotEventType(family, first, history))
            .IsEqualTo(new DescriptorWotTypeAssignment("com.example.pressure.v1", 1, true));
        await Assert.That(history.Count).IsEqualTo(0);

        history.Add(first);
        await Assert.That(RegistryDomainRules.AssignDescriptorWotEventType(family, first, history))
            .IsEqualTo(new DescriptorWotTypeAssignment("com.example.pressure.v1", 1, false));
        await Assert.That(RegistryDomainRules.AssignDescriptorWotEventType(family, second, history))
            .IsEqualTo(new DescriptorWotTypeAssignment("com.example.pressure.v2", 2, true));
        await Assert.That(history.Count).IsEqualTo(1);

        history.Add(second);
        await Assert.That(RegistryDomainRules.AssignDescriptorWotEventType(family, first, history))
            .IsEqualTo(new DescriptorWotTypeAssignment("com.example.pressure.v1", 1, false));
        await Assert.That(RegistryDomainRules.AssignDescriptorWotEventType(family, second, history))
            .IsEqualTo(new DescriptorWotTypeAssignment("com.example.pressure.v2", 2, false));
    }

    [Test]
    [Arguments("family", "/type")]
    [Arguments("fingerprint", "/contractFingerprint")]
    [Arguments("history", "/revisionHistory/1")]
    [Arguments("duplicate", "/revisionHistory/1")]
    public async Task RejectsInvalidFamilyOrUntrustworthyRevisionHistory(string failureKind, string expectedPath)
    {
        var family = failureKind == "family" ? "example..pressure" : "example.pressure";
        var first = Fingerprint('a');
        var candidate = failureKind == "fingerprint" ? Fingerprint('A') : first;
        var history = failureKind switch
        {
            "history" => new[] { first, "sha256:missing" },
            "duplicate" => new[] { first, first },
            _ => new[] { first },
        };
        var failure = await Assert.That(() => RegistryDomainRules.AssignDescriptorWotEventType(family, candidate, history))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(expectedPath);
    }

    private static string Fingerprint(char digit) => "sha256:" + new string(digit, 64);

    private static string Contract(string json) =>
        RegistryDomainRules.FingerprintDescriptorWotPayloadContract(RegistryJson.Parse(json));
}
