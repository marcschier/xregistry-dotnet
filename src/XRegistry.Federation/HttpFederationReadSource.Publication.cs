// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Publication;

namespace XRegistry.Federation;

public sealed partial class HttpFederationReadSource
{
    private List<string> VerifyPublicationExport(JsonElement captured, JsonElement projected, PublicationOpenedSnapshot snapshot,
        CancellationToken token)
    {
        var checkedDocuments = new List<string>();
        var accountedAssociations = 0;
        CompareEntity(captured, projected, [], "/");
        if (accountedAssociations != snapshot.Manifest.Documents.Count)
        {
            throw FederationJson.Invalid("A Publication Document association has no document-bearing Version in the retained graph.");
        }
        return checkedDocuments;

        void CompareEntity(JsonElement retained, JsonElement observed, string[] parts, string xid,
            string? capturedDefault = null)
        {
            token.ThrowIfCancellationRequested();
            FederationJson.RequireObject(retained);
            FederationJson.RequireObject(observed);
            if (parts.Length == 4 && !PublicationJson.HasValidExportDefaultVersion(retained))
            {
                throw FederationJson.Invalid("A retained Publication default Version does not exist in its Resource.");
            }
            var (nested, ignored) = PublicationMetadataScope(parts, parts.Length, token);
            var documentField = parts.Length is 4 or 6 ? PublicationDocumentField(parts) : null;
            CheckRetainedPublicationIdentity(retained, xid, parts);
            if (parts.Length == 6 && documentField is not null)
            {
                ValidateRetainedDocumentMediaType(retained, token);
            }
            CheckPublicationAttributes(retained, observed, documentField, parts.Length == 5,
                ignored, verifyInlineSeparately: parts.Length == 6, token);
            if (parts.Length == 6) { CheckPublicationDefaultMarker(observed, parts[^1], capturedDefault); }
            if (parts.Length == 6 && documentField is not null)
            {
                VerifyInlineDocument(observed, documentField, xid);
            }
            foreach (var name in nested)
            {
                token.ThrowIfCancellationRequested();
                if (parts.Length == 0 && name is "model" or "modelsource" or "capabilities" or "capabilitiesoffered") { continue; }
                var hasRetained = retained.TryGetProperty(name, out var retainedChild);
                var hasObserved = observed.TryGetProperty(name, out var observedChild);
                var childXid = xid.TrimEnd('/') + "/" + name;
                if (name == "meta" && parts.Length == 4)
                {
                    if (hasRetained != hasObserved) { throw MetadataMismatch(); }
                    if (hasRetained) { CompareEntity(retainedChild, observedChild, [.. parts, name], childXid); }
                    continue;
                }
                var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                if (hasObserved)
                {
                    FederationJson.RequireObject(observedChild);
                    foreach (var member in observedChild.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        _budget.ChargeWork(1L + member.Name.Length);
                        members.Add(member.Name, member.Value);
                    }
                }
                if (hasRetained)
                {
                    FederationJson.RequireObject(retainedChild);
                    var selectedDefault = parts.Length == 4 && name == "versions" ? CapturedDefaultVersion(retained) : null;
                    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var member in retainedChild.EnumerateObject())
                    {
                        CheckRetainedCollectionMember(member, ids, token);
                        if (!members.Remove(member.Name, out var value)) { throw MetadataMismatch(); }
                        CompareEntity(member.Value, value, [.. parts, name, member.Name],
                            childXid + "/" + Uri.EscapeDataString(member.Name), selectedDefault);
                    }
                    if (retained.TryGetProperty(name + "count", out var count) &&
                        (count.ValueKind != JsonValueKind.Number || !count.TryGetUInt64(out var declared) ||
                            declared != (ulong)ids.Count))
                    {
                        throw InvalidRetainedCollectionCount();
                    }
                }
                if (members.Count != 0) { throw MetadataMismatch(); }
            }
        }

        void VerifyInlineDocument(JsonElement observed, string field, string xid)
        {
            var hasJson = observed.TryGetProperty(field, out var json);
            var hasBase64 = observed.TryGetProperty(field + "base64", out var encoded);
            var external = observed.TryGetProperty(field + "url", out _);
            var association = snapshot.Manifest.FindDocument(xid);
            if (association is not null) { accountedAssociations++; }
            if (!hasJson && !hasBase64)
            {
                if (!external && association is not null) { throw MetadataMismatch(); }
                if (association is not null) { CheckAssociationPolicy(); }
                return;
            }
            if (hasJson && (hasBase64 || json.ValueKind == JsonValueKind.Null) ||
                hasBase64 && encoded.ValueKind != JsonValueKind.String ||
                external)
            {
                throw FederationJson.Invalid("The HTTP export contains conflicting or invalid inline Document representations.");
            }
            if (association is null) { throw MetadataMismatch(); }
            CheckAssociationPolicy();
            if (hasBase64)
            {
                var text = encoded.GetString()!;
                _budget.ChargeWork(1L + text.Length);
                PublicationIntegrity.VerifyCanonicalBase64(text, association.Content, token);
            }
            else
            {
                var text = json.GetRawText();
                _budget.ChargeWork(1L + text.Length);
                PublicationIntegrity.VerifyUtf8Text(text, association.Content, token);
            }

            void CheckAssociationPolicy()
            {
                snapshot.CheckRetainedDocumentPolicy(xid, token);
                checkedDocuments.Add(xid);
            }
        }
    }
}
