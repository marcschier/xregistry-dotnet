// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Validation;

/// <summary>Managed, explicitly bounded schema-document validation.</summary>
public sealed class BuiltInDocumentValidator : IDocumentValidator
{
    /// <summary>The Apache Thrift grammar revision used for the supported IDL subset.</summary>
    public const string ThriftGrammarRevision = ThriftOperationSelection.GrammarRevision;

    /// <inheritdoc />
    public async ValueTask<DocumentValidationResult> ValidateAsync(
        string format,
        ReadOnlyMemory<byte> document,
        DocumentValidationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(format);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        options.Validate();
        return await ValidateWithContextAsync(format, document, new ValidationContext(options, cancellationToken))
            .ConfigureAwait(false);
    }

    /// <summary>Validates a standalone vendor-owned Avro data schema and its declared type namespaces.</summary>
    /// <remarks>Use only when the caller knows every type declaration in the document is vendor-owned.
    /// Ordinary Avro validation does not infer ownership or apply this policy.</remarks>
    public static DocumentValidationResult ValidateVendorAvroSchema(string format, ReadOnlyMemory<byte> document,
        DocumentValidationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(format);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        options.Validate();
        if (!AvroSyntax.IsFormat(format))
        {
            return new(DocumentValidationStatus.Unsupported,
                [new("$", "format.unsupported", "Vendor namespace validation requires a supported Avro data schema format.")]);
        }

        var context = new ValidationContext(options, cancellationToken);
        try
        {
            var syntax = new AvroSyntax(format, context);
            syntax.Parse(document);
            RequireVendorAvroNamespaces(syntax, context);
            return new(DocumentValidationStatus.Valid);
        }
        catch (ValidationFailure failure)
        {
            return new(failure.Status, [failure.Diagnostic]);
        }
    }

    /// <summary>Validates an Avro 1.12.0 JSON protocol and the namespaces of its vendor-owned type declarations.</summary>
    /// <remarks>Use only when every declared type is vendor-owned. The policy checks effective
    /// type names, including names inherited from the protocol, not the protocol name or type aliases.</remarks>
    public static DocumentValidationResult ValidateVendorAvroProtocol(ReadOnlyMemory<byte> document,
        DocumentValidationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        options.Validate();
        var context = new ValidationContext(options, cancellationToken);
        try
        {
            _ = ReadDeclaredApiEncoding(context, "application/json", utf8Only: true);
            using var json = context.ReadJson(document);
            var syntax = new AvroSyntax("AvroProtocol/1.12.0", context);
            syntax.ReadProtocol(json.RootElement);
            RequireVendorAvroNamespaces(syntax, context);
            return new(DocumentValidationStatus.Valid);
        }
        catch (ValidationFailure failure)
        {
            return new(failure.Status, [failure.Diagnostic]);
        }
    }

    private static void RequireVendorAvroNamespaces(AvroSyntax syntax, ValidationContext context)
    {
        foreach (var (fullName, type) in syntax.NamedTypes)
        {
            var path = type.DeclarationPath + "/name";
            context.Work(1L + fullName.Length, path);
            ValidationContext.Require(!fullName.StartsWith("io.xregistry.", StringComparison.Ordinal),
                path, "avro.vendor_namespace", "Vendor-defined Avro types cannot use the io.xregistry namespace or its subnamespaces.");
        }
    }

    /// <summary>Validates an Avro 1.12.0 IDL protocol and its vendor-owned type declarations.</summary>
    /// <remarks>Use only when the root and all imports declare exclusively vendor-owned types.
    /// Imports use the caller's existing reference policy and resolver.</remarks>
    public static async ValueTask<DocumentValidationResult> ValidateVendorAvroIdlAsync(ReadOnlyMemory<byte> document,
        DocumentValidationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        options.Validate();
        var context = new ValidationContext(options, cancellationToken);
        try
        {
            await ValidateAvroIdlAsync(document, context, vendorOwned: true).ConfigureAwait(false);
            return new(DocumentValidationStatus.Valid);
        }
        catch (ValidationFailure failure)
        {
            return new(failure.Status, [failure.Diagnostic]);
        }
    }

    private static async ValueTask ValidateAvroIdlAsync(ReadOnlyMemory<byte> document, ValidationContext context,
        bool vendorOwned)
    {
        _ = ReadDeclaredApiEncoding(context, "text/plain", utf8Only: true);
        var idl = new AvroIdlSyntax(context, vendorOwned ? scope => RequireVendorAvroNamespaces(scope, context) : null);
        using var protocol = await idl.ReadProtocolAsync(document, context.Options.DocumentUri).ConfigureAwait(false);
        using var importedMainSchemas = idl.ReadImportedMainSchemas();
        using var validationTypeSchemas = idl.ReadValidationTypeSchemas();
        var syntax = new AvroSyntax("AvroProtocol/1.12.0", context);
        syntax.ReadProtocol(protocol.RootElement, importedMainSchemas?.RootElement,
            validationTypeSchemas?.RootElement, idl.MessageNamespaces, idl.IdlTypeIndices,
            idl.IdlMessageNames, idl.ValidateHiddenProtocols);
        if (vendorOwned) { RequireVendorAvroNamespaces(syntax, context); }
    }

