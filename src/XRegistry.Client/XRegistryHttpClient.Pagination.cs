// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace XRegistry.Client;

public sealed partial class XRegistryHttpClient
{
    /// <summary>Streams owned JSON-object collection pages by following opaque same-Registry next links.</summary>
    /// <remarks>
    /// Initial query values are never copied to continuation links. Redirects, ambiguous links, cycles,
    /// duplicate records, inconsistent pagination metadata and exhausted cumulative budgets fail explicitly.
    /// Already yielded pages are not rolled back if a later response fails.
    /// </remarks>
    public async IAsyncEnumerable<RegistryCollectionPage> ReadCollectionPagesAsync(
        string path,
        IReadOnlyList<KeyValuePair<string, string?>>? query = null,
        RegistryPaginationOptions? pagination = null,
        IReadOnlyList<IReadOnlyList<string>>? filterGroups = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        pagination ??= new RegistryPaginationOptions();
        pagination.Validate();
        var nextUri = BuildUri(path, query, filterGroups);
        ulong? requestedLimit = null;
        if (query is not null)
        {
            foreach (var parameter in query.Where(parameter => parameter.Key == "limit"))
            {
                if (requestedLimit is not null || !ScalarValues.TryParsePositiveUInt64(parameter.Value, out var limit))
                {
                    throw new ArgumentException("Pagination requires at most one positive UInt64 limit.", nameof(query));
                }

                requestedLimit = limit;
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(pagination.Timeout);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var recordIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pages = 0;
        long bytes = 0;
        ulong records = 0;
        ulong? expectedCount = null;
        ulong? expectedOffset = null;
        ulong? expectedLastOffset = null;
        ulong? maxNavigationOffset = null;
        ulong? maxPreviousRelativeToStart = null;
        ulong largestPage = 0;
        var hasOffsetAnchor = false;
        ulong offsetAnchor = 0;
        ulong recordsBeforeAnchor = 0;
        var expectedLimit = requestedLimit;
        while (nextUri is not null)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (++pages > pagination.MaxPages || !visited.Add(nextUri.AbsoluteUri))
            {
                throw new InvalidDataException("The pagination traversal exceeded its page budget or repeated a page.");
            }

            if (bytes == pagination.MaxTotalBytes)
            {
                throw new InvalidDataException("The pagination traversal exhausted its cumulative byte budget.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, nextUri);
            using var response = await SendRequestAsync(request, deadline.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is < 200 or >= 300)
            {
                throw new HttpRequestException("The collection page did not return a successful HTTP status.", null, response.StatusCode);
            }
            if (response.StatusCode == HttpStatusCode.PartialContent || response.ContentHeaders.NonValidated.Contains("Content-Range"))
            {
                throw new InvalidDataException("A Registry collection page cannot be an HTTP byte-range response.");
            }
            if (!response.TryReadContentMediaType(out _))
            {
                throw new InvalidDataException("A Registry collection page cannot have a malformed or repeated Content-Type.");
            }

            using var metadata = await response.ReadMetadataWithinLimitAsync(
                pagination.MaxTotalBytes - bytes, deadline.Token).ConfigureAwait(false);
            if (response.BodyBytesRead > pagination.MaxTotalBytes - bytes)
            {
                throw new InvalidDataException("The pagination traversal exceeded its cumulative byte budget.");
            }

            bytes += response.BodyBytesRead;
            if (metadata.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("A Registry collection page must be a JSON object keyed by IDs.");
            }

            var links = RegistryHttpLink.Parse(
                response.Headers.TryGetValues("Link", out var fields) ? fields : []);
            RegistryHttpLink? next = null;
            ulong? nextOffset = null;
            ulong? maxPreviousOffset = null;
            ulong? selfOffset = null;
            var offsetsByReference = new Dictionary<string, ulong>(StringComparer.Ordinal);
            var hasPrevious = false;
            foreach (var link in links)
            {
                var self = link.HasRelation("self");
                var previous = link.HasRelation("prev");
                var first = link.HasRelation("first");
                if (!(self && link.ParameterEntries.Any(parameter => IsPaginationParameter(parameter.Key))) &&
                    !link.HasRelation("next") && !previous && !first && !link.HasRelation("last"))
                {
                    continue;
                }

                if (link.Parameters.ContainsKey("anchor"))
                {
                    throw new NotSupportedException("Anchored pagination links require a separately selected context.");
                }

                hasPrevious |= previous;
                ulong? linkOffset = null;
                foreach (var (name, value) in link.ParameterEntries)
                {
                    if (name.Equals("count", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
                            (expectedCount is not null && expectedCount != count))
                        {
                            throw new InvalidDataException("The pagination record count is invalid or changed within the set.");
                        }

                        expectedCount = count;
                    }
                    else if (name.Equals("limit", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) ||
                            (expectedLimit is not null && expectedLimit != limit))
                        {
                            throw new InvalidDataException("The pagination limit is invalid or changed within the set.");
                        }

                        expectedLimit = limit;
                    }
                    else if (name.Equals("offset", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
                            (linkOffset is not null && linkOffset != offset))
                        {
                            throw new InvalidDataException("The pagination offset is invalid or conflicting.");
                        }
                        linkOffset = offset;
                    }
                }

                if (linkOffset is { } targetOffset && !offsetsByReference.TryAdd(link.Reference, targetOffset) &&
                    offsetsByReference[link.Reference] != targetOffset)
                {
                    throw new InvalidDataException("Links with the same pagination reference advertise conflicting offsets.");
                }
                if (link.HasRelation("next"))
                {
                    if (next is not null && next.Reference != link.Reference)
                    {
                        throw new InvalidDataException("The collection response has ambiguous next links.");
                    }
                    next = link;
                }
            }

            foreach (var link in links)
            {
                if (link.Parameters.ContainsKey("anchor") || !offsetsByReference.TryGetValue(link.Reference, out var offset))
                {
                    continue;
                }
                if (link.HasRelation("self"))
                {
                    if (selfOffset is not null && selfOffset != offset || expectedOffset is not null && expectedOffset != offset)
                    {
                        throw new InvalidDataException("The page offset disagrees with another link to the same page.");
                    }
                    selfOffset = offset;
                }
                var first = link.HasRelation("first");
                if (first && offset != 0)
                {
                    throw new InvalidDataException("The first link's offset must be zero.");
                }
                var previous = link.HasRelation("prev");
                if (previous && (maxPreviousOffset is null || offset > maxPreviousOffset))
                {
                    maxPreviousOffset = offset;
                }
                var isNext = link.HasRelation("next");
                if (isNext) { nextOffset = offset; }
                var last = link.HasRelation("last");
                if (last)
                {
                    if (expectedLastOffset is { } knownLast && knownLast != offset)
                    {
                        throw new InvalidDataException("The pagination last-link offset changed within the set.");
                    }
                    expectedLastOffset = offset;
                }
                if ((isNext || previous || first || last) &&
                    (maxNavigationOffset is null || offset > maxNavigationOffset))
                {
                    maxNavigationOffset = offset;
                }
            }

            var clientInitiatedFirstPage = pages == 1 && requestedLimit.HasValue;
            if (clientInitiatedFirstPage && selfOffset is > 0)
            {
                throw new InvalidDataException("A client-initiated pagination sequence must start at offset zero.");
            }
            ulong pageRecords = 0;
            foreach (var record in metadata.RootElement.EnumerateObject())
            {
                if (!RegistryId.IsValid(record.Name) || record.Value.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("A Registry collection member must be an object keyed by a valid ID.");
                }
                if (records == pagination.MaxRecords)
                {
                    throw new InvalidDataException("The pagination traversal exceeded its record budget.");
                }
                if (!recordIds.Add(record.Name))
                {
                    throw new InvalidDataException("The pagination traversal repeated a record ID under Core's case-insensitive uniqueness rule.");
                }

                records++;
                pageRecords++;
            }

            var terminalOffset = next is null ? expectedLastOffset : null;
            var pageOffset = selfOffset ?? expectedOffset ??
                (hasOffsetAnchor || clientInitiatedFirstPage ? null : terminalOffset);
            var earlierRecords = records - pageRecords;
            if (hasPrevious && (clientInitiatedFirstPage || pageOffset == 0 ||
                hasOffsetAnchor && offsetAnchor == 0 && earlierRecords == recordsBeforeAnchor))
            {
                throw new InvalidDataException("A collection page at the start of the set cannot advertise a previous link.");
            }
            if (pageRecords == 0 && (pageOffset is not null || terminalOffset is not null))
            {
                throw new InvalidDataException("An empty collection page cannot have an advertised record offset.");
            }

            // An explicit initial limit starts the sequence at zero, even if its first page is empty.
            if ((pageOffset ?? (clientInitiatedFirstPage ? 0UL : (ulong?)null)) is { } currentOffset)
            {
                if (pageRecords != 0 && pageRecords - 1 > ulong.MaxValue - currentOffset)
                {
                    throw new InvalidDataException("The page's record positions exceed the unsigned 64-bit offset range.");
                }
                if (hasOffsetAnchor ? currentOffset < offsetAnchor ||
                    currentOffset - offsetAnchor < earlierRecords - recordsBeforeAnchor
                    : currentOffset < earlierRecords)
                {
                    throw new InvalidDataException("The page offset overlaps records already returned by this pagination sequence.");
                }
                if (hasOffsetAnchor && currentOffset - offsetAnchor > earlierRecords - recordsBeforeAnchor)
                {
                    throw new InvalidDataException("The page offset skips records in this pagination sequence.");
                }
                if (!hasOffsetAnchor && maxPreviousRelativeToStart >= currentOffset - earlierRecords)
                {
                    throw new InvalidDataException("An earlier previous link's offset disagrees with its navigation direction.");
                }
                if (nextOffset is { } following &&
                    (following < currentOffset || following - currentOffset < pageRecords) ||
                    maxPreviousOffset >= currentOffset)
                {
                    throw new InvalidDataException("A pagination link's offset disagrees with its navigation direction.");
                }
                hasOffsetAnchor = true;
                offsetAnchor = currentOffset;
                recordsBeforeAnchor = earlierRecords;
            }
            else
            {
                var recordsSinceAnchor = records - recordsBeforeAnchor;
                if (hasOffsetAnchor)
                {
                    if (recordsSinceAnchor != 0 && recordsSinceAnchor - 1 > ulong.MaxValue - offsetAnchor)
                    {
                        throw new InvalidDataException("The page's record positions exceed the unsigned 64-bit offset range.");
                    }
                    if (maxPreviousOffset is { } previous && previous >= offsetAnchor &&
                        previous - offsetAnchor >= recordsSinceAnchor - pageRecords)
                    {
                        throw new InvalidDataException("A pagination link's offset disagrees with its navigation direction.");
                    }
                }
                else if (maxPreviousOffset is { } previous && previous >= earlierRecords)
                {
                    // Convert the previous-link offset to a lower bound on the first page's unknown start.
                    maxPreviousRelativeToStart = Math.Max(maxPreviousRelativeToStart ?? 0, previous - earlierRecords);
                }
                else if (hasPrevious && earlierRecords == 0)
                {
                    maxPreviousRelativeToStart ??= 0;
                }
                if (nextOffset is { } following && (hasOffsetAnchor
                    ? following < offsetAnchor || following - offsetAnchor < recordsSinceAnchor
                    : following < records))
                {
                    throw new InvalidDataException("The next link's offset overlaps records already returned by this pagination sequence.");
                }
                if (!hasOffsetAnchor && nextOffset is { } firstKnownNext &&
                    maxPreviousRelativeToStart >= firstKnownNext - records)
                {
                    throw new InvalidDataException("A previous link's offset disagrees with the first known continuation position.");
                }
            }
            largestPage = Math.Max(largestPage, pageRecords);
            if (expectedLimit is not null && largestPage > expectedLimit)
            {
                throw new InvalidDataException("A collection page exceeds the advertised pagination limit.");
            }
            if (expectedCount is { } total)
            {
                var count = records - recordsBeforeAnchor;
                if (maxNavigationOffset is { } navigation && navigation >= total)
                {
                    throw new InvalidDataException("A pagination navigation offset is outside the advertised record set.");
                }
                if (records > total || offsetAnchor > total || count > total - offsetAnchor ||
                    (next is null) != (count == total - offsetAnchor))
                {
                    throw new InvalidDataException("The collection page and its next link do not match the advertised total count.");
                }
            }
            if (hasOffsetAnchor && nextOffset is { } nextPosition &&
                nextPosition - offsetAnchor > records - recordsBeforeAnchor)
            {
                throw new InvalidDataException("The next link's offset skips records in this pagination sequence.");
            }
            if (expectedLastOffset is { } lastPosition && (nextOffset > lastPosition || (hasOffsetAnchor
                ? lastPosition < offsetAnchor || (next is null
                    ? pageRecords == 0 || lastPosition - offsetAnchor != records - pageRecords - recordsBeforeAnchor
                    : lastPosition - offsetAnchor < records - recordsBeforeAnchor)
                : lastPosition < records)))
            {
                throw new InvalidDataException("The last-link offset disagrees with the captured record positions.");
            }

            var currentUri = nextUri;
            nextUri = next is null ? null : ResolveContinuation(currentUri, next.Reference);
            expectedOffset = nextOffset;
            var page = new RegistryCollectionPage(currentUri, metadata.RootElement, links, expectedCount,
                response.ReadExpiresAt());
            response.Dispose();
            yield return page;
        }

        static bool IsPaginationParameter(string name) =>
            name.Equals("count", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("limit", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("offset", StringComparison.OrdinalIgnoreCase);
    }

    private Uri ResolveContinuation(Uri context, string reference)
    {
        if (DocumentUriReference.HasAuthoredUserInfo(reference))
        {
            throw new InvalidDataException("A pagination URI-reference must not include user information.");
        }
        if (reference.Length > _options.MaxUriLength || reference.Contains('#', StringComparison.Ordinal) ||
            reference.Contains('\\', StringComparison.Ordinal))
        {
            throw new InvalidDataException("The pagination URI-reference is invalid or exceeds the URI budget.");
        }

        for (var index = 0; index < reference.Length; index++)
        {
            if (reference[index] == '%' && (index + 2 >= reference.Length ||
                !Uri.IsHexDigit(reference[index + 1]) || !Uri.IsHexDigit(reference[index + 2])))
            {
                throw new InvalidDataException("The pagination URI-reference contains an invalid percent escape.");
            }
        }

        Uri? explicitDestination = null;
        if (reference.StartsWith("//", StringComparison.Ordinal))
        {
            Uri.TryCreate(context.Scheme + ":" + reference, UriKind.Absolute, out explicitDestination);
        }
        else if (!reference.StartsWith('/') && Uri.TryCreate(reference, UriKind.Absolute, out var absoluteReference))
        {
            explicitDestination = absoluteReference;
        }

        if (explicitDestination is not null &&
            DocumentUriReference.ReinterpretsIpv4Host(reference, explicitDestination))
        {
            throw new InvalidDataException("The pagination authority cannot be represented without changing its numeric host.");
        }

        if (!Uri.TryCreate(new Uri(context.OriginalString, UriKind.Absolute), reference, out var result) ||
            !_policy.IsOriginAllowed(result) ||
            result.Fragment.Length != 0 || result.AbsoluteUri.Length > _options.MaxUriLength ||
            !result.AbsolutePath.StartsWith(_root.AbsolutePath, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The pagination target escapes the configured Registry origin or root.");
        }

        var queryIndex = reference.IndexOf('?');
        var referencePath = queryIndex < 0 ? reference : reference[..queryIndex];
        var rawQuery = queryIndex < 0 ? "" : reference[queryIndex..];
        string rawPath;
        var wireOptions = new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true };
        if (reference.StartsWith("//", StringComparison.Ordinal) ||
        (Uri.TryCreate(reference, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https"))
        {
            var rawAbsolute = new Uri(reference.StartsWith("//", StringComparison.Ordinal)
                ? context.Scheme + ":" + reference : reference, wireOptions);
            rawPath = rawAbsolute.AbsolutePath;
            rawQuery = rawAbsolute.Query;
        }
        else if (referencePath.Length == 0)
        {
            rawPath = context.AbsolutePath;
            if (queryIndex < 0)
            {
                rawQuery = context.Query;
            }
        }
        else
        {
            rawPath = referencePath.StartsWith('/') ? referencePath :
                context.AbsolutePath[..(context.AbsolutePath.LastIndexOf('/') + 1)] + referencePath;
        }

        var segments = new List<string>();
        var rawSegments = rawPath.Split('/');
        for (var index = 0; index < rawSegments.Length; index++)
        {
            var segment = rawSegments[index];
            if (segment is "." or "..")
            {
                if (segment == ".." && segments.Count > 1)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                if (index == rawSegments.Length - 1)
                {
                    segments.Add("");
                }

                continue;
            }

            var decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or ".." || decoded.IndexOfAny(['/', '\\']) >= 0 || decoded.Any(char.IsControl))
            {
                throw new InvalidDataException("The pagination path contains an unsafe encoded segment.");
            }

            segments.Add(segment);
        }

        // Validate with normal URI semantics first, but do not let Uri canonicalize an opaque cursor or escaped path.
        return new Uri(result.GetLeftPart(UriPartial.Authority) + string.Join('/', segments) + rawQuery, wireOptions);
    }
}
