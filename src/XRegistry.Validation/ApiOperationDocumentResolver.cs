// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using XRegistry.Http;

namespace XRegistry.Validation;

/// <summary>
/// Loads an explicitly authorized API dependency from its absolute document URI.
/// A null result means unavailable; an UnauthorizedAccessException means policy denied access.
/// The callback must enforce redirect, credential and origin policy and honor cancellation.
/// </summary>
public delegate ValueTask<ReadOnlyMemory<byte>?> ApiOperationDocumentDependencyResolver(
    string absoluteDocumentUri, CancellationToken cancellationToken);

/// <summary>Contains caller-acquired API dependency bytes and their declared media type.</summary>
public sealed class ApiOperationDependencyDocument
{
    /// <summary>Creates a dependency result without retrieving or validating its content.</summary>
    public ApiOperationDependencyDocument(ReadOnlyMemory<byte> content, string contentType)
    {
        ArgumentNullException.ThrowIfNull(contentType);
        Content = content;
        ContentType = contentType;
    }

    /// <summary>Gets the effective absolute retrieval URI after any caller-authorized redirects, if known.</summary>
    /// <remarks>When supplied, this URI is the base for references within the returned document.</remarks>
    public string? EffectiveUri { get; init; }

    /// <summary>Gets the acquired document bytes.</summary>
    public ReadOnlyMemory<byte> Content { get; }

    /// <summary>Gets the declared media type for the acquired document.</summary>
    public string ContentType { get; }
}

/// <summary>Loads an explicitly authorized API dependency and its declared media type.</summary>
/// <remarks>The callback must enforce redirect, credential and origin policy and honor cancellation.</remarks>
public delegate ValueTask<ApiOperationDependencyDocument?> ApiOperationDocumentContentResolver(
    string absoluteDocumentUri, CancellationToken cancellationToken);

/// <summary>Describes the API document formats and selectors handled by the optional resolver.</summary>
public sealed class ApiOperationResolverCapabilities
{
    internal ApiOperationResolverCapabilities()
    {
        Formats = Array.AsReadOnly(["OpenAPI/3.0", "OpenAPI/3.1", "Swagger/2.0", "OpenRPC/1.4",
            "AvroProtocol/1.12.0", "AvroIDL/1.12.0", "Smithy/2.0", "gRPC/proto3", "gRPC/descriptor-set",
            "WSDL/1.1", "WSDL/2.0", "GraphQL/September2025", "GraphQLIntrospection/September2025", "Thrift"]);
        ContentTypes = Array.AsReadOnly(["application/json", "application/yaml", "application/x-yaml",
            "text/yaml", "text/x-yaml", "text/plain", "application/graphql", "application/octet-stream",
            "application/xml", "text/xml", "application/wsdl+xml"]);
        Selectors = Array.AsReadOnly([ApiOperationSelectorKind.Operation, ApiOperationSelectorKind.JsonPointer,
            ApiOperationSelectorKind.ServiceOperation, ApiOperationSelectorKind.InterfaceOperation,
            ApiOperationSelectorKind.InterfaceOperationInputOutput, ApiOperationSelectorKind.GraphQlField]);
        SupportsCallerProvidedPathItemReferences = true;
        SupportsCallerProvidedOperationReferences = true;
        SupportsCallerProvidedWsdlImports = true;
        MaxReferencedDocuments = 32;
        SupportsApiDocumentValidation = false;
        SupportsOperationResolution = true;
    }

    /// <summary>Gets the canonical API format identifiers accepted by the resolver, which compares them case-insensitively.</summary>
    public ReadOnlyCollection<string> Formats { get; }

    /// <summary>Gets the media types accepted by the resolver.</summary>
    public ReadOnlyCollection<string> ContentTypes { get; }

    /// <summary>Gets the selector forms accepted by the resolver.</summary>
    public ReadOnlyCollection<ApiOperationSelectorKind> Selectors { get; }

    /// <summary>Gets whether operationId selection follows Path Item references supplied by the caller.</summary>
    public bool SupportsCallerProvidedPathItemReferences { get; }

    /// <summary>
    /// Gets whether OpenAPI/Swagger and OpenRPC selection can follow operation references through a caller-supplied resolver.
    /// </summary>
    public bool SupportsCallerProvidedOperationReferences { get; }

    /// <summary>Gets whether WSDL 1.1 imports and WSDL 2.0 imports/includes use the explicit caller dependency resolver.</summary>
    public bool SupportsCallerProvidedWsdlImports { get; }

    /// <summary>Gets the maximum number of distinct referenced documents loaded for one resolution.</summary>
    public int MaxReferencedDocuments { get; }

    /// <summary>Gets the inclusive per-document byte limit.</summary>
    public int MaxDocumentBytes { get; } = 1_048_576;

    /// <summary>Gets the inclusive operation-wide document byte limit.</summary>
    public long MaxTotalDocumentBytes { get; } = 4_194_304;

    /// <summary>Gets the inclusive reference-chain depth limit.</summary>
    public int MaxReferenceDepth { get; } = 64;

    /// <summary>Gets the inclusive document nesting depth limit.</summary>
    public int MaxDocumentDepth { get; } = 64;

    /// <summary>Gets the inclusive operation-wide parsed JSON node or source token limit.</summary>
    public int MaxDocumentNodes { get; } = 100_000;

    /// <summary>Gets the operation deadline, including caller-provided dependency retrieval.</summary>
    public TimeSpan MaxDuration { get; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets whether full API document validation is available.</summary>
    public bool SupportsApiDocumentValidation { get; }

    /// <summary>Gets whether operation resolution is available.</summary>
    public bool SupportsOperationResolution { get; }
}

/// <summary>A selected gRPC source method with resolved native Protobuf message types.</summary>
public sealed class GrpcOperationSelection
{
    internal GrpcOperationSelection(string serviceName, string methodName, string requestType,
        string responseType, bool clientStreaming, bool serverStreaming)
    {
        ServiceName = serviceName;
        MethodName = methodName;
        RequestType = requestType;
        ResponseType = responseType;
        ClientStreaming = clientStreaming;
        ServerStreaming = serverStreaming;
    }

    /// <summary>Gets the package-qualified service name without a leading dot.</summary>
    public string ServiceName { get; }

    /// <summary>Gets the case-sensitive RPC method name.</summary>
    public string MethodName { get; }

    /// <summary>Gets the resolved package-qualified request message name without a leading dot.</summary>
    public string RequestType { get; }

    /// <summary>Gets the resolved package-qualified response message name without a leading dot.</summary>
    public string ResponseType { get; }

    /// <summary>Gets whether the method permits client streaming.</summary>
    public bool ClientStreaming { get; }

    /// <summary>Gets whether the method permits server streaming.</summary>
    public bool ServerStreaming { get; }
}

/// <summary>An API operation selection or an explicit resolution outcome.</summary>
public sealed class ApiOperationResolutionResult
{
    internal ApiOperationResolutionResult(ApiOperationResolutionStatus status, DocumentDiagnostic? diagnostic = null,
        JsonElement operation = default, string? documentPath = null, Uri? documentUri = null,
        GrpcOperationSelection? grpcOperation = null, WsdlOperationSelection? wsdlOperation = null,
        Wsdl20OperationSelection? wsdl20Operation = null, string? avroMessageNamespace = null,
        GraphQlOperationSelection? graphQlOperation = null, ThriftOperationSelection? thriftOperation = null,
        IReadOnlyList<DocumentDiagnostic>? warnings = null)
    {
        var nativeSelections = (grpcOperation is null ? 0 : 1) + (wsdlOperation is null ? 0 : 1) +
            (wsdl20Operation is null ? 0 : 1) + (graphQlOperation is null ? 0 : 1) + (thriftOperation is null ? 0 : 1);
        var jsonSelection = nativeSelections == 0 && operation.ValueKind == JsonValueKind.Object &&
            !string.IsNullOrEmpty(documentPath);
        var nativeSelection = nativeSelections == 1 && operation.ValueKind == JsonValueKind.Undefined &&
            documentPath is null;
        if (status == ApiOperationResolutionStatus.Selected &&
                !(jsonSelection || nativeSelection) ||
            status != ApiOperationResolutionStatus.Selected &&
                (diagnostic is null || nativeSelections != 0) ||
            avroMessageNamespace is not null && (status != ApiOperationResolutionStatus.Selected || !jsonSelection))
        {
            throw new ArgumentException("A selected operation or a diagnostic is required.");
        }

        Status = status;
        Diagnostic = diagnostic;
        Warnings = warnings is { Count: > 0 } ? Array.AsReadOnly(warnings.ToArray()) : [];
        Operation = operation.ValueKind == JsonValueKind.Undefined ? default : operation.Clone();
        DocumentPath = documentPath;
        DocumentUri = documentUri;
        GrpcOperation = grpcOperation;
        WsdlOperation = wsdlOperation;
        Wsdl20Operation = wsdl20Operation;
        AvroMessageNamespace = avroMessageNamespace;
        GraphQlOperation = graphQlOperation;
        ThriftOperation = thriftOperation;
    }

    /// <summary>Gets the resolution outcome.</summary>
    public ApiOperationResolutionStatus Status { get; }

    /// <summary>Gets the native JSON operation, method or protocol message; undefined for source and WSDL selections.</summary>
    public JsonElement Operation { get; }

    /// <summary>Gets the document-local JSON Pointer for a JSON selection; null for source and WSDL selections.</summary>
    public string? DocumentPath { get; }

    /// <summary>Gets the source document URI when known.</summary>
    public Uri? DocumentUri { get; }

    /// <summary>
    /// Gets the selected Avro message's defining namespace; an empty string denotes the null namespace.
    /// The value is null for non-Avro selections and failures.
    /// </summary>
    public string? AvroMessageNamespace { get; }

    /// <summary>Gets the selected native WSDL operation, or null for other selections and failures.</summary>
    public WsdlOperationSelection? WsdlOperation { get; }

    /// <summary>Gets the selected native WSDL 2.0 operation, or null for other selections and failures.</summary>
    public Wsdl20OperationSelection? Wsdl20Operation { get; }

    /// <summary>Gets the selected gRPC source method, or null for other outcomes and JSON selections.</summary>
    public GrpcOperationSelection? GrpcOperation { get; }

    /// <summary>Gets the selected GraphQL root field, or null for other outcomes.</summary>
    public GraphQlOperationSelection? GraphQlOperation { get; }

    /// <summary>Gets the selected Thrift IDL method, or null for other outcomes.</summary>
    public ThriftOperationSelection? ThriftOperation { get; }

    /// <summary>Gets the diagnostic for a non-selection outcome.</summary>
    public DocumentDiagnostic? Diagnostic { get; }

    /// <summary>Gets non-fatal findings reported while resolving the operation.</summary>
    public IReadOnlyList<DocumentDiagnostic> Warnings { get; }
}

/// <summary>Reports why an API operation selector did not produce one operation.</summary>
public enum ApiOperationResolutionStatus
{
    /// <summary>Exactly one operation was selected.</summary>
    Selected,

    /// <summary>The document, format declaration, or selected value is invalid.</summary>
    Invalid,

    /// <summary>No matching operation exists in the supplied document.</summary>
    NotFound,

    /// <summary>More than one operation matches the selector.</summary>
    Ambiguous,

    /// <summary>The format, content type, or selector form is not supported.</summary>
    Unsupported,

    /// <summary>An unresolved document reference prevents a conclusive result.</summary>
    Indeterminate,

