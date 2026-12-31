// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Client;

namespace XRegistry.Federation;

public sealed partial class HttpFederationReadSource
{
    private ReadOnlyCollection<string> CaptureVersionXids(FederationReadRequest request, FederationReadResult result,
        CancellationToken token)
    {
        if (request.Operation is FederationOperation.Model or FederationOperation.Capabilities) { return ReadOnlyCollection<string>.Empty; }
        if (request.Operation == FederationOperation.Document) { return Array.AsReadOnly(new[] { result.SelectedXid }); }

        var versions = new List<string>();
        if (request.Operation == FederationOperation.Collection && request.Selector is null)
        {
            VisitMembers(result.Metadata.GetProperty("entities"), request.Parts);
        }
        else
        {
            Visit(result.Metadata.GetProperty("entity"), FederationSyntax.Xid(result.SelectedXid));
        }
        return versions.AsReadOnly();

        void VisitMembers(JsonElement members, string[] collection)
        {
            foreach (var member in members.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                Visit(member.Value, [.. collection, member.Name]);
            }
        }

        void Visit(JsonElement entity, string[] path)
        {
            FederationJson.RequireObject(entity);
            if (path.Length == 6)
            {
                Add(path);
                return;
            }
            if (path.Length == 4 && request.Representation == FederationRepresentation.ApiView &&
                entity.TryGetProperty("versionid", out var projected))
            {
                var id = ReadDefaultVersionId(projected);
                if (!entity.TryGetProperty("versions", out var included) || included.ValueKind != JsonValueKind.Object ||
                    !included.TryGetProperty(id, out _))
                {
                    Add([.. path, "versions", id]);
                }
            }
            foreach (var collection in DocumentViewNavigation.Collections(Model, path))
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                if (entity.TryGetProperty(collection, out var children) && children.ValueKind == JsonValueKind.Object)
                {
                    VisitMembers(children, [.. path, collection]);
                }
            }
        }

