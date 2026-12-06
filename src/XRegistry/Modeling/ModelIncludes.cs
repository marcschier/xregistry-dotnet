// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace XRegistry;

internal sealed class ModelIncludes
{
    private static readonly SearchValues<char> s_invalidNativePathCharacters = SearchValues.Create(":?\"<>|*");
    private readonly RegistryJson _source;
    private readonly RegistryModelCompilationOptions _options;
    private readonly CancellationToken _cancellationToken;
    private readonly Uri? _sourceUri;
    private readonly Dictionary<DocumentKey, RegistryJson> _documents = [];
    private readonly HashSet<(DocumentKey Document, string Fragment)> _active = [];
    private int _nodes;
    private bool _changed;

    internal ModelIncludes(RegistryJson source, RegistryModelCompilationOptions options, CancellationToken cancellationToken)
    {
        _source = source;
        _options = options;
        _cancellationToken = cancellationToken;
        _sourceUri = options.SourceUri;
        if (_sourceUri is not null)
        {
            _documents[DocumentIdentity(_sourceUri)] = source;
        }
    }

    internal RegistryJson Expand()
    {
        _active.Add((DocumentIdentity(_sourceUri), ""));
        var result = ExpandValue(_source.RootElement, _sourceUri, "", 0);
        return _changed ? result.ToJson(_options.JsonLimits) : _source;
    }

    internal readonly record struct DocumentKey(Uri? Document, string? UserInfo, string? ScopedHost, string? AuthoredNumericUri);

    // Uri equality can ignore user information and IPv6 zones or normalize a numeric registered name.
    internal static DocumentKey DocumentIdentity(Uri? uri) =>
        new(uri, uri?.GetComponents(UriComponents.UserInfo | UriComponents.KeepDelimiter, UriFormat.UriEscaped),
            uri is { HostNameType: UriHostNameType.IPv6 } ? uri.IdnHost : null,
            uri is not null && DocumentUriReference.ReinterpretsIpv4Host(uri.OriginalString, uri)
                ? DocumentUriReference.SerializeDocumentPreservingAuthoredHost(uri) : null);

    internal static bool ReinterpretsIncludeAuthority(string document, Uri? origin, Uri resolved)
    {
        if (resolved.HostNameType != UriHostNameType.IPv4) { return false; }
        var overridesAuthority = document.StartsWith("//", StringComparison.Ordinal) ||
            UriSyntax.IsReference(document, out var absolute) && absolute;
        return overridesAuthority || origin is null
            ? DocumentUriReference.ReinterpretsIpv4Host(document, resolved)
            : DocumentUriReference.ReinterpretsIpv4Host(origin.OriginalString, origin);
    }

    private JsonTree ExpandValue(JsonElement node, Uri? origin, string path, int depth)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (++_nodes > _options.MaxExpandedNodes)
        {
            throw Diagnostics.Error("model_expansion_limit", path, "The model exceeds its expansion work budget.");
        }
        _options.ChargeWork?.Invoke(1);
        _cancellationToken.ThrowIfCancellationRequested();

        if (depth > _options.JsonLimits.MaxDepth)
        {
            throw Diagnostics.Error("model_expansion_limit", path, "The expanded model exceeds its nesting budget.");
        }

        if (node.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            return new JsonTree(node.EnumerateArray().Select(value =>
                ExpandValue(value, origin, Diagnostics.At(path, (index++).ToString(CultureInfo.InvariantCulture)), depth + 1)).ToList());
        }

        if (node.ValueKind != JsonValueKind.Object)
        {
            return new JsonTree(node);
        }

        var members = new Dictionary<string, JsonTree>(StringComparer.Ordinal);
        var single = node.TryGetProperty("$include", out var include);
        var multiple = node.TryGetProperty("$includes", out var includes);
        if (single && multiple)
        {
            throw Diagnostics.Error("model_error", path, "$include and $includes cannot coexist in one object.");
        }

        foreach (var property in node.EnumerateObject())
        {
            if (property.Name is not ("$include" or "$includes"))
            {
                members[property.Name] = ExpandValue(property.Value, origin, Diagnostics.At(path, property.Name), depth + 1);
            }
        }

        if (single || multiple)
        {
            _changed = true;
            if (multiple && includes.ValueKind != JsonValueKind.Array)
            {
                throw Diagnostics.Error("model_error", path + "/$includes", "$includes must be an array of references.");
            }

            var references = single ? [include] : includes.EnumerateArray().ToArray();
            var targets = new (Uri? Uri, string Fragment, string Path)[references.Length];
            for (var index = 0; index < references.Length; index++)
            {
                var at = single ? path + "/$include" :
                    Diagnostics.At(path + "/$includes", index.ToString(CultureInfo.InvariantCulture));
                if (references[index].ValueKind != JsonValueKind.String)
                {
                    throw Diagnostics.Error("model_error", at, "An include reference must be a string.");
                }

                var (uri, fragment) = ReadReference(references[index].GetString()!, origin, at);
                targets[index] = (uri, fragment, at);
            }
            foreach (var target in targets)
            {
                var expanded = ExpandReference(target.Uri, target.Fragment, target.Path, path, depth);
                foreach (var property in expanded.Members!)
                {
                    members.TryAdd(property.Key, property.Value);
                }
            }
        }

