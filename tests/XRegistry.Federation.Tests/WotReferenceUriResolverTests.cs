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
    [Arguments(WotReferenceTargetKind.ThingDescription, "Thing")]
    [Arguments(WotReferenceTargetKind.ThingModel, "tm:ThingModel")]
    public async Task ProjectionSelectorsRetainOccurrencesAndShareTheirDeclaredSourceEntry(
        WotReferenceTargetKind kind, string ordinaryType)
    {
        var document = await ProjectionSelectorDocument("""
            {"b":{"tm:ref":"source.json#/properties/b"},
             "a/b~c":{"modelRef":"./source.json#/%70roperties/a~1b~0c"}}
            """, ordinaryType);
        var original = await ReadBytesAsync(document);
        var budget = new FederationReadBudget();
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document,
            new Uri("https://example.test/plans/plan.json"), kind, new Dictionary<Uri, FederationDocument>(), budget);

        await Assert.That(selectors.Count).IsEqualTo(2);
        await Assert.That(selectors[0].Reference.SourcePointer).IsEqualTo("/properties/b");
        await Assert.That(selectors[1].Reference.SourcePointer).IsEqualTo("/properties/a~1b~0c");
        await Assert.That(selectors[1].Reference.PropertyName).IsEqualTo("modelRef");
        await Assert.That(selectors[1].Reference.Operator).IsEqualTo("tm:ref");
        await Assert.That(selectors[1].Reference.Href).IsEqualTo("./source.json#/%70roperties/a~1b~0c");
        await Assert.That(selectors[1].TargetPointer).IsEqualTo("/properties/a~1b~0c");
        await Assert.That(selectors[0].Source.Reference.SourcePointer).IsEqualTo("/p:projects/0");
        await Assert.That(selectors[0].Source.SourceName).IsEqualTo("pump");
        await Assert.That(selectors[0].Source.TargetKind).IsEqualTo(WotReferenceTargetKind.ThingDescription);
        await Assert.That(selectors[1].Source).IsEqualTo(selectors[0].Source);
        await Assert.That(selectors[0].Source.Reference.Target.DocumentUri.AbsoluteUri)
            .IsEqualTo("https://example.test/plans/source.json");
        await Assert.That(budget.Requests).IsEqualTo(0L);
        await Assert.That((await ReadBytesAsync(document)).SequenceEqual(original)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionDiscoveryBoundsCumulativeDecodedSelectorPointers(bool escaped)
    {
        var uri = new Uri("https://example.test/plans/plan.json");
        var sourceUri = new Uri(uri, "source.json").AbsoluteUri;
        var name = new string('x', 500);
        var targetPointer = "/properties/" + name;
        var fragment = (escaped ? "#%2Fproperties/" : "#/properties/") + name;
        var href = "source.json" + fragment;
        var document = await ProjectionSelectorDocument($$$"""
            {"a":{"tm:ref":"{{{href}}}"},"b":{"tm:ref":"{{{href}}}"}}
            """);
        var contexts = new Dictionary<Uri, FederationDocument>();
        var bytes = 2 * ("/properties/a".Length + 2 * "tm:ref".Length + href.Length +
            sourceUri.Length + fragment.Length + targetPointer.Length);

        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts, new FederationReadBudget(new(maxResultBytes: bytes)));
        await Assert.That(selectors.Count).IsEqualTo(2);
        await Assert.That(selectors[1].TargetPointer).IsEqualTo(targetPointer);
        var rejected = await Assert.That(async () => await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(
            document, uri, WotReferenceTargetKind.ThingDescription, contexts,
            new FederationReadBudget(new(maxResultBytes: bytes - 1)))).Throws<FederationException>();
        await Assert.That(rejected!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ProjectionSelectorDiscoveryRetainsLanguageMapAnnotations()
    {
        var source = await ProjectionSelectorDocument("""{"a":{"tm:ref":"source.json#/properties/a"}}""");
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(source))!;
        root["@context"]!["displayNames"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"@id":"https://www.w3.org/2019/wot/td#titles","@container":"@language"}
            """);
        root["properties"]!["a"]!["displayNames"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"en":"Pump","de":"Pumpe"}
            """);
        var document = new FederationDocument(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var uri = new Uri("https://example.test/plans/plan.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts);

        await Assert.That(selectors.Count).IsEqualTo(1);
        await Assert.That(selectors[0].Reference.SourcePointer).IsEqualTo("/properties/a");
        var annotations = await WotJsonLdBaseResolver.ReadProjectionSelectorAnnotationsAsync(
            document, uri, contexts, selectors[0], "source");
        await Assert.That(annotations.Count).IsEqualTo(1);
        await Assert.That(annotations[0].Iri).IsEqualTo("https://www.w3.org/2019/wot/td#titles");
        await Assert.That(annotations[0].Value.GetProperty("en").GetString()).IsEqualTo("Pump");
    }

    [Test]
    public async Task ProjectionSelectorDiscoveryAcceptsAliasedJsonLdValueObjects()
    {
        var source = await ProjectionSelectorDocument("""{"a":{"tm:ref":"source.json#/properties/a"}}""");
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(source))!;
        root["@context"]!["display"] = "urn:example:display";
        root["@context"]!["value"] = "@value";
        root["display"] = System.Text.Json.Nodes.JsonNode.Parse("""{"value":"Pump"}""");
        var document = new FederationDocument(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document,
            new Uri("https://example.test/plans/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());

        await Assert.That(selectors.Count).IsEqualTo(1);
        await Assert.That(selectors[0].Reference.SourcePointer).IsEqualTo("/properties/a");
    }

    [Test]
    public async Task ProjectionSelectorsMatchResolvedSourceUrisRatherThanManifestPositions()
    {
        var document = await ProjectionSelectorDocument("""
            {"a":{"tm:ref":"control.json#/properties/start"},"b":{"tm:ref":"source.json#/properties/speed"}}
            """);
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(document))!;
        root["p:projects"]!.AsArray().Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
        {
            ["p:sourceName"] = "control",
            ["href"] = "./control.json",
            ["type"] = "application/tm+json"
        });
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(
            new(Encoding.UTF8.GetBytes(root.ToJsonString())), new Uri("https://example.test/plans/plan.json"),
            WotReferenceTargetKind.ThingDescription, new Dictionary<Uri, FederationDocument>());
        await Assert.That(selectors.Count).IsEqualTo(2);
        await Assert.That(selectors[0].Source.SourceName).IsEqualTo("control");
        await Assert.That(selectors[0].Source.TargetKind).IsEqualTo(WotReferenceTargetKind.ThingModel);
        await Assert.That(selectors[0].Source.Reference.SourcePointer).IsEqualTo("/p:projects/1");
        await Assert.That(selectors[1].Source.SourceName).IsEqualTo("pump");
        await Assert.That(selectors[1].Source.Reference.SourcePointer).IsEqualTo("/p:projects/0");
    }

    [Test]
    [Arguments("actions", "hasActionAffordance")]
    [Arguments("events", "hasEventAffordance")]
    [Arguments("properties", "hasPropertyAffordance")]
    public async Task ProjectionSelectorCategoriesUseCapturedExpandedMapMeanings(string category, string term)
    {
        var document = await ProjectionSelectorDocument("""{"a":{"tm:ref":"source.json#/""" + category + "/b\"}}");
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(document))!;
        root["@context"]!["selected~map"] = new System.Text.Json.Nodes.JsonObject
        {
            ["@id"] = "https://www.w3.org/2019/wot/td#" + term,
            ["@container"] = "@index"
        };
        root["selected~map"] = root["properties"]!.DeepClone();
        root.AsObject().Remove("properties");
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(
            new(Encoding.UTF8.GetBytes(root.ToJsonString())), new Uri("https://example.test/plans/plan.json"),
            WotReferenceTargetKind.ThingDescription, new Dictionary<Uri, FederationDocument>());

        await Assert.That(selectors.Count).IsEqualTo(1);
        await Assert.That(selectors[0].Reference.SourcePointer).IsEqualTo("/selected~0map/a");
        await Assert.That(selectors[0].TargetPointer).IsEqualTo("/" + category + "/b");
    }

    [Test]
    [Arguments("""{"a":{"td:ref":"undeclared.json#/properties/a"}}""", 1)]
    [Arguments("""{"a":{"tm:ref":"source.json"}}""", 1)]
    [Arguments("""{"a":{"tm:ref":"source.json#"}}""", 1)]
    [Arguments("""{"a":{"tm:ref":"source.json#anchor"}}""", 1)]
    [Arguments("""{"a":{"tm:ref":"undeclared.json#/definitions/a"}}""", 1)]
    [Arguments("""{"a":{"tm:ref":"source.json#/properties/a/type"}}""", 1)]
    [Arguments("""{"a":{"tm:ref":"source.json#/Properties/a"}}""", 1)]
    [Arguments("""{"a":{"data":{"tm:ref":"source.json#/properties/a"}}}""", 1)]
    [Arguments("""{"a":{"type":"number"}}""", 0)]
    [Arguments("{}", 0)]
    public async Task ProjectionSelectorDiscoveryLeavesOrdinaryAndNestedReferencesUnconsumed(
        string affordances, int ordinaryCount)
    {
        var document = await ProjectionSelectorDocument(affordances);
        var contexts = new Dictionary<Uri, FederationDocument>();
        var uri = new Uri("https://example.test/plans/plan.json");
        var before = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts);
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts);
        var after = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts);
        await Assert.That(selectors.Count).IsEqualTo(0);
        await Assert.That(before.Count).IsEqualTo(ordinaryCount);
        await Assert.That(after.SequenceEqual(before)).IsTrue();
    }

    [Test]
    [Arguments("undeclared.json#/properties/a")]
    [Arguments("Source.json#/properties/a")]
    [Arguments("source.json#/actions/a")]
    [Arguments("source.json#/events/a")]
    [Arguments("source.json#/properties/a~2b")]
    [Arguments("source.json#/%FF")]
    public async Task ProjectionSelectorsRejectUndeclaredSourcesWrongCategoriesAndMalformedPointers(string href)
    {
        var document = await ProjectionSelectorDocument("{\"a\":{\"tm:ref\":" +
            FederationTestJson.Serialize(href) + "}}");
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document,
                new Uri("https://example.test/plans/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>())).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected invalid projection-selector rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ProjectionSelectorsRejectCompetingExpandedReferenceAliasesAtOneAffordance()
    {
        var document = await ProjectionSelectorDocument("""
            {"a":{"tm:ref":"source.json#/properties/a","modelRef":"source.json#/properties/b"}}
            """);
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document,
                new Uri("https://example.test/plans/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>())).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected competing projection-selector rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ProjectionSelectorsUseReferenceScopedBasesRatherThanAuthoredHrefEquality()
    {
        var document = await ProjectionSelectorDocument("""
            {"a":{"@context":{"tm:ref":{"@id":"https://www.w3.org/2019/wot/tm#ref",
                                      "@context":{"@base":"https://example.test/elsewhere/"}}},
                  "tm:ref":"../plans/source.json#/properties/a"}}
            """);
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document,
            new Uri("https://example.test/plans/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(selectors.Count).IsEqualTo(1);
        await Assert.That(selectors[0].Reference.Target.DocumentUri.AbsoluteUri)
            .IsEqualTo(selectors[0].Source.Reference.Target.DocumentUri.AbsoluteUri);
        await Assert.That(selectors[0].Reference.Href).IsEqualTo("../plans/source.json#/properties/a");
    }

    [Test]
    public async Task UnmarkedDocumentsDoNotConsumeAffordanceReferencesAsProjectionSelectors()
    {
        var document = await ProjectionSelectorDocument("""{"a":{"tm:ref":"source.json#/properties/a"}}""");
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(document))!;
        root["@type"] = new System.Text.Json.Nodes.JsonArray("Thing");
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(
            new(Encoding.UTF8.GetBytes(root.ToJsonString())), new Uri("https://example.test/plans/plan.json"),
            WotReferenceTargetKind.ThingDescription, new Dictionary<Uri, FederationDocument>());
        await Assert.That(selectors.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ProjectionSelectorsUseCapturedRemoteContextsAndRejectForeignMapMeanings()
    {
        var document = await ProjectionSelectorDocument("""{"a":{"tm:ref":"source.json#/properties/a"}}""");
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(document))!;
        var context = new System.Text.Json.Nodes.JsonObject { ["@context"] = root["@context"]!.DeepClone() };
        var contextUri = new Uri("https://contexts.example.test/projection.jsonld");
        root["@context"] = contextUri.AbsoluteUri;
        var captured = new FederationDocument(Encoding.UTF8.GetBytes(context.ToJsonString()));
        var original = await ReadBytesAsync(captured);
        var contexts = new Dictionary<Uri, FederationDocument> { [contextUri] = captured };
        var uri = new Uri("https://example.test/plans/plan.json");
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(
            new(Encoding.UTF8.GetBytes(root.ToJsonString())), uri, WotReferenceTargetKind.ThingDescription, contexts);
        await Assert.That(selectors.Count).IsEqualTo(1);
        await Assert.That(selectors[0].Reference.SourcePointer).IsEqualTo("/properties/a");
        await Assert.That((await ReadBytesAsync(captured)).SequenceEqual(original)).IsTrue();

        context["@context"]!["properties"]!["@id"] = "https://example.test/vendor#properties";
        contexts[contextUri] = new(Encoding.UTF8.GetBytes(context.ToJsonString()));
        var foreign = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(
            new(Encoding.UTF8.GetBytes(root.ToJsonString())), uri, WotReferenceTargetKind.ThingDescription, contexts);
        await Assert.That(foreign.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ProjectionSelectorsRetainDocumentLocalSourceAssociationsForLaterCycleValidation()
    {
        var document = await ProjectionSelectorDocument("""{"a":{"tm:ref":"#/properties/a"}}""");
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(document))!;
        root["p:projects"]![0]!["href"] = "";
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(
            new(Encoding.UTF8.GetBytes(root.ToJsonString())), new Uri("https://example.test/plans/plan.json"),
            WotReferenceTargetKind.ThingDescription, new Dictionary<Uri, FederationDocument>());
        await Assert.That(selectors.Count).IsEqualTo(1);
        await Assert.That(selectors[0].Reference.Target.IsDocumentLocal).IsTrue();
        await Assert.That(selectors[0].Source.Reference.Target.IsDocumentLocal).IsTrue();
        await Assert.That(selectors[0].Source.Reference.Href).IsEqualTo("");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionSelectorDiscoveryChecksInputAndExpandedResultBounds(bool resultLimit)
    {
        var document = await ProjectionSelectorDocument("""{"a":{"tm:ref":"source.json#/properties/a"}}""");
        var limits = resultLimit
            ? new FederationReadLimits(maxResultBytes: 1)
            : new FederationReadLimits(maxObjectBytes: (int)document.Length - 1);
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document,
                new Uri("https://example.test/plans/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>(), new(limits))).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected selector document-bound rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ProjectionSelectorsUseSharedInclusiveWorkLimitsAndCancellation()
    {
        var document = await ProjectionSelectorDocument("""{"a":{"tm:ref":"source.json#/properties/a"}}""");
        var uri = new Uri("https://example.test/plans/plan.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var measured = new FederationReadBudget();
        var selectors = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts, measured);
        await Assert.That(selectors.Count).IsEqualTo(1);
        var atLimit = new FederationReadBudget(new(maxWork: measured.Work));
        var repeated = await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts, atLimit);
        await Assert.That(repeated[0]).IsEqualTo(selectors[0]);
        await Assert.That(atLimit.Work).IsEqualTo(measured.Work);
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document, uri,
                WotReferenceTargetKind.ThingDescription, contexts, new(new(maxWork: measured.Work - 1))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected adjacent selector work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSelectorReferencesAsync(document, uri,
                WotReferenceTargetKind.ThingDescription, contexts, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    private static async Task<FederationDocument> ProjectionSelectorDocument(string affordances,
        string ordinaryType = "Thing")
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(ProjectionDocument("""
            [{"p:sourceName":"pump","href":"source.json","type":"application/td+json"}]
            """, ordinaryType)))!;
        var context = root["@context"]!;
        context["properties"] = new System.Text.Json.Nodes.JsonObject
        {
            ["@id"] = "https://www.w3.org/2019/wot/td#hasPropertyAffordance",
            ["@container"] = "@index"
        };
        context["td"] = "https://www.w3.org/2019/wot/td#";
        context["modelRef"] = "https://www.w3.org/2019/wot/tm#ref";
        context["data"] = "https://example.test/data";
        root["properties"] = System.Text.Json.Nodes.JsonNode.Parse(affordances);
        return new(Encoding.UTF8.GetBytes(root.ToJsonString()));
    }

    [Test]
    [Arguments(WotReferenceTargetKind.ThingModel, "tm:ThingModel")]
    [Arguments(WotReferenceTargetKind.ThingDescription, "Thing")]
    public async Task ProjectionSourcesRetainManifestOrderCrossKindDeclarationsAndExactEntryPointers(
        WotReferenceTargetKind sourceKind, string ordinaryType)
    {
        var document = ProjectionDocument("""
            [{"p:sourceName":"z-source","href":"../td/source.json","type":"Application/TD+JSON; charset=utf-8"},
             {"p:sourceName":"a-source","href":"../tm/source.td.json","type":"application/tm+json"}]
            """, ordinaryType);
        var original = await ReadBytesAsync(document);
        var uri = new Uri("https://example.test/plans/plan.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
            uri, sourceKind, contexts);
        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references[0].SourceName).IsEqualTo("z-source");
        await Assert.That(references[1].SourceName).IsEqualTo("a-source");
        await Assert.That(references[0].TargetKind).IsEqualTo(WotReferenceTargetKind.ThingDescription);
        await Assert.That(references[1].TargetKind).IsEqualTo(WotReferenceTargetKind.ThingModel);
        await Assert.That(references[0].Reference.SourcePointer).IsEqualTo("/p:projects/0");
        await Assert.That(references[1].Reference.SourcePointer).IsEqualTo("/p:projects/1");
        await Assert.That(references[0].Reference.PropertyName).IsEqualTo("href");
        await Assert.That(references[0].Reference.Operator).IsEqualTo(
            "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projects");
        await Assert.That(references[0].Reference.Href).IsEqualTo("../td/source.json");
        await Assert.That(references[0].Reference.Target.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/td/source.json");
        await Assert.That(references[1].Reference.Target.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/tm/source.td.json");
        await Assert.That((await ReadBytesAsync(document)).SequenceEqual(original)).IsTrue();
    }

    [Test]
    public async Task ProjectionDiscoveryBoundsCumulativeSourceOccurrenceBytes()
    {
        var term = new string('p', 500);
        var uri = new Uri("https://example.test/plan.json");
        const string firstHref = "first.json";
        const string secondHref = "second.json";
        var input = await ReadBytesAsync(ProjectionDocument("""
            [{"p:sourceName":"a","href":"first.json","type":"application/tm+json"},
             {"p:sourceName":"b","href":"second.json","type":"application/tm+json"}]
            """, "tm:ThingModel"));
        var document = new FederationDocument(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(input)
            .Replace("\"p:projects\"", "\"" + term + "\"", StringComparison.Ordinal)));
        var contexts = new Dictionary<Uri, FederationDocument>();
        var occurrenceOverhead = term.Length + "/0".Length + 1 + "href".Length + 1 +
            (WotJsonLdBaseResolver.ProjectionVocabulary + "projects").Length;
        var bytes = 2 * occurrenceOverhead + firstHref.Length + secondHref.Length +
            new Uri(uri, firstHref).AbsoluteUri.Length + new Uri(uri, secondHref).AbsoluteUri.Length;

        var sources = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingModel, contexts, new FederationReadBudget(new(maxResultBytes: bytes)));
        await Assert.That(sources.Count).IsEqualTo(2);
        await Assert.That(sources[1].Reference.SourcePointer).IsEqualTo("/" + term + "/1");
        var rejected = await Assert.That(async () => await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
            document, uri, WotReferenceTargetKind.ThingModel, contexts,
            new FederationReadBudget(new(maxResultBytes: bytes - 1)))).Throws<FederationException>();
        await Assert.That(rejected!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var sourceNameIri = WotJsonLdBaseResolver.ProjectionVocabulary + "sourceName";
        var inventoryBytes = bytes + 2 * ("p:sourceName".Length + sourceNameIri.Length + "href".Length + "type".Length);
        var meanings = new Dictionary<string, WotProjectionSourceMembers>(StringComparer.Ordinal);
        await Assert.That(DiscoverInventory(inventoryBytes).Count).IsEqualTo(2);
        await Assert.That(meanings["/" + term + "/1"].Direct["p:sourceName"]).IsEqualTo(sourceNameIri);
        meanings.Clear();
        var inventoryRejected = await Assert.That(() => DiscoverInventory(inventoryBytes - 1)).Throws<FederationException>();
        await Assert.That(inventoryRejected!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(meanings.Count).IsEqualTo(1);

        IReadOnlyList<WotProjectionSourceOccurrence> DiscoverInventory(int limit) =>
            WotJsonLdBaseResolver.DiscoverExpandedProjectionSources(document, uri, WotReferenceTargetKind.ThingModel, contexts,
                new(new(maxResultBytes: limit)), meanings, CancellationToken.None);
    }

    [Test]
    public async Task ProjectionMarkerAndMembersUseCapturedExpandedMeaningsRatherThanLiteralPrefixes()
    {
        var contextUri = new Uri("https://contexts.example.test/projection.jsonld");
        var context = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{
              "kinds":"@type",
              "TD":"https://www.w3.org/2019/wot/td#Thing",
              "unresolved":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projection",
              "manifest~sources":{
                "@id":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projects",
                "@container":"@list",
                "@context":{"identity":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#sourceName"}
              }
            }}
            """));
        var original = await ReadBytesAsync(context);
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":[{"@base":"https://original.example.test/plans/plan.json"},
                         "https://contexts.example.test/projection.jsonld"],
             "kinds":["TD","unresolved"],
             "manifest~sources":[{"identity":"pump","href":"../td/pump.json","type":"application/td+json"}]}
            """));
        var uri = new Uri("https://replica.example.test/storage/plan.json");
        var contexts = new Dictionary<Uri, FederationDocument> { [contextUri] = context };
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
            uri, WotReferenceTargetKind.ThingDescription, contexts);
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourceName).IsEqualTo("pump");
        await Assert.That(references[0].Reference.SourcePointer).IsEqualTo("/manifest~0sources/0");
        await Assert.That(references[0].Reference.Target.DocumentUri.AbsoluteUri)
            .IsEqualTo("https://original.example.test/td/pump.json");
        await Assert.That((await ReadBytesAsync(context)).SequenceEqual(original)).IsTrue();
    }

    [Test]
    public async Task ProjectionSourcesUseTheSelectedExperimentalContextAsCapturedBytes()
    {
        var uri = new Uri("https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld");
        // context.experimental-v1.jsonld at proposal commit 79ddf72d70eff97d9541afc83e20631cc3ba3567.
        var contextBytes = Encoding.UTF8.GetBytes("""
            {
              "@context": {
                "wotproj": {
                  "@id": "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#",
                  "@prefix": true
                },
                "wotproj:projects": {
                  "@id": "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projects",
                  "@container": "@list"
                },
                "wotproj:scenario": {
                  "@id": "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#scenario",
                  "@type": "@id"
                },
                "wotproj:resolvedFrom": {
                  "@id": "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#resolvedFrom",
                  "@type": "@id"
                }
              }
            }
            """ + "\n");
        await Assert.That(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contextBytes)))
            .IsEqualTo("0B2BDE020A6541B30A75587F2F6B0B9C62EE897DCBB57B26909BA25FD57E5C2A");
        var context = new FederationDocument(contextBytes);
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld",
             "@type":["https://www.w3.org/2019/wot/td#Thing","wotproj:projection"],
             "wotproj:projects":[{"wotproj:sourceName":"pump","href":"pump.json","type":"application/td+json"}]}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
            new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument> { [uri] = context });
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourceName).IsEqualTo("pump");
        await Assert.That(references[0].Reference.SourcePointer).IsEqualTo("/wotproj:projects/0");
        await Assert.That(references[0].Reference.Target.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/pump.json");
    }

    [Test]
    [Arguments("https://example.org/wot/projection#projection")]
    [Arguments("https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#ProjectionPlan")]
    [Arguments("https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#Projection")]
    [Arguments("https://example.test/vendor#projection")]
    public async Task ProjectionDiscoveryDoesNotAliasPlaceholderCaseChangedOrForeignMarkers(string marker)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@type":["https://www.w3.org/2019/wot/td#Thing",
            """ + FederationTestJson.Serialize(marker) + "]}"));
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
            new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("@graph")]
    [Arguments("@included")]
    [Arguments("https://example.test/nested")]
    public async Task AProjectionMarkerOnAnotherNodeDoesNotMarkTheAuthoredRoot(string container)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("{\"" + container + "\":" + """
            [{"@type":["https://www.w3.org/2019/wot/td#Thing",
              "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projection"]}]}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
            new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("[]")]
    [Arguments("""["Thing","tm:ThingModel"]""")]
    [Arguments("""["tm:ThingModel"]""")]
    [Arguments("""["https://example.test/NotAThing"]""")]
    public async Task MarkedProjectionRequiresExactlyItsCapturedOrdinaryRootKind(string ordinaryTypes)
    {
        var types = FederationTestJson.DeserializeStringArray(ordinaryTypes);
        var document = ProjectionDocument("""
            [{"p:sourceName":"source","href":"source.json","type":"application/td+json"}]
            """, types);
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
                new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>())).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected captured projection-kind rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("null")]
    [Arguments("[]")]
    [Arguments("{}")]
    [Arguments("[1]")]
    public async Task ProjectionManifestMustBeANonemptyArrayOfObjects(string entries)
    {
        await AssertManifestRejected(entries);
    }

    [Test]
    [Arguments("""{"href":"source.json","type":"application/td+json"}""")]
    [Arguments("""{"p:sourceName":"","href":"source.json","type":"application/td+json"}""")]
    [Arguments("""{"p:sourceName":1,"href":"source.json","type":"application/td+json"}""")]
    [Arguments("""{"p:sourceName":"pump","type":"application/td+json"}""")]
    [Arguments("""{"p:sourceName":"pump","href":null,"type":"application/td+json"}""")]
    [Arguments("""{"p:sourceName":"pump","href":["source.json"],"type":"application/td+json"}""")]
    [Arguments("""{"p:sourceName":"pump","href":"source.json"}""")]
    [Arguments("""{"p:sourceName":"pump","href":"source.json","type":1}""")]
    [Arguments("""{"p:sourceName":"pump","href":"source.json","type":"application/json"}""")]
    [Arguments("""{"p:sourceName":"pump","href":"source.json","type":"application/td+json garbage"}""")]
    [Arguments("""{"p:sourceName":"pump","href":"source.json#","type":"application/td+json"}""")]
    [Arguments("""{"p:sourceName":"pump","href":"source.json#/properties/a","type":"application/td+json"}""")]
    public async Task ProjectionSourcesRejectMissingMalformedOrFragmentBearingIdentityFields(string entry)
    {
        await AssertManifestRejected("[" + entry + "]");
    }

    [Test]
    [Arguments("pump", "other.json")]
    [Arguments("other", "./folder/../source.json")]
    public async Task ProjectionSourceNamesAndResolvedDocumentUrisMustBeUnique(string secondName, string secondHref)
    {
        var entries = """
            [{"p:sourceName":"pump","href":"source.json","type":"application/td+json"},
             {"p:sourceName":
            """ + FederationTestJson.Serialize(secondName) + ",\"href\":" +
            FederationTestJson.Serialize(secondHref) + ""","type":"application/tm+json"}]""";
        await AssertManifestRejected(entries);
    }

    private static async Task AssertManifestRejected(string entries)
    {
        var document = ProjectionDocument(entries, "Thing");
        var uri = new Uri("https://example.test/plan.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var failure = await Assert.That(async () => await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
            document, uri, WotReferenceTargetKind.ThingDescription, contexts)).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected projection manifest rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ProjectionSourcesKeepCaseDistinctAliasesAndDocumentLocalCycleCandidates()
    {
        var document = ProjectionDocument("""
            [{"p:sourceName":"pump","href":"","type":"application/td+json"},
             {"p:sourceName":"Pump","href":"source.json","type":"application/td+json"}]
            """, "Thing");
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
            new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references[0].SourceName).IsEqualTo("pump");
        await Assert.That(references[1].SourceName).IsEqualTo("Pump");
        await Assert.That(references[0].Reference.Href).IsEqualTo("");
        await Assert.That(references[0].Reference.Target.IsDocumentLocal).IsTrue();
    }

    [Test]
    [Arguments("application/TD+json", WotReferenceTargetKind.ThingDescription)]
    [Arguments("APPLICATION/TM+JSON; charset=utf-8", WotReferenceTargetKind.ThingModel)]
    [Arguments("application/tm+json; charset=utf-8; CHARSET=utf-16", null)]
    [Arguments("application/td+json; profile", null)]
    public async Task ProjectionSourceMediaTypesUseMimeCaseAndParameterRules(string mediaType,
        WotReferenceTargetKind? expectedKind)
    {
        var document = ProjectionDocument("""
            [{"p:sourceName":"pump","href":"source.json","type":
            """ + FederationTestJson.Serialize(mediaType) + "}]", "Thing");
        var budget = new FederationReadBudget();
        ValueTask<IReadOnlyList<WotProjectionSourceOccurrence>> Discover() =>
            WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
                new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>(), budget);
        if (expectedKind is { } kind)
        {
            var references = await Discover();
            await Assert.That(references.Count).IsEqualTo(1);
            await Assert.That(references[0].TargetKind).IsEqualTo(kind);
        }
        else
        {
            var failure = await Assert.That(async () => await Discover()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains("expected TD or TM media type");
        }
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments("""{"p:projectionKind":"Thing"}""")]
    [Arguments("""{"other":{"@id":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projects","@container":"@list"}}""")]
    public async Task ProjectionDiscoveryRejectsSeparateKindAndCompetingManifestAliases(string addition)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(ProjectionDocument("""
            [{"p:sourceName":"pump","href":"source.json","type":"application/td+json"}]
            """, "Thing")))!.AsObject();
        var extra = System.Text.Json.Nodes.JsonNode.Parse(addition)!.AsObject();
        if (extra.ContainsKey("p:projectionKind"))
        {
            root["p:projectionKind"] = "Thing";
        }
        else
        {
            root["@context"]!["other"] = extra["other"]!.DeepClone();
            root["other"] = root["p:projects"]!.DeepClone();
        }
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
                new(Encoding.UTF8.GetBytes(root.ToJsonString())),
                new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>())).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected conflicting projection-member rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ProjectionDiscoveryRejectsReverseSourceManifest()
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(ProjectionDocument("""
            [{"p:sourceName":"pump","href":"source.json","type":"application/td+json"}]
            """, "Thing")))!.AsObject();
        root["@context"]!["incoming"] = new System.Text.Json.Nodes.JsonObject
        {
            ["@reverse"] = "p:projects"
        };
        root["incoming"] = root["p:projects"]!.DeepClone();
        root.Remove("p:projects");
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
                new(Encoding.UTF8.GetBytes(root.ToJsonString())),
                new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>())).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("forward property");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionSourcesRejectCompetingExpandedSourceNameMembers(bool nested)
    {
        var alias = nested ? """ "wrap":{"alias":"pump"} """ : """ "alias":"pump" """;
        var document = ProjectionDocument($$$"""
            [{"@context":{"alias":"p:sourceName","wrap":"@nest"},
              "p:sourceName":"pump",{{{alias}}},"href":"source.json","type":"application/td+json"}]
            """, "Thing");
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
                new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>())).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected ambiguous projection source-name rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("competing sourceName");
    }

    [Test]
    public async Task MarkedProjectionCannotOmitItsManifest()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@type":["https://www.w3.org/2019/wot/td#Thing",
              "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projection"]}
            """));
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
                new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>())).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected missing projection-manifest rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ExpandedProjectionManifestNamesRetainJsonPointerSlashEscaping()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@type":["https://www.w3.org/2019/wot/td#Thing",
              "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projection"],
             "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projects":[
               {"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#sourceName":"pump",
                "href":"source.json","type":"application/td+json"}]}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
            new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].Reference.SourcePointer).IsEqualTo(
            "/https:~1~1raw.githubusercontent.com~1marcschier~1wot-thing-description~1main~1proposals~1wot-projections~1context.experimental-v1.jsonld#projects/0");
    }

    [Test]
    public async Task UnmarkedProjectionDiscoveryStillChecksCapturedContextsAndCancellation()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("{}"));
        var contexts = new Dictionary<Uri, FederationDocument>();
        var uri = new Uri("https://example.test/plan.json");
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts);
        await Assert.That(references.Count).IsEqualTo(0);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document, uri,
                WotReferenceTargetKind.ThingDescription, contexts, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
                new(Encoding.UTF8.GetBytes("""{"@context":"https://uncaptured.example.test/context.jsonld"}""")),
                uri, WotReferenceTargetKind.ThingDescription, contexts)).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected uncaptured projection-context rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionEnvelopeReadsNestedIdentityOnlyOnTheExpandedRoot(bool ordinaryChild)
    {
        var term = ordinaryChild ? "urn:example:child" : "@nest";
        var document = new FederationDocument(Encoding.UTF8.GetBytes($$$$"""
            {
              "@context":{"Thing":"https://www.w3.org/2019/wot/td#Thing","p":"{{{{WotJsonLdBaseResolver.ProjectionVocabulary}}}}",
                          "wrap":"{{{{term}}}}","scenario":{"@id":"p:scenario","@type":"@id"}},
              "@type":["Thing","p:projection"],
              "wrap":{"@id":"urn:example:plan","scenario":"urn:example:scenario"}
            }
            """));
        var uri = new Uri("https://example.test/plan.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        if (ordinaryChild)
        {
            var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ReadProjectionPlanEnvelopeAsync(document, uri, contexts))
                .Throws<FederationException>();
            await Assert.That(failure!.Message).Contains("root must have an absolute id");
            return;
        }
        var envelope = await WotJsonLdBaseResolver.ReadProjectionPlanEnvelopeAsync(document, uri, contexts);
        await Assert.That(envelope.Kind).IsEqualTo(WotReferenceTargetKind.ThingDescription);
        await Assert.That(envelope.ScenarioIri).IsEqualTo("urn:example:scenario");
    }

    [Test]
    [Arguments("href", "other.json")]
    [Arguments("type", "application/tm+json")]
    public async Task ProjectionDiscoveryRejectsConflictingNestedSourceIdentityFields(string field, string value)
    {
        var document = ProjectionDocument($$$"""
            [{"@context":{"wrap":"@nest"},"p:sourceName":"first","href":"first.json","type":"application/td+json",
              "wrap":{"{{{field}}}":"{{{value}}}"}}]
            """, "Thing");
        var failure = await Assert.That(async () => await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
            document, new("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>())).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains($"competing {field} members");
    }

    [Test]
    public async Task ProjectionDiscoveryKeepsNestedManifestPointersAndEntryOrder()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes($$$$"""
            {
              "@context":{"Thing":"https://www.w3.org/2019/wot/td#Thing","p":"{{{{WotJsonLdBaseResolver.ProjectionVocabulary}}}}",
                          "wrap~":"@nest","sourceAlias":"p:sourceName",
                          "href":{"@id":"urn:example:href","@type":"@id"},"type":"urn:example:type"},
              "@type":["Thing","p:projection"],
              "wrap~":[{"p:projects":[
                {"wrap~":{"sourceAlias":"second","href":"second.json","type":"application/td+json"}},
                {"p:sourceName":"first","href":"first.json","type":"application/tm+json"}]}]
            }
            """));
        var sources = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
            document, new("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(sources.Select(source => source.Reference.SourcePointer)
            .SequenceEqual(["/wrap~0/0/p:projects/0", "/wrap~0/0/p:projects/1"])).IsTrue();
        await Assert.That(sources.Select(source => source.Reference.Href)
            .SequenceEqual(["second.json", "first.json"])).IsTrue();
        await Assert.That(sources.Select(source => source.SourceName).SequenceEqual(["second", "first"])).IsTrue();
        await Assert.That(sources[0].Reference.AuthoredMemberObjectPointer).IsEqualTo("/wrap~0/0/p:projects/0/wrap~0");
        await Assert.That(sources[0].TargetKind).IsEqualTo(WotReferenceTargetKind.ThingDescription);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionDiscoveryRejectsConflictingRootDeclarationsUnderNest(bool separateKind)
    {
        var term = separateKind ? "projectionKind" : "projects";
        var conflictingValue = separateKind ? "\"urn:example:kind\"" :
            """[{"p:sourceName":"other","href":"other.json","type":"application/td+json"}]""";
        var document = new FederationDocument(Encoding.UTF8.GetBytes($$$$"""
            {
              "@context":{"Thing":"https://www.w3.org/2019/wot/td#Thing","p":"{{{{WotJsonLdBaseResolver.ProjectionVocabulary}}}}",
                          "wrap":"@nest","href":{"@id":"urn:example:href","@type":"@id"},"type":"urn:example:type"},
              "@type":["Thing","p:projection"],
              "p:projects":[{"p:sourceName":"first","href":"first.json","type":"application/td+json"}],
              "wrap":{"p:{{{{term}}}}":{{{{conflictingValue}}}}}
            }
            """));
        var failure = await Assert.That(async () => await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(
            document, new("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>())).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains(separateKind ? "separate projectionKind" : "competing source manifest");
    }

    [Test]
    public async Task ProjectionSourceDiscoveryUsesSharedInclusiveWorkLimitsAndCancellation()
    {
        var document = ProjectionDocument("""
            [{"p:sourceName":"pump","href":"source.json","type":"application/td+json"}]
            """, "Thing");
        var uri = new Uri("https://example.test/plan.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var measured = new FederationReadBudget();
        var references = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts, measured);
        await Assert.That(references.Count).IsEqualTo(1);
        var atLimit = new FederationReadBudget(new(maxWork: measured.Work));
        var repeated = await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts, atLimit);
        await Assert.That(repeated[0].Reference).IsEqualTo(references[0].Reference);
        await Assert.That(atLimit.Work).IsEqualTo(measured.Work);
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document, uri,
                WotReferenceTargetKind.ThingDescription, contexts, new(new(maxWork: measured.Work - 1))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected adjacent projection work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document, uri,
                WotReferenceTargetKind.ThingDescription, contexts, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionSourceDiscoveryChecksInputAndExpandedResultBounds(bool resultLimit)
    {
        var document = ProjectionDocument("""
            [{"p:sourceName":"pump","href":"source.json","type":"application/td+json"}]
            """, "Thing");
        var limits = resultLimit
            ? new FederationReadLimits(maxResultBytes: 1)
            : new FederationReadLimits(maxObjectBytes: (int)document.Length - 1);
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverProjectionSourceReferencesAsync(document,
                new Uri("https://example.test/plan.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>(), new(limits))).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected projection document-bound rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    private static FederationDocument ProjectionDocument(string entries, params string[] ordinaryTypes)
    {
        var types = ordinaryTypes.Append("p:projection").ToArray();
        return new(Encoding.UTF8.GetBytes("""
            {"@context":{
              "Thing":"https://www.w3.org/2019/wot/td#Thing",
              "tm":"https://www.w3.org/2019/wot/tm#",
              "id":"@id",
              "p":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#",
              "p:scenario":{
                "@id":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#scenario",
                "@type":"@id"
              },
              "p:projects":{
                "@id":"https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#projects",
                "@container":"@list"
              }
            },"@type":
            """ + FederationTestJson.Serialize(types) +
            ",\"id\":\"urn:example:projection\",\"p:scenario\":\"urn:example:scenario\",\"p:projects\":" +
            entries + "}"));
    }

    [Test]
    [Arguments("tm:extends")]
    [Arguments("tm:submodel")]
    [Arguments("td:extends")]
    [Arguments("td:subthing")]
    [Arguments("type")]
    [Arguments("describedby")]
    public async Task DiscoversLiteralReferenceLinksWithUnchangedHrefAndLinkObjectPointer(string relation)
    {
        var document = LinkDocument("[{\"rel\":" + FederationTestJson.Serialize(relation) +
            ""","href":"../models/target.json#/properties/a%2Fb"}]""");
        var references = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
            new Uri("https://example.test/td/document.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/links/0");
        await Assert.That(references[0].PropertyName).IsEqualTo("href");
        await Assert.That(references[0].Operator).IsEqualTo(relation);
        await Assert.That(references[0].Href).IsEqualTo("../models/target.json#/properties/a%2Fb");
        await Assert.That(references[0].Target.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/models/target.json");
        await Assert.That(references[0].Target.Fragment).IsEqualTo("#/properties/a%2Fb");
    }

    [Test]
    public async Task LinkDiscoveryFindsReferencesBesideScopedLanguageMaps()
    {
        var source = LinkDocument("""[{"rel":"tm:extends","href":"urn:example:target"}]""");
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(source))!;
        root["@context"]!["links"]!["@context"]!["names"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"@id":"urn:example:names","@container":"@language"}
            """);
        root["links"]![0]!["names"] = System.Text.Json.Nodes.JsonNode.Parse("""{"en":"Pump","de":"Pumpe"}""");
        var document = new FederationDocument(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var references = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
            new Uri("https://example.test/document.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/links/0");
        await Assert.That(references[0].Operator).IsEqualTo("tm:extends");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    public async Task LinkDiscoveryAcceptsAliasedJsonLdValueObjects()
    {
        var source = LinkDocument("""[{"rel":"tm:extends","href":"urn:example:target"}]""");
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(source))!;
        root["@context"]!["links"]!["@context"]!["label"] = "urn:example:label";
        root["@context"]!["links"]!["@context"]!["value"] = "@value";
        root["links"]![0]!["label"] = System.Text.Json.Nodes.JsonNode.Parse("""{"value":"Pump"}""");
        var document = new FederationDocument(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var references = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
            new Uri("https://example.test/document.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/links/0");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    [Arguments("""[{"wrap":{"rel":"tm:extends"},"href":"urn:example:target"}]""", "/links/0")]
    [Arguments("""[{"rel":"tm:extends","wrap":{"href":"urn:example:target"}}]""", "/links/0/wrap")]
    [Arguments("""[{"wrap":[{"rel":"tm:extends"},{"href":"urn:example:target"}]}]""", "/links/0/wrap/1")]
    [Arguments("""[{"rel":"tm:extends","wrap":{"rel":"alternate"},"href":"urn:example:target"}]""", null)]
    [Arguments("""[{"rel":"tm:extends","href":"urn:example:target","wrap":{"href":"urn:example:target"}}]""", null)]
    public async Task LinkDiscoveryDoesNotLoseReferenceMembersUnderNest(string links, string? memberObjectPath)
    {
        var source = LinkDocument(links);
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(source))!;
        root["@context"]!["links"]!["@context"]!["wrap"] = "@nest";
        var document = new FederationDocument(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var uri = new Uri("https://example.test/document.json");
        var captured = new Dictionary<Uri, FederationDocument>();
        if (memberObjectPath is null)
        {
            var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document, uri,
                    WotReferenceTargetKind.ThingDescription, captured)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            return;
        }

        var linksFound = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, captured);
        var link = linksFound.Single();
        await Assert.That(link.SourcePointer).IsEqualTo("/links/0");
        await Assert.That(link.AuthoredMemberObjectPointer).IsEqualTo(memberObjectPath);
        await Assert.That(link.PropertyName).IsEqualTo("href");
        await Assert.That(link.Operator).IsEqualTo("tm:extends");
        await Assert.That(link.Href).IsEqualTo("urn:example:target");
        var direct = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, link.AuthoredMemberObjectPointer,
            link.PropertyName, link.Href, uri, captured);
        await Assert.That(direct).IsEqualTo(link.Target);
    }

    [Test]
    public async Task LinkMemberAliasesRetainAuthoredSpellingAndEffectiveBase()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context":{
                "edges~name":{
                  "@id":"https://www.w3.org/2019/wot/td#hasLink",
                  "@container":"@set",
                  "@context":{
                    "relationship":"https://www.w3.org/2019/wot/hypermedia#hasRelationType",
                    "target":{
                      "@id":"https://www.w3.org/2019/wot/hypermedia#hasTarget",
                      "@context":{"@base":"https://original.example.test/scoped/document.json"}
                    }
                  }
                }
              },
              "edges~name":[{"relationship":"tm:extends","target":"model.json#/properties/a"}]
            }
            """));
        var uri = new Uri("https://example.test/td/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var legacy = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
            uri, WotReferenceTargetKind.ThingDescription, contexts);
        var references = new List<WotAuthoredReferenceOccurrence>();
        _ = WotJsonLdBaseResolver.DiscoverExpandedReferences(document, uri, contexts, new(), CancellationToken.None,
            links: (WotReferenceTargetKind.ThingDescription, references));

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0]).IsEqualTo(legacy.Single());
        await Assert.That(references[0].SourcePointer).IsEqualTo("/edges~0name/0");
        await Assert.That(references[0].PropertyName).IsEqualTo("target");
        await Assert.That(references[0].Operator).IsEqualTo("tm:extends");
        await Assert.That(references[0].Href).IsEqualTo("model.json#/properties/a");
        await Assert.That(references[0].Target.DocumentUri.AbsoluteUri).IsEqualTo("https://original.example.test/scoped/model.json");
    }

    [Test]
    [Arguments("model:extends")]
    [Arguments("https://www.w3.org/2019/wot/tm#extends")]
    [Arguments("TM:extends")]
    [Arguments("Type")]
    [Arguments("relatedto")]
    [Arguments("@type")]
    [Arguments("td:type")]
    [Arguments("https://www.w3.org/2019/wot/td#type")]
    public async Task LinkRelationsAreLiteralRatherThanVocabularyExpandedOrCaseFolded(string relation)
    {
        var document = LinkDocument("[{\"rel\":" + FederationTestJson.Serialize(relation) +
            ""","href":"urn:example:target"}]""");
        var references = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
            new Uri("https://example.test/document.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(WotReferenceTargetKind.ThingModel, 0)]
    [Arguments(WotReferenceTargetKind.ThingDescription, 1)]
    public async Task OnlyACapturedThingDescriptionContributesATypeLink(
        WotReferenceTargetKind sourceKind, int expectedCount)
    {
        var document = LinkDocument("""[{"rel":"type","href":"urn:example:model"}]""");
        var references = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
            new Uri("https://example.test/document.json"), sourceKind,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(expectedCount);
        if (expectedCount != 0)
        {
            await Assert.That(references[0].Operator).IsEqualTo("type");
        }
    }

    [Test]
    public async Task RepeatedLinkTargetsRemainSeparateAuthoredOccurrencesAndLocalLinksRemainClassified()
    {
        var document = LinkDocument("""
            [
              {"rel":"tm:extends","href":"urn:example:model"},
              {"rel":"tm:extends","href":"urn:example:model"},
              {"rel":"td:subthing","href":"#/properties/a"}
            ]
            """);
        var references = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
            new Uri("https://example.test/document.json"), WotReferenceTargetKind.ThingDescription,
            new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(3);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/links/0");
        await Assert.That(references[1].SourcePointer).IsEqualTo("/links/1");
        await Assert.That(references[0].Href).IsEqualTo(references[1].Href);
        await Assert.That(references[2].SourcePointer).IsEqualTo("/links/2");
        await Assert.That(references[2].Target.IsDocumentLocal).IsTrue();
    }

    [Test]
    public async Task LinkDiscoveryBoundsCumulativeOccurrencesIncludingNestedHrefPointers()
    {
        var nest = new string('n', 500);
        const string href = "urn:example:model";
        const string relation = "tm:extends";
        var document = LinkDocument($$$"""
            [
              {"@context":{"{{{nest}}}":"@nest"},"rel":"{{{relation}}}","{{{nest}}}":{"href":"{{{href}}}"}},
              {"@context":{"{{{nest}}}":"@nest"},"rel":"{{{relation}}}","{{{nest}}}":{"href":"{{{href}}}"}}
            ]
            """);
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var exactBytes = 2 * (2 * "/links/0".Length + 1 + nest.Length + "href".Length + relation.Length + 2 * href.Length);

        var references = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingModel, contexts, new FederationReadBudget(new(maxResultBytes: exactBytes)));
        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references[1].NestedMemberObjectPointer).IsEqualTo("/links/1/" + nest);
        var rejected = await Assert.That(async () => await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingModel, contexts, new FederationReadBudget(new(maxResultBytes: exactBytes - 1))))
            .Throws<FederationException>();
        await Assert.That(rejected!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task LinkDiscoveryBoundsNestedRequirementsWithTheirOccurrences()
    {
        var nest = new string('n', 500);
        const string href = "urn:example:model";
        const string relation = "tm:extends";
        const string floorIri = "https://www.w3.org/2019/wot/tm#minVersion";
        const string floor = "\"1.2.3\"";
        var document = LinkDocument($$$"""
            [
              {"@context":{"{{{nest}}}":"@nest","floor":"{{{floorIri}}}"},"rel":"{{{relation}}}",
               "{{{nest}}}":{"href":"{{{href}}}","floor":{{{floor}}}}},
              {"@context":{"{{{nest}}}":"@nest","floor":"{{{floorIri}}}"},"rel":"{{{relation}}}",
               "{{{nest}}}":{"href":"{{{href}}}","floor":{{{floor}}}}}
            ]
            """);
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var exactBytes = 2 * (2 * "/links/0".Length + 1 + nest.Length + "href".Length + relation.Length
            + 2 * href.Length + floorIri.Length + floor.Length);
        var requirements = new Dictionary<string, List<WotNestedLinkRequirement>>(StringComparer.Ordinal);

        await Assert.That(Discover(exactBytes).Count).IsEqualTo(2);
        await Assert.That(requirements["/links/1"].Single().Value.GetRawText()).IsEqualTo(floor);
        requirements.Clear();
        var rejected = await Assert.That(() => Discover(exactBytes - 1)).Throws<FederationException>();
        await Assert.That(rejected!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(requirements.ContainsKey("/links/1")).IsFalse();

        IReadOnlyList<WotAuthoredReferenceOccurrence> Discover(int bytes) =>
            WotJsonLdBaseResolver.DiscoverExpandedLinkReferences(document, uri, WotReferenceTargetKind.ThingModel,
                contexts, new(new(maxResultBytes: bytes)), CancellationToken.None, nestedLinkRequirements: requirements);
    }

    [Test]
    public async Task EmptyLinkHrefCanIdentifyAnExternalDocumentThroughItsCapturedEffectiveBase()
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(
            LinkDocument("""[{"rel":"tm:extends","href":""}]""")))!;
        root["links"]![0]!["@context"] = System.Text.Json.Nodes.JsonNode.Parse(
            """{"@base":"https://models.example.test/target.json"}""");
        var document = new FederationDocument(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var references = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
            new Uri("https://models.example.test/source.json"), WotReferenceTargetKind.ThingModel,
            new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/links/0");
        await Assert.That(references[0].Operator).IsEqualTo("tm:extends");
        await Assert.That(references[0].Href).IsEqualTo("");
        await Assert.That(references[0].Target.DocumentUri.AbsoluteUri).IsEqualTo("https://models.example.test/target.json");
        await Assert.That(references[0].Target.Fragment).IsNull();
        await Assert.That(references[0].Target.IsDocumentLocal).IsFalse();
    }

    [Test]
    [Arguments("""{"rel":"tm:extends"}""")]
    [Arguments("""{"rel":"tm:extends","href":null}""")]
    [Arguments("""{"rel":"tm:extends","href":1}""")]
    [Arguments("""{"rel":"tm:extends","href":["urn:example:target"]}""")]
    [Arguments("""{"rel":"tm:extends","href":{"@id":"urn:example:target"}}""")]
    [Arguments("""{"rel":["tm:extends"],"href":"urn:example:target"}""")]
    [Arguments("""{"rel":false,"href":"urn:example:target"}""")]
    [Arguments("""{"rel":"tm:extends","relation":"tm:extends","href":"urn:example:target"}""")]
    [Arguments("""{"rel":"tm:extends","href":"urn:example:target","target":"urn:example:target"}""")]
    public async Task ReferenceLinksRejectMissingMalformedOrCompetingSemanticMembers(string link)
    {
        var document = LinkDocument("[" + link + "]");
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document,
                uri, WotReferenceTargetKind.ThingDescription, contexts)).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected invalid reference-link rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var replacement = await Assert.That(() =>
            WotJsonLdBaseResolver.DiscoverExpandedReferences(document, uri, contexts, new(), CancellationToken.None,
                links: (WotReferenceTargetKind.ThingDescription, []))).Throws<FederationException>();
        await Assert.That(replacement!.Code).IsEqualTo(failure.Code);
        await Assert.That(replacement.Message).IsEqualTo(failure.Message);
    }

    [Test]
    [Arguments("null")]
    [Arguments("""{"rel":"tm:extends","href":"urn:example:target"}""")]
    [Arguments("[1]")]
    public async Task LinkDiscoveryRejectsNonArrayCollectionsAndNonObjectEntries(string links)
    {
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(LinkDocument(links),
                new Uri("https://example.test/document.json"), WotReferenceTargetKind.ThingDescription,
                new Dictionary<Uri, FederationDocument>())).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected invalid link-collection rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task LinkDiscoveryIsEmptyCancellableAndBoundedWithoutReturningAPartialList()
    {
        var document = LinkDocument("[]");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var uri = new Uri("https://example.test/document.json");
        var empty = await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document, uri,
            WotReferenceTargetKind.ThingDescription, contexts);
        await Assert.That(empty.Count).IsEqualTo(0);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document, uri,
                WotReferenceTargetKind.ThingDescription, contexts, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverLinkReferencesAsync(document, uri,
                WotReferenceTargetKind.ThingDescription, contexts, new(new(maxWork: 1))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected shared link-discovery limits.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    private static FederationDocument LinkDocument(string links) => new(Encoding.UTF8.GetBytes("""
        {
          "@context":{
            "@vocab":"urn:example:",
            "model":"https://www.w3.org/2019/wot/tm#",
            "links":{
              "@id":"https://www.w3.org/2019/wot/td#hasLink",
              "@container":"@set",
              "@context":{
                "rel":"https://www.w3.org/2019/wot/hypermedia#hasRelationType",
                "relation":"https://www.w3.org/2019/wot/hypermedia#hasRelationType",
                "href":{"@id":"https://www.w3.org/2019/wot/hypermedia#hasTarget",
                        "@type":"http://www.w3.org/2001/XMLSchema#anyURI"},
                "target":"https://www.w3.org/2019/wot/hypermedia#hasTarget"
              }
            }
          },
          "links":
        """ + links + "}"));

    [Test]
    public async Task DiscoversOrdinaryReferencesByExpandedMeaningAndPreservesAuthoredPointersAndHrefs()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context": {
                "@vocab": "urn:example:",
                "model": "https://www.w3.org/2019/wot/tm#",
                "descriptionRef": "https://www.w3.org/2019/wot/td#ref",
                "tm": "urn:not-the-tm-vocabulary:"
              },
              "properties": {
                "a/b~c": {
                  "model:ref": "../models/device.json#/properties/a%2Fb",
                  "tm:ref": "urn:not-a-dependency"
                }
              },
              "children": [
                {"descriptionRef":"#/properties/a~1b~0c"},
                {"model:ref":"urn:example:other#/"}
              ]
            }
            """), documentBase: "https://example.test/td/document.json");
        var original = await ReadBytesAsync(document);
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/td/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(3);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/properties/a~1b~0c");
        await Assert.That(references[0].PropertyName).IsEqualTo("model:ref");
        await Assert.That(references[0].Operator).IsEqualTo("tm:ref");
        await Assert.That(references[0].Href).IsEqualTo("../models/device.json#/properties/a%2Fb");
        await Assert.That(references[0].Target.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/models/device.json");
        await Assert.That(references[0].Target.Fragment).IsEqualTo("#/properties/a%2Fb");
        await Assert.That(references[1].SourcePointer).IsEqualTo("/children/0");
        await Assert.That(references[1].Operator).IsEqualTo("td:ref");
        await Assert.That(references[1].Target.IsDocumentLocal).IsTrue();
        await Assert.That(references[2].SourcePointer).IsEqualTo("/children/1");
        await Assert.That(references[2].Target.IsDocumentLocal).IsFalse();
        await Assert.That((await ReadBytesAsync(document)).SequenceEqual(original)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MemberMeaningHonorsPropertyAndTypeScopedContexts(bool typeScoped)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes(typeScoped
            ? """
              {
                "@context": {
                  "@vocab":"urn:example:",
                  "Scoped": {"@id":"urn:example:Scoped","@context":{
                    "ref":"https://www.w3.org/2019/wot/td#ref"
                  }}
                },
                "nested":{"@type":"Scoped","ref":"urn:example:target"}
              }
              """
            : """
              {
                "@context": {
                  "@vocab":"urn:example:",
                  "nested":{"@id":"urn:example:nested","@context":{
                    "ref":"https://www.w3.org/2019/wot/tm#ref"
                  }}
                },
                "nested":{"ref":"urn:example:target"}
              }
              """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/nested");
        await Assert.That(references[0].Operator).IsEqualTo(typeScoped ? "td:ref" : "tm:ref");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    public async Task MemberMeaningSurvivesContextResetWithoutRestoringRemovedAliases()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context":{"@vocab":"urn:example:","model":"https://www.w3.org/2019/wot/tm#"},
              "nested":{
                "@context":null,
                "model:ref":"urn:not-a-dependency",
                "https://www.w3.org/2019/wot/td#ref":"urn:example:target"
              }
            }
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/nested");
        await Assert.That(references[0].PropertyName).IsEqualTo("https://www.w3.org/2019/wot/td#ref");
        await Assert.That(references[0].Operator).IsEqualTo("td:ref");
    }

    [Test]
    public async Task MemberMeaningDoesNotInterpretReferenceShapedMembersInsideJsonLiterals()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context":{
                "@vocab":"urn:example:",
                "tm":"https://www.w3.org/2019/wot/tm#",
                "literal":{"@id":"urn:example:literal","@type":"@json"}
              },
              "literal":{"tm:ref":"urn:not-a-dependency"},
              "tm:ref":"urn:example:target"
            }
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    public async Task NonPropagatingContextAppliesOnlyToTheObjectWhereItWasDeclared()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context":{"@vocab":"urn:example:","ref":"https://www.w3.org/2019/wot/tm#ref"},
              "nested":{
                "@context":{"@propagate":false,"ref":"https://www.w3.org/2019/wot/td#ref"},
                "ref":"urn:example:td",
                "child":{"ref":"urn:example:tm"}
              }
            }
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/nested");
        await Assert.That(references[0].Operator).IsEqualTo("td:ref");
        await Assert.That(references[1].SourcePointer).IsEqualTo("/nested/child");
        await Assert.That(references[1].Operator).IsEqualTo("tm:ref");
    }

    [Test]
    [Arguments("@index")]
    [Arguments("@id")]
    [Arguments("@type")]
    public async Task ReferenceDiscoveryPreservesAuthoredContainerKeys(string container)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """
            {"@context":{
              "@vocab":"urn:example:",
              "ref":"https://www.w3.org/2019/wot/tm#ref",
              "map":{"@id":"urn:example:map","@container":"
            """ + container + """
            "}},"map":{"key/with~escapes":{"ref":"urn:example:target"}}}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/map/key~1with~0escapes");
        await Assert.That(references[0].Operator).IsEqualTo("tm:ref");
    }

    [Test]
    public async Task ContextAliasesForKeywordsDoNotBecomeOrdinaryReferenceMembers()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context":{
                "@vocab":"urn:example:",
                "kind":"@type","identity":"@id",
                "ref":"https://www.w3.org/2019/wot/tm#ref"
              },
              "kind":"urn:example:Thing",
              "identity":"urn:example:source",
              "ref":"urn:example:target"
            }
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].PropertyName).IsEqualTo("ref");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ContextArraysRetainTheOuterContextProcessingPropagationParameter(bool remote)
    {
        const string nestedContext = """
            [{"@propagate":false,"ref":"https://www.w3.org/2019/wot/td#ref"}]
            """;
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":{"@vocab":"urn:example:","ref":"https://www.w3.org/2019/wot/tm#ref"},"nested":{"@context":""" +
            (remote ? "\"https://contexts.example.test/scoped.jsonld\"" : nestedContext) +
            ""","ref":"urn:example:td","child":{"ref":"urn:example:tm"}}}"""));
        var contexts = new Dictionary<Uri, FederationDocument>();
        if (remote)
        {
            contexts.Add(new("https://contexts.example.test/scoped.jsonld"),
                new(Encoding.UTF8.GetBytes("{\"@context\":" + nestedContext + "}")));
        }
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), contexts);

        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/nested");
        await Assert.That(references[0].Operator).IsEqualTo("td:ref");
        await Assert.That(references[1].SourcePointer).IsEqualTo("/nested/child");
        // JSON-LD API 4.1.2 reads @propagate from the local context object before array normalization.
        await Assert.That(references[1].Operator).IsEqualTo("td:ref");
    }

    [Test]
    public async Task ReferenceDiscoveryCannotBeDisabledByRedefiningTheUrnPrefix()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{
              "urn":{"@id":"https://unrelated.example.test/","@prefix":true},
              "ref":"https://www.w3.org/2019/wot/tm#ref"
            },"ref":"https://example.test/target.json"}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].Operator).IsEqualTo("tm:ref");
        await Assert.That(references[0].Target.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/target.json");
    }

    [Test]
    public async Task EmptyDiscoveryStillValidatesItsCapturedContexts()
    {
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var empty = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(
            new(Encoding.UTF8.GetBytes("{}")), uri, contexts);
        await Assert.That(empty.Count).IsEqualTo(0);

        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(
                new(Encoding.UTF8.GetBytes("""{"@context":"https://contexts.example.test/missing.jsonld"}""")),
                uri, contexts)).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected validation even without candidate members.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task ReferenceDiscoveryUsesImportedProtectedAndRelativeCapturedContexts()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context":"https://contexts.example.test/contexts/wot.jsonld",
              "nested":{"ref":"urn:example:target"}
            }
            """));
        var contexts = new Dictionary<Uri, FederationDocument>
        {
            [new("https://contexts.example.test/contexts/wot.jsonld")] = new(Encoding.UTF8.GetBytes("""
                {"@context":{"@import":"base.jsonld","nested":{
                  "@id":"urn:example:nested","@context":{"ref":"https://www.w3.org/2019/wot/td#ref"}
                }}}
                """)),
            [new("https://contexts.example.test/contexts/base.jsonld")] = new(Encoding.UTF8.GetBytes("""
                {"@context":{"@protected":true,"@vocab":"urn:example:","term":"urn:example:term"}}
                """))
        };
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), contexts);

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/nested");
        await Assert.That(references[0].Operator).IsEqualTo("td:ref");
    }

    [Test]
    public async Task OrdinaryDiscoveryRetainsBothAliasesForLaterTargetKindAndAmbiguityChecks()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{
              "one":"https://www.w3.org/2019/wot/tm#ref",
              "two":"https://www.w3.org/2019/wot/tm#ref"
            },"one":"urn:example:first","two":"urn:example:second"}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references[0].SourcePointer).IsEqualTo("");
        await Assert.That(references[1].SourcePointer).IsEqualTo("");
        await Assert.That(references[0].PropertyName).IsEqualTo("one");
        await Assert.That(references[1].PropertyName).IsEqualTo("two");
        await Assert.That(references.All(reference => reference.Operator == "tm:ref")).IsTrue();
    }

    [Test]
    [Arguments("null")]
    [Arguments("1")]
    [Arguments("false")]
    [Arguments("""{"@id":"urn:example:target"}""")]
    [Arguments("""["urn:example:target"]""")]
    public async Task OrdinaryReferenceMeaningRequiresAnAuthoredStringRatherThanAJsonLdValueShape(string value)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":{"ref":"https://www.w3.org/2019/wot/tm#ref"},"ref":""" + value + "}"));
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
                new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>()))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid authored reference.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task OrdinaryDiscoveryUsesCapturedRemoteContextsAndRejectsAnUnavailableContext()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":"https://contexts.example.test/wot.jsonld","reference":"urn:example:target"}
            """));
        var context = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"reference":"https://www.w3.org/2019/wot/td#ref"}}
            """));
        var contextBytes = await ReadBytesAsync(context);
        var contexts = new Dictionary<Uri, FederationDocument>
        {
            [new("https://contexts.example.test/wot.jsonld")] = context
        };
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), contexts);
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].Operator).IsEqualTo("td:ref");
        await Assert.That((await ReadBytesAsync(context)).SequenceEqual(contextBytes)).IsTrue();

        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
                new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>()))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected uncaptured context rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task OrdinaryDiscoveryDoesNotTurnLiteralPrefixesOrContextDefinitionsIntoOccurrences()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"tm":"urn:not-tm:","example":"urn:example:","ignored":null},
             "tm:ref":"urn:not-a-dependency","ignored":null,"example:value":"ordinary"}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(0);
    }

    [Test]
    public async Task OrdinaryDiscoveryFindsReferencesBesideJsonLdLanguageMaps()
    {
        var document = LanguageMapDocument();
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("");
        await Assert.That(references[0].Operator).IsEqualTo("tm:ref");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    public async Task OrdinaryDiscoveryFindsReferencesBesideAliasedJsonLdValueObjects()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context":{
                "value":"@value",
                "language":"@language",
                "title":"urn:example:title",
                "opaque":{"@id":"urn:example:opaque","@type":"@json"},
                "ref":"https://www.w3.org/2019/wot/tm#ref"
              },
              "title":{"value":"Pump","language":"en"},
              "opaque":{"@context":{"ref":"https://www.w3.org/2019/wot/tm#ref"},
                        "ref":"urn:not-a-dependency"},
              "ref":"urn:example:target"
            }
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].PropertyName).IsEqualTo("ref");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    public async Task OrdinaryDiscoverySkipsOpaqueWoTSchemaPayloadsByExpandedIri()
    {
        var document = new FederationDocument("""
            {
              "@context":{
                "schema":"https://www.w3.org/2019/wot/json-schema#",
                "initial":"schema:default","sample":"schema:examples",
                "fixed":"schema:const","choices":"schema:enum",
                "default":"urn:example:definition",
                "ref":"https://www.w3.org/2019/wot/tm#ref"
              },
              "initial":{"ref":"urn:example:not-a-default-dependency"},
              "sample":[{"ref":"urn:example:not-an-example-dependency"}],
              "fixed":{"ref":"urn:example:not-a-constant-dependency"},
              "choices":[{"ref":"urn:example:not-an-enum-dependency"}],
              "default":{"ref":"urn:example:actual-dependency"}
            }
            """u8);
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/default");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:actual-dependency");
    }

    [Test]
    [Arguments("@list")]
    [Arguments("@set")]
    public async Task OrdinaryDiscoveryTraversesAliasedJsonLdSetAndListObjects(string keyword)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":{"items":""" + FederationTestJson.Serialize(keyword) + """
            ,"node":"urn:example:node","ref":"https://www.w3.org/2019/wot/tm#ref"},
             "node":{"items":[{"ref":"urn:example:target"}]}}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/node/items/0");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    [Arguments("\"@index\"")]
    [Arguments("\"@id\"")]
    [Arguments("\"@type\"")]
    [Arguments("""["@graph","@index"]""")]
    [Arguments("""["@graph","@id"]""")]
    public async Task OrdinaryDiscoveryTraversesJsonLdKeyMapsWithoutTreatingKeysAsReferences(string container)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes($$$$"""
            {"@context":{"entries":{"@id":"urn:example:entries","@container":{{{{container}}}} },
                         "ref":"https://www.w3.org/2019/wot/tm#ref"},
             "entries":{"ref":{"ref":"urn:example:inner"}},"ref":"urn:example:outer"}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references.Single(reference => reference.SourcePointer == "/entries/ref").Href)
            .IsEqualTo("urn:example:inner");
        await Assert.That(references.Single(reference => reference.SourcePointer == "").Href)
            .IsEqualTo("urn:example:outer");
    }

    [Test]
    [Arguments("@nest", "/@nest")]
    [Arguments("nested~", "/nested~0")]
    public async Task OrdinaryDiscoveryPreservesAuthoredOrderAndPointersAcrossJsonLdNests(string nest, string nestPointer)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes($$$$"""
            {"@context":{"nested~":"@nest","ref":"https://www.w3.org/2019/wot/tm#ref",
                         "alias":"https://www.w3.org/2019/wot/tm#ref"},
             "{{{{nest}}}}":{"alias":"urn:example:shared"},"ref":"urn:example:shared",
             "urn:example:array/items":[{"ref":"urn:example:shared"}]}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        var expected = new[] { (nestPointer, "alias"), ("", "ref"), ("/urn:example:array~1items/0", "ref") };
        await Assert.That(references.Count).IsEqualTo(expected.Length);
        for (var index = 0; index < expected.Length; index++)
        {
            var reference = references[index];
            await Assert.That((reference.SourcePointer, reference.PropertyName)).IsEqualTo(expected[index]);
            await Assert.That(reference.Operator).IsEqualTo("tm:ref");
            await Assert.That(reference.Href).IsEqualTo("urn:example:shared");
        }
    }

    [Test]
    public async Task OrdinaryDiscoveryBoundsCumulativeAuthoredOccurrenceBytes()
    {
        var term = new string('a', 500);
        const string href = "urn:example:shared";
        var input = $$$"""
            {"@context":{"{{{term}}}":"urn:array","ref":"https://www.w3.org/2019/wot/tm#ref"},
             "{{{term}}}":[{"ref":"{{{href}}}"},{"ref":"{{{href}}}"}]}
            """;
        var document = new FederationDocument(Encoding.UTF8.GetBytes(input));
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var expectedBytes = 2 * (term.Length + "/0".Length + 1 + "ref".Length + "tm:ref".Length + 2 * href.Length);

        var exact = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts,
            new FederationReadBudget(new(maxResultBytes: expectedBytes)));
        await Assert.That(exact.Count).IsEqualTo(2);
        await Assert.That(exact[1].SourcePointer).IsEqualTo("/" + term + "/1");

        var rejected = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts,
                new FederationReadBudget(new(maxResultBytes: expectedBytes - 1)))).Throws<FederationException>();
        await Assert.That(rejected!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task OrdinaryDiscoveryTraversesJsonLdReverseNodes()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"related":"urn:example:related","ref":"https://www.w3.org/2019/wot/tm#ref"},
             "@reverse":{"related":{"ref":"urn:example:inner"}},"ref":"urn:example:outer"}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(references.Count).IsEqualTo(2);
        await Assert.That(references.Single(reference => reference.SourcePointer == "/@reverse/related").Href)
            .IsEqualTo("urn:example:inner");
        await Assert.That(references.Single(reference => reference.SourcePointer == "").Href)
            .IsEqualTo("urn:example:outer");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AliasedJsonLdValueObjectKeywordsUseScopedCapturedContexts(bool capturedContext)
    {
        const string scopedContext = """
            {"content":"@value","language":"@language","index":"@index"}
            """;
        var contextUri = new Uri("https://contexts.example.test/value.jsonld");
        var scoped = capturedContext ? FederationTestJson.Serialize(contextUri.AbsoluteUri) : scopedContext;
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":{"label":{"@id":"urn:example:label","@context":""" + scoped + """
            },"ref":"https://www.w3.org/2019/wot/tm#ref"},
             "label":{"content":"Pump","language":"en","index":"original"},"ref":"urn:example:target"}
            """));
        var contexts = new Dictionary<Uri, FederationDocument>();
        if (capturedContext)
        {
            contexts.Add(contextUri, new(Encoding.UTF8.GetBytes("{\"@context\":" + scopedContext + "}")));
        }
        var uri = new Uri("https://example.test/document.json");
        foreach (var member in new[] { "content", "language", "index" })
        {
            await Assert.That(await WotJsonLdBaseResolver.ExpandMemberIriAsync(
                document, "/label", member, uri, contexts)).IsNull();
            await Assert.That(WotJsonLdBaseResolver.ExpandAuthoredMemberIri(
                document, "/label", member, uri, contexts, new(), CancellationToken.None)).IsNull();
        }
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts);
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    [Arguments("@value")]
    [Arguments("@list")]
    [Arguments("@set")]
    public async Task AliasedJsonLdObjectsRejectInvalidAuthoredSemanticProperties(string keyword)
    {
        var value = keyword == "@value" ? "\"Pump\"" : "[]";
        var document = new FederationDocument(Encoding.UTF8.GetBytes($$"""
            {"@context":{"content":{{FederationTestJson.Serialize(keyword)}},"node":"urn:example:node",
                         "unexpected":"urn:example:unexpected","ref":"https://www.w3.org/2019/wot/tm#ref"},
             "node":{"content":{{value}},"unexpected":"invalid"},"ref":"urn:example:target"}
            """));
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
                new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>()))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid authored object.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task AliasedJsonLdValueObjectProbeHonorsWorkLimitsAndCancellation()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"label":"urn:example:label","content":"@value"},"label":{"content":"Pump"}}
            """));
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var measured = new FederationReadBudget();
        await Assert.That(await WotJsonLdBaseResolver.ExpandMemberIriAsync(
            document, "/label", "content", uri, contexts, measured)).IsNull();
        var atLimit = new FederationReadBudget(new(maxWork: measured.Work));
        await Assert.That(await WotJsonLdBaseResolver.ExpandMemberIriAsync(
            document, "/label", "content", uri, contexts, atLimit)).IsNull();
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "/label", "content", uri, contexts,
                new(new(maxWork: measured.Work - 1)))).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected value-object work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () =>
            await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "/label", "content", uri, contexts,
                cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments("", "titles", "urn:example:title")]
    [Arguments("", "tm:ref", "https://www.w3.org/2019/wot/tm#ref")]
    [Arguments("/titles", "en", null)]
    public async Task MemberExpansionDistinguishesLanguageMapKeysFromProperties(
        string sourcePointer, string member, string? expected)
    {
        var iri = await WotJsonLdBaseResolver.ExpandMemberIriAsync(LanguageMapDocument(), sourcePointer, member,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(iri).IsEqualTo(expected);
    }

    private static FederationDocument LanguageMapDocument() =>
        new(Encoding.UTF8.GetBytes("""
            {
              "@context":{
                "tm":"https://www.w3.org/2019/wot/tm#",
                "titles":{"@id":"urn:example:title","@container":"@language"}
              },
              "titles":{"en":"Pump"},
              "tm:ref":"urn:example:target"
            }
            """));

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task OrdinaryDiscoveryUsesScopedLanguageMapDefinitions(
        bool capturedContext, bool setContainer)
    {
        var container = setContainer ? """["@language","@set"]""" : "\"@language\"";
        var scopedContext = """
            {"labels":{"@id":"urn:example:labels","@container":CONTAINER},
             "dependency":"https://www.w3.org/2019/wot/td#ref"}
            """.Replace("CONTAINER", container, StringComparison.Ordinal);
        var contextUri = new Uri("https://contexts.example.test/scoped-language.jsonld");
        var scoped = capturedContext ? FederationTestJson.Serialize(contextUri.AbsoluteUri) : scopedContext;
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":{"section":{"@id":"urn:example:section","@context":""" + scoped +
            """}},"section":{"labels":{"en":"Pump","de":"Pumpe","@none":"Unnamed"},"dependency":"urn:example:target"}}"""));
        var contexts = new Dictionary<Uri, FederationDocument>();
        FederationDocument? captured = null;
        byte[]? original = null;
        if (capturedContext)
        {
            captured = new(Encoding.UTF8.GetBytes("{\"@context\":" + scopedContext + "}"));
            original = await ReadBytesAsync(captured);
            contexts.Add(contextUri, captured);
        }

        var uri = new Uri("https://example.test/document.json");
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts);
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/section");
        await Assert.That(references[0].PropertyName).IsEqualTo("dependency");
        await Assert.That(references[0].Operator).IsEqualTo("td:ref");
        await Assert.That(await WotJsonLdBaseResolver.ExpandMemberIriAsync(
            document, "/section/labels", "en", uri, contexts)).IsNull();
        if (captured is not null)
        {
            await Assert.That((await ReadBytesAsync(captured)).SequenceEqual(original!)).IsTrue();
        }
    }

    [Test]
    public async Task LanguageMapMemberProbeAvoidsOccupiedLanguageTags()
    {
        var marker = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes("/titles\nen"))).ToLowerInvariant();
        var occupied = "en-x-" + marker[..8];
        var root = System.Text.Json.Nodes.JsonNode.Parse(await ReadBytesAsync(LanguageMapDocument()))!;
        root["titles"]![occupied] = "Private";
        var document = new FederationDocument(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var measured = new FederationReadBudget();

        await Assert.That(await WotJsonLdBaseResolver.ExpandMemberIriAsync(
            document, "/titles", "en", uri, contexts, measured)).IsNull();
        var exact = new FederationReadBudget(new(maxWork: measured.Work));
        await Assert.That(await WotJsonLdBaseResolver.ExpandMemberIriAsync(
            document, "/titles", "en", uri, contexts, exact)).IsNull();
        await Assert.That(exact.Work).IsEqualTo(measured.Work);
        var below = new FederationReadBudget(new(maxWork: measured.Work - 1));
        var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "/titles", "en", uri, contexts, below))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded member-probe retries.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts);
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    public async Task LanguageMapDiscoveryRejectsWarningsFromTheAuthoredDocument()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"labels":{"@id":"urn:example:labels","@container":"@language"},
                         "ref":"https://www.w3.org/2019/wot/tm#ref"},
             "labels":{"en_US":"Invalid"},"ref":"urn:example:target"}
            """));
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
                new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>()))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected invalid language tag.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task LanguageMapMemberExpansionHonorsWorkLimitsAndCancellation()
    {
        var document = LanguageMapDocument();
        var uri = new Uri("https://example.test/document.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var measured = new FederationReadBudget();
        await Assert.That(await WotJsonLdBaseResolver.ExpandMemberIriAsync(
            document, "/titles", "en", uri, contexts, measured)).IsNull();

        var atLimit = new FederationReadBudget(new(maxWork: measured.Work));
        await Assert.That(await WotJsonLdBaseResolver.ExpandMemberIriAsync(
            document, "/titles", "en", uri, contexts, atLimit)).IsNull();
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "/titles", "en", uri, contexts,
                new(new(maxWork: measured.Work - 1)))).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected language-map work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () =>
            await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "/titles", "en", uri, contexts,
                cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments("unmapped", "\"ignored\":{\"tm:ref\":\"urn:example:hidden\"}")]
    [Arguments("json", "\"payload\":{\"tm:ref\":\"urn:example:hidden\"}")]
    [Arguments("local-context-under-unmapped", "\"ignored\":{\"@context\":{\"tm\":\"https://www.w3.org/2019/wot/tm#\"},\"tm:ref\":\"urn:example:hidden\"}")]
    public async Task OrdinaryDiscoveryIgnoresReferencesInsideUnexpandedJsonLdValues(string _, string members)
    {
        var json = "{\"@context\":{\"tm\":\"https://www.w3.org/2019/wot/tm#\",\"ignored\":null," +
            "\"payload\":{\"@id\":\"https://example.test/payload\",\"@type\":\"@json\"}}," + members + "}";
        var document = new FederationDocument(Encoding.UTF8.GetBytes(json));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("@included")]
    [Arguments("@graph")]
    public async Task OrdinaryDiscoveryFindsReferencesInExpandedJsonLdNodeContainers(string container)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes($$"""
            {"@context":{"tm":"https://www.w3.org/2019/wot/tm#"},
             "{{container}}":[{"tm:ref":"urn:example:visible"}]}
            """));
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo($"/{container}/0");
        await Assert.That(references[0].Operator).IsEqualTo("tm:ref");
        await Assert.That(references[0].Href).IsEqualTo("urn:example:visible");
    }

    [Test]
    public async Task OrdinaryDiscoveryCancellationAndWorkExhaustionCannotReturnPartialOccurrences()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"tm":"https://www.w3.org/2019/wot/tm#"},"tm:ref":"urn:example:target"}
            """));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () => await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>(),
            cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();

        var budget = new FederationReadBudget(new(maxWork: 1));
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
                new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>(), budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative discovery limits.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AuthoredAliasesCannotImpersonateASyntheticMemberMeaning(bool capturedContext)
    {
        var marker = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes("\nref"))).ToLowerInvariant();
        var predicate = "https://xregistry.invalid/.well-known/jsonld-probe/member/" + marker;
        var context = $$"""
            {"alias":{"@id":"{{predicate}}","@type":"@id"},"ref":null}
            """;
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":""" + (capturedContext ? "\"https://contexts.example.test/context.jsonld\"" : context) +
            ""","alias":"https://www.w3.org/2019/wot/tm#ref","ref":"urn:not-a-dependency"}"""));
        var contexts = new Dictionary<Uri, FederationDocument>();
        if (capturedContext)
        {
            contexts.Add(new("https://contexts.example.test/context.jsonld"),
                new(Encoding.UTF8.GetBytes("{\"@context\":" + context + "}")));
        }
        var meaning = await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "", "ref",
            new Uri("https://example.test/document.json"), contexts);

        await Assert.That(meaning).IsNull();
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document,
            new Uri("https://example.test/document.json"), contexts);
        await Assert.That(references.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LanguageTagProbesAvoidProtectedTermsInCapturedContexts(bool capturedContext)
    {
        var marker = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes("\nref"))).ToLowerInvariant();
        var suffix = Convert.ToUInt32(marker[..8], 16);
        var first = "en-x-" + suffix.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        var second = "en-x-" + unchecked(suffix + 1).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        var context = $$"""
            {"@protected":true,"{{first}}":"urn:example:first","{{second}}":"urn:example:second",
             "ref":"https://www.w3.org/2019/wot/tm#ref"}
            """;
        var contextUri = new Uri("https://contexts.example.test/protected-language-tags.jsonld");
        var authoredContext = capturedContext ? FederationTestJson.Serialize(contextUri.AbsoluteUri) : context;
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":""" + authoredContext + ""","ref":"urn:example:target"}"""));
        var contexts = new Dictionary<Uri, FederationDocument>();
        if (capturedContext)
        {
            contexts.Add(contextUri, new(Encoding.UTF8.GetBytes("{\"@context\":" + context + "}")));
        }

        var uri = new Uri("https://example.test/document.json");
        var meaning = await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "", "ref", uri, contexts);
        await Assert.That(meaning).IsEqualTo("https://www.w3.org/2019/wot/tm#ref");
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts);
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].Href).IsEqualTo("urn:example:target");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LanguageTagProbeCannotBeImpersonatedByAnAuthoredAliasValue(bool capturedContext)
    {
        var marker = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes("\nref"))).ToLowerInvariant();
        var probeTerm = "en-x-" + marker[..8];
        var context = $$"""
            {"@vocab":"urn:example:","alias":{"@id":"{{probeTerm}}","@type":"@id"},"ref":null}
            """;
        var contextUri = new Uri("https://contexts.example.test/language-alias.jsonld");
        var authoredContext = capturedContext ? FederationTestJson.Serialize(contextUri.AbsoluteUri) : context;
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":""" + authoredContext +
            ""","alias":"https://www.w3.org/2019/wot/tm#ref","ref":"urn:not-a-dependency"}"""));
        var contexts = new Dictionary<Uri, FederationDocument>();
        if (capturedContext)
        {
            contexts.Add(contextUri, new(Encoding.UTF8.GetBytes("{\"@context\":" + context + "}")));
        }

        var uri = new Uri("https://example.test/document.json");
        var meaning = await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "", "ref", uri, contexts);
        await Assert.That(meaning).IsNull();
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts);
        await Assert.That(references.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AuthoredAliasesCannotImpersonateASyntheticResolvedTarget()
    {
        const string reference = "target.json";
        var marker = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes("\nref\n" + reference))).ToLowerInvariant();
        var predicate = "https://xregistry.invalid/.well-known/jsonld-probe/reference/" + marker;
        var document = new FederationDocument(Encoding.UTF8.GetBytes($$"""
            {"@context":{
              "@vocab":"urn:example:",
              "alias":{"@id":"{{predicate}}","@type":"@id"}
            },"alias":"https://incorrect.example.test/target","ref":"target.json"}
            """));
        var resolved = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref", reference,
            new Uri("https://example.test/document.json"), new Dictionary<Uri, FederationDocument>());

        await Assert.That(resolved.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/target.json");
    }

    [Test]
    public async Task MemberExpansionWorkLimitIsInclusiveAndAdjacentExhaustionRejects()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"ref":"https://www.w3.org/2019/wot/tm#ref"},"ref":"urn:example:target"}
            """));
        var contexts = new Dictionary<Uri, FederationDocument>();
        var measured = new FederationReadBudget();
        var meaning = await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "", "ref",
            new Uri("https://example.test/document.json"), contexts, measured);
        await Assert.That(meaning).IsEqualTo("https://www.w3.org/2019/wot/tm#ref");
        var atLimit = new FederationReadBudget(new(maxWork: measured.Work));
        var repeated = await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "", "ref",
            new Uri("https://example.test/document.json"), contexts, atLimit);
        await Assert.That(repeated).IsEqualTo(meaning);
        await Assert.That(atLimit.Work).IsEqualTo(measured.Work);

        var belowLimit = new FederationReadBudget(new(maxWork: measured.Work - 1));
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "", "ref",
                new Uri("https://example.test/document.json"), contexts, belowLimit))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected adjacent work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments("target.json#/properties/a", "https://scoped.example.test/models/target.json", "#/properties/a")]
    [Arguments("", "https://scoped.example.test/models/current.json", "#inherited")]
    [Arguments("#", "https://scoped.example.test/models/current.json", "#")]
    public async Task OrdinaryReferenceUsesItsOwnPropertyScopedBaseAndPreservesEmptyReferenceFragment(
        string href, string expectedDocumentUri, string expectedFragment)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":{"ref":{
              "@id":"https://www.w3.org/2019/wot/tm#ref",
              "@context":{"@base":"https://scoped.example.test/models/current.json#inherited"}
            }},"ref":
            """ + FederationTestJson.Serialize(href) + "}"));
        var uri = new Uri("https://example.test/document.json");
        var captured = new Dictionary<Uri, FederationDocument>();
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured);
        var replacement = WotJsonLdBaseResolver.DiscoverExpandedReferences(document, uri, captured,
            new FederationReadBudget(), CancellationToken.None);

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].Href).IsEqualTo(href);
        await Assert.That(references[0].Target.DocumentUri.AbsoluteUri).IsEqualTo(expectedDocumentUri);
        await Assert.That(references[0].Target.Fragment).IsEqualTo(expectedFragment);
        await Assert.That(replacement.Single()).IsEqualTo(references[0]);
    }

    [Test]
    public async Task ScalarReferenceRetainsTheContainingNonPropagatingBaseDuringScopedExpansion()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context":{"@vocab":"urn:example:","@base":"https://parent.example.test/document.json"},
              "nested":{
                "@context":{"@propagate":false,"@base":"https://child.example.test/document.json",
                            "ref":"https://www.w3.org/2019/wot/tm#ref"},
                "ref":"target.json"
              }
            }
            """));
        var uri = new Uri("https://example.test/document.json");
        var captured = new Dictionary<Uri, FederationDocument>();
        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured);
        var replacement = WotJsonLdBaseResolver.DiscoverExpandedReferences(document, uri, captured,
            new FederationReadBudget(), CancellationToken.None);

        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo("/nested");
        await Assert.That(references[0].Target.DocumentUri.AbsoluteUri).IsEqualTo("https://child.example.test/target.json");
        await Assert.That(replacement.Single()).IsEqualTo(references[0]);
    }

    [Test]
    [Arguments(false, "relative.json#/properties/one", FederationErrorCode.UnsupportedOperation)]
    [Arguments(true, "https://name:password@example.test/reference", FederationErrorCode.PolicyDenied)]
    public async Task ExpandedReferenceDiscoveryPreservesCapturedContextAndUriPolicyFailures(
        bool captureImport, string href, FederationErrorCode expected)
    {
        var uri = new Uri("https://example.test/entry/document.json");
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"@context":{"@import":"terms.json"},"ref":""" + FederationTestJson.Serialize(href) + "}"));
        var captured = new Dictionary<Uri, FederationDocument>();
        if (captureImport)
        {
            captured[new("https://example.test/entry/terms.json")] = new("""
                {"@context":{"ref":"https://www.w3.org/2019/wot/tm#ref"}}
                """u8);
        }

        var legacy = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured)).Throws<FederationException>();
        var replacement = await Assert.That(() =>
            WotJsonLdBaseResolver.DiscoverExpandedReferences(document, uri, captured, new(), CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(legacy!.Code).IsEqualTo(expected);
        await Assert.That(replacement!.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task ExpandedReferenceDiscoveryAgreesOnImportedAliasesAndScopedTargets()
    {
        var uri = new Uri("https://example.test/entry/document.json");
        var document = new FederationDocument("""
            {"@context":{"@import":"terms.json","children":"urn:children"},
             "children":[{"ref":"first.json"},{"ref":"second.json#/properties/item"}]}
            """u8);
        var captured = new Dictionary<Uri, FederationDocument>
        {
            [new("https://example.test/entry/terms.json")] = new("""
                {"@context":{"ref":{"@id":"https://www.w3.org/2019/wot/td#ref",
                                    "@context":{"@base":"https://other.example.test/targets/"}}}}
                """u8)
        };

        var legacy = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured);
        var replacement = WotJsonLdBaseResolver.DiscoverExpandedReferences(document, uri, captured, new(), CancellationToken.None);

        await Assert.That(legacy.Count).IsEqualTo(2);
        await Assert.That(replacement.Count).IsEqualTo(legacy.Count);
        await Assert.That(replacement[0]).IsEqualTo(legacy[0]);
        await Assert.That(replacement[1]).IsEqualTo(legacy[1]);
        await Assert.That(replacement[1].Target.DocumentUri.AbsoluteUri).IsEqualTo("https://other.example.test/targets/second.json");
    }

    [Test]
    public async Task ExpandedReferenceDiscoveryPreservesAuthoredOrderAcrossDeferredNests()
    {
        var uri = new Uri("https://example.test/entry/document.json");
        var captured = new Dictionary<Uri, FederationDocument>();
        var document = new FederationDocument("""
            {"@context":{"wrap":"@nest","ref":"https://www.w3.org/2019/wot/tm#ref","next":"urn:next"},
             "wrap":{"ref":"first.json"},"next":{"ref":"second.json"}}
            """u8);

        var legacy = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured);
        var replacement = WotJsonLdBaseResolver.DiscoverExpandedReferences(document, uri, captured, new(), CancellationToken.None);

        await Assert.That(legacy.Count).IsEqualTo(2);
        await Assert.That(replacement.Count).IsEqualTo(2);
        await Assert.That(replacement[0].SourcePointer).IsEqualTo("/wrap");
        await Assert.That(replacement[0]).IsEqualTo(legacy[0]);
        await Assert.That(replacement[1]).IsEqualTo(legacy[1]);
    }

    [Test]
    [Arguments("\"@type\":\"unmapped\",\"wrap\":{\"ref\":\"target.json\"}", "/wrap", true)]
    [Arguments("\"wrap\":[{\"@type\":\"unmapped\"},{\"ref\":\"target.json\"}]", "/wrap/1", true)]
    [Arguments("\"@type\":\"urn:resolved\",\"wrap\":{\"ref\":\"target.json\"}", "/wrap", false)]
    [Arguments("\"other\":{\"@type\":\"unmapped\",\"urn:value\":true},\"wrap\":{\"ref\":\"target.json\"}", "/wrap", false)]
    public async Task NestedReferencesCheckTypesOnTheirExpandedNode(string members, string sourcePointer, bool rejects)
    {
        var uri = new Uri("https://example.test/entry/document.json");
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            $$$"""{"@context":{"wrap":"@nest","ref":"https://www.w3.org/2019/wot/tm#ref","other":"urn:other","unmapped":null},{{{members}}}}"""));
        var captured = new Dictionary<Uri, FederationDocument>();
        if (rejects)
        {
            var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured)).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains("authored type that did not expand to an IRI");
            var directFailure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, sourcePointer, "ref", "target.json", uri, captured))
                .Throws<FederationException>();
            await Assert.That(directFailure!.Message).IsEqualTo(failure.Message);
            return;
        }

        var references = await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured);
        await Assert.That(references.Count).IsEqualTo(1);
        await Assert.That(references[0].SourcePointer).IsEqualTo(sourcePointer);
        await Assert.That(references[0].Target.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/entry/target.json");
        var direct = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, sourcePointer, "ref", "target.json", uri, captured);
        await Assert.That(direct).IsEqualTo(references[0].Target);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task MemberExpansionHonorsInputResultAndRemoteObjectBounds(int bound)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":"https://contexts.example.test/one.jsonld","ref":"urn:example:target"}
            """));
        var contexts = new Dictionary<Uri, FederationDocument>
        {
            [new("https://contexts.example.test/one.jsonld")] = new(Encoding.UTF8.GetBytes("""
                {"@context":"https://contexts.example.test/two.jsonld"}
                """)),
            [new("https://contexts.example.test/two.jsonld")] = new(Encoding.UTF8.GetBytes("""
                {"@context":{"ref":"https://www.w3.org/2019/wot/tm#ref"}}
                """))
        };
        var limits = bound switch
        {
            0 => new FederationReadLimits(maxObjectBytes: (int)document.Length - 1),
            1 => new FederationReadLimits(maxResultBytes: 1),
            _ => new FederationReadLimits(maxObjects: 1)
        };
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "", "ref",
                new Uri("https://example.test/document.json"), contexts, new(limits)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected configured expansion bounds.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DuplicateCapturedContextTermsRejectInBaseAndMemberProcessing(bool expandMember)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"@context":"https://contexts.example.test/context.jsonld","ref":"urn:example:target"}
            """));
        var contexts = new Dictionary<Uri, FederationDocument>
        {
            [new("https://contexts.example.test/context.jsonld")] = new(Encoding.UTF8.GetBytes("""
                {"@context":{"ref":"https://www.w3.org/2019/wot/tm#ref","ref":"urn:other"}}
                """))
        };
        var failure = await Assert.That(async () =>
        {
            if (expandMember)
            {
                await WotJsonLdBaseResolver.ExpandMemberIriAsync(document, "", "ref",
                    new Uri("https://example.test/document.json"), contexts);
            }
            else
            {
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref", "urn:example:target",
                    new Uri("https://example.test/document.json"), contexts);
            }
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected duplicate-context rejection.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    private static async ValueTask<byte[]> ReadBytesAsync(FederationDocument document)
    {
        await using var stream = document.OpenRead();
        using var result = new MemoryStream();
        await stream.CopyToAsync(result);
        return result.ToArray();
    }

    [Test]
    [Arguments("", "https://example.test/models/td.json", null, true)]
    [Arguments("#/properties/status", "https://example.test/models/td.json", "#/properties/status", true)]
    [Arguments("#", "https://example.test/models/td.json", "#", true)]
    [Arguments("./td.json#/events/overheated", "https://example.test/models/td.json", "#/events/overheated", true)]
    [Arguments("../models/td.json#/", "https://example.test/models/td.json", "#/", true)]
    [Arguments("other.json#/properties/status", "https://example.test/models/other.json", "#/properties/status", false)]
    [Arguments("/other.json#/properties/status", "https://example.test/other.json", "#/properties/status", false)]
    [Arguments("//example.test/models/td.json#/properties/status",
        "https://example.test/models/td.json", "#/properties/status", true)]
    [Arguments("//other.example.test/model.json#/properties/status",
        "https://other.example.test/model.json", "#/properties/status", false)]
    [Arguments("//example.test/models/@user.json", "https://example.test/models/@user.json", null, false)]
    [Arguments("//example.test/caf\u00e9#/title", "https://example.test/caf%C3%A9", "#/title", false)]
    [Arguments("td.json?revision=2", "https://example.test/models/td.json?revision=2", null, false)]
    [Arguments("https://EXAMPLE.test:443/models/td.json#/properties/status",
        "https://example.test/models/td.json", "#/properties/status", false)]
    public async Task ResolvesReferenceAgainstCapturedBaseAndClassifiesDocumentLocality(
        string reference, string expectedDocumentUri, string? expectedFragment, bool expectedLocal)
    {
        var result = WotReferenceUriResolver.Resolve(reference,
            new Uri("https://example.test/models/td.json"),
            new Uri("https://example.test/models/td.json#existing"));

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo(expectedDocumentUri);
        await Assert.That(result.Fragment).IsEqualTo(expectedFragment);
        await Assert.That(result.IsDocumentLocal).IsEqualTo(expectedLocal);
    }

    [Test]
    [Arguments("http://127.1/model.json#/value")]
    [Arguments("http://2130706433/model.json#/value")]
    [Arguments("http://0x7f000001/model.json#/value")]
    [Arguments("http://0177.0.0.1/model.json#/value")]
    [Arguments("//127.1/model.json#/value")]
    [Arguments("//0x7f000001/model.json#/value")]
    public async Task NumericRegisteredNameReferencesAreNotClassifiedAsCanonicalIpv4Documents(string reference)
    {
        var parsed = new Uri(reference.StartsWith("//", StringComparison.Ordinal) ? "http:" + reference : reference);
        await Assert.That(parsed.HostNameType).IsEqualTo(UriHostNameType.IPv4);
        await Assert.That(parsed.Host).IsEqualTo("127.0.0.1");

        var failure = await Assert.That(() => WotReferenceUriResolver.Resolve(reference,
                new Uri("http://example.test/consumer.json"), new Uri("http://127.0.0.1/model.json")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric host rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments("")]
    [Arguments("#/value")]
    [Arguments("child.json")]
    [Arguments("/model.json")]
    public async Task RelativeReferencesCannotInheritAReinterpretedNumericBase(string reference)
    {
        var failure = await Assert.That(() => WotReferenceUriResolver.Resolve(reference,
                new Uri("http://127.1/model.json"), new Uri("http://127.0.0.1/model.json")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric base rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments("http://example.test/model.json#/value")]
    [Arguments("//example.test/model.json#/value")]
    public async Task ExplicitSafeAuthoritiesOverrideAnUnusedNumericBase(string reference)
    {
        var result = WotReferenceUriResolver.Resolve(reference, new Uri("http://127.1/base.json"),
            new Uri("http://example.test/model.json"));

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("http://example.test/model.json");
        await Assert.That(result.Fragment).IsEqualTo("#/value");
        await Assert.That(result.IsDocumentLocal).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResolvedTargetsAndContainingDocumentsRejectReinterpretedNumericHosts(bool targetIsNumeric)
    {
        var canonical = new Uri("http://127.0.0.1/model.json");
        var numeric = new Uri("http://127.1/model.json");
        var failure = await Assert.That(() => WotReferenceUriResolver.ResolveTarget(
                targetIsNumeric ? numeric : canonical, targetIsNumeric ? canonical : numeric))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric identity rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task ReferenceResolutionRejectsAReinterpretedContainingDocumentIdentity()
    {
        var failure = await Assert.That(() => WotReferenceUriResolver.Resolve("#/value",
                new Uri("http://127.0.0.1/model.json"), new Uri("http://127.1/model.json")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric containing identity rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments("http://127.0.0.1/model.json")]
    [Arguments("http://127.1.example/model.json")]
    public async Task CanonicalIpv4AndOrdinaryRegisteredNamesRemainAvailable(string identity)
    {
        var source = new Uri(identity);
        var result = WotReferenceUriResolver.Resolve("#/value", source, source);

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo(identity);
        await Assert.That(result.Fragment).IsEqualTo("#/value");
        await Assert.That(result.IsDocumentLocal).IsTrue();
    }

    [Test]
    [Arguments("", "http://[fe80::1%251]/api/root.json?rev=old", null, true)]
    [Arguments("#/value", "http://[fe80::1%251]/api/root.json?rev=old", "#/value", true)]
    [Arguments("?rev=new#/value", "http://[fe80::1%251]/api/root.json?rev=new", "#/value", false)]
    [Arguments("child.json#/value", "http://[fe80::1%251]/api/child.json", "#/value", false)]
    [Arguments("../other.json#/value", "http://[fe80::1%251]/other.json", "#/value", false)]
    [Arguments("/other.json#/value", "http://[fe80::1%251]/other.json", "#/value", false)]
    [Arguments("//[fe80::1%251]/api/root.json?rev=old#/value",
        "http://[fe80::1%251]/api/root.json?rev=old", "#/value", true)]
    [Arguments("//[fe80::1%252]/api/root.json#/value", "http://[fe80::1%252]/api/root.json", "#/value", false)]
    [Arguments("http://[fe80::1%252]/api/root.json#/value", "http://[fe80::1%252]/api/root.json", "#/value", false)]
    [Arguments("http://[fe80::1]/api/root.json#/value", "http://[fe80::1]/api/root.json", "#/value", false)]
    public async Task ScopedIpv6BasesRetainIdentityAcrossRelativeReferences(
        string reference, string expectedDocumentUri, string? expectedFragment, bool expectedLocal)
    {
        var source = new Uri("http://[fe80::1%251]/api/root.json?rev=old");

        var result = WotReferenceUriResolver.Resolve(reference, source, source);

        await Assert.That(result.DocumentUri.GetComponents(UriComponents.SerializationInfoString, UriFormat.UriEscaped))
            .IsEqualTo(expectedDocumentUri);
        await Assert.That(result.Fragment).IsEqualTo(expectedFragment);
        await Assert.That(result.IsDocumentLocal).IsEqualTo(expectedLocal);
    }

    [Test]
    [Arguments("", "http://[fe80::1%251]/api/root.json?rev=old", "#inherited", true)]
    [Arguments("#", "http://[fe80::1%251]/api/root.json?rev=old", "#", true)]
    [Arguments("#replacement", "http://[fe80::1%251]/api/root.json?rev=old", "#replacement", true)]
    [Arguments("?rev=new", "http://[fe80::1%251]/api/root.json?rev=new", null, false)]
    [Arguments("?rev=old#replacement", "http://[fe80::1%251]/api/root.json?rev=old", "#replacement", true)]
    public async Task ScopedIpv6ReferencesPreserveOrReplaceBaseFragment(
        string reference, string expectedDocumentUri, string? expectedFragment, bool expectedLocal)
    {
        var source = new Uri("http://[fe80::1%251]/api/root.json?rev=old#inherited");

        var result = WotReferenceUriResolver.Resolve(reference, source, source);

        await Assert.That(result.DocumentUri.GetComponents(UriComponents.SerializationInfoString, UriFormat.UriEscaped))
            .IsEqualTo(expectedDocumentUri);
        await Assert.That(result.Fragment).IsEqualTo(expectedFragment);
        await Assert.That(result.IsDocumentLocal).IsEqualTo(expectedLocal);
    }

    [Test]
    [Arguments("http://[fe80::1%251]/api/root.json#/value", "http://[fe80::1%251]/api/root.json", true)]
    [Arguments("http://[fe80::1%252]/api/root.json#/value", "http://[fe80::1%252]/api/root.json", false)]
    [Arguments("http://[fe80::1]/api/root.json#/value", "http://[fe80::1]/api/root.json", false)]
    public async Task ScopedIpv6TargetsAreLocalOnlyToTheSameDocumentIdentity(
        string target, string expectedDocumentUri, bool expectedLocal)
    {
        var result = WotReferenceUriResolver.ResolveTarget(new Uri(target),
            new Uri("http://[fe80::1%251]/api/root.json#existing"));

        await Assert.That(result.DocumentUri.GetComponents(UriComponents.SerializationInfoString, UriFormat.UriEscaped))
            .IsEqualTo(expectedDocumentUri);
        await Assert.That(result.Fragment).IsEqualTo("#/value");
        await Assert.That(result.IsDocumentLocal).IsEqualTo(expectedLocal);
    }

    [Test]
    public async Task ReferenceResolutionRejectsRelativeBaseAndContainingUris()
    {
        var absolute = new Uri("https://example.test/root.json");
        var relative = new Uri("root.json", UriKind.Relative);
        Action[] resolutions =
        [
            () => WotReferenceUriResolver.Resolve("#/value", relative, absolute),
            () => WotReferenceUriResolver.Resolve("#/value", absolute, relative),
            () => WotReferenceUriResolver.ResolveTarget(relative, absolute),
            () => WotReferenceUriResolver.ResolveTarget(absolute, relative)
        ];
        foreach (var resolve in resolutions)
        {
            await Check.Error(resolve, FederationErrorCode.InvalidPackage);
        }
    }

    [Test]
    [Arguments("document-uri")]
    [Arguments("document-base")]
    [Arguments("context-key")]
    [Arguments("reference")]
    [Arguments("network-reference")]
    [Arguments("inline-base")]
    [Arguments("nested-base")]
    [Arguments("nested-data-base")]
    [Arguments("array-context")]
    [Arguments("context-url")]
    [Arguments("network-context")]
    [Arguments("context-import")]
    [Arguments("vocab")]
    [Arguments("prefix")]
    [Arguments("term-prefix")]
    [Arguments("remote-base")]
    [Arguments("remote-context-base")]
    [Arguments("remote-nested-context")]
    [Arguments("remote-prefix")]
    public async Task JsonLdRejectsScopedIpv6IdentitiesBeforeResolvingTargets(string input)
    {
        const string scopedUri = "http://[fe80::1%251]/api/model.json";
        const string capturedContext = "https://contexts.example.test/wot.jsonld";
        var reference = input switch
        {
            "reference" => scopedUri + "#/value",
            "network-reference" => "//[fe80::1%251]/api/model.json#/value",
            "prefix" or "term-prefix" or "remote-prefix" => "device:model#/value",
            _ => "#/value"
        };
        var source = input switch
        {
            "inline-base" => """{"@context":{"@base":"http://[fe80::1%251]/api/"},"ref":"#/value"}""",
            "nested-base" => """
                {"@context":{"nested":{"@id":"urn:test:nested",
                  "@context":{"@base":"http://[fe80::1%251]/api/"}}},"ref":"#/value"}
                """,
            "nested-data-base" => """
                {"nested":{"@context":{"@base":"http://[fe80::1%251]/api/"}},"ref":"#/value"}
                """,
            "array-context" => """
                {"@context":[{"@vocab":"urn:example:"},{"@base":"http://[fe80::1%251]/api/"}],"ref":"#/value"}
                """,
            "context-url" => """{"@context":"http://[fe80::1%251]/api/context","ref":"#/value"}""",
            "network-context" => """{"@context":"//[fe80::1%251]/api/context","ref":"#/value"}""",
            "context-import" => """{"@context":{"@import":"http://[fe80::1%251]/api/context"},"ref":"#/value"}""",
            "vocab" => """{"@context":{"@vocab":"http://[fe80::1%251]/api/"},"ref":"#/value"}""",
            "prefix" => """{"@context":{"device":"http://[fe80::1%251]/api/"},"ref":"device:model#/value"}""",
            "term-prefix" => """
                {"@context":{"device":{"@id":"http://[fe80::1%251]/api/","@prefix":true}},
                 "ref":"device:model#/value"}
                """,
            "remote-base" or "remote-context-base" or "remote-nested-context" =>
                """{"@context":"https://contexts.example.test/wot.jsonld","ref":"#/value"}""",
            "remote-prefix" =>
                """{"@context":"https://contexts.example.test/wot.jsonld","ref":"device:model#/value"}""",
            _ => """{"ref":""" + FederationTestJson.Serialize(reference) + "}"
        };
        var document = new FederationDocument(Encoding.UTF8.GetBytes(source),
            documentBase: input == "document-base" ? scopedUri : null);
        var documentUri = new Uri(input == "document-uri" ? scopedUri : "https://example.test/model.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        if (input == "context-key")
        {
            contexts.Add(new Uri(scopedUri), new(Encoding.UTF8.GetBytes("""{"@context":{}}""")));
        }
        else if (input is "remote-base" or "remote-context-base" or "remote-nested-context" or "remote-prefix")
        {
            var context = input switch
            {
                "remote-context-base" => """{"@context":{"@base":"http://[fe80::1%251]/api/"}}""",
                "remote-nested-context" => """
                    {"@context":{"nested":{"@id":"urn:test:nested",
                      "@context":{"@base":"http://[fe80::1%251]/api/"}}}}
                    """,
                "remote-prefix" => """{"@context":{"device":"http://[fe80::1%251]/api/"}}""",
                _ => """{"@context":{}}"""
            };
            contexts.Add(new Uri(capturedContext), new(Encoding.UTF8.GetBytes(context),
                documentBase: input == "remote-base" ? scopedUri : null));
        }
        var budget = new FederationReadBudget();

        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref", reference,
                documentUri, contexts, budget)).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected scoped JSON-LD URI rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(budget.Requests).IsEqualTo(0L);
        var candidateBudget = new FederationReadBudget();
        var candidate = await Assert.That(() => WotJsonLdBaseResolver.ResolveCapturedExpandedReference(
            document, "", "ref", reference, documentUri, contexts, candidateBudget, CancellationToken.None))
            .Throws<FederationException>();
        await Assert.That(candidate!.Code).IsEqualTo(failure.Code);
        await Assert.That(candidateBudget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task JsonLdDoesNotRejectScopedIpv6TextInOrdinaryData()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"label":"http://[fe80::1%251]/api/model.json","ref":"#/value"}
            """));
        var uri = new Uri("https://example.test/model.json");

        var target = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref", "#/value",
            uri, new Dictionary<Uri, FederationDocument>());

        await Assert.That(target.DocumentUri.AbsoluteUri).IsEqualTo(uri.AbsoluteUri);
        await Assert.That(target.Fragment).IsEqualTo("#/value");
        await Assert.That(target.IsDocumentLocal).IsTrue();
    }

    [Test]
    [Arguments("document-uri")]
    [Arguments("document-base")]
    [Arguments("context-key")]
    [Arguments("reference")]
    [Arguments("network-reference")]
    [Arguments("inline-base")]
    [Arguments("context-url")]
    [Arguments("prefix")]
    [Arguments("remote-base")]
    [Arguments("remote-context-base")]
    public async Task JsonLdRejectsReinterpretedNumericHostIdentitiesBeforeTargetSelection(string input)
    {
        const string numericUri = "http://127.1/api/model.json";
        const string capturedContext = "https://contexts.example.test/wot.jsonld";
        var reference = input switch
        {
            "reference" => numericUri + "#/value",
            "network-reference" => "//127.1/api/model.json#/value",
            "prefix" => "device:model#/value",
            _ => "#/value"
        };
        var source = input switch
        {
            "inline-base" => """{"@context":{"@base":"http://127.1/api/"},"ref":"#/value"}""",
            "context-url" => """{"@context":"http://127.1/api/context","ref":"#/value"}""",
            "prefix" => """{"@context":{"device":"http://127.1/api/"},"ref":"device:model#/value"}""",
            "remote-base" or "remote-context-base" =>
                """{"@context":"https://contexts.example.test/wot.jsonld","ref":"#/value"}""",
            _ => """{"ref":""" + FederationTestJson.Serialize(reference) + "}"
        };
        var document = new FederationDocument(Encoding.UTF8.GetBytes(source),
            documentBase: input == "document-base" ? numericUri : null);
        var documentUri = new Uri(input == "document-uri" ? numericUri : "https://example.test/model.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        if (input == "context-key")
        {
            contexts.Add(new Uri(numericUri), new(Encoding.UTF8.GetBytes("""{"@context":{}}""")));
        }
        else if (input == "context-url")
        {
            contexts.Add(new Uri("http://127.0.0.1/api/context"),
                new(Encoding.UTF8.GetBytes("""{"@context":{}}""")));
        }
        else if (input is "remote-base" or "remote-context-base")
        {
            var context = input == "remote-context-base"
                ? """{"@context":{"@base":"http://127.1/api/"}}"""
                : """{"@context":{}}""";
            contexts.Add(new Uri(capturedContext), new(Encoding.UTF8.GetBytes(context),
                documentBase: input == "remote-base" ? numericUri : null));
        }
        var budget = new FederationReadBudget();

        var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref", reference,
                    documentUri, contexts, budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected numeric JSON-LD host rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(budget.Requests).IsEqualTo(0L);
        var candidateBudget = new FederationReadBudget();
        var candidate = await Assert.That(() => WotJsonLdBaseResolver.ResolveCapturedExpandedReference(
            document, "", "ref", reference, documentUri, contexts, candidateBudget, CancellationToken.None))
            .Throws<FederationException>();
        await Assert.That(candidate!.Code).IsEqualTo(failure.Code);
        await Assert.That(candidateBudget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task JsonLdAcceptsCanonicalIpv4AndIgnoresNumericHostTextInOrdinaryData()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"label":"http://127.1/api/model.json","ref":"#/value"}
            """));
        var uri = new Uri("http://127.0.0.1/api/model.json");

        var target = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref", "#/value",
            uri, new Dictionary<Uri, FederationDocument>());

        await Assert.That(target.DocumentUri.AbsoluteUri).IsEqualTo(uri.AbsoluteUri);
        await Assert.That(target.Fragment).IsEqualTo("#/value");
        await Assert.That(target.IsDocumentLocal).IsTrue();
    }

    [Test]
    [Arguments("/target.json#/value", "https://example.test/target.json")]
    [Arguments("//other.example.test/target.json#/value", "https://other.example.test/target.json")]
    public async Task JsonLdResolvesRootedAndNetworkPathReferences(string reference, string expectedDocument)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"ref":""" + FederationTestJson.Serialize(reference) + "}"));
        var uri = new Uri("https://example.test/models/model.json");

        var target = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref",
            reference, uri, new Dictionary<Uri, FederationDocument>());

        await Assert.That(target.DocumentUri.AbsoluteUri).IsEqualTo(expectedDocument);
        await Assert.That(target.Fragment).IsEqualTo("#/value");
        await Assert.That(target.IsDocumentLocal).IsFalse();
    }

    [Test]
    public async Task ReferenceFallbackCollectionSharesInclusiveWork()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""{"ref":"target.json#/p"}"""));
        var uri = new Uri("https://example.test/model.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var measured = new FederationReadBudget();
        var result = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref",
            "target.json#/p", uri, contexts, measured);

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/target.json");
        await Assert.That(result.Fragment).IsEqualTo("#/p");
        await Assert.That(result.IsDocumentLocal).IsFalse();
        await Assert.That(measured.Requests).IsEqualTo(0L);

        var exact = new FederationReadBudget(new(maxWork: measured.Work));
        var repeated = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref",
            "target.json#/p", uri, contexts, exact);
        await Assert.That(repeated.DocumentUri.AbsoluteUri).IsEqualTo(result.DocumentUri.AbsoluteUri);
        await Assert.That(repeated.Fragment).IsEqualTo(result.Fragment);
        await Assert.That(exact.Work).IsEqualTo(measured.Work);

        var below = new FederationReadBudget(new(maxWork: measured.Work - 1));
        var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref",
                    "target.json#/p", uri, contexts, below))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded reference fallback.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(below.Requests).IsEqualTo(0L);

        var cancelled = new FederationReadBudget();
        await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref",
                    "target.json#/p", uri, contexts, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AuthoredAndExpandedProcessingRejectsLargeNamesWithinWorkBound(bool resolveReference)
    {
        var name = new string('x', 4096);
        var json = resolveReference
            ? "{\"@context\":{\"@vocab\":\"urn:example:\",\"ref\":{\"@id\":\"urn:example:ref\",\"@type\":\"@id\"}},\"" +
                name + "\":\"value\",\"ref\":\"target.json\"}"
            : "{\"@context\":{\"@vocab\":\"urn:example:\"},\"" + name + "\":\"value\"}";
        var document = new FederationDocument(Encoding.UTF8.GetBytes(json));
        var budget = new FederationReadBudget(new(maxWork: 500));
        var uri = new Uri("https://example.test/model.json");
        var contexts = new Dictionary<Uri, FederationDocument>();

        var failure = await Assert.That(async () =>
        {
            if (resolveReference)
            {
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref", "target.json",
                    uri, contexts, budget);
            }
            else
            {
                await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, contexts, budget);
            }
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded JSON-LD processing.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsLessThan(500L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task SourcePointerEscapesAndDepthHonorInclusiveWorkBounds()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"a/b~c":[{"@context":null,"ref":"#/value"}]}
            """));
        var uri = new Uri("https://example.test/model.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        const string pointer = "/a~1b~0c/0";
        var measured = new FederationReadBudget(new(maxDepth: 2));
        var result = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, pointer, "ref", "#/value",
            uri, contexts, measured);

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/model.json");
        await Assert.That(result.Fragment).IsEqualTo("#/value");
        await Assert.That(result.IsDocumentLocal).IsTrue();

        var atLimit = new FederationReadBudget(new(maxWork: measured.Work, maxDepth: 2));
        var repeated = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, pointer, "ref", "#/value",
            uri, contexts, atLimit);
        await Assert.That(repeated.Fragment).IsEqualTo(result.Fragment);
        await Assert.That(atLimit.Work).IsEqualTo(measured.Work);

        var belowLimit = new FederationReadBudget(new(maxWork: measured.Work - 1, maxDepth: 2));
        var workFailure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, pointer, "ref", "#/value",
                    uri, contexts, belowLimit))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected adjacent work exhaustion.");
        await Assert.That(workFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var depthFailure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, pointer, "ref", "#/value",
                    uri, contexts, new(new(maxDepth: 1))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a depth limit.");
        await Assert.That(depthFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments("missing-slash")]
    [Arguments("/a~2b")]
    [Arguments("/a~")]
    [Arguments("/a~1b~0c/00")]
    [Arguments("/a~1b~0c/")]
    [Arguments("/a~1b~0c/-1")]
    [Arguments("/a~1b~0c/1")]
    public async Task SourcePointerRejectsMalformedEscapesAndArrayIndexes(string sourcePath)
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {"a/b~c":[{"@context":null,"ref":"#/value"}]}
            """));

        var failure = await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, sourcePath, "ref", "#/value",
                    new Uri("https://example.test/model.json"), new Dictionary<Uri, FederationDocument>()))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an invalid pointer.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task SourcePointerCancellationLeavesTheBudgetUntouched()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""{"ref":"#/value"}"""));
        var budget = new FederationReadBudget();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.That(async () =>
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "/long/path", "ref", "#/value",
                    new Uri("https://example.test/model.json"), new Dictionary<Uri, FederationDocument>(),
                    budget, cancellation.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(budget.Work).IsEqualTo(0L);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false, "bad%reference")]
    [Arguments(true, "bad%reference")]
    [Arguments(false, "/bad%reference")]
    [Arguments(true, "/bad%reference")]
    [Arguments(false, "//example.test/bad%reference")]
    [Arguments(true, "//example.test/bad%reference")]
    [Arguments(false, "//example.test:notaport/model.json")]
    [Arguments(true, "//example.test:notaport/model.json")]
    public async Task RejectsMalformedReferenceUris(bool jsonLd, string reference)
    {
        var uri = new Uri("https://example.test/models/td.json");
        var budget = new FederationReadBudget();
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"ref":""" + FederationTestJson.Serialize(reference) + "}"));
        var failure = await Assert.That(async () =>
        {
            if (jsonLd)
            {
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref",
                    reference, uri, new Dictionary<Uri, FederationDocument>(), budget);
            }
            else
            {
                WotReferenceUriResolver.Resolve(reference, uri, uri);
            }
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected a malformed URI-reference rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false, "//user@example.test/models/td.json")]
    [Arguments(true, "//user@example.test/models/td.json")]
    [Arguments(false, "//user@example.test/caf\u00e9")]
    [Arguments(true, "//user@example.test/caf\u00e9")]
    public async Task RejectsCredentialsInNetworkPathTargets(bool jsonLd, string reference)
    {
        var uri = new Uri("https://example.test/models/td.json");
        var budget = new FederationReadBudget();
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            """{"ref":""" + FederationTestJson.Serialize(reference) + "}"));

        var failure = await Assert.That(async () =>
        {
            if (jsonLd)
            {
                await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", "ref",
                    reference, uri, new Dictionary<Uri, FederationDocument>(), budget);
            }
            else
            {
                WotReferenceUriResolver.Resolve(reference, uri, uri);
            }
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected embedded credentials to be rejected.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task RejectsCredentialsInResolvedTarget()
    {
        var failure = await Assert.That(() => WotReferenceUriResolver.Resolve(
            "https://user:secret@example.test/models/td.json",
            new Uri("https://example.test/models/td.json"),
            new Uri("https://example.test/models/td.json")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected embedded credentials to be rejected.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    [Test]
    public async Task ResolvesNestedInlineJsonLdBaseAtAuthoredReferencePointer()
    {
        const string reference = "model.json#/properties/status";
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context": {
                "@base": "https://example.test/root/document.json",
                "@vocab": "urn:example:"
              },
              "properties": {
                "status": {
                  "@context": { "@base": "https://example.test/nested/document.json" },
                  "tm:ref": "model.json#/properties/status"
                }
              }
            }
            """), documentBase: "https://example.test/registry/document.json");

        var result = await AssertCapturedReferenceParity(document, "/properties/status", "tm:ref", reference);

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/nested/model.json");
        await Assert.That(result.Fragment).IsEqualTo("#/properties/status");
    }

    [Test]
    public async Task ResolvesJsonLdScopedBaseAtAuthoredReferencePointer()
    {
        const string reference = "model.json#/properties/status";
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context": {
                "@vocab": "urn:example:",
                "nested": {
                  "@id": "nested",
                  "@context": { "@base": "https://example.test/scoped/document.json" }
                }
              },
              "nested": {
                "ref": "model.json#/properties/status"
              }
            }
            """), documentBase: "https://example.test/root/document.json");

        var result = await AssertCapturedReferenceParity(document, "/nested", "ref", reference);

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/scoped/model.json");
        await Assert.That(result.Fragment).IsEqualTo("#/properties/status");
    }

    [Test]
    public async Task NestObjectContextResetDoesNotOverrideTheExpandedReferenceBase()
    {
        var uri = new Uri("https://example.test/entry/document.json");
        var document = new FederationDocument("""
            {"@context":{"@base":"https://example.test/expanded/document.json","wrap":"@nest",
             "ref":"https://www.w3.org/2019/wot/tm#ref"},
             "wrap":{"@context":null,"ref":"target.json"}}
            """u8);
        var captured = new Dictionary<Uri, FederationDocument>();
        var discovered = (await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured)).Single();
        await Assert.That(discovered.SourcePointer).IsEqualTo("/wrap");
        await Assert.That(discovered.Target.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/expanded/target.json");

        var direct = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(
            document, discovered.SourcePointer, discovered.PropertyName, discovered.Href, uri, captured);
        await Assert.That(direct).IsEqualTo(discovered.Target);
    }

    [Test]
    public async Task FullyQualifiedReferenceStillChecksItsTypeAfterAContextReset()
    {
        const string referenceName = "https://www.w3.org/2019/wot/tm#ref";
        var uri = new Uri("https://example.test/entry/document.json");
        var document = new FederationDocument("""
            {"@context":null,"@type":"@unmapped","https://www.w3.org/2019/wot/tm#ref":"target.json"}
            """u8);
        var captured = new Dictionary<Uri, FederationDocument>();
        var discoveryFailure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync(document, uri, captured)).Throws<FederationException>();
        var directFailure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, "", referenceName, "target.json", uri, captured))
            .Throws<FederationException>();

        await Assert.That(discoveryFailure!.Message).Contains("authored type that did not expand to an IRI");
        await Assert.That(directFailure!.Message).IsEqualTo(discoveryFailure.Message);
    }

    [Test]
    public async Task ContextResetRestoresTheDocumentBase()
    {
        const string reference = "#/properties/status";
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context": { "@base": "https://example.test/inline/document.json" },
              "properties": {
                "status": {
                  "@context": null,
                  "ref": "#/properties/status"
                }
              }
            }
            """), documentBase: "https://example.test/registry/document.json");

        var result = await AssertCapturedReferenceParity(document, "/properties/status", "ref", reference);

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/registry/document.json");
        await Assert.That(result.Fragment).IsEqualTo("#/properties/status");
    }

    [Test]
    public async Task ScopedContextResetRestoresTheDocumentBase()
    {
        const string reference = "model.json#/properties/status";
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context": {
                "@base": "https://example.test/inline/document.json",
                "nested": { "@id": "urn:example:nested", "@context": null }
              },
              "nested": {
                "ref": "model.json#/properties/status"
              }
            }
            """), documentBase: "https://example.test/registry/document.json");

        var result = await AssertCapturedReferenceParity(document, "/nested", "ref", reference);

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/registry/model.json");
        await Assert.That(result.Fragment).IsEqualTo("#/properties/status");
    }

    private static async Task<WotReferenceUri> AssertCapturedReferenceParity(
        FederationDocument document, string pointer, string name, string reference)
    {
        var uri = new Uri("https://example.test/document-view.json");
        var contexts = new Dictionary<Uri, FederationDocument>();
        var legacy = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document, pointer, name, reference, uri, contexts);
        var budget = new FederationReadBudget();
        var candidate = WotJsonLdBaseResolver.ResolveCapturedExpandedReference(
            document, pointer, name, reference, uri, contexts, budget, CancellationToken.None);
        await Assert.That(candidate).IsEqualTo(legacy);
        await Assert.That(budget.Requests).IsEqualTo(0L);
        return candidate;
    }

    [Test]
    public async Task PreservesBaseFragmentForAnEmptyReference()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""{"ref":""}"""),
            documentBase: "https://example.test/document.json#revision");

        var result = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document,
            "", "ref", "", new Uri("https://example.test/document-view.json"),
            new Dictionary<Uri, FederationDocument>());

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/document.json");
        await Assert.That(result.Fragment).IsEqualTo("#revision");
    }

    [Test]
    public async Task ResolvesRemoteContextOnlyFromCapturedContextSet()
    {
        const string contextUri = "https://contexts.example.test/wot.jsonld";
        const string reference = "#/properties/status";
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context": "https://contexts.example.test/wot.jsonld",
              "urn:example:ref": "#/properties/status"
            }
            """));
        var contexts = new Dictionary<Uri, FederationDocument>
        {
            [new(contextUri)] = new(Encoding.UTF8.GetBytes("""{"@context":{"@vocab":"urn:example:"}}"""))
        };
        var budget = new FederationReadBudget();

        var result = await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document,
            "", "urn:example:ref", reference, new Uri("https://example.test/document-view.json"),
            contexts, budget);

        await Assert.That(result.DocumentUri.AbsoluteUri).IsEqualTo("https://example.test/document-view.json");
        await Assert.That(result.Fragment).IsEqualTo("#/properties/status");
        await Assert.That(budget.ObjectsRead).IsEqualTo(1);
        await Assert.That(budget.BytesRead).IsEqualTo(contexts[new(contextUri)].Length);
    }

    [Test]
    public async Task RejectsRemoteContextAbsentFromCapturedContextSet()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""
            {
              "@context": "https://contexts.example.test/not-captured.jsonld",
              "ref": "#/properties/status"
            }
            """));
        var failure = await Assert.That(async () =>
            await WotJsonLdBaseResolver.ResolveReferenceUriAsync(document,
                "", "ref", "#/properties/status", new Uri("https://example.test/document.json"),
                new Dictionary<Uri, FederationDocument>()))
            .Throws<FederationException>() ??
            throw new InvalidOperationException("Expected a missing captured-context rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }
}
