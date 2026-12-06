// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using VDS.RDF.JsonLd;
using XRegistry.Federation;
using static XRegistry.Federation.WotJsonLdBaseResolver;

namespace XRegistry.Federation.Tests;

internal static partial class LegacyWotJsonLdProbes
{
    private const string ProbePredicatePrefix = "https://xregistry.invalid/.well-known/jsonld-probe/reference/";

    internal static async ValueTask<WotReferenceUri> ResolveReferenceUriCoreAsync(FederationDocument document,
        string sourcePointer, string referencePropertyName, string reference, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget readBudget,
        CancellationToken cancellationToken,
        (Uri Base, Dictionary<string, FederationDocument> Contexts, Dictionary<string, JToken> Loaded, JArray Baseline)? probe = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var documentBase = probe?.Base ?? JsonLdDocumentBase(document, documentUri, readBudget, cancellationToken);
        var root = await ParseDocumentAsync(document, readBudget, cancellationToken).ConfigureAwait(false);
        var occurrence = ObjectAtPointer(root, sourcePointer, readBudget, cancellationToken);
        readBudget.ChargeWork((long)referencePropertyName.Length + reference.Length);
        if (referencePropertyName.Length == 0 ||
            !occurrence.TryGetValue(referencePropertyName, StringComparison.Ordinal, out var authoredReference) ||
            authoredReference?.Type != JTokenType.String || authoredReference.Value<string>() != reference)
        {
            throw FederationJson.Invalid("The reference value does not match the captured source pointer.");
        }

        RequireSupportedJsonLdUriReference(reference);
        FederationJson.UriReference(reference);
        CheckPreliminaryJsonLdTarget(documentBase, reference);
        if (occurrence.TryGetValue("@context", StringComparison.Ordinal, out var resetContext) &&
            resetContext?.Type == JTokenType.Null)
        {
            return WotReferenceUriResolver.Resolve(reference, documentBase, documentUri);
        }

        var contextDocuments = probe?.Contexts ?? CaptureContextDocuments(capturedContexts, readBudget, cancellationToken);

        var loadedContexts = probe?.Loaded ?? new Dictionary<string, JToken>(StringComparer.Ordinal);
        var baseline = probe?.Baseline ?? ExpandCapturedDocument(root, documentBase, contextDocuments, loadedContexts,
            readBudget, cancellationToken);
        var marker = CreateProbeDigest(sourcePointer, referencePropertyName, reference, readBudget,
            cancellationToken);
        var scopedTarget = ResolveReferenceValue(root, occurrence, referencePropertyName, reference, marker,
            documentBase, contextDocuments, loadedContexts, baseline, readBudget, cancellationToken);
        if (scopedTarget is not null)
        {
            return WotReferenceUriResolver.ResolveTarget(scopedTarget, documentUri);
        }
        var predicateBase = ProbePredicatePrefix + marker;
        var predicate = predicateBase;
        var suffix = 0;
        while (ContainsProperty(root, predicate, readBudget, cancellationToken) ||
            ContainsProperty(baseline, predicate, readBudget, cancellationToken) ||
            loadedContexts.Values.Any(context => ContainsProperty(context, predicate, readBudget, cancellationToken)))
        {
            suffix++;
            predicate = AppendProbeSuffix(predicateBase, ":" + suffix.ToString(
                System.Globalization.CultureInfo.InvariantCulture), readBudget, cancellationToken);
        }

        occurrence[predicate] = new JObject { ["@id"] = reference };
        CheckSerializedJson(root, readBudget, cancellationToken);
        var expanded = ExpandCapturedDocument(root, documentBase, contextDocuments, loadedContexts,
            readBudget, cancellationToken);
        var probeUris = new HashSet<string>(StringComparer.Ordinal);
        CollectExpandedProbeIds(expanded, predicate, probeUris, readBudget, cancellationToken);
        if (probeUris.Count != 1)
        {
            throw FederationJson.Invalid("The JSON-LD reference object has no unique resolved target.");
        }

        var resolvedTarget = FederationJson.AbsoluteUri(probeUris.Single());
        return WotReferenceUriResolver.ResolveTarget(resolvedTarget, documentUri);
    }

    private static async ValueTask<JObject> ParseDocumentAsync(FederationDocument document,
        FederationReadBudget budget, CancellationToken cancellationToken) =>
        (await ParseLegacyDocumentAsync(document, budget, cancellationToken).ConfigureAwait(false)).Legacy;

