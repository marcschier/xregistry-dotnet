// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    private static bool IsOpaqueSchemaPayload(string iri) => iri is
        WotRegistryResolver.ProjectionSchemaVocabulary + "default" or
        WotRegistryResolver.ProjectionSchemaVocabulary + "examples" or
        WotRegistryResolver.ProjectionSchemaVocabulary + "const" or
        WotRegistryResolver.ProjectionSchemaVocabulary + "enum";

    internal static IReadOnlyList<WotAuthoredReferenceOccurrence> DiscoverExpandedReferences(
        FederationDocument document, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget budget, CancellationToken cancellationToken,
        HashSet<(string SourcePointer, string Name)>? floorMembers = null,
        List<(string SourcePointer, string Name)>? modelOptionalMembers = null,
        Dictionary<(string Pointer, string Name), string?>? meanings = null,
        (WotReferenceTargetKind SourceKind, List<WotAuthoredReferenceOccurrence> Occurrences)? links = null,
        bool includeOrdinary = true, Dictionary<string, List<WotNestedLinkRequirement>>? nestedLinkRequirements = null,
        AuthoredInventoryByteCount? inventoryBytes = null, WotReferenceTargetKind? sourceKind = null,
        Dictionary<string, string>? requirementOwners = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        cancellationToken.ThrowIfCancellationRequested();
        budget.CheckObjectBytes(document.Length);
        budget.ChargeWork(document.Length);
        var root = FederationJson.ParseSpan(document.ExactBytes, budget, cancellationToken);
        var documentBase = ReferenceBase(document, root, links?.SourceKind ?? sourceKind, ref documentUri, budget, cancellationToken);
        var warned = false;
        var source = new CapturedContextSource(capturedContexts, budget, cancellationToken, _ => warned = true);
        var members = new List<ExpandedAuthoredMember>();
        var unresolvedTypes = new HashSet<string>(StringComparer.Ordinal);
        _ = ExpandContextNodes(root, documentBase, source, budget, cancellationToken, authoredMembers: members,
            unresolvedTypePointers: unresolvedTypes, skipOpaqueWoTPayloads: true);
        if (warned)
        {
            throw FederationJson.Invalid("The captured member produced incomplete JSON-LD expansion.");
        }

        var candidates = new Dictionary<(string Pointer, string Name), ExpandedAuthoredMember>();
        var opaquePayloads = new HashSet<(string Pointer, string Name)>();
        var linkCollections = links is null ? null : new Dictionary<(string Pointer, string Name), ExpandedAuthoredMember>();
        var linkMembers = links is null ? null : new Dictionary<string, List<ExpandedAuthoredMember>>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (member.ExpandedIri is { } iriValue && IsOpaqueSchemaPayload(iriValue))
            {
                budget.ChargeWork(1L + member.ObjectPointer.Length + member.Name.Length);
                opaquePayloads.Add((member.ObjectPointer, member.Name));
            }
            if (linkCollections is not null && !member.Name.StartsWith('@'))
            {
                if (member.ExpandedIri == HasLinkIri)
                {
                    budget.ChargeWork(2L + member.ObjectPointer.Length + member.Name.Length);
                    linkCollections.Add((member.ObjectPointer, member.Name), member);
                }
                else if (member.ExpandedIri is RelationTypeIri or LinkTargetIri ||
                    nestedLinkRequirements is not null && member.ObjectPointer != member.NodePointer &&
                    (IsMinimumVersionIri(member.ExpandedIri) || member.ExpandedIri == CompatibilityLineIri))
                {
                    budget.ChargeWork(2L + member.NodePointer.Length + member.Name.Length);
                    if (!linkMembers!.TryGetValue(member.NodePointer, out var fields))
                    {
                        linkMembers.Add(member.NodePointer, fields = []);
                    }
                    fields.Add(member);
                }
            }
            if (meanings is not null && !member.Name.StartsWith('@'))
            {
                budget.ChargeWork(2L + member.ObjectPointer.Length + member.Name.Length);
                var iri = member.ExpandedIri;
                meanings.TryAdd((member.ObjectPointer, member.Name),
                    iri is not null && (iri.IndexOf(':') > 0 || IsContextKeyword(iri)) ? iri : null);
            }
            if (floorMembers is not null && member.NodePointer.Length == 0 && IsMinimumVersionIri(member.ExpandedIri))
            {
                throw new RegistryException(new("invalid-floor", member.ObjectPointer,
                    "A minimum version must belong to a reference, not the document root."));
            }
            if (requirementOwners is not null && member.ObjectPointer != member.NodePointer &&
                (IsMinimumVersionIri(member.ExpandedIri) || member.ExpandedIri == CompatibilityLineIri))
            {
                budget.ChargeWork(1L + member.ObjectPointer.Length);
                requirementOwners.TryAdd(member.ObjectPointer, member.NodePointer);
            }
            if (includeOrdinary && member.ExpandedIri is (TmReferenceIri or TdReferenceIri) ||
                floorMembers is not null && IsMinimumVersionIri(member.ExpandedIri) ||
                modelOptionalMembers is not null && member.NodePointer.Length == 0 &&
                member.ExpandedIri == "https://www.w3.org/2019/wot/tm#optional")
            {
                budget.ChargeWork(2L + member.ObjectPointer.Length + member.Name.Length);
                candidates.Add((member.ObjectPointer, member.Name), member);
            }
        }

        var occurrences = new List<WotAuthoredReferenceOccurrence>();
        var occurrenceBytes = inventoryBytes?.RetainedBytes ?? 0;
        if (candidates.Count != 0 || meanings is not null || linkCollections?.Count > 0) { Visit(root, ""); }
        cancellationToken.ThrowIfCancellationRequested();
        if (inventoryBytes is not null) { inventoryBytes.RetainedBytes = occurrenceBytes; }
        return occurrences.AsReadOnly();

        // Expansion defers @nest, so walk the original document to match discovery order.
        void Visit(JsonElement value, string pointer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (property.NameEquals("@context"u8)) { continue; }
                    var name = property.Name;
                    budget.ChargeWork(1L + pointer.Length + name.Length);
                    if (meanings is not null && !name.StartsWith('@'))
                    {
                        meanings.TryAdd((pointer, name), null);
                    }
                    if (candidates.TryGetValue((pointer, name), out var member))
                    {
                        AddOccurrence(member);
                    }
                    if (links is { } linkOutput && linkCollections!.TryGetValue((pointer, name), out var linkMember))
                    {
                        AddExpandedLinkOccurrences(linkMember, linkMembers!, linkOutput.SourceKind, linkOutput.Occurrences,
                            nestedLinkRequirements, documentUri, source, budget, cancellationToken, ref occurrenceBytes);
                    }
                    if (property.Value.ValueKind is (JsonValueKind.Array or JsonValueKind.Object) &&
                        !opaquePayloads.Contains((pointer, name)))
                    {
                        Visit(property.Value, AppendPointer(pointer, name, budget, cancellationToken));
                    }
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (item.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        budget.ChargeWork(11);
                        Visit(item, AppendPointer(pointer, index.ToString(CultureInfo.InvariantCulture),
                            budget, cancellationToken));
                    }
                    index++;
                }
            }
        }

        void AddOccurrence(ExpandedAuthoredMember member)
        {
            var operation = member.ExpandedIri switch
            {
                TmReferenceIri => "tm:ref",
                TdReferenceIri => "td:ref",
                _ => null
            };
            if (operation is null)
            {
                budget.ChargeWork(2L + member.ObjectPointer.Length + member.Name.Length);
                occurrenceBytes += (long)Encoding.UTF8.GetByteCount(member.ObjectPointer) +
                    Encoding.UTF8.GetByteCount(member.Name);
                budget.CheckResultBytes(occurrenceBytes);
                if (member.ExpandedIri == "https://www.w3.org/2019/wot/tm#optional")
                {
                    modelOptionalMembers?.Add((member.ObjectPointer, member.Name));
                }
                else
                {
                    floorMembers?.Add((member.ObjectPointer, member.Name));
                }
                return;
            }
            if (member.Value.ValueKind != JsonValueKind.String)
            {
                throw FederationJson.Invalid("An ordinary WoT reference member must contain an authored string.");
            }
            CheckOrdinaryReferenceType(member, unresolvedTypes, budget);

            var href = member.Value.GetString()!;
            var target = ResolveExpandedReference(member, href, documentBase, source, budget, cancellationToken);
            budget.ChargeWork(2L + member.ObjectPointer.Length);
            ReserveOccurrenceBytes(ref occurrenceBytes, member.ObjectPointer, member.Name, operation, href, target, budget);
            occurrences.Add(new(member.ObjectPointer, member.Name, operation, href, target));
        }
    }

    private static Uri ReferenceBase(FederationDocument document, JsonElement root, WotReferenceTargetKind? kind,
        ref Uri documentUri, FederationReadBudget budget, CancellationToken token)
    {
        if (kind != WotReferenceTargetKind.ThingDescription || !root.TryGetProperty("base", out _))
        {
            return JsonLdDocumentBase(document, documentUri, budget, token);
        }
        ValidateDocumentUri(documentUri, budget, token);
        var text = FederationJson.String(root, "base");
        budget.ChargeWork(1L + text.Length);
        documentUri = RequireSupportedJsonLdUri(FederationJson.AbsoluteUri(text));
        return documentUri;
    }

    private static void ReserveOccurrenceBytes(ref long total, string pointer, string name, string operation,
        string href, WotReferenceUri target, FederationReadBudget budget, string? nestedPointer = null)
    {
        total += (long)Encoding.UTF8.GetByteCount(pointer) + Encoding.UTF8.GetByteCount(name) +
            Encoding.UTF8.GetByteCount(operation) + Encoding.UTF8.GetByteCount(href) +
            Encoding.UTF8.GetByteCount(target.DocumentUri.AbsoluteUri) +
            (target.Fragment is { } fragment ? Encoding.UTF8.GetByteCount(fragment) : 0) +
            (nestedPointer is null ? 0 : Encoding.UTF8.GetByteCount(nestedPointer));
        budget.CheckResultBytes(total);
    }

    private static void ReserveAuthoredValueBytes(ref long total, string iri, JsonElement value,
        FederationReadBudget budget)
    {
        var raw = value.GetRawText();
        budget.ChargeWork(1L + iri.Length + raw.Length);
        total += (long)Encoding.UTF8.GetByteCount(iri) + Encoding.UTF8.GetByteCount(raw);
        budget.CheckResultBytes(total);
    }

    internal static WotReferenceUri ResolveCapturedExpandedReference(FederationDocument document, string pointer, string name,
        string href, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, CancellationToken token)
        => ResolveCapturedExpandedReference(document, pointer, name, href, documentUri, contexts, null, budget, token);

    internal static WotReferenceUri ResolveCapturedExpandedReference(FederationDocument document, string pointer, string name,
        string href, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        WotReferenceTargetKind? sourceKind, FederationReadBudget budget, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(href);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(contexts);
        token.ThrowIfCancellationRequested();
        budget.CheckRemainingWork(1L + documentUri.OriginalString.Length, 0);
        var root = ReadProjectionDocument(document, budget, token);
        var documentBase = ReferenceBase(document, root, sourceKind, ref documentUri, budget, token);
        var authored = AuthoredObjectAtPointer(root, pointer, budget, token);
        budget.ChargeWork(1L + name.Length + href.Length);
        var value = default(JsonElement);
        var reset = default(JsonElement);
        if (name.Length != 0)
        {
            budget.ChargeWork(3L * name.Length);
            var nameBytes = Encoding.UTF8.GetBytes(name);
            foreach (var property in authored.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + nameBytes.Length);
                if (property.NameEquals(nameBytes)) { value = property.Value; }
                if (property.NameEquals("@context"u8)) { reset = property.Value; }
                if (value.ValueKind != JsonValueKind.Undefined && reset.ValueKind != JsonValueKind.Undefined) { break; }
            }
        }
        if (value.ValueKind != JsonValueKind.String || !value.ValueEquals(href))
        {
            throw FederationJson.Invalid("The reference value does not match the captured source pointer.");
        }
        RequireSupportedJsonLdUriReference(href);
        FederationJson.UriReference(href);
        CheckPreliminaryJsonLdTarget(documentBase, href);
        var warned = false;
        var source = new CapturedContextSource(contexts, budget, token, _ => warned = true);
        var members = new List<ExpandedAuthoredMember>();
        var unresolvedTypes = new HashSet<string>(StringComparer.Ordinal);
        _ = ExpandContextNodes(root, documentBase, source, budget, token, authoredMembers: members,
            authoredPointer: pointer, unresolvedTypePointers: unresolvedTypes);
        if (warned) { throw FederationJson.Invalid("The captured member produced incomplete JSON-LD expansion."); }
        foreach (var member in members)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + Math.Min(name.Length, member.Name.Length));
            if (member.Name == name)
            {
                if (member.ExpandedIri is TmReferenceIri or TdReferenceIri)
                {
                    CheckOrdinaryReferenceType(member, unresolvedTypes, budget);
                }
                return ResolveExpandedReference(member, href,
                    member.ExpandedIri is TmReferenceIri or TdReferenceIri ? documentBase : documentUri, source, budget, token);
            }
        }
        // A caller can supply a plain JSON member below a branch that does not expand.
        // An authored reset is a fallback there, not a substitute for an expanded member's base.
        if (reset.ValueKind == JsonValueKind.Null && name is not (TmReferenceIri or TdReferenceIri))
        {
            return WotReferenceUriResolver.Resolve(href, documentBase, documentUri);
        }
        throw FederationJson.Invalid("The JSON-LD reference object has no unique resolved target.");
    }

    private static void CheckOrdinaryReferenceType(ExpandedAuthoredMember member,
        HashSet<string> unresolvedTypes, FederationReadBudget budget)
    {
        budget.ChargeWork(1L + member.NodePointer.Length);
        if (unresolvedTypes.Contains(member.NodePointer))
        {
            throw FederationJson.Invalid("An ordinary WoT reference has an authored type that did not expand to an IRI.");
        }
    }

    private static WotReferenceUri ResolveExpandedReference(ExpandedAuthoredMember member, string href, Uri documentUri,
        CapturedContextSource source, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + href.Length + member.Name.Length);
        RequireSupportedJsonLdUriReference(href);
        FederationJson.UriReference(href);
        var context = member.Context;
        if (context.Terms.Mappings.TryGetValue(member.Name, out var term) && term.Scope is { } scope)
        {
            // Match the legacy @id probe: apply the property scope without term coercion.
            context = context.ApplyScope(scope, source, budget, propertyScope: true, cancellationToken);
        }
        if (context.Defaults.Base is { } effectiveBase)
        {
            budget.ChargeWork(1L + effectiveBase.OriginalString.Length + href.Length);
            return WotReferenceUriResolver.Resolve(href, effectiveBase, documentUri);
        }
        return WotReferenceUriResolver.ResolveTarget(
            RequireSupportedJsonLdUri(FederationJson.AbsoluteUri(href)), documentUri);
    }
}