        void Add(string[] path)
        {
            if (!FederationSyntax.Id(path[^1]) || path[^1] is "null" or "request")
            {
                throw FederationJson.Invalid("A captured Version requires a valid Version ID.");
            }
            foreach (var segment in path) { _budget.ChargeWork(segment.Length); }
            versions.Add("/" + WirePath(path));
        }
    }

    private async ValueTask<FederationReadResult> EntityAsync(FederationReadRequest request, CancellationToken token,
        Action<CancellationToken>? checkReadPolicy = null)
    {
        ValidateType(request.Parts);
        var path = WirePath(request.Parts);
        if (request.Representation == FederationRepresentation.DocumentView)
        {
            path += "$doc";
        }
        else if (request.Parts.Length is 4 or 6 && DocumentTreeFormat.Resource(Model, request.Parts).HasDocument)
        {
            path += "$details";
        }
        var entity = await MetadataAsync(path, request.Target, null, token, checkReadPolicy)
            .ConfigureAwait(false);
        return FromJson(request.Target, new JsonObject
        {
            ["kind"] = Kind(request.Parts.Length),
            ["entity"] = EnvelopeEntity(entity, request.Parts, request.Representation, "/entity", token)
        }, token);
    }

    private async ValueTask<FederationReadResult> CollectionAsync(FederationReadRequest request, CancellationToken token,
        Action<CancellationToken>? checkReadPolicy = null, string? wotId = null)
    {
        ValidateType(request.Parts);
        var path = WirePath(request.Parts);
        if (request.Representation == FederationRepresentation.DocumentView) { path += "$doc"; }
        var records = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var memberPages = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        ulong? count = null;
        ulong? limit = null;
        ulong largestPage = 0;
        ulong? largestOffset = null;
        ulong? lastOffset = null;
        var nextHasOffset = false;
        checkReadPolicy?.Invoke(token);
        XRegistryHttpResponse? pending = await SendAsync(path, request.Target,
            wotId is null ? null : [new("filter", "wotid=" + wotId)], token).ConfigureAwait(false);
        var visited = new HashSet<string>(StringComparer.Ordinal) { pending.RequestUri.AbsoluteUri };
        var pageNumber = 0;
        try
        {
            while (pending is not null)
            {
                var pageResponse = pending;
                pending = null;
                pageNumber++;
                using var response = await CompleteReadRouteAsync(pageResponse, request.Target, visited,
                    allowSeeOther: true, token, checkReadPolicy).ConfigureAwait(false);
                checkReadPolicy?.Invoke(token);
                if ((int)response.StatusCode is < 200 or >= 300 || response.StatusCode == HttpStatusCode.PartialContent)
                {
                    throw await FailureAsync(response, token, checkReadPolicy).ConfigureAwait(false);
                }
                var page = await ReadMetadataBodyAsync(response, token, checkReadPolicy, collectionPage: true).ConfigureAwait(false);
                var pageStart = (ulong)records.Count;
                foreach (var record in page.EnumerateObject())
                {
                    _budget.ChargeWork();
                    if (!FederationSyntax.Id(record.Name))
                    {
                        throw FederationJson.Invalid("An HTTP collection has an invalid member ID.");
                    }
                    var xid = request.Target + "/" + record.Name;
                    ValidateIdentity(record.Value, xid);
                    if (request.Representation == FederationRepresentation.ApiView)
                    {
                        ValidateApiSelf(record.Value, [.. request.Parts, record.Name]);
                    }
                    if (memberPages.TryGetValue(record.Name, out var firstPage))
                    {
                        if (firstPage != pageNumber && records.TryGetValue(record.Name, out var earlier) &&
                            FederationJson.EqualBounded(earlier, record.Value, _budget, token))
                        {
                            continue;
                        }
                        throw firstPage == pageNumber
                            ? FederationJson.Invalid("An HTTP collection page contains colliding Core IDs.")
                            : new FederationException(FederationErrorCode.InconsistentSnapshot,
                                "HTTP collection pages contain conflicting Core member IDs.");
                    }
                    memberPages.Add(record.Name, pageNumber);
                    records.Add(record.Name, record.Value);
                }
                var pageEnd = (ulong)records.Count;
                if (pageStart == pageEnd && nextHasOffset)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "A page advertised at a record offset contains no records.");
                }
                nextHasOffset = false;
                largestPage = Math.Max(largestPage, pageEnd - pageStart);
                RegistryHttpLink? next = null;
                Dictionary<string, ulong>? offsetsByReference = null;
                var links = ReadLinks(response);
                foreach (var link in links)
                {
                    var hasCount = link.Parameters.TryGetValue("count", out var declared);
                    var isSelf = link.HasRelation("self");
                    var isNext = link.HasRelation("next");
                    var isPrevious = link.HasRelation("prev");
                    var isFirst = link.HasRelation("first");
                    var isLast = link.HasRelation("last");
                    if (!isNext && !isPrevious && !isFirst && !isLast &&
                        !(isSelf && (hasCount || link.Parameters.ContainsKey("offset") || link.Parameters.ContainsKey("limit"))))
                    {
                        continue;
                    }
                    if (link.Parameters.ContainsKey("anchor"))
                    {
                        throw new FederationException(FederationErrorCode.UnsupportedOperation, "An anchored page link requires a different context.");
                    }
                    if (hasCount)
                    {
                        if (!ulong.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out var total) ||
                            count is not null && total != count)
                        {
                            throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The HTTP collection count is invalid or changed.");
                        }
                        count = total;
                    }
                    if (isPrevious && pageStart == 0)
                    {
                        throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                            "The start of an HTTP pagination sequence advertises a previous page.");
                    }
                    foreach (var (name, value) in link.ParameterEntries)
                    {
                        if (name.Equals("limit", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var declaredLimit) ||
                                (limit is not null && limit != declaredLimit) || largestPage > declaredLimit)
                            {
                                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                                    "The HTTP pagination limit changed or does not bound the captured pages.");
                            }
                            limit = declaredLimit;
                            continue;
                        }
                        if (!name.Equals("offset", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                        {
                            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                                "An HTTP pagination offset disagrees with the captured record positions.");
                        }
                        offsetsByReference ??= new(StringComparer.Ordinal);
                        if (!offsetsByReference.TryAdd(link.Reference, offset) && offsetsByReference[link.Reference] != offset)
                        {
                            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                                "HTTP pagination links to the same reference advertise different offsets.");
                        }
                        largestOffset = Math.Max(largestOffset ?? 0, offset);
                    }
                    if (isNext)
                    {
                        if (next is not null && next.Reference != link.Reference)
                        {
                            throw new FederationException(FederationErrorCode.InconsistentSnapshot, "An HTTP collection has competing next links.");
                        }
                        next = link;
                    }
                }
                if (offsetsByReference is not null)
                {
                    foreach (var link in links)
                    {
                        token.ThrowIfCancellationRequested();
                        if (link.Parameters.ContainsKey("anchor") || !offsetsByReference.TryGetValue(link.Reference, out var offset))
                        {
                            continue;
                        }
                        var isLast = link.HasRelation("last");
                        if (link.HasRelation("self") && (offset != pageStart || pageStart == pageEnd) ||
                            link.HasRelation("prev") && offset >= pageStart ||
                            link.HasRelation("first") && offset != 0 ||
                            isLast && lastOffset is not null && lastOffset != offset)
                        {
                            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                                "An HTTP pagination offset disagrees with the captured record positions.");
                        }
                        if (link.HasRelation("next"))
                        {
                            if (offset != pageEnd)
                            {
                                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                                    "An HTTP continuation offset disagrees with the captured record positions.");
                            }
                            nextHasOffset = true;
                        }
                        if (isLast) { lastOffset = offset; }
                    }
                }
                if (lastOffset is { } last && (next is null ? last != pageStart || pageStart == pageEnd : last < pageEnd))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The last-page offset disagrees with the captured record positions.");
                }
                if (limit is not null && largestPage > limit)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "An HTTP collection page exceeds the advertised limit.");
                }
                if (count is not null && (largestOffset >= count || (next is null ? pageEnd != count : pageEnd > count)))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot, "HTTP pages do not match the advertised complete count.");
                }
                if (next is not null)
                {
                    checkReadPolicy?.Invoke(token);
                    try
                    {
                        var continuation = await _client.GetLinkAsync(response.RequestUri, next.Reference,
                            target => ValidatePageTarget(response.RequestUri, target), token)
                            .ConfigureAwait(false);
                        pending = continuation.Response;
                        Observe(pending, request.Target, token);
                    }
                    catch (InvalidDataException exception)
                    {
                        throw new FederationException(FederationErrorCode.PolicyDenied, "The HTTP page target failed locator validation.", innerException: exception);
                    }
                    catch (HttpRequestException exception)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new FederationException(FederationErrorCode.Unavailable,
                            "The transport could not complete the selected HTTP collection continuation.",
                            innerException: exception)
                        { HttpStatusCode = (int?)exception.StatusCode };
                    }
                    catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
                    {
                        throw new FederationException(FederationErrorCode.Unavailable,
                            "The HTTP request expired before obtaining the selected collection continuation.", innerException: exception);
                    }
                }
            }
        }
        finally
        {
            pending?.Dispose();
        }

        void ValidatePageTarget(Uri responseUri, Uri target)
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(target.AbsoluteUri))
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "HTTP pagination repeated a page.");
            }
            RequireRegistryLinkPolicy(responseUri, target, status: null, token);
            _budget.ChargeRequest();
            _budget.ChargeObject();
        }

        if (request.Selector is { } selector)
        {
            var matches = 0;
            string? selectedKey = null;
            JsonObject? selectedEntity = null;
            foreach (var record in records)
            {
                string[] memberParts = [.. request.Parts, record.Key];
                var documentView = request.Representation == FederationRepresentation.DocumentView
                    ? EnvelopeEntity(record.Value, memberParts, request.Representation, "/entity", token,
                        "/" + PointerToken(record.Key))
                    : null;
                var metadata = await SelectionMetadataAsync(record.Value, memberParts,
                    request.Representation, token).ConfigureAwait(false);
                if (selector.Matches(metadata.TryGetProperty("labels", out var labels) ? labels : default, _budget, token) &&
                    ++matches == 1)
                {
                    selectedKey = record.Key;
                    selectedEntity = documentView ?? EnvelopeEntity(record.Value, memberParts, request.Representation, "/entity", token);
                }
            }
            if (selectedKey is null || matches != 1)
            {
                throw new FederationException(matches == 0 ? FederationErrorCode.NotFound : FederationErrorCode.Ambiguous,
                    "The complete HTTP collection does not contain exactly one literal label match.");
            }
            return FromJson(request.Target + "/" + selectedKey, new JsonObject
            {
                ["kind"] = Kind(request.Parts.Length + 1),
                ["entity"] = selectedEntity
            }, token);
        }

        return FromJson(request.Target, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "collection");
            writer.WriteString("xid", request.Target);
            writer.WriteBoolean("complete", true);
            writer.WriteStartObject("entities");
            writer.Flush();
            _budget.CheckResultBytes(writer.BytesCommitted + 2);
            foreach (var record in records)
            {
                token.ThrowIfCancellationRequested();
                writer.WritePropertyName(record.Key);
                writer.Flush();
                _budget.CheckResultBytes(writer.BytesCommitted + 4); // Empty member object and both closing braces.
                var memberPointer = "/" + PointerToken(record.Key);
                EnvelopeEntity(record.Value, [.. request.Parts, record.Key], request.Representation,
                    "/entities" + memberPointer, token, memberPointer).WriteTo(writer);
                writer.Flush();
                _budget.CheckResultBytes(writer.BytesCommitted + 2);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, token);
    }

    private async ValueTask<JsonElement> SelectionMetadataAsync(JsonElement entity, string[] parts,
        FederationRepresentation representation, CancellationToken token)
    {
        if (parts.Length != 4 || representation == FederationRepresentation.ApiView)
        {
            return entity;
        }
        string? defaultId = null;
        if (entity.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("defaultversionid", out var capturedDefault))
        {
            defaultId = ReadDefaultVersionId(capturedDefault);
        }
        if (defaultId is not null && entity.TryGetProperty("versions", out var versions) &&
            versions.ValueKind == JsonValueKind.Object)
        {
            if (!versions.TryGetProperty(defaultId, out var version))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot, "Document-view default metadata is absent from its Version collection.");
            }
            foreach (var member in versions.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                CheckDefaultMarker(member.Value, member.Name == defaultId);
            }
            ValidateIdentity(version, "/" + WirePath(parts) + "/versions/" + Uri.EscapeDataString(defaultId));
            return version;
        }
        var path = WirePath(parts);
        var xid = "/" + path;
        var resource = DocumentTreeFormat.Resource(Model, parts);
        var projected = await DependentMetadataAsync(resource.HasDocument ? path + "$details" : path, xid, token)
            .ConfigureAwait(false);
        if (meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("xref", out var capturedAlias))
        {
            var rechecked = await DependentMetadataAsync(path + "/meta", xid + "/meta", token).ConfigureAwait(false);
            if (!rechecked.TryGetProperty("xref", out var observedAlias) ||
                !FederationSyntax.SameXid(
                    ReadAliasTarget(capturedAlias.GetString(), resource),
                    ReadAliasTarget(observedAlias.ValueKind == JsonValueKind.String ? observedAlias.GetString() : null, resource)))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The alias target changed while acquiring metadata for document-view selection.");
            }
        }
        var observedId = projected.TryGetProperty("versionid", out var observedDefault) ? ReadDefaultVersionId(observedDefault) : null;
        if (defaultId is not null && observedId != defaultId)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The default Version changed while acquiring metadata for document-view selection.");
        }
        CheckDefaultMarker(projected, true);
        return projected;

        static void CheckDefaultMarker(JsonElement metadata, bool expected)
        {
            if (!metadata.TryGetProperty("isdefault", out var marker)) { return; }
            if (marker.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw FederationJson.Invalid("A Version's isdefault marker must be Boolean.");
            }
            if (marker.GetBoolean() != expected)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "A Version's isdefault marker contradicts the selected default.");
            }
        }
    }

    private static string ReadDefaultVersionId(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } id && FederationSyntax.Id(id)
            ? id : throw FederationJson.Invalid("A default Version's ID must be a valid Core ID.");

    private static string Kind(int segments) => segments switch
    {
        0 => "registry",
        2 => "group",
        4 => "resource",
        5 => "meta",
        6 => "version",
        _ => throw FederationJson.Invalid("Invalid entity containment shape.")
    };

    private void ValidateType(string[] parts)
    {
        if (parts.Length >= 3)
        {
            DocumentTreeFormat.Resource(Model, parts);
        }
        else if (parts.Length != 0)
        {
            DocumentTreeFormat.Group(Model, parts);
        }
    }

    private JsonObject EnvelopeEntity(JsonElement entity, string[] parts, FederationRepresentation representation,
        string pointer, CancellationToken token, string sourcePointer = "")
    {
        var result = JsonObject.Create(entity)!;
        if (representation == FederationRepresentation.DocumentView)
        {
            if (!entity.TryGetProperty("self", out var self) || self.ValueKind != JsonValueKind.String)
            {
                throw FederationJson.Invalid("A document-view entity must retain its self pointer.");
            }
            DocumentViewNavigation.Rebase(result, parts, Model, pointer, sourcePointer,
                fragmentBudget: _budget, validate: ValidateNavigationEntity, cancellationToken: token);
        }
        return result;

        void ValidateNavigationEntity(JsonObject value, string[] path)
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            if (path.Length is 4 or 6 && value.ContainsKey("documenturl"))
            {
                throw FederationJson.Invalid("Document view cannot carry an API documenturl.");
            }
            var aliasResource = path.Length == 4 && value["meta"] is JsonObject nestedMeta &&
                nestedMeta.ContainsKey("xref");
            JsonNode? alias = null;
            var aliasMeta = path.Length == 5 && value.TryGetPropertyValue("xref", out alias);
            if (aliasResource || aliasMeta || (path.Length > parts.Length && value.ContainsKey("xid")))
            {
                CheckEmbeddedIdentity(value, path);
            }
            if (path.Length > parts.Length)
            {
                foreach (var (member, id) in ExpectedIds(path))
                {
                    if (value.TryGetPropertyValue(member, out var supplied))
                    {
                        CheckId(member, supplied is JsonValue jsonId && jsonId.TryGetValue<string>(out var text) ? text : null, id);
                    }
                }
            }
            var expected = sourcePointer;
            for (var index = parts.Length; index < path.Length; index++)
            {
                _budget.ChargeWork(1L + path[index].Length);
                expected += "/" + PointerToken(path[index]);
            }
            CheckPointer(value, "self", expected);
            foreach (var collection in DocumentViewNavigation.Collections(Model, path))
            {
                _budget.ChargeWork(1L + collection.Length);
                if (value.TryGetPropertyValue(collection, out var included))
                {
                    if (included is not JsonObject members)
                    {
                        throw FederationJson.Invalid("An inlined HTTP collection must be an object keyed by Core IDs.");
                    }
                    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var member in members)
                    {
                        token.ThrowIfCancellationRequested();
                        _budget.ChargeWork(1L + member.Key.Length);
                        if (!FederationSyntax.Id(member.Key) || !ids.Add(member.Key))
                        {
                            throw FederationJson.Invalid("An inlined HTTP collection contains an invalid or colliding Core ID.");
                        }
                    }
                    var countName = collection + "count";
                    if (value.TryGetPropertyValue(countName, out var declaredCount))
                    {
                        if (declaredCount is not JsonValue jsonCount || !jsonCount.TryGetValue<ulong>(out var count))
                        {
                            throw FederationJson.Invalid("An inlined HTTP collection count must be an unsigned integer.");
                        }
                        if (count != (ulong)members.Count)
                        {
                            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                                "An inlined HTTP collection count does not match the returned members.");
                        }
                    }
                    CheckPointer(value, collection + "url", expected + "/" + PointerToken(collection));
                }
                else { CheckUninlinedNavigation(value, collection + "url"); }
            }
            if (path.Length == 4)
            {
                var meta = value["meta"] as JsonObject;
                var versions = value["versions"] as JsonObject;
                if (meta is not null)
                {
                    CheckPointer(value, "metaurl", expected + "/meta");
                    if (versions is not null && meta["defaultversionid"] is JsonValue defaultId &&
                        defaultId.TryGetValue<string>(out var id) && id is not null && versions.ContainsKey(id))
                    {
                        CheckPointer(meta, "defaultversionurl", expected + "/versions/" + PointerToken(id));
                    }
                    else if (versions is null || meta.ContainsKey("defaultversionid") ||
                        !PointsToIncludedVersion(meta, versions, expected + "/versions/"))
                    {
                        CheckUninlinedNavigation(meta, "defaultversionurl");
                    }
                }
                else { CheckUninlinedNavigation(value, "metaurl"); }
            }
            if (path.Length == 5 && parts.Length == 5) { CheckUninlinedNavigation(value, "defaultversionurl"); }
            if (aliasResource && value["versions"] is JsonObject { Count: > 0 })
            {
                throw FederationJson.Invalid("A document-view alias cannot contain its target's Version metadata.");
            }
            if (!aliasMeta) { return; }
            _ = ReadAliasTarget(alias is JsonValue json && json.TryGetValue<string>(out var target) ? target : null,
                DocumentTreeFormat.Resource(Model, path));
            foreach (var member in value)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork(1L + member.Key.Length);
                if (DocumentViewNavigation.IsAliasTargetState(member.Key))
                {
                    throw FederationJson.Invalid("A document-view alias Meta cannot contain projected target state.");
                }
            }
        }

        bool PointsToIncludedVersion(JsonObject meta, JsonObject versions, string prefix)
        {
            if (meta["defaultversionurl"] is not JsonValue value || !value.TryGetValue<string>(out var link) ||
                link is null || !link.StartsWith('#'))
            {
                return false;
            }
            var target = DocumentViewNavigation.DecodeFragment(link, _budget, token);
            return target.StartsWith(prefix, StringComparison.Ordinal) && versions.ContainsKey(target[prefix.Length..]);
        }

        void CheckUninlinedNavigation(JsonObject owner, string member)
        {
            if (owner[member] is JsonValue value && value.TryGetValue<string>(out var link) &&
                link is not null && link.StartsWith('#'))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    $"A document-view {member} pointer cannot reference a target omitted from the response.");
            }
        }

        void CheckPointer(JsonObject owner, string member, string expected)
        {
            if (!owner.TryGetPropertyValue(member, out var value)) { return; }
            if (value is not JsonValue json || !json.TryGetValue<string>(out var link) ||
                link is null || !link.StartsWith('#') ||
                (link != "#" + expected && DocumentViewNavigation.DecodeFragment(link, _budget, token) != expected))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    $"A document-view {member} pointer must identify its target at its position in the response.");
            }
        }

        void CheckEmbeddedIdentity(JsonObject value, string[] path)
        {
            if (value["xid"] is JsonValue id && id.TryGetValue<string>(out var xid) && xid is not null)
            {
                _budget.ChargeWork(1L + xid.Length);
                if (FederationSyntax.SameXid(xid, "/" + WirePath(path))) { return; }
            }
            throw FederationJson.Invalid("A document-view entity XID must match its source position.");
        }
    }

    private static string PointerToken(string token) => token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
