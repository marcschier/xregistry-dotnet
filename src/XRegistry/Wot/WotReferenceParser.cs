// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Wot;

/// <summary>Normalizes compact WoT links and definition-reference objects without acquiring documents.</summary>
/// <remarks>This parser does not expand JSON-LD contexts or apply reference fragments.</remarks>
public static class WotReferenceParser
{
    /// <summary>Parses one link or object containing <c>tm:ref</c> or <c>td:ref</c>.</summary>
    /// <param name="reference">A link with rel and href, or an object with one definition reference.</param>
    /// <param name="baseUri">The document base used to resolve relative reference URIs.</param>
    /// <returns>A normalized request with a validated authored floor.</returns>
    public static WotReferenceRequest Parse(JsonElement reference, Uri? baseUri = null)
    {
        if (reference.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("A WoT reference must be a JSON object.", nameof(reference));
        }

        var hasTmRef = reference.TryGetProperty("tm:ref", out _);
        var hasTdRef = reference.TryGetProperty("td:ref", out _);
        if (hasTmRef && hasTdRef)
        {
            throw new ArgumentException("An object must contain only one definition reference.", nameof(reference));
        }

        var kind = hasTmRef ? "ref" : hasTdRef ? "td-ref" : ReadString(reference, "rel") switch
        {
            "tm:extends" => "extends",
            "tm:submodel" => "submodel",
            "type" => "type",
            "td:extends" => "td-extends",
            "td:subthing" => "td-subthing",
            _ => throw new ArgumentException("The link is not a supported WoT versioned reference.", nameof(reference))
        };
        var target = ReadString(reference, hasTmRef ? "tm:ref" : hasTdRef ? "td:ref" : "href");
        if (!Uri.TryCreate(target, UriKind.Absolute, out var absolute) ||
            !target.StartsWith(absolute.Scheme + ":", StringComparison.OrdinalIgnoreCase))
        {
            if (baseUri is null || !baseUri.IsAbsoluteUri || !Uri.TryCreate(baseUri, target, out var resolved))
            {
                throw new ArgumentException("A relative reference requires an absolute document base URI.", nameof(baseUri));
            }

            target = ResolveSpelling(baseUri, target, resolved);
        }

        var isDocumentLocal = false;
        if (hasTmRef || hasTdRef)
        {
            var fragment = target.IndexOf('#');
            if (fragment >= 0)
            {
                target = target[..fragment];
            }

            if (baseUri?.IsAbsoluteUri == true)
            {
                var documentTarget = WithoutFragment(baseUri.OriginalString);
                isDocumentLocal = string.Equals(target, documentTarget, StringComparison.Ordinal);
            }
        }

        var hasTmFloor = reference.TryGetProperty("tm:minVersion", out _);
        var hasTdFloor = reference.TryGetProperty("td:minVersion", out _);
        var hasBindingFloor = reference.TryGetProperty("uav:minVersion", out _);
        if (hasTmFloor && hasTdFloor || hasBindingFloor && (hasTmFloor || hasTdFloor))
        {
            throw new WotVersionException("invalid-floor");
        }

        if (reference.TryGetProperty("uav:compatibilityLine", out _))
        {
            throw new WotVersionException("invalid-line");
        }

        var floorTerm = hasTmFloor ? "tm:minVersion" : hasTdFloor ? "td:minVersion" : hasBindingFloor ? "uav:minVersion" : null;
        var request = new WotReferenceRequest(kind, target, floorTerm is null ? null : ReadFloor(reference, floorTerm), floorTerm)
        {
            IsDocumentLocal = isDocumentLocal
        };
        _ = WotVersionResolver.GetFloor(request, document: null);
        return request;
    }

    internal static string WithoutFragment(string value)
    {
        var index = value.IndexOf('#');
        return index >= 0 ? value[..index] : value;
    }

    // System.Uri folds host case, default ports and escaped unreserved characters. Identity comparison
    // needs the authored spelling after RFC 3986 path merging, not the retrieval URI's canonical form.
    internal static string ResolveSpelling(Uri baseUri, string reference, Uri resolved)
    {
        if (UriSyntax.IsReference(reference, out var absolute) && absolute) { return reference; }
        var source = WithoutFragment(baseUri.OriginalString);
        if (reference.Length == 0 || reference[0] == '#') { return source + reference; }
        var query = source.IndexOf('?');
        if (query >= 0) { source = source[..query]; }
        if (reference[0] == '?') { return source + reference; }
        var schemeEnd = source.IndexOf(':') + 1;
        if (reference.StartsWith("//", StringComparison.Ordinal)) { return source[..schemeEnd] + reference; }
        if (!source.AsSpan(schemeEnd).StartsWith("//", StringComparison.Ordinal)) { return resolved.OriginalString; }
        var path = source.IndexOf('/', schemeEnd + 2);
        if (path < 0) { path = source.Length; }
        var end = reference.AsSpan().IndexOfAny('?', '#');
        if (end < 0) { end = reference.Length; }
        var merged = reference[0] == '/' ? reference[..end] :
            (path == source.Length ? "/" : source[path..(source.LastIndexOf('/') + 1)]) + reference[..end];
        var segments = new List<string>();
        foreach (var segment in merged[1..].Split('/'))
        {
            if (segment == "..")
            {
                if (segments.Count > 0) { segments.RemoveAt(segments.Count - 1); }
            }
            else if (segment != ".") { segments.Add(segment); }
        }
        if (merged.EndsWith("/.", StringComparison.Ordinal) || merged.EndsWith("/..", StringComparison.Ordinal))
        {
            segments.Add("");
        }
        return source[..path] + "/" + string.Join('/', segments) + reference[end..];
    }

    private static string ReadFloor(JsonElement element, string name)
    {
        var value = element.GetProperty(name);
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new WotVersionException("invalid-version");
        }

        return value.GetString()!;
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new ArgumentException($"The reference member {name} must be a nonempty string.", nameof(element));
        }

        return value.GetString()!;
    }
}
