// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http.Headers;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XRegistry.Http;
using XRegistry.Models;

namespace XRegistry.Publication;

/// <summary>A parsed publication manifest that retains its original JSON bytes.</summary>
public sealed class PublicationManifest
{
    private readonly byte[] _exactBytes;
    private readonly Dictionary<string, PublicationDocument> _documentsByIdentity;

    private PublicationManifest(byte[] exactBytes, string scope, string capture, string completeness,
        PublicationByteDescriptor registry, PublicationByteDescriptor? parent,
        IReadOnlyList<PublicationDocument> documents, Dictionary<string, PublicationDocument> documentsByIdentity,
        IReadOnlyDictionary<string, PublicationByteDescriptor> extensions,
        IReadOnlyList<string> requiredExtensions)
    {
        _exactBytes = exactBytes;
        Scope = scope;
        Capture = capture;
        Completeness = completeness;
        Registry = registry;
        Parent = parent;
        Documents = documents;
        _documentsByIdentity = documentsByIdentity;
        Extensions = extensions;
        RequiredExtensions = requiredExtensions;
        SnapshotId = Convert.ToHexString(SHA256.HashData(exactBytes)).ToLowerInvariant();
    }

    /// <summary>Gets the immutable publication scope without URI normalization.</summary>
    public string Scope { get; }

    /// <summary>Gets the source capture method declared by the manifest.</summary>
    public string Capture { get; }

    /// <summary>Gets the declared completeness level.</summary>
    public string Completeness { get; }

    /// <summary>Gets the captured Registry JSON descriptor.</summary>
    public PublicationByteDescriptor Registry { get; }

    /// <summary>Gets the optional preparation predecessor descriptor.</summary>
    public PublicationByteDescriptor? Parent { get; }

    /// <summary>Gets the exact document associations in manifest order.</summary>
    public IReadOnlyList<PublicationDocument> Documents { get; }

    /// <summary>Gets extension descriptors keyed by their original URI strings.</summary>
    public IReadOnlyDictionary<string, PublicationByteDescriptor> Extensions { get; }

    /// <summary>Gets the required extension URIs in manifest order.</summary>
    public IReadOnlyList<string> RequiredExtensions { get; }

    /// <summary>Gets the lower-case SHA-256 hex identifier of the exact manifest bytes.</summary>
    public string SnapshotId { get; }

    /// <summary>Returns an independently owned copy of the exact source JSON.</summary>
    public byte[] GetExactBytes() => (byte[])_exactBytes.Clone();

    /// <summary>Checks that a selected descriptor names this manifest's immutable Snapshot Resource.</summary>
    public void ValidateSnapshotDescriptor(PublicationByteDescriptor descriptor)
    {
        PublicationIntegrity.VerifySize(_exactBytes.Length, descriptor);
        PublicationIntegrity.VerifyDigestText(SnapshotId, descriptor);
        ValidateSnapshotReference(descriptor, SnapshotId, "");
    }

    internal static void ValidateSnapshotReference(PublicationByteDescriptor descriptor, string snapshotId, string errorPath)
    {
        var path = RegistryPath.Parse(descriptor.Reference.Version);
        if (path.Kind != RegistryPathKind.Version || path.HasView ||
            !string.Equals(path.ResourceType, "snapshots", StringComparison.Ordinal) ||
            !string.Equals(path.ResourceId!.Value, snapshotId, StringComparison.Ordinal) ||
            !string.Equals(path.VersionId!.Value, "manifest", StringComparison.Ordinal))
        {
            throw PublicationJson.Error("snapshot_identity_mismatch", errorPath,
                "The manifest descriptor must select its digest-named snapshot's manifest Version.");
        }
    }

