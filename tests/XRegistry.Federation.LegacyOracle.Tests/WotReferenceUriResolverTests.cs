// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;

namespace XRegistry.Federation.Tests;

public class WotReferenceUriResolverTests
{
    [Test]
    public async Task ReferenceResolutionRetriesOccupiedMarkersWithinTheSharedWorkLimit()
    {
        const string reference = "target.json";
        var marker = "xregistry-reference-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes("\nref\n" + reference))).ToLowerInvariant();
        FederationDocument DocumentWithMarkers(string occupied) => new(Encoding.UTF8.GetBytes($$$"""
            {"@context":{"@vocab":"urn:example:",
                         "ref":{"@id":"urn:example:ref","@type":"@id"},
                         "other":{"@id":"urn:example:other","@type":"@id"}},
             "ref":"target.json",
             "other":["https://example.test/occupied#{{{occupied}}}",
                      "https://example.test/occupied#{{{occupied}}}-probe"]}
            """));
        var document = DocumentWithMarkers(marker);
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var measured = new FederationReadBudget();
        var resolved = await LegacyWotJsonLdProbes.ResolveReferenceUriCoreAsync(document, "", "ref", reference,
            uri, contexts, measured, CancellationToken.None);
        await Assert.That(resolved.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/target.json");

        var unoccupiedBudget = new FederationReadBudget();
        var unoccupied = await LegacyWotJsonLdProbes.ResolveReferenceUriCoreAsync(
            DocumentWithMarkers("y" + marker[1..]), "", "ref", reference, uri, contexts, unoccupiedBudget, CancellationToken.None);
        await Assert.That(unoccupied.DocumentUri.AbsoluteUri).IsEqualTo(resolved.DocumentUri.AbsoluteUri);
        await Assert.That(measured.Work).IsGreaterThan(unoccupiedBudget.Work);

        var exact = new FederationReadBudget(new(maxWork: measured.Work));
        var repeated = await LegacyWotJsonLdProbes.ResolveReferenceUriCoreAsync(document, "", "ref", reference,
            uri, contexts, exact, CancellationToken.None);
        await Assert.That(repeated.DocumentUri.AbsoluteUri).IsEqualTo(resolved.DocumentUri.AbsoluteUri);
        await Assert.That(exact.Work).IsEqualTo(measured.Work);

        var below = new FederationReadBudget(new(maxWork: measured.Work - 1));
        var failure = await Assert.That(async () =>
                await LegacyWotJsonLdProbes.ResolveReferenceUriCoreAsync(document, "", "ref", reference,
                    uri, contexts, below, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded marker retries.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var candidateBudget = new FederationReadBudget();
        await Assert.That(ResolveCandidate(document, candidateBudget)).IsEqualTo(resolved);
        var sameLength = new FederationReadBudget();
        await Assert.That(ResolveCandidate(DocumentWithMarkers("y" + marker[1..]), sameLength)).IsEqualTo(resolved);
        await Assert.That(sameLength.Work).IsEqualTo(candidateBudget.Work);
        await Assert.That(ResolveCandidate(document, new(new(maxWork: candidateBudget.Work)))).IsEqualTo(resolved);
        var candidateFailure = await Assert.That(() =>
            ResolveCandidate(document, new(new(maxWork: candidateBudget.Work - 1)))).Throws<FederationException>();
        await Assert.That(candidateFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        WotReferenceUri ResolveCandidate(FederationDocument input, FederationReadBudget budget) =>
            WotJsonLdBaseResolver.ResolveCapturedExpandedReference(input, "", "ref", reference, uri, contexts, budget,
                CancellationToken.None);
    }

    [Test]
    public async Task JsonLdScopedContextInspectionUsesTheSharedWorkLimit()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"device":"http://[fe80::1%251]/api/"},"ref":"#/value"}
            """));
        var uri = new Uri("https://example.test/model.json");
        var baseWork = DefaultJsonLdDocumentBaseWork(uri);
        var budget = new FederationReadBudget(new(maxWork: baseWork + document.Length + 10));

        var failure = await Assert.That(async () =>
                await LegacyWotJsonLdProbes.ResolveReferenceUriCoreAsync(document, "", "ref", "#/value",
                    uri, new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded context inspection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(baseWork + document.Length + 8);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task SourcePointerLongerThanWorkBudgetIsRejectedBeforeTraversal()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""{"ref":"#/value"}"""));
        var uri = new Uri("https://example.test/model.json");
        var baseWork = DefaultJsonLdDocumentBaseWork(uri);
        var budget = new FederationReadBudget(new(maxWork: baseWork + 64));
        var pointer = "/" + new string('x', 2048);

        var failure = await Assert.That(async () =>
                await LegacyWotJsonLdProbes.ResolveReferenceUriCoreAsync(document, pointer, "ref", "#/value",
                    uri, new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded pointer work.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(baseWork + document.Length + 4);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReferenceAndMemberNamesAreChargedBeforeLookup(bool resolveReference)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""{"ref":"#/value"}"""));
        var longInput = new string('x', 2048);
        var uri = new Uri("https://example.test/model.json");
        var baseWork = resolveReference ? DefaultJsonLdDocumentBaseWork(uri) : 0L;
        var budget = new FederationReadBudget(new(maxWork: baseWork + 64));
        var contexts = new Dictionary<Uri, FederationDocument>();

        var failure = await Assert.That(async () =>
        {
            if (resolveReference)
            {
                await LegacyWotJsonLdProbes.ResolveReferenceUriCoreAsync(document, "", "ref", longInput,
                    uri, contexts, budget, CancellationToken.None);
            }
            else
            {
                await LegacyWotJsonLdProbes.ExpandLegacyMemberIriAsync(document, "", longInput, uri, contexts, budget,
                    CancellationToken.None);
            }
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded lookup work.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(baseWork + document.Length + 4);
        await Assert.That(budget.Requests).IsEqualTo(0L);
        if (!resolveReference)
        {
            var candidateBudget = new FederationReadBudget(new(maxWork: document.Length + 64));
            var candidate = await Assert.That(() => WotJsonLdBaseResolver.ExpandAuthoredMemberIri(
                document, "", longInput, uri, contexts, candidateBudget, CancellationToken.None)).Throws<FederationException>();
            await Assert.That(candidate!.Code).IsEqualTo(failure.Code);
            await Assert.That(candidateBudget.Work).IsLessThan(budget.Work);
        }
    }

    private static long DefaultJsonLdDocumentBaseWork(Uri uri) =>
        2L + uri.OriginalString.Length + 2L * uri.AbsoluteUri.Length;
}