    private static string? HttpApiFormat(string format) =>
        format.Equals("OpenAPI/3.0", StringComparison.OrdinalIgnoreCase) ? "OpenAPI/3.0" :
        format.Equals("OpenAPI/3.1", StringComparison.OrdinalIgnoreCase) ? "OpenAPI/3.1" :
        format.Equals("Swagger/2.0", StringComparison.OrdinalIgnoreCase) ? "Swagger/2.0" : null;

    internal static async ValueTask<DocumentValidationResult> ValidateWithContextAsync(
        string format, ReadOnlyMemory<byte> document, ValidationContext context)
    {
        var options = context.Options;
        try
        {
            if (JsonSchemaSyntax.IsFormat(format))
            {
                await new JsonSchemaSyntax(format, context).ValidateAsync(document).ConfigureAwait(false);
            }
            else if (format.Equals("XSD/1.0", StringComparison.OrdinalIgnoreCase))
            {
                await new XmlSchemaSyntax(context).ValidateAsync(document).ConfigureAwait(false);
            }
            else if (AvroSyntax.IsFormat(format))
            {
                new AvroSyntax(format, context).Parse(document);
            }
            else if (AvroSyntax.IsProtocolFormat(format))
            {
                _ = ReadDeclaredApiEncoding(context, "application/json", utf8Only: true);
                using var json = context.ReadJson(document);
                new AvroSyntax(format, context).ReadProtocol(json.RootElement);
            }
            else if (AvroIdlSyntax.IsFormat(format))
            {
                await ValidateAvroIdlAsync(document, context, vendorOwned: false).ConfigureAwait(false);
            }
            else if (format.Equals("OpenRPC/1.4", StringComparison.OrdinalIgnoreCase))
            {
                _ = ReadDeclaredApiEncoding(context, "application/json", utf8Only: true);
                await ApiOperationDocumentResolver.ValidateOpenRpcAsync(document, context).ConfigureAwait(false);
            }
            else if (format.Equals("Smithy/2.0", StringComparison.OrdinalIgnoreCase))
            {
                ApiOperationDocumentResolver.ValidateSmithyModel(document, context);
            }
            else if (HttpApiFormat(format) is { } httpFormat)
            {
                await ApiOperationDocumentResolver.ValidateHttpApiAsync(httpFormat, document, context).ConfigureAwait(false);
            }
            else if (format.Equals("WSDL/1.1", StringComparison.OrdinalIgnoreCase))
            {
                await ApiOperationDocumentResolver.ValidateWsdl11Async(document, context).ConfigureAwait(false);
            }
            else if (format.Equals("WSDL/2.0", StringComparison.OrdinalIgnoreCase))
            {
                await ApiOperationDocumentResolver.ValidateWsdl20Async(document, context).ConfigureAwait(false);
            }
            else if (format.Equals("Protobuf/2", StringComparison.OrdinalIgnoreCase) ||
                format.Equals("Protobuf/3", StringComparison.OrdinalIgnoreCase))
            {
                await new ProtobufSyntax(context).ValidateAsync(document, format[^1] - '0').ConfigureAwait(false);
            }
            else if (format.Equals("gRPC/proto3", StringComparison.OrdinalIgnoreCase))
            {
                _ = ReadDeclaredApiEncoding(context, "text/plain", utf8Only: true);
                await new ProtobufSyntax(context).ValidateAsync(document, 3, rootReference: "root.proto",
                    requireRootService: true, requireImportUris: options.DocumentUri is not null).ConfigureAwait(false);
            }
            else if (format.Equals("gRPC/descriptor-set", StringComparison.OrdinalIgnoreCase))
            {
                RequireDescriptorMediaType(context);
                await new GrpcDescriptorSetSyntax(context).ValidateAsync(document, options.DocumentUri)
                    .ConfigureAwait(false);
            }
            else if (GraphQlSdlSyntax.IsFormat(format))
            {
                var encoding = ReadDeclaredApiEncoding(context, "text/plain", "application/graphql");
                new GraphQlSdlSyntax(context).Validate(document, encoding);
            }
            else if (format.Equals("GraphQLIntrospection/September2025", StringComparison.OrdinalIgnoreCase))
            {
                _ = ReadDeclaredApiEncoding(context, "application/json", utf8Only: true);
                new GraphQlIntrospectionSyntax(context).Validate(document);
            }
            else if (format.Equals("Thrift", StringComparison.OrdinalIgnoreCase))
            {
                var encoding = ReadDeclaredApiEncoding(context, "text/plain");
                try
                {
                    await new ThriftIdlSyntax(context, options.DocumentUri).ValidateAsync(document, encoding).ConfigureAwait(false);
                }

                catch (UnauthorizedAccessException)
                {
                    return new(DocumentValidationStatus.Indeterminate,
                        [new("$/include", "dependency.denied", "Caller policy denied access to a Thrift include.")]);
                }
            }
            else if (format.Equals("JsonStructure", StringComparison.OrdinalIgnoreCase) ||
                format.Equals("JsonStructure/draft-04", StringComparison.OrdinalIgnoreCase))
            {
                new JsonStructureSyntax(context).Validate(document);
            }
            else
            {
                return new DocumentValidationResult(DocumentValidationStatus.Unsupported,
                    [new("$", "format.unsupported", $"The format '{format}' is not supported.")]);
            }

            return new DocumentValidationResult(DocumentValidationStatus.Valid);
        }
        catch (ValidationFailure failure)
        {
            return new DocumentValidationResult(failure.Status, [failure.Diagnostic]);
        }
        catch (UnauthorizedAccessException) when (options.ResolveProtobufDescriptorSet is not null &&
            format.Equals("gRPC/descriptor-set", StringComparison.OrdinalIgnoreCase))
        {
            return new(DocumentValidationStatus.Indeterminate,
                [new("$/file/dependency", "dependency.denied", "Caller policy denied access to a Protobuf descriptor dependency.")]);
        }
        catch (UnauthorizedAccessException) when (options.ProtobufSourceTree is not null &&
            (format.Equals("Protobuf/2", StringComparison.OrdinalIgnoreCase) ||
             format.Equals("Protobuf/3", StringComparison.OrdinalIgnoreCase) ||
             format.Equals("gRPC/proto3", StringComparison.OrdinalIgnoreCase)))
        {
            return new(DocumentValidationStatus.Indeterminate,
                [new("$/import", "dependency.denied", "Caller policy denied access to a Protobuf import.")]);
        }
    }