    /// <summary>Creates a structurally validated publication manifest from explicit descriptors.</summary>
    /// <remarks>The caller must validate the captured graph and retain the referenced exact bytes before publishing.</remarks>
    public static PublicationManifest Create(string scope, string capture, string completeness,
        PublicationByteDescriptor registry, IReadOnlyList<PublicationDocument> documents,
        PublicationByteDescriptor? parent = null,
        IReadOnlyDictionary<string, PublicationByteDescriptor>? extensions = null,
        IReadOnlyList<string>? requiredExtensions = null, RegistryJsonLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(completeness);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(documents);
        var value = RegistryJson.WriteBounded(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", "xregistry-publication/1");
            writer.WriteString("scope", scope);
            writer.WriteString("capture", capture);
            writer.WriteString("completeness", completeness);
            writer.WritePropertyName("registry");
            PublicationJson.WriteDescriptor(writer, registry);
            writer.WriteStartArray("documents");
            foreach (var document in documents)
            {
                ArgumentNullException.ThrowIfNull(document);
                writer.WriteStartObject();
                writer.WriteString("viewVersion", document.ViewVersion);
                writer.WriteString("originRegistry", document.OriginRegistry);
                writer.WriteString("originVersion", document.OriginVersion);
                writer.WriteString("base", document.Base);
                writer.WritePropertyName("content");
                PublicationJson.WriteDescriptor(writer, document.Content);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            if (parent is not null)
            {
                writer.WritePropertyName("parent");
                PublicationJson.WriteDescriptor(writer, parent);
            }
            if (extensions is { Count: > 0 })
            {
                writer.WriteStartObject("extensions");
                foreach (var extension in extensions.OrderBy(static item => item.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(extension.Key);
                    PublicationJson.WriteDescriptor(writer, extension.Value);
                }
                writer.WriteEndObject();
            }
            if (requiredExtensions is { Count: > 0 })
            {
                writer.WriteStartArray("requiredExtensions");
                foreach (var extension in requiredExtensions) { writer.WriteStringValue(extension); }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }, limits);
        return ParseOwned(value.WrittenSpan.ToArray(), limits);
    }

    /// <summary>Parses and validates the manifest's structural contract.</summary>
    /// <exception cref="PublicationException">The JSON is not a supported publication manifest.</exception>
    /// <exception cref="RegistryException">The input JSON is malformed or exceeds its configured limits.</exception>
    public static PublicationManifest Parse(ReadOnlySpan<byte> exactJson, RegistryJsonLimits? limits = null)
    {
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        if (exactJson.Length > limits.MaxBytes)
        {
            throw Diagnostics.Error("byte_limit", "", "The JSON exceeds its encoded byte budget.");
        }
        return ParseOwned(exactJson.ToArray(), limits);
    }

    // The caller transfers an array that is not exposed or modified after parsing.
    internal static PublicationManifest ParseOwned(byte[] exactBytes, RegistryJsonLimits? limits)
    {
        using var document = RegistryJson.ParseDocument(exactBytes, limits);
        var root = document.RootElement;
        PublicationJson.RequireObject(root, "");
        PublicationJson.RequireOnly(root, "", "format", "scope", "capture", "completeness",
            "registry", "documents", "parent", "extensions", "requiredExtensions");
        PublicationJson.RequireString(root, "format", "", "xregistry-publication/1");

        var scope = PublicationJson.RequireUri(root, "scope", "");
        var capture = PublicationJson.RequireOneOf(root, "capture", "", "assembled", "source-snapshot", "live-observation");
        var completeness = PublicationJson.RequireOneOf(root, "completeness", "", "linked", "offline-complete");
        var registry = PublicationByteDescriptor.Parse(PublicationJson.RequireProperty(root, "registry", ""), limits);
        var parent = root.TryGetProperty("parent", out var parentValue) ? PublicationByteDescriptor.Parse(parentValue, limits) : null;
        var (documents, documentsByIdentity) = ParseDocuments(root, limits);
        var extensions = ParseExtensions(root, limits);
        var requiredExtensions = ParseRequiredExtensions(root);
        foreach (var requiredExtension in requiredExtensions)
        {
            if (!extensions.ContainsKey(requiredExtension))
            {
                throw PublicationJson.Error("missing_required_extension", "/requiredExtensions",
                    "Every required extension must have a descriptor in extensions.");
            }
        }

        if (string.Equals(capture, "source-snapshot", StringComparison.Ordinal) && requiredExtensions.Length == 0)
        {
            throw PublicationJson.Error("missing_capture_provenance", "/requiredExtensions",
                "Source-snapshot capture requires a mandatory provenance extension.");
        }

        return new PublicationManifest(exactBytes, scope, capture, completeness, registry, parent,
            Array.AsReadOnly(documents), documentsByIdentity, new ReadOnlyDictionary<string, PublicationByteDescriptor>(extensions),
            Array.AsReadOnly(requiredExtensions));
    }

    internal PublicationDocument? FindDocument(string viewVersion) =>
        _documentsByIdentity.GetValueOrDefault(PublicationJson.GetVersionIdentity(viewVersion));

    private static (PublicationDocument[] Ordered, Dictionary<string, PublicationDocument> ByIdentity) ParseDocuments(
        JsonElement root, RegistryJsonLimits? limits)
    {
        var array = PublicationJson.RequireArray(PublicationJson.RequireProperty(root, "documents", ""), "/documents");
        var documents = new PublicationDocument[array.GetArrayLength()];
        var byIdentity = new Dictionary<string, PublicationDocument>(documents.Length, StringComparer.Ordinal);
        var viewVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            var path = $"/documents/{index}";
            PublicationJson.RequireObject(item, path);
            PublicationJson.RequireOnly(item, path, "viewVersion", "originRegistry", "originVersion", "base", "content");
            var viewVersion = PublicationJson.RequireVersion(PublicationJson.RequireString(item, "viewVersion", path), path + "/viewVersion");
            var identity = PublicationJson.GetVersionIdentity(viewVersion);
            if (!viewVersions.Add(identity))
            {
                throw PublicationJson.Error("duplicate_view_version", path + "/viewVersion",
                    "A captured Version XID may appear only once.");
            }

            var originRegistry = PublicationJson.RequireUri(item, "originRegistry", path);
            var originVersion = PublicationJson.RequireVersion(PublicationJson.RequireString(item, "originVersion", path), path + "/originVersion");
            var baseUri = PublicationJson.RequireUri(item, "base", path);
            var content = PublicationByteDescriptor.Parse(PublicationJson.RequireProperty(item, "content", path), limits);
            var document = new PublicationDocument(viewVersion, originRegistry, originVersion, baseUri, content);
            documents[index++] = document;
            byIdentity.Add(identity, document);
        }

        return (documents, byIdentity);
    }

    private static Dictionary<string, PublicationByteDescriptor> ParseExtensions(JsonElement root, RegistryJsonLimits? limits)
    {
        var result = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal);
        if (!root.TryGetProperty("extensions", out var extensions))
        {
            return result;
        }

        PublicationJson.RequireObject(extensions, "/extensions");
        foreach (var property in extensions.EnumerateObject())
        {
            PublicationJson.RequireAbsoluteUri(property.Name, "/extensions");
            result.Add(property.Name, PublicationByteDescriptor.Parse(property.Value, limits));
        }

        return result;
    }

