// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class FederationDocumentUrlReferenceTests
{
    [Test]
    [Arguments("/documents/api.json", false)]
    [Arguments("//documents.example/api.json", false)]
    [Arguments("//[::1]/api.json", false)]
    [Arguments("//[v1.a:~]/api.json", false)]
    [Arguments("relative%2Ejson?part=%25", false)]
    [Arguments("?revision=1", false)]
    [Arguments("https://documents.example/api.json", true)]
    [Arguments("https://[v1.a:~]/api.json", true)]
    [Arguments("https://documents.example:65536/api.json", true)]
    [Arguments("urn:example:api", true)]
    [Arguments("https://@documents.example/api.json", true)]
    public async Task DocumentUrlsUseAuthoredRfcReferenceSyntaxAndSchemeClassification(
        string reference, bool absolute)
    {
        await Assert.That(FederationJson.DocumentUrlReference(reference, new(), CancellationToken.None))
            .IsEqualTo(absolute);
    }

    [Test]
    [Arguments("//documents.example:port/api.json")]
    [Arguments("//[::1]:port/api.json")]
    [Arguments("//[v1.]/api.json")]
    [Arguments("//u@@documents.example/api.json")]
    [Arguments("relative%2G.json")]
    [Arguments("api document.json")]
    [Arguments("https://[::1/api.json")]
    [Arguments("api-\u00e9.json")]
    public async Task MalformedCoreDocumentUrlsAreRejected(string reference)
    {
        var error = await Assert.That(() => FederationJson.DocumentUrlReference(reference, new(), CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid URL rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("https://user@documents.example/api.json")]
    [Arguments("//user@documents.example/api.json")]
    [Arguments("//%40@documents.example/api.json")]
    public async Task DocumentUrlAuthorityCredentialsAreDeniedForAbsoluteAndRelativeReferences(string reference)
    {
        var error = await Assert.That(() => FederationJson.DocumentUrlReference(reference, new(), CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected credential rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    [Test]
    public async Task DocumentUrlSyntaxValidationReservesWorkBeforeParsingAndHonorsCancellation()
    {
        var reference = "https://documents.example/" + new string('a', 256);
        var required = 1L + reference.Length;
        var insufficient = new FederationReadBudget(new FederationReadLimits(maxWork: required - 1));
        var error = await Assert.That(() =>
                FederationJson.DocumentUrlReference(reference, insufficient, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected work limit rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(insufficient.Work).IsEqualTo(0L);

        var exact = new FederationReadBudget(new FederationReadLimits(maxWork: required));
        await Assert.That(FederationJson.DocumentUrlReference(reference, exact, CancellationToken.None)).IsTrue();
        await Assert.That(exact.Work).IsEqualTo(required);

        var canceled = new FederationReadBudget();
        await Assert.That(() => FederationJson.DocumentUrlReference(reference, canceled,
            new CancellationToken(canceled: true))).Throws<OperationCanceledException>();
        await Assert.That(canceled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task AbsoluteDocumentLocationSyntaxIsBudgetedWithoutRequiringRuntimeRepresentation()
    {
        const string reference = "https://[v1.a:~]/documents/api.json";
        var required = 1L + reference.Length;
        var insufficient = new FederationReadBudget(new FederationReadLimits(maxWork: required - 1));
        var error = await Assert.That(() =>
                FederationJson.DocumentAbsoluteReference(reference, insufficient, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected work limit rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(insufficient.Work).IsEqualTo(0L);

        var exact = new FederationReadBudget(new FederationReadLimits(maxWork: required));
        FederationJson.DocumentAbsoluteReference(reference, exact, CancellationToken.None);
        await Assert.That(exact.Work).IsEqualTo(required);
    }
}
