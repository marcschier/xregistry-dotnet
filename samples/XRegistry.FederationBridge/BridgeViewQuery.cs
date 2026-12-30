// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using XRegistry.Federation;

namespace XRegistry.Samples.Bridge;

internal sealed record BridgeReadQuery(ProducerViewOptions View, IReadOnlyList<IReadOnlyList<string>> Filters, string? Sort, ulong? Limit = null, string? Cursor = null)
{
    internal bool HasQuery => Filters.Count != 0 || Sort is not null || Limit is not null;
}

internal static class BridgeViewQuery
{
    internal static BridgeReadQuery Parse(string query, int maximum, bool paginationEnabled)
    {
        if (query.Length > maximum || query.Any(character => character is <= ' ' or > '~' or '#' or '\\'))
        {
            throw new BridgeHttpException(400, "bad_flag", "The query is malformed or exceeds its byte budget.");
        }
        var binary = false;
        var collections = false;
        var inline = new List<string>();
        var filters = new List<IReadOnlyList<string>>();
        string? sort = null;
        ulong? limit = null;
        string? cursor = null;
        var singletons = new HashSet<string>(StringComparer.Ordinal);
        if (query.Length == 0) { return new(new(), [], null); }
        var parameters = query.Split('&');
        if (parameters.Length > 64) { throw new BridgeHttpException(413, "too_large", "Too many view parameters."); }
        foreach (var parameter in parameters)
        {
            for (var index = 0; index < parameter.Length; index++)
            {
                if (parameter[index] == '%' && (index + 2 >= parameter.Length ||
                    !Uri.IsHexDigit(parameter[index + 1]) || !Uri.IsHexDigit(parameter[index + 2])))
                {
                    throw new BridgeHttpException(400, "bad_flag", "A query escape is incomplete.");
                }
            }
            var equals = parameter.IndexOf('=');
            var key = Uri.UnescapeDataString(equals < 0 ? parameter : parameter[..equals]);
            if (key == "limit" && !paginationEnabled) { continue; }
            var value = equals < 0 ? null : Uri.UnescapeDataString(parameter[(equals + 1)..].Replace("+", " ", StringComparison.Ordinal));
            if (key is "binary" or "collections" or "sort" or "limit" or "cursor" && !singletons.Add(key))
            {
                throw new BridgeHttpException(400, "bad_flag", "A single-valued view flag was repeated.");
            }
            switch (key)
            {
                case "binary": binary = true; break;
                case "collections": collections = true; break;
                case "inline": inline.AddRange(string.IsNullOrEmpty(value) ? ["*"] : value.Split(',')); break;
                case "filter":
                    if (string.IsNullOrEmpty(value)) { throw new BridgeHttpException(400, "bad_filter", "A filter expression is required."); }
                    filters.Add(parameter[(equals + 1)..].Split(',').Select(static expression =>
                        Uri.UnescapeDataString(expression.Replace('+', ' '))).ToArray());
                    break;
                case "sort":
                    if (string.IsNullOrEmpty(value)) { throw new BridgeHttpException(400, "bad_sort", "A sort projection is required."); }
                    sort = value;
                    break;
                case "limit":
                    if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size == 0)
                    {
                        throw new BridgeHttpException(400, "bad_flag", "limit must be a positive unsigned 64-bit integer.");
                    }
                    limit = size;
                    break;
                case "cursor":
                    if (parameters.Length != 1 || string.IsNullOrEmpty(value))
                    {
                        throw new BridgeHttpException(400, "bad_cursor", "Use a continuation URL without added or changed parameters.");
                    }
                    cursor = value;
                    break;
            }
        }
        return new(new() { Binary = binary, Collections = collections, Inline = inline }, filters.AsReadOnly(), sort, limit, cursor);
    }
}