    private static string[] ParseRequiredExtensions(JsonElement root)
    {
        if (!root.TryGetProperty("requiredExtensions", out var required))
        {
            return [];
        }

        var array = PublicationJson.RequireArray(required, "/requiredExtensions");
        var result = new string[array.GetArrayLength()];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var value in array.EnumerateArray())
        {
            var path = $"/requiredExtensions/{index}";
            var uri = PublicationJson.RequireAbsoluteUri(value, path);
            if (!seen.Add(uri))
            {
                throw PublicationJson.Error("duplicate_required_extension", path, "A required extension URI may appear only once.");
            }

            result[index++] = uri;
        }

        return result;
    }

}

/// <summary>A Registry binding and exact endpoint spelling used by a publication reference.</summary>
public sealed record PublicationRegistryAccess(string Binding, string Endpoint,
    IReadOnlyDictionary<string, string> Parameters);

/// <summary>An exact Registry Version reference.</summary>
public sealed record PublicationVersionReference(PublicationRegistryAccess Registry, string Version)
{
    /// <summary>Checks the exact Version XID against the effective model of its selected storage Registry.</summary>
    /// <remarks>This does not prove that the instance exists, authorize access or select a default Version.</remarks>
    public void ValidateAgainstModel(RegistryModel model) =>
        ValidateDocumentType(PublicationJson.ParseVersion(Version, "/reference/version"), model);

    internal static void ValidateDocumentType(RegistryPath path, RegistryModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!model.Groups.TryGetValue(path.GroupType!, out var group) ||
            !group.Resources.TryGetValue(path.ResourceType!, out var resource) || !resource.HasDocument)
        {
            throw PublicationJson.Error("invalid_version_xid", "/reference/version",
                "The selected Registry model does not declare a document-bearing Resource at this Version XID.");
        }
    }
}

/// <summary>A Version reference paired with the expected digest and encoded byte length.</summary>
public sealed record PublicationByteDescriptor(PublicationVersionReference Reference, string Digest, BigInteger Size)
{
    /// <summary>Parses a byte descriptor from a manifest value.</summary>
    public static PublicationByteDescriptor Parse(JsonElement element, RegistryJsonLimits? limits = null)
    {
        PublicationJson.RequireObject(element, "");
        PublicationJson.RequireOnly(element, "", "reference", "digest", "size");
        var reference = ParseVersionReference(PublicationJson.RequireProperty(element, "reference", ""));
        var digest = PublicationJson.RequireNonEmptyString(element, "digest", "");
        if (!PublicationJson.IsSha256Digest(digest))
        {
            throw PublicationJson.Error("invalid_digest", "/digest", "A lower-case sha256 digest with 64 hexadecimal digits is required.");
        }

        var size = PublicationJson.RequireNonNegativeInteger(
            PublicationJson.RequireProperty(element, "size", ""), "/size", limits, "invalid_size");

        return new PublicationByteDescriptor(reference, digest, size);
    }

