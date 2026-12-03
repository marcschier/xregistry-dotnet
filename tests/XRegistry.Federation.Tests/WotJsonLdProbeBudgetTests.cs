// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class WotJsonLdProbeBudgetTests
{
    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ExpandedProjectionTypesReserveHashWorkBeforeInsertion(int delta)
    {
        var type = "urn:test:" + new string('x', 2048);
        var types = new HashSet<string>(StringComparer.Ordinal);
        var budget = new FederationReadBudget(new(maxWork: type.Length + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    WotJsonLdBaseResolver.AddProjectionType(types, type, budget))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded type hashing.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(0L);
            await Assert.That(types.Count).IsEqualTo(0);
        }
        else
        {
            WotJsonLdBaseResolver.AddProjectionType(types, type, budget);
            await Assert.That(types.Contains(type)).IsTrue();
            await Assert.That(budget.Work).IsEqualTo((long)type.Length);
        }
    }

    [Test]
    public async Task JsonLdParsingReservesDocumentBytesBeforeReading()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            "{\"data\":\"" + new string('x', 2048) + "\"}"));
        var budget = new FederationReadBudget(new(maxWork: document.Length - 1));

        var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
                    new Uri("https://example.test/model.json"), new Dictionary<Uri, FederationDocument>(), budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded JSON parsing.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(0L);
        var candidateBudget = new FederationReadBudget(new(maxWork: document.Length - 1));
        var candidateFailure = await Assert.That(() => WotJsonLdBaseResolver.DiscoverExpandedReferences(document,
            new Uri("https://example.test/model.json"), new Dictionary<Uri, FederationDocument>(), candidateBudget,
            CancellationToken.None)).Throws<FederationException>();
        await Assert.That(candidateFailure!.Code).IsEqualTo(failure.Code);
        await Assert.That(candidateBudget.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task JsonLdDocumentBaseReservesUriValidationWork(bool explicitBase, int delta)
    {
        var uri = new Uri("https://EXAMPLE.test:443/" + new string('x', 2048));
        var authoredBase = explicitBase ? "https://BASE.test:443/" + new string('y', 2048) : null;
        var document = new FederationDocument(Encoding.UTF8.GetBytes("{}"), documentBase: authoredBase);
        var prefixWork = 1L + uri.OriginalString.Length + uri.AbsoluteUri.Length;
        var requiredWork = prefixWork + 1L + (explicitBase ? 2L * authoredBase!.Length : uri.AbsoluteUri.Length);
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded document-base work.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(prefixWork);
        }
        else
        {
            var resolved = WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, budget, CancellationToken.None);
            var expected = explicitBase ? new Uri(authoredBase!).AbsoluteUri : uri.AbsoluteUri;
            await Assert.That(resolved.AbsoluteUri).IsEqualTo(expected);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var beforeValidation = new FederationReadBudget(new(maxWork: uri.OriginalString.Length));
        var earlyFailure = await Assert.That(() =>
                WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, beforeValidation, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected rejection before URI validation.");
        await Assert.That(earlyFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeValidation.Work).IsEqualTo(0L);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task RepeatedJsonLdDocumentBaseValidationConsumesCumulativeWork()
    {
        var uri = new Uri("https://example.test/" + new string('x', 2048));
        var document = new FederationDocument(Encoding.UTF8.GetBytes("{}"));
        var prefixWork = 1L + uri.OriginalString.Length + uri.AbsoluteUri.Length;
        var requiredWork = prefixWork + 1L + uri.AbsoluteUri.Length;
        var budget = new FederationReadBudget(new(maxWork: 2L * requiredWork - 1));

        _ = WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, budget, CancellationToken.None);
        var failure = await Assert.That(() =>
                WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative document-base work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(requiredWork + prefixWork);

        var exact = new FederationReadBudget(new(maxWork: 2L * requiredWork));
        _ = WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, exact, CancellationToken.None);
        _ = WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, exact, CancellationToken.None);
        await Assert.That(exact.Work).IsEqualTo(2L * requiredWork);
    }

    [Test]
    [Arguments("relative-document", FederationErrorCode.InvalidPackage)]
    [Arguments("relative-base", FederationErrorCode.InvalidPackage)]
    [Arguments("scoped-document", FederationErrorCode.UnsupportedOperation)]
    [Arguments("scoped-base", FederationErrorCode.UnsupportedOperation)]
    public async Task JsonLdDocumentBasePreservesUriIdentityChecks(string kind, FederationErrorCode expected)
    {
        var uri = kind switch
        {
            "relative-document" => new Uri("relative.json", UriKind.Relative),
            "scoped-document" => new Uri("http://[fe80::1%251]/model.json"),
            _ => new Uri("https://example.test/model.json")
        };
        var authoredBase = kind switch
        {
            "relative-base" => "relative.json",
            "scoped-base" => "http://[fe80::1%251]/base.json",
            _ => null
        };
        var document = new FederationDocument(Encoding.UTF8.GetBytes("{}"), documentBase: authoredBase);

        var failure = await Assert.That(() =>
                WotJsonLdBaseResolver.JsonLdDocumentBase(document, uri, new(), CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid document-base identity.");
        await Assert.That(failure.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task ReferenceResolutionReservesDocumentUriWorkBeforeParsing()
    {
        var uri = new Uri("https://example.test/" + new string('x', 2048));
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""{"ref":"#/value"}"""));
        var budget = new FederationReadBudget(new(maxWork: 64));

        var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref", "#/value",
                    uri, new Dictionary<Uri, FederationDocument>(), budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded document URI work.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ContextSnapshotReservesUriConversionAndLookupWork(int delta)
    {
        var uri = new Uri("https://example.test/" + new string('x', 2048));
        var document = new FederationDocument(Encoding.UTF8.GetBytes("{}"));
        var contexts = new Dictionary<Uri, FederationDocument> { [uri] = document };
        var capturedWork = 1L + uri.OriginalString.Length + uri.AbsoluteUri.Length;
        var requiredWork = capturedWork + 1L + 2L * uri.AbsoluteUri.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded context snapshot work.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(capturedWork);
        }
        else
        {
            var snapshot = WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, budget, CancellationToken.None);
            var found = snapshot.TryGetValue(uri, out var retained);
            await Assert.That(snapshot.Count).IsEqualTo(1);
            await Assert.That(found).IsTrue();
            await Assert.That(ReferenceEquals(retained, document)).IsTrue();
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var beforeConversion = new FederationReadBudget(new(maxWork: uri.OriginalString.Length));
        var conversionFailure = await Assert.That(() =>
                WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, beforeConversion, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected rejection before URI conversion.");
        await Assert.That(conversionFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeConversion.Work).IsEqualTo(1L);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);

        var emptyBudget = new FederationReadBudget();
        await Assert.That(() =>
                WotJsonLdBaseResolver.SnapshotProjectionContexts(new Dictionary<Uri, FederationDocument>(),
                    emptyBudget, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(emptyBudget.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task RepeatedContextSnapshotsConsumeCumulativeWork()
    {
        var uri = new Uri("https://example.test/" + new string('x', 2048));
        var contexts = new Dictionary<Uri, FederationDocument>
        {
            [uri] = new FederationDocument(Encoding.UTF8.GetBytes("{}"))
        };
        var capturedWork = 1L + uri.OriginalString.Length + uri.AbsoluteUri.Length;
        var requiredWork = capturedWork + 1L + 2L * uri.AbsoluteUri.Length;
        var budget = new FederationReadBudget(new(maxWork: 2L * requiredWork - 1));

        _ = WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, budget, CancellationToken.None);
        var failure = await Assert.That(() =>
                WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative context work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(requiredWork + capturedWork);

        var exact = new FederationReadBudget(new(maxWork: 2L * requiredWork));
        _ = WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, exact, CancellationToken.None);
        _ = WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, exact, CancellationToken.None);
        await Assert.That(exact.Work).IsEqualTo(2L * requiredWork);
    }

    [Test]
    public async Task ContextSnapshotsRejectDuplicateNormalizedUris()
    {
        var comparer = EqualityComparer<Uri>.Create(
            (left, right) => StringComparer.Ordinal.Equals(left?.OriginalString, right?.OriginalString),
            uri => StringComparer.Ordinal.GetHashCode(uri.OriginalString));
        var contexts = new Dictionary<Uri, FederationDocument>(comparer)
        {
            [new Uri("https://EXAMPLE.test:443/context")] = new FederationDocument(Encoding.UTF8.GetBytes("{}")),
            [new Uri("https://example.test/context")] = new FederationDocument(Encoding.UTF8.GetBytes("{}"))
        };

        var failure = await Assert.That(() =>
                WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, new(), CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected duplicate context URI rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task CapturedContextSourceReusesExactJsonWithRetainedBase()
    {
        var uri = new Uri("https://example.test/requested/context");
        var retainedBase = new Uri("https://example.test/effective/context");
        var document = new FederationDocument(
            """{"@context":{"name":"2026-01-02T03:04:05.000+01:00","value":1.2300e+12}}"""u8,
            documentBase: retainedBase.AbsoluteUri);
        var budget = new FederationReadBudget(new(maxObjects: 1));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument> { [uri] = document }, budget, CancellationToken.None);

        var first = source.Load(uri, CancellationToken.None);
        var second = source.Load(uri, CancellationToken.None);

        await Assert.That(first.Base).IsEqualTo(retainedBase);
        await Assert.That(second.Base).IsEqualTo(retainedBase);
        await Assert.That(second.Context.GetProperty("name").GetString()).IsEqualTo("2026-01-02T03:04:05.000+01:00");
        await Assert.That(second.Context.GetProperty("value").GetRawText()).IsEqualTo("1.2300e+12");
        await Assert.That(budget.BytesRead).IsEqualTo((long)document.Length);
        await Assert.That(budget.ObjectsRead).IsEqualTo(1L);
    }

    [Test]
    public async Task CapturedContextSourceRejectsUnavailableDocumentsWithoutAcquisition()
    {
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        var uri = new Uri("https://example.test/not-captured");

        var failure = await Assert.That(() => source.Load(uri, CancellationToken.None)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(budget.BytesRead).IsEqualTo(0L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task CapturedContextSourceRejectsDocumentWithoutContext()
    {
        var uri = new Uri("https://example.test/context");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument> { [uri] = new("""{"name":"not a context"}"""u8) },
            budget, CancellationToken.None);

        var failure = await Assert.That(() => source.Load(uri, CancellationToken.None)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task CapturedContextSourceChecksObjectSizeBeforeReading()
    {
        var uri = new Uri("https://example.test/context");
        var json = """{"@context":null}"""u8.ToArray();
        var document = new FederationDocument(json);
        var budget = new FederationReadBudget(new(maxObjectBytes: json.Length - 1));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument> { [uri] = document }, budget, CancellationToken.None);

        var failure = await Assert.That(() => source.Load(uri, CancellationToken.None)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.BytesRead).IsEqualTo(0L);
        await Assert.That(budget.ObjectsRead).IsEqualTo(0L);
    }

    [Test]
    public async Task CapturedContextSourceChecksCancellationBeforeReading()
    {
        var uri = new Uri("https://example.test/context");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument> { [uri] = new("""{"@context":null}"""u8) },
            budget, CancellationToken.None);

        await Assert.That(() => source.Load(uri, new CancellationToken(true))).Throws<OperationCanceledException>();
        await Assert.That(budget.BytesRead).IsEqualTo(0L);
        var (_, context) = source.Load(uri, CancellationToken.None);
        await Assert.That(context.GetRawText()).IsEqualTo("null");
    }

    [Test]
    public async Task CapturedContextLayersUseEffectiveRemoteBasesInOrder()
    {
        var documentBase = new Uri("https://example.test/entry/td.json");
        var remote = new Uri("https://example.test/entry/root.json");
        var effective = new Uri("https://example.test/retained/root.json");
        var child = new Uri("https://example.test/retained/child.json");
        var budget = new FederationReadBudget(new(maxObjects: 2, maxHops: 2));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>
            {
                [remote] = new("""{"@context":[{"a":"urn:a"},"child.json"]}"""u8, documentBase: effective.AbsoluteUri),
                [child] = new("""{"@context":{"b":"urn:b"}}"""u8)
            }, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""[{"local":"urn:local"},"root.json",null,"root.json"]""");
        var layers = new List<WotJsonLdBaseResolver.CapturedContextLayer>();

        source.VisitLayers(authored.RootElement, documentBase, layers.Add, CancellationToken.None);

        string[] expected = ["""{"local":"urn:local"}""", """{"a":"urn:a"}""", """{"b":"urn:b"}""",
            "null", """{"a":"urn:a"}""", """{"b":"urn:b"}"""];
        await Assert.That(layers.Count).IsEqualTo(expected.Length);
        for (var index = 0; index < expected.Length; index++)
        {
            await Assert.That(layers[index].Context.GetRawText()).IsEqualTo(expected[index]);
            await Assert.That(layers[index].Base).IsEqualTo(index switch { 0 or 3 => documentBase, 1 or 4 => effective, _ => child });
            await Assert.That(layers[index].IsRemote).IsEqualTo(index is not (0 or 3));
        }
        await Assert.That(budget.ObjectsRead).IsEqualTo(2L);
    }

    [Test]
    [Arguments(1, FederationErrorCode.LimitExceeded)]
    [Arguments(3, FederationErrorCode.InvalidPackage)]
    public async Task CapturedContextLayersRejectHopOverflowAndCycles(int maxHops, FederationErrorCode expected)
    {
        var first = new Uri("https://example.test/first");
        var second = new Uri("https://example.test/second");
        var budget = new FederationReadBudget(new(maxHops: maxHops));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>
            {
                [first] = new("""{"@context":"second"}"""u8),
                [second] = new("""{"@context":"first"}"""u8)
            }, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("\"first\"");
        var layers = new List<WotJsonLdBaseResolver.CapturedContextLayer>();

        var failure = await Assert.That(() =>
            source.VisitLayers(authored.RootElement, first, layers.Add, CancellationToken.None)).Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(expected);
        await Assert.That(layers).IsEmpty();
        await Assert.That(budget.ObjectsRead).IsEqualTo(maxHops == 1 ? 1L : 2L);
    }

    [Test]
    public async Task CapturedContextLayersStopBeforeLoadingAfterCancellation()
    {
        var uri = new Uri("https://example.test/context");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument> { [uri] = new("""{"@context":null}"""u8) },
            budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""[{},"context"]""");
        using var cancellation = new CancellationTokenSource();

        await Assert.That(() => source.VisitLayers(authored.RootElement, uri, _ => cancellation.Cancel(), cancellation.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(budget.ObjectsRead).IsEqualTo(0L);
    }

    [Test]
    public async Task CapturedContextImportMergesUnderContainingContextWithLocalPrecedence()
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var imported = new Uri("https://example.test/entry/imported.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>
            {
                [imported] = new("""{"@context":{"name":"urn:remote","retained":"urn:retained","@language":"en"}}"""u8,
                    documentBase: "https://example.test/cache/imported.json")
            }, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""{"@import":"imported.json","name":null,"@language":"fr"}""");
        var layers = new List<WotJsonLdBaseResolver.CapturedContextLayer>();

        source.VisitLayers(authored.RootElement, uri, layers.Add, CancellationToken.None);

        var layer = layers.Single();
        var definitions = layer.Definitions ?? throw new InvalidOperationException("Expected merged definitions.");
        await Assert.That(layer.Base).IsEqualTo(uri);
        await Assert.That(layer.IsRemote).IsFalse();
        await Assert.That(definitions.Count).IsEqualTo(3);
        await Assert.That(definitions["name"].ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(definitions["retained"].GetString()).IsEqualTo("urn:retained");
        await Assert.That(definitions["@language"].GetString()).IsEqualTo("fr");
        await Assert.That(budget.ObjectsRead).IsEqualTo(1L);
    }

    [Test]
    [Arguments("""{"@import":null}""", """{"@context":{}}""", 0)]
    [Arguments("""{"@import":"imported.json"}""", """{"@context":[]}""", 1)]
    [Arguments("""{"@import":"imported.json"}""", """{"@context":{"@import":"unavailable.json"}}""", 1)]
    public async Task CapturedContextImportRejectsInvalidDeclarationsWithoutApplyingLayer(
        string authoredJson, string importedJson, int expectedReads)
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var imported = new Uri("https://example.test/entry/imported.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument> { [imported] = new(Encoding.UTF8.GetBytes(importedJson)) },
            budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(authoredJson);
        var layers = new List<WotJsonLdBaseResolver.CapturedContextLayer>();

        var failure = await Assert.That(() =>
            source.VisitLayers(authored.RootElement, uri, layers.Add, CancellationToken.None)).Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(layers).IsEmpty();
        await Assert.That(budget.ObjectsRead).IsEqualTo((long)expectedReads);
    }

    [Test]
    public async Task ContextDefaultsKeepDocumentBaseAcrossRemoteLayersAndRestoreItOnReset()
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var remote = new Uri("https://example.test/entry/context.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>
            {
                [remote] = new("""{"@context":{"@base":"https://other.example/","@language":"en-GB","@direction":"rtl"}}"""u8)
            }, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(
            """[{"@base":"/alternate/"},"context.json",{"@base":null,"@language":null,"@direction":"ltr"},null]""");
        var defaults = new WotJsonLdBaseResolver.ContextDefaults(uri);
        var states = new List<WotJsonLdBaseResolver.ContextDefaults>();

        source.VisitLayers(authored.RootElement, uri, layer =>
        {
            defaults = defaults.Apply(layer, budget, CancellationToken.None);
            states.Add(defaults);
        }, CancellationToken.None);

        await Assert.That(states.Count).IsEqualTo(4);
        await Assert.That(states[1].Base).IsEqualTo(new Uri("https://example.test/alternate/"));
        await Assert.That(states[1].Language).IsEqualTo("en-GB");
        await Assert.That(states[1].Direction).IsEqualTo("rtl");
        await Assert.That(states[2].Base).IsNull();
        await Assert.That(states[2].Language).IsNull();
        await Assert.That(states[2].Direction).IsEqualTo("ltr");
        await Assert.That(states[3].Base).IsEqualTo(uri);
        await Assert.That(states[3].Language).IsNull();
        await Assert.That(states[3].Direction).IsNull();
    }

    [Test]
    [Arguments("""[{"@base":null},{"@base":"child/"}]""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"@base":1}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"@base":"https://name:password@example.test/"}""", FederationErrorCode.PolicyDenied)]
    [Arguments("""{"@language":"not_a_tag"}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"@direction":"RTL"}""", FederationErrorCode.InvalidPackage)]
    public async Task ContextDefaultsRejectInvalidDeclarations(string context, FederationErrorCode expected)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(context);
        var defaults = new WotJsonLdBaseResolver.ContextDefaults(uri);

        var failure = await Assert.That(() =>
            source.VisitLayers(authored.RootElement, uri,
                layer => defaults = defaults.Apply(layer, budget, CancellationToken.None), CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(expected);
    }

    [Test]
    [Arguments("@id", false, false, "@id")]
    [Arguments("@future", true, true, null)]
    [Arguments("alias", false, false, "@id")]
    [Arguments("member", true, true, "urn:mapped")]
    [Arguments("member", false, true, "https://example.test/entry/member")]
    [Arguments("disabled", true, true, null)]
    [Arguments("ex:item", true, false, "urn:example:item")]
    [Arguments("notPrefix:item", true, false, "notPrefix:item")]
    [Arguments("ex://authority/item", true, false, "ex://authority/item")]
    [Arguments("_:blank", true, true, "_:blank")]
    [Arguments("unmapped", true, true, "urn:vocab:unmapped")]
    [Arguments("unmapped", false, false, "unmapped")]
    public async Task ExpandContextIriKeepsKeywordTermPrefixAndBasePrecedence(string value,
        bool useVocabulary, bool documentRelative, string? expected)
    {
        var terms = new Dictionary<string, WotJsonLdBaseResolver.ContextIriMapping>(StringComparer.Ordinal)
        {
            ["alias"] = new("@id"),
            ["member"] = new("urn:mapped"),
            ["disabled"] = new(null),
            ["ex"] = new("urn:example:", Prefix: true),
            ["notPrefix"] = new("urn:not-prefix:")
        };
        var budget = new FederationReadBudget();

        var actual = WotJsonLdBaseResolver.ExpandContextIri(value, terms, "urn:vocab:",
            new Uri("https://example.test/entry/td.json"), useVocabulary, documentRelative, budget, CancellationToken.None);

        await Assert.That(actual).IsEqualTo(expected);
    }

    [Test]
    public async Task ExpandContextIriChargesMappedOutputBeforeConcatenating()
    {
        var terms = new Dictionary<string, WotJsonLdBaseResolver.ContextIriMapping>(StringComparer.Ordinal)
        {
            ["ex"] = new("urn:example:", Prefix: true)
        };
        var measured = new FederationReadBudget();
        await Assert.That(Expand(measured, CancellationToken.None)).IsEqualTo("urn:example:item");
        var exact = new FederationReadBudget(new(maxWork: measured.Work));
        await Assert.That(Expand(exact, CancellationToken.None)).IsEqualTo("urn:example:item");
        var below = new FederationReadBudget(new(maxWork: measured.Work - 1));
        var failure = await Assert.That(() => Expand(below, CancellationToken.None)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(below.Work).IsLessThan(exact.Work);
        var cancelled = new FederationReadBudget();
        await Assert.That(() => Expand(cancelled, new CancellationToken(true))).Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);

        string? Expand(FederationReadBudget budget, CancellationToken token) =>
            WotJsonLdBaseResolver.ExpandContextIri("ex:item", terms, null, null, useVocabulary: true,
                documentRelative: false, budget, token);
    }

    [Test]
    public async Task ContextTermsResolveForwardDependenciesAndPreserveInheritedMappings()
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            [{"@vocab":"../terms/","first":"second","second":"ex:item","ex":"urn:example:",
              "implicit":{},"id":"@id","removed":"urn:retained","ex:name":{},
              "nonPrefix":{"@id":"urn:other:"},"nonPrefix:name":{}},
             {"removed":null,"@vocab":null,"extra":{"@id":"urn:x","@prefix":true}},null]
            """);
        var terms = new WotJsonLdBaseResolver.ContextTerms();
        var states = new List<WotJsonLdBaseResolver.ContextTerms>();
        source.VisitLayers(authored.RootElement, uri, layer =>
        {
            terms = terms.Apply(layer, uri, budget, CancellationToken.None);
            states.Add(terms);
        }, CancellationToken.None);

        await Assert.That(states[0].Vocabulary).IsEqualTo("https://example.test/terms/");
        await Assert.That(states[0].Mappings["first"].Iri).IsEqualTo("urn:example:item");
        await Assert.That(states[0].Mappings["ex:name"].Iri).IsEqualTo("urn:example:name");
        await Assert.That(states[0].Mappings["nonPrefix"].Prefix).IsFalse();
        await Assert.That(states[0].Mappings["nonPrefix:name"].Iri).IsEqualTo("urn:other:name");
        await Assert.That(states[0].Mappings["implicit"].Iri).IsEqualTo("https://example.test/terms/implicit");
        await Assert.That(states[0].Mappings["id"].Iri).IsEqualTo("@id");
        await Assert.That(states[0].Mappings["removed"].Iri).IsEqualTo("urn:retained");
        await Assert.That(states[1].Vocabulary).IsNull();
        await Assert.That(states[1].Mappings["removed"].Iri).IsNull();
        await Assert.That(states[1].Mappings["extra"].Prefix).IsTrue();
        await Assert.That(states[1].Mappings["first"].Iri).IsEqualTo("urn:example:item");
        await Assert.That(states[2].Mappings).IsEmpty();
    }

    [Test]
    [Arguments("""{"a":"b","b":"a"}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"a":"b","b":"c","c":"urn:c"}""", 1, FederationErrorCode.LimitExceeded)]
    [Arguments("""{"a":{}}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"a":"@context"}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"ex:x":"urn:unrelated","ex":"urn:example:"}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"a":{"@id":"@id","@prefix":true}}""", 64, FederationErrorCode.InvalidPackage)]
    public async Task ContextTermsRejectInvalidMappingsAndBoundDependencyDepth(
        string context, int depth, FederationErrorCode expected)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxDepth: depth));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(context);
        var original = new WotJsonLdBaseResolver.ContextTerms();

        var failure = await Assert.That(() => source.VisitLayers(authored.RootElement, uri,
            layer => _ = original.Apply(layer, uri, budget, CancellationToken.None), CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(expected);
        await Assert.That(original.Mappings).IsEmpty();
    }

    [Test]
    public async Task ContextTermsRetainReverseContainerAndExpandedTypeMappings()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"incoming":{"@reverse":"ex:relation","@container":"@index","@type":"@id"},
             "typed":{"@id":"ex:value","@type":"datatype"},"datatype":"ex:datatype","ex":"urn:example:"}
            """);
        var terms = new WotJsonLdBaseResolver.ContextTerms();
        source.VisitLayers(authored.RootElement, uri,
            layer => terms = terms.Apply(layer, uri, budget, CancellationToken.None), CancellationToken.None);

        var incoming = terms.Mappings["incoming"];
        await Assert.That(incoming.Iri).IsEqualTo("urn:example:relation");
        await Assert.That(incoming.Reverse).IsTrue();
        await Assert.That(incoming.Container).IsEqualTo(WotJsonLdBaseResolver.ContextContainer.Index);
        await Assert.That(incoming.Type).IsEqualTo("@id");
        var typed = terms.Mappings["typed"];
        await Assert.That(typed.Reverse).IsFalse();
        await Assert.That(typed.Iri).IsEqualTo("urn:example:value");
        await Assert.That(typed.Type).IsEqualTo("urn:example:datatype");
    }

    [Test]
    [Arguments("""{"p":{"@id":null,"@reverse":"urn:p"}}""")]
    [Arguments("""{"p":{"@nest":"@nest","@reverse":"urn:p"}}""")]
    [Arguments("""{"p":{"@reverse":null}}""")]
    [Arguments("""{"p":{"@reverse":"@id"}}""")]
    [Arguments("""{"p":{"@reverse":"urn:p","@container":["@set"]}}""")]
    [Arguments("""{"p":{"@id":"urn:p","@type":"@list"}}""")]
    [Arguments("""{"p":{"@id":"urn:p","@type":null}}""")]
    [Arguments("""{"p":{"@id":"urn:p","@type":"_:blank"}}""")]
    public async Task ContextTermsRejectInvalidReverseAndCoercionDefinitions(string context)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(context);
        var terms = new WotJsonLdBaseResolver.ContextTerms();
        var failure = await Assert.That(() => source.VisitLayers(authored.RootElement, uri,
            layer => terms = terms.Apply(layer, uri, budget, CancellationToken.None), CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(terms.Mappings).IsEmpty();
    }

    [Test]
    public async Task ContextTermsRetainContainerCombinationsAndAuthoredIndexTerm()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"entries":{"@id":"urn:entries","@container":["@set","@index","@graph"],"@index":"name"},
             "types":{"@id":"urn:types","@container":"@type"},
             "labels":{"@id":"urn:labels","@container":["@language","@set"],"@language":null,"@direction":"rtl","@nest":"nested"},
             "typed":{"@id":"urn:typed","@type":"@id","@language":"en","@direction":"ltr"},"name":"urn:name"}
            """);
        var terms = new WotJsonLdBaseResolver.ContextTerms();
        source.VisitLayers(authored.RootElement, uri,
            layer => terms = terms.Apply(layer, uri, budget, CancellationToken.None), CancellationToken.None);

        var entries = terms.Mappings["entries"];
        await Assert.That(entries.Container).IsEqualTo(WotJsonLdBaseResolver.ContextContainer.Set |
            WotJsonLdBaseResolver.ContextContainer.Index | WotJsonLdBaseResolver.ContextContainer.Graph);
        await Assert.That(entries.Index).IsEqualTo("name");
        await Assert.That(terms.Mappings["types"].Type).IsEqualTo("@id");
        await Assert.That(terms.Mappings["labels"].Container).IsEqualTo(WotJsonLdBaseResolver.ContextContainer.Language |
            WotJsonLdBaseResolver.ContextContainer.Set);
        var labels = terms.Mappings["labels"];
        await Assert.That(labels.Language.IsSpecified).IsTrue();
        await Assert.That(labels.Language.Value).IsNull();
        await Assert.That(labels.Direction.Value).IsEqualTo("rtl");
        await Assert.That(labels.Nest).IsEqualTo("nested");
        await Assert.That(terms.Mappings["typed"].Language.IsSpecified).IsFalse();
        await Assert.That(terms.Mappings["typed"].Direction.IsSpecified).IsFalse();
    }

    [Test]
    [Arguments("""{"@container":[]}""")]
    [Arguments("""{"@container":["@graph","@id","@index"]}""")]
    [Arguments("""{"@container":["@set","@list"]}""")]
    [Arguments("""{"@container":["@id","@id"]}""")]
    [Arguments("""{"@container":"@type","@type":"urn:datatype"}""")]
    [Arguments("""{"@container":"@set","@index":"urn:name"}""")]
    [Arguments("""{"@container":"@index","@index":"@id"}""")]
    [Arguments("""{"@direction":"RTL"}""")]
    [Arguments("""{"@language":5}""")]
    [Arguments("""{"@nest":"@id"}""")]
    public async Task ContextTermsRejectInvalidContainerIndexAndTextMetadata(string definition)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("{\"@vocab\":\"urn:example:\",\"entry\":" + definition + "}");
        var terms = new WotJsonLdBaseResolver.ContextTerms();
        var failure = await Assert.That(() => source.VisitLayers(authored.RootElement, uri,
            layer => terms = terms.Apply(layer, uri, budget, CancellationToken.None), CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(terms.Mappings).IsEmpty();
    }

    [Test]
    public async Task ContextTermsRetainProtectionAcrossEquivalentRedefinition()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            [{"@protected":true,"kept":"urn:kept","free":{"@id":"urn:free","@protected":false}},
             {"kept":{"@id":"urn:kept","@protected":false},"free":"urn:updated"}]
            """);
        var terms = new WotJsonLdBaseResolver.ContextTerms();
        source.VisitLayers(authored.RootElement, uri,
            layer => terms = terms.Apply(layer, uri, budget, CancellationToken.None), CancellationToken.None);

        await Assert.That(terms.Mappings["kept"].Protected).IsTrue();
        await Assert.That(terms.Mappings["kept"].Iri).IsEqualTo("urn:kept");
        await Assert.That(terms.Mappings["free"].Iri).IsEqualTo("urn:updated");
        await Assert.That(terms.Mappings["free"].Protected).IsFalse();
    }

    [Test]
    [Arguments("""{"term":{"@id":"urn:term","@language":"fr"}}""", false)]
    [Arguments("""{"term":{"@id":"urn:term","@language":"fr"}}""", true)]
    [Arguments("null", false)]
    [Arguments("null", true)]
    public async Task ContextTermsOnlyOverrideProtectedMetadataOrResetWhenAllowed(string replacement, bool allowOverride)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var initial = JsonDocument.Parse("""{"term":{"@id":"urn:term","@language":"en","@protected":true}}""");
        using var next = JsonDocument.Parse(replacement);
        var terms = new WotJsonLdBaseResolver.ContextTerms();
        source.VisitLayers(initial.RootElement, uri,
            layer => terms = terms.Apply(layer, uri, budget, CancellationToken.None), CancellationToken.None);

        if (!allowOverride)
        {
            var failure = await Assert.That(ApplyNext).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(terms.Mappings["term"].Language.Value).IsEqualTo("en");
            return;
        }

        ApplyNext();
        if (next.RootElement.ValueKind == JsonValueKind.Null)
        {
            await Assert.That(terms.Mappings).IsEmpty();
        }
        else
        {
            await Assert.That(terms.Mappings["term"].Language.Value).IsEqualTo("fr");
            await Assert.That(terms.Mappings["term"].Protected).IsFalse();
        }

        void ApplyNext() => source.VisitLayers(next.RootElement, uri,
            layer => terms = terms.Apply(layer, uri, budget, CancellationToken.None, overrideProtected: allowOverride),
            CancellationToken.None);
    }

    [Test]
    public async Task ActiveContextAppliesPropertyAndTypeScopesWithTheirDifferentRules()
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var root = new Uri("https://example.test/entry/root.json");
        var scoped = new Uri("https://example.test/effective/scoped.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(new Dictionary<Uri, FederationDocument>
        {
            [root] = new("""{"@context":{"type":{"@id":"urn:type","@context":"scoped.json"}}}"""u8,
                documentBase: "https://example.test/effective/root.json"),
            [scoped] = new("""{"@context":{"remote":"urn:remote"}}"""u8)
        }, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            [{"term":{"@id":"urn:original","@protected":true},
              "property":{"@id":"urn:property","@context":{"term":"urn:property-value"}},
              "inlineType":{"@id":"urn:inline","@context":{"inline":"urn:inline-value"}}},"root.json"]
            """);
        var original = new WotJsonLdBaseResolver.ActiveContext(uri)
            .Apply(authored.RootElement, uri, source, budget, CancellationToken.None);

        var property = original.ApplyScope(original.Terms.Mappings["property"].Scope!.Value,
            source, budget, propertyScope: true, CancellationToken.None);
        var type = original.ApplyScope(original.Terms.Mappings["type"].Scope!.Value,
            source, budget, propertyScope: false, CancellationToken.None);
        var inline = type.ApplyScope(original.Terms.Mappings["inlineType"].Scope!.Value,
            source, budget, propertyScope: false, CancellationToken.None);

        await Assert.That(property.Terms.Mappings["term"].Iri).IsEqualTo("urn:property-value");
        await Assert.That(property.Previous).IsNull();
        await Assert.That(type.Terms.Mappings["remote"].Iri).IsEqualTo("urn:remote");
        await Assert.That(inline.Terms.Mappings["inline"].Iri).IsEqualTo("urn:inline-value");
        await Assert.That(ReferenceEquals(type.Previous, original)).IsTrue();
        await Assert.That(ReferenceEquals(inline.Previous, original)).IsTrue();
        await Assert.That(original.Terms.Mappings["term"].Iri).IsEqualTo("urn:original");
        await Assert.That(budget.ObjectsRead).IsEqualTo(2L);
    }

    [Test]
    public async Task ActiveContextUsesRootPropagationAndRetainsPreviousAcrossScopedReset()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var initial = JsonDocument.Parse("""{"kept":"urn:kept"}""");
        using var objectContext = JsonDocument.Parse("""{"@propagate":false,"scoped":"urn:scoped"}""");
        using var arrayContext = JsonDocument.Parse("""[{"@propagate":false,"scoped":"urn:scoped"}]""");
        using var reset = JsonDocument.Parse("null");
        var original = new WotJsonLdBaseResolver.ActiveContext(uri)
            .Apply(initial.RootElement, uri, source, budget, CancellationToken.None);

        var scoped = original.Apply(objectContext.RootElement, uri, source, budget, CancellationToken.None);
        var array = original.Apply(arrayContext.RootElement, uri, source, budget, CancellationToken.None);
        var scopedReset = scoped.Apply(reset.RootElement, uri, source, budget, CancellationToken.None, propagate: false);
        var ordinaryReset = scoped.Apply(reset.RootElement, uri, source, budget, CancellationToken.None);

        await Assert.That(ReferenceEquals(scoped.Previous, original)).IsTrue();
        await Assert.That(array.Previous).IsNull();
        await Assert.That(ReferenceEquals(scopedReset.Previous, original)).IsTrue();
        await Assert.That(scopedReset.Terms.Mappings).IsEmpty();
        await Assert.That(ordinaryReset.Previous).IsNull();
    }

    [Test]
    public async Task ContextTermsCompareProtectedScopesStructurally()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var initial = JsonDocument.Parse("""{"p":{"@id":"urn:p","@protected":true,"@context":{"a":"urn:a","b":"urn:b"}}}""");
        using var equivalent = JsonDocument.Parse("""{"p":{"@id":"urn:p","@context":{"b":"urn:b","a":"urn:a"}}}""");
        using var different = JsonDocument.Parse("""{"p":{"@id":"urn:p","@context":{"a":"urn:other","b":"urn:b"}}}""");
        var active = new WotJsonLdBaseResolver.ActiveContext(uri)
            .Apply(initial.RootElement, uri, source, budget, CancellationToken.None)
            .Apply(equivalent.RootElement, uri, source, budget, CancellationToken.None);

        await Assert.That(active.Terms.Mappings["p"].Protected).IsTrue();
        var failure = await Assert.That(() =>
            active.Apply(different.RootElement, uri, source, budget, CancellationToken.None)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("\"reference\"", "@id", "https://example.test/entry/reference", null, null, null)]
    [Arguments("\"reference\"", "@vocab", "urn:terms:reference", null, null, null)]
    [Arguments("\"2026-01-02T03:04:05.000+01:00\"", null, null, null, null, "rtl")]
    [Arguments("1.2300e+12", "urn:number", null, "urn:number", null, null)]
    [Arguments("true", "@id", null, null, null, null)]
    [Arguments("""{"url":"reference","exact":[1.2300e+12,null]}""", "@json", null, "@json", null, null)]
    [Arguments("\"label\"", null, null, null, "en", "rtl")]
    public async Task ContextValueExpansionRetainsJsonAndAppliesTermCoercion(
        string json, string? mapping, string? id, string? type, string? language, string? direction)
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""{"@vocab":"urn:terms:","@language":"en","@direction":"rtl"}""");
        using var input = JsonDocument.Parse(json);
        var context = new WotJsonLdBaseResolver.ActiveContext(uri)
            .Apply(authored.RootElement, uri, source, budget, CancellationToken.None);
        var term = new WotJsonLdBaseResolver.ContextIriMapping("urn:property", Type: mapping,
            Language: json.Contains("2026", StringComparison.Ordinal) ? new(true, null) : default);

        var expanded = WotJsonLdBaseResolver.ExpandContextValue(input.RootElement, term, context, budget, CancellationToken.None);

        await Assert.That(expanded.Id).IsEqualTo(id);
        await Assert.That(expanded.Type).IsEqualTo(type);
        await Assert.That(expanded.Language).IsEqualTo(language);
        await Assert.That(expanded.Direction).IsEqualTo(direction);
        if (id is null)
        {
            await Assert.That(expanded.Value.GetRawText()).IsEqualTo(json);
        }
        else
        {
            await Assert.That(expanded.Value.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
    }

    [Test]
    public async Task PrepareNodeContextAppliesTypeScopesInOrderUsingStableTypeLookup()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"kind":["Z","A"],"@context":{"kind":"@type",
              "field":"urn:original",
              "A":{"@id":"urn:a","@context":{"Z":"urn:shadowed","field":"urn:from-a"}},
              "Z":{"@id":"urn:z","@context":{"field":"urn:from-z"}}}}
            """);
        var (node, type) = WotJsonLdBaseResolver.PrepareNodeContext(authored.RootElement,
            null, uri, new(uri), source, budget, fromMap: false, CancellationToken.None);

        await Assert.That(type.Terms.Mappings["field"].Iri).IsEqualTo("urn:original");
        await Assert.That(type.Terms.Mappings["Z"].Iri).IsEqualTo("urn:z");
        await Assert.That(node.Terms.Mappings["field"].Iri).IsEqualTo("urn:from-z");
        await Assert.That(node.Terms.Mappings["Z"].Iri).IsEqualTo("urn:shadowed");
        await Assert.That(ReferenceEquals(node.Previous, type)).IsTrue();
    }

    [Test]
    [Arguments("""{"child":"leaf"}""", false, false)]
    [Arguments("""{"child":"leaf"}""", true, true)]
    [Arguments("""{"idAlias":"urn:target"}""", false, true)]
    [Arguments("""{"valueAlias":"text","language":"en"}""", false, true)]
    public async Task PrepareNodeContextRevertsOnlyForNewNodesOutsideMaps(
        string json, bool fromMap, bool retainsScope)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var scoped = JsonDocument.Parse("""
            {"@propagate":false,"idAlias":"@id","valueAlias":"@value",
             "p":{"@id":"urn:p","@context":{"kept":"urn:kept"}}}
            """);
        using var authored = JsonDocument.Parse(json);
        var active = new WotJsonLdBaseResolver.ActiveContext(uri)
            .Apply(scoped.RootElement, uri, source, budget, CancellationToken.None);

        var (node, _) = WotJsonLdBaseResolver.PrepareNodeContext(authored.RootElement,
            "p", uri, active, source, budget, fromMap, CancellationToken.None);

        await Assert.That(node.Terms.Mappings.ContainsKey("idAlias")).IsEqualTo(retainsScope);
        await Assert.That(node.Terms.Mappings["kept"].Iri).IsEqualTo("urn:kept");
    }

    [Test]
    public async Task ExpandContextNodesMaterializesScopedNodesAndExactScalarValues()
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            [{"@id":"discarded"},"discarded",null,{"@context":{
              "@vocab":"urn:terms:","Kind":{"@id":"urn:kind","@context":{"name":"urn:scoped-name"}},
              "named":"urn:scoped-name","target":{"@id":"urn:target","@type":"@id"}},
              "@id":"thing","@type":"Kind","name":1.2300e+12,"named":[true,"text"],
              "target":{"@id":"different"},"children":[{"name":"child"}],"absent":null}]
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var json = JsonDocument.Parse(result.ToJsonString());

        await Assert.That(json.RootElement.GetArrayLength()).IsEqualTo(1);
        var node = json.RootElement[0];
        await Assert.That(node.GetProperty("@id").GetString()).IsEqualTo("https://example.test/entry/thing");
        await Assert.That(node.GetProperty("@type")[0].GetString()).IsEqualTo("urn:kind");
        var names = node.GetProperty("urn:scoped-name");
        await Assert.That(names.GetArrayLength()).IsEqualTo(3);
        await Assert.That(names[0].GetProperty("@value").GetRawText()).IsEqualTo("1.2300e+12");
        await Assert.That(names[1].GetProperty("@value").GetBoolean()).IsTrue();
        await Assert.That(names[2].GetProperty("@value").GetString()).IsEqualTo("text");
        await Assert.That(node.GetProperty("urn:target")[0].GetProperty("@id").GetString())
            .IsEqualTo("https://example.test/entry/different");
        await Assert.That(node.GetProperty("urn:terms:children")[0].GetProperty("urn:terms:name")[0]
            .GetProperty("@value").GetString()).IsEqualTo("child");
        await Assert.That(node.TryGetProperty("urn:terms:absent", out _)).IsFalse();
    }

    [Test]
    [Arguments(true, true, "items{?id}", "@value", "items{?id}", null)]
    [Arguments(true, true, "../items", "@id", "https://example.test/items", null)]
    [Arguments(true, true, "items{?id", null, null, FederationErrorCode.InvalidPackage)]
    [Arguments(true, true, "//user@example.test/items{id}", null, null, FederationErrorCode.PolicyDenied)]
    [Arguments(true, false, "items{?id}", null, null, FederationErrorCode.InvalidPackage)]
    [Arguments(false, true, "items{?id}", null, null, FederationErrorCode.InvalidPackage)]
    public async Task ExpandContextNodesPreservesTemplatesOnlyForWoTFormTargets(bool allowTemplates, bool form,
        string target, string? keyword, string? expected, FederationErrorCode? error)
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        var property = form ? WotRegistryResolver.ProjectionFormIri : "urn:not-a-form";
        const string targetIri = WotRegistryResolver.ProjectionFormTargetIri;
        using var authored = JsonDocument.Parse($$"""
            {
              "@context":{"route":{"@id":"{{property}}","@context":{
                "destination":{"@id":"{{targetIri}}","@type":"@id"}
              } } },
              "route":[{"destination":{"@set":["{{target}}"]} }]
            }
            """);

        JsonArray Expand() => WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget,
            CancellationToken.None, allowWotFormTemplates: allowTemplates);

        if (error is { } code)
        {
            var failure = await Assert.That(Expand).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(code);
            return;
        }

        var expanded = Expand();
        await Assert.That(expanded[0]![property]![0]![targetIri]![0]![keyword!]!.GetValue<string>()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"@id":false}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"urn:nested":[{"urn:nested":{"urn:value":true}}]}""", 2, FederationErrorCode.LimitExceeded)]
    public async Task ExpandContextNodesRejectsInvalidAndOverDepthInputs(string input, int depth,
        FederationErrorCode expected)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxDepth: depth));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(input);
        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task ExpandContextNodesUnwrapsGraphAndSetAndPreservesOrderedLists()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"@vocab":"urn:terms:","ordered":{"@container":"@list"},"orderedExplicit":{"@container":"@list"},"also":"@included",
                         "payload":{"@type":"@json"},"nullable":{"@type":"@json"}},
             "@graph":[{"@id":"root","ordered":[1,[2,3],4],"plain":{"@set":[true,false],"@index":"ignored"},
                        "explicit":{"@list":["one","two"],"@index":"kept"},"orderedExplicit":{"@list":[],"@index":"list-index"},
                        "@included":{"label":"first"},"also":[{"label":"second"}],
                        "payload":[{"number":1.2300e+12},false],"nullable":null}, "discarded"]}
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var json = JsonDocument.Parse(result.ToJsonString());

        await Assert.That(json.RootElement.GetArrayLength()).IsEqualTo(1);
        var node = json.RootElement[0];
        await Assert.That(node.GetProperty("@id").GetString()).IsEqualTo("https://example.test/root");
        var values = node.GetProperty("urn:terms:ordered")[0].GetProperty("@list");
        await Assert.That(values.GetArrayLength()).IsEqualTo(3);
        await Assert.That(values[0].GetProperty("@value").GetInt32()).IsEqualTo(1);
        await Assert.That(values[1].GetProperty("@list")[1].GetProperty("@value").GetInt32()).IsEqualTo(3);
        await Assert.That(values[2].GetProperty("@value").GetInt32()).IsEqualTo(4);
        var explicitList = node.GetProperty("urn:terms:orderedExplicit")[0];
        await Assert.That(explicitList.GetProperty("@list").GetArrayLength()).IsEqualTo(0);
        await Assert.That(explicitList.GetProperty("@index").GetString()).IsEqualTo("list-index");
        await Assert.That(node.GetProperty("urn:terms:plain")[1].GetProperty("@value").GetBoolean()).IsFalse();
        await Assert.That(node.GetProperty("urn:terms:explicit")[0].GetProperty("@index").GetString()).IsEqualTo("kept");
        var included = node.GetProperty("@included");
        await Assert.That(included.GetArrayLength()).IsEqualTo(2);
        await Assert.That(included[1].GetProperty("urn:terms:label")[0].GetProperty("@value").GetString()).IsEqualTo("second");
        var literal = node.GetProperty("urn:terms:payload")[0];
        await Assert.That(literal.GetProperty("@type").GetString()).IsEqualTo("@json");
        await Assert.That(literal.GetProperty("@value")[0].GetProperty("number").GetRawText()).IsEqualTo("1.2300e+12");
        await Assert.That(literal.GetProperty("@value")[1].GetBoolean()).IsFalse();
        await Assert.That(node.GetProperty("urn:terms:nullable")[0].GetProperty("@value").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    [Arguments("""{"urn:p":{"@list":[1],"urn:extra":2}}""")]
    [Arguments("""{"urn:p":{"@set":[1],"@id":"urn:id"}}""")]
    [Arguments("""{"@index":1}""")]
    public async Task ExpandContextNodesRejectsMalformedListSetAndIndexObjects(string input)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(input);
        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ExpandContextNodesNormalizesExplicitValuesWithoutChangingLiteralJson()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            [{"@value":"free floating"},{"@context":{"val":"@value","kind":"@type","dt":"urn:decimal"},
              "urn:values":[{"val":null},{"val":1.2300e+12,"kind":"dt","@index":"position"},
                            {"val":null,"kind":"@json"},{"val":{"@id":"not-expanded"},"kind":"@json"},
                            {"val":"text","@language":"en","@direction":"rtl"}]}]
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var json = JsonDocument.Parse(result.ToJsonString());

        await Assert.That(json.RootElement.GetArrayLength()).IsEqualTo(1);
        var values = json.RootElement[0].GetProperty("urn:values");
        await Assert.That(values.GetArrayLength()).IsEqualTo(4);
        await Assert.That(values[0].GetProperty("@value").GetRawText()).IsEqualTo("1.2300e+12");
        await Assert.That(values[0].GetProperty("@type").GetString()).IsEqualTo("urn:decimal");
        await Assert.That(values[0].GetProperty("@index").GetString()).IsEqualTo("position");
        await Assert.That(values[1].GetProperty("@value").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(values[2].GetProperty("@value").GetProperty("@id").GetString()).IsEqualTo("not-expanded");
        await Assert.That(values[3].GetProperty("@language").GetString()).IsEqualTo("en");
        await Assert.That(values[3].GetProperty("@direction").GetString()).IsEqualTo("rtl");
    }

    [Test]
    [Arguments("""{"@value":{},"@type":"urn:other"}""")]
    [Arguments("""{"@value":"text","@language":"en","@type":"urn:other"}""")]
    [Arguments("""{"@value":1,"@language":"en"}""")]
    [Arguments("""{"@value":"text","@direction":"sideways"}""")]
    [Arguments("""{"@value":"text","@id":"urn:node"}""")]
    [Arguments("""{"@value":"text","@type":["urn:a","urn:b"]}""")]
    [Arguments("""{"@value":"text","@type":"_:blank"}""")]
    public async Task ExpandContextNodesRejectsMalformedExplicitValues(string input)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("{\"urn:property\":" + input + "}");
        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ExpandContextNodesCombinesReverseTermsAndConvertsDoubleReverseToForward()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"incoming":{"@reverse":"urn:relation"}},
             "incoming":{"@id":"urn:first"},
             "@reverse":{"urn:relation":{"@id":"urn:second"},"incoming":{"@id":"urn:forward"}}}
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var json = JsonDocument.Parse(result.ToJsonString());

        var node = json.RootElement[0];
        var reverse = node.GetProperty("@reverse").GetProperty("urn:relation");
        await Assert.That(reverse.GetArrayLength()).IsEqualTo(2);
        await Assert.That(reverse[0].GetProperty("@id").GetString()).IsEqualTo("urn:first");
        await Assert.That(reverse[1].GetProperty("@id").GetString()).IsEqualTo("urn:second");
        await Assert.That(node.GetProperty("urn:relation")[0].GetProperty("@id").GetString()).IsEqualTo("urn:forward");
    }

    [Test]
    [Arguments("""{"@reverse":[]}""")]
    [Arguments("""{"@reverse":{"@id":"urn:id"}}""")]
    [Arguments("""{"@reverse":{"urn:relation":false}}""")]
    [Arguments("""{"@context":{"incoming":{"@reverse":"urn:relation"}},"incoming":{"@list":[1]}}""")]
    public async Task ExpandContextNodesRejectsMalformedReverseValues(string input)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(input);
        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ExpandContextNodesUnfoldsNestedPropertiesAfterDirectMembers()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"nest":"@nest","alias":"urn:p","scoped":{
              "@id":"@nest","@context":{"alias":{"@id":"urn:scoped","@type":"@id"}}}},
             "nest":[{"alias":"from array","@nest":{"alias":"from inner"}},
                     {"@id":"urn:node","alias":"from second"}],
             "scoped":{"alias":"reference"},"urn:p":"direct"}
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var json = JsonDocument.Parse(result.ToJsonString());

        var node = json.RootElement[0];
        await Assert.That(node.GetProperty("@id").GetString()).IsEqualTo("urn:node");
        var properties = node.GetProperty("urn:p");
        await Assert.That(properties.GetArrayLength()).IsEqualTo(4);
        await Assert.That(properties[0].GetProperty("@value").GetString()).IsEqualTo("direct");
        await Assert.That(properties[1].GetProperty("@value").GetString()).IsEqualTo("from array");
        await Assert.That(properties[2].GetProperty("@value").GetString()).IsEqualTo("from inner");
        await Assert.That(properties[3].GetProperty("@value").GetString()).IsEqualTo("from second");
        await Assert.That(node.GetProperty("urn:scoped")[0].GetProperty("@id").GetString())
            .IsEqualTo("https://example.test/reference");
    }

    [Test]
    [Arguments("""{"@nest":[{},"not a node"]}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"@context":{"val":"@value"},"@nest":{"val":"literal"}}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"@id":"urn:one","@nest":{"@id":"urn:two"}}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"@nest":[{"@nest":{}}]}""", 2, FederationErrorCode.LimitExceeded)]
    public async Task ExpandContextNodesRejectsMalformedOrOverDepthNests(string input, int depth, FederationErrorCode expected)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxDepth: depth));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(input);
        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task ExpandContextNodesHandlesLanguageMapsAndExplicitDirectionOverrides()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"@direction":"rtl","none":"@none",
              "labels":{"@id":"urn:labels","@container":["@language","@set"]},
              "plain":{"@id":"urn:plain","@container":"@language","@direction":null}},
             "labels":{"en-GB":["one",null,"two"],"none":"untagged"},"plain":{"fr":"sans direction"}}
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var json = JsonDocument.Parse(result.ToJsonString());

        var labels = json.RootElement[0].GetProperty("urn:labels");
        await Assert.That(labels.GetArrayLength()).IsEqualTo(3);
        await Assert.That(labels[1].GetProperty("@value").GetString()).IsEqualTo("two");
        await Assert.That(labels[1].GetProperty("@language").GetString()).IsEqualTo("en-gb");
        await Assert.That(labels[1].GetProperty("@direction").GetString()).IsEqualTo("rtl");
        await Assert.That(labels[2].TryGetProperty("@language", out _)).IsFalse();
        await Assert.That(labels[2].GetProperty("@direction").GetString()).IsEqualTo("rtl");
        await Assert.That(json.RootElement[0].GetProperty("urn:plain")[0].TryGetProperty("@direction", out _)).IsFalse();
    }

    [Test]
    [Arguments("""{"en":[false]}""")]
    [Arguments("""{"not_a_language":"label"}""")]
    public async Task ExpandContextNodesRejectsMalformedLanguageMaps(string map)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(
            """{"@context":{"labels":{"@id":"urn:labels","@container":"@language"}},"labels":""" + map + "}");
        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ExpandContextNodesAppliesIndexIdTypeAndGraphMapKeys()
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"@vocab":"urn:vocab:","none":"@none",
              "indexMap":{"@container":"@index"},"idMap":{"@container":"@id"},"typeMap":{"@container":"@type"},
              "graphMap":{"@container":["@graph","@id"]},"graphOnly":{"@container":"@graph"},
              "Special":{"@id":"urn:special","@context":{"label":"urn:special-label"}}},
             "indexMap":{"slot":[{"@value":"text"},{"@id":"urn:ref","@index":"authored"}],"none":"no index"},
             "idMap":{"child":{"label":"node"},"ignored":{"@id":"urn:preserved"}},
             "typeMap":{"Special":{"@type":"urn:other","label":"scoped"}},
             "graphMap":{"graph":{"@id":"urn:graph-node"}},"graphOnly":[{"@id":"urn:one"},{"@id":"urn:two"}]}
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var json = JsonDocument.Parse(result.ToJsonString());

        var root = json.RootElement[0];
        var indexes = root.GetProperty("urn:vocab:indexMap");
        await Assert.That(indexes[0].GetProperty("@index").GetString()).IsEqualTo("slot");
        await Assert.That(indexes[1].GetProperty("@index").GetString()).IsEqualTo("authored");
        await Assert.That(indexes[2].TryGetProperty("@index", out _)).IsFalse();
        var ids = root.GetProperty("urn:vocab:idMap");
        await Assert.That(ids[0].GetProperty("@id").GetString()).IsEqualTo("https://example.test/entry/child");
        await Assert.That(ids[1].GetProperty("@id").GetString()).IsEqualTo("urn:preserved");
        var typed = root.GetProperty("urn:vocab:typeMap")[0];
        await Assert.That(typed.GetProperty("@type")[0].GetString()).IsEqualTo("urn:special");
        await Assert.That(typed.GetProperty("@type")[1].GetString()).IsEqualTo("urn:other");
        await Assert.That(typed.GetProperty("urn:special-label")[0].GetProperty("@value").GetString()).IsEqualTo("scoped");
        var graph = root.GetProperty("urn:vocab:graphMap")[0];
        await Assert.That(graph.GetProperty("@id").GetString()).IsEqualTo("https://example.test/entry/graph");
        await Assert.That(graph.GetProperty("@graph")[0].GetProperty("@id").GetString()).IsEqualTo("urn:graph-node");
        await Assert.That(root.GetProperty("urn:vocab:graphOnly")[1].GetProperty("@graph")[0]
            .GetProperty("@id").GetString()).IsEqualTo("urn:two");
    }

    [Test]
    public async Task ExpandContextNodesPrependsCoercedCustomIndexes()
    {
        var uri = new Uri("https://example.test/entry/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"entries":{"@id":"urn:entries","@container":"@index","@index":"name"},
                         "incoming":{"@reverse":"urn:incoming","@container":"@index","@index":"name"},
                         "name":{"@id":"urn:name","@type":"@id"}},
             "entries":{"generated":{"name":"urn:authored"}},"incoming":{"reverse":{"@id":"urn:target"}}}
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var json = JsonDocument.Parse(result.ToJsonString());

        var names = json.RootElement[0].GetProperty("urn:entries")[0].GetProperty("urn:name");
        await Assert.That(names[0].GetProperty("@id").GetString()).IsEqualTo("https://example.test/entry/generated");
        await Assert.That(names[1].GetProperty("@id").GetString()).IsEqualTo("urn:authored");
        var reversed = json.RootElement[0].GetProperty("@reverse").GetProperty("urn:incoming")[0];
        await Assert.That(reversed.GetProperty("urn:name")[0].GetProperty("@id").GetString())
            .IsEqualTo("https://example.test/entry/reverse");
        await Assert.That(reversed.TryGetProperty("@index", out _)).IsFalse();
    }

    [Test]
    [Arguments("@id", "")]
    [Arguments("@type", "")]
    [Arguments("@index", ""","@index":"urn:name" """)]
    public async Task ExpandContextNodesRejectsAddingMapNodeMetadataToValues(string container, string index)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(
            $$$$"""{"@context":{"map":{"@id":"urn:map","@container":"{{{{container}}}}"{{{{index}}}}}},"map":{"urn:key":{"@value":"literal"}}}""");
        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(1)]
    [Arguments(257)]
    public async Task ExpandContextNodesEnforcesExactEncodedSizeIncludingEscapes(int repetitions)
    {
        var uri = new Uri("https://example.test/td.json");
        const string escaped = """\u20ac \ud83d\ude00 \"quote\" \\ \b\f\n\r\t \u0000 <>&'+ """;
        var prefix = new string('a', 255) + """\ud83d\ude00""";
        using var authored = JsonDocument.Parse("{\"urn:value\":\"" + prefix +
            string.Concat(Enumerable.Repeat(escaped, repetitions)) + "\"}");
        var expected = Encoding.UTF8.GetByteCount(Expand(new()).ToJsonString());

        await Assert.That(Expand(new(maxResultBytes: expected)).Count).IsEqualTo(1);
        var failure = await Assert.That(() => Expand(new(maxResultBytes: expected - 1))).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        System.Text.Json.Nodes.JsonArray Expand(FederationReadLimits limits)
        {
            var budget = new FederationReadBudget(limits);
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments(5, false)]
    [Arguments(6, true)]
    public async Task ExpandContextNodesCountsGeneratedWrappersAndLiteralContainers(int depth, bool allowed)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxJsonDepth: depth));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"p":{"@id":"urn:p","@type":"@json"}},"p":{"nested":[1]}}
            """);
        if (allowed)
        {
            await Assert.That(Expand().Count).IsEqualTo(1);
        }
        else
        {
            var failure = await Assert.That(Expand).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }

        System.Text.Json.Nodes.JsonArray Expand() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
    }

    [Test]
    [Arguments("""{"term":{"@id":"urn:term","@context":{"name":[]}}}""", 64, FederationErrorCode.InvalidPackage)]
    [Arguments("""{"term":{"@id":"urn:term","@context":"missing.json"}}""", 64, FederationErrorCode.UnsupportedOperation)]
    [Arguments("""{"term":{"@id":"urn:term","@context":{"a":{"@id":"urn:a","@context":{}}}}}""", 1, FederationErrorCode.LimitExceeded)]
    public async Task ActiveContextValidatesUnusedScopesAtDefinitionTime(string json, int maximumDepth,
        FederationErrorCode expected)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxDepth: maximumDepth));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(json);
        var original = new WotJsonLdBaseResolver.ActiveContext(uri);

        var failure = await Assert.That(() =>
            original.Apply(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(expected);
        await Assert.That(original.Terms.Mappings).IsEmpty();
    }

    [Test]
    public async Task ActiveContextValidatesRemoteSelfScopeWithoutRepeatingCapturedRead()
    {
        var uri = new Uri("https://example.test/td.json");
        var remote = new Uri("https://example.test/context.json");
        var document = new FederationDocument("""
            {"@context":{"p":{"@id":"urn:p","@context":"context.json"},"local":"urn:local"}}
            """u8);
        var budget = new FederationReadBudget(new(maxObjects: 1, maxHops: 1));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument> { [remote] = document }, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("\"context.json\"");

        var active = new WotJsonLdBaseResolver.ActiveContext(uri)
            .Apply(authored.RootElement, uri, source, budget, CancellationToken.None);
        var scoped = active.ApplyScope(active.Terms.Mappings["p"].Scope!.Value,
            source, budget, propertyScope: true, CancellationToken.None);

        await Assert.That(scoped.Terms.Mappings["local"].Iri).IsEqualTo("urn:local");
        await Assert.That(budget.ObjectsRead).IsEqualTo(1L);
        await Assert.That(budget.BytesRead).IsEqualTo(document.Length);
    }

    [Test]
    [Arguments(2, 2)]
    [Arguments(3, 1)]
    public async Task ActiveContextChargesCombinedRemoteAndScopedTraversalBeforeReading(int depth, int hops)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxDepth: depth, maxHops: hops));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(new Dictionary<Uri, FederationDocument>
        {
            [new("https://example.test/root.json")] =
                new("""{"@context":{"p":{"@id":"urn:p","@context":"child.json"}}}"""u8),
            [new("https://example.test/child.json")] = new("""{"@context":{}}"""u8)
        }, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("\"root.json\"");
        var original = new WotJsonLdBaseResolver.ActiveContext(uri);

        var failure = await Assert.That(() =>
            original.Apply(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.ObjectsRead).IsEqualTo(1L);
    }

    [Test]
    [Arguments("../%2e/%2E%2e/%7e", "HTTPS://Example.TEST:443/%2e/%2E%2e/%7e")]
    [Arguments("../café/./label", "HTTPS://Example.TEST:443/café/label")]
    [Arguments("//Other.TEST:443/x/../y", "HTTPS://Other.TEST:443/y")]
    [Arguments("#new", "HTTPS://Example.TEST:443/a/td.json?query#new")]
    [Arguments("", "HTTPS://Example.TEST:443/a/td.json?query")]
    [Arguments("?#", "HTTPS://Example.TEST:443/a/td.json?#")]
    [Arguments("s//t/../u", "HTTPS://Example.TEST:443/a/s//u")]
    public async Task ExpandContextIriResolvesRelativePathsWithoutNormalizingSpelling(string reference, string expected)
    {
        var uri = new Uri("HTTPS://Example.TEST:443/a/td.json?query#before");
        var budget = new FederationReadBudget();
        var terms = new Dictionary<string, WotJsonLdBaseResolver.ContextIriMapping>(StringComparer.Ordinal);

        var actual = WotJsonLdBaseResolver.ExpandContextIri(reference, terms, null, uri, useVocabulary: false,
            documentRelative: true, budget, CancellationToken.None);

        await Assert.That(actual).IsEqualTo(expected);
    }

    [Test]
    public async Task RelativeContextBasePreservesSpellingForLaterNodeIdentifiers()
    {
        var uri = new Uri("HTTPS://Example.TEST:443/a/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"@base":"../%7e/","@vocab":"vocab/é/"},"@id":"café",
             "decimal":{"@value":1.2300e+12,"@type":"https://example.test/é"}}
            """);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var expanded = JsonDocument.Parse(result.ToJsonString());

        await Assert.That(expanded.RootElement[0].GetProperty("@id").GetString()).IsEqualTo("HTTPS://Example.TEST:443/%7e/café");
        var typed = expanded.RootElement[0].GetProperty("HTTPS://Example.TEST:443/%7e/vocab/é/decimal")[0];
        await Assert.That(typed.GetProperty("@type").GetString()).IsEqualTo("https://example.test/é");
    }

    [Test]
    [Arguments("1.1", true)]
    [Arguments("11e-1", true)]
    [Arguments("\"1.1\"", false)]
    [Arguments("1.0", false)]
    public async Task CapturedContextLayersRequireNumericJsonLd11Version(string version, bool valid)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("{\"@version\":" + version + "}");
        var layers = new List<WotJsonLdBaseResolver.CapturedContextLayer>();

        if (valid)
        {
            Visit();
            await Assert.That(layers.Count).IsEqualTo(1);
        }
        else
        {
            var failure = await Assert.That(Visit).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Diagnostic).IsEqualTo("invalid @version value");
            await Assert.That(layers).IsEmpty();
        }

        void Visit() => source.VisitLayers(authored.RootElement, uri, layers.Add, CancellationToken.None);
    }

    [Test]
    public async Task ExpandContextNodesDropsNullValueObjectsWithoutDroppingEmptySets()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            [{"urn:only-null":{"@value":null}},
             {"@context":{"alias":"urn:merged"},"urn:merged":"kept","alias":{"@value":null},
              "urn:language-only":{"@language":"en"},"urn:set":{"@set":[]},"urn:array":[null]}]
            """);

        var output = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var expanded = JsonDocument.Parse(output.ToJsonString());

        await Assert.That(expanded.RootElement.GetArrayLength()).IsEqualTo(1);
        var node = expanded.RootElement[0];
        await Assert.That(node.GetProperty("urn:merged")[0].GetProperty("@value").GetString()).IsEqualTo("kept");
        await Assert.That(node.TryGetProperty("urn:language-only", out _)).IsFalse();
        await Assert.That(node.GetProperty("urn:set").GetArrayLength()).IsEqualTo(0);
        await Assert.That(node.GetProperty("urn:array").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"@type":{}}""")]
    [Arguments("""{"@type":"@id"}""")]
    [Arguments("""{"@context":{"name":"urn:name"}}""")]
    [Arguments("""{"urn:rdf:type":{"@id":"@type","@type":"@id"}}""")]
    [Arguments("""[{"@type":{"@container":"@set","@protected":true}},{"@type":{"@protected":true}}]""")]
    public async Task ActiveContextRejectsInvalidKeywordRedefinitions(string context)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(context);
        var failure = await Assert.That(() => new WotJsonLdBaseResolver.ActiveContext(uri)
            .Apply(authored.RootElement, uri, source, budget, CancellationToken.None)).Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ExpandContextNodesSupportsProtectedTypeAndTypeAlias()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"@type":{"@container":"@set","@protected":true},"kind":{"@id":"@type","@protected":true}},
             "kind":"urn:first","@type":"urn:second"}
            """);

        var output = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var expanded = JsonDocument.Parse(output.ToJsonString());

        var types = expanded.RootElement[0].GetProperty("@type");
        await Assert.That(types.GetArrayLength()).IsEqualTo(2);
        await Assert.That(types[0].GetString()).IsEqualTo("urn:first");
        await Assert.That(types[1].GetString()).IsEqualTo("urn:second");
    }

    [Test]
    public async Task ExpandContextNodesWarnsAndIgnoresKeywordLikeDefinitions()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var warnings = new List<string>();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None, warnings.Add);
        using var authored = JsonDocument.Parse("""
            {"@context":{"@vocab":"urn:terms:","@future":"urn:ignored",
                         "forward":"@future","back":{"@reverse":"@future"},"@foo.bar":"urn:permitted"},
             "@future":"ignored","forward":"vocabulary","back":"not reversed","@foo.bar":"retained"}
            """);

        var output = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        using var expanded = JsonDocument.Parse(output.ToJsonString());

        var node = expanded.RootElement[0];
        await Assert.That(warnings.Count).IsEqualTo(3);
        await Assert.That(node.GetProperty("urn:terms:forward")[0].GetProperty("@value").GetString()).IsEqualTo("vocabulary");
        await Assert.That(node.GetProperty("urn:terms:back")[0].GetProperty("@value").GetString()).IsEqualTo("not reversed");
        await Assert.That(node.GetProperty("urn:permitted")[0].GetProperty("@value").GetString()).IsEqualTo("retained");
        await Assert.That(node.TryGetProperty("urn:ignored", out _)).IsFalse();
    }

    [Test]
    [Arguments("\"text\"")]
    [Arguments("""{"valueAlias":"text"}""")]
    [Arguments("""[{"urn:p":true},{"@list":[1]}]""")]
    [Arguments("""{"@set":[{"@value":"text"}]}""")]
    public async Task ExpandContextNodesRejectsNonNodesInsideIncluded(string value)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(
            """{"@context":{"valueAlias":"@value","includedAlias":"@included"},"includedAlias":""" + value + "}");
        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid @included value");
    }

    [Test]
    [Arguments(5, 1024)]
    [Arguments(64, 32)]
    public async Task ExpandContextNodesRejectsOversizeLiteralBeforeExpandingLaterMembers(int depth, int bytes)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxJsonDepth: depth, maxResultBytes: bytes));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"p":{"@id":"urn:p","@type":"@json"}},
             "p":{"nested":["a long literal"]},"@id":false}
            """);

        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ExpandContextNodesEnforcesCombinedLiteralBytesBeforeLaterMembers()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxResultBytes: 30));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"p":{"@id":"urn:p","@type":"@json"}},
             "p":"123456789","urn:q":"987654321","@id":false}
            """);

        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(3, 4096)]
    [Arguments(64, 80)]
    public async Task ExpandContextNodesPreflightsCoercedIdentifiersBeforeLaterMembers(int depth, int bytes)
    {
        var uri = new Uri("https://example.test/long-path/td.json");
        var budget = new FederationReadBudget(new(maxJsonDepth: depth, maxResultBytes: bytes));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"p":{"@id":"urn:p","@type":"@id"}},"p":["a","b","c"],"@id":false}
            """);

        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ExpandContextNodesStopsStructuralFanOutBeforeReadingLaterMembers()
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """{"@context":{"p":{"@id":"urn:p","@container":"@graph"}},"p":[""";
        const string inputNode = """{"@id":"urn:node"}""";
        using var sample = JsonDocument.Parse(prefix + inputNode + "]}");
        using var fanOut = JsonDocument.Parse(prefix + string.Join(',', Enumerable.Repeat(inputNode, 128)) + """],"@id":false}""");
        var measured = new FederationReadBudget();
        await Assert.That(Expand(sample.RootElement, measured).Count).IsEqualTo(1);

        var bounded = new FederationReadBudget(new(maxWork: measured.Work));
        var limited = await Assert.That(() => Expand(fanOut.RootElement, bounded)).Throws<FederationException>();
        await Assert.That(limited!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var unbounded = await Assert.That(() => Expand(fanOut.RootElement, new())).Throws<FederationException>();
        await Assert.That(unbounded!.Diagnostic).IsEqualTo("invalid @id value");

        System.Text.Json.Nodes.JsonArray Expand(JsonElement node, FederationReadBudget budget)
        {
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments("@list", "[]", "@list", 5, 0)]
    [Arguments("@list", "[[1]]", "@list", 8, 1)]
    [Arguments("@graph", """[{"@id":"urn:node"}]""", "@graph", 6, 1)]
    public async Task ExpandContextNodesChecksDepthBeforeCreatingGeneratedWrappers(string container, string value,
        string keyword, int exactDepth, int expectedCount)
    {
        var uri = new Uri("https://example.test/td.json");
        var prefix = $$$"""{"@context":{"p":{"@id":"urn:p","@container":"{{{container}}}"}},"p":{{{value}}}""";
        using var valid = JsonDocument.Parse(prefix + "}");
        using var invalidSibling = JsonDocument.Parse(prefix + ""","@id":false}""");

        var exact = Expand(valid.RootElement, exactDepth);
        using var expanded = JsonDocument.Parse(exact.ToJsonString());
        await Assert.That(expanded.RootElement[0].GetProperty("urn:p")[0].GetProperty(keyword).GetArrayLength())
            .IsEqualTo(expectedCount);

        var failure = await Assert.That(() => Expand(invalidSibling.RootElement, exactDepth - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        System.Text.Json.Nodes.JsonArray Expand(JsonElement node, int depth)
        {
            var budget = new FederationReadBudget(new(maxJsonDepth: depth));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    public async Task ExpandContextNodesPrunesUnrelatedAuthoredPathsButStillValidatesTheirContent()
    {
        var uri = new Uri("https://example.test/td.json");
        var longName = "urn:branch:" + new string('a', 128);
        var children = string.Join(",", Enumerable.Repeat("""{"urn:value":[{"urn:leaf":true}]}""", 32));
        var prefix = $$"""{"urn:chosen":{"urn:value":true},"{{longName}}":[{{children}}""";
        using var valid = JsonDocument.Parse(prefix + "]}");
        using var invalid = JsonDocument.Parse(prefix + """,{"@id":false}]}""");
        var fullBudget = new FederationReadBudget();
        var scopedBudget = new FederationReadBudget();
        await Assert.That(Expand(valid.RootElement, scopedBudget, "/urn:chosen"))
            .IsEqualTo(Expand(valid.RootElement, fullBudget, null));
        await Assert.That(scopedBudget.Work).IsLessThan(fullBudget.Work);
        var failure = await Assert.That(() => Expand(invalid.RootElement, new(), "/urn:chosen")).Throws<FederationException>();
        await Assert.That(failure!.Diagnostic).IsEqualTo("invalid @id value");

        string Expand(JsonElement node, FederationReadBudget budget, string? pointer)
        {
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            var members = new List<WotJsonLdBaseResolver.ExpandedAuthoredMember>();
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None,
                authoredMembers: members, authoredPointer: pointer).ToJsonString();
        }
    }

    [Test]
    public async Task ExpandContextNodesRetainsAuthoredPointersThroughAliasMergesAndContainers()
    {
        const string referenceIri = "https://www.w3.org/2019/wot/tm#ref";
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var captured = new Dictionary<Uri, FederationDocument>();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(captured, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"first":"https://www.w3.org/2019/wot/tm#ref","second":"https://www.w3.org/2019/wot/tm#ref",
                         "tree":{"@id":"urn:tree","@container":"@index","@index":"label"},"label":"urn:label",
                         "wrap":"@nest","list":{"@id":"urn:list","@container":"@list"},"raw":{"@id":"urn:raw","@type":"@json"}},
             "first":"urn:target","second":"urn:target",
             "tree":{"key/~/":[{"first":"urn:target"}]},
             "wrap":[{"list":[{"second":"urn:target"}]}],
             "raw":{"first":"urn:opaque"}}
            """);
        var members = new List<WotJsonLdBaseResolver.ExpandedAuthoredMember>();

        var fullOutput = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget,
            CancellationToken.None, authoredMembers: members);

        var references = members.Where(static member => member.ExpandedIri == referenceIri).ToArray();
        await Assert.That(references.Length).IsEqualTo(4);
        string[] paths = ["", "", "/tree/key~1~0~1/0", "/wrap/0/list/0"];
        string[] names = ["first", "second", "first", "second"];
        for (var index = 0; index < references.Length; index++)
        {
            await Assert.That(references[index].ObjectPointer).IsEqualTo(paths[index]);
            await Assert.That(references[index].Name).IsEqualTo(names[index]);
            await Assert.That(references[index].Value.GetString()).IsEqualTo("urn:target");
        }
        await Assert.That(members.Any(static member => member.Name == "label" || member.ObjectPointer == "/raw")).IsFalse();
        foreach (var pointer in new[] { "", "/tree/key~1~0~1/0", "/wrap/0/list/0", "/raw" })
        {
            var filtered = new List<WotJsonLdBaseResolver.ExpandedAuthoredMember>();
            var filteredOutput = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget,
                CancellationToken.None, authoredMembers: filtered, authoredPointer: pointer);
            await Assert.That(filteredOutput.ToJsonString()).IsEqualTo(fullOutput.ToJsonString());
            await Assert.That(filtered.Select(member => (member.ObjectPointer, member.Name, member.ExpandedIri))
                .SequenceEqual(members.Where(member => member.ObjectPointer == pointer)
                    .Select(member => (member.ObjectPointer, member.Name, member.ExpandedIri)))).IsTrue();
        }
    }

    [Test]
    public async Task ExpandedAndDiscoveredReferencesMatchIndependentAuthoredExpectations()
    {
        const string referenceIri = "https://www.w3.org/2019/wot/tm#ref";
        const string json = """
            {"@context":{"reference":{"@id":"https://www.w3.org/2019/wot/tm#ref","@type":"@id"},"alias":"@nest"},
             "alias":{"reference":"nested"},
             "urn:body/~":[{"@context":{"@base":"https://example.test/scoped/"},"reference":"child"},
                           {"reference":"#local"},{"reference":"#local"}]}
            """;
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var captured = new Dictionary<Uri, FederationDocument>();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(captured, budget, CancellationToken.None);
        using var authored = JsonDocument.Parse(json);
        var output = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget,
            CancellationToken.None);
        var discovered = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(
            new FederationDocument(Encoding.UTF8.GetBytes(json)), uri, captured);

        (string Pointer, string Href, string Document, string? Fragment, bool Local)[] expected =
        [
            ("/alias", "nested", "https://example.test/nested", null, false),
            ("/urn:body~1~0/0", "child", "https://example.test/scoped/child", null, false),
            ("/urn:body~1~0/1", "#local", "https://example.test/td.json", "#local", true),
            ("/urn:body~1~0/2", "#local", "https://example.test/td.json", "#local", true)
        ];
        await Assert.That(discovered.Count).IsEqualTo(expected.Length);
        using var expanded = JsonDocument.Parse(output.ToJsonString());
        var node = expanded.RootElement[0];
        for (var index = 0; index < expected.Length; index++)
        {
            var (pointer, href, document, fragment, local) = expected[index];
            var occurrence = discovered[index];
            await Assert.That(occurrence.SourcePointer).IsEqualTo(pointer);
            await Assert.That(occurrence.PropertyName).IsEqualTo("reference");
            await Assert.That(occurrence.Operator).IsEqualTo("tm:ref");
            await Assert.That(occurrence.Href).IsEqualTo(href);
            await Assert.That(occurrence.Target.DocumentUri.AbsoluteUri).IsEqualTo(document);
            await Assert.That(occurrence.Target.Fragment).IsEqualTo(fragment);
            await Assert.That(occurrence.Target.IsDocumentLocal).IsEqualTo(local);
            var owner = index == 0 ? node : node.GetProperty("urn:body/~")[index - 1];
            await Assert.That(owner.GetProperty(referenceIri)[0].GetProperty("@id").GetString()).IsEqualTo(document + fragment);
        }
    }

    [Test]
    [Arguments(64, 62)]
    [Arguments(4, 4096)]
    public async Task ExpandContextNodesChecksRetainedRootBeforeVisitingNextRoot(int depth, int bytes)
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxJsonDepth: depth, maxResultBytes: bytes));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            [{"urn:outer":{"urn:inner":{"@id":"urn:generated-reference"}}},{"@id":false}]
            """);

        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ExpandContextNodesCountsExactBytesAcrossMultipleRootsAndTheirSeparators()
    {
        var uri = new Uri("https://example.test/td.json");
        using var authored = JsonDocument.Parse("""[{"urn:p":true},{"urn:p":"\u20ac"}]""");
        const string expected = """[{"urn:p":[{"@value":true}]},{"urn:p":[{"@value":"\u20AC"}]}]""";
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(bytes)).IsEqualTo(expected);
        var failure = await Assert.That(() => Expand(bytes - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None)
                .ToJsonString();
        }
    }

    [Test]
    public async Task ExpandContextNodesChecksGeneratedPropertyNameBeforeAttachingIt()
    {
        var uri = new Uri("https://example.test/td.json");
        var name = "urn:terms:" + new string('a', 80) + "p";
        var bytes = Encoding.UTF8.GetByteCount("[{\"" + name + "\":[]}]");
        using var valid = JsonDocument.Parse(
            """{"@context":{"@vocab":""" + FederationTestJson.Serialize(name[..^1]) + """},"p":[]}""");
        using var invalidSibling = JsonDocument.Parse(valid.RootElement.GetRawText()[..^1] + ""","@id":false}""");

        var exact = Expand(valid.RootElement, bytes);
        await Assert.That(exact).IsEqualTo("[{\"" + name + "\":[]}]");
        var failure = await Assert.That(() => Expand(invalidSibling.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    public async Task ExpandContextNodesBoundsCumulativeEscapedPropertyNamesWithoutDoubleCountingAliases()
    {
        var uri = new Uri("https://example.test/td.json");
        const string input = """
            {"urn:caf\u00e9":[],"alias":[],"urn:th\u00e9":[],"@context":{"alias":"urn:caf\u00e9"}}
            """;
        const string expected = """[{"urn:caf\u00E9":[],"urn:th\u00E9":[]}]""";
        using var valid = JsonDocument.Parse(input);
        using var invalidSibling = JsonDocument.Parse(input[..^1] + ""","@id":false}""");
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var failure = await Assert.That(() => Expand(invalidSibling.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    public async Task ExpandContextNodesBoundsCumulativeChildPropertiesWithinOneRoot()
    {
        var uri = new Uri("https://example.test/td.json");
        const string input = """{"urn:children":[{"@id":"urn:first","urn:a":[]},{"urn:b":[]},{"urn:c":[]}]}""";
        const string expected = """[{"urn:children":[{"@id":"urn:first","urn:a":[]},{"urn:b":[]},{"urn:c":[]}]}]""";
        using var valid = JsonDocument.Parse(input);
        using var invalidSibling = JsonDocument.Parse(input[..^1] + ""","@id":false}""");
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var failure = await Assert.That(() => Expand(invalidSibling.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ExpandContextNodesCountsGraphMapWrappersBeforeVisitingTheNextItem(bool explicitGraph, bool nestedSet)
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """
            {"@context":{"p":{"@id":"urn:map","@container":["@graph","@index"]}},
             "p":{"@none":
            """;
        var last = explicitGraph ? """{"@graph":[{"urn:v":2}]}""" : """{"urn:v":2}""";
        const string expected = """[{"urn:map":[{"@graph":[{"urn:v":[{"@value":1}]}]},{"@graph":[{"urn:v":[{"@value":2}]}]}]}]""";
        var start = nestedSet ? """{"@set":[{"urn:v":1},""" : """[{"urn:v":1},""";
        var end = nestedSet ? "]}}}" : "]}}";
        using var valid = JsonDocument.Parse(prefix + start + last + end);
        using var invalid = JsonDocument.Parse(prefix + start + last + """,{"@id":false}""" + end);
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var belowLimit = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(belowLimit!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesCountsGeneratedMapIndexesBeforeVisitingTheNextItem(bool explicitIndex)
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """
            {"@context":{"p":{"@id":"urn:map","@container":"@index"}},
             "p":{"caf\u00e9":[{"urn:v":1},
            """;
        var last = explicitIndex ? """{"urn:v":2,"@index":"authored"}""" : """{"urn:v":2}""";
        var secondIndex = explicitIndex ? "authored" : """caf\u00E9""";
        var expected = $$$"""[{"urn:map":[{"urn:v":[{"@value":1}],"@index":"caf\u00E9"},{"urn:v":[{"@value":2}],"@index":"{{{secondIndex}}}"}]}]""";
        using var valid = JsonDocument.Parse(prefix + last + "]}}");
        using var invalid = JsonDocument.Parse(prefix + last + """,{"@id":false}]}}""");
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var belowLimit = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(belowLimit!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments("@id", false)]
    [Arguments("@id", true)]
    [Arguments("@type", false)]
    [Arguments("@type", true)]
    public async Task ExpandContextNodesCountsGeneratedMapIdsAndTypesBeforeTheNextItem(string container, bool authored)
    {
        var uri = new Uri("https://example.test/td.json");
        var prefix = $$$"""
            {"@context":{"p":{"@id":"urn:map","@container":"{{{container}}}"}},"p":{"urn:generated":[{"urn:v":1},
            """;
        var last = authored ? $$$"""{"urn:v":2,"{{{container}}}":"urn:authored"}""" : """{"urn:v":2}""";
        var firstValue = container == "@id" ? "\"urn:generated\"" : """["urn:generated"]""";
        var secondValue = !authored ? firstValue : container == "@id"
            ? "\"urn:authored\"" : """["urn:generated","urn:authored"]""";
        var expected = $$$"""[{"urn:map":[{"urn:v":[{"@value":1}],"{{{container}}}":{{{firstValue}}}},{"urn:v":[{"@value":2}],"{{{container}}}":{{{secondValue}}}}]}]""";
        using var valid = JsonDocument.Parse(prefix + last + "]}}");
        using var invalid = JsonDocument.Parse(prefix + last + """,{"@id":false}]}}""");
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var belowLimit = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(belowLimit!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments("@index")]
    [Arguments("@id")]
    [Arguments("@type")]
    public async Task ExpandContextNodesBoundsForwardMapEntriesWithTheirRetainedSiblings(string container)
    {
        var uri = new Uri("https://example.test/td.json");
        var input = $$$"""
            {"@context":{"first":{"@id":"urn:map","@container":"{{{container}}}"},
                         "alias":{"@id":"urn:map","@container":"{{{container}}}"}},
             "urn:prior":[{"urn:key":"already retained"}],
             "first":{"urn:a":{"urn:value":"first entry"}},
             "alias":{"urn:b":{"urn:value":"second entry"}<tail>}}
            """;
        var (keyA, keyB) = container == "@type" ? ("""["urn:a"]""", """["urn:b"]""") : ("\"urn:a\"", "\"urn:b\"");
        var expected = $$$"""[{"urn:prior":[{"urn:key":[{"@value":"already retained"}]}],"urn:map":[{"urn:value":[{"@value":"first entry"}],"{{{container}}}":{{{keyA}}}},{"urn:value":[{"@value":"second entry"}],"{{{container}}}":{{{keyB}}}}]}]""";
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", ""","urn:c":{"@id":false}""", StringComparison.Ordinal));
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    public async Task ExpandContextNodesBoundsDetachedReverseAliasesBeforeLaterEntries()
    {
        const string input = """
            {"@context":{"first":{"@reverse":"urn:caf\u00e9"},"alias":{"@reverse":"urn:caf\u00e9"}},
             "urn:prior":[true],"first":{"@id":"urn:a"},"alias":[{"@id":"urn:b"}<tail>]}
            """;
        const string expected =
            """[{"urn:prior":[{"@value":true}],"@reverse":{"urn:caf\u00E9":[{"@id":"urn:a"},{"@id":"urn:b"}]}}]""";
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var uri = new Uri("https://example.test/td.json");
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes, 5)).IsEqualTo(expected);
        var invalidAtLimit = await Assert.That(() => Expand(invalid.RootElement, bytes, 5)).Throws<FederationException>();
        await Assert.That(invalidAtLimit!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var byteFailure = await Assert.That(() => Expand(invalid.RootElement, bytes - 1, 5)).Throws<FederationException>();
        await Assert.That(byteFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var depthFailure = await Assert.That(() => Expand(invalid.RootElement, bytes, 4)).Throws<FederationException>();
        await Assert.That(depthFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit, int depth)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: depth));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None)
                .ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Arguments(true, true)]
    public async Task ExpandContextNodesBoundsDetachedGraphAndExplicitReverseMerges(bool graph, bool unwrapSet = false)
    {
        var (input, expected) = graph
            ? ("""
                {"@context":{"graphs":{"@id":"urn:caf\u00e9","@container":"@graph"}},
                 "urn:prior":[true],"graphs":<open>[{"@id":"urn:a"},{"@id":"urn:b"}<entry>]<close><root>}
                """,
                """[{"urn:prior":[{"@value":true}],"urn:caf\u00E9":[{"@graph":[{"@id":"urn:a"}]},{"@graph":[{"@id":"urn:b"}]}]}]""")
            : ("""
                {"@context":{"incoming":{"@reverse":"urn:caf\u00e9"}},
                 "urn:prior":[true],"incoming":{"@id":"urn:a"},"@reverse":{"urn:caf\u00e9":{"@id":"urn:b"}}<root>}
                """,
                """[{"urn:prior":[{"@value":true}],"@reverse":{"urn:caf\u00E9":[{"@id":"urn:a"},{"@id":"urn:b"}]}}]""");
        input = input.Replace("<open>", unwrapSet ? "{\"@set\":" : "", StringComparison.Ordinal)
            .Replace("<close>", unwrapSet ? "}" : "", StringComparison.Ordinal);
        using var valid = JsonDocument.Parse(input.Replace("<entry>", "", StringComparison.Ordinal)
            .Replace("<root>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<entry>", """,{"@id":false}""", StringComparison.Ordinal)
            .Replace("<root>", graph ? "" : ""","@id":false""", StringComparison.Ordinal));
        var uri = new Uri("https://example.test/td.json");
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var invalidAtLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(invalidAtLimit!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var failure = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(true, false, true)]
    public async Task ExpandContextNodesChecksExplicitReverseChildrenAtTheirActualDestination(
        bool doubleReverse, bool existing, bool metadataOnly)
    {
        const string input = """
            {"@context":{"incoming":{"@reverse":"urn:caf\u00e9"}},
             "urn:prior":[true],<prior>"@reverse":{"<key>":[{"@id":"urn:a"},{"@id":"urn:b"}<tail>]}}
            """;
        var (key, expected, depth) = doubleReverse
            ? ("incoming", """[{"urn:prior":[{"@value":true}],"urn:caf\u00E9":[{"@id":"urn:a"},{"@id":"urn:b"}]}]""", 4)
            : ("""urn:caf\u00e9""", """[{"urn:prior":[{"@value":true}],"@reverse":{"urn:caf\u00E9":[{"@id":"urn:a"},{"@id":"urn:b"}]}}]""", 5);
        var authored = input.Replace("<key>", key, StringComparison.Ordinal).Replace("<prior>",
            existing ? "\"urn:caf\\u00e9\":{\"@id\":\"urn:existing\"}," : "", StringComparison.Ordinal);
        if (existing)
        {
            expected = expected.Replace("""{"@id":"urn:a"}""",
                """{"@id":"urn:existing"},{"@id":"urn:a"}""", StringComparison.Ordinal);
        }
        if (metadataOnly)
        {
            authored = authored.Replace("\"urn:prior\":[true]", "\"@id\":\"urn:root\",\"@type\":\"urn:kind\"",
                StringComparison.Ordinal);
            expected = expected.Replace("\"urn:prior\":[{\"@value\":true}]", "\"@id\":\"urn:root\",\"@type\":[\"urn:kind\"]",
                StringComparison.Ordinal);
        }
        using var valid = JsonDocument.Parse(authored.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(authored.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var uri = new Uri("https://example.test/td.json");
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes, depth)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes, depth)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1, depth)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var tooDeep = await Assert.That(() => Expand(invalid.RootElement, bytes, depth - 1)).Throws<FederationException>();
        await Assert.That(tooDeep!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit, int maxDepth)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: maxDepth));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ExpandContextNodesCombinesDoubleReverseBatchesBeforeVisitingTheNextItem(bool sameProperty, bool emptyFirst)
    {
        const string input = """
            {"@context":{"first":{"@reverse":"urn:first"},"next":{"@reverse":"<key>"}},
             "@reverse":{"first":<first>,"next":[{"@id":"urn:b"}<tail>]}}
            """;
        var first = emptyFirst ? "" : """{"@id":"urn:a"}""";
        var authored = input.Replace("<key>", sameProperty ? "urn:first" : "urn:next", StringComparison.Ordinal)
            .Replace("<first>", "[" + first + "]", StringComparison.Ordinal);
        using var valid = JsonDocument.Parse(authored.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(authored.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var expected = sameProperty
            ? $$"""[{"urn:first":[{{(emptyFirst ? "" : first + ",")}}{"@id":"urn:b"}]}]"""
            : $$"""[{"urn:first":[{{first}}],"urn:next":[{"@id":"urn:b"}]}]""";
        var bytes = Encoding.UTF8.GetByteCount(expected);
        var uri = new Uri("https://example.test/td.json");

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ExpandContextNodesCountsForwardedItemsWithoutChargingTheTemporaryReverseWrapper(
        bool prior, bool reverseFirst)
    {
        const string input = """
            {"@context":{"incoming":{"@reverse":"urn:forward"}},<prior>
             "@reverse":{<batches>}}
            """;
        const string forward = """ "incoming":[{"@id":"urn:a"}<tail>] """;
        const string reverse = """ "urn:actual":[{"@id":"urn:b"}<tail>] """;
        const string expectedForward = """ "urn:forward":[{"@id":"urn:a"}] """;
        const string expectedReverse = """ "@reverse":{"urn:actual":[{"@id":"urn:b"}]} """;
        var batches = reverseFirst
            ? reverse.Replace("<tail>", "", StringComparison.Ordinal) + "," + forward
            : forward.Replace("<tail>", "", StringComparison.Ordinal) + "," + reverse;
        var expected = "[{" + (prior ? "\"urn:prior\":[{\"@value\":true}]," : "") +
            (reverseFirst ? expectedReverse.Trim() + "," + expectedForward.Trim()
                : expectedForward.Trim() + "," + expectedReverse.Trim()) + "}]";
        var authored = input.Replace("<prior>", prior ? "\"urn:prior\":true," : "", StringComparison.Ordinal)
            .Replace("<batches>", batches, StringComparison.Ordinal);
        using var valid = JsonDocument.Parse(authored.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(authored.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var uri = new Uri("https://example.test/td.json");
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task ExpandContextNodesCountsRetainedReverseItemsAcrossExplicitAliasMerges(bool forwardedLast, bool overlaps)
    {
        const string input = """
            {"@context":{"incoming":{"@reverse":"urn:relation"},"alias":"<alias>","forward":{"@reverse":"urn:forward"}},
             "incoming":{"@id":"urn:retained"},"@reverse":{"alias":[{"@id":"urn:new"}<reverseTail>]<forward>}}
            """;
        var expected = overlaps
            ? """[{"@reverse":{"urn:relation":[{"@id":"urn:retained"},{"@id":"urn:new"}]}}]"""
            : """[{"@reverse":{"urn:relation":[{"@id":"urn:retained"}],"urn:separate":[{"@id":"urn:new"}]}}]""";
        var authored = input.Replace("<alias>", overlaps ? "urn:relation" : "urn:separate", StringComparison.Ordinal)
            .Replace("<reverseTail>", forwardedLast ? "" : "<tail>", StringComparison.Ordinal)
            .Replace("<forward>", forwardedLast ? ""","forward":[{"@id":"urn:f"}<tail>]""" : "", StringComparison.Ordinal);
        if (forwardedLast)
        {
            expected = expected.Insert(expected.Length - 2, ""","urn:forward":[{"@id":"urn:f"}]""");
        }
        using var valid = JsonDocument.Parse(authored.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(authored.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var uri = new Uri("https://example.test/td.json");
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        // The ordinary reverse batch still uses a lower bound before its merge.
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - (forwardedLast ? 1 : 2)))
            .Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesDoesNotChargeAnOmittedReverseWrapperAsOutput(bool doubleReverse)
    {
        using var authored = JsonDocument.Parse(doubleReverse ? """
            {"@context":{"incoming":{"@reverse":"urn:incoming"}},
             "urn:prior":[true],"@reverse":{"incoming":null}}
            """ : """
            {"@context":{"incoming":{"@reverse":"urn:incoming"}},
             "urn:prior":[true],"incoming":{"@language":"en"}}
            """);
        const string expected = """[{"urn:prior":[{"@value":true}]}]""";
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxResultBytes: Encoding.UTF8.GetByteCount(expected)));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        await Assert.That(result.ToJsonString()).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesCountsAuthoredTypesWithRetainedPropertiesInEitherOrder(bool typesFirst)
    {
        const string authoredTypes = "\"@type\":[\"urn:caf\\u00e9\",\"urn:second\"]";
        const string authoredValue = "\"urn:prior\":[true]";
        const string expandedTypes = "\"@type\":[\"urn:caf\\u00E9\",\"urn:second\"]";
        const string expandedValue = "\"urn:prior\":[{\"@value\":true}]";
        var input = typesFirst ? $"{authoredTypes},{authoredValue}" : $"{authoredValue},{authoredTypes}";
        var members = typesFirst ? $"{expandedTypes},{expandedValue}" : $"{expandedValue},{expandedTypes}";
        var expected = "[{" + members + "}]";
        using var valid = JsonDocument.Parse("{" + input + "}");
        using var invalid = JsonDocument.Parse("{" + input + ""","@id":false}""");
        var uri = new Uri("https://example.test/td.json");
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(4, false)]
    [Arguments(5, true)]
    public async Task ExpandContextNodesChecksGeneratedTypeArrayDepthBeforeCreatingIt(int depth, bool fits)
    {
        using var authored = JsonDocument.Parse("""
            {"@context":{"types":{"@id":"urn:types","@container":"@type"}},
             "types":{"urn:generated":{}}}
            """);
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxJsonDepth: depth));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        string Expand() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None).ToJsonString();

        if (fits)
        {
            await Assert.That(Expand()).IsEqualTo("""[{"urn:types":[{"@type":["urn:generated"]}]}]""");
        }
        else
        {
            var failure = await Assert.That(() => Expand()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(failure.Message).Contains("generated JSON-LD map type");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesCountsGeneratedCustomIndexesBeforeTheNextMapItem(bool existingProperty)
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """
            {"@context":{"p":{"@id":"urn:map","@container":"@index","@index":"name"},
                         "name":{"@id":"urn:name","@language":"en"}},
             "p":{"caf\u00e9":[{},
            """;
        var last = existingProperty ? """{"name":"authored"}""" : "{}";
        var append = existingProperty ? """,{"@value":"authored","@language":"en"}""" : "";
        var expected = $$$"""[{"urn:map":[{"urn:name":[{"@value":"caf\u00E9","@language":"en"}]},{"urn:name":[{"@value":"caf\u00E9","@language":"en"}{{{append}}}]}]}]""";
        using var valid = JsonDocument.Parse(prefix + last + "]}}");
        using var invalid = JsonDocument.Parse(prefix + last + """,{"@id":false}]}}""");
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var belowLimit = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(belowLimit!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    public async Task ExpandContextNodesBoundsGeneratedCustomIndexWithEscapedKeyAndLanguageMetadata()
    {
        using var authored = JsonDocument.Parse("""
            {"@context":{"entries":{"@id":"urn:entries","@container":"@index","@index":"name"},
                         "name":{"@id":"urn:caf\u00e9","@language":"en","@direction":"ltr"}},
             "entries":{"cl\u00e9":{}}}
            """);
        const string expected =
            """[{"urn:entries":[{"urn:caf\u00E9":[{"@value":"cl\u00E9","@language":"en","@direction":"ltr"}]}]}]""";
        var uri = new Uri("https://example.test/td.json");
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(bytes, 6)).IsEqualTo(expected);
        var byteFailure = await Assert.That(() => Expand(bytes - 1, 6)).Throws<FederationException>();
        await Assert.That(byteFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var depthFailure = await Assert.That(() => Expand(bytes, 5)).Throws<FederationException>();
        await Assert.That(depthFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(depthFailure.Message).Contains("generated JSON-LD custom index");

        string Expand(int limit, int depth)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: depth));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None)
                .ToJsonString();
        }
    }

    [Test]
    [Arguments("@id", """{"@id":"urn:caf\u00E9"}""")]
    [Arguments("urn:datatype", """{"@value":"urn:caf\u00E9","@type":"urn:datatype"}""")]
    public async Task ExpandContextNodesPreflightsCoercedScalarsWithTheirEncodedProperty(
        string coercion, string expandedValue)
    {
        var uri = new Uri("https://example.test/td.json");
        var input = $$$"""
            {"@context":{"p":{"@id":"urn:sch\u00e9ma","@type":"{{{coercion}}}"}},
             "urn:prior":[true],"p":["urn:caf\u00e9"<tail>]}
            """;
        var expected = $$$"""[{"urn:prior":[{"@value":true}],"urn:sch\u00E9ma":[{{{expandedValue}}}]}]""";
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesBoundsJsonLiteralsWithRetainedPropertiesAndNestedDepth(bool explicitValue)
    {
        var uri = new Uri("https://example.test/td.json");
        const string coerced = """
            {"@context":{"json":{"@id":"urn:json","@type":"@json"}},
             "urn:prior":["already retained"],"json":{"data":["caf\u00e9"]}}
            """;
        const string authored = """
            {"urn:prior":["already retained"],
             "urn:json":{"@value":{"data":["caf\u00e9"]},"@type":"@json","@index":"cl\u00e9"}}
            """;
        var input = explicitValue ? authored : coerced;
        var expected = explicitValue
            ? """[{"urn:prior":[{"@value":"already retained"}],"urn:json":[{"@type":"@json","@index":"cl\u00E9","@value":{"data":["caf\u00E9"]}}]}]"""
            : """[{"urn:prior":[{"@value":"already retained"}],"urn:json":[{"@value":{"data":["caf\u00E9"]},"@type":"@json"}]}]""";
        using var valid = JsonDocument.Parse(input);
        using var invalid = JsonDocument.Parse(input[..^1] + ""","@id":false}""");
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes, 6)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes, 6)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var byteFailure = await Assert.That(() => Expand(invalid.RootElement, bytes - 1, 6)).Throws<FederationException>();
        await Assert.That(byteFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var depthFailure = await Assert.That(() => Expand(invalid.RootElement, bytes, 5)).Throws<FederationException>();
        await Assert.That(depthFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(depthFailure.Message).Contains("literal exceeds the JSON depth bound");

        string Expand(JsonElement node, int limit, int depth)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: depth));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    public async Task OversizedJsonLiteralsDoNotMeasureTheRemainingItemsAfterExceedingTheOutputBound()
    {
        const int additionalItems = 128;
        var prefixWork = await Reject(128);
        var longerWork = await Reject(128 + additionalItems);
        // The initial captured-context check visits each authored item once.
        await Assert.That(longerWork - prefixWork).IsEqualTo((long)additionalItems);

        static async Task<long> Reject(int count)
        {
            var items = string.Join(",", Enumerable.Repeat("true", count));
            using var document = JsonDocument.Parse("""{"urn:data":{"@type":"@json","@value":[""" + items + "]}}");
            var budget = new FederationReadBudget(new(maxResultBytes: 96));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            var failure = await Assert.That(() => WotJsonLdBaseResolver.ExpandContextNodes(document.RootElement,
                new Uri("https://example.test/td.json"), source, budget, CancellationToken.None))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            return budget.Work;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandedJsonLiteralRejectsOversizedNumbersAndPropertyNames(bool propertyName)
    {
        var token = new string('8', 32_768);
        var literal = propertyName ? "{\"" + token + "\":1}" : token;
        using var document = JsonDocument.Parse("""{"urn:data":{"@type":"@json","@value":""" + literal + "}}");
        var uri = new Uri("https://example.test/td.json");

        var error = await Assert.That(() => Expand(96)).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(error.Message).Contains(propertyName ? "exceeds a configured bound" : "scratch byte budget");

        var expected = """[{"urn:data":[{"@type":"@json","@value":""" + literal + "}]}]";
        await Assert.That(Expand(expected.Length).ToJsonString()).IsEqualTo(expected);

        JsonArray Expand(int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(document.RootElement, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    public async Task ExpandContextNodesChecksChildDepthBeforeProcessingLaterMembersOfTheSameRoot()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxJsonDepth: 4));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""{"urn:outer":{"urn:inner":[]},"@id":false}""");

        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ExpandContextNodesPreflightsTemporaryListWrapperBeforeLaterItems()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget(new(maxResultBytes: 40));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            {"@context":{"p":{"@id":"urn:p","@container":"@list"}},
             "p":[[{"@id":"urn:identifier:longer-than-the-available-output-budget"}],{"@id":false}]}
            """);

        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ExpandContextNodesIndexesAuthoredNodesAfterGeneratedMapMetadata()
    {
        var uri = new Uri("https://example.test/td.json");
        var budget = new FederationReadBudget();
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
        using var authored = JsonDocument.Parse("""
            [{"@id":"urn:dropped"},{"@context":{
               "entries":{"@id":"urn:entries","@container":"@index","@index":"name"},
               "plain":{"@id":"urn:plain","@container":"@index"},"name":"urn:name","nest":"@nest","label":"urn:label"},
              "nest":{"entries":{"key/~":[{"label":"first"},{"label":"second"}]}},
              "plain":{"generated":{"label":"third"},"authored":{"@index":"authored","label":"fourth"}}}]
            """);
        var nodes = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(StringComparer.Ordinal);
        var indexes = new Dictionary<System.Text.Json.Nodes.JsonObject, string>(ReferenceEqualityComparer.Instance);

        var result = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget,
            CancellationToken.None, authoredNodes: nodes, generatedIndexes: indexes);

        await Assert.That(nodes.ContainsKey("/0")).IsFalse();
        await Assert.That(nodes.ContainsKey("/1/nest")).IsFalse();
        var first = nodes["/1/nest/entries/key~1~0/0"];
        var second = nodes["/1/nest/entries/key~1~0/1"];
        await Assert.That(first["urn:name"]![0]!["@value"]!.GetValue<string>()).IsEqualTo("key/~");
        await Assert.That(second["urn:label"]![0]!["@value"]!.GetValue<string>()).IsEqualTo("second");
        await Assert.That(ReferenceEquals(first, result[0]!["urn:entries"]![0])).IsTrue();
        await Assert.That(ReferenceEquals(second, result[0]!["urn:entries"]![1])).IsTrue();
        await Assert.That(indexes[first]).IsEqualTo("urn:name");
        const string selectedPointer = "/1/nest/entries/key~1~0/0";
        var selectedNodes = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(StringComparer.Ordinal);
        var selectedIndexes = new Dictionary<System.Text.Json.Nodes.JsonObject, string>(ReferenceEqualityComparer.Instance);
        var filtered = WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget,
            CancellationToken.None, authoredNodes: selectedNodes, generatedIndexes: selectedIndexes, authoredPointer: selectedPointer);
        await Assert.That(filtered.ToJsonString()).IsEqualTo(result.ToJsonString());
        var selected = selectedNodes.Single();
        await Assert.That(selected.Key).IsEqualTo(selectedPointer);
        await Assert.That(ReferenceEquals(selected.Value, filtered[0]!["urn:entries"]![0])).IsTrue();
        await Assert.That(selectedIndexes[selected.Value]).IsEqualTo(indexes[first]);
        await Assert.That(indexes[nodes["/1/plain/generated"]]).IsEqualTo("@index");
        await Assert.That(indexes.ContainsKey(nodes["/1/plain/authored"])).IsFalse();
    }

    [Test]
    public async Task ExpandContextNodesBoundsDetachedListItemsBeforeVisitingTheNextItem()
    {
        var uri = new Uri("https://example.test/td.json");
        const string input = """
            {"@context":{"p":{"@id":"urn:p","@container":"@list"}},
             "p":[{"@id":"urn:first"},{"@id":"urn:second"},{"@id":false}]}
            """;
        using var authored = JsonDocument.Parse(input);
        var budget = new FederationReadBudget(new(maxResultBytes: 53));
        var source = new WotJsonLdBaseResolver.CapturedContextSource(
            new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);

        var failure = await Assert.That(() =>
            WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments("""{"@id":"urn:p","@container":"@index"}""", """{"a":{"@id":"urn:first"},"b":{"@id":"urn:second"},"c":{"@id":false}}""")]
    [Arguments("""{"@id":"urn:p","@container":"@graph"}""", """[{"@id":"urn:first"},{"@id":"urn:second"},{"@id":false}]""")]
    [Arguments("""{"@reverse":"urn:p"}""", """[{"@id":"urn:first"},{"@id":"urn:second"},{"@id":false}]""")]
    public async Task ExpandContextNodesBoundsDetachedCollectionsBeforeVisitingTheNextItem(string definition, string value)
    {
        var uri = new Uri("https://example.test/td.json");
        using var authored = JsonDocument.Parse(
            $$$"""{"@context":{"p":{{{definition}}}},"p":{{{value}}}}""");

        var failure = await Assert.That(() => Expand(new(maxResultBytes: 40))).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var withoutLimit = await Assert.That(() => Expand(new())).Throws<FederationException>();
        await Assert.That(withoutLimit!.Diagnostic).IsEqualTo("invalid @id value");

        System.Text.Json.Nodes.JsonArray Expand(FederationReadLimits limits)
        {
            var budget = new FederationReadBudget(limits);
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(authored.RootElement, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments("@graph", true)]
    [Arguments("@set", true)]
    [Arguments("@included", false)]
    public async Task ExpandContextNodesBoundsExplicitKeywordArraysWithoutChargingUnwrappedContainers(
        string keyword, bool unwrap)
    {
        var uri = new Uri("https://example.test/td.json");
        const string children = """[{"urn:p":[{"@value":true}]},{"urn:p":[{"@value":false}]}]""";
        using var valid = JsonDocument.Parse(
            $$"""{"{{keyword}}":[{"urn:p":true},{"urn:p":false}]}""");
        using var invalid = JsonDocument.Parse(
            $$"""{"{{keyword}}":[{"urn:p":true},{"urn:p":false},{"@id":false}]}""");
        var expected = unwrap ? children : $$"""[{"{{keyword}}":{{children}}}]""";
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var failure = await Assert.That(() => Expand(invalid.RootElement, children.Length - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var unbounded = await Assert.That(() => Expand(invalid.RootElement, 4096)).Throws<FederationException>();
        await Assert.That(unbounded!.Diagnostic).IsEqualTo("invalid @id value");

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments("@included")]
    [Arguments("@graph")]
    public async Task ExpandContextNodesBoundsRetainedKeywordArraysTogetherWithTheirSiblings(string keyword)
    {
        var uri = new Uri("https://example.test/td.json");
        var input = $$$"""
            {"urn:prior":[true],"{{{keyword}}}":[{"urn:key":"caf\u00e9"},{"urn:key":"second"}<tail>]}
            """;
        var expected = $$$"""
            [{"urn:prior":[{"@value":true}],"{{{keyword}}}":[{"urn:key":[{"@value":"caf\u00E9"}]},{"urn:key":[{"@value":"second"}]}]}]
            """;
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var failure = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments("\"@id\":\"urn:root\"", "\"@id\":\"urn:root\"")]
    [Arguments("\"urn:sibling\":true", "\"urn:sibling\":[{\"@value\":true}]")]
    public async Task ExpandContextNodesPromotesRootGraphBoundsWhenALaterSiblingKeepsTheWrapper(
        string sibling, string expandedSibling)
    {
        const string prefix = """{"@graph":[{"urn:key":"caf\u00e9"}],""";
        const string output = """[{"@graph":[{"urn:key":[{"@value":"caf\u00E9"}]}],""";
        using var valid = JsonDocument.Parse(prefix + sibling + "}");
        using var invalid = JsonDocument.Parse(prefix + sibling + ""","@index":false}""");
        var uri = new Uri("https://example.test/td.json");
        var expected = output + expandedSibling + "}]";
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes, 6)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes, 6)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @index value");
        var failure = await Assert.That(() => Expand(invalid.RootElement, bytes - 1, 6)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var tooDeep = await Assert.That(() => Expand(invalid.RootElement, bytes, 5)).Throws<FederationException>();
        await Assert.That(tooDeep!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit, int depth)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: depth));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments("\"@id\":\"urn:root\"", "\"@id\":\"urn:root\"")]
    [Arguments("\"@index\":\"root index\"", "\"@index\":\"root index\"")]
    [Arguments("\"@type\":\"urn:root-type\"", "\"@type\":[\"urn:root-type\"]")]
    [Arguments("\"@direction\":\"rtl\"", "\"@direction\":\"rtl\"")]
    [Arguments("\"@language\":\"en\"", "\"@language\":\"en\"")]
    [Arguments("\"urn:sibling\":true", "\"urn:sibling\":[{\"@value\":true}]")]
    [Arguments("\"urn:sibling\":[]", "\"urn:sibling\":[]")]
    [Arguments("\"@included\":[]", "\"@included\":[]")]
    [Arguments("\"@included\":{\"@id\":\"urn:included\",\"urn:key\":true}",
        "\"@included\":[{\"@id\":\"urn:included\",\"urn:key\":[{\"@value\":true}]}]")]
    [Arguments("\"@reverse\":{\"urn:linked\":[]}", "\"@reverse\":{\"urn:linked\":[]}")]
    [Arguments("\"back\":{\"@id\":\"urn:item\"}", "\"@reverse\":{\"urn:linked\":[{\"@id\":\"urn:item\"}]}")]
    public async Task ExpandContextNodesReservesGraphWrapperBeforeExpandingDeferredNest(string sibling, string expandedSibling)
    {
        const string prefix = """{"@context":{"back":{"@reverse":"urn:linked"}},"@graph":[{"urn:key":"caf\u00e9"}],""";
        const string expanded = """[{"@graph":[{"urn:key":[{"@value":"caf\u00E9"}]}],""";
        using var valid = JsonDocument.Parse(prefix + sibling + "}");
        using var invalid = JsonDocument.Parse(prefix + sibling + ""","@nest":false}""");
        var uri = new Uri("https://example.test/td.json");
        var expected = expanded + expandedSibling + "}]";
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @nest value");

        if (sibling.StartsWith("\"@language\":", StringComparison.Ordinal) ||
            sibling.StartsWith("\"@direction\":", StringComparison.Ordinal))
        {
            const string graph = "\"@graph\":[{\"urn:key\":\"caf\\u00e9\"}]";
            using var metadataFirst = JsonDocument.Parse("{" + sibling + "," + graph + "}");
            using var invalidMetadataFirst = JsonDocument.Parse("{" + sibling + "," + graph + ""","@nest":false}""");
            await Assert.That(JsonNode.DeepEquals(Expand(metadataFirst.RootElement, bytes), JsonNode.Parse(expected))).IsTrue();
            var overflow = await Assert.That(() => Expand(invalidMetadataFirst.RootElement, bytes - 1)).Throws<FederationException>();
            await Assert.That(overflow!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments("\"@language\":\"en\"")]
    [Arguments("\"@direction\":\"rtl\"")]
    public async Task ExpandContextNodesCountsTextMetadataWithOrdinaryProperties(string metadata)
    {
        const string property = "\"urn:key\":[{\"@value\":true}]";
        var uri = new Uri("https://example.test/td.json");
        foreach (var fields in new[] { metadata + "," + property, property + "," + metadata })
        {
            using var valid = JsonDocument.Parse("{" + fields + "}");
            using var invalid = JsonDocument.Parse("{" + fields + ""","@nest":false}""");
            var expected = "[{" + fields + "}]";
            var bytes = Encoding.UTF8.GetByteCount(expected);
            await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
            var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
            await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            var exact = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
            await Assert.That(exact!.Diagnostic).IsEqualTo("invalid @nest value");
        }

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments("\"@language\":\"en\"", false)]
    [Arguments("\"@direction\":\"rtl\"", false)]
    [Arguments("\"@language\":\"en\"", true)]
    [Arguments("\"@direction\":\"rtl\"", true)]
    public async Task ExpandContextNodesCountsTextMetadataWithReverseProperties(string metadata, bool alias)
    {
        const string expanded = "\"@reverse\":{\"urn:back\":[{\"@id\":\"urn:target\"}]}";
        const string context = "\"@context\":{\"back\":{\"@reverse\":\"urn:back\"}},";
        var uri = new Uri("https://example.test/td.json");
        var reverse = alias ? "\"back\":{\"@id\":\"urn:target\"}" : expanded;
        foreach (var metadataFirst in new[] { true, false })
        {
            var fields = metadataFirst ? metadata + "," + reverse : reverse + "," + metadata;
            using var valid = JsonDocument.Parse("{" + context + fields + "}");
            using var invalid = JsonDocument.Parse("{" + context + fields + ""","@nest":false}""");
            var expected = "[{" + (metadataFirst ? metadata + "," + expanded : expanded + "," + metadata) + "}]";
            var bytes = Encoding.UTF8.GetByteCount(expected);
            await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
            var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
            await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            var exact = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
            await Assert.That(exact!.Diagnostic).IsEqualTo("invalid @nest value");
        }

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments("\"@id\":\"urn:parent\"")]
    [Arguments("\"@index\":\"caf\\u00E9\"")]
    [Arguments("\"@language\":\"en\",\"@direction\":\"rtl\"")]
    public async Task ExpandContextNodesCountsEarlierMetadataBeforeExpandingPropertyChildren(string metadata)
    {
        var uri = new Uri("https://example.test/td.json");
        var prefix = "{" + metadata + ",\"urn:key\":[true";
        using var valid = JsonDocument.Parse(prefix + "]}");
        using var invalid = JsonDocument.Parse(prefix + """,{"@id":false}]}""");
        var expected = "[{" + metadata + ",\"urn:key\":[{\"@value\":true}]}]";
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var exact = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(exact!.Diagnostic).IsEqualTo("invalid @id value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    public async Task ExpandContextNodesCountsTheRootGraphBeforeExpandingOrdinaryPropertyChildren()
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """{"@graph":[{"urn:key":"caf\u00e9"}],""";
        const string graph = """{"urn:key":[{"@value":"caf\u00E9"}]}""";
        const string expected = "[{\"@graph\":[" + graph + "],\"urn:sibling\":[{\"@value\":true}]}]";
        using var valid = JsonDocument.Parse(prefix + "\"urn:sibling\":[true]}");
        using var invalid = JsonDocument.Parse(prefix + "\"urn:sibling\":[true,{\"@id\":false}]}");
        using var dropped = JsonDocument.Parse(prefix + "\"urn:sibling\":{\"@value\":null}}");
        var bytes = Encoding.UTF8.GetByteCount(expected);
        var unwrapped = "[" + graph + "]";

        await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
        await Assert.That(Expand(dropped.RootElement, Encoding.UTF8.GetByteCount(unwrapped)).ToJsonString())
            .IsEqualTo(unwrapped);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var exact = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(exact!.Diagnostic).IsEqualTo("invalid @id value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments("keyword")]
    [Arguments("alias")]
    [Arguments("double-reverse")]
    public async Task ExpandContextNodesCountsTheRootGraphBeforeExpandingReversePropertyChildren(string form)
    {
        var uri = new Uri("https://example.test/td.json");
        const string graph = """{"urn:key":[{"@value":"caf\u00E9"}]}""";
        const string inputGraph = "\"@graph\":[{\"urn:key\":\"caf\\u00e9\"}],";
        const string unwrapped = "[" + graph + "]";
        var (prefix, suffix) = form switch
        {
            "keyword" => ("{" + inputGraph + "\"@reverse\":{\"urn:back\":", "}}"),
            "alias" => ("{\"@context\":{\"back\":{\"@reverse\":\"urn:back\"}}," + inputGraph + "\"back\":", "}"),
            _ => ("{\"@context\":{\"back\":{\"@reverse\":\"urn:back\"}}," + inputGraph + "\"@reverse\":{\"back\":", "}}")
        };
        var expected = "[{\"@graph\":[" + graph + "]," + (form == "double-reverse"
            ? "\"urn:back\":[{\"@id\":\"urn:id\"}]}]"
            : "\"@reverse\":{\"urn:back\":[{\"@id\":\"urn:id\"}]}}]");
        using var valid = JsonDocument.Parse(prefix + """[{"@id":"urn:id"}]""" + suffix);
        using var invalid = JsonDocument.Parse(prefix + """[{"@id":"urn:id"},{"@id":false}]""" + suffix);
        using var dropped = JsonDocument.Parse(prefix + "null" + suffix);
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
        await Assert.That(Expand(dropped.RootElement, Encoding.UTF8.GetByteCount(unwrapped)).ToJsonString())
            .IsEqualTo(unwrapped);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var exact = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(exact!.Diagnostic).IsEqualTo("invalid @id value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments("\"caf\\u00e9\"", "", """{"@value":"caf\u00E9"}""", "literal")]
    [Arguments("\"urn:target\"", ",\"@type\":\"@id\"", """{"@id":"urn:target"}""", "identifier")]
    public async Task ExpandContextNodesPreflightsTheScalarInsideAnImplicitList(
        string value, string coercion, string expandedValue, string memberKind)
    {
        var uri = new Uri("https://example.test/td.json");
        var authored = "{\"@context\":{\"p\":{\"@id\":\"urn:list\",\"@container\":\"@list\"" +
            coercion + "}},\"p\":" + value + "}";
        var expected = "[{\"urn:list\":[{\"@list\":[" + expandedValue + "]}]}]";
        var bytes = Encoding.UTF8.GetByteCount(expected);
        using var valid = JsonDocument.Parse(authored);
        using var dropped = JsonDocument.Parse("""
            {"@context":{"p":{"@id":"urn:list","@container":"@list","@type":"@vocab"},"removed":null},"p":"removed"}
            """);

        await Assert.That(Expand(valid.RootElement, bytes, 6).ToJsonString()).IsEqualTo(expected);
        await Assert.That(Expand(dropped.RootElement, 2, 5).ToJsonString()).IsEqualTo("[]");
        var over = await Assert.That(() => Expand(valid.RootElement, bytes - 1, 6)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var tooDeep = await Assert.That(() => Expand(valid.RootElement, bytes, 5)).Throws<FederationException>();
        await Assert.That(tooDeep!.Message).Contains(memberKind + " exceeds the JSON depth bound");

        JsonArray Expand(JsonElement node, int limit, int depth)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: depth));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesChecksTheMinimumListOutputBeforeVisitingItsItems(bool nested)
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """{"@context":{"p":{"@id":"urn:list","@container":"@list"}},"p":""";
        var expected = nested
            ? """[{"urn:list":[{"@list":[{"@list":[]}]}]}]"""
            : """[{"urn:list":[{"@list":[]}]}]""";
        using var valid = JsonDocument.Parse(prefix + (nested ? "[[]]}" : "[]}"));
        using var invalid = JsonDocument.Parse(prefix + (nested ? """[[{"@id":false}]]}""" : """[{"@id":false}]}"""));
        var bytes = Encoding.UTF8.GetByteCount(expected);
        var depth = nested ? 7 : 5;

        await Assert.That(Expand(valid.RootElement, bytes, depth)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes, depth)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var belowLimit = await Assert.That(() => Expand(invalid.RootElement, bytes - 1, depth)).Throws<FederationException>();
        await Assert.That(belowLimit!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var tooDeep = await Assert.That(() => Expand(invalid.RootElement, bytes, depth - 1)).Throws<FederationException>();
        await Assert.That(tooDeep!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit, int depthLimit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: depthLimit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesBoundsExplicitListsAgainstTheirRetainedDestination(bool listContainer)
    {
        var uri = new Uri("https://example.test/td.json");
        var context = listContainer ? """{"@id":"urn:list","@container":"@list"}""" : "\"urn:list\"";
        var input = $$$"""
            {"@context":{"p":{{{context}}}},"urn:prior":[true],
             "p":{"@index":"cl\u00e9","@list":["caf\u00e9","second"<tail>]}}
            """;
        const string expected =
            """[{"urn:prior":[{"@value":true}],"urn:list":[{"@index":"cl\u00E9","@list":[{"@value":"caf\u00E9"},{"@value":"second"}]}]}]""";
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: 6));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesBoundsAnEmptyExplicitListWithLateIndex(bool listContainer)
    {
        var uri = new Uri("https://example.test/td.json");
        var context = listContainer ? """{"@id":"urn:list","@container":"@list"}""" : "\"urn:list\"";
        var input = $$$"""
            {"@context":{"p":{{{context}}}},"urn:prior":[true],"p":{"@list":[],"@index":"cl\u00e9"<tail>}}
            """;
        const string expected = """[{"urn:prior":[{"@value":true}],"urn:list":[{"@list":[],"@index":"cl\u00E9"}]}]""";
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", ""","@id":false""", StringComparison.Ordinal));
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(Expand(valid.RootElement, bytes, 5)).IsEqualTo(expected);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes, 5)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");
        var byteFailure = await Assert.That(() => Expand(invalid.RootElement, bytes - 1, 5)).Throws<FederationException>();
        await Assert.That(byteFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var depthFailure = await Assert.That(() => Expand(invalid.RootElement, bytes, 4)).Throws<FederationException>();
        await Assert.That(depthFailure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        string Expand(JsonElement node, int limit, int depth)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit, maxJsonDepth: depth));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    public async Task ExpandContextNodesCountsGeneratedMetadataAfterMeasuringGraphPayload()
    {
        var uri = new Uri("https://example.test/td.json");
        const string input = """
            {"@context":{"p":{"@id":"urn:p","@container":["@graph","@id"]}},
             "urn:prior":[true],"p":{"urn:generated":{"@id":"urn:child","urn:label":"\u20ac"}<tail>}}
            """;
        using var authored = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", ""","urn:later":{"@id":false}""", StringComparison.Ordinal));
        const string expected =
            """[{"urn:prior":[{"@value":true}],"urn:p":[{"@graph":[{"@id":"urn:child","urn:label":[{"@value":"\u20AC"}]}],"@id":"urn:generated"}]}]""";
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(authored.RootElement, bytes)).IsEqualTo(expected);
        var failure = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None)
                .ToJsonString();
        }
    }

    [Test]
    [Arguments("""{"urn:outer":{"urn:middle":{"urn:leaf":[]}}}""",
        """{"urn:outer":{"urn:middle":{"urn:leaf":[]},"@id":false}}""")]
    [Arguments("""{"@context":{"p":{"@id":"urn:p","@container":"@index"}},"urn:outer":{"p":{"key":[{"urn:leaf":[]}]}}}""",
        """{"@context":{"p":{"@id":"urn:p","@container":"@index"}},"urn:outer":{"p":{"key":[{"urn:leaf":[]},{"@id":false}]}}}""")]
    public async Task ExpandContextNodesUsesAncestorDepthBeforeContinuingInsideNestedObjects(string input, string invalid)
    {
        var uri = new Uri("https://example.test/td.json");
        using var valid = JsonDocument.Parse(input);
        using var withLaterError = JsonDocument.Parse(invalid);

        await Assert.That(Expand(valid.RootElement, 7).Count).IsEqualTo(1);
        var failure = await Assert.That(() => Expand(withLaterError.RootElement, 6)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var later = await Assert.That(() => Expand(withLaterError.RootElement, 7)).Throws<FederationException>();
        await Assert.That(later!.Diagnostic).IsEqualTo("invalid @id value");

        System.Text.Json.Nodes.JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxJsonDepth: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ExpandContextNodesCountsEarlierReverseBytesWhileBuildingForwardChildren(bool explicitReverse, bool alias)
    {
        var uri = new Uri("https://example.test/td.json");
        var context = explicitReverse
            ? """{"@context":{"alias":"urn:forward"},"""
            : """{"@context":{"alias":"urn:forward","back":{"@reverse":"urn:back"}},""";
        var earlierForward = alias ? "\"urn:forward\":[true]," : "";
        var reverse = explicitReverse
            ? """
              "@reverse":{"urn:back":{"@id":"urn:parent"}},
              """
            : """
              "back":{"@id":"urn:parent"},
              """;
        const string forward = """
            "<name>":[{"urn:label":"caf\u00e9"}<tail>]}
            """;
        var input = context + earlierForward + reverse + forward.Replace("<name>", alias ? "alias" : "urn:forward",
            StringComparison.Ordinal);
        const string expectedReverse = """{"urn:back":[{"@id":"urn:parent"}]}""";
        const string expectedChild = """{"urn:label":[{"@value":"caf\u00E9"}]}""";
        var expected = alias
            ? $$$"""[{"urn:forward":[{"@value":true},{{{expectedChild}}}],"@reverse":{{{expectedReverse}}}}]"""
            : $$$"""[{"@reverse":{{{expectedReverse}}},"urn:forward":[{{{expectedChild}}}]}]""";
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", """,{"@id":false}""", StringComparison.Ordinal));
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @id value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments("@id", "\"urn:caf\\u00e9\"", "\"urn:caf\\u00E9\"")]
    [Arguments("@index", "\"caf\\u00e9\"", "\"caf\\u00E9\"")]
    [Arguments("@type", "\"urn:caf\\u00e9\"", "[\"urn:caf\\u00E9\"]")]
    public async Task ExpandContextNodesCountsReverseBytesWhenAddingRetainedKeywords(string keyword, string input, string output)
    {
        var uri = new Uri("https://example.test/td.json");
        const string authored = """{"@reverse":{"urn:back":{"@id":"urn:parent"}},""";
        const string prefix = """[{"@reverse":{"urn:back":[{"@id":"urn:parent"}]},""";
        var member = $"\"{keyword}\":";
        var expected = prefix + member + output + "}]";
        using var valid = JsonDocument.Parse(authored + member + input + "}");
        using var invalid = JsonDocument.Parse(authored + member + input + ""","@value":"invalid"}""");
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid value object");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesBoundsTypeOnlyArraysBeforeReadingAnotherType(bool withIdentifier)
    {
        var uri = new Uri("https://example.test/td.json");
        var id = withIdentifier ? "\"@id\":\"urn:node\"," : "";
        var input = "{" + id + "\"@type\":[\"urn:first\",\"urn:caf\\u00e9\"<tail>]}";
        var expected = "[{" + id + "\"@type\":[\"urn:first\",\"urn:caf\\u00E9\"]}]";
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", ",false", StringComparison.Ordinal));
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid type value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    public async Task ExpandContextNodesChecksNestedExplicitIdentifierBeforeReadingLaterMembers()
    {
        var uri = new Uri("https://example.test/td.json");
        const string input = """{"urn:prior":[true],"urn:child":{"@id":"caf\u00e9"<tail>}}""";
        const string expected = """[{"urn:prior":[{"@value":true}],"urn:child":[{"@id":"https://example.test/caf\u00E9"}]}]""";
        using var valid = JsonDocument.Parse(input.Replace("<tail>", "", StringComparison.Ordinal));
        using var invalid = JsonDocument.Parse(input.Replace("<tail>", ""","@type":false""", StringComparison.Ordinal));
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, bytes).ToJsonString()).IsEqualTo(expected);
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid type value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesPreflightsNestedIdentifierAndIndexTogether(bool indexFirst)
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """{"urn:prior":[true],"urn:child":{""";
        const string identifier = "\"@id\":\"caf\\u00e9\"";
        const string index = "\"@index\":\"value with spaces\"";
        var fields = indexFirst ? index + "," + identifier : identifier + "," + index;
        using var valid = JsonDocument.Parse(prefix + fields + "}}");
        using var invalid = JsonDocument.Parse(prefix + fields + ""","@type":false}}""");
        const string expected = """[{"urn:prior":[{"@value":true}],"urn:child":[{"@id":"https://example.test/caf\u00E9","@index":"value with spaces"}]}]""";
        var bytes = Encoding.UTF8.GetByteCount(expected);

        var result = Expand(valid.RootElement, bytes);
        await Assert.That(JsonNode.DeepEquals(result, JsonNode.Parse(expected))).IsTrue();
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid type value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesPreflightsNestedIdentifierAndSingleTypeTogether(bool typeFirst)
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """{"urn:child":{""";
        const string identifier = "\"@id\":\"urn:example:item\"";
        const string type = "\"@type\":\"urn:example:type\"";
        var fields = typeFirst ? type + "," + identifier : identifier + "," + type;
        using var valid = JsonDocument.Parse(prefix + fields + "}}");
        using var invalid = JsonDocument.Parse(prefix + fields + ""","@index":false}}""");
        const string expected = """[{"urn:child":[{"@id":"urn:example:item","@type":["urn:example:type"]}]}]""";
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(JsonNode.DeepEquals(Expand(valid.RootElement, bytes), JsonNode.Parse(expected))).IsTrue();
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo("invalid @index value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ExpandContextNodesPreflightsIdentifiedRootNodesWhenTheyBecomeRetained(bool useType, bool companionFirst)
    {
        var uri = new Uri("https://example.test/td.json");
        const string identifier = "\"@id\":\"urn:example:item\"";
        var companion = useType ? "\"@type\":\"urn:example:type\"" : "\"@index\":\"item index\"";
        var fields = companionFirst ? companion + "," + identifier : identifier + "," + companion;
        using var valid = JsonDocument.Parse("{" + fields + "}");
        using var invalid = JsonDocument.Parse("{" + fields + (useType ? ",\"@index\":false}" : ",\"@type\":false}"));
        var expected = useType
            ? """[{"@id":"urn:example:item","@type":["urn:example:type"]}]"""
            : """[{"@id":"urn:example:item","@index":"item index"}]""";
        var bytes = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(JsonNode.DeepEquals(Expand(valid.RootElement, bytes), JsonNode.Parse(expected))).IsTrue();
        var over = await Assert.That(() => Expand(invalid.RootElement, bytes - 1)).Throws<FederationException>();
        await Assert.That(over!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var atLimit = await Assert.That(() => Expand(invalid.RootElement, bytes)).Throws<FederationException>();
        await Assert.That(atLimit!.Diagnostic).IsEqualTo(useType ? "invalid @index value" : "invalid type value");

        JsonArray Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None);
        }
    }

    [Test]
    public async Task ExpandContextNodesIncludesEarlierAncestorPropertiesInNestedByteBounds()
    {
        var uri = new Uri("https://example.test/td.json");
        var ancestor = "urn:ancestor:" + new string('a', 36);
        var descendant = "urn:descendant:" + new string('b', 36);
        using var valid = JsonDocument.Parse(
            $$$"""{"{{{ancestor}}}":[],"urn:outer":{"{{{descendant}}}":[]}}""");
        using var withLaterError = JsonDocument.Parse(
            $$$"""{"{{{ancestor}}}":[],"urn:outer":{"{{{descendant}}}":[],"@id":false}}""");
        var expected = $$$"""[{"{{{ancestor}}}":[],"urn:outer":[{"{{{descendant}}}":[]}]}]""";
        var exact = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, exact)).IsEqualTo(expected);
        var failure = await Assert.That(() => Expand(withLaterError.RootElement, 80)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var later = await Assert.That(() => Expand(withLaterError.RootElement, exact)).Throws<FederationException>();
        await Assert.That(later!.Diagnostic).IsEqualTo("invalid @id value");

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesCarriesPriorOutputIntoTemporaryBatchesWithoutDoubleCounting(bool map)
    {
        var uri = new Uri("https://example.test/td.json");
        var first = """{"urn:previous-property-with-a-long-name":[],"@id":"urn:previous-node"}""";
        const string next = """{"urn:nested-property-with-a-long-name":[]}""";
        const string bad = """{"urn:nested-property-with-a-long-name":[],"@id":false}""";
        using var valid = JsonDocument.Parse(Input(next));
        using var withLaterError = JsonDocument.Parse(Input(bad));
        var expected = Expand(valid.RootElement, 4096);
        var exact = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, exact)).IsEqualTo(expected);
        var limited = await Assert.That(() => Expand(withLaterError.RootElement, 95)).Throws<FederationException>();
        await Assert.That(limited!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var later = await Assert.That(() => Expand(withLaterError.RootElement, exact)).Throws<FederationException>();
        await Assert.That(later!.Diagnostic).IsEqualTo("invalid @id value");

        string Input(string value) => map
            ? "{\"@context\":{\"p\":{\"@id\":\"urn:p\",\"@container\":\"@index\"}},\"p\":{\"a\":" + first + ",\"b\":" + value + "}}"
            : "[" + first + ",{\"@set\":[" + value + "]}]";

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesCountsRetainedIdentifierAndPropertiesTogetherRegardlessOfOrder(bool idFirst)
    {
        var uri = new Uri("https://example.test/td.json");
        var identifier = "\"@id\":\"urn:long:" + new string('a', 48) + "\"";
        const string property = "\"urn:p\":[]";
        var input = "{" + (idFirst ? identifier + "," + property : property + "," + identifier) + "}";
        using var valid = JsonDocument.Parse(input);
        using var invalid = JsonDocument.Parse(input[..^1] + ",\"@index\":false}");
        using var idOnly = JsonDocument.Parse("{" + identifier + "}");
        var expected = "[" + input + "]";
        var exact = Encoding.UTF8.GetByteCount(expected);

        await Assert.That(Expand(valid.RootElement, exact)).IsEqualTo(expected);
        var failure = await Assert.That(() => Expand(invalid.RootElement, exact - 1)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var malformed = await Assert.That(() => Expand(invalid.RootElement, exact)).Throws<FederationException>();
        await Assert.That(malformed!.Diagnostic).IsEqualTo("invalid @index value");
        await Assert.That(Expand(idOnly.RootElement, 2)).IsEqualTo("[]");

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandContextNodesCombinesAncestorBytesWithNestedMetadataBeforeContinuing(bool indexFirst)
    {
        var uri = new Uri("https://example.test/td.json");
        var ancestor = "\"urn:" + new string('a', 65) + "\":[]";
        var index = "\"@index\":\"" + new string('b', 60) + "\"";
        const string property = "\"urn:leaf\":[]";
        var prefix = "{" + ancestor + ",\"urn:outer\":{" + (indexFirst ? index + "," + property : property + "," + index);
        using var valid = JsonDocument.Parse(prefix + "}}");
        using var invalid = JsonDocument.Parse(prefix + ",\"@id\":false}}");
        var output = Expand(valid.RootElement, 4096);
        var exact = Encoding.UTF8.GetByteCount(output);

        await Assert.That(Expand(valid.RootElement, exact)).IsEqualTo(output);
        var limit = await Assert.That(() => Expand(invalid.RootElement, exact - 20)).Throws<FederationException>();
        await Assert.That(limit!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var malformed = await Assert.That(() => Expand(invalid.RootElement, exact)).Throws<FederationException>();
        await Assert.That(malformed!.Diagnostic).IsEqualTo("invalid @id value");

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    public async Task ExpandContextNodesIncludesEarlierPropertiesInGeneratedListBounds()
    {
        var uri = new Uri("https://example.test/td.json");
        const string prefix = """
            {"@context":{"p":{"@id":"urn:p","@container":"@list"}},
             "urn:earlier-property-with-a-long-name":[],"p":[{"@id":"urn:reference-with-a-long-name"}
            """;
        const string output = """
            [{"urn:earlier-property-with-a-long-name":[],"urn:p":[{"@list":[{"@id":"urn:reference-with-a-long-name"}]}]}]
            """;
        using var valid = JsonDocument.Parse(prefix + "]}");
        using var invalid = JsonDocument.Parse(prefix + ",{\"@id\":false}]}");
        var exact = Encoding.UTF8.GetByteCount(output);

        await Assert.That(Expand(valid.RootElement, exact)).IsEqualTo(output);
        var failure = await Assert.That(() => Expand(invalid.RootElement, exact - 10)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var malformed = await Assert.That(() => Expand(invalid.RootElement, exact)).Throws<FederationException>();
        await Assert.That(malformed!.Diagnostic).IsEqualTo("invalid @id value");

        string Expand(JsonElement node, int limit)
        {
            var budget = new FederationReadBudget(new(maxResultBytes: limit));
            var source = new WotJsonLdBaseResolver.CapturedContextSource(
                new Dictionary<Uri, FederationDocument>(), budget, CancellationToken.None);
            return WotJsonLdBaseResolver.ExpandContextNodes(node, uri, source, budget, CancellationToken.None).ToJsonString();
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task PointerConstructionReservesWorkBeforeEscaping(int delta)
    {
        const string parent = "/parent";
        var segment = "~/" + new string('x', 2048);
        var requiredWork = 1L + parent.Length + 2L * segment.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    WotJsonLdBaseResolver.AppendPointer(parent, segment, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded pointer work.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(0L);
        }
        else
        {
            var pointer = WotJsonLdBaseResolver.AppendPointer(parent, segment, budget, CancellationToken.None);
            await Assert.That(pointer).IsEqualTo(parent + "/~0~1" + new string('x', 2048));
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                WotJsonLdBaseResolver.AppendPointer(parent, segment, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }
}
