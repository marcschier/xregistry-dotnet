// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Collections.ObjectModel;

namespace XRegistry.Validation;

/// <summary>Identifies the syntax used by an API operation selector.</summary>
public enum ApiOperationSelectorKind
{
    /// <summary>An operation name, such as an OpenAPI operationId.</summary>
    Operation,
    /// <summary>A service and operation name.</summary>
    ServiceOperation,
    /// <summary>An interface and operation name.</summary>
    InterfaceOperation,
    /// <summary>An interface operation selected by its input and output names.</summary>
    InterfaceOperationInputOutput,
    /// <summary>A GraphQL root operation kind and field name.</summary>
    GraphQlField,
    /// <summary>An RFC 6901 pointer to an operation object.</summary>
    JsonPointer
}

/// <summary>A parsed, decoded API operation selector.</summary>
public sealed class ApiOperationSelector
{
    internal ApiOperationSelector(ApiOperationSelectorKind kind, IReadOnlyList<string> tokens)
    {
        Kind = kind;
        Tokens = tokens;
    }

    /// <summary>Gets the selector syntax.</summary>
    public ApiOperationSelectorKind Kind { get; }

    /// <summary>Gets decoded tokens in selector order. JSON Pointer tokens are already unescaped.</summary>
    public IReadOnlyList<string> Tokens { get; }
}

/// <summary>A parsed API operation reference, before entity and document resolution.</summary>
public sealed class ApiOperationReference
{
    private static readonly UTF8Encoding s_utf8 = new(false, true);

    private ApiOperationReference(string? entityReference, IReadOnlyList<string>? registryEntityPointer,
        ApiOperationSelector selector)
    {
        EntityReference = entityReference;
        RegistryEntityPointer = registryEntityPointer;
        Selector = selector;
    }

    /// <summary>Gets the XID or absolute URL before the operation fragment, or null for a document-view reference.</summary>
    public string? EntityReference { get; }

    /// <summary>Gets the decoded Registry document pointer for a document-view reference.</summary>
    public IReadOnlyList<string>? RegistryEntityPointer { get; }

    /// <summary>Gets the parsed operation selector.</summary>
    public ApiOperationSelector Selector { get; }

    /// <summary>Parses an xRegistry entity reference combined with an API operation locator.</summary>
    /// <exception cref="FormatException">The reference or selector is malformed or unsupported by this draft.</exception>
    public static ApiOperationReference Parse(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var hash = reference.IndexOf('#');
        if (hash < 0 || reference.IndexOf('#', hash + 1) >= 0)
        {
            throw Invalid("An API operation reference must contain exactly one raw fragment delimiter.");
        }

        var fragment = reference[(hash + 1)..];
        if (hash == 0)
        {
            var separator = fragment.IndexOf(':');
            if (separator <= 0 || separator == fragment.Length - 1)
            {
                throw Invalid("A document-view API reference must separate its Registry pointer and operation selector with a colon.");
            }

            var decodedPointer = PercentDecode(fragment[..separator]);
            if (!decodedPointer.StartsWith("/apigroups/", StringComparison.Ordinal))
            {
                throw Invalid("A document-view API reference must identify an API entity.");
            }

            var registryPointer = ParsePointer(decodedPointer);
            var selector = ParseSelector(fragment[(separator + 1)..]);
            return new(null, registryPointer, selector);
        }

        var entityReference = reference[..hash];
        if (entityReference.Length == 0 || fragment.Length == 0)
        {
            throw Invalid("An API operation reference requires an entity reference and a non-empty operation selector.");
        }
        ValidateEntityReference(entityReference);
        return new(entityReference, null, ParseSelector(fragment));
    }

    /// <summary>Formats an OpenAPI or Swagger operation reference using its decoded JSON Pointer tokens.</summary>
    /// <remarks>Use this form for operations without an operation ID. The caller supplies the pointer
    /// to the operation object in the referenced API Document; this method does not retrieve the Document.</remarks>
    public static string FormatJsonPointerReference(string entityReference, IReadOnlyList<string> operationPointerTokens)
    {
        ArgumentNullException.ThrowIfNull(entityReference);
        ValidateEntityReference(entityReference);
        var reference = new StringBuilder(entityReference).Append('#');
        AppendOperationPointer(reference, operationPointerTokens);
        return reference.ToString();
    }