    internal static PublicationVersionReference ParseVersionReference(JsonElement element)
    {
        PublicationJson.RequireObject(element, "/reference");
        PublicationJson.RequireOnly(element, "/reference", "registry", "version");
        var registry = ParseRegistryAccess(PublicationJson.RequireProperty(element, "registry", "/reference"),
            requirePinned: true);
        var version = PublicationJson.RequireVersion(PublicationJson.RequireString(element, "version", "/reference"), "/reference/version");
        return new PublicationVersionReference(registry, version);
    }

    internal static PublicationRegistryAccess ParseRegistryAccess(JsonElement element, bool requirePinned = false)
    {
        PublicationJson.RequireObject(element, "/reference/registry");
        PublicationJson.RequireOnly(element, "/reference/registry", "binding", "endpoint", "parameters");
        var binding = PublicationJson.RequireNonEmptyString(element, "binding", "/reference/registry");
        var endpoint = PublicationJson.RequireCredentialFreeEndpoint(
            PublicationJson.RequireProperty(element, "endpoint", "/reference/registry"),
            "/reference/registry/endpoint");
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.TryGetProperty("parameters", out var values))
        {
            PublicationJson.RequireObject(values, "/reference/registry/parameters");
            foreach (var property in values.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    throw PublicationJson.Error("invalid_parameter", "/reference/registry/parameters/" + property.Name,
                        "Binding parameters must be strings.");
                }

                parameters.Add(property.Name, property.Value.GetString()!);
            }
        }

        var access = new PublicationRegistryAccess(binding, endpoint,
            new ReadOnlyDictionary<string, string>(parameters));
        if (requirePinned) { PublicationJson.RequirePinnedAccess(access); }
        PublicationJson.RequireSelectedBindingSyntax(access);
        return access;
    }
}

/// <summary>Checks exact byte length and SHA-256 against a publication descriptor.</summary>
public static class PublicationIntegrity
{
    internal static void VerifyDocumentReference(JsonElement retained, JsonElement projected, string singular)
    {
        var field = singular + "url";
        var hasRetained = retained.TryGetProperty(field, out var expected);
        var hasProjected = projected.TryGetProperty(field, out var actual);
        if (hasRetained != hasProjected || hasRetained &&
            (expected.ValueKind != JsonValueKind.String || actual.ValueKind != JsonValueKind.String ||
             expected.GetString() is not { Length: > 0 } reference ||
             !IsDocumentReference(reference, requireAbsolute: false) ||
             !string.Equals(reference, actual.GetString(), StringComparison.Ordinal)))
        {
            throw PublicationJson.Error("document_reference_mismatch", "",
                "The projected Document URL does not match the retained Version.");
        }
    }

    internal static bool IsDocumentReference(string reference, bool requireAbsolute) =>
        UriSyntax.IsReference(reference, out var absolute) && (!requireAbsolute || absolute) &&
        !DocumentUriReference.HasAuthoredUserInfo(reference);

    internal static MediaTypeHeaderValue? ReadDeclaredMediaType(JsonElement retained)
    {
        if (retained.ValueKind == JsonValueKind.Undefined) { return null; }
        if (retained.ValueKind != JsonValueKind.String ||
            !RegistryHeaderMetadata.TryParseConcreteMediaType(retained.GetString(), out var parsed))
        {
            throw PublicationJson.Error("invalid_media_type", "", "The retained Version has an invalid Document media type.");
        }
        return parsed;
    }

