// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Http;

/// <summary>Converts Document metadata using the model-dependent xRegistry HTTP header binding.</summary>
/// <remarks>
/// This is a representation codec, not complete entity validation. Client input cannot losslessly
/// represent a literal string equal to null, an empty map, or a non-string any value.
/// Use a metadata-body request for those values. Map member names use the HTTP header-name encoding.
/// Conditional definitions use the same activation machinery as RegistryMetadataValidator.
/// Partial headers need discriminator context to select their types.
/// </remarks>
public static class RegistryHeaderMetadata
{
    private const int MaxMapKeyLength = 63;
    private const int MaxEncodedMapKeyLength = MaxMapKeyLength * 3;
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private static readonly JsonElement s_null = RegistryJson.Parse("null").RootElement;

    /// <summary>Encodes a valid xRegistry map key for use in an HTTP field name.</summary>
    /// <param name="key">The case-sensitive xRegistry map key.</param>
    /// <returns>The key with non-HTTP-token characters percent-encoded.</returns>
    /// <exception cref="FormatException">The key is not a valid xRegistry map key.</exception>
    public static string EncodeMapKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!RegistryNames.IsAttribute(key, extended: true))
        {
            throw new FormatException("The map key is not a valid xRegistry map key.");
        }

        return RegistryHeaderEncoding.EncodeMapKeyToken(key, MaxEncodedMapKeyLength);
    }

    /// <summary>Decodes a map key from a case-insensitive HTTP field name.</summary>
    /// <param name="encodedKey">The encoded field-name portion after the map attribute's first dot.</param>
    /// <returns>The validated xRegistry map key after one percent-decoding pass.</returns>
    /// <exception cref="FormatException">The field name or its decoded map key is invalid.</exception>
    public static string DecodeMapKey(string encodedKey)
    {
        ArgumentNullException.ThrowIfNull(encodedKey);
        if (encodedKey.Length is 0 or > MaxEncodedMapKeyLength ||
            !encodedKey.All(RegistryHeaderEncoding.IsTokenCharacter))
        {
            throw new FormatException("The encoded map key is not a bounded HTTP field-name token.");
        }

        var key = RegistryHeaderEncoding.Decode(encodedKey.ToLowerInvariant(), MaxMapKeyLength);
        if (!RegistryNames.IsAttribute(key, extended: true))
        {
            throw new FormatException("The decoded map key is not a valid xRegistry map key.");
        }

        return key;
    }

    /// <summary>Encodes a Document's metadata into an independently owned, case-insensitive header dictionary.</summary>
    /// <remarks>
    /// Content-Type is separate from xRegistry headers. It must name a concrete media type without repeated
    /// parameter names. Client nulls request deletion; a null Content-Type is omitted. Responses omit nulls,
    /// Document content and unrepresentable complex attributes.
    /// </remarks>
    public static IReadOnlyDictionary<string, string> Encode(
        RegistryJson metadata, RegistryResourceDefinition resource, RegistryHeaderMetadataDirection direction,
        RegistryHeaderMetadataOptions? options = null, string path = "")
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(path);
        options = Validate(direction, options);
        if (metadata.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Header metadata must be a JSON object.", nameof(metadata));
        }

        if (direction == RegistryHeaderMetadataDirection.ClientInput)
        {
            _ = RegistryJson.FromElement(metadata.RootElement, options.Json);
        }

        Dictionary<string, JsonElement>? metadataValues = null;
        var definitions = HeaderDefinitions(resource, (definition, charge) =>
        {
            if (direction == RegistryHeaderMetadataDirection.ClientInput && definition.ReadOnly)
            {
                return default;
            }

            if (metadataValues is null)
            {
                metadataValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var attribute in metadata.RootElement.EnumerateObject())
                {
                    charge(1L + attribute.Name.Length);
                    metadataValues.Add(attribute.Name, attribute.Value);
                }
            }

            if (metadataValues.TryGetValue(definition.Name, out var value))
            {
                charge(1L + value.GetRawText().Length);
                return value;
            }

            return direction == RegistryHeaderMetadataDirection.ClientInput && definition.Name == "contenttype" ? s_null : default;
        }, options.Json, path, partialContext: direction == RegistryHeaderMetadataDirection.ClientInput, chargeWork: options.ChargeWork);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var budget = new HeaderBudget(options, direction, path);
        foreach (var attribute in metadata.RootElement.EnumerateObject())
        {
            budget.ChargeWork(1L + attribute.Name.Length);
            var name = "xRegistry-" + attribute.Name;
            if (attribute.Name == resource.Singular || attribute.Name == resource.Singular + "base64")
            {
                if (direction == RegistryHeaderMetadataDirection.ClientInput)
                {
                    throw Error("extra_xregistry_header", path, "This attribute must not be sent as an xRegistry header.", name);
                }

                continue;
            }

            var definition = definitions.Find(attribute.Name, name);
            if (direction == RegistryHeaderMetadataDirection.ClientInput)
            {
                if (!RegistryNames.IsAttribute(attribute.Name) || definition is null)
                {
                    throw Error("header_error", path, "The header attribute is not defined by the model.", name);
                }

                if (Ignored(definition, attribute.Name, resource, direction))
                {
                    continue;
                }
            }
            else if (attribute.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (attribute.Name == "contenttype")
            {
                if (attribute.Value.ValueKind != JsonValueKind.Null)
                {
                    var value = attribute.Value.ValueKind == JsonValueKind.String ? attribute.Value.GetString()! : "";
                    budget.ChargeWork(1L + value.Length);
                    ValidateContentType(value, path, enforceScalarLimit: true);
                    budget.Add("Content-Type", value);
                    headers.Add("Content-Type", value);
                }
            }
            else if (attribute.Value.ValueKind == JsonValueKind.Null ||
                IsScalar(attribute.Value) && (direction == RegistryHeaderMetadataDirection.Response || Scalar(definition!.Type)))
            {
                if (direction == RegistryHeaderMetadataDirection.Response && IsResponseControl(name))
                {
                    throw Error("header_error", path, "This attribute conflicts with an HTTP response control. Use the metadata view.", name);
                }
                if (direction == RegistryHeaderMetadataDirection.ClientInput && attribute.Value.ValueKind != JsonValueKind.Null)
                {
                    ValidateClientScalar(attribute.Value, definition!.Type, options.Json, path, name);
                }
                else if (direction == RegistryHeaderMetadataDirection.Response && definition?.Type == RegistryValueType.Binary)
                {
                    ValidateBinary(attribute.Value, path, name);
                }

                Add(headers, name, attribute.Value, budget, options.MaxHeaderBytes, path,
                    definition is not null && HasScalarSizeLimit(definition.Type) ? attribute.Name : null);
            }
            else if (attribute.Value.ValueKind == JsonValueKind.Object &&
                definition is { Type: RegistryValueType.Map, Item: { } item } && Scalar(item.Type))
            {
                if (direction == RegistryHeaderMetadataDirection.Response)
                {
                    var representable = true;
                    foreach (var member in attribute.Value.EnumerateObject())
                    {
                        budget.ChargeWork(1L + member.Name.Length);
                        if (!IsScalar(member.Value))
                        {
                            representable = false;
                            break;
                        }
                    }

                    if (!representable)
                    {
                        if (options.RejectUnrepresentableResponseMaps)
                        {
                            throw Error("header_error", path,
                                "A scalar-item map contains a member that cannot be represented as a header.", name);
                        }

                        continue;
                    }
                }

                if (direction == RegistryHeaderMetadataDirection.ClientInput && !attribute.Value.EnumerateObject().Any())
                {
                    throw Error("header_error", path,
                        "An empty map cannot be represented by member headers; use a metadata-body request.", name);
                }

                foreach (var member in attribute.Value.EnumerateObject())
                {
                    budget.ChargeWork(1L + member.Name.Length);
                    var sourceName = name + "." + member.Name;
                    string encodedKey;
                    try
                    {
                        encodedKey = EncodeMapKey(member.Name);
                    }
                    catch (FormatException)
                    {
                        throw Error("header_error", path, "The map member name is not a valid xRegistry map key.", sourceName);
                    }

                    var memberName = name + "." + encodedKey;
                    if (direction == RegistryHeaderMetadataDirection.ClientInput && member.Value.ValueKind != JsonValueKind.Null)
                    {
                        ValidateClientScalar(member.Value, item.Type, options.Json, path, memberName);
                    }
                    else if (direction == RegistryHeaderMetadataDirection.Response && item.Type == RegistryValueType.Binary)
                    {
                        ValidateBinary(member.Value, path, memberName);
                    }

                    Add(headers, memberName, member.Value, budget, options.MaxHeaderBytes, path);
                }
            }
            else if (direction == RegistryHeaderMetadataDirection.ClientInput)
            {
                throw Error("header_error", path, "Complex attributes require a metadata-body request.", name);
            }
        }

        return new ReadOnlyDictionary<string, string>(headers);
    }

    /// <summary>Decodes raw field values without consuming a Document body or borrowing the supplied headers.</summary>
    /// <remarks>
    /// Pass uncombined field values, including Content-Type. Ordinary HTTP headers and recognized
    /// non-attribute xRegistry response control fields are not metadata. Unknown attribute headers fail.
    /// Any-typed values use the binding's string fallback. Read-only client values remain ignored,
    /// except epoch, versionid and the Resource ID, which participate in server guards.
    /// Fields are bounded and buffered before conditional lookup, so header order does not select types.
    /// Without retained context or a known new target, missing or ignored discriminators do not select
    /// a speculative wildcard. The caller can supply the effective Group and retained or new-target context.
    /// </remarks>
    public static RegistryJson Decode(
        IEnumerable<KeyValuePair<string, IEnumerable<string?>>> headers, RegistryResourceDefinition resource,
        RegistryHeaderMetadataDirection direction, RegistryHeaderMetadataOptions? options = null, string path = "")
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(path);
        options = Validate(direction, options);
        var retainedMetadata = options.RetainedMetadata;
        var serverMetadata = options.ServerMetadata;
        if (direction == RegistryHeaderMetadataDirection.ClientInput && options.Group is { } group &&
            (!group.Resources.TryGetValue(resource.Plural, out var member) || !ReferenceEquals(member, resource)))
        {
            throw new ArgumentException("The Resource definition must belong to the supplied Group.", nameof(options));
        }
        if (direction == RegistryHeaderMetadataDirection.ClientInput && options.NewTarget &&
            retainedMetadata.ValueKind != JsonValueKind.Undefined)
        {
            throw new ArgumentException("A new target cannot have retained metadata.", nameof(options));
        }
        if (retainedMetadata.ValueKind != JsonValueKind.Undefined)
        {
            if (retainedMetadata.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Retained metadata must be an object.", nameof(options));
            }

            var retainedText = retainedMetadata.GetRawText();
            options.ChargeWork?.Invoke(retainedText.Length);
            retainedMetadata = RegistryJson.Parse(retainedText, options.Json).RootElement;
        }
        if (serverMetadata.ValueKind != JsonValueKind.Undefined)
        {
            if (serverMetadata.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Server metadata must be an object.", nameof(options));
            }

            var serverText = serverMetadata.GetRawText();
            options.ChargeWork?.Invoke(serverText.Length);
            serverMetadata = RegistryJson.Parse(serverText, options.Json).RootElement;
        }

        var metadata = new JsonObject();
        var budget = new HeaderBudget(options, direction, path);
        var fields = ReadFields(headers, budget);
        if (direction == RegistryHeaderMetadataDirection.Response)
        {
            fields.RemoveAll(static field => IsResponseControl(field.Name));
        }
        var byName = fields.ToLookup(static field => field.Name, StringComparer.OrdinalIgnoreCase);
        var definitions = HeaderDefinitions(resource, (definition, _) =>
        {
            if (direction == RegistryHeaderMetadataDirection.ClientInput &&
                serverMetadata.ValueKind == JsonValueKind.Object &&
                serverMetadata.TryGetProperty(definition.Name, out var server) &&
                server.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                return server;
            }

            if (direction == RegistryHeaderMetadataDirection.ClientInput && (definition.ReadOnly || definition.Immutable))
            {
                if (definition.ReadOnly || retainedMetadata.ValueKind == JsonValueKind.Object &&
                    retainedMetadata.TryGetProperty(definition.Name, out var retained) &&
                    retained.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                {
                    return RetainedOrDefault(definition);
                }
            }

            var candidates = byName[definition.Name == "contenttype" ? "Content-Type" : "xRegistry-" + definition.Name].ToArray();
            if (candidates.Length == 0)
            {
                if (direction == RegistryHeaderMetadataDirection.ClientInput && definition.Name != "contenttype")
                {
                    return RetainedOrDefault(definition);
                }

                return direction == RegistryHeaderMetadataDirection.ClientInput && definition.Name == "contenttype"
                    ? ResetDefault(definition) : default;
            }

            if (candidates.Length != 1)
            {
                throw Error("header_error", path, "The attribute header is duplicated.", candidates[1].Name);
            }

            var field = candidates[0];
            if (field.Count != 1)
            {
                throw Error("header_error", path, "An attribute header must contain one field value.", field.Name);
            }

            JsonNode? value;
            if (definition.Name == "contenttype")
            {
                ValidateContentType(field.Value, path, enforceScalarLimit: direction == RegistryHeaderMetadataDirection.Response);
                value = JsonValue.Create(field.Value);
            }
            else
            {
                value = Value(DecodeField(field, options.MaxHeaderBytes, path), definition.Type, direction, options.Json, path, field.Name);
            }

            if (value is null && direction == RegistryHeaderMetadataDirection.ClientInput)
            {
                return ResetDefault(definition);
            }

            return value is null ? s_null : JsonSerializer.SerializeToElement(value, RegistryMetadataJsonContext.Default.JsonNode);
        }, options.Json, path, partialContext: true, chargeWork: options.ChargeWork);
        foreach (var field in fields)
        {
            if (field.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                if (field.Count != 1 || metadata.ContainsKey("contenttype"))
                {
                    throw Error("header_error", path, "An attribute header must contain one field value.", field.Name);
                }

                ValidateContentType(field.Value, path, enforceScalarLimit: direction == RegistryHeaderMetadataDirection.Response);
                metadata["contenttype"] = field.Value;
                continue;
            }

            if (!field.Name.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var suffix = field.Name[10..];
            var dot = suffix.IndexOf('.');
            var attribute = (dot < 0 ? suffix : suffix[..dot]).ToLowerInvariant();
            if (attribute == resource.Singular || attribute == resource.Singular + "base64" || attribute == "contenttype")
            {
                throw Error("extra_xregistry_header", path, "This attribute must not be sent as an xRegistry header.", field.Name);
            }

            if (direction == RegistryHeaderMetadataDirection.Response && dot < 0 &&
                attribute is "count" or "commit-outcome" &&
                !definitions.IsDeclared(attribute))
            {
                continue;
            }

            var definition = definitions.Find(attribute, field.Name);
            if (direction == RegistryHeaderMetadataDirection.ClientInput && dot < 0 &&
                attribute == "detailsurl" && !definitions.IsDeclared(attribute))
            {
                // The document write outlines include this navigation header, not a wildcard value.
                continue;
            }
            if (definition is null)
            {
                throw Error("header_error", path, "The header attribute is not defined by the model.", field.Name);
            }

            if (Ignored(definition, attribute, resource, direction))
            {
                continue;
            }

            var decoded = DecodeField(field, options.MaxHeaderBytes, path);

            if (dot >= 0)
            {
                if (definition.Type != RegistryValueType.Map || definition.Item is null || !Scalar(definition.Item.Type))
                {
                    throw Error("header_error", path, "Only scalar-valued maps may be represented by member headers.", field.Name);
                }

                var map = metadata[attribute] as JsonObject;
                if (map is null && metadata.ContainsKey(attribute))
                {
                    throw Error("header_error", path, "A map deletion cannot be mixed with map member headers.", field.Name);
                }

                if (map is null)
                {
                    map = new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
                    metadata[attribute] = map;
                }

                string key;
                try
                {
                    key = DecodeMapKey(suffix[(dot + 1)..]);
                }
                catch (FormatException exception)
                {
                    throw Error("header_error", path, "The map member header name is invalid.", field.Name,
                        exception.GetType().Name);
                }

                if (map.ContainsKey(key))
                {
                    throw Error("header_error", path, "The map member header name is duplicated.", field.Name);
                }

                map[key] = Value(decoded, definition.Item.Type, direction, options.Json, path, field.Name);
            }
            else
            {
                if (metadata.ContainsKey(attribute))
                {
                    throw Error("header_error", path, "The attribute header is duplicated.", field.Name);
                }

                if (!Scalar(definition.Type) && decoded != "null")
                {
                    throw Error("header_error", path, "Complex attributes require a metadata-body request.", field.Name);
                }

                if (direction == RegistryHeaderMetadataDirection.Response &&
                    HasScalarSizeLimit(definition.Type))
                {
                    ValidateTextSize(decoded, attribute, path, field.Name);
                }
                metadata[attribute] = Value(decoded, definition.Type, direction, options.Json, path, field.Name);
            }
        }

        return RegistryJson.Create(writer => metadata.WriteTo(writer), options.Json);

        JsonElement RetainedOrDefault(RegistryAttributeDefinition definition)
        {
            if (retainedMetadata.ValueKind != JsonValueKind.Object)
            {
                return options.NewTarget && !definition.ReadOnly ? ResetDefault(definition) : default;
            }

            if (retainedMetadata.TryGetProperty(definition.Name, out var retained) && retained.ValueKind != JsonValueKind.Null)
            {
                return retained;
            }

            if (definition.ReadOnly)
            {
                return default;
            }

            return ResetDefault(definition);
        }

        JsonElement ResetDefault(RegistryAttributeDefinition definition)
        {
            if (retainedMetadata.ValueKind != JsonValueKind.Object && !options.NewTarget)
            {
                return s_null;
            }

            var value = RegistryConditionalAttributes.EffectiveDefault(definition, options.Group, resource);
            return value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? s_null : value;
        }
    }

    private static List<HeaderField> ReadFields(IEnumerable<KeyValuePair<string, IEnumerable<string?>>> headers, HeaderBudget budget)
    {
        var fields = new List<HeaderField>();
        foreach (var header in headers)
        {
            ArgumentNullException.ThrowIfNull(header.Key);
            ArgumentNullException.ThrowIfNull(header.Value);
            var count = 0;
            var raw = "";
            foreach (var value in header.Value)
            {
                budget.Add(header.Key, value ?? "");
                if (count++ == 0)
                {
                    raw = value ?? "";
                }
            }

            if (count == 0)
            {
                budget.Add(header.Key, "");
            }

            fields.Add(new(header.Key, raw, count));
        }

        return fields;
    }

    private static string DecodeField(HeaderField field, int limit, string path)
    {
        if (field.Count != 1)
        {
            throw Error("header_error", path, "An attribute header must contain one field value.", field.Name);
        }

        if (!field.Name.All(RegistryHeaderEncoding.IsTokenCharacter))
        {
            throw Error("header_error", path, "A metadata header name cannot be represented unambiguously by HTTP.", field.Name);
        }

        try
        {
            return field.Decoded ??= RegistryHeaderEncoding.Decode(field.Value, limit);
        }
        catch (FormatException exception)
        {
            throw Error("header_error", path, "An attribute header has invalid quoting or percent encoding.", field.Name, exception.GetType().Name);
        }
    }

    private static HeaderModel HeaderDefinitions(
        RegistryResourceDefinition resource, Func<RegistryAttributeDefinition, Action<long>, JsonElement> runtimeValue,
        RegistryJsonLimits limits, string path, bool partialContext, Action<long>? chargeWork)
    {
        chargeWork?.Invoke(1L + resource.Attributes.Count + resource.ResourceAttributes.Count);
        var declared = new Dictionary<string, RegistryAttributeDefinition>(resource.Attributes, StringComparer.Ordinal);
        foreach (var definition in resource.ResourceAttributes)
        {
            declared.TryAdd(definition.Key, definition.Value);
        }

        var uncertain = new HashSet<string>(StringComparer.Ordinal);
        if (!declared.Values.Any(static definition => definition.IfValues.Count != 0))
        {
            return new(declared, uncertain, path);
        }

        var work = 0;
        var charging = false;
        Action<long> charge = Charge;
        var missing = new Stack<(RegistryAttributeDefinition Definition, int Depth)>();
        try
        {
            var active = RegistryConditionalAttributes.Resolve(declared, (definition, depth) =>
            {
                Work(depth);
                if (definition.IfValues.Count == 0)
                {
                    return default;
                }

                var value = runtimeValue(definition, charge);
                if (partialContext && value.ValueKind == JsonValueKind.Undefined)
                {
                    missing.Push((definition, depth));
                }

                return value;
            }, "", (_, depth) => Work(depth));
            while (missing.TryPop(out var next))
            {
                foreach (var branch in next.Definition.IfValues.Values)
                {
                    foreach (var sibling in branch.Values)
                    {
                        Work(next.Depth + 1);
                        uncertain.Add(sibling.Name);
                        if (sibling.IfValues.Count != 0)
                        {
                            missing.Push((sibling, next.Depth + 1));
                        }
                    }
                }
            }

            return new(active, uncertain, path);
        }
        // A callback's diagnostic belongs to the caller, not the conditional model lookup.
        catch (RegistryException exception) when (!charging && exception.Diagnostic.Code == "invalid_attribute")
        {
            throw Error("invalid_attribute", path, exception.Diagnostic.Message,
                exception.Diagnostic.Path[1..].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));
        }

        void Work(int depth)
        {
            if (++work > limits.MaxNodes)
            {
                throw Diagnostics.Error("node_limit", path, "The conditional metadata lookup budget was exceeded.");
            }

            if (depth > limits.MaxDepth)
            {
                throw Diagnostics.Error("depth_limit", path, "The conditional metadata lookup depth was exceeded.");
            }

            Charge(1);
        }

        void Charge(long count)
        {
            if (chargeWork is not null)
            {
                charging = true;
                chargeWork(count);
                charging = false;
            }
        }
    }

    private static RegistryHeaderMetadataOptions Validate(RegistryHeaderMetadataDirection direction, RegistryHeaderMetadataOptions? options)
    {
        if (direction is not (RegistryHeaderMetadataDirection.ClientInput or RegistryHeaderMetadataDirection.Response))
        {
            throw new ArgumentOutOfRangeException(nameof(direction));
        }

        options ??= new();
        options.Validate();
        return options;
    }

    private static bool Ignored(RegistryAttributeDefinition definition, string attribute,
        RegistryResourceDefinition resource, RegistryHeaderMetadataDirection direction) =>
        direction == RegistryHeaderMetadataDirection.ClientInput && definition.ReadOnly &&
        attribute != "epoch" && attribute != "versionid" && attribute != resource.Singular + "id";

    private static JsonNode? Value(string value, RegistryValueType type, RegistryHeaderMetadataDirection direction,
        RegistryJsonLimits limits, string path, string name)
    {
        if (value == "null" && (direction == RegistryHeaderMetadataDirection.ClientInput ||
            type is RegistryValueType.Integer or RegistryValueType.UInteger or RegistryValueType.Decimal or RegistryValueType.Boolean || !Scalar(type)))
        {
            return null;
        }

        if (type is RegistryValueType.Integer or RegistryValueType.UInteger or RegistryValueType.Decimal or RegistryValueType.Boolean)
        {
            RegistryJson parsed;
            try
            {
                parsed = RegistryJson.Parse(value, limits);
            }
            catch (RegistryException exception)
            {
                throw Error("header_error", path, "A typed scalar header is not a valid JSON scalar.", name, exception.Diagnostic.Code);
            }

            if (type == RegistryValueType.Boolean ? parsed.RootElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                : parsed.RootElement.ValueKind != JsonValueKind.Number)
            {
                throw Error("header_error", path, "A typed scalar header has the wrong value kind.", name);
            }

            if (direction == RegistryHeaderMetadataDirection.Response)
            {
                ValidateClientScalar(parsed.RootElement, type, limits, path, name);
            }

            return JsonNode.Parse(parsed.RootElement.GetRawText());
        }

        if (type == RegistryValueType.Binary)
        {
            ValidateBinary(value, path, name);
        }

        return JsonValue.Create(value);
    }

    private static bool IsResponseControl(string name) =>
        name.Equals("xRegistry-txid", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("xRegistry-detailsurl", StringComparison.OrdinalIgnoreCase);

    private static void ValidateClientScalar(JsonElement value, RegistryValueType type, RegistryJsonLimits limits, string path, string name)
    {
        var valid = type == RegistryValueType.Boolean ? value.ValueKind is JsonValueKind.True or JsonValueKind.False :
            type is RegistryValueType.Integer or RegistryValueType.UInteger or RegistryValueType.Decimal ?
                value.ValueKind == JsonValueKind.Number : Scalar(type) && value.ValueKind == JsonValueKind.String;
        if (valid && value.ValueKind == JsonValueKind.Number)
        {
            var number = RegistryNumber.FromElement(value, limits);
            valid = type == RegistryValueType.Decimal || number.IsInteger && (type != RegistryValueType.UInteger || number.Significand.Sign >= 0);
        }

        if (!valid)
        {
            throw Error("header_error", path, "The value cannot be represented by the model's scalar header type; use a metadata-body request.", name);
        }
        if (type == RegistryValueType.Binary)
        {
            ValidateBinary(value, path, name);
        }

        if (value.ValueKind == JsonValueKind.String && value.GetString() == "null")
        {
            throw Error("header_error", path, "The literal string null is indistinguishable from deletion in a request header; use a metadata-body request.", name);
        }
    }

    private static void ValidateTextSize(string value, string attribute, string path, string header)
    {
        if (!ScalarValues.FitsString(value, ScalarValues.MaxAttributeBytes - attribute.Length))
        {
            throw Error("header_error", path, "The scalar attribute name and value exceed 4096 UTF-8 bytes.", header);
        }
    }

    private static void ValidateBinary(JsonElement value, string path, string name)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw Error("header_error", path, "A binary attribute header must contain canonical Base64.", name);
        }
        ValidateBinary(value.GetString()!, path, name);
    }

    private static void ValidateBinary(string value, string path, string name)
    {
        if (!ScalarValues.IsCanonicalBase64(value))
        {
            throw Error("header_error", path, "A binary attribute header must contain canonical Base64.", name);
        }
        // The serialized attribute name and canonical Base64 are ASCII; the transport prefix is not part of the name.
        if (value.Length > ScalarValues.MaxAttributeBytes - (name.Length - "xRegistry-".Length))
        {
            throw Error("header_error", path, "The binary attribute name and Base64 value exceed 4096 bytes.", name);
        }
    }

    private static void ValidateContentType(string value, string path, bool enforceScalarLimit)
    {
        if (enforceScalarLimit) { ValidateTextSize(value, "contenttype", path, "Content-Type"); }
        if (!TryParseConcreteMediaType(value, out _))
        {
            throw Error("header_error", path, "The Document Content-Type cannot be represented as an HTTP media type.", "Content-Type");
        }
    }

    /// <summary>Parses an ASCII Content-Type field naming one media type without wildcards or repeated parameters.</summary>
    public static bool TryParseConcreteMediaType(string? value, [NotNullWhen(true)] out MediaTypeHeaderValue? parsed)
    {
        parsed = null;
        if (value is null || value.Any(static character => character > '~' || character < ' ' && character != '\t') ||
            !MediaTypeHeaderValue.TryParse(value, out var media) ||
            media.MediaType is not { } type || type.Contains('*'))
        {
            return false;
        }
        var names = media.Parameters.Count > 1 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var parameter in media.Parameters)
        {
            if (parameter.Value is null || names?.Add(parameter.Name) == false) { return false; }
        }
        parsed = media;
        return true;
    }

    private static void Add(Dictionary<string, string> headers, string name, JsonElement value,
        HeaderBudget budget, int maximum, string path, string? scalarAttribute = null)
    {
        if (!name.All(RegistryHeaderEncoding.IsTokenCharacter) || headers.ContainsKey(name))
        {
            throw Error("header_error", path, "A metadata header name cannot be represented unambiguously by HTTP.", name);
        }

        var text = ScalarValues.Text(value);
        budget.ChargeWork(1L + name.Length + text.Length);
        if (scalarAttribute is not null) { ValidateTextSize(text, scalarAttribute, path, name); }
        string encoded;
        bool fits;
        try
        {
            fits = RegistryHeaderEncoding.TryEncode(text, maximum, out encoded);
        }
        catch (FormatException exception)
        {
            throw Error("header_error", path, "A metadata value cannot be represented within the HTTP header budget.", name, exception.GetType().Name);
        }

        if (!fits)
        {
            if (budget.IsResponse)
            {
                throw new RegistryException(new("too_large", "", "The prepared response headers exceed their byte budget."));
            }

            throw Error("header_error", path, "A metadata value cannot be represented within the HTTP header budget.", name, nameof(FormatException));
        }

        budget.Add(name, encoded);
        headers.Add(name, encoded);
    }

    private static RegistryException Error(string code, string path, string message, string name, string? cause = null)
    {
        var failure = new RegistryException(new(code, path, message));
        failure.Data["xregistry.args"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = name };
        if (cause is not null)
        {
            failure.Data["xregistry.cause"] = cause;
        }

        return failure;
    }

    private static bool IsScalar(JsonElement value) => value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;
    private static bool Scalar(RegistryValueType type) => type is not (RegistryValueType.Array or RegistryValueType.Map or RegistryValueType.Object);

    private static bool HasScalarSizeLimit(RegistryValueType type) =>
        Scalar(type) && type is not (RegistryValueType.Any or RegistryValueType.Binary);

    private sealed class HeaderField(string name, string value, int count)
    {
        internal string Name { get; } = name;
        internal string Value { get; } = value;
        internal int Count { get; } = count;
        internal string? Decoded { get; set; }
    }

    private sealed class HeaderModel(Dictionary<string, RegistryAttributeDefinition> active, HashSet<string> uncertain, string path)
    {
        internal bool IsDeclared(string attribute) => active.ContainsKey(attribute);

        internal RegistryAttributeDefinition? Find(string attribute, string header)
        {
            if (uncertain.Contains(attribute) || !active.ContainsKey(attribute) && uncertain.Contains("*"))
            {
                throw Error("header_error", path,
                    "A conditional header needs an explicit discriminator context; a discriminator is absent or ignored.", header);
            }

            return active.GetValueOrDefault(attribute) ?? active.GetValueOrDefault("*");
        }
    }

    private sealed class HeaderBudget(RegistryHeaderMetadataOptions options, RegistryHeaderMetadataDirection direction, string path)
    {
        private long _bytes;
        private long _count;

        internal bool IsResponse => direction == RegistryHeaderMetadataDirection.Response;

        internal void ChargeWork(long count) => options.ChargeWork?.Invoke(count);

        internal void Add(string name, string value)
        {
            ChargeWork(1L + name.Length + value.Length);
            try
            {
                _bytes += (long)s_utf8.GetByteCount(name) + s_utf8.GetByteCount(value) + 4;
            }
            catch (EncoderFallbackException)
            {
                throw Error("header_error", path, "An attribute header has invalid quoting or percent encoding.", name, nameof(EncoderFallbackException));
            }

            if (++_count > options.MaxHeaderCount || _bytes > options.MaxHeaderBytes)
            {
                var request = direction == RegistryHeaderMetadataDirection.ClientInput;
                throw new RegistryException(new(request ? "request_headers_too_large" : "too_large", request ? path : "",
                    _count > options.MaxHeaderCount ? "The headers exceed their field count budget." :
                        request ? "The request headers exceed their byte budget." : "The prepared response headers exceed their byte budget."));
            }
        }
    }
}