    private static async ValueTask<(JsonElement Authored, JObject Legacy)> ParseLegacyDocumentAsync(FederationDocument document,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.CheckObjectBytes(document.Length);
        budget.ChargeWork(document.Length);
        using var stream = document.OpenRead();
        RegistryJson parsed;
        try
        {
            parsed = await RegistryJson.ParseAsync(stream, new RegistryJsonLimits
            {
                MaxBytes = budget.Limits.MaxObjectBytes,
                MaxDepth = budget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork)
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
        FederationJson.RequireObject(parsed.RootElement);
        FederationJson.CountWork(parsed.RootElement, budget, cancellationToken);
        var root = (JObject)ParseJsonLdToken(parsed.RootElement, budget, cancellationToken);
        CheckJsonLdContextUris(root, budget, cancellationToken);
        return (parsed.RootElement, root);
    }

    private static void CheckJsonLdContextUris(JToken root, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        void CheckUri(JToken value)
        {
            if (value is not JValue { Type: JTokenType.String } literal) { return; }
            var text = literal.Value<string>()!;
            budget.ChargeWork(text.Length);
            RequireSupportedJsonLdUriReference(text);
        }

        void FindContexts(JToken node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (node is JObject obj)
            {
                foreach (var property in obj.Properties())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (property.Name == "@context") { CheckContext(property.Value); }
                    else if (property.Value is JObject or JArray) { FindContexts(property.Value); }
                }
            }
            else if (node is JArray array)
            {
                foreach (var item in array) { FindContexts(item); }
            }
        }

        void CheckContext(JToken context)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (context is JValue)
            {
                CheckUri(context);
            }
            else if (context is JArray array)
            {
                foreach (var item in array) { CheckContext(item); }
            }
            else if (context is JObject obj)
            {
                foreach (var property in obj.Properties())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (property.Name == "@context") { CheckContext(property.Value); }
                    else if (property.Value is JValue) { CheckUri(property.Value); }
                    else if (property.Value is JObject definition) { CheckTermDefinition(definition); }
                    else if (property.Value is JArray) { FindContexts(property.Value); }
                }
            }
        }

        void CheckTermDefinition(JObject definition)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            foreach (var property in definition.Properties())
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (property.Name == "@context") { CheckContext(property.Value); }
                else if (property.Name is "@id" or "@reverse" or "@type") { CheckUri(property.Value); }
                else if (property.Value is JObject or JArray) { FindContexts(property.Value); }
            }
        }

        FindContexts(root);
    }

    private static RemoteDocument LoadContext(Uri uri, Dictionary<string, FederationDocument> contexts,
        Dictionary<string, JToken> loaded, FederationReadBudget budget, Action<FederationException> setFailure,
        CancellationToken cancellationToken, Action<JToken>? transform = null)
    {
        try
        {
            return LoadContextCore(uri, contexts, loaded, budget, transform, cancellationToken);
        }
        catch (FederationException exception)
        {
            setFailure(exception);
            throw;
        }
    }

    internal static RemoteDocument LoadContextCore(Uri uri, Dictionary<string, FederationDocument> contexts,
        Dictionary<string, JToken> loaded, FederationReadBudget budget,
        Action<JToken>? transform, CancellationToken cancellationToken)
    {
        var (key, document, documentBase) = ResolveCapturedContext(uri, contexts, budget, cancellationToken);
        if (!loaded.TryGetValue(key, out var context))
        {
            var json = ReadCapturedContext(document, budget, cancellationToken);
            context = ParseJsonLdToken(json, budget, cancellationToken);
            CheckJsonLdContextUris(context, budget, cancellationToken);
            loaded.Add(key, context);
        }

        var ownedContext = CloneJsonToken(context, budget, cancellationToken);
        transform?.Invoke(ownedContext);
        CheckSerializedJson(ownedContext, budget, cancellationToken);
        return new RemoteDocument
        {
            DocumentUrl = documentBase,
            Document = ownedContext
        };
    }

    private static JObject ObjectAtPointer(JToken root, string pointer, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        if (pointer.Length != 0 && pointer[0] != '/')
        {
            throw FederationJson.Invalid("A source pointer must be an RFC 6901 JSON Pointer.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(pointer.Length);
        budget.CheckDepth(FederationJson.CountPointerDepth(pointer, cancellationToken));
        var current = root;
        foreach (var encoded in pointer.Length == 0 ? [] : pointer[1..].Split('/'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var token = DecodePointerToken(encoded, cancellationToken);
            if (current is JObject obj && obj.TryGetValue(token, StringComparison.Ordinal, out var property))
            {
                current = property!;
            }
            else if (current is JArray array && IsArrayIndex(token, out var index) && index < array.Count)
            {
                current = array[index]!;
            }
            else
            {
                throw FederationJson.Invalid("The source pointer does not identify a JSON value.");
            }
        }

        return current as JObject ?? throw FederationJson.Invalid("A reference occurrence pointer must identify an object.");
    }

    internal static bool ContainsProperty(JToken node, string name, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (node is JObject obj)
        {
            foreach (var property in obj.Properties())
            {
                if (ProbePropertyMatches(property.Name, name, budget, cancellationToken)) { return true; }
            }
            return obj.Properties().Any(property => ContainsProperty(property.Value, name, budget, cancellationToken));
        }
        return node is JArray array && array.Any(item => ContainsProperty(item, name, budget, cancellationToken));
    }

    private static bool ProbePropertyMatches(string propertyName, string probeName, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (propertyName.Length != probeName.Length)
        {
            budget.ChargeWork();
            return false;
        }
        budget.ChargeWork(Math.Max(1, probeName.Length));
        return string.Equals(propertyName, probeName, StringComparison.Ordinal);
    }

    internal static bool ContainsJsonStringValue(JToken token, string expectedValue,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JValue value)
        {
            if (value.Type != JTokenType.String) { return false; }
            var actual = value.Value<string>();
            if (actual?.Length != expectedValue.Length) { return false; }
            budget.ChargeWork(expectedValue.Length);
            return string.Equals(actual, expectedValue, StringComparison.Ordinal);
        }
        return token is JContainer container &&
            container.Children().Any(child =>
                ContainsJsonStringValue(child, expectedValue, budget, cancellationToken));
    }
}