    internal static void VerifyMediaType(JsonElement retained, string? observed)
    {
        var expected = ReadDeclaredMediaType(retained);
        if (expected is null) { return; }
        if (!RegistryHeaderMetadata.TryParseConcreteMediaType(observed, out var actual) ||
            !string.Equals(expected.MediaType, actual.MediaType, StringComparison.OrdinalIgnoreCase) ||
            expected.Parameters.Count != actual.Parameters.Count)
        {
            throw PublicationJson.Error("media_type_mismatch", "", "The projected Document media type differs from the retained Version.");
        }
        var parameters = ReadParameters(expected);
        var observedParameters = ReadParameters(actual);
        if (parameters.Any(pair => !observedParameters.TryGetValue(pair.Key, out var value) ||
                !string.Equals(pair.Value, value, pair.Key.Equals("charset", StringComparison.OrdinalIgnoreCase)
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
        {
            throw PublicationJson.Error("media_type_mismatch", "", "The projected Document media type differs from the retained Version.");
        }

        static Dictionary<string, string> ReadParameters(MediaTypeHeaderValue mediaType)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in mediaType.Parameters)
            {
                values.Add(parameter.Name, Unquote(parameter.Value!));
            }
            return values;
        }

        static string Unquote(string value)
        {
            if (value.Length < 2 || value[0] != '"') { return value; }
            var result = new StringBuilder(value.Length - 2);
            for (var index = 1; index < value.Length - 1; index++)
            {
                if (value[index] == '\\') { index++; }
                result.Append(value[index]);
            }
            return result.ToString();
        }
    }

    internal static void VerifyCanonicalBase64(string text, PublicationByteDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ScalarValues.IsCanonicalBase64(text, out var length))
        {
            throw PublicationJson.Error("invalid_inline_document", "", "An inlined Document must use canonical Base64.");
        }
        if (length != descriptor.Size)
        {
            throw PublicationJson.Error("size_mismatch", "", "The retrieved bytes do not match the descriptor size.");
        }
        const int chunkChars = 4096;
        Span<byte> decoded = stackalloc byte[chunkChars / 4 * 3];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(remaining.Length, chunkChars);
            if (!Convert.TryFromBase64Chars(remaining[..count], decoded, out var written))
            {
                throw PublicationJson.Error("invalid_inline_document", "", "An inlined Document must use canonical Base64.");
            }
            hash.AppendData(decoded[..written]);
            remaining = remaining[count..];
        }
        token.ThrowIfCancellationRequested();
        VerifyDigest(hash.GetHashAndReset(), descriptor);
    }

    internal static void VerifyUtf8Text(string text, PublicationByteDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const int chunkChars = 1024;
        Span<byte> bytes = stackalloc byte[chunkChars * 3];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var remaining = text.AsSpan();
        long length = 0;
        while (!remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(remaining.Length, chunkChars);
            if (count < remaining.Length && char.IsHighSurrogate(remaining[count - 1])) { count--; }
            var written = Encoding.UTF8.GetBytes(remaining[..count], bytes);
            length += written;
            if (length > descriptor.Size)
            {
                throw PublicationJson.Error("size_mismatch", "", "The retrieved bytes do not match the descriptor size.");
            }
            hash.AppendData(bytes[..written]);
            remaining = remaining[count..];
        }
        token.ThrowIfCancellationRequested();
        if (length != descriptor.Size)
        {
            throw PublicationJson.Error("size_mismatch", "", "The retrieved bytes do not match the descriptor size.");
        }
        VerifyDigest(hash.GetHashAndReset(), descriptor);
    }

    /// <summary>Rejects bytes whose exact length or digest differs from the descriptor.</summary>
    public static void Verify(ReadOnlySpan<byte> bytes, PublicationByteDescriptor descriptor)
    {
        VerifySize(bytes.Length, descriptor);
        VerifyDigest(SHA256.HashData(bytes), descriptor);
    }

    internal static void VerifySize(int length, PublicationByteDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Size != length)
        {
            throw PublicationJson.Error("size_mismatch", "", "The retrieved bytes do not match the descriptor size.");
        }
    }

    internal static void VerifyDigest(ReadOnlySpan<byte> hash, PublicationByteDescriptor descriptor) =>
        VerifyDigestText(Convert.ToHexString(hash).ToLowerInvariant(), descriptor);

    private const string Sha256Prefix = "sha256:";

    internal static void VerifyDigestText(string sha256Hex, PublicationByteDescriptor descriptor)
    {
        if (descriptor.Digest is not { } digest || !digest.StartsWith(Sha256Prefix, StringComparison.Ordinal) ||
            !digest.AsSpan(Sha256Prefix.Length).SequenceEqual(sha256Hex))
        {
            throw PublicationJson.Error("digest_mismatch", "", "The retrieved bytes do not match the descriptor digest.");
        }
    }
}

/// <summary>A captured document Version and its original source identity and base URI.</summary>
public sealed record PublicationDocument(string ViewVersion, string OriginRegistry,
    string OriginVersion, string Base, PublicationByteDescriptor Content);

/// <summary>A structural or semantic error in a publication value.</summary>
public sealed class PublicationException : FormatException
{
    /// <summary>Creates a publication failure with a stable code and JSON pointer.</summary>
    public PublicationException(string code, string path, string message)
        : base(message)
    {
        Code = code;
        Path = path;
    }

    /// <summary>Gets the stable machine-readable error code.</summary>
    public string Code { get; }

    /// <summary>Gets the JSON pointer to the invalid value.</summary>
    public string Path { get; }
}