    /// <summary>Caller policy denied access to a required dependency.</summary>
    Denied,
}

/// <summary>Selects native operations from acquired API documents, supported source formats and WSDL.</summary>
public static partial class ApiOperationDocumentResolver
{
    private static readonly string[] s_methods =
        ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    [GeneratedRegex(@"\A1\.4\.(?:0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex OpenRpcVersion();

    [GeneratedRegex(@"\A3\.[01]\.[0-9]+(?:-[^\r\n]+)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex OpenApiVersion();

    [GeneratedRegex(@"\{[^{}]+\}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PathTemplateExpression();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MediaTypeComponent();

    internal static bool IsDeclaredMediaType(string value)
    {
        if (!RegistryHeaderMetadata.TryParseConcreteMediaType(value, out var mediaType) || mediaType.MediaType is null)
        {
            return false;
        }
        var name = mediaType.MediaType;
        var slash = name.IndexOf('/');
        if (slash is < 1 or > 127 || name.Length - slash - 1 is < 1 or > 127 ||
            !MediaTypeComponent().IsMatch(name.AsSpan(0, slash)) ||
            !MediaTypeComponent().IsMatch(name.AsSpan(slash + 1)))
        {
            return false;
        }
        return true;
    }

    /// <summary>Gets the exact optional resolution features available from this implementation.</summary>
    public static ApiOperationResolverCapabilities Capabilities { get; } = new();

    /// <summary>Resolves an operation selector without invoking a dependency resolver.</summary>
    public static ApiOperationResolutionResult Resolve(string format, string contentType,
        ReadOnlyMemory<byte> document, ApiOperationReference reference,
        CancellationToken cancellationToken = default)
    {
        return ResolveAsync(format, contentType, document, reference, cancellationToken: cancellationToken)
            .AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Resolves an operation selector and uses only the reference documents returned by the supplied callback.
    /// No network access occurs unless the callback performs it.
    /// </summary>
    public static async ValueTask<ApiOperationResolutionResult> ResolveAsync(string format, string contentType,
        ReadOnlyMemory<byte> document, ApiOperationReference reference, Uri? documentUri = null,
        ApiOperationDocumentDependencyResolver? resolveReference = null,
        CancellationToken cancellationToken = default)
    {
        return await ResolveRequestAsync(format, contentType, document, reference, documentUri, resolveReference,
            null, false, false, false, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves a gRPC Proto3 operation against a caller-supplied virtual source tree.</summary>
    /// <remarks>The callback receives exact, case-sensitive import names relative to the virtual root,
    /// not URIs or paths relative to the importing file. The supplied entry is not requested again.
    /// This method does not search the filesystem or use the document URI as an import base.</remarks>
    public static ValueTask<ApiOperationResolutionResult> ResolveGrpcSourceTreeAsync(
        string contentType, ReadOnlyMemory<byte> document, ApiOperationReference reference, string entryPath,
        DocumentReferenceResolver resolveImport, Uri? documentUri = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entryPath);
        ArgumentNullException.ThrowIfNull(resolveImport);
        if (!ProtobufSyntax.IsVirtualPath(entryPath))
        {
            throw new ArgumentException("The entry path must be a nonempty relative virtual filename without dot segments.", nameof(entryPath));
        }
        return ResolveRequestAsync("gRPC/proto3", contentType, document, reference, documentUri, null,
            null, false, false, false, new() { ProtobufSourceTree = new(entryPath, resolveImport) }, cancellationToken);
    }

    /// <summary>Resolves a gRPC operation in a binary descriptor set with caller-supplied descriptor dependencies.</summary>
    /// <remarks>Each lookup uses the exact virtual filename, not a URI. The callback must return a binary
    /// FileDescriptorSet containing the requested file. The optional document URI is result metadata only.</remarks>
    public static ValueTask<ApiOperationResolutionResult> ResolveGrpcDescriptorTreeAsync(
        ReadOnlyMemory<byte> document, ApiOperationReference reference, DocumentReferenceResolver resolveDescriptorSet,
        Uri? documentUri = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolveDescriptorSet);
        return ResolveRequestAsync("gRPC/descriptor-set", "application/octet-stream", document, reference,
            documentUri, null, null, false, false, false,
            new() { ResolveProtobufDescriptorSet = resolveDescriptorSet }, cancellationToken);
    }

    /// <summary>Checks the application inventory against authoritative UTF-8 SDL before selecting
    /// a field in a September 2025 GraphQL introspection response.</summary>
    public static ValueTask<ApiOperationResolutionResult> ResolveGraphQlIntrospectionAsync(string contentType,
        ReadOnlyMemory<byte> document, ApiOperationReference reference, ReadOnlyMemory<byte> inventorySdl,
        CancellationToken cancellationToken = default) =>
        ResolveRequestAsync("GraphQLIntrospection/September2025", contentType, document, reference, null,
            null, null, false, false, false, new() { GraphQlInventorySdl = inventorySdl }, cancellationToken);

    /// <summary>Resolves a Thrift operation using the caller's include search policy.</summary>
    /// <remarks>The callback receives the containing document's effective URI and the authored include path.</remarks>
    public static ValueTask<ApiOperationResolutionResult> ResolveThriftSourceAsync(string contentType,
        ReadOnlyMemory<byte> document, ApiOperationReference reference, Uri documentUri,
        ThriftIncludeResolver resolveInclude, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(resolveInclude);
        return ResolveRequestAsync("Thrift", contentType, document, reference, documentUri, null, null,
            false, false, false, new() { ResolveThriftInclude = resolveInclude }, cancellationToken);
    }

    /// <summary>Resolves an OpenAPI, Swagger, OpenRPC, WSDL, or Thrift operation with caller-supplied dependency media types.</summary>
    /// <remarks>Every external dependency is acquired only through the supplied callback.</remarks>
    public static async ValueTask<ApiOperationResolutionResult> ResolveWithContentTypesAsync(string format,
        string contentType, ReadOnlyMemory<byte> document, ApiOperationReference reference, Uri? documentUri,
        ApiOperationDocumentContentResolver? resolveReference, CancellationToken cancellationToken = default)
    {
        return await ResolveRequestAsync(format, contentType, document, reference, documentUri, null,
            resolveReference, true, false, false, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves an OpenAPI 3.0 or Swagger 2.0 operation and checks reached legacy schema references.</summary>
    /// <remarks>The callback supplies all external dependencies, including schemas. No dialect URI is fetched.
    /// These checks do not prove complete Schema Object conformance or validate instances.</remarks>
    public static ValueTask<ApiOperationResolutionResult> ResolveWithLegacySchemasAsync(string format,
        string contentType, ReadOnlyMemory<byte> document, ApiOperationReference reference, Uri? documentUri,
        ApiOperationDocumentContentResolver? resolveReference, CancellationToken cancellationToken = default) =>
        ResolveRequestAsync(format, contentType, document, reference, documentUri, null, resolveReference,
            true, true, false, null, cancellationToken);

    /// <summary>Resolves an OpenAPI 3.1 operation and checks standalone schemas and referenced schema components.</summary>
    /// <remarks>Only the supplied callback can acquire dependencies. This does not evaluate instances or dynamic scope.</remarks>
    public static ValueTask<ApiOperationResolutionResult> ResolveWithOpenApi31SchemasAsync(string contentType,
        ReadOnlyMemory<byte> document, ApiOperationReference reference, Uri? documentUri,
        ApiOperationDocumentContentResolver? resolveReference, CancellationToken cancellationToken = default) =>
        ResolveRequestAsync("OpenAPI/3.1", contentType, document, reference, documentUri, null, resolveReference,
            true, false, true, null, cancellationToken);

    private static async ValueTask<ApiOperationResolutionResult> ResolveRequestAsync(string format, string contentType,
        ReadOnlyMemory<byte> document, ApiOperationReference reference, Uri? documentUri,
        ApiOperationDocumentDependencyResolver? resolveReference,
        ApiOperationDocumentContentResolver? resolveContentReference, bool requireContentAwareFormat, bool resolveLegacySchemas,
        bool resolveOpenApi31Schemas, DocumentValidationOptions? dependencyOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(contentType);
        ArgumentNullException.ThrowIfNull(reference);
        if (documentUri is { IsAbsoluteUri: false })
        {
            throw new ArgumentException("The API document URI must be absolute.", nameof(documentUri));
        }
        cancellationToken.ThrowIfCancellationRequested();

        using var deadline = new CancellationTokenSource(Capabilities.MaxDuration);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await ResolveCoreAsync(format, contentType, document, reference, documentUri, resolveReference,
                resolveContentReference, requireContentAwareFormat, resolveLegacySchemas,
                resolveOpenApi31Schemas, dependencyOptions, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.duration",
                "The API operation resolution deadline was exceeded.");
        }
    }

    private static async ValueTask<ApiOperationResolutionResult> ResolveCoreAsync(string format, string contentType,
        ReadOnlyMemory<byte> document, ApiOperationReference reference, Uri? documentUri,
        ApiOperationDocumentDependencyResolver? resolveReference,
        ApiOperationDocumentContentResolver? resolveContentReference, bool requireContentAwareFormat, bool resolveLegacySchemas,
        bool resolveOpenApi31Schemas, DocumentValidationOptions? dependencyOptions,
        CancellationToken cancellationToken)
    {
        var supportedFormat = Capabilities.Formats.FirstOrDefault(
            candidate => string.Equals(candidate, format, StringComparison.OrdinalIgnoreCase));
        if (supportedFormat is null)
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "format.unsupported",
                $"The API format '{format}' is not supported.");
        }
        format = supportedFormat;
        if (resolveLegacySchemas && format is not ("OpenAPI/3.0" or "Swagger/2.0"))
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "format.unsupported",
                "External legacy schema checks support OpenAPI 3.0 and Swagger 2.0 only.");
        }
        var http = format is "OpenAPI/3.0" or "OpenAPI/3.1" or "Swagger/2.0";
        if (requireContentAwareFormat && !http && format is not ("OpenRPC/1.4" or "WSDL/1.1" or "WSDL/2.0" or "Thrift"))
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "format.unsupported",
                "Content-aware dependency resolution supports OpenAPI, Swagger, OpenRPC, WSDL, and Thrift formats only.");
        }
        var grpc = format is "gRPC/proto3" or "gRPC/descriptor-set";
        var grpcDescriptorSet = format == "gRPC/descriptor-set";
        var avroIdl = format == "AvroIDL/1.12.0";
        var graphQl = format == "GraphQL/September2025";
        var graphQlIntrospection = format == "GraphQLIntrospection/September2025";
        var thrift = format == "Thrift";
        if (format == "WSDL/1.1")
        {
            return await ResolveWsdl11Async(contentType, document, reference.Selector, documentUri, resolveReference,
                resolveContentReference,
                cancellationToken).ConfigureAwait(false);
        }
        if (format == "WSDL/2.0")
        {
            return await ResolveWsdl20Async(contentType, document, reference.Selector, documentUri, resolveReference,
                resolveContentReference, cancellationToken).ConfigureAwait(false);
        }
        if ((http || format == "OpenRPC/1.4") && !IsDeclaredMediaType(contentType))
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.contenttype",
                "The API document media type is malformed.");
        }
        var yaml = http && IsYamlContentType(contentType);
        var expectedContentType = grpcDescriptorSet ? "application/octet-stream" :
            grpc || avroIdl || graphQl || thrift ? "text/plain" : "application/json";
        var mediaType = MediaType(contentType);
        var smithyIdl = format == "Smithy/2.0" && string.Equals(mediaType, "text/plain", StringComparison.OrdinalIgnoreCase);
        var graphQlContentType = graphQl && string.Equals(mediaType, "application/graphql",
            StringComparison.OrdinalIgnoreCase);
        if (!yaml && !graphQlContentType && !smithyIdl &&
            !string.Equals(mediaType, expectedContentType, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "contenttype.unsupported",
                grpcDescriptorSet ? "A gRPC descriptor set requires application/octet-stream content." :
                graphQl ? "GraphQL SDL requires text/plain or application/graphql content." :
                format == "Smithy/2.0" ? "Smithy requires text/plain IDL or an application/json AST." :
                grpc || avroIdl || thrift ? "The selected source format requires text/plain content." :
                    http ? "The selected HTTP API format requires a JSON or YAML document." :
                        "The selected API format requires a JSON document.");
        }
        var selectorSupported = graphQl || graphQlIntrospection ? reference.Selector.Kind == ApiOperationSelectorKind.GraphQlField :
            grpc || thrift ? reference.Selector.Kind == ApiOperationSelectorKind.ServiceOperation :
            reference.Selector.Kind is ApiOperationSelectorKind.Operation or ApiOperationSelectorKind.JsonPointer &&
            (format is not ("OpenRPC/1.4" or "AvroProtocol/1.12.0" or "AvroIDL/1.12.0" or "Smithy/2.0") ||
                reference.Selector.Kind == ApiOperationSelectorKind.Operation);
        if (!selectorSupported)
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "selector.unsupported",
                "The API operation selector is not supported for the selected format.");
        }

