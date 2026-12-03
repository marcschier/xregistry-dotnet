// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

/// <summary>A reference candidate discovered in original WoT bytes, before target-kind classification.</summary>
public sealed record WotAuthoredReferenceOccurrence(string SourcePointer, string PropertyName, string Operator,
    string Href, WotReferenceUri Target)
{
    internal string? NestedMemberObjectPointer { get; init; }

    /// <summary>Gets the authored object containing the reference property. The closure key still uses
    /// <see cref="SourcePointer"/>, which identifies the link object for a link reference.</summary>
    public string AuthoredMemberObjectPointer => NestedMemberObjectPointer ?? SourcePointer;
}

public static partial class WotJsonLdBaseResolver
{
    internal const string TmReferenceIri = "https://www.w3.org/2019/wot/tm#ref";
    internal const string TdReferenceIri = "https://www.w3.org/2019/wot/td#ref";

    /// <summary>Discovers ordinary tm:ref and td:ref members under captured effective JSON-LD contexts.</summary>
    /// <remarks>
    /// Results retain authored object pointers, member names and hrefs, including local references.
    /// Opaque DataSchema payloads do not contribute reference occurrences, including when their terms use aliases.
    /// This does not classify Schema targets, select Versions, discover links or interpret projection plans.
    /// Target classification must precede checking whether several members form an ambiguous occurrence.
    /// </remarks>
    public static ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>> DiscoverOrdinaryReferencesAsync(
        FederationDocument document, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(DiscoverExpandedReferences(document, documentUri, capturedContexts, budget ?? new(), cancellationToken));

    internal static string? ReadDiscoveredMemberMeaning(
        Dictionary<(string Pointer, string Name), string?> meanings, string pointer, string name, FederationReadBudget budget)
    {
        budget.ChargeWork(1L + pointer.Length + name.Length);
        return meanings[(pointer, name)];
    }

    /// <summary>Expands one authored member name without replacing its source value or interpreting a literal prefix.</summary>
    /// <returns>The expanded member IRI, or null when JSON-LD does not expose that member as a semantic property.</returns>
    public static ValueTask<string?> ExpandMemberIriAsync(FederationDocument document,
        string sourcePointer, string propertyName, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ExpandAuthoredMemberIri(document, sourcePointer, propertyName, documentUri, capturedContexts,
            budget ?? new(), cancellationToken));

    internal static string? ExpandAuthoredMemberIri(FederationDocument document, string sourcePointer, string propertyName,
        Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(sourcePointer);
        ArgumentNullException.ThrowIfNull(propertyName);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(contexts);
        var root = ReadProjectionDocument(document, budget, token);
        var occurrence = AuthoredObjectAtPointer(root, sourcePointer, budget, token);
        budget.ChargeWork(1L + propertyName.Length);
        if (!propertyName.StartsWith('@'))
        {
            foreach (var member in occurrence.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + propertyName.Length);
                if (!member.NameEquals(propertyName)) { continue; }
                var documentBase = JsonLdDocumentBase(document, documentUri, budget, token);
                var members = ReadExpandedProjectionMembers(root, documentBase, contexts, budget, token,
                    authoredMemberPointer: sourcePointer);
                foreach (var authored in members)
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (authored.ExpandedIri is "@value" or "@list" or "@set") { return null; }
                }
                return FindExpandedProjectionMemberIri(members, propertyName, budget, token);
            }
        }
        throw FederationJson.Invalid("Member expansion requires an existing non-keyword authored member.");
    }

    internal static Dictionary<string, FederationDocument> CaptureContextDocuments(
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contexts = new Dictionary<string, FederationDocument>(StringComparer.Ordinal);
        foreach (var (uri, context) in capturedContexts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            ArgumentNullException.ThrowIfNull(uri);
            ArgumentNullException.ThrowIfNull(context);
            readBudget.ChargeWork(uri.OriginalString.Length);
            RequireSupportedJsonLdUri(uri);
            var normalized = FederationJson.AbsoluteUri(uri.AbsoluteUri);
            var key = normalized.AbsoluteUri;
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(key.Length);
            if (!contexts.TryAdd(key, context))
            {
                throw FederationJson.Invalid("The captured JSON-LD context set contains duplicate URI identities.");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return contexts;
    }

    internal static Dictionary<Uri, FederationDocument> ContextSnapshot(
        Dictionary<string, FederationDocument> contexts, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = new Dictionary<Uri, FederationDocument>(
            EqualityComparer<Uri>.Create(
                (left, right) => StringComparer.Ordinal.Equals(left?.AbsoluteUri, right?.AbsoluteUri),
                uri => StringComparer.Ordinal.GetHashCode(uri.AbsoluteUri)));
        foreach (var (key, document) in contexts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Reserve URI reconstruction and the snapshot's identity hash.
            budget.ChargeWork(1L + 2L * key.Length);
            snapshot.Add(new Uri(key), document);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return snapshot;
    }
}
