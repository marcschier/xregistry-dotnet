// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Http;

namespace XRegistry.Federation;

internal static class FederationJson
{
    internal static bool TryParseConcreteMediaType(string? value, [NotNullWhen(true)] out MediaTypeHeaderValue? parsed) =>
        RegistryHeaderMetadata.TryParseConcreteMediaType(value, out parsed);

    internal static bool SameDocumentMediaType(string expected, string? actual, FederationReadBudget budget)
    {
        if (actual is null) { return false; }
        var exact = string.Equals(expected, actual, StringComparison.Ordinal);
        budget.ChargeWork(expected.Length + (exact ? 0L : actual.Length));
        if (!TryParseConcreteMediaType(expected, out var left)) { return false; }
        if (exact) { return true; }
        if (!TryParseConcreteMediaType(actual, out var right) ||
            !string.Equals(left.MediaType, right.MediaType, StringComparison.OrdinalIgnoreCase) ||
            left.Parameters.Count != right.Parameters.Count)
        {
            return false;
        }
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in left.Parameters)
        {
            if (parameter.Value is not { } value || !parameters.TryAdd(parameter.Name, Unquote(value))) { return false; }
        }
        foreach (var parameter in right.Parameters)
        {
            if (parameter.Value is not { } value || !parameters.Remove(parameter.Name, out var expectedValue) ||
                !string.Equals(expectedValue, Unquote(value), parameter.Name.Equals("charset", StringComparison.OrdinalIgnoreCase)
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    internal static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"') { return value; }
        var content = value.AsSpan(1, value.Length - 2);
        if (!content.Contains('\\')) { return content.ToString(); }
        var decoded = new System.Text.StringBuilder(content.Length);
        for (var index = 0; index < content.Length; index++)
        {
            if (content[index] == '\\') { index++; }
            decoded.Append(content[index]);
        }
        return decoded.ToString();
    }

    internal static FederationException Invalid(string message) =>
        new(FederationErrorCode.InvalidPackage, message);

    internal static JsonElement Parse(ReadOnlyMemory<byte> bytes, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) => ParseSpan(bytes.Span, budget, cancellationToken);

    internal static JsonElement ParseSpan(ReadOnlySpan<byte> bytes, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        budget ??= new();
        cancellationToken.ThrowIfCancellationRequested();
        budget.CheckObjectBytes(bytes.Length);
        try
        {
            var json = RegistryJson.Parse(bytes, new RegistryJsonLimits
            {
                MaxBytes = budget.Limits.MaxObjectBytes,
                MaxDepth = budget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork),
            });
            RequireObject(json.RootElement);
            CountWork(json.RootElement, budget, cancellationToken);
            return json.RootElement;
        }
        catch (RegistryException exception)
        {
            throw FromCore(exception);
        }
    }

    internal static void ValidateKeys(JsonElement value)
    {
        try
        {
            RegistryJson.FromElement(value);
        }
        catch (RegistryException exception)
        {
            throw FromCore(exception);
        }
    }

    internal static FederationException FromCore(RegistryException exception) =>
        new(exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal)
                ? FederationErrorCode.LimitExceeded : FederationErrorCode.InvalidPackage,
            exception.Message, exception.Diagnostic.Code, exception);

    internal static bool EqualBounded(JsonElement left, JsonElement right,
        FederationReadBudget budget, CancellationToken cancellationToken, int? maxBytes = null) =>
        JsonNode.DeepEquals(BoundedNode(left, budget, cancellationToken, maxBytes),
            BoundedNode(right, budget, cancellationToken, maxBytes));

    internal static JsonObject BoundedObject(JsonElement value, FederationReadBudget budget, CancellationToken cancellationToken) =>
        BoundedNode(value, budget, cancellationToken) as JsonObject ?? throw Invalid("Expected a JSON object.");

    private static JsonNode? BoundedNode(JsonElement value, FederationReadBudget budget,
        CancellationToken cancellationToken, int? maxBytes = null)
    {
        CountWork(value, budget, cancellationToken);
        try
        {
            RegistryJson.ValidateElement(value, new RegistryJsonLimits
            {
                MaxBytes = maxBytes ?? budget.Limits.MaxObjectBytes,
                MaxDepth = budget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork)
            });
        }
        catch (RegistryException exception)
        {
            throw FromCore(exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Materialize(value.Clone());
    }

    internal static JsonNode? Materialize(JsonElement owned) => owned.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.Object => JsonObject.Create(owned),
        JsonValueKind.Array => JsonArray.Create(owned),
        _ => JsonValue.Create(owned)
    };