    private static void RequireDescriptorMediaType(ValidationContext context)
    {
        if (context.Options.DocumentContentType is not { } contentType) { return; }
        context.Work(contentType.Length + 1L, "$");
        if (!ApiOperationDocumentResolver.IsDeclaredMediaType(contentType) ||
            !contentType.Split(';', 2)[0].Trim().Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "contenttype.unsupported",
                "The gRPC descriptor set requires application/octet-stream content.");
        }
    }

    private static RegistryDocumentTextEncoding? ReadDeclaredApiEncoding(ValidationContext context,
        string mediaType, string? alternative = null, bool utf8Only = false)
    {
        if (context.Options.DocumentContentType is not { } contentType) { return null; }
        context.Work(contentType.Length + 1L, "$");
        var declared = contentType.Split(';', 2)[0].Trim();
        if (!RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) ||
            !ApiOperationDocumentResolver.IsDeclaredMediaType(contentType) ||
            (!declared.Equals(mediaType, StringComparison.OrdinalIgnoreCase) &&
             !declared.Equals(alternative, StringComparison.OrdinalIgnoreCase)) ||
            utf8Only && encoding.Encoding is not System.Text.UTF8Encoding)
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "contenttype.unsupported",
                "The API document content type or character encoding is unsupported or ambiguous.");
        }
        return encoding;
    }

    internal static JsonElement ReadGraphQlIntrospectionEnvelope(JsonElement root, ValidationContext context)
    {
        context.Work();
        ValidationContext.Require(root.ValueKind == JsonValueKind.Object, "$", "graphql.introspection_response",
            "A GraphQL introspection response must be an object.");
        context.Work();
        ValidationContext.Require(!root.TryGetProperty("errors", out _), "$.errors", "graphql.introspection_errors",
            "A GraphQL introspection response cannot contain errors.");
        context.Work();
        ValidationContext.Require(root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object,
            "$.data", "graphql.introspection_data", "A GraphQL introspection response must contain an object data member.");
        context.Work();
        ValidationContext.Require(data.TryGetProperty("__schema", out var schema) &&
            schema.ValueKind == JsonValueKind.Object, "$.data.__schema", "graphql.introspection_schema",
            "A GraphQL introspection response must contain an object data.__schema member.");
        context.Work();
        ValidationContext.Require(!root.TryGetProperty("extensions", out var extensions) ||
            extensions.ValueKind == JsonValueKind.Object, "$.extensions", "graphql.introspection_extensions",
            "A GraphQL response extensions member must be an object.");
        return schema;
    }
}