internal static class PublicationJson
{
    internal static bool HasSameMetaSelectionFields(JsonElement retained, JsonElement projected) =>
        retained.TryGetProperty("defaultversionid", out _) == projected.TryGetProperty("defaultversionid", out _) &&
        retained.TryGetProperty("xref", out _) == projected.TryGetProperty("xref", out _);

    internal static bool HasValidExportDefaultVersion(JsonElement resource) =>
        !resource.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object ||
        !meta.TryGetProperty("defaultversionid", out var selected) ||
        selected.ValueKind == JsonValueKind.String && selected.GetString() is { } id &&
        resource.TryGetProperty("versions", out var versions) && versions.ValueKind == JsonValueKind.Object &&
        versions.TryGetProperty(id, out var version) && version.ValueKind == JsonValueKind.Object;

    internal static bool Equal(JsonElement left, JsonElement right, RegistryJsonLimits? limits,
        CancellationToken cancellationToken, Action<long>? chargeWork = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        chargeWork?.Invoke(1);
        if (left.ValueKind != right.ValueKind) { return false; }
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var member in right.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = member.Name;
                    chargeWork?.Invoke(1L + name.Length);
                    members.Add(name, member.Value);
                }
                foreach (var member in left.EnumerateObject())
                {
                    var name = member.Name;
                    chargeWork?.Invoke(1L + name.Length);
                    if (!members.Remove(name, out var value) || !Equal(member.Value, value, limits, cancellationToken, chargeWork))
                    {
                        return false;
                    }
                }
                return members.Count == 0;
            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength()) { return false; }
                var items = right.EnumerateArray();
                foreach (var item in left.EnumerateArray())
                {
                    items.MoveNext();
                    if (!Equal(item, items.Current, limits, cancellationToken, chargeWork)) { return false; }
                }
                return true;
            case JsonValueKind.Number:
                var leftNumber = RegistryNumber.FromElement(left, limits);
                var rightNumber = RegistryNumber.FromElement(right, limits);
                chargeWork?.Invoke((long)leftNumber.RawText.Length + rightNumber.RawText.Length);
                return leftNumber.Equals(rightNumber);
            case JsonValueKind.String:
                var leftText = left.GetString()!;
                var rightText = right.GetString()!;
                chargeWork?.Invoke((long)leftText.Length + rightText.Length);
                return leftText == rightText;
            default:
                return true;
        }
    }

    internal static void WriteDescriptor(Utf8JsonWriter writer, PublicationByteDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(descriptor.Reference);
        ArgumentNullException.ThrowIfNull(descriptor.Reference.Registry);
        ArgumentNullException.ThrowIfNull(descriptor.Reference.Registry.Parameters);
        writer.WriteStartObject();
        writer.WritePropertyName("reference");
        writer.WriteStartObject();
        writer.WritePropertyName("registry");
        WriteRegistry(writer, descriptor.Reference.Registry);
        writer.WriteString("version", descriptor.Reference.Version);
        writer.WriteEndObject();
        writer.WriteString("digest", descriptor.Digest);
        writer.WritePropertyName("size");
        writer.WriteRawValue(descriptor.Size.ToString(CultureInfo.InvariantCulture));
        writer.WriteEndObject();
    }

    internal static void WriteRegistry(Utf8JsonWriter writer, PublicationRegistryAccess registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(registry.Parameters);
        writer.WriteStartObject();
        writer.WriteString("binding", registry.Binding);
        writer.WriteString("endpoint", registry.Endpoint);
        if (registry.Parameters.Count != 0)
        {
            writer.WriteStartObject("parameters");
            foreach (var parameter in registry.Parameters.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteString(parameter.Key, parameter.Value);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    internal static void RequireSelectedBindingSyntax(PublicationRegistryAccess registry)
    {
        foreach (var name in registry.Parameters.Keys)
        {
            if (!CatalogBindingSyntax.IsParameterSupported(registry.Binding, name))
            {
                throw Error("unsupported_operation", "/reference/registry/parameters/" + Escape(name),
                    "The selected built-in binding does not support this parameter.");
            }
        }
        if (registry.Binding == "opcua")
        {
            if (!Uri.TryCreate(registry.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Host.Length == 0 || registry.Endpoint.Contains('?', StringComparison.Ordinal) ||
                registry.Endpoint.Contains('#', StringComparison.Ordinal))
            {
                throw Error("invalid_binding", "/reference/registry/endpoint",
                    "The OPC UA binding requires a native endpoint URL without query or fragment.");
            }

            if (!registry.Parameters.TryGetValue("registryroot", out var root) ||
                !CatalogBindingSyntax.IsPortableNodeId(root))
            {
                throw Error("invalid_binding", "/reference/registry/parameters/registryroot",
                    "The OPC UA binding requires a portable Registry-root NodeId.");
            }

            foreach (var name in new[] { "applicationuri", "transportprofileuri" })
            {
                if (registry.Parameters.TryGetValue(name, out var value) &&
                    (!UriSyntax.IsReference(value, out var absolute) || !absolute || HasAuthoredUserInformation(value)))
                {
                    throw Error("invalid_binding", "/reference/registry/parameters/" + name,
                        "The OPC UA binding parameter must be a credential-free absolute URI.");
                }
            }
        }

        if (registry.Binding is not ("http" or "git" or "oci" or "file" or "mqtt"))
        {
            return;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("binding", registry.Binding);
            writer.WriteString("endpoint", registry.Endpoint);
            writer.WriteStartObject("parameters");
            foreach (var parameter in registry.Parameters)
            {
                writer.WriteString(parameter.Key, parameter.Value);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        using var advertisement = JsonDocument.Parse(buffer.ToArray());
        try
        {
            RegistryDomainRules.ValidateCatalogAdvertisement(advertisement.RootElement);
        }
        catch (RegistryException exception)
        {
            throw Error("invalid_binding", "/reference/registry" + exception.Diagnostic.Path,
                exception.Diagnostic.Message);
        }
    }

    internal static void RequireObject(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw Error("expected_object", path, "A JSON object is required.");
        }
    }

    internal static JsonElement RequireArray(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Error("expected_array", path, "A JSON array is required.");
        }

        return value;
    }

    internal static JsonElement RequireProperty(JsonElement value, string name, string path)
    {
        if (!value.TryGetProperty(name, out var property))
        {
            throw Error("missing_property", path + "/" + Escape(name), "A required property is missing.");
        }

        return property;
    }

    internal static string RequireNonEmptyString(JsonElement value, string name, string path)
    {
        var property = RequireProperty(value, name, path);
        if (property.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw Error("invalid_string", path + "/" + Escape(name), "A non-empty string is required.");
        }

        return property.GetString()!;
    }

    internal static string RequireOneOf(JsonElement value, string name, string path, params string[] choices)
    {
        var text = RequireNonEmptyString(value, name, path);
        if (!choices.Contains(text, StringComparer.Ordinal))
        {
            throw Error("invalid_value", path + "/" + Escape(name), "The value is not supported.");
        }

        return text;
    }

    internal static string RequireChannelResource(string value, string path)
    {
        RegistryPath parsed;
        try
        {
            parsed = RegistryPath.Parse(value);
        }
        catch (RegistryException)
        {
            throw Error("invalid_resource_xid", path, "A root-relative Resource XID is required.");
        }
        if (parsed.Kind != RegistryPathKind.Resource || parsed.HasView)
        {
            throw Error("invalid_resource_xid", path, "A root-relative Resource XID is required.");
        }
        if (parsed.ResourceType != "channels")
        {
            throw Error("invalid_channel_resource", path, "A publication channel Resource XID is required.");
        }
        return value;
    }

    internal static string RequireString(JsonElement value, string name, string path, string? exact = null)
    {
        var property = RequireProperty(value, name, path);
        if (property.ValueKind != JsonValueKind.String || property.GetString() is not { } text)
        {
            throw Error("invalid_string", path + "/" + Escape(name), "A string is required.");
        }
        if (exact is not null && text != exact)
        {
            throw Error(name == "format" && text.StartsWith(exact[..(exact.LastIndexOf('/') + 1)], StringComparison.Ordinal)
                ? "unsupported_version" : "invalid_string", path + "/" + Escape(name), $"The value must be '{exact}'.");
        }

        return text;
    }

    internal static string RequireUri(JsonElement value, string name, string path) =>
        RequireAbsoluteUri(RequireString(value, name, path), path + "/" + Escape(name));

    internal static string RequireAbsoluteUri(string value, string path)
    {
        if (!UriSyntax.IsReference(value, out var absolute) || !absolute)
        {
            throw Error("invalid_uri", path, "An absolute URI is required.");
        }

        return value;
    }

    internal static string RequireCredentialFreeEndpoint(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } endpoint)
        {
            throw Error("invalid_uri", path, "An absolute endpoint URI is required.");
        }
        return RequireCredentialFreeEndpoint(endpoint, path);
    }

    internal static string RequireCredentialFreeEndpoint(string endpoint, string path)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString())
        {
            throw Error("invalid_uri", path, "An absolute endpoint URI is required.");
        }

        if (uri.UserInfo.Length != 0 || HasAuthoredUserInformation(endpoint))
        {
            throw Error("credentialed_endpoint", path, "A credential-free absolute endpoint URI is required.");
        }

        return endpoint;
    }

    private static bool HasAuthoredUserInformation(string value)
    {
        var authority = value.AsSpan(value.IndexOf(':', StringComparison.Ordinal) + 1);
        if (!authority.StartsWith("//", StringComparison.Ordinal)) { return false; }
        authority = authority[2..];
        var end = authority.IndexOfAny('/', '?', '#');
        return (end < 0 ? authority : authority[..end]).Contains('@');
    }

    internal static void RequirePinnedAccess(PublicationRegistryAccess access)
    {
        const string path = "/reference/registry/parameters/";
        if (string.Equals(access.Binding, "git", StringComparison.Ordinal))
        {
            if (!access.Parameters.TryGetValue("revision", out var revision) ||
                revision.Length is not (40 or 64) || !revision.All(char.IsAsciiHexDigit))
            {
                throw Error("unpinned_reference", path + "revision",
                    "A publication Git reference requires a complete commit object ID, not a branch or tag.");
            }
        }
        else if (string.Equals(access.Binding, "oci", StringComparison.Ordinal) ||
            string.Equals(access.Binding, "file", StringComparison.Ordinal) &&
            access.Parameters.TryGetValue("layout", out var layout) &&
            string.Equals(layout, "oci-layout", StringComparison.Ordinal))
        {
            if (!access.Parameters.TryGetValue("reference", out var reference) || !IsSha256Digest(reference))
            {
                throw Error("unpinned_reference", path + "reference",
                    "A publication OCI reference requires a lowercase SHA-256 digest, not a tag.");
            }
        }
    }

    internal static string RequireAbsoluteUri(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text)
        {
            throw Error("invalid_uri", path, "An absolute URI string is required.");
        }

        return RequireAbsoluteUri(text, path);
    }

    internal static string GetVersionIdentity(string version)
    {
        var path = RegistryPath.Parse(version);
        if (path.Kind != RegistryPathKind.Version || path.HasView)
        {
            throw Error("invalid_version_xid", "", "A root-relative Version XID is required.");
        }

        return IdentityPart(path.GroupType!, fold: true) +
            IdentityPart(path.GroupId!.Value, fold: false) +
            IdentityPart(path.ResourceType!, fold: true) +
            IdentityPart(path.ResourceId!.Value, fold: false) +
            IdentityPart(path.VersionId!.Value, fold: false);
    }

    internal static string GetResourceIdentity(string resource)
    {
        var path = RegistryPath.Parse(resource);
        if (path.Kind != RegistryPathKind.Resource || path.HasView)
        {
            throw Error("invalid_resource_xid", "", "A root-relative Resource XID is required.");
        }

        return IdentityPart(path.GroupType!, fold: true) +
            IdentityPart(path.GroupId!.Value, fold: false) +
            IdentityPart(path.ResourceType!, fold: true) +
            IdentityPart(path.ResourceId!.Value, fold: false);
    }

    internal static BigInteger RequireNonNegativeInteger(JsonElement value, string path,
        RegistryJsonLimits? limits = null, string code = "invalid_integer")
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            var number = RegistryNumber.FromElement(value, limits);
            if (number.IsInteger && number.Significand.Sign >= 0)
            {
                return number.ToBigInteger();
            }
        }

        throw Error(code, path, "A non-negative integer is required.");
    }

    internal static string RequireVersion(string value, string path)
    {
        _ = ParseVersion(value, path);
        return value;
    }

    internal static RegistryPath ParseVersion(string value, string path)
    {
        try
        {
            var parsed = RegistryPath.Parse(value);
            if (parsed.Kind == RegistryPathKind.Version && !parsed.HasView)
            {
                return parsed;
            }
        }
        catch (RegistryException)
        {
        }

        throw Error("invalid_version_xid", path, "A root-relative Version XID is required.");
    }

    internal static bool IsSha256Digest(string digest) =>
        digest.Length == 71 && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
        digest.AsSpan(7).IndexOfAnyExcept("0123456789abcdef".AsSpan()) < 0;

    internal static void RequireOnly(JsonElement value, string path, params string[] allowed)
    {
        var allowedNames = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!allowedNames.Contains(property.Name))
            {
                throw Error("unknown_property", path + "/" + Escape(property.Name), "The property is not supported here.");
            }
        }
    }

    internal static PublicationException Error(string code, string path, string message) => new(code, path, message);

    private static string Escape(string value) =>
        value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string IdentityPart(string value, bool fold)
    {
        var normalized = fold ? value.ToUpperInvariant() : value;
        return normalized.Length.ToString(CultureInfo.InvariantCulture) + ":" + normalized + "|";
    }
}
