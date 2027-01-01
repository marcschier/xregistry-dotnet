// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>Resolves WoT URI-references with JSON-LD 1.1 base processing and no live context retrieval.</summary>
public static partial class WotJsonLdBaseResolver
{

    /// <summary>Resolves a URI-reference against its JSON-LD base at an authored JSON Pointer.</summary>
    /// <param name="document">The exact captured WoT document bytes.</param>
    /// <param name="sourcePointer">An RFC 6901 pointer to the object containing the reference occurrence.</param>
    /// <param name="referencePropertyName">The exact authored property name containing the reference.</param>
    /// <param name="reference">The expected reference value at that property.</param>
    /// <param name="documentUri">The absolute URI identifying the captured document.</param>
    /// <param name="capturedContexts">Exact remote context documents already captured for this operation.</param>
    /// <param name="budget">The cumulative read budget shared with the caller.</param>
    /// <param name="cancellationToken">The cancellation token for the operation.</param>
    /// <returns>The resolved target and its document-local classification.</returns>
    /// <exception cref="FederationException">The pointer, document, context set or JSON-LD expansion is invalid or unavailable.</exception>
    public static ValueTask<WotReferenceUri> ResolveReferenceUriAsync(FederationDocument document,
        string sourcePointer, string referencePropertyName, string reference, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(sourcePointer);
        ArgumentNullException.ThrowIfNull(referencePropertyName);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        return ValueTask.FromResult(ResolveCapturedExpandedReference(document, sourcePointer, referencePropertyName,
            reference, documentUri, capturedContexts, budget ?? new(), cancellationToken));
    }

    private static void ValidateDocumentUri(Uri documentUri,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + documentUri.OriginalString.Length);
        RequireSupportedJsonLdUri(documentUri);
        var documentUriText = documentUri.OriginalString;
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(documentUriText.Length);
        _ = FederationJson.AbsoluteUri(documentUriText);
    }

    internal static Uri JsonLdDocumentBase(FederationDocument document, Uri documentUri,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ValidateDocumentUri(documentUri, budget, cancellationToken);
        var baseText = document.Base ?? documentUri.OriginalString;
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + (document.Base is null ? 1L : 2L) * baseText.Length);
        if (document.Base is not null) { RequireSupportedJsonLdUriReference(baseText); }
        var documentBase = RequireSupportedJsonLdUri(FederationJson.AbsoluteUri(baseText));
        cancellationToken.ThrowIfCancellationRequested();
        return documentBase;
    }

    internal static Uri RequireSupportedJsonLdUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
        {
            throw FederationJson.Invalid("A JSON-LD document or context URI must be absolute.");
        }
        if (DocumentUriReference.HasIpv6Scope(uri))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "JSON-LD processing does not support IPv6-scoped document, reference or context URIs.");
        }
        WotReferenceUriResolver.RequireUnambiguousIpv4Host(uri);
        return uri;
    }

    internal static void RequireSupportedJsonLdUriReference(string value)
    {
        var candidate = value.StartsWith("//", StringComparison.Ordinal) ? "https:" + value : value;
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            RequireSupportedJsonLdUri(uri);
        }
    }

    internal static void CheckPreliminaryJsonLdTarget(Uri documentBase, string reference)
    {
        if (DocumentUriReference.TryResolve(documentBase, reference, out var target))
        {
            RequireSupportedJsonLdUri(target);
        }
    }

    internal static (string Key, FederationDocument Document, Uri DocumentBase) ResolveCapturedContext(
        Uri uri, Dictionary<string, FederationDocument> contexts, FederationReadBudget budget,
        CancellationToken cancellationToken, string? missingDiagnostic = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + uri.OriginalString.Length);
        RequireSupportedJsonLdUri(uri);
        var normalized = FederationJson.AbsoluteUri(uri.AbsoluteUri);
        var key = normalized.AbsoluteUri;
        cancellationToken.ThrowIfCancellationRequested();
        // Cover both dictionary lookups and a possible cache insertion.
        budget.ChargeWork(3L * key.Length);
        if (!contexts.TryGetValue(key, out var document))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A JSON-LD context was not present in the captured context set.", missingDiagnostic);
        }

        return (key, document, JsonLdDocumentBase(document, normalized, budget, cancellationToken));
    }

    internal static JsonElement ReadCapturedContext(FederationDocument document, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        budget.CheckObjectBytes(document.Length);
        budget.ChargeWork(document.Length);
        budget.ChargeBytes(document.Length);
        budget.ChargeObject();
        return FederationJson.ParseSpan(document.ExactBytes, budget, cancellationToken);
    }

    internal static JsonElement AuthoredObjectAtPointer(JsonElement root, string pointer, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pointer.Length != 0 && pointer[0] != '/')
        {
            throw FederationJson.Invalid("A source pointer must be an RFC 6901 JSON Pointer.");
        }
        budget.ChargeWork(pointer.Length);
        budget.CheckDepth(FederationJson.CountPointerDepth(pointer, cancellationToken));
        var current = root;
        foreach (var encoded in pointer.Length == 0 ? [] : pointer[1..].Split('/'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var name = DecodePointerToken(encoded, cancellationToken);
            if (current.ValueKind == JsonValueKind.Array && IsArrayIndex(name, out var index) && index < current.GetArrayLength())
            {
                budget.ChargeWork(1L + index);
                current = current[index];
                continue;
            }
            if (current.ValueKind == JsonValueKind.Object)
            {
                var nameBytes = Encoding.UTF8.GetBytes(name);
                var match = default(JsonElement);
                foreach (var member in current.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + nameBytes.Length);
                    if (!member.NameEquals(nameBytes)) { continue; }
                    match = member.Value;
                    break;
                }
                if (match.ValueKind != JsonValueKind.Undefined)
                {
                    current = match;
                    continue;
                }
            }
            throw FederationJson.Invalid("The source pointer does not identify a JSON value.");
        }
        return current.ValueKind == JsonValueKind.Object ? current :
            throw FederationJson.Invalid("A reference occurrence pointer must identify an object.");
    }

    internal static string AppendPointer(string pointer, string segment, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + pointer.Length + 2L * segment.Length);
        return pointer + "/" +
            segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }

    internal static string DecodePointerToken(string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new StringBuilder(token.Length);
        for (var index = 0; index < token.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (token[index] != '~') { result.Append(token[index]); continue; }
            if (++index >= token.Length || token[index] is not ('0' or '1'))
            {
                throw FederationJson.Invalid("A source pointer contains an invalid escape.");
            }
            result.Append(token[index] == '0' ? '~' : '/');
        }
        return result.ToString();
    }

    internal static bool IsArrayIndex(string value, out int index) =>
        int.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out index) &&
        index >= 0 && index.ToString(System.Globalization.CultureInfo.InvariantCulture) == value;
}
