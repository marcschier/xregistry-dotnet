// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XRegistry.Models;

/// <summary>The selected WoT event payload schema location.</summary>
/// <param name="Url">The exact authored schema URI, without normalization.</param>
/// <param name="EntryName">The Descriptor entry name, or null when the event supplies dataschema.</param>
public sealed record DescriptorWotPayloadSchema(string Url, string? EntryName);

/// <summary>A WoT payload-contract type selected from a revision history.</summary>
/// <param name="Type">The exact event type, including its revision suffix.</param>
/// <param name="Revision">The positive revision assigned within the type family.</param>
/// <param name="IsNew">Whether the fingerprint must be appended to the retained history before publishing.</param>
public readonly record struct DescriptorWotTypeAssignment(string Type, int Revision, bool IsNew);

public static partial class RegistryDomainRules
{
    private static readonly SearchValues<char> s_contractFingerprintDigits = SearchValues.Create("0123456789abcdef");
    private static readonly UTF8Encoding s_contractUtf8 = new(false, true);

    /// <summary>Fingerprints one declared WoT CloudEvents payload contract.</summary>
    /// <remarks>
    /// Supply a JSON object describing the envelope and members, including their types, optionality, and
    /// meaning. Do not include an event's actual values, Thing Description Version, or retrieval URLs
    /// that do not change the contract. The fingerprint compares declared JSON values, not schema
    /// equivalence: object order and numeric spelling do not matter, while array order does.
    /// </remarks>
    public static string FingerprintDescriptorWotPayloadContract(RegistryJson contract,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        cancellationToken.ThrowIfCancellationRequested();
        if (contract.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("A WoT payload contract declaration must be a JSON object.", "/contract");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("xregistry-wot-contract/1\0"u8);
        AppendValue(contract.RootElement);
        cancellationToken.ThrowIfCancellationRequested();
        return "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

        void AppendValue(JsonElement value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    hash.AppendData("{"u8);
                    foreach (var member in value.EnumerateObject().OrderBy(static member => member.Name, StringComparer.Ordinal))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        hash.AppendData("k"u8);
                        AppendString(member.Name);
                        AppendValue(member.Value);
                    }
                    hash.AppendData("}"u8);
                    break;
                case JsonValueKind.Array:
                    hash.AppendData("["u8);
                    foreach (var item in value.EnumerateArray()) { AppendValue(item); }
                    hash.AppendData("]"u8);
                    break;
                case JsonValueKind.String:
                    hash.AppendData("s"u8);
                    AppendString(value.GetString()!);
                    break;
                case JsonValueKind.Number:
                    hash.AppendData("n"u8);
                    AppendString(RegistryNumber.FromElement(value).ToString());
                    break;
                case JsonValueKind.True:
                    hash.AppendData("t"u8);
                    break;
                case JsonValueKind.False:
                    hash.AppendData("f"u8);
                    break;
                case JsonValueKind.Null:
                    hash.AppendData("z"u8);
                    break;
                default:
                    throw Invalid("A WoT payload contract contains an invalid JSON value.", "/contract");
            }
        }

        void AppendString(string text)
        {
            var bytes = s_contractUtf8.GetBytes(text);
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
    }