    internal static void CountWork(JsonElement value, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                CountWork(property.Value, budget, cancellationToken);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                CountWork(item, budget, cancellationToken);
            }
        }
    }

    internal static int CountPointerDepth(string pointer, CancellationToken cancellationToken)
    {
        var depth = 0;
        foreach (var character in pointer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (character == '/') { depth++; }
        }
        return depth;
    }

    internal static void ChargeDomainField(JsonElement metadata, string name, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty(name, out var value))
        {
            budget.ChargeWork(1L + value.GetRawText().Length);
        }
    }

    internal static void RequireObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("Expected a JSON object.");
        }
    }

    internal static JsonElement Required(JsonElement value, string name)
    {
        RequireObject(value);
        return value.TryGetProperty(name, out var property)
            ? property : throw Invalid($"Missing required field '{name}'.");
    }

    internal static string String(JsonElement value, string name, bool allowEmpty = false)
    {
        var property = Required(value, name);
        if (property.ValueKind != JsonValueKind.String ||
            (!allowEmpty && property.GetString()!.Length == 0))
        {
            throw Invalid($"Field '{name}' must be {(allowEmpty ? "a" : "a nonempty")} string.");
        }
        return property.GetString()!;
    }

    internal static ulong Unsigned(JsonElement value, string name)
    {
        var property = Required(value, name);
        return property.ValueKind == JsonValueKind.Number && property.TryGetUInt64(out var number)
            ? number : throw Invalid($"Field '{name}' must be an unsigned integer.");
    }

    internal static BigInteger Priority(JsonElement value)
    {
        var number = Required(value, "priority");
        if (number.ValueKind != JsonValueKind.Number)
        {
            throw Invalid("Priority must be an unsigned integer.");
        }
        var parsed = RegistryNumber.FromElement(number);
        if (!parsed.IsInteger || parsed.Significand.Sign < 0)
        {
            throw Invalid("Priority must be an unsigned integer.");
        }
        return parsed.ToBigInteger();
    }

    internal static void UriReference(string value)
    {
        // Absolute parsing can interpret rooted URI-references as implicit file URIs.
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            if (UriSyntax.IsReference(value, out _, out var hasNonEmptyUserInfo))
            {
                DenyDocumentCredentials(hasNonEmptyUserInfo);
            }
            else
            {
                _ = AbsoluteUri("https:" + value);
            }
            return;
        }
        if (value.StartsWith('/'))
        {
            if (!Uri.IsWellFormedUriString("https://wot.invalid" + value, UriKind.Absolute))
            {
                throw Invalid("Invalid URI reference.");
            }
            return;
        }

        var absolute = Uri.TryCreate(value, UriKind.Absolute, out _);
        var candidate = absolute ? value : "https://wot.invalid/" + value;
        if (!Uri.IsWellFormedUriString(candidate, UriKind.Absolute))
        {
            throw Invalid("Invalid URI reference.");
        }
        if (absolute)
        {
            AbsoluteUri(value);
        }
    }

    internal static bool DocumentUrlReference(string value, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + value.Length);
        if (!UriSyntax.IsReference(value, out var absolute, out var hasNonEmptyUserInfo))
        {
            throw Invalid("Invalid URI reference.");
        }
        DenyDocumentCredentials(hasNonEmptyUserInfo);
        cancellationToken.ThrowIfCancellationRequested();
        return absolute;
    }

    internal static void DocumentAbsoluteReference(string value, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + value.Length);
        if (UriSyntax.IsReference(value, out var absolute, out var hasNonEmptyUserInfo))
        {
            if (!absolute)
            {
                throw Invalid("Expected an absolute URI.");
            }
            DenyDocumentCredentials(hasNonEmptyUserInfo);
        }
        else
        {
            budget.ChargeWork(1L + value.Length);
            _ = AbsoluteUri(value);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void DenyDocumentCredentials(bool hasNonEmptyUserInfo)
    {
        if (hasNonEmptyUserInfo)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Embedded credentials are prohibited.");
        }
    }

    internal static void Fields(JsonElement value, params ReadOnlySpan<string> allowed)
    {
        RequireObject(value);
        foreach (var property in value.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw Invalid("Unexpected field in a closed format object.");
            }
        }
    }

    internal static Uri AbsoluteUri(string value)
    {
        if (value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !Uri.IsWellFormedUriString(value, UriKind.Absolute))
        {
            throw Invalid("Expected an absolute URI.");
        }
        if (uri.UserInfo.Length != 0)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Embedded credentials are prohibited.");
        }
        return uri;
    }

    internal static Uri WithoutFragment(Uri uri) =>
        uri.Fragment.Length == 0 ? uri : AbsoluteUri(DocumentUriReference.SerializeDocument(uri));
}
