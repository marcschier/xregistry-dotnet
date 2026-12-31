// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

internal sealed record MqttNativeCollectionReply(JsonElement Result, JsonElement Error)
{
    // Called after MQTT envelope admission. Facts like sorting by default and the original
    // continuation limit must come from the caller's known request context.
    internal static MqttNativeCollectionReply Parse(ReadOnlySpan<byte> payload, MqttNativeRequest request,
        RegistryJsonLimits limits, ulong? continuationLimit = null, bool sortedByDefault = false,
        MqttNativeAddress? verifiedAddress = null)
    {
        RequireRead(request);
        var (collectionKind, memberKind) = request.Target.Kind switch
        {
            RegistryPathKind.GroupCollection => (RegistryPathKind.GroupCollection, RegistryPathKind.Group),
            RegistryPathKind.ResourceCollection => (RegistryPathKind.ResourceCollection, RegistryPathKind.Resource),
            RegistryPathKind.VersionCollection => (RegistryPathKind.VersionCollection, RegistryPathKind.Version),
            _ => (RegistryPathKind.VersionCollection, RegistryPathKind.Version)
        };
        var root = RegistryJson.Parse(payload, limits).RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
        {
            throw Invalid("A native MQTT reply must contain just one result or error.");
        }
        if (root.TryGetProperty("error", out var error))
        {
            MqttShortReadReply.ValidateError(error);
            return new(default, error);
        }
        var result = Required(root, "result", JsonValueKind.Object);
        Only(result, "value", "order", "page", "origin", "memberorigins");
        var value = Required(result, "value", JsonValueKind.Object);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var siblingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in value.EnumerateObject())
        {
            if (!RegistryId.IsValid(member.Name) || member.Value.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("The collection reply contains an invalid member.");
            }
            if (!siblingIds.Add(member.Name))
            {
                throw Invalid("The collection reply repeats a member ID under Core's case-insensitive uniqueness rule.");
            }
            var path = MqttShortReadReply.ValidateCollectionMemberIdentity(member, request.Target);
            if (verifiedAddress is not null)
            {
                MqttNativeReadReply.ValidateKnownEntity(member.Value, path, request, verifiedAddress,
                    "/" + DocumentViewNavigation.PointerToken(member.Name));
            }
            keys.Add(member.Name);
        }
        if (result.TryGetProperty("origin", out var origin) && MqttShortReadReply.Origin(origin).Kind != collectionKind)
        {
            throw Invalid("The collection reply origin has the wrong address kind.");
        }
        if (result.TryGetProperty("memberorigins", out var memberOrigins))
        {
            if (memberOrigins.ValueKind != JsonValueKind.Object || memberOrigins.EnumerateObject().Count() != keys.Count)
            {
                throw Invalid("The reply must supply exactly one origin for each returned member.");
            }
            foreach (var member in memberOrigins.EnumerateObject())
            {
                if (!keys.Contains(member.Name) || MqttShortReadReply.Origin(member.Value).Kind != memberKind)
                {
                    throw Invalid("The collection contains an invalid member origin.");
                }
            }
        }
        var actualPage = result.TryGetProperty("page", out var page);
        if (actualPage != (request.Page is not null))
        {
            throw Invalid("The reply page must be present exactly when pagination was requested.");
        }
        if (result.TryGetProperty("order", out var order))
        {
            CheckOrder(order, keys);
        }
        else if (actualPage || sortedByDefault ||
            request.Flags.ValueKind == JsonValueKind.Object && request.Flags.TryGetProperty("sort", out _))
        {
            throw Invalid("A paginated or sorted reply requires member order.");
        }
        if (actualPage)
        {
            CheckPage(page, value.EnumerateObject().Count(), request.Page!.Limit ?? continuationLimit,
                initial: request.Page.Limit is not null);
        }
        return new(result, default);
    }

    internal static void RequireRead(MqttNativeRequest request)
    {
        if (request.Operation != "read" || request.Target.Kind is not (RegistryPathKind.GroupCollection or
            RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection))
        {
            throw new ArgumentException("A native collection read is required.", nameof(request));
        }
    }

    private static void CheckOrder(JsonElement order, HashSet<string> required)
    {
        if (order.ValueKind != JsonValueKind.Array || order.GetArrayLength() != required.Count)
        {
            throw Invalid("The reply order must list every returned member once.");
        }
        foreach (var entry in order.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || !required.Remove(entry.GetString()!))
            {
                throw Invalid("The reply order must list every returned member once.");
            }
        }
    }

    private static void CheckPage(JsonElement page, int members, ulong? limit, bool initial)
    {
        Only(page, "links");
        var links = Required(page, "links", JsonValueKind.Array);
        var relations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var offsetsByCursor = new Dictionary<string, ulong>(StringComparer.Ordinal);
        ulong? count = null;
        ulong? offset = initial ? 0UL : null;
        ulong? maxNavigationOffset = null;
        foreach (var link in links.EnumerateArray())
        {
            Only(link, "rel", "cursor", "count", "offset", "limit", "expires");
            var relation = Text(link, "rel");
            if (!IsRelationType(relation))
            {
                throw Invalid("A page link must have one valid RFC 8288 relation type.");
            }
            var cursor = Text(link, "cursor");
            if (!relations.TryAdd(relation, cursor))
            {
                throw Invalid("A native pagination reply repeats a link relation.");
            }
            if (ReadNumber(link, "count") is { } reportedCount)
            {
                if (count is not null && count != reportedCount) { throw Invalid("The reply disagrees about collection count."); }
                count = reportedCount;
            }
            if (ReadNumber(link, "limit") is { } reportedLimit)
            {
                if (reportedLimit == 0 || limit is not null && limit != reportedLimit)
                {
                    throw Invalid("The reply changed the original page limit.");
                }
                limit = reportedLimit;
            }
            if (ReadNumber(link, "offset") is { } reportedOffset)
            {
                if (!offsetsByCursor.TryAdd(cursor, reportedOffset) && offsetsByCursor[cursor] != reportedOffset)
                {
                    throw Invalid("Links to the same pagination cursor advertise conflicting offsets.");
                }
                if (!relation.Equals("self", StringComparison.OrdinalIgnoreCase) &&
                    (maxNavigationOffset is null || reportedOffset > maxNavigationOffset))
                {
                    maxNavigationOffset = reportedOffset;
                }
            }
            if (link.TryGetProperty("expires", out _) && !ScalarValues.TryTimestamp(Text(link, "expires"), out _))
            {
                throw Invalid("The page link expiration is not a Core timestamp.");
            }
        }
        if (OffsetOf("self") is { } selfOffset)
        {
            if (members == 0) { throw Invalid("An empty page cannot advertise a self offset."); }
            if (initial && selfOffset != 0) { throw Invalid("The initial page cannot start at a nonzero offset."); }
            offset = selfOffset;
        }
        if (OffsetOf("first") is > 0) { throw Invalid("The first link's offset must be zero."); }
        var hasNext = relations.ContainsKey("next");
        var lastLinkOffset = OffsetOf("last");
        if (!hasNext && lastLinkOffset.HasValue)
        {
            if (members == 0) { throw Invalid("An empty terminal page cannot advertise a last offset."); }
            offset ??= lastLinkOffset;
        }
        if (members != 0 && offset is { } knownStart && (ulong)(members - 1) > ulong.MaxValue - knownStart)
        {
            throw Invalid("The page's record positions exceed the unsigned 64-bit offset range.");
        }
        if (limit is { } maximum && (ulong)members > maximum || count is { } total && (ulong)members > total)
        {
            throw Invalid("The reply contains too many collection members.");
        }
        if (offset == 0 && relations.ContainsKey("prev"))
        {
            throw Invalid("The first page cannot include a previous link.");
        }
        if (offset is { } current &&
            (OffsetOf("next") is { } following && (following < current || following - current < (ulong)members) ||
             OffsetOf("prev") >= current))
        {
            throw Invalid("A pagination link's offset disagrees with its navigation direction.");
        }
        if (maxNavigationOffset is { } navigationOffset && count is { } range && navigationOffset >= range)
        {
            throw Invalid("A pagination link's offset is outside the advertised record set.");
        }
        var nextLinkOffset = OffsetOf("next");
        if (nextLinkOffset is { } nextOffset)
        {
            if (nextOffset < (ulong)members)
            {
                throw Invalid("The next cursor's offset leaves no room for the current page's records.");
            }
            if (offset is { } pageOffset && nextOffset - pageOffset > (ulong)members)
            {
                throw Invalid("The next cursor's offset skips records in the pagination sequence.");
            }
        }
        if (lastLinkOffset is { } lastOffset && (nextLinkOffset > lastOffset || (offset is { } currentOffset
            ? lastOffset < currentOffset || (hasNext
                ? lastOffset - currentOffset < (ulong)members
                : members == 0 || lastOffset != currentOffset)
            : lastOffset < (ulong)members)))
        {
            throw Invalid("The last cursor's offset disagrees with the current page.");
        }
        if (count is { } knownCount)
        {
            if (offset is { } knownOffset
                ? knownOffset > knownCount || (ulong)members > knownCount - knownOffset ||
                    hasNext != ((ulong)members < knownCount - knownOffset)
                : hasNext && (ulong)members == knownCount)
            {
                throw Invalid("The page links disagree with the reported count and offset.");
            }
        }

        ulong? OffsetOf(string relation) => relations.TryGetValue(relation, out var cursor) &&
            offsetsByCursor.TryGetValue(cursor, out var value) ? value : null;
    }

    // Only receives successful pages after the individual reply and origin checks.
    internal sealed class PageChain
    {
        private readonly HashSet<string> _members = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
        private ulong? _count;
        private JsonElement _origin;

        internal string? Accept(JsonElement result, FederationReadBudget budget, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = Encoding.UTF8.GetByteCount(result.GetRawText());
            budget.CheckObjectBytes(bytes);
            budget.ReserveObject(bytes);
            FederationJson.CountWork(result, budget, cancellationToken);
            if (result.TryGetProperty("origin", out var origin))
            {
                if (_origin.ValueKind != JsonValueKind.Undefined &&
                    !FederationJson.EqualBounded(_origin, origin, budget, cancellationToken))
                {
                    throw Conflict("The page chain changed its collection origin or revision.");
                }
                _origin = origin;
            }
            var start = (ulong)_members.Count;
            foreach (var member in result.GetProperty("value").EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_members.Add(member.Name)) { throw Conflict("The page chain repeats a member ID or its case sibling."); }
            }
            var end = (ulong)_members.Count;
            string? next = null;
            foreach (var link in result.GetProperty("page").GetProperty("links").EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ReadNumber(link, "count") is { } count)
                {
                    if (_count.HasValue && _count != count) { throw Conflict("The page chain changed its total count."); }
                    _count = count;
                }
                var relation = Text(link, "rel");
                var offset = ReadNumber(link, "offset");
                if (relation.Equals("self", StringComparison.OrdinalIgnoreCase) && offset.HasValue && offset != start)
                {
                    throw Conflict("The page does not start after the preceding members.");
                }
                if (relation.Equals("next", StringComparison.OrdinalIgnoreCase))
                {
                    next = Text(link, "cursor");
                    if (!_cursors.Add(next) || offset.HasValue && offset != end)
                    {
                        throw Conflict("The next cursor repeats or skips members.");
                    }
                }
            }
            if (_count is { } total && (end > total || (next is null) != (end == total)))
            {
                throw Conflict("The page chain contradicts its advertised total.");
            }
            return next;
        }

        private static FederationException Conflict(string message) => new(FederationErrorCode.InconsistentSnapshot, message);
    }

    private static bool IsRelationType(string relation) =>
        char.IsAsciiLetter(relation[0]) && relation.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') ||
        UriSyntax.IsReference(relation, out var absolute) && absolute;

    private static ulong? ReadNumber(JsonElement record, string name) =>
        !record.TryGetProperty(name, out var field) ? null : MqttNativeRequest.TryReadPageNumber(field, out var count)
            ? count : throw Invalid("A page count, offset or limit must use an exact unsigned decimal token.");

    private static void Only(JsonElement record, params string[] names)
    {
        if (record.ValueKind != JsonValueKind.Object ||
            record.EnumerateObject().Any(item => !names.Contains(item.Name, StringComparer.Ordinal)))
        {
            throw Invalid("A native MQTT reply object has an invalid shape.");
        }
    }

    private static JsonElement Required(JsonElement record, string name, JsonValueKind kind) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value : throw Invalid($"A native MQTT reply is missing a valid '{name}' member.");

    private static string Text(JsonElement record, string name) =>
        Required(record, name, JsonValueKind.String).GetString() is { Length: > 0 } text
            ? text : throw Invalid($"A page link requires a nonempty '{name}' member.");

    private static RegistryException Invalid(string message) => new(new("invalid_package", "", message));
}