        var budget = new ValidationContext(new()
        {
            MaxDocumentBytes = Capabilities.MaxDocumentBytes,
            MaxTotalBytes = Capabilities.MaxTotalDocumentBytes,
            MaxDepth = Capabilities.MaxDocumentDepth,
            MaxNodes = Capabilities.MaxDocumentNodes,
            MaxWork = 8_388_608,
            MaxReferences = Capabilities.MaxReferencedDocuments,
            DocumentUri = grpc || avroIdl ? documentUri : null,
            ResolveReference = grpc || avroIdl || thrift ? ResolveSourceDependencyAsync : null,
            ProtobufSourceTree = dependencyOptions?.ProtobufSourceTree,
            GraphQlInventorySdl = dependencyOptions?.GraphQlInventorySdl,
            ResolveProtobufDescriptorSet = dependencyOptions?.ResolveProtobufDescriptorSet,
            ResolveThriftInclude = dependencyOptions?.ResolveThriftInclude
        }, cancellationToken);
        if (smithyIdl)
        {
            if (!IsDeclaredMediaType(contentType) ||
                !RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) ||
                encoding.Encoding is not System.Text.UTF8Encoding)
            {
                return Failure(ApiOperationResolutionStatus.Unsupported, "contenttype.unsupported",
                    "Smithy IDL requires an unambiguous UTF-8 text/plain content type.");
            }
            try
            {
                using var ast = new SmithyIdlSyntax(budget).Read(document, encoding);
                return ResolveSmithyOperation(ast.RootElement, reference.Selector.Tokens[^1], documentUri, budget);
            }
            catch (ValidationFailure failure)
            {
                return new(failure.Status switch
                {
                    DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
                    DocumentValidationStatus.Indeterminate => ApiOperationResolutionStatus.Indeterminate,
                    _ => ApiOperationResolutionStatus.Invalid
                }, failure.Diagnostic);
            }
        }
        if (thrift)
        {
            if (!IsDeclaredMediaType(contentType) ||
                !RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _))
            {
                return Failure(ApiOperationResolutionStatus.Unsupported, "contenttype.unsupported",
                    "The Thrift content type or character encoding is unsupported or ambiguous.");
            }
            try
            {
                var method = await new ThriftIdlSyntax(budget, documentUri, resolveContentReference).SelectAsync(document, encoding,
                    reference.Selector.Tokens[1], reference.Selector.Tokens[3]).ConfigureAwait(false);
                return method is null
                    ? Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                        "No method matches the exact entry-document Thrift service locator.")
                    : new(ApiOperationResolutionStatus.Selected, documentUri: documentUri, thriftOperation: method);
            }
            catch (ValidationFailure failure)
            {
                return new(failure.Status switch
                {
                    DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
                    DocumentValidationStatus.Indeterminate => ApiOperationResolutionStatus.Indeterminate,
                    _ => ApiOperationResolutionStatus.Invalid
                }, failure.Diagnostic);
            }
            catch (UnauthorizedAccessException exception)
            {
                return Failure(ApiOperationResolutionStatus.Denied, "dependency.denied",
                    dependencyOptions?.ResolveThriftInclude is not null ? "Caller policy denied a Thrift dependency." :
                        $"Caller policy denied a Thrift dependency: {exception.Message}");
            }
        }
        if (graphQl || graphQlIntrospection)
        {
            if (!IsDeclaredMediaType(contentType) ||
                !RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) ||
                graphQlIntrospection && encoding.Encoding is not System.Text.UTF8Encoding)
            {
                return Failure(ApiOperationResolutionStatus.Unsupported, "contenttype.unsupported",
                    "The GraphQL content type or character encoding is unsupported or ambiguous.");
            }
            try
            {
                var operation = reference.Selector.Tokens[1];
                var name = reference.Selector.Tokens[2];
                GraphQlOperationSelection? field;
                if (graphQlIntrospection)
                {
                    field = new GraphQlIntrospectionSyntax(budget).Select(document, operation, name);
                }
                else
                {
                    var parser = new GraphQlSdlSyntax(budget);
                    parser.Validate(document, encoding);
                    field = parser.Select(operation, name);
                }
                return field is null
                    ? Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                        "No root field matches the exact GraphQL locator.")
                    : new(ApiOperationResolutionStatus.Selected, documentUri: documentUri, graphQlOperation: field);
            }
            catch (ValidationFailure failure)
            {
                return new(failure.Status switch
                {
                    DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
                    DocumentValidationStatus.Indeterminate => ApiOperationResolutionStatus.Indeterminate,
                    _ => ApiOperationResolutionStatus.Invalid
                }, failure.Diagnostic);
            }
        }
        if (avroIdl)
        {
            try
            {
                var idl = new AvroIdlSyntax(budget);
                using var protocol = await idl.ReadProtocolAsync(document, documentUri).ConfigureAwait(false);
                using var importedMainSchemas = idl.ReadImportedMainSchemas();
                using var validationTypeSchemas = idl.ReadValidationTypeSchemas();
                new AvroSyntax("AvroProtocol/1.12.0", budget)
                    .ReadProtocol(protocol.RootElement, importedMainSchemas?.RootElement,
                        validationTypeSchemas?.RootElement, idl.MessageNamespaces, idl.IdlTypeIndices,
                        idl.IdlMessageNames, idl.ValidateHiddenProtocols);
                return ResolveAvroMessage(protocol.RootElement, reference.Selector.Tokens[^1], documentUri,
                    cancellationToken, idl.MessageNamespaces);
            }
            catch (ValidationFailure failure)
            {
                return new(failure.Status switch
                {
                    DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
                    DocumentValidationStatus.Indeterminate => ApiOperationResolutionStatus.Indeterminate,
                    _ => ApiOperationResolutionStatus.Invalid
                }, failure.Diagnostic);
            }
            catch (UnauthorizedAccessException exception)
            {
                return Failure(ApiOperationResolutionStatus.Denied, "dependency.denied",
                    $"Caller policy denied an Avro IDL dependency: {exception.Message}");
            }
            catch (UriFormatException exception)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "dependency.uri",
                    $"The Avro IDL dependency URI is invalid: {exception.Message}");
            }
        }
        if (grpc)
        {
            try
            {
                GrpcOperationSelection? method;
                if (grpcDescriptorSet)
                {
                    method = await new GrpcDescriptorSetSyntax(budget).SelectAsync(document,
                        reference.Selector.Tokens[1], reference.Selector.Tokens[3], documentUri).ConfigureAwait(false);
                }
                else
                {
                    var parser = new ProtobufSyntax(budget);
                    await parser.ValidateAsync(document, 3, rootReference: "root.proto",
                        requireRootService: true, requireImportUris: true).ConfigureAwait(false);
                    method = parser.SelectRootRpc(reference.Selector.Tokens[1], reference.Selector.Tokens[3]);
                }
                return method is null
                    ? Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                        grpcDescriptorSet ? "No service method matches the exact gRPC descriptor-set locator." :
                            "No root service method matches the exact gRPC locator.")
                    : new(ApiOperationResolutionStatus.Selected, documentUri: documentUri, grpcOperation: method);
            }
            catch (ValidationFailure failure)
            {
                return new(failure.Status switch
                {
                    DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
                    DocumentValidationStatus.Indeterminate => ApiOperationResolutionStatus.Indeterminate,
                    _ => ApiOperationResolutionStatus.Invalid
                }, failure.Diagnostic);
            }
            catch (UnauthorizedAccessException exception)
            {
                return Failure(ApiOperationResolutionStatus.Denied, "dependency.denied",
                    dependencyOptions is not null ? "Caller policy denied a gRPC dependency." :
                        $"Caller policy denied a gRPC dependency: {exception.Message}");
            }
            catch (UriFormatException exception) when (dependencyOptions is null)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "dependency.uri",
                    $"The gRPC dependency URI is invalid: {exception.Message}");
            }
        }
        JsonDocument parsed;
        try
        {
            parsed = yaml ? ApiYamlDocument.Read(document, budget) : budget.ReadJson(document);
        }
        catch (ValidationFailure failure)
        {
            if (failure.Status == DocumentValidationStatus.Unsupported)
            {
                return Failure(ApiOperationResolutionStatus.Unsupported, failure.Diagnostic.Code,
                    failure.Diagnostic.Detail, failure.Diagnostic.Path);
            }
            return ParseFailure(failure, yaml ? "document.yaml" : "document.json", "$");
        }

        using (parsed)
        {
            var root = parsed.RootElement;
            if (format == "Smithy/2.0")
            {
                return ResolveSmithyOperation(root, reference.Selector.Tokens[^1], documentUri, budget);
            }
            ApiOperationResolutionResult? version;
            var schemaIndex = format == "OpenAPI/3.1" ? new OpenApi31SchemaIndex(resolveOpenApi31Schemas, root) : null;
            try
            {
                version = ValidateRoot(format, root, documentUri, budget, schemaIndex, cancellationToken);
            }
            catch (ValidationFailure failure)
            {
                return ParseFailure(failure, "document.operation", failure.Diagnostic.Path);
            }
            if (version is not null)
            {
                return version;
            }

            if (format == "AvroProtocol/1.12.0")
            {
                var selection = ResolveAvroMessage(root, reference.Selector.Tokens[^1], documentUri, cancellationToken);
                if (selection.Status is not (ApiOperationResolutionStatus.Selected or ApiOperationResolutionStatus.NotFound))
                {
                    return selection;
                }
                try
                {
                    new AvroSyntax(format, budget).ReadProtocol(root);
                }
                catch (ValidationFailure failure)
                {
                    return new(failure.Status switch
                    {
                        DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
                        DocumentValidationStatus.Indeterminate => ApiOperationResolutionStatus.Indeterminate,
                        _ => ApiOperationResolutionStatus.Invalid
                    }, failure.Diagnostic);
                }
                return selection;
            }
            try
            {
                if (documentUri is not null)
                {
                    budget.Work(1L + 3L * documentUri.OriginalString.Length, "$/selector");
                    if (resolveContentReference is not null) { budget.Work(document.Length, "$/selector"); }
                }
            }
            catch (ValidationFailure failure)
            {
                return ParseFailure(failure, "dependency.uri", "$/selector");
            }
            if (!TryWithoutFragment(documentUri, out var rootUri))
            {
                return Failure(ApiOperationResolutionStatus.Indeterminate, "dependency.base_uri",
                    "The API document URI cannot be represented without its fragment.");
            }
            using var references = new ReferenceContext(parsed, rootUri, document, resolveReference, resolveContentReference,
                budget, format, yaml, resolveLegacySchemas, schemaIndex);
            if (format == "OpenRPC/1.4")
            {
                try
                {
                    ValidateOpenRpcDocumentMetadata(root, rootUri, budget);
                    return await ResolveOpenRpcMethodAsync(root, reference.Selector.Tokens[^1], references,
                        budget, cancellationToken).ConfigureAwait(false);
                }
                catch (ValidationFailure failure)
                {
                    return new(failure.Status == DocumentValidationStatus.Indeterminate
                        ? ApiOperationResolutionStatus.Indeterminate : ApiOperationResolutionStatus.Invalid,
                        failure.Diagnostic);
                }
            }
            try
            {
                var securityFailure = await ValidateEffectiveHttpSecurityAsync(root, "$", references,
                    cancellationToken).ConfigureAwait(false);
                if (securityFailure is not null) { return securityFailure; }
                ApiOperationResolutionResult selected;
                if (reference.Selector.Kind == ApiOperationSelectorKind.JsonPointer)
                {
                    selected = await ResolvePointerAsync(format, root, reference.Selector.Tokens, references,
                        cancellationToken).ConfigureAwait(false);
                    if (selected.Status == ApiOperationResolutionStatus.Selected && references.OperationIdLinks.Count != 0)
                    {
                        var operationCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                        var failure = await CollectHttpOperationMatchesAsync(format, root, null, [], operationCounts,
                            references, budget, cancellationToken).ConfigureAwait(false);
                        selected = failure ?? ValidateOpenApiLinkOperationIds(references, operationCounts) ?? selected;
                    }
                }
                else
                {
                    selected = await ResolveOperationIdAsync(format, root, reference.Selector.Tokens[^1], references,
                        budget, cancellationToken).ConfigureAwait(false);
                }
                return resolveOpenApi31Schemas && selected.Status == ApiOperationResolutionStatus.Selected
                    ? await ValidateOpenApi31DependenciesAsync(references, cancellationToken).ConfigureAwait(false) ?? selected
                    : selected;
            }
            catch (ValidationFailure failure)
            {
                return ParseFailure(failure, "document.operation", failure.Diagnostic.Path);
            }
        }

        async ValueTask<ReadOnlyMemory<byte>?> ResolveSourceDependencyAsync(string uri, CancellationToken token)
        {
            if (!Uri.TryCreate(uri, UriKind.Absolute, out _))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "dependency.base_uri",
                    "Relative source dependencies require an absolute source document URI.");
            }
            return resolveReference is null ? null :
                await resolveReference(uri, token).AsTask().WaitAsync(token).ConfigureAwait(false);
        }
    }

    private static string MediaType(string contentType) => contentType.Split(';', 2)[0].Trim();

    private static bool IsYamlContentType(string contentType)
    {
        var mediaType = MediaType(contentType);
        return string.Equals(mediaType, "application/yaml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "application/x-yaml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "text/yaml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "text/x-yaml", StringComparison.OrdinalIgnoreCase);
    }

    internal static async ValueTask ValidateHttpApiAsync(string format, ReadOnlyMemory<byte> bytes, ValidationContext budget)
    {
        var contentType = budget.Options.DocumentContentType ?? "application/json";
        budget.Work(contentType.Length + 1L, "$");
        ValidationContext.Require(IsDeclaredMediaType(contentType), "$", "document.contenttype",
            "The API document media type is malformed.");
        var yaml = IsYamlContentType(contentType);
        if (!yaml && !string.Equals(MediaType(contentType), "application/json", StringComparison.OrdinalIgnoreCase))
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "contenttype.unsupported",
                "The HTTP API format requires a JSON or YAML document.");
        }
        if (!IsUtf8ApiRepresentation(contentType))
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "contenttype.unsupported",
                "The HTTP API document requires a UTF-8 JSON or YAML representation.");
        }
        using var document = yaml ? ApiYamlDocument.Read(bytes, budget) : budget.ReadJson(bytes);
        var root = document.RootElement;
        var token = budget.CancellationToken;
        if (budget.Options.DocumentUri is { } origin)
        {
            budget.Work(1L + 3L * origin.OriginalString.Length, "$");
        }
        if (!TryWithoutFragment(budget.Options.DocumentUri, out var rootUri))
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "dependency.base_uri",
                "The API document URI cannot be represented without its fragment.");
        }
        var schemas = format == "OpenAPI/3.1" ? new OpenApi31SchemaIndex(true, root) : null;
        RequireSuccessfulValidation(ValidateRoot(format, root, rootUri, budget, schemas, token, validateReusableOperations: true));
        ValidationContext.Require(root.TryGetProperty("info", out _), "$/info", "document.info",
            "An OpenAPI or Swagger document requires an Info Object.");
        ValidationContext.Require(root.TryGetProperty("paths", out _) ||
            format == "OpenAPI/3.1" && (root.TryGetProperty("components", out _) || root.TryGetProperty("webhooks", out _)),
            "$/paths", "document.paths", "The API document requires paths, or components or webhooks in OpenAPI 3.1.");
        var resolve = budget.Options.ResolveReference;
        using var references = new ReferenceContext(document, rootUri, bytes, resolve is null ? null : resolve.Invoke,
            budget.Options.ResolveApiDocumentReference, budget, format, yaml, resolveLegacySchemas: schemas is null, schemas)
        {
            RequireOperationResponses = format is "OpenAPI/3.0" or "Swagger/2.0",
            ValidateStandaloneHttpApi = true
        };
        RequireSuccessfulValidation(await ValidateEffectiveHttpSecurityAsync(root, "$", references, token).ConfigureAwait(false));
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        RequireSuccessfulValidation(await CollectHttpOperationMatchesAsync(format, root, null, [], counts,
            references, budget, token).ConfigureAwait(false));
        RequireSuccessfulValidation(ValidateOpenApiLinkOperationIds(references, counts));
        RequireSuccessfulValidation(await ValidateReusableHttpMessageDeclarationsAsync(root, references, token)
            .ConfigureAwait(false));
        if (schemas is not null)
        {
            RequireSuccessfulValidation(await ValidateOpenApi31DependenciesAsync(references, token).ConfigureAwait(false));
        }
        else
        {
            var schemaPath = format == "Swagger/2.0" ? "$/definitions" : "$/components/schemas";
            var declarations = format == "Swagger/2.0"
                ? root.TryGetProperty("definitions", out var definitions) ? definitions : default
                : root.TryGetProperty("components", out var components) && components.TryGetProperty("schemas", out var reusable)
                    ? reusable : default;
            if (declarations.ValueKind == JsonValueKind.Object)
            {
                foreach (var schema in declarations.EnumerateObject())
                {
                    budget.Work(schema.Name.Length + 1L, schemaPath);
                    RequireSuccessfulValidation(await ValidateLegacyHttpSchemaAsync(schema.Value, references.Root,
                        schemaPath + "/" + Escape(schema.Name), references, token).ConfigureAwait(false));
                }
            }
        }
    }

    private static bool IsUtf8ApiRepresentation(string contentType) =>
        RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) &&
        encoding.Encoding is System.Text.UTF8Encoding;

    private static ApiOperationResolutionResult? ValidateRoot(string format, JsonElement root, Uri? documentUri, ValidationContext budget,
        OpenApi31SchemaIndex? schemaIndex, CancellationToken cancellationToken, bool validateReusableOperations = false)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.root",
                "An API document must be a JSON object.");
        }
        if (format == "AvroProtocol/1.12.0")
        {
            if (!root.TryGetProperty("protocol", out var protocol) || protocol.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(protocol.GetString()))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.protocol",
                    "An Avro API document must contain a non-empty protocol declaration.", "$/protocol");
            }
            if (root.TryGetProperty("namespace", out var protocolNamespace) &&
                protocolNamespace.ValueKind != JsonValueKind.String)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.namespace",
                    "An Avro protocol namespace must be a string.", "$/namespace");
            }
            if (root.TryGetProperty("messages", out var messages) && messages.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.messages",
                    "Avro protocol messages must be a JSON object.", "$/messages");
            }
            return ValidateAvroProtocolDeclarations(root, cancellationToken);
        }
        if (format == "OpenRPC/1.4")
        {
            var versionFailure = ValidateOpenRpcVersion(root);
            if (versionFailure is not null) { return versionFailure; }
            if (!root.TryGetProperty("methods", out var methods) || methods.ValueKind != JsonValueKind.Array)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.methods",
                    "An OpenRPC document must contain a methods array.", "$/methods");
            }
            return null;
        }

        var httpVersionFailure = ValidateHttpDescriptionVersion(root, format);
        if (httpVersionFailure is not null) { return httpVersionFailure; }

        var dialectFailure = ValidateOpenApi31DocumentDialect(root, format);
        if (dialectFailure is not null) { return dialectFailure; }
        var infoFailure = ValidateHttpInfoDeclaration(root, format, budget, cancellationToken);
        if (infoFailure is not null) { return infoFailure; }
        var documentationFailure = ValidateHttpDocumentationShapes(root, "$", budget);
        if (documentationFailure is not null) { return documentationFailure; }
        var serverFailure = ValidateOpenApiServers(root, "$", format, budget, cancellationToken);
        if (serverFailure is not null) { return serverFailure; }
        var tagFailure = ValidateHttpRootTags(root, budget, cancellationToken);
        if (tagFailure is not null) { return tagFailure; }
        var securityFailure = ValidateHttpSecurityShapes(root, "$", cancellationToken);
        if (securityFailure is not null) { return securityFailure; }
        if (format == "Swagger/2.0")
        {
            var transportFailure = ValidateSwaggerTransportDeclarations(root, "$", cancellationToken);
            if (transportFailure is not null) { return transportFailure; }
        }
        var componentFailure = ValidateApiReusableShapes(format, root, documentUri, budget, schemaIndex, cancellationToken,
            validateReusableOperations: validateReusableOperations);
        if (componentFailure is not null)
        {
            return componentFailure;
        }
        var securityNameFailure = ValidateHttpSecurityNames(root, "$", root, format == "Swagger/2.0", cancellationToken);
        if (securityNameFailure is not null) { return securityNameFailure; }
        if (format == "OpenAPI/3.1" && root.TryGetProperty("webhooks", out var webhookMap))
        {
            if (webhookMap.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.webhooks",
                    "The webhooks value must be an object.", "$/webhooks");
            }
            var webhookFailure = ValidateRootPathItems(webhookMap, "webhooks", false, budget, cancellationToken);
            if (webhookFailure is not null)
            {
                return webhookFailure;
            }
        }
        if (!root.TryGetProperty("paths", out var paths))
        {
            if (format == "OpenAPI/3.1" &&
                (root.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Object ||
                 root.TryGetProperty("webhooks", out var webhooks) && webhooks.ValueKind == JsonValueKind.Object))
            {
                return null;
            }
            return Failure(ApiOperationResolutionStatus.Invalid, "document.paths",
                "The API document must contain a paths object.", "$/paths");
        }
        if (paths.ValueKind != JsonValueKind.Object)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.paths",
                "The API document must contain a paths object.", "$/paths");
        }
        return ValidateRootPathItems(paths, "paths", format != "Swagger/2.0", budget, cancellationToken);
    }

    private static ApiOperationResolutionResult? ValidateRootPathItems(JsonElement items, string collection,
        bool checkHierarchy, ValidationContext budget, CancellationToken cancellationToken)
    {
        var pathHierarchies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in items.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pointer = "$/" + collection + "/" + Escape(path.Name);
            if (collection == "paths")
            {
                if (path.Name.StartsWith("x-", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!path.Name.StartsWith('/'))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.path",
                        "A paths entry must start with '/' or be an x- specification extension.", pointer);
                }
                budget.Work(path.Name.Length, pointer);
                var pathFailure = ValidatePathTemplate(path.Name, pointer);
                if (pathFailure is not null) { return pathFailure; }
            }
            if (path.Value.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.path_item",
                    "A root Path Item or Reference Object must be an object.", pointer);
            }
            if (checkHierarchy)
            {
                var hierarchy = PathTemplateExpression().Replace(path.Name, "{}");
                if (!pathHierarchies.Add(hierarchy))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.path_template_conflict",
                        "Templated paths with the same hierarchy cannot differ only in template parameter names.",
                        pointer);
                }
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidatePathTemplate(ReadOnlySpan<char> path, string pointer)
    {
        var open = -1;
        var literalStart = 0;
        for (var index = 0; index < path.Length; index++)
        {
            if (path[index] == '{')
            {
                if (open >= 0) { return InvalidExpression(); }
                if (!UriSyntax.IsPath(path[literalStart..index])) { return InvalidLiteral(); }
                open = index;
            }
            else if (path[index] == '}')
            {
                if (open < 0 || index == open + 1) { return InvalidExpression(); }
                open = -1;
                literalStart = index + 1;
            }
        }
        if (open >= 0) { return InvalidExpression(); }
        return UriSyntax.IsPath(path[literalStart..]) ? null : InvalidLiteral();

        ApiOperationResolutionResult InvalidExpression() =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.path_template",
                "A path template requires nonempty expressions delimited by balanced, non-nested braces.", pointer);

        ApiOperationResolutionResult InvalidLiteral() =>
            Failure(ApiOperationResolutionStatus.Invalid, "document.path",
                "Literal parts of an API path must use URI path characters and complete percent escapes.", pointer);
    }

    private static ApiOperationResolutionResult? ValidateHttpDescriptionVersion(JsonElement root, string format)
    {
        var hasOpenApi = root.TryGetProperty("openapi", out var version);
        var hasSwagger = root.TryGetProperty("swagger", out var swagger);
        if (hasOpenApi && hasSwagger)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.version_conflict",
                "An API description cannot declare both openapi and swagger versions.", "$");
        }
        if (format == "Swagger/2.0")
        {
            return hasSwagger && swagger.ValueKind == JsonValueKind.String &&
                swagger.ValueEquals("2.0") ? null : Failure(ApiOperationResolutionStatus.Invalid,
                    "document.swagger_version", "The root swagger value must be '2.0'.", "$/swagger");
        }
        var expectedPrefix = format == "OpenAPI/3.0" ? "3.0." : "3.1.";
        return hasOpenApi && version.ValueKind == JsonValueKind.String &&
            version.GetString() is { } declared && declared.StartsWith(expectedPrefix, StringComparison.Ordinal) &&
            OpenApiVersion().IsMatch(declared)
                ? null : Failure(ApiOperationResolutionStatus.Invalid, "document.openapi_version",
                    $"The root openapi value does not match '{format}'.", "$/openapi");
    }

    private static ApiOperationResolutionResult? ValidateOpenRpcVersion(JsonElement root) =>
        root.TryGetProperty("openrpc", out var openRpc) && openRpc.ValueKind == JsonValueKind.String &&
        OpenRpcVersion().IsMatch(openRpc.GetString()!)
            ? null : Failure(ApiOperationResolutionStatus.Invalid, "document.openrpc_version",
                "The root openrpc value must match '1.4.*'.", "$/openrpc");

    private static ApiOperationResolutionResult? ValidateApiReusableShapes(string format, JsonElement root, Uri? documentUri,
        ValidationContext budget, OpenApi31SchemaIndex? schemaIndex, CancellationToken cancellationToken,
        OpenApi31SchemaPositions? componentPositions = null, bool validateReusableOperations = false)
    {
        var swagger = format == "Swagger/2.0";
        var components = root;
        if (!swagger && !root.TryGetProperty("components", out components))
        {
            return null;
        }
        if (components.ValueKind != JsonValueKind.Object)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.components",
                "OpenAPI components must be an object.", "$/components");
        }
        foreach (var collection in components.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (componentPositions is not null && !collection.NameEquals("schemas")) { continue; }
            var known = swagger
                ? collection.Name is "definitions" or "parameters" or "responses" or "securityDefinitions"
                : collection.Name is "schemas" or "responses" or "parameters" or "examples" or
                    "requestBodies" or "headers" or "securitySchemes" or "links" or "callbacks" ||
                    format == "OpenAPI/3.1" && collection.Name == "pathItems";
            if (!known)
            {
                if (!swagger && !collection.Name.StartsWith("x-", StringComparison.Ordinal))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.unknown_member",
                        "A Components Object member must be a declared collection or an x- specification extension.",
                        "$/components/" + Escape(collection.Name));
                }
                continue;
            }
            var path = (swagger ? "$/" : "$/components/") + collection.Name;
            if (collection.Value.ValueKind != JsonValueKind.Object)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.component_map",
                    "An API reusable declaration collection must be an object.", path);
            }
            List<(JsonElement Schema, string Path)>? schemaRoots =
                format == "OpenAPI/3.1" && collection.NameEquals("schemas") ? [] : null;
            foreach (var entry in collection.Value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entryPath = path + "/" + Escape(entry.Name);
                if (!swagger && !IsOpenApiComponentName(entry.Name))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.component_name",
                        "An OpenAPI component name must contain only ASCII letters, digits, dots, hyphens or underscores.",
                        entryPath);
                }
                if (entry.Value.ValueKind != JsonValueKind.Object &&
                    !(format == "OpenAPI/3.1" && collection.Name == "schemas" &&
                        entry.Value.ValueKind is JsonValueKind.True or JsonValueKind.False))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.component_value",
                        "An API reusable declaration must be an object; OpenAPI 3.1 schemas may also be booleans.", entryPath);
                }
                if (collection.Name == (swagger ? "definitions" : "schemas"))
                {
                    var schemaFailure = ValidateSchemaDialectDeclaration(entry.Value, entryPath, format);
                    if (schemaFailure is not null) { return schemaFailure; }
                    schemaRoots?.Add((entry.Value, entryPath));
                }
                if (collection.Name == (swagger ? "securityDefinitions" : "securitySchemes"))
                {
                    var schemeFailure = ValidateHttpSecurityScheme(entry.Value, entryPath, format, budget, cancellationToken);
                    if (schemeFailure is not null) { return schemeFailure; }
                }
                if (collection.Name == "responses")
                {
                    var responseFailure = ValidateHttpResponseDeclaration(entry.Value, entryPath, format,
                        allowReference: !swagger, budget, cancellationToken);
                    if (responseFailure is not null) { return responseFailure; }
                    if (swagger)
                    {
                        responseFailure = ValidateSwaggerResponseEnums(entry.Value, entryPath, budget);
                        if (responseFailure is not null) { return responseFailure; }
                    }
                }
                if (!swagger && collection.Name == "examples")
                {
                    var exampleFailure = ValidateOpenApiExampleDeclaration(entry.Value, entryPath, format, budget, cancellationToken);
                    if (exampleFailure is not null) { return exampleFailure; }
                }
                if (!swagger && collection.Name == "links")
                {
                    var linkFailure = ValidateOpenApiLinkDeclaration(entry.Value, entryPath, format, budget, cancellationToken);
                    if (linkFailure is not null) { return linkFailure; }
                }
                if (!swagger && collection.Name == "headers")
                {
                    var headerFailure = ValidateOpenApiHeaderDeclaration(entry.Value, entryPath, format, budget, cancellationToken);
                    if (headerFailure is not null) { return headerFailure; }
                }
                if (!swagger && collection.Name == "requestBodies")
                {
                    var bodyFailure = ValidateOpenApiRequestBodyDeclaration(entry.Value, entryPath, format, budget, cancellationToken);
                    if (bodyFailure is not null) { return bodyFailure; }
                }
                if (collection.Name == "parameters")
                {
                    var parameterFailure = swagger
                        ? ValidateSwaggerParameterDeclaration(entry.Value, entryPath, budget, cancellationToken)
                        : ValidateOpenApiParameterDeclaration(entry.Value, entryPath, format, budget, cancellationToken);
                    if (parameterFailure is not null) { return parameterFailure; }
                    if (swagger)
                    {
                        parameterFailure = ValidateSwaggerScalarEnums(entry.Value, entryPath, "Parameter", budget);
                        if (parameterFailure is not null) { return parameterFailure; }
                    }
                }
                if (!swagger && collection.Name == "pathItems")
                {
                    var pathFailure = ValidateHttpPathItemMetadata(entry.Value, entryPath, format, budget, cancellationToken);
                    if (pathFailure is not null) { return pathFailure; }
                    if (validateReusableOperations &&
                        ValidateReusablePathOperations(entry.Value, entryPath, format, budget, cancellationToken) is { } invalidOperation)
                    {
                        return invalidOperation;
                    }
                }
                if (!swagger && collection.Name == "callbacks")
                {
                    var callbackFailure = ValidateReusableCallback(entry.Value, entryPath, format, budget,
                        validateReusableOperations, cancellationToken);
                    if (callbackFailure is not null) { return callbackFailure; }
                }
            }
            if (schemaRoots is { Count: > 0 } &&
                ValidateOpenApi31Schemas(schemaRoots, path, root, documentUri, budget, schemaIndex,
                    followComponentPointers: componentPositions is null, componentPositions: componentPositions) is { } invalidSchema)
            {
                return invalidSchema;
            }
        }
        return null;
    }

    private static bool IsOpenApiComponentName(string value) =>
        value.Length > 0 && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    private static ApiOperationResolutionResult ResolveAvroMessage(JsonElement root, string messageName,
        Uri? documentUri, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? messageNamespaces = null)
    {
        JsonElement selected = default;
        if (root.TryGetProperty("messages", out var messages))
        {
            foreach (var message in messages.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pointer = "$/messages/" + Escape(message.Name);
                if (message.Value.ValueKind != JsonValueKind.Object)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.message",
                        "An Avro message declaration must be an object.", pointer);
                }
                if (!message.Value.TryGetProperty("request", out var request) ||
                    request.ValueKind != JsonValueKind.Array)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.request",
                        "An Avro message must declare a request parameter array.", pointer + "/request");
                }
                var declarationFailure = ValidateAvroRequest(message.Value, request, pointer, cancellationToken);
                if (declarationFailure is not null) { return declarationFailure; }
                if (!message.Value.TryGetProperty("response", out var response) ||
                    response.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.response",
                        "An Avro message must declare a response schema.", pointer + "/response");
                }
                var hasErrors = message.Value.TryGetProperty("errors", out var errors);
                if (hasErrors && errors.ValueKind != JsonValueKind.Array)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.errors",
                        "An Avro message's declared errors must be an array.", pointer + "/errors");
                }
                if (message.Value.TryGetProperty("one-way", out var oneWay))
                {
                    if (oneWay.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return Failure(ApiOperationResolutionStatus.Invalid, "document.one_way",
                            "An Avro message's one-way flag must be a boolean.", pointer + "/one-way");
                    }
                    var nullResponse = response.ValueKind == JsonValueKind.String && response.GetString() == "null" ||
                        response.ValueKind == JsonValueKind.Object &&
                        response.TryGetProperty("type", out var type) &&
                        type.ValueKind == JsonValueKind.String && type.GetString() == "null";
                    if (oneWay.GetBoolean() && (!nullResponse || hasErrors && errors.GetArrayLength() > 0))
                    {
                        return Failure(ApiOperationResolutionStatus.Invalid, "document.one_way",
                            "A one-way Avro message requires a null response and no declared errors.", pointer + "/one-way");
                    }
                }
                if (string.Equals(message.Name, messageName, StringComparison.Ordinal))
                {
                    selected = message.Value;
                }
            }
        }
        return selected.ValueKind == JsonValueKind.Undefined
            ? Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                $"No message has the exact name '{messageName}'.")
            : Selected(selected, "$/messages/" + Escape(messageName), documentUri,
                messageNamespaces is null ? AvroSyntax.ProtocolNamespace(root) : messageNamespaces[messageName]);
    }

    private static async ValueTask<ApiOperationResolutionResult> ResolveOpenRpcMethodAsync(JsonElement root,
        string methodName, ReferenceContext references, ValidationContext budget, CancellationToken cancellationToken)
    {
        var (matches, failure) = await CheckOpenRpcMethodsAsync(root, methodName, references, budget, cancellationToken)
            .ConfigureAwait(false);
        if (failure is not null) { return failure; }
        return matches.Count switch
        {
            0 => Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                $"No method has the exact name '{methodName}'."),
            1 => Selected(matches[0].Operation, matches[0].Pointer, matches[0].DocumentUri),
            _ => Failure(ApiOperationResolutionStatus.Ambiguous, "selection.ambiguous",
                $"More than one method has the exact name '{methodName}'.")
        };
    }

    private static async ValueTask<(List<OperationLocation> Matches, ApiOperationResolutionResult? Failure)> CheckOpenRpcMethodsAsync(
        JsonElement root, string? methodName, ReferenceContext references, ValidationContext budget, CancellationToken cancellationToken)
    {
        var matches = new List<OperationLocation>();
        var methodCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var links = new List<OperationLocation>();
        OperationLocation? duplicate = null;
        var index = 0;
        foreach (var method in root.GetProperty("methods").EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pointer = "$/methods/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var resolved = await ResolveOperationAsync(method, references.Root, pointer, references,
                new(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
            if (resolved.Failure is not null)
            {
                return (matches, resolved.Failure);
            }
            var location = resolved.Operation!;
            var nativeName = location.Operation.TryGetProperty("name", out var name) &&
                name.ValueKind == JsonValueKind.String ? name.GetString() : null;
            if (string.IsNullOrEmpty(nativeName))
            {
                return (matches, Failure(ApiOperationResolutionStatus.Invalid, "document.method_name",
                    "An OpenRPC Method Object must have a non-empty name.", location.Pointer + "/name"));
            }
            var contractFailure = await ValidateOpenRpcMethodAsync(location, references, budget,
                links, cancellationToken).ConfigureAwait(false);
            if (contractFailure is not null) { return (matches, contractFailure); }
            budget.Work(nativeName.Length + 1L, location.Pointer + "/name");
            methodCounts[nativeName] = Math.Min(2, methodCounts.GetValueOrDefault(nativeName) + 1);
            if (methodCounts[nativeName] > 1 &&
                !string.Equals(nativeName, methodName, StringComparison.Ordinal))
            {
                duplicate ??= location;
            }
            if (string.Equals(nativeName, methodName, StringComparison.Ordinal))
            {
                if (matches.Count < 2) { matches.Add(location); }
            }
        }
        foreach (var link in links)
        {
            budget.Work(path: link.Pointer);
            if (!link.Operation.TryGetProperty("method", out var target)) { continue; }
            var targetName = target.GetString()!;
            budget.Work(targetName.Length + 1L, link.Pointer + "/method");
            var count = methodCounts.GetValueOrDefault(targetName);
            if (count != 1)
            {
                return (matches, Failure(ApiOperationResolutionStatus.Invalid, "document.link_method",
                    "An OpenRPC link method must name exactly one resolved Method Object.",
                    link.Pointer + "/method"));
            }
        }
        if (duplicate is not null)
        {
            return (matches, Failure(ApiOperationResolutionStatus.Invalid, "document.method_duplicate",
                "OpenRPC method names must be unique within the resolved methods array.",
                duplicate.Pointer + "/name"));
        }
        return (matches, null);
    }

    private static async ValueTask<ApiOperationResolutionResult> ResolveOperationIdAsync(string format, JsonElement root,
        string operationId, ReferenceContext references, ValidationContext budget, CancellationToken cancellationToken)
    {
        var matches = new List<OperationLocation>();
        var operationCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var failure = await CollectHttpOperationMatchesAsync(format, root, operationId, matches, operationCounts,
            references, budget, cancellationToken).ConfigureAwait(false);
        if (failure is not null) { return failure; }
        failure = ValidateOpenApiLinkOperationIds(references, operationCounts);
        if (failure is not null) { return failure; }
        return matches.Count switch
        {
            0 => Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                $"No operation has the exact operationId '{operationId}'."),
            1 => Selected(matches[0].Operation, matches[0].Pointer, matches[0].DocumentUri),
            _ => Failure(ApiOperationResolutionStatus.Ambiguous, "selection.ambiguous",
                $"More than one operation has the exact operationId '{operationId}'.")
        };
    }

    private static async ValueTask<ApiOperationResolutionResult?> CollectHttpOperationMatchesAsync(
        string format, JsonElement root, string? operationId, List<OperationLocation> matches,
        Dictionary<string, int> operationCounts, ReferenceContext references, ValidationContext budget,
        CancellationToken cancellationToken)
    {
        foreach (var collectionName in format == "OpenAPI/3.1" ? new[] { "paths", "webhooks" } : new[] { "paths" })
        {
            if (!root.TryGetProperty(collectionName, out var paths)) { continue; }
            foreach (var path in paths.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (collectionName == "paths" && path.Name.StartsWith("x-", StringComparison.Ordinal)) { continue; }
                if (collectionName == "paths" && !path.Name.StartsWith('/'))
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.path",
                        "A paths entry must start with '/' or be an x- specification extension.",
                        "$/paths/" + Escape(path.Name));
                }
                if (path.Value.ValueKind != JsonValueKind.Object)
                {
                    return Failure(ApiOperationResolutionStatus.Invalid, "document.path_item",
                        "Every operation-map entry must be an object.", "$/" + collectionName + "/" + Escape(path.Name));
                }

                var pathPointer = "$/" + collectionName + "/" + Escape(path.Name);
                var pathItem = await ResolvePathItemAsync(path.Value, references.Root, pathPointer, references,
                    new(StringComparer.Ordinal), format != "Swagger/2.0", cancellationToken).ConfigureAwait(false);
                if (pathItem.Failure is not null)
                {
                    return pathItem.Failure;
                }

                foreach (var operation in pathItem.Operations)
                {
                    var location = operation.Value with
                    {
                        PathTemplate = collectionName == "paths" ? path.Name : null,
                        PathParameterOwner = pathItem.ParameterOwner
                    };
                    var failure = await CollectOperationMatchesAsync(location, operationId,
                        format != "Swagger/2.0", matches, operationCounts, references, budget,
                        new(StringComparer.Ordinal), 0, cancellationToken).ConfigureAwait(false);
                    if (failure is not null)
                    {
                        return failure;
                    }
                }
            }
        }
        return null;
    }

    private static ApiOperationResolutionResult? ValidateOpenApiLinkOperationIds(
        ReferenceContext references, Dictionary<string, int> operationCounts)
    {
        foreach (var link in references.OperationIdLinks)
        {
            references.Work(link.Pointer + "/operationId");
            if (operationCounts.GetValueOrDefault(link.Value.GetProperty("operationId").GetString()!) != 1)
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "document.link_operation_id",
                    "A reached Link operationId must identify exactly one operation occurrence in the OpenAPI description.",
                    link.Pointer + "/operationId");
            }
        }
        return null;
    }

    private static async ValueTask<PathItemResolution> ResolvePathItemAsync(JsonElement pathItem,
        ReferencedDocument source, string sourcePointer, ReferenceContext references, HashSet<string> referencePath,
        bool supportsTrace, CancellationToken cancellationToken, HashSet<string>? aliasFields = null)
    {
        if (pathItem.ValueKind != JsonValueKind.Object)
        {
            return PathItemResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid, "document.path_item",
                "A Path Item reference target must be an object.", sourcePointer));
        }

        var metadataFailure = ValidateHttpPathItemMetadata(pathItem, sourcePointer, references.Format, references.Budget, cancellationToken);
        if (metadataFailure is not null) { return PathItemResolution.Failed(metadataFailure); }
        var hasReference = pathItem.TryGetProperty("$ref", out var referenceValue);
        if (references.ValidateStandaloneHttpApi && (hasReference || aliasFields is not null))
        {
            aliasFields ??= new(StringComparer.Ordinal);
            var conflict = CheckAliasedPathItemFields(pathItem, sourcePointer, aliasFields, references);
            if (conflict is not null) { return PathItemResolution.Failed(conflict); }
        }
        var serverFailure = ValidateOpenApiServers(pathItem, sourcePointer, references.Format, references.Budget, cancellationToken);
        if (serverFailure is not null) { return PathItemResolution.Failed(serverFailure); }
        var parameterFailure = ValidateOpenApiParameters(pathItem, sourcePointer, references.Format, references.Budget, cancellationToken);
        if (parameterFailure is not null) { return PathItemResolution.Failed(parameterFailure); }
        parameterFailure = await ValidateEffectiveOpenApiParametersAsync(pathItem, source, sourcePointer,
            references, cancellationToken).ConfigureAwait(false);
        if (parameterFailure is not null) { return PathItemResolution.Failed(parameterFailure); }
        ReferenceTarget? parameterOwner = pathItem.TryGetProperty("parameters", out _)
            ? new ReferenceTarget(source, pathItem, sourcePointer) : null;
        var operations = new Dictionary<string, OperationLocation>(StringComparer.Ordinal);
        if (hasReference)
        {
            if (referencePath.Count >= Math.Min(Capabilities.MaxReferenceDepth, references.Budget.Options.MaxDepth))
            {
                return PathItemResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                    "limit.reference_depth", "The API reference-chain depth limit was exceeded.", sourcePointer));
            }
            if (referenceValue.ValueKind != JsonValueKind.String)
            {
                return PathItemResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                    "dependency.path_item", "A Path Item $ref must be a string.", sourcePointer + "/$ref"));
            }

            var target = await references.ResolveAsync(source, referenceValue.GetString()!, sourcePointer + "/$ref",
                cancellationToken).ConfigureAwait(false);
            if (target.Failure is not null)
            {
                return PathItemResolution.Failed(target.Failure);
            }

            var resolvedTarget = target.Target!;
            var targetIdentity = resolvedTarget.Document.Identity + "#" + resolvedTarget.Pointer;
            if (!referencePath.Add(targetIdentity))
            {
                return PathItemResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                    "dependency.cycle", "A Path Item reference cycle prevents operationId selection.",
                    sourcePointer + "/$ref"));
            }

            var inherited = await ResolvePathItemAsync(resolvedTarget.Value, resolvedTarget.Document,
                resolvedTarget.Pointer, references, referencePath, supportsTrace, cancellationToken, aliasFields).ConfigureAwait(false);
            referencePath.Remove(targetIdentity);
            if (inherited.Failure is not null)
            {
                return inherited;
            }
            if (parameterOwner is not null && inherited.ParameterOwner is not null)
            {
                return PathItemResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                    "dependency.path_item_conflict",
                    "The referenced and containing Path Items both define parameters; their combination is undefined.",
                    sourcePointer + "/parameters"));
            }
            parameterOwner ??= inherited.ParameterOwner;

            operations = new(inherited.Operations, StringComparer.Ordinal);
        }

        foreach (var method in s_methods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (method == "trace" && !supportsTrace) { continue; }
            if (!pathItem.TryGetProperty(method, out var operation))
            {
                continue;
            }
            if (operation.ValueKind != JsonValueKind.Object)
            {
                return PathItemResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                    "document.operation", "An HTTP method entry must be an Operation Object.",
                    sourcePointer + "/" + method));
            }
            var resolvedOperation = await ResolveOperationAsync(operation, source, sourcePointer + "/" + method,
                references, new(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
            if (resolvedOperation.Failure is not null)
            {
                return PathItemResolution.Failed(resolvedOperation.Failure);
            }

            if (operations.ContainsKey(method))
            {
                return PathItemResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                    "dependency.path_item_conflict",
                    "The referenced and containing Path Items both define the same HTTP method.",
                    sourcePointer + "/" + method));
            }
            operations[method] = resolvedOperation.Operation! with { HttpMethod = method };
        }

        return PathItemResolution.Succeeded(operations, parameterOwner);
    }

    private static async ValueTask<OperationReferenceResolution> ResolveOperationAsync(JsonElement operation,
        ReferencedDocument source, string sourcePointer, ReferenceContext references,
        HashSet<string> referencePath, CancellationToken cancellationToken,
        bool openRpcObjectAllowsAdditionalProperties = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (operation.ValueKind != JsonValueKind.Object)
        {
            return OperationReferenceResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                "document.operation", "An API operation must be an object.", sourcePointer));
        }
        if (!operation.TryGetProperty("$ref", out var referenceValue))
        {
            return OperationReferenceResolution.Succeeded(new(operation, sourcePointer, source));
        }
        if (references.Format == "OpenRPC/1.4")
        {
            // A Reference Object has only $ref; Example and Example Pairing objects can have additional members.
            var members = operation.EnumerateObject();
            if (members.MoveNext() && members.MoveNext())
            {
                if (openRpcObjectAllowsAdditionalProperties)
                {
                    return OperationReferenceResolution.Succeeded(new(operation, sourcePointer, source));
                }
                ValidateOpenRpcMembers(operation, sourcePointer, references.Budget, ["$ref"],
                    supportsExtensions: false);
            }
        }
        if (referencePath.Count >= Math.Min(Capabilities.MaxReferenceDepth, references.Budget.Options.MaxDepth))
        {
            return OperationReferenceResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                "limit.reference_depth", "The API reference-chain depth limit was exceeded.", sourcePointer));
        }
        if (referenceValue.ValueKind != JsonValueKind.String)
        {
            return OperationReferenceResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                "dependency.operation", "An Operation Object $ref must be a string.", sourcePointer + "/$ref"));
        }
        if (operation.EnumerateObject().Any(static property => property.Name is not ("$ref" or "summary" or "description")))
        {
            return OperationReferenceResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                "dependency.operation_siblings",
                "Operation Object reference siblings cannot be merged for operationId selection.",
                sourcePointer));
        }

        var target = await references.ResolveAsync(source, referenceValue.GetString()!, sourcePointer + "/$ref",
            cancellationToken).ConfigureAwait(false);
        if (target.Failure is not null)
        {
            return OperationReferenceResolution.Failed(target.Failure);
        }

        var resolvedTarget = target.Target!;
        if (resolvedTarget.Value.ValueKind != JsonValueKind.Object)
        {
            return OperationReferenceResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                "document.operation", "An Operation Object reference target must be an object.",
                sourcePointer + "/$ref"));
        }

        var targetIdentity = resolvedTarget.Document.Identity + "#" + resolvedTarget.Pointer;
        if (!referencePath.Add(targetIdentity))
        {
            return OperationReferenceResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                "dependency.cycle", "An Operation Object reference cycle prevents operationId selection.",
                sourcePointer + "/$ref"));
        }

        var inherited = await ResolveOperationAsync(resolvedTarget.Value, resolvedTarget.Document,
            resolvedTarget.Pointer, references, referencePath, cancellationToken,
            openRpcObjectAllowsAdditionalProperties).ConfigureAwait(false);
        referencePath.Remove(targetIdentity);
        return inherited;
    }

    private static ApiOperationResolutionResult? ValidateHttpOperationPointer(
        string format, IReadOnlyList<string> tokens, out int methodStart)
    {
        methodStart = 2;
        if (tokens.Count >= 4 && tokens[0] == "components" && format != "Swagger/2.0")
        {
            methodStart = tokens[1] switch
            {
                "pathItems" when format == "OpenAPI/3.1" => 3,
                "callbacks" when tokens.Count >= 5 &&
                    !tokens[3].StartsWith("x-", StringComparison.Ordinal) => 4,
                _ => -1
            };
        }
        else if (tokens.Count < 3 ||
            !(tokens[0] == "paths" && tokens[1].StartsWith('/') ||
              format == "OpenAPI/3.1" && tokens[0] == "webhooks"))
        {
            methodStart = -1;
        }
        if (methodStart < 0 || tokens.Count <= methodStart ||
            (tokens.Count - methodStart - 1) % 4 != 0 ||
            tokens.Count > methodStart + 1 && format == "Swagger/2.0" ||
            format == "Swagger/2.0" && tokens[methodStart] == "trace" ||
            !s_methods.Contains(tokens[methodStart], StringComparer.Ordinal))
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "selection.operation_pointer",
                "An operation pointer must select an HTTP method in a supported Path Item or Callback location.");
        }
        for (var index = methodStart + 1; index < tokens.Count; index += 4)
        {
            if (tokens[index] != "callbacks" ||
                tokens[index + 2].StartsWith("x-", StringComparison.Ordinal) ||
                !s_methods.Contains(tokens[index + 3], StringComparer.Ordinal))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "selection.operation_pointer",
                    "A nested operation pointer must select callbacks/{name}/{expression}/{http-method}.");
            }
        }
        if (methodStart == 4 && !IsCallbackExpression(tokens[3]))
        {
            return InvalidCallbackExpression("$/components/callbacks/" + Escape(tokens[2]) + "/" + Escape(tokens[3]));
        }
        for (var index = methodStart + 1; index < tokens.Count; index += 4)
        {
            if (!IsCallbackExpression(tokens[index + 2]))
            {
                return InvalidCallbackExpression("$/" + string.Join("/", tokens.Take(index + 3).Select(Escape)));
            }
        }
        return null;
    }

    private static async ValueTask<ApiOperationResolutionResult> ResolvePointerAsync(string format, JsonElement root,
        IReadOnlyList<string> tokens, ReferenceContext references, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pointerFailure = ValidateHttpOperationPointer(format, tokens, out var methodStart);
        if (pointerFailure is not null) { return pointerFailure; }
        var pathPointer = "$";
        var pathItem = root;
        for (var index = 0; index < methodStart; index++)
        {
            if (pathItem.ValueKind != JsonValueKind.Object || pathItem.TryGetProperty("$ref", out _) ||
                !pathItem.TryGetProperty(tokens[index], out pathItem))
            {
                return Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                    "The selected inline Path Item does not exist; pointers do not traverse references.",
                    pathPointer);
            }
            pathPointer += "/" + Escape(tokens[index]);
        }
        for (var methodIndex = methodStart; ; methodIndex += 4)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pathItem.ValueKind == JsonValueKind.Object)
            {
                var pathMetadataFailure = ValidateHttpPathItemMetadata(pathItem, pathPointer, format, references.Budget, cancellationToken);
                if (pathMetadataFailure is not null) { return pathMetadataFailure; }
                var pathServerFailure = ValidateOpenApiServers(pathItem, pathPointer, format, references.Budget, cancellationToken);
                if (pathServerFailure is not null) { return pathServerFailure; }
            }
            if (pathItem.ValueKind != JsonValueKind.Object ||
                pathItem.TryGetProperty("$ref", out _) ||
                !pathItem.TryGetProperty(tokens[methodIndex], out var operation))
            {
                return Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                    "The selected inline HTTP operation does not exist; pointers do not traverse references.",
                    pathPointer);
            }
            var pathParameterFailure = ValidateOpenApiParameters(pathItem, pathPointer, format, references.Budget, cancellationToken);
            if (pathParameterFailure is not null) { return pathParameterFailure; }
            pathParameterFailure = await ValidateEffectiveOpenApiParametersAsync(pathItem, references.Root, pathPointer,
                references, cancellationToken).ConfigureAwait(false);
            if (pathParameterFailure is not null) { return pathParameterFailure; }
            pathPointer += "/" + tokens[methodIndex];
            if (operation.ValueKind != JsonValueKind.Object || operation.TryGetProperty("$ref", out _))
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "selection.not_operation",
                    "The selected value is not an inline Operation Object.", pathPointer);
            }
            var metadataFailure = ValidateHttpOperationMetadata(operation, pathPointer, format, tokens[methodIndex],
                references.Budget, cancellationToken);
            if (metadataFailure is not null) { return metadataFailure; }
            var responseFailure = await ValidateEffectiveHttpDeclarationsAsync(operation, references.Root, pathPointer,
                tokens[methodIndex], references, cancellationToken).ConfigureAwait(false);
            if (responseFailure is not null) { return responseFailure; }
            if (methodIndex == 2 && tokens[0] == "paths")
            {
                var pathFailure = await ValidateOpenApiPathParameterCorrespondenceAsync(tokens[1],
                    new ReferenceTarget(references.Root, pathItem, pathPointer[..pathPointer.LastIndexOf('/')]),
                    new ReferenceTarget(references.Root, operation, pathPointer), references, cancellationToken).ConfigureAwait(false);
                if (pathFailure is not null) { return pathFailure; }
            }
            var serverFailure = ValidateOpenApiServers(operation, pathPointer, format, references.Budget, cancellationToken);
            if (serverFailure is not null) { return serverFailure; }
            var securityNameFailure = ValidateHttpSecurityNames(operation, pathPointer, root,
                format == "Swagger/2.0", cancellationToken);
            if (securityNameFailure is not null) { return securityNameFailure; }
            var securityFailure = await ValidateEffectiveHttpSecurityAsync(operation, pathPointer, references,
                cancellationToken).ConfigureAwait(false);
            if (securityFailure is not null) { return securityFailure; }
            if (format == "Swagger/2.0")
            {
                var transportFailure = ValidateSwaggerTransportDeclarations(operation, pathPointer, cancellationToken);
                if (transportFailure is not null) { return transportFailure; }
            }
            if (methodIndex == tokens.Count - 1) { return Selected(operation, pathPointer); }
            if (!operation.TryGetProperty("callbacks", out var callbacks) ||
                callbacks.ValueKind != JsonValueKind.Object ||
                !callbacks.TryGetProperty(tokens[methodIndex + 2], out var callback) ||
                callback.ValueKind != JsonValueKind.Object ||
                callback.TryGetProperty("$ref", out _) ||
                !callback.TryGetProperty(tokens[methodIndex + 3], out pathItem))
            {
                return Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                    "The selected inline callback does not exist; pointers do not traverse references.",
                    pathPointer + "/callbacks");
            }
            pathPointer += "/callbacks/" + Escape(tokens[methodIndex + 2]) + "/" + Escape(tokens[methodIndex + 3]);
        }
    }

    private static ApiOperationResolutionResult Selected(JsonElement operation, string pointer, Uri? documentUri = null,
        string? avroMessageNamespace = null, IReadOnlyList<DocumentDiagnostic>? warnings = null) =>
        new(ApiOperationResolutionStatus.Selected, operation: operation, documentPath: pointer, documentUri: documentUri,
            avroMessageNamespace: avroMessageNamespace, warnings: warnings);

    private static ApiOperationResolutionResult Failure(ApiOperationResolutionStatus status, string code,
        string detail, string path = "$/selector") =>
        new(status, new(path, code, detail));

    private static ApiOperationResolutionResult ParseFailure(ValidationFailure failure, string code, string path) =>
        Failure(failure.Status == DocumentValidationStatus.Indeterminate
            ? ApiOperationResolutionStatus.Indeterminate : ApiOperationResolutionStatus.Invalid,
            failure.Diagnostic.Code.StartsWith("limit.", StringComparison.Ordinal)
                ? failure.Diagnostic.Code : code,
            failure.Diagnostic.Detail, path);

    private static bool HasRawUriWhitespaceOrControls(string text) =>
        text.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character));

    private static bool IsHttpMetadataUriReference(string text) => ApiUriSyntax.IsReference(text, out _);

    private static string ReadApiReferencePointer(string reference, int fragmentAt, string path, ValidationContext budget)
    {
        if (fragmentAt < 0) { return ""; }
        ValidationContext.Require(ApiUriSyntax.Fragment().IsMatch(reference.AsSpan(fragmentAt + 1)), path,
            "dependency.pointer", "The API document reference has a malformed URI fragment.");
        var pointer = SchemaJson.DecodeFragment(reference[(fragmentAt + 1)..], path, "dependency.pointer", budget);
        ValidationContext.Require(pointer.Length == 0 || pointer[0] == '/' && SchemaJson.HasValidPointerEscapes(pointer),
            path, "dependency.pointer", "The API document reference fragment must be a valid JSON Pointer.");
        return pointer;
    }

    private static bool TryWithoutFragment(Uri? uri, out Uri? documentUri)
    {
        if (uri is null)
        {
            documentUri = null;
            return true;
        }

        var absolute = DocumentUriReference.Serialize(uri);
        var fragment = absolute.IndexOf('#');
        if (fragment < 0)
        {
            documentUri = uri;
            return true;
        }

        return Uri.TryCreate(DocumentUriReference.SerializeDocumentPreservingAuthoredHost(uri),
            UriKind.Absolute, out documentUri);
    }

    private static string Escape(string token) =>
        token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private sealed record OperationLocation(JsonElement Operation, string Pointer, ReferencedDocument Source)
    {
        internal string? HttpMethod { get; init; }
        internal string? PathTemplate { get; init; }
        internal ReferenceTarget? PathParameterOwner { get; init; }
        internal Uri? DocumentUri => Source.IsRoot ? null : Source.Uri;
    }

    private sealed record PathItemResolution(IReadOnlyDictionary<string, OperationLocation> Operations,
        ApiOperationResolutionResult? Failure)
    {
        internal ReferenceTarget? ParameterOwner { get; init; }

        internal static PathItemResolution Succeeded(IReadOnlyDictionary<string, OperationLocation> operations,
            ReferenceTarget? parameterOwner = null) =>
            new(operations, null) { ParameterOwner = parameterOwner };

        internal static PathItemResolution Failed(ApiOperationResolutionResult failure) =>
            new(new Dictionary<string, OperationLocation>(), failure);
    }

    private sealed record OperationReferenceResolution(OperationLocation? Operation,
        ApiOperationResolutionResult? Failure)
    {
        internal static OperationReferenceResolution Succeeded(OperationLocation operation) =>
            new(operation, null);

        internal static OperationReferenceResolution Failed(ApiOperationResolutionResult failure) =>
            new(null, failure);
    }

    private sealed class ReferencedDocument(JsonDocument json, Uri? uri, string identity, bool isRoot) : IDisposable
    {
        public JsonDocument Json { get; } = json;
        public Uri? Uri { get; } = uri;
        public string Identity { get; } = identity;
        public bool IsRoot { get; } = isRoot;
        public JsonElement Root => Json.RootElement;
        internal JsonSchemaSyntax.EmbeddedDraftSevenComponents? OpenRpcSchemaComponents { get; set; }

        public void Dispose() => Json.Dispose();
    }

    private sealed record ReferenceTarget(ReferencedDocument Document, JsonElement Value, string Pointer);

    private sealed record ReferenceTargetResolution(ReferenceTarget? Target, ApiOperationResolutionResult? Failure)
    {
        internal static ReferenceTargetResolution Succeeded(ReferenceTarget target) => new(target, null);

        internal static ReferenceTargetResolution Failed(ApiOperationResolutionResult failure) =>
            new(null, failure);
    }

    internal static Uri ParseEffectiveDependencyUri(string value, ValidationContext budget, string path)
    {
        budget.Work(1L + 4L * value.Length, path);
        if (!value.Contains('#', StringComparison.Ordinal) &&
            UriSyntax.IsReference(value, out var absolute, out var credentials) && absolute && !credentials &&
            Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            !DocumentUriReference.ReinterpretsIpv4Host(value, uri))
        {
            return uri;
        }
        throw new ValidationFailure(DocumentValidationStatus.Invalid, new(path, "dependency.effective_uri",
            "The dependency's effective retrieval URI must be absolute and contain no credentials or fragment."));
    }

    private sealed class ReferenceContext : IDisposable
    {
        private readonly ApiOperationDocumentDependencyResolver? _resolver;
        private readonly ApiOperationDocumentContentResolver? _contentResolver;
        private readonly Dictionary<string, ReferencedDocument> _documents = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (byte[] Digest, bool Yaml)> _representations = new(StringComparer.Ordinal);
        private readonly ValidationContext _budget;
        private readonly bool _yaml;
        private int _externalDocumentCount;

        internal ReferenceContext(JsonDocument root, Uri? rootUri, ReadOnlyMemory<byte> rootBytes,
            ApiOperationDocumentDependencyResolver? resolver, ApiOperationDocumentContentResolver? contentResolver,
            ValidationContext budget, string format, bool yaml, bool resolveLegacySchemas, OpenApi31SchemaIndex? schemaIndex)
        {
            Format = format;
            ResolveLegacySchemas = resolveLegacySchemas;
            OpenApi31Schemas = schemaIndex;
            var rootIdentity = rootUri is null ? "$root" :
                DocumentUriReference.SerializeDocumentPreservingAuthoredHost(rootUri);
            Root = new(root, rootUri, rootIdentity, true);
            if (rootUri is not null)
            {
                _documents.Add(rootIdentity, Root);
                if (contentResolver is not null)
                {
                    _representations.Add(rootIdentity, (SHA256.HashData(rootBytes.Span), yaml));
                }
            }
            _resolver = resolver;
            _contentResolver = contentResolver;
            _budget = budget;
            _yaml = yaml;
        }

        internal ReferencedDocument Root { get; }
        internal string Format { get; }
        internal bool ResolveLegacySchemas { get; }
        internal bool RequireOperationResponses { get; init; }
        internal bool ValidateStandaloneHttpApi { get; init; }
        internal Action<JsonSchemaSyntax.DraftSevenDependency>? AddOpenRpcSchemaDependency { get; init; }
        internal OpenApi31SchemaIndex? OpenApi31Schemas { get; }
        internal ValidationContext Budget => _budget;
        internal List<ReferenceTarget> OperationIdLinks { get; } = [];
        internal void Work(string path) => _budget.Work(path: path);

        internal async ValueTask<ReferenceTargetResolution> ResolveAsync(ReferencedDocument source,
            string reference, string path, CancellationToken cancellationToken, bool schemaDocument = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uri resolved;
            string pointer;
            try
            {
                _budget.Work(reference.Length, path);
                var fragmentAt = reference.IndexOf('#');
                var documentReference = fragmentAt < 0 ? reference : reference[..fragmentAt];
                if (HasRawUriWhitespaceOrControls(reference) ||
                    !ApiUriSyntax.IsReference(documentReference, out var isAbsolute))
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                        "dependency.uri", "The API document reference is not a valid URI reference.", path));
                }
                pointer = ReadApiReferencePointer(reference, fragmentAt, path, _budget);
                if (reference.Length == 0 || reference.StartsWith('#'))
                {
                    return ReferenceTargetResolution.Succeeded(CreateTarget(source, pointer));
                }
                if (_documents.TryGetValue(documentReference, out var captured) && captured.Uri is { } capturedUri)
                {
                    _budget.Work(1L + 3L * capturedUri.OriginalString.Length, path);
                    if (DocumentUriReference.ReinterpretsIpv4Host(capturedUri.OriginalString, capturedUri))
                    {
                        return ReferenceTargetResolution.Succeeded(CreateTarget(captured, pointer));
                    }
                }
                // URI syntax, not System.Uri's file-path heuristics, determines absoluteness.
                if (isAbsolute)
                {
                    if (!Uri.TryCreate(reference, UriKind.Absolute, out var absolute))
                    {
                        return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                            "dependency.unresolved", "The API document reference cannot be represented by the platform URI parser.",
                            path));
                    }
                    resolved = absolute;
                }
                else if (source.Uri is null)
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                        "dependency.base_uri", "A relative API document reference requires an absolute document URI.",
                        path));
                }
                else if (ApiUriSyntax.IsHttpScheme(source.Uri.Scheme.AsSpan()) &&
                    documentReference.StartsWith("//", StringComparison.Ordinal) &&
                    !ApiUriSyntax.HasAuthorityWithHost(documentReference.AsSpan()))
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                        "dependency.uri", "An HTTP API document reference must have a nonempty host.", path));
                }
                else if (DocumentUriReference.TryResolve(source.Uri, reference, out var relative) && relative is not null)
                {
                    resolved = relative;
                }
                else
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                        "dependency.unresolved", "The API document reference cannot be resolved by the platform URI parser.",
                        path));
                }
                _budget.Work(1L + 3L * reference.Length, path);
                var overridesAuthority = isAbsolute || documentReference.StartsWith("//", StringComparison.Ordinal);
                var authored = overridesAuthority ? reference : source.Uri!.OriginalString;
                var authority = overridesAuthority ? resolved : source.Uri!;
                if (!overridesAuthority) { _budget.Work(1L + 3L * authored.Length, path); }
                if (DocumentUriReference.ReinterpretsIpv4Host(authored, authority))
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                        "dependency.unresolved", "The API document reference cannot be represented without changing its host.",
                        path));
                }
            }
            catch (FormatException exception)
            {
                return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                    "dependency.pointer", exception.Message, path));
            }
            catch (ValidationFailure failure)
            {
                return ReferenceTargetResolution.Failed(ParseFailure(failure, "dependency.pointer", path));
            }

            if (!TryWithoutFragment(resolved, out var documentUri) || documentUri is null)
            {
                return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                    "dependency.unresolved", "The API document reference cannot be represented without its fragment.",
                    path));
            }
            var identity = DocumentUriReference.Serialize(documentUri);
            var document = source.Identity == identity ? source : _documents.GetValueOrDefault(identity);
            if (document is null)
            {
                if (_resolver is null && _contentResolver is null)
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                        "dependency.unresolved", "No caller-supplied resolver can load the API document reference.", path));
                }
                if (_externalDocumentCount >= Math.Min(Capabilities.MaxReferencedDocuments, _budget.Options.MaxReferences))
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                        "limit.references", "The API reference document limit was exceeded.", path));
                }

                ReadOnlyMemory<byte>? bytes;
                var dependencyUri = documentUri;
                var dependencyIdentity = identity;
                var yaml = _yaml;
                try
                {
                    if (_contentResolver is not null)
                    {
                        var acquired = await _contentResolver(identity, cancellationToken).AsTask()
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        bytes = acquired?.Content;
                        if (acquired is not null)
                        {
                            _budget.Work(acquired.ContentType.Length + 1L, path);
                            if (!IsDeclaredMediaType(acquired.ContentType))
                            {
                                return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                                    "dependency.contenttype", "The API dependency media type is malformed.", path));
                            }
                            if (acquired.EffectiveUri is { } effective)
                            {
                                if (schemaDocument)
                                {
                                    _budget.Work(1L + effective.Length, path);
                                    if (JsonSchemaSyntax.HasEscapedDotSegment(effective))
                                    {
                                        return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                                            "dependency.effective_uri",
                                            "The schema dependency's effective URI cannot be recorded without rewriting escaped dot segments.", path));
                                    }
                                }
                                dependencyUri = ParseEffectiveDependencyUri(effective, _budget, path);
                                dependencyIdentity = DocumentUriReference.SerializeDocument(dependencyUri);
                            }
                            yaml = Format != "OpenRPC/1.4" && IsYamlContentType(acquired.ContentType);
                            var mediaType = MediaType(acquired.ContentType);
                            if (!yaml && !mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) &&
                                !(schemaDocument && mediaType.Equals("application/schema+json", StringComparison.OrdinalIgnoreCase)))
                            {
                                return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Unsupported,
                                    "contenttype.unsupported", Format == "OpenRPC/1.4" ?
                                        "The OpenRPC dependency requires a JSON media type." :
                                        "The API dependency requires a JSON or YAML media type.",
                                    path));
                            }
                            if ((Format == "OpenRPC/1.4" || ValidateStandaloneHttpApi) &&
                                !IsUtf8ApiRepresentation(acquired.ContentType))
                            {
                                return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Unsupported,
                                    "contenttype.unsupported", Format == "OpenRPC/1.4" ?
                                        "An OpenRPC dependency requires UTF-8 JSON." :
                                        "An HTTP API dependency requires UTF-8 JSON or YAML.", path));
                            }
                        }
                    }
                    else
                    {
                        bytes = await _resolver!(identity, cancellationToken).AsTask()
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Denied,
                        "dependency.denied", "Caller policy denied the API document reference.", path));
                }
                catch (ValidationFailure failure)
                {
                    return ReferenceTargetResolution.Failed(ParseFailure(failure, "dependency.effective_uri", path));
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (bytes is null)
                {
                    return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Indeterminate,
                        "dependency.unresolved", "The caller-supplied resolver did not return the API document.", path));
                }

                JsonDocument parsed;
                try
                {
                    if (_contentResolver is not null)
                    {
                        _budget.CheckBytes(bytes.Value.Length, path);
                        _budget.Work(bytes.Value.Length, path);
                        if (dependencyIdentity != identity &&
                            (_representations.ContainsKey(identity) ||
                             _documents.TryGetValue(dependencyIdentity, out var priorRoute) &&
                             priorRoute.Identity != dependencyIdentity))
                        {
                            return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                                "dependency.inconsistent", "An API document URI cannot be both an effective document and an alias for a different document.", path));
                        }
                        var digest = SHA256.HashData(bytes.Value.Span);
                        if (!_representations.TryAdd(dependencyIdentity, (digest, yaml)))
                        {
                            var previous = _representations[dependencyIdentity];
                            if (previous.Yaml != yaml || !previous.Digest.AsSpan().SequenceEqual(digest))
                            {
                                return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Invalid,
                                    "dependency.inconsistent", "One effective API document URI returned different representations.", path));
                            }
                        }
                    }
                    parsed = yaml ? ApiYamlDocument.Read(bytes.Value, _budget) : _budget.ReadJson(bytes.Value);
                }
                catch (ValidationFailure failure)
                {
                    if (failure.Status == DocumentValidationStatus.Unsupported)
                    {
                        return ReferenceTargetResolution.Failed(Failure(ApiOperationResolutionStatus.Unsupported,
                            failure.Diagnostic.Code, failure.Diagnostic.Detail, path));
                    }
                    return ReferenceTargetResolution.Failed(ParseFailure(failure,
                        yaml ? "dependency.yaml" : "dependency.json", path));
                }

                var root = parsed.RootElement;
                ApiOperationResolutionResult? declarationFailure = null;
                if (Format is ("OpenAPI/3.0" or "OpenAPI/3.1" or "Swagger/2.0") &&
                    root.ValueKind == JsonValueKind.Object &&
                    (root.TryGetProperty("openapi", out _) || root.TryGetProperty("swagger", out _)) &&
                    (root.TryGetProperty("info", out _) || root.TryGetProperty("paths", out _) ||
                        root.TryGetProperty("components", out _) || root.TryGetProperty("webhooks", out _) ||
                        root.TryGetProperty("swagger", out _) &&
                        (root.TryGetProperty("definitions", out _) || root.TryGetProperty("securityDefinitions", out _))))
                {
                    declarationFailure = ValidateHttpDescriptionVersion(root, Format) ??
                        ValidateOpenApi31DocumentDialect(root, Format);
                }
                else if (Format == "OpenAPI/3.1" && IsOpenApi31Document(root))
                {
                    declarationFailure = ValidateOpenApi31DocumentDialect(root, Format);
                }
                else if (Format == "OpenRPC/1.4" && root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("openrpc", out _) &&
                    (root.TryGetProperty("methods", out _) || root.TryGetProperty("components", out _)))
                {
                    declarationFailure = ValidateOpenRpcVersion(root);
                }
                if (declarationFailure is not null)
                {
                    parsed.Dispose();
                    return ReferenceTargetResolution.Failed(declarationFailure);
                }

                document = new(parsed, dependencyUri, dependencyIdentity, false);
                _documents.Add(identity, document);
                _externalDocumentCount++;
            }

            try
            {
                return ReferenceTargetResolution.Succeeded(CreateTarget(document, pointer));
            }
            catch (ValidationFailure failure)
            {
                return ReferenceTargetResolution.Failed(ParseFailure(failure, "dependency.pointer", path));
            }
        }

        private ReferenceTarget CreateTarget(ReferencedDocument document, string decodedPointer)
        {
            var (value, pointer) = SchemaJson.DecodedPointer(document.Root, decodedPointer, "$/selector", _budget);
            return new(document, value, pointer);
        }

        public void Dispose()
        {
            foreach (var document in _documents.Values)
            {
                if (!ReferenceEquals(document, Root))
                {
                    document.Dispose();
                }
            }
        }
    }
}