        return new JsonTree(members);
    }

    private (Uri? Uri, string Fragment) ReadReference(string reference, Uri? origin, string diagnosticPath)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        _options.ChargeWork?.Invoke(1L + 3L * reference.Length);
        _cancellationToken.ThrowIfCancellationRequested();
        var hash = reference.IndexOf('#');
        var documentPart = hash < 0 ? reference : reference[..hash];
        var fragment = hash < 0 ? "" : DecodePointer(reference[(hash + 1)..], diagnosticPath);

        var uri = origin;
        if (documentPart.Length > 0 && origin?.IsFile == true && !UriSyntax.IsReference(documentPart, out _))
        {
            uri = ReadNativeFile(documentPart, origin);
            if (uri is null || hash >= 0 && !UriSyntax.IsReference(reference[hash..], out _))
            {
                throw Diagnostics.Error("model_error", diagnosticPath, "The include is not a supported native file path with an optional URI fragment.");
            }
        }
        else if (documentPart.Length > 0)
        {
            // Resolve rooted references against their document before platform file-path heuristics apply.
            if ((documentPart[0] == '/' && origin is not null) ||
                !Uri.TryCreate(documentPart, UriKind.Absolute, out var absolute))
            {
                if (origin is null)
                {
                    throw Diagnostics.Error("model_base_uri_required", diagnosticPath, "Relative document includes require an explicit source URI.");
                }

                if (!DocumentUriReference.TryResolve(origin, documentPart, out absolute) || absolute is null)
                {
                    throw Diagnostics.Error("model_error", diagnosticPath, "The include document reference cannot be resolved.");
                }
            }

            if (ReinterpretsIncludeAuthority(documentPart, origin, absolute))
            {
                throw Diagnostics.Error("model_resolution_failed", diagnosticPath,
                    "The include document URI cannot be represented without changing its host.");
            }
            if ((!absolute.IsFile || origin is { IsFile: false }) &&
                !Uri.IsWellFormedUriString(documentPart.StartsWith("//", StringComparison.Ordinal)
                    ? absolute.Scheme + ":" + documentPart : documentPart, UriKind.RelativeOrAbsolute))
            {
                throw Diagnostics.Error("model_error", diagnosticPath, "An include URL must be a well-formed URI reference.");
            }
            uri = absolute;
        }

        return (uri, fragment);
    }

    private JsonTree ExpandReference(Uri? uri, string fragment, string diagnosticPath, string destinationPath, int depth)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var documentIdentity = DocumentIdentity(uri);
        var key = (documentIdentity, fragment);
        if (_active.Contains(key))
        {
            throw Diagnostics.Error("model_include_cycle", diagnosticPath, "The model contains a circular include chain.");
        }

        if (_active.Count > _options.MaxIncludeDepth)
        {
            throw Diagnostics.Error("model_expansion_limit", diagnosticPath, "The include chain exceeds its depth budget.");
        }

        RegistryJson document;
        if (uri is null)
        {
            document = _source;
        }
        else if (_documents.TryGetValue(documentIdentity, out var cached))
        {
            document = cached;
        }
        else
        {
            if (_options.Resolver is null)
            {
                throw Diagnostics.Error("model_resolution_required", diagnosticPath, "An explicit resolver is required for this model document.");
            }

            if (_documents.Count - (_sourceUri is null ? 0 : 1) >= _options.MaxIncludeDocuments)
            {
                throw Diagnostics.Error("model_expansion_limit", diagnosticPath, "The model exceeds its external document budget.");
            }

            document = _options.Resolver.Resolve(uri) ??
                throw Diagnostics.Error("model_resolution_failed", diagnosticPath, "The model resolver returned no document.");
            _documents[documentIdentity] = document;
        }

        var selected = Select(document.RootElement, fragment, diagnosticPath);
        if (selected.ValueKind != JsonValueKind.Object)
        {
            throw Diagnostics.Error("model_error", diagnosticPath, "An include must reference an object or map.");
        }

        _active.Add(key);
        try
        {
            return ExpandValue(selected, uri, destinationPath, depth);
        }
        finally
        {
            _active.Remove(key);
        }
    }

    internal static Uri? ReadNativeFile(string document, Uri origin)
    {
        var path = document.AsSpan();
        var driveQualified = IsDriveQualified(path);
        if (path.IsEmpty || (driveQualified ? path[2..] : path).ContainsAny(s_invalidNativePathCharacters) ||
            document.Any(char.IsControl))
        {
            return null;
        }
        if (driveQualified)
        {
            return Uri.TryCreate(document, UriKind.Absolute, out var absolute) && absolute.IsFile ? absolute : null;
        }
        var originPath = origin.AbsolutePath.AsSpan();
        var windowsOrigin = origin.IsUnc || IsDriveQualified(originPath.TrimStart('/'));
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return windowsOrigin ? ReadUncFile(document) : null;
        }
        if (path[0] == '\\' || path.StartsWith("//", StringComparison.Ordinal) ||
            (windowsOrigin ? path[0] == '/' : path.Contains('\\')) || !path.ContainsAny(' ', '\\'))
        {
            return null;
        }
        return DocumentUriReference.TryResolve(origin, document, out var relative) && relative.IsFile &&
            string.Equals(relative.IdnHost, origin.IdnHost, StringComparison.OrdinalIgnoreCase) ? relative : null;

        static bool IsDriveQualified(ReadOnlySpan<char> value) =>
            value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/';

        static Uri? ReadUncFile(string value)
        {
            var tail = value.AsSpan(2);
            var separator = tail.IndexOfAny('\\', '/');
            if (separator <= 0 || tail[..separator].SequenceEqual(".") || tail[..separator].SequenceEqual("..")) { return null; }
            var remainder = tail[(separator + 1)..];
            var shareEnd = remainder.IndexOfAny('\\', '/');
            var share = shareEnd < 0 ? remainder : remainder[..shareEnd];
            if (share.IsEmpty || share.SequenceEqual(".") || share.SequenceEqual("..")) { return null; }

            var authority = "//" + tail[..separator].ToString();
            return UriSyntax.IsReference(authority, out _, out var hasUserInfo) && !hasUserInfo &&
                Uri.TryCreate(value, UriKind.Absolute, out var file) && file.IsUnc &&
                !DocumentUriReference.ReinterpretsIpv4Host(authority, file) ? file : null;
        }
    }

    internal static JsonElement Select(JsonElement node, string fragment, string path)
    {
        if (fragment.Length == 0)
        {
            return node;
        }

        foreach (var raw in fragment[1..].Split('/'))
        {
            var builder = new StringBuilder(raw.Length);
            for (var i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '~')
                {
                    builder.Append(raw[++i] == '0' ? '~' : '/');
                }
                else
                {
                    builder.Append(raw[i]);
                }
            }

            var name = builder.ToString();
            if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var child))
            {
                node = child;
            }
            else if (node.ValueKind == JsonValueKind.Array && name.Length > 0 &&
                (name.Length == 1 || name[0] != '0') &&
                !name.AsSpan().ContainsAnyExcept("0123456789".AsSpan()) &&
                int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < node.GetArrayLength())
            {
                node = node[index];
            }
            else
            {
                throw Diagnostics.Error("model_reference_not_found", path, "The include pointer does not identify a value.");
            }
        }

        return node;
    }

    internal static string DecodePointer(string text, string path)
    {
        var pointer = DecodeFragment(text, path);
        if (pointer.Length != 0 && pointer[0] != '/')
        {
            throw Diagnostics.Error("invalid_json_pointer", path, "An include fragment must be an RFC6901 pointer, beginning with '/'.");
        }
        for (var index = 0; index < pointer.Length; index++)
        {
            if (pointer[index] == '~' && (++index >= pointer.Length || pointer[index] is not ('0' or '1')))
            {
                throw Diagnostics.Error("invalid_json_pointer", path, "An include pointer contains an invalid tilde escape.");
            }
        }
        return pointer;
    }

    private static string DecodeFragment(string text, string path)
    {
        var input = Encoding.UTF8.GetBytes(text);
        var bytes = new byte[input.Length];
        var count = 0;
        for (var index = 0; index < input.Length; index++)
        {
            if (input[index] == '%')
            {
                if (index + 2 >= input.Length || Hex(input[index + 1]) < 0 || Hex(input[index + 2]) < 0)
                {
                    throw Diagnostics.Error("invalid_json_pointer", path, "Invalid percent escape in an include fragment.");
                }

                bytes[count++] = (byte)(Hex(input[index + 1]) * 16 + Hex(input[index + 2]));
                index += 2;
            }
            else
            {
                bytes[count++] = input[index];
            }
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes, 0, count);
        }
        catch (DecoderFallbackException exception)
        {
            throw new RegistryException(new("invalid_json_pointer", path, "An include fragment contains invalid UTF-8."), exception);
        }
    }

    private static int Hex(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        _ => -1
    };
}