    /// <summary>Formats an <c>operations/&lt;name&gt;</c> locator for an API Resource or Version.</summary>
    public static string FormatNamedOperationReference(string entityReference, string operationName)
    {
        ArgumentNullException.ThrowIfNull(entityReference);
        ValidateEntityReference(entityReference);
        var reference = new StringBuilder(entityReference).Append('#');
        AppendNamedOperation(reference, operationName);
        return reference.ToString();
    }

    /// <summary>Formats a <c>services/&lt;service&gt;/operations/&lt;operation&gt;</c> locator.</summary>
    /// <remarks>The caller supplies the service and operation names defined by the native API description.</remarks>
    public static string FormatServiceOperationReference(string entityReference, string serviceName, string operationName)
    {
        ArgumentNullException.ThrowIfNull(entityReference);
        ValidateEntityReference(entityReference);
        var reference = new StringBuilder(entityReference).Append('#');
        ArgumentException.ThrowIfNullOrEmpty(serviceName);
        AppendScopedOperation(reference, "services", serviceName, operationName);
        return reference.ToString();
    }

    /// <summary>Formats an interface operation locator with an optional input/output discriminator.</summary>
    /// <remarks>Supply both input and output names to distinguish an overloaded WSDL 1.1 operation.</remarks>
    public static string FormatInterfaceOperationReference(string entityReference, string interfaceName,
        string operationName, string? inputName = null, string? outputName = null)
    {
        ArgumentNullException.ThrowIfNull(entityReference);
        ValidateEntityReference(entityReference);
        var reference = new StringBuilder(entityReference).Append('#');
        AppendInterfaceOperation(reference, interfaceName, operationName, inputName, outputName);
        return reference.ToString();
    }

    /// <summary>Formats a GraphQL root field locator for a query, mutation, or subscription.</summary>
    public static string FormatGraphQlFieldReference(string entityReference, string operationKind, string fieldName)
    {
        ArgumentNullException.ThrowIfNull(entityReference);
        ValidateEntityReference(entityReference);
        var reference = new StringBuilder(entityReference).Append('#');
        AppendGraphQlField(reference, operationKind, fieldName);
        return reference.ToString();
    }

    /// <summary>Formats a document-view reference to an OpenAPI or Swagger operation object.</summary>
    /// <remarks>The entity path must identify an included API Resource or Version in the Registry
    /// document. The formatter does not check whether that document includes the entity.</remarks>
    public static string FormatDocumentViewJsonPointerReference(RegistryPath apiEntity,
        IReadOnlyList<string> operationPointerTokens)
    {
        var reference = DocumentViewReferencePrefix(apiEntity);
        AppendOperationPointer(reference, operationPointerTokens);
        return reference.ToString();
    }

    /// <summary>Formats an <c>operations/&lt;name&gt;</c> locator for an API entity in a Registry document view.</summary>
    public static string FormatDocumentViewNamedOperationReference(RegistryPath apiEntity, string operationName)
    {
        var reference = DocumentViewReferencePrefix(apiEntity);
        AppendNamedOperation(reference, operationName);
        return reference.ToString();
    }

    /// <summary>Formats a service operation locator for an API entity in a Registry document view.</summary>
    public static string FormatDocumentViewServiceOperationReference(RegistryPath apiEntity, string serviceName,
        string operationName)
    {
        var reference = DocumentViewReferencePrefix(apiEntity);
        ArgumentException.ThrowIfNullOrEmpty(serviceName);
        AppendScopedOperation(reference, "services", serviceName, operationName);
        return reference.ToString();
    }

    /// <summary>Formats an interface operation locator for an API entity in a Registry document view.</summary>
    /// <remarks>Supply both input and output names to distinguish an overloaded WSDL 1.1 operation.</remarks>
    public static string FormatDocumentViewInterfaceOperationReference(RegistryPath apiEntity, string interfaceName,
        string operationName, string? inputName = null, string? outputName = null)
    {
        var reference = DocumentViewReferencePrefix(apiEntity);
        AppendInterfaceOperation(reference, interfaceName, operationName, inputName, outputName);
        return reference.ToString();
    }