    /// <summary>Assigns a WoT event type using one type family's complete, ordered contract history.</summary>
    /// <remarks>
    /// Each history entry is a lowercase SHA-256 fingerprint, including the <c>sha256:</c> prefix.
    /// The first entry is revision 1. Supply a fingerprint of the payload contract, including its
    /// semantics and envelope, not of an individual event, schema URL, or Thing Description Version.
    /// The method does not modify the history. Before publishing a new revision, append the fingerprint
    /// atomically against the same history; on a concurrent change, reload the history and assign again.
    /// </remarks>
    public static DescriptorWotTypeAssignment AssignDescriptorWotEventType(string baseType, string contractFingerprint,
        IReadOnlyList<string> revisionHistory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseType);
        ArgumentNullException.ThrowIfNull(contractFingerprint);
        ArgumentNullException.ThrowIfNull(revisionHistory);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsDescriptorWotEventType(baseType + ".v1"))
        {
            throw Invalid("The WoT event type family must be a dot-separated symbol.", "/type");
        }
        if (!IsContractFingerprint(contractFingerprint))
        {
            throw Invalid("The WoT payload contract requires a lowercase SHA-256 fingerprint.", "/contractFingerprint");
        }

        var known = new HashSet<string>(StringComparer.Ordinal);
        var revision = 0;
        var count = revisionHistory.Count;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fingerprint = revisionHistory[index];
            if (!IsContractFingerprint(fingerprint) || !known.Add(fingerprint))
            {
                throw Invalid("The WoT contract history contains an invalid or repeated fingerprint.",
                    "/revisionHistory/" + index.ToString(CultureInfo.InvariantCulture));
            }
            if (fingerprint == contractFingerprint) { revision = index + 1; }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var isNew = revision == 0;
        if (isNew)
        {
            if (count == int.MaxValue) { throw Invalid("The WoT contract history is full.", "/revisionHistory"); }
            revision = count + 1;
        }
        return new(baseType + ".v" + revision.ToString(CultureInfo.InvariantCulture), revision, isNew);

        static bool IsContractFingerprint(string? value) =>
            value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal) &&
            value.AsSpan(7).IndexOfAnyExcept(s_contractFingerprintDigits) < 0;
    }

    /// <summary>Derives a WoT event type from the explicitly chosen Thing Model and optional model affordance.</summary>
    /// <remarks>The publisher must detect collisions and track contract revisions separately. This does
    /// not infer a Thing Model, map TD affordances to model declarations, or normalize the authored URI path.</remarks>
    public static string DeriveDescriptorWotEventType(string thingModelId, string revision, string? affordanceSelector = null)
    {
        ArgumentNullException.ThrowIfNull(thingModelId);
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.Length == 0 || revision[0] is < '1' or > '9' || revision.AsSpan(1).IndexOfAnyExceptInRange('0', '9') >= 0)
        {
            throw Invalid("A WoT event contract revision must be positive decimal without leading zeroes.", "/revision");
        }
        const string prefix = "https://";
        if (!thingModelId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !UriSyntax.IsReference(thingModelId, out var absolute) || !absolute ||
            thingModelId.AsSpan(prefix.Length).IndexOfAny('?', '#') >= 0)
        {
            throw Invalid("WoT event type derivation requires an HTTPS Thing Model identifier without query or fragment.", "/id");
        }
        var remainder = thingModelId[prefix.Length..];
        var slash = remainder.IndexOf('/');
        var host = slash < 0 ? remainder : remainder[..slash];
        var labels = host.Split('.');
        if (host.Length > 253 || labels.Any(static label => label.Length is 0 or > 63 ||
            label[0] == '-' || label[^1] == '-' ||
            label.Any(static value => !char.IsAsciiLetterOrDigit(value) && value != '-')) ||
            Uri.CheckHostName(host) != UriHostNameType.Dns)
        {
            throw Invalid("WoT event type derivation requires an ASCII DNS hostname without user information or a port.", "/id");
        }
        Array.Reverse(labels);
        var type = string.Join('.', labels).ToLowerInvariant();
        if (slash >= 0) { type += remainder[slash..].Replace('/', '.'); }
        if (affordanceSelector is not null)
        {
            if (!IsAffordanceSelector(affordanceSelector))
            {
                throw Invalid("A model affordance must be a plain JSON Pointer to one root declaration.", "/affordanceselector");
            }
            type += affordanceSelector.Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal).Replace('/', '.');
        }
        type += ".v" + revision;
        if (!IsDescriptorWotEventType(type))
        {
            throw Invalid("The Thing Model identifier and affordance cannot produce a valid event type; configure one explicitly.", "/type");
        }
        return type;
    }

    /// <summary>Selects the payload schema for a WoT event without retrieving it.</summary>
    /// <remarks>An event dataschema supersedes Descriptor schema entries. Ordinary Descriptor metadata,
    /// including the syntax of its WoT selectors, is still checked. Linked selector targets, schema
    /// contents, and payload validation are separate.</remarks>
    public static DescriptorWotPayloadSchema? SelectDescriptorWotPayloadSchema(RegistryJson metadata,
        string? dataschema = null, string? namedEntry = null, bool required = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ValidateDescriptorDocument(metadata.RootElement, cancellationToken);
        return SelectDescriptorPayloadSchema(metadata.RootElement, dataschema, namedEntry, required, cancellationToken);
    }

    private static DescriptorWotPayloadSchema? SelectDescriptorPayloadSchema(JsonElement metadata,
        string? dataschema, string? namedEntry, bool required, CancellationToken cancellationToken)
    {
        if (dataschema is not null)
        {
            if (!UriSyntax.IsReference(dataschema, out var absolute) || !absolute)
            {
                throw Invalid("The event dataschema must be an absolute URI.", "/dataschema");
            }
            return new(dataschema, null);
        }

        if (!metadata.TryGetProperty("schema", out var entries) || entries.ValueKind == JsonValueKind.Null)
        {
            return required || namedEntry is not null
                ? throw Invalid("The publication profile requires a payload schema.", "/schema") : null;
        }
        ValidateDescriptorLinks("schema", entries, null, cancellationToken);
        if (namedEntry is not null)
        {
            if (entries.TryGetProperty(namedEntry, out var entry))
            {
                return new(entry.GetProperty("url").GetString()!, namedEntry);
            }
            throw Invalid("The named Descriptor schema entry is missing.", "/schema");
        }

        DescriptorWotPayloadSchema? selected = null;
        foreach (var entry in entries.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (selected is not null)
            {
                throw Invalid("More than one Descriptor schema entry matches; select one by name.", "/schema");
            }
            selected = new(entry.Value.GetProperty("url").GetString()!, entry.Name);
        }
        return selected is null && required
            ? throw Invalid("The publication profile requires a payload schema.", "/schema")
            : selected;
    }

    /// <summary>Selects the named or unique Thing Description entry in ordinary Descriptor metadata.</summary>
    public static (string Name, JsonElement Entry) SelectDescriptorThingDescription(RegistryJson metadata,
        string? namedEntry = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ValidateDescriptorDocument(metadata.RootElement, cancellationToken);
        if (!metadata.RootElement.TryGetProperty("thingdescription", out var entries) || entries.ValueKind == JsonValueKind.Null)
        {
            throw Invalid("The Descriptor does not contain a Thing Description map.", "/thingdescription");
        }
        if (namedEntry is not null)
        {
            if (entries.TryGetProperty(namedEntry, out var named))
            {
                return (namedEntry, named);
            }
            throw Invalid("The named Thing Description entry is missing.", "/thingdescription");
        }

        var selected = default(JsonProperty);
        var found = false;
        foreach (var entry in entries.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (found) { throw Invalid("More than one Thing Description entry matches; select one by name.", "/thingdescription"); }
            selected = entry;
            found = true;
        }
        return found ? (selected.Name, selected.Value) :
            throw Invalid("The Descriptor does not contain a Thing Description entry.", "/thingdescription");
    }

    /// <summary>Selects the unique Thing Model entry bound to a decoded WoT event type in ordinary Descriptor metadata.</summary>
    /// <remarks>When the publication profile names an entry, only that entry can match. This does not
    /// retrieve the linked Thing Model or establish the event payload's conformance.</remarks>
    public static (string Name, JsonElement Entry) SelectDescriptorThingModel(RegistryJson metadata, string eventType,
        string? namedEntry = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(eventType);
        if (!IsDescriptorWotEventType(eventType))
        {
            throw Invalid("The decoded event type does not identify a WoT contract revision.", "/type");
        }

        ValidateDescriptorDocument(metadata.RootElement, cancellationToken);
        if (!metadata.RootElement.TryGetProperty("thingmodel", out var entries) || entries.ValueKind == JsonValueKind.Null)
        {
            throw Invalid("The Descriptor does not contain a Thing Model map.", "/thingmodel");
        }
        if (namedEntry is not null)
        {
            if (entries.TryGetProperty(namedEntry, out var named) && Matches(named))
            {
                return (namedEntry, named);
            }
            throw Invalid("The named Thing Model entry does not bind the event type.", "/thingmodel");
        }

        string? match = null;
        JsonElement selected = default;
        foreach (var entry in entries.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Matches(entry.Value)) { continue; }
            if (match is not null)
            {
                throw Invalid("More than one Thing Model entry binds the event type.", "/thingmodel");
            }
            match = entry.Name;
            selected = entry.Value;
        }
        return match is not null ? (match, selected) :
            throw Invalid("No Thing Model entry binds the event type.", "/thingmodel");

        bool Matches(JsonElement entry) =>
            entry.TryGetProperty("type", out var type) && type.GetString() == eventType;
    }

    /// <summary>Derives a WoT event type from the governing Thing Model document and checks the selected declaration.</summary>
    /// <remarks>Uses the model's explicit id rather than its retrieval URL. The caller selects the governing
    /// model and checks publication namespace collisions. This does not compose or fully validate the model.</remarks>
    public static string DeriveDescriptorWotEventType(RegistryJson thingModel, string revision, string? modelAffordancePointer = null)
    {
        ArgumentNullException.ThrowIfNull(thingModel);
        var model = thingModel.RootElement;
        if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("id", out var identifier) ||
            identifier.ValueKind != JsonValueKind.String)
        {
            throw Invalid("WoT event type derivation requires the governing Thing Model's explicit id.", "/id");
        }
        var type = DeriveDescriptorWotEventType(identifier.GetString()!, revision, modelAffordancePointer);
        if (modelAffordancePointer is not null)
        {
            _ = ReadWoTAffordance(model, modelAffordancePointer, "/affordanceselector");
        }
        return type;
    }

    internal static bool IsDescriptorWotEventType(ReadOnlySpan<char> type)
    {
        var segmentStart = true;
        var lastSegment = 0;
        for (var index = 0; index < type.Length; index++)
        {
            var value = type[index];
            if (segmentStart)
            {
                if (!char.IsAsciiLetter(value) && value != '_') { return false; }
                segmentStart = false;
                lastSegment = index;
            }
            else if (value == '.')
            {
                segmentStart = true;
            }
            else if (!char.IsAsciiLetterOrDigit(value) && value != '_')
            {
                return false;
            }
        }
        var revision = type[lastSegment..];
        return !segmentStart && revision.Length >= 2 && revision[0] == 'v' &&
            revision[1] is >= '1' and <= '9' && revision[2..].IndexOfAnyExceptInRange('0', '9') < 0;
    }
}