    /// <summary>Formats a GraphQL root field locator for an API entity in a Registry document view.</summary>
    public static string FormatDocumentViewGraphQlFieldReference(RegistryPath apiEntity, string operationKind,
        string fieldName)
    {
        var reference = DocumentViewReferencePrefix(apiEntity);
        AppendGraphQlField(reference, operationKind, fieldName);
        return reference.ToString();
    }

    private static StringBuilder DocumentViewReferencePrefix(RegistryPath apiEntity)
    {
        ArgumentNullException.ThrowIfNull(apiEntity);
        if (apiEntity.IsDetails || apiEntity.GroupType != "apigroups" ||
            apiEntity.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version))
        {
            throw new ArgumentException("The entity path must identify an API Resource or Version.", nameof(apiEntity));
        }

        var reference = new StringBuilder("#/apigroups");
        AppendPointerToken(reference, apiEntity.GroupId!.Value);
        AppendPointerToken(reference, apiEntity.ResourceType!);
        AppendPointerToken(reference, apiEntity.ResourceId!.Value);
        if (apiEntity.VersionId is { } version)
        {
            reference.Append("/versions");
            AppendPointerToken(reference, version.Value);
        }
        return reference.Append(':');
    }

    private static void AppendNamedOperation(StringBuilder reference, string operationName)
    {
        ArgumentException.ThrowIfNullOrEmpty(operationName);
        AppendPointerToken(reference.Append("operations"), operationName);
    }

    private static void AppendScopedOperation(StringBuilder reference, string scope, string scopeName, string operationName)
    {
        AppendPointerToken(reference.Append(scope), scopeName);
        AppendNamedOperation(reference.Append('/'), operationName);
    }

    private static void AppendInterfaceOperation(StringBuilder reference, string interfaceName, string operationName,
        string? inputName, string? outputName)
    {
        ArgumentException.ThrowIfNullOrEmpty(interfaceName);
        AppendScopedOperation(reference, "interfaces", interfaceName, operationName);
        if (inputName is null && outputName is null) { return; }
        ArgumentException.ThrowIfNullOrEmpty(inputName);
        ArgumentException.ThrowIfNullOrEmpty(outputName);
        AppendPointerToken(reference.Append("/input"), inputName);
        AppendPointerToken(reference.Append("/output"), outputName);
    }

    private static void AppendGraphQlField(StringBuilder reference, string operationKind, string fieldName)
    {
        if (!IsGraphQlOperationKind(operationKind))
        {
            throw new ArgumentException("Expected query, mutation, or subscription.", nameof(operationKind));
        }
        ArgumentException.ThrowIfNullOrEmpty(fieldName);
        AppendPointerToken(reference.Append("operations/").Append(operationKind), fieldName);
    }

    private static bool IsGraphQlOperationKind(string value) => value is "query" or "mutation" or "subscription";

    private static void AppendOperationPointer(StringBuilder reference, IReadOnlyList<string> operationPointerTokens)
    {
        ArgumentNullException.ThrowIfNull(operationPointerTokens);
        if (operationPointerTokens.Count == 0)
        {
            throw new ArgumentException("An operation pointer must identify an object below the document root.",
                nameof(operationPointerTokens));
        }

        foreach (var token in operationPointerTokens)
        {
            AppendPointerToken(reference, token);
        }
    }

    private static void AppendPointerToken(StringBuilder reference, string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        _ = s_utf8.GetByteCount(token);
        reference.Append('/').Append(Uri.EscapeDataString(token.Replace("~", "~0", StringComparison.Ordinal)
            .Replace("/", "~1", StringComparison.Ordinal)));
    }
    private static void ValidateEntityReference(string entityReference)
    {
        if (entityReference.Contains('#', StringComparison.Ordinal) || !ApiUriSyntax.IsReference(entityReference, out var absolute))
        {
            throw Invalid("An API operation reference requires an absolute URL or a Resource or Version XID.");
        }
        if (!absolute)
        {
            RegistryPath path;
            try { path = RegistryPath.Parse(entityReference); }
            catch (RegistryException exception)
            {
                throw new FormatException("The entity reference is not a valid Core XID.", exception);
            }
            if (path.IsDetails || path.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version))
            {
                throw Invalid("The entity reference must identify a Resource or Version.");
            }
        }

    }

    private static ApiOperationSelector ParseSelector(string rawSelector)
    {
        var selector = PercentDecode(rawSelector);
        if (selector.Length != 0 && selector[0] == '/')
        {
            return new(ApiOperationSelectorKind.JsonPointer, ParsePointer(selector));
        }

        var tokens = selector.Split('/');
        if (tokens.Any(static token => token.Length == 0))
        {
            throw Invalid("API operation selector tokens must be non-empty.");
        }

        if (tokens[0] == "operations" && tokens.Length == 2)
        {
            return Create(ApiOperationSelectorKind.Operation, tokens, 1);
        }

        if (tokens[0] == "services" && tokens.Length == 4 && tokens[2] == "operations")
        {
            return Create(ApiOperationSelectorKind.ServiceOperation, tokens, 1, 3);
        }

        if (tokens[0] == "interfaces" && tokens.Length == 4 && tokens[2] == "operations")
        {
            return Create(ApiOperationSelectorKind.InterfaceOperation, tokens, 1, 3);
        }

        if (tokens[0] == "interfaces" && tokens.Length == 8 && tokens[2] == "operations" &&
            tokens[4] == "input" && tokens[6] == "output")
        {
            return Create(ApiOperationSelectorKind.InterfaceOperationInputOutput, tokens, 1, 3, 5, 7);
        }

        if (tokens[0] == "operations" && tokens.Length == 3 &&
            IsGraphQlOperationKind(tokens[1]))
        {
            return Create(ApiOperationSelectorKind.GraphQlField, tokens, 2);
        }

        throw Invalid("The API operation selector does not match a supported locator form.");
    }

    private static ApiOperationSelector Create(ApiOperationSelectorKind kind, string[] source, params int[] nameIndexes)
    {
        var tokens = (string[])source.Clone();
        foreach (var index in nameIndexes)
        {
            tokens[index] = DecodeTildeEscapes(tokens[index]);
            if (tokens[index].Length == 0)
            {
                throw Invalid("API operation selector name tokens must be non-empty.");
            }
        }

        return new(kind, Array.AsReadOnly(tokens));
    }

    private static ReadOnlyCollection<string> ParsePointer(string pointer)
    {
        if (pointer.Length == 0 || pointer[0] != '/')
        {
            throw Invalid("A JSON Pointer selector must begin with '/'.");
        }

        var rawTokens = pointer[1..].Split('/');
        if (rawTokens.Length == 0 || rawTokens.Any(static token => token.Length == 0))
        {
            throw Invalid("API Registry and JSON Pointer tokens must be non-empty.");
        }

        var tokens = new string[rawTokens.Length];
        for (var index = 0; index < rawTokens.Length; index++)
        {
            tokens[index] = DecodeTildeEscapes(rawTokens[index]);
        }

        return Array.AsReadOnly(tokens);
    }

    private static string DecodeTildeEscapes(string token)
    {
        var decoded = new StringBuilder(token.Length);
        for (var index = 0; index < token.Length; index++)
        {
            var character = token[index];
            if (character != '~')
            {
                decoded.Append(character);
                continue;
            }

            if (++index >= token.Length || token[index] is not ('0' or '1'))
            {
                throw Invalid("A selector token contains an invalid JSON Pointer tilde escape.");
            }

            decoded.Append(token[index] == '0' ? '~' : '/');
        }

        return decoded.ToString();
    }

    private static string PercentDecode(string value)
    {
        if (!ApiUriSyntax.Fragment().IsMatch(value))
        {
            throw Invalid("A reference contains an invalid URI-fragment character or percent escape.");
        }

        var bytes = new byte[value.Length];
        var count = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '%')
            {
                if (index + 2 >= value.Length ||
                    !byte.TryParse(value.AsSpan(index + 1, 2), System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out var decoded))
                {
                    throw Invalid("A reference contains an invalid percent escape.");
                }

                bytes[count++] = decoded;
                index += 2;
                continue;
            }

            bytes[count++] = (byte)character;
        }

        try
        {
            return s_utf8.GetString(bytes, 0, count);
        }
        catch (DecoderFallbackException)
        {
            throw Invalid("A reference contains invalid UTF-8 percent encoding.");
        }
    }

    private static FormatException Invalid(string message) => new(message);
}
