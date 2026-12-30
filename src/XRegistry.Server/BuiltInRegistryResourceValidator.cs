// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Text.Json;
using XRegistry.Validation;

namespace XRegistry.Server;

/// <summary>Adapts bounded schema syntax, Avro resolution and self-contained identity compatibility to the engine.</summary>
/// <remarks>
/// Configure this explicitly through RegistryEngineOptions.ResourceValidator. Avro uses reader/writer resolution;
/// other formats establish compatibility only for identical documents without context-dependent references.
/// Changed documents are unsupported; referenced dependencies make a comparison indeterminate.
/// No references are fetched by default.
/// </remarks>
public sealed class BuiltInRegistryResourceValidator : IRegistryResourceValidator
{
    private const string DescriptorFormat = "gRPC/descriptor-set";
    private const string AvroProtocolFormat = "AvroProtocol/1.12.0";
    private const string AvroIdlFormat = "AvroIDL/1.12.0";
    private const string GraphQlFormat = "GraphQL/September2025";
    private const string GraphQlIntrospectionFormat = "GraphQLIntrospection/September2025";
    private const string OpenRpcFormat = "OpenRPC/1.4";
    private const string ThriftFormat = "Thrift";
    private const string Wsdl11Format = "WSDL/1.1";
    private const string Wsdl20Format = "WSDL/2.0";
    private const string SmithyFormat = "Smithy/2.0";
    private static readonly string[] s_httpApiFormats = ["OpenAPI/3.0", "OpenAPI/3.1", "Swagger/2.0"];
    private static readonly IReadOnlyList<string> s_formats = Array.AsReadOnly(new[]
    {
        "JsonSchema/draft-07", "JsonSchema/draft/2019-09", "JsonSchema/draft/2020-12",
        "XSD/1.0", "Avro/1.8.2", "Avro/1.11.0", "Protobuf/2", "Protobuf/3", "gRPC/proto3",
        "JsonStructure", "JsonStructure/draft-04", AvroProtocolFormat, GraphQlFormat, GraphQlIntrospectionFormat, SmithyFormat
    });
    private static readonly IReadOnlyList<string> s_modes = Array.AsReadOnly(new[]
    {
        "backward", "backward_transitive", "forward", "forward_transitive", "full", "full_transitive"
    });
    private static readonly FrozenDictionary<string, IReadOnlyList<string>> s_compatibilities =
        s_formats.Where(static format => !IsFormatOnly(format))
            .ToFrozenDictionary(static format => format, static _ => s_modes, StringComparer.OrdinalIgnoreCase);
    private readonly BuiltInDocumentValidator _syntax = new();
    private readonly BuiltInDocumentCompatibilityValidator _compatibility = new();
    private readonly DocumentValidationOptions _options;
    private readonly Func<RegistryVersionCandidate, ProtobufSourceTree?>? _getProtobufSourceTree;
    private readonly Func<RegistryVersionCandidate, DocumentReferenceResolver?>? _getDescriptorResolver;
    private readonly bool _enableAvroIdl;
    private readonly bool _enableOpenRpc;
    private readonly bool _enableThrift;
    private readonly bool _enableWsdl;
    private readonly bool _enableHttpApi;
    private readonly IReadOnlyList<string> _formats;

    /// <summary>Creates an opt-in adapter. Supplied limits are further restricted by the engine's per-operation budgets.</summary>
    /// <remarks>
    /// Work is reserved equally across requested syntax and compatibility checks; unused shares are not reassigned.
    /// A reference resolver, when supplied, must authorize egress and honor cancellation itself.
    /// </remarks>
    public BuiltInRegistryResourceValidator(DocumentValidationOptions? options = null)
        : this(options, null)
    {
    }

    /// <summary>Creates an adapter with optional per-Version Protobuf source-tree configuration.</summary>
    /// <remarks>The callback is only invoked for eligible, locally stored Protobuf or gRPC source Versions.
    /// Returning null leaves that Version unchecked without falling back to URI-based acquisition.</remarks>
    public BuiltInRegistryResourceValidator(DocumentValidationOptions? options,
        Func<RegistryVersionCandidate, ProtobufSourceTree?>? getProtobufSourceTree)
        : this(options, getProtobufSourceTree, null)
    {
    }

    /// <summary>Creates an adapter with optional per-Version source and descriptor resolution.</summary>
    /// <remarks>Supplying a descriptor callback advertises bounded descriptor-set format validation,
    /// not compatibility. For an eligible Version, a null resolver permits only bundled descriptors.</remarks>
    public BuiltInRegistryResourceValidator(DocumentValidationOptions? options,
        Func<RegistryVersionCandidate, ProtobufSourceTree?>? getProtobufSourceTree,
        Func<RegistryVersionCandidate, DocumentReferenceResolver?>? getDescriptorResolver)
        : this(options, getProtobufSourceTree, getDescriptorResolver, enableAvroIdl: false)
    {
    }

    /// <summary>Creates an adapter with explicit Avro IDL format validation and optional Protobuf dependency policies.</summary>
    /// <remarks>IDL imports use the configured reference resolver only when Avro IDL is enabled.</remarks>
    public BuiltInRegistryResourceValidator(DocumentValidationOptions? options,
        Func<RegistryVersionCandidate, ProtobufSourceTree?>? getProtobufSourceTree,
        Func<RegistryVersionCandidate, DocumentReferenceResolver?>? getDescriptorResolver, bool enableAvroIdl)
    {
        _options = options ?? new();
        _getProtobufSourceTree = getProtobufSourceTree;
        _getDescriptorResolver = getDescriptorResolver;
        _enableAvroIdl = enableAvroIdl;
        _formats = CreateFormats();
        if (_options.ProtobufSourceTree is not null)
        {
            throw new ArgumentException("Supply Protobuf source trees per Version, not as global validation options.", nameof(options));
        }
        if (_options.ResolveProtobufDescriptorSet is not null)
        {
            throw new ArgumentException("Supply descriptor resolvers per Version, not as global validation options.", nameof(options));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxDocumentBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxTotalBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxNodes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxWork, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_options.MaxDepth, 128);
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MaxHistory);
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MaxReferences);
        if (_options.DocumentUri is { IsAbsoluteUri: false })
        {
            throw new ArgumentException("The schema document URI must be absolute.", nameof(options));
        }
    }

    /// <summary>Enables bounded OpenRPC 1.4 format validation using the configured reference policy.</summary>
    public bool EnableOpenRpc
    {
        get => _enableOpenRpc;
        init
        {
            _enableOpenRpc = value;
            _formats = CreateFormats();
        }
    }

    /// <summary>Enables bounded Thrift format validation using the configured include policy.</summary>
    public bool EnableThrift
    {
        get => _enableThrift;
        init
        {
            _enableThrift = value;
            _formats = CreateFormats();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Formats => _formats;

    /// <summary>Enables bounded WSDL 1.1 and 2.0 format validation using the configured reference policy.</summary>
    public bool EnableWsdl
    {
        get => _enableWsdl;
        init
        {
            _enableWsdl = value;
            _formats = CreateFormats();
        }
    }

    /// <summary>Enables bounded OpenAPI and Swagger format validation using the configured reference policy.</summary>
    public bool EnableHttpApi
    {
        get => _enableHttpApi;
        init
        {
            _enableHttpApi = value;
            _formats = CreateFormats();
        }
    }

    private IReadOnlyList<string> CreateFormats()
    {
        if (_getDescriptorResolver is null && !_enableAvroIdl && !_enableOpenRpc && !_enableThrift && !_enableWsdl && !_enableHttpApi)
        {
            return s_formats;
        }
        var formats = new List<string>(s_formats);
        if (_getDescriptorResolver is not null) { formats.Add(DescriptorFormat); }
        if (_enableAvroIdl) { formats.Add(AvroIdlFormat); }
        if (_enableOpenRpc) { formats.Add(OpenRpcFormat); }
        if (_enableThrift) { formats.Add(ThriftFormat); }
        if (_enableWsdl) { formats.Add(Wsdl11Format); formats.Add(Wsdl20Format); }
        if (_enableHttpApi) { formats.AddRange(s_httpApiFormats); }
        return formats.AsReadOnly();
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities => s_compatibilities;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
        RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.Versions);
        ArgumentNullException.ThrowIfNull(context.Resource);
        ArgumentNullException.ThrowIfNull(context.Limits);
        context.Limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Versions.Count > context.Limits.MaxEntityOperations)
        {
            throw ServerErrors.Create("operation_limit", "", "The candidate Version set exceeds the operation budget.");
        }

        var workLimit = Math.Min(_options.MaxWork, context.Limits.MaxSchemaSteps);
        var choices = new CapabilityChoices(context.Limits.Json.MaxNodes, context.Limits.MaxWorkingSetBytes, workLimit,
            cancellationToken);
        var compatibility = context.Resource.ValidateCompatibility ? Text(context.Meta.RootElement, "compatibility") : null;
        var enabledCompatibility = new Dictionary<string, bool>(RegistryCaseFolding.CapabilityComparer);
        bool CompatibilityFor(string format)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (compatibility is null || IsFormatOnly(format))
            {
                return false;
            }

            if (!enabledCompatibility.TryGetValue(format, out var enabled))
            {
                enabled = CompatibilityEnabled(context, format, compatibility, choices, cancellationToken);
                enabledCompatibility.Add(format, enabled);
            }

            return enabled;
        }

        var eligible = context.Versions.Where(version =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return context.Resource.ValidateFormat && version.ExternalDocument is null &&
                Text(version.Metadata.RootElement, "format") is { } format && FormatEnabled(context, format, choices);
        }).ToArray();
        var checks = (long)eligible.Length + (compatibility is null ? 0 :
            eligible.Count(version => CompatibilityFor(Text(version.Metadata.RootElement, "format")!)));
        var perCallWork = (workLimit - choices.SchemaWork) / Math.Max(1, checks);
        var byId = context.Versions.ToDictionary(static version => version.VersionId, StringComparer.Ordinal);
        var results = new Dictionary<string, RegistryVersionValidation>(StringComparer.Ordinal);
        var sourceTrees = new Dictionary<string, ProtobufSourceTree>(StringComparer.Ordinal);
        foreach (var version in context.Versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var format = context.Resource.ValidateFormat ? Text(version.Metadata.RootElement, "format") : null;
            if (format is null)
            {
                results.Add(version.VersionId, new(RegistryValidationStatus.NotRequested, RegistryValidationStatus.NotRequested));
                continue;
            }

            var compatibilityStatus = compatibility is null ? RegistryValidationStatus.NotRequested : RegistryValidationStatus.Unsupported;
            if (version.ExternalDocument is not null)
            {
                results.Add(version.VersionId, new(RegistryValidationStatus.Unsupported, compatibilityStatus,
                    "reference.external: The externally stored Document has not been fetched.",
                    compatibility is null ? null : "reference.external: External Documents cannot be compared without explicit acquisition."));
                continue;
            }

            if (!FormatEnabled(context, format, choices))
            {
                results.Add(version.VersionId, new(RegistryValidationStatus.Unsupported, compatibilityStatus,
                    "format.disabled: The format is not enabled by the Registry capability profile.",
                    compatibility is null ? null : "format.disabled: Compatibility cannot be checked for a disabled format."));
                continue;
            }

            if (perCallWork == 0)
            {
                results.Add(version.VersionId, new(RegistryValidationStatus.Indeterminate, compatibilityStatus,
                    "limit.work: The resource validation work budget cannot fund every requested check."));
                continue;
            }

            var limits = LimitsFor(context, version, perCallWork);
            if ((IsHttpApi(format) || IsSmithy(format) || IsWsdl(format) || IsGraphQl(format) ||
                 IsAvroApi(format) || IsGrpcSource(format) || IsDescriptorSet(format) ||
                 string.Equals(format, OpenRpcFormat, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(format, ThriftFormat, StringComparison.OrdinalIgnoreCase)) &&
                Text(version.Metadata.RootElement, "contenttype") is { } contentType)
            {
                limits = limits with { DocumentContentType = contentType };
            }
            if (_getDescriptorResolver is not null && IsDescriptorSet(format))
            {
                var resolver = _getDescriptorResolver(version);
                cancellationToken.ThrowIfCancellationRequested();
                limits = limits with { ResolveProtobufDescriptorSet = resolver ?? NoDescriptorDependency };
            }
            if (_getProtobufSourceTree is not null && IsProtobufSource(format))
            {
                var sourceTree = _getProtobufSourceTree(version);
                cancellationToken.ThrowIfCancellationRequested();
                if (sourceTree is null)
                {
                    results.Add(version.VersionId, new(RegistryValidationStatus.Indeterminate, compatibilityStatus,
                        "dependency.source_tree: No caller-supplied Protobuf source tree is configured for this Version."));
                    continue;
                }
                limits = limits with { ProtobufSourceTree = sourceTree };
                if (compatibility is not null) { sourceTrees.Add(version.VersionId, sourceTree); }
            }

            DocumentValidationResult syntax;
            try
            {
                syntax = await _syntax.ValidateAsync(format, version.Document.Bytes, limits,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException) when (string.Equals(format, AvroIdlFormat, StringComparison.OrdinalIgnoreCase))
            {
                syntax = new(DocumentValidationStatus.Indeterminate,
                    [new("$/import", "dependency.denied", "Caller policy denied access to an Avro IDL import.")]);
            }
            var status = syntax.Status switch
            {
                DocumentValidationStatus.Valid => RegistryValidationStatus.Valid,
                DocumentValidationStatus.Invalid => RegistryValidationStatus.Invalid,
                DocumentValidationStatus.Unsupported => RegistryValidationStatus.Unsupported,
                DocumentValidationStatus.Indeterminate => RegistryValidationStatus.Indeterminate,
                _ => throw new InvalidOperationException("The syntax validator returned an unknown status.")
            };
            results.Add(version.VersionId, new(status, compatibilityStatus, Reason(syntax.Diagnostics),
                compatibility is null ? null : "The Version's format has not been validated."));
        }

        if (compatibility is not null)
        {
            foreach (var version in context.Versions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var syntax = results[version.VersionId];
                if (syntax.Format != RegistryValidationStatus.Valid)
                {
                    continue;
                }

                var format = Text(version.Metadata.RootElement, "format")!;
                if (!CompatibilityFor(format))
                {
                    results[version.VersionId] = syntax with
                    {
                        Compatibility = RegistryValidationStatus.Unsupported,
                        CompatibilityReason = "compatibility.disabled: The mode is not enabled for this format."
                    };
                    continue;
                }

                var limits = LimitsFor(context, version, perCallWork);
                if (sourceTrees.TryGetValue(version.VersionId, out var sourceTree))
                {
                    limits = limits with { ProtobufSourceTree = sourceTree };
                }
                var history = Ancestors(version, byId, results, format, compatibility, limits.MaxHistory, cancellationToken);
                if (history.Status is { } failure)
                {
                    results[version.VersionId] = syntax with { Compatibility = failure, CompatibilityReason = history.Reason };
                    continue;
                }

                var compared = await _compatibility.CheckAsync(format, compatibility, version.Document.Bytes, history.Documents,
                    limits, cancellationToken).ConfigureAwait(false);
                var status = compared.Status switch
                {
                    DocumentCompatibilityStatus.Compatible => RegistryValidationStatus.Valid,
                    DocumentCompatibilityStatus.Incompatible => RegistryValidationStatus.Invalid,
                    DocumentCompatibilityStatus.Unsupported => RegistryValidationStatus.Unsupported,
                    DocumentCompatibilityStatus.Indeterminate => RegistryValidationStatus.Indeterminate,
                    _ => throw new InvalidOperationException("The compatibility validator returned an unknown status.")
                };
                results[version.VersionId] = syntax with { Compatibility = status, CompatibilityReason = Reason(compared.Diagnostics) };
            }
        }

        return results.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static History Ancestors(RegistryVersionCandidate candidate,
        Dictionary<string, RegistryVersionCandidate> versions, Dictionary<string, RegistryVersionValidation> validated,
        string format, string mode, int limit, CancellationToken cancellationToken)
    {
        var documents = new List<ReadOnlyMemory<byte>>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { candidate.VersionId };
        var current = candidate;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ancestorId = Text(current.Metadata.RootElement, "ancestorid") ??
                throw new InvalidOperationException("The engine candidate has no ancestor identifier.");
            if (ancestorId == current.VersionId)
            {
                return new(documents, null, null);
            }

            if (documents.Count >= limit)
            {
                return new(documents, RegistryValidationStatus.Indeterminate, "limit.history: The complete required ancestor chain exceeds its budget.");
            }

            if (!visited.Add(ancestorId))
            {
                throw new InvalidOperationException("The engine candidate ancestry contains a cycle.");
            }

            if (!versions.TryGetValue(ancestorId, out var ancestor))
            {
                return new(documents, RegistryValidationStatus.Indeterminate, "history.missing: A required ancestor is not in the authoritative candidate snapshot.");
            }

            if (ancestor.ExternalDocument is not null)
            {
                return new(documents, RegistryValidationStatus.Indeterminate, "reference.external: A required ancestor Document is external and has not been fetched.");
            }

            if (!string.Equals(format, Text(ancestor.Metadata.RootElement, "format"), StringComparison.OrdinalIgnoreCase))
            {
                return new(documents, RegistryValidationStatus.Unsupported, "compatibility.format: Cross-format schema evolution is not qualified.");
            }

            if (validated[ancestorId].Format != RegistryValidationStatus.Valid)
            {
                return new(documents, RegistryValidationStatus.Indeterminate, "history.unchecked: A required ancestor has not passed its own format check.");
            }

            documents.Add(ancestor.Document.Bytes);
            if (!mode.EndsWith("_transitive", StringComparison.OrdinalIgnoreCase))
            {
                return new(documents, null, null);
            }

            current = ancestor;
        }
    }

    private DocumentValidationOptions LimitsFor(RegistryResourceValidationContext context, RegistryVersionCandidate version, long work)
    {
        var documentUri = _options.DocumentUri;
        if (documentUri is null && Text(version.Metadata.RootElement, "self") is { } self)
        {
            documentUri = new Uri(self.EndsWith("$details", StringComparison.Ordinal) ? self[..^8] : self, UriKind.Absolute);
        }

        return _options with
        {
            MaxWork = work,
            MaxNodes = Math.Min(_options.MaxNodes, (int)Math.Min(context.Limits.Json.MaxNodes, work)),
            MaxDocumentBytes = Math.Min(_options.MaxDocumentBytes, context.Limits.MaxDocumentBytes),
            MaxTotalBytes = Math.Min(_options.MaxTotalBytes, context.Limits.MaxWorkingSetBytes),
            MaxDepth = Math.Min(_options.MaxDepth, context.Limits.Json.MaxDepth),
            MaxHistory = Math.Min(_options.MaxHistory, context.Limits.MaxEntityOperations),
            DocumentUri = documentUri
        };
    }

    private static string? Text(JsonElement metadata, string name) =>
        metadata.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;

    private static bool IsProtobufSource(string format) =>
        string.Equals(format, "Protobuf/2", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(format, "Protobuf/3", StringComparison.OrdinalIgnoreCase) ||
        IsGrpcSource(format);

    private static bool IsGrpcSource(string format) => string.Equals(format, "gRPC/proto3", StringComparison.OrdinalIgnoreCase);

    private static bool IsDescriptorSet(string format) => string.Equals(format, DescriptorFormat, StringComparison.OrdinalIgnoreCase);

    private static bool IsFormatOnly(string format) => IsDescriptorSet(format) ||
        IsAvroApi(format) ||
        IsGraphQl(format) ||
        string.Equals(format, OpenRpcFormat, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(format, ThriftFormat, StringComparison.OrdinalIgnoreCase) ||
        IsWsdl(format) || IsHttpApi(format) || IsSmithy(format);

    private static bool IsSmithy(string format) => string.Equals(format, SmithyFormat, StringComparison.OrdinalIgnoreCase);

    private static bool IsAvroApi(string format) =>
        string.Equals(format, AvroProtocolFormat, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(format, AvroIdlFormat, StringComparison.OrdinalIgnoreCase);

    private static bool IsGraphQl(string format) =>
        string.Equals(format, GraphQlFormat, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(format, GraphQlIntrospectionFormat, StringComparison.OrdinalIgnoreCase);

    private static bool IsHttpApi(string format) => s_httpApiFormats.Contains(format, StringComparer.OrdinalIgnoreCase);

    private static bool IsWsdl(string format) =>
        string.Equals(format, Wsdl11Format, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(format, Wsdl20Format, StringComparison.OrdinalIgnoreCase);

    private static ValueTask<ReadOnlyMemory<byte>?> NoDescriptorDependency(string _, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
    }

    private bool FormatEnabled(RegistryResourceValidationContext context, string format, CapabilityChoices choices) =>
        (!IsDescriptorSet(format) || _getDescriptorResolver is not null) &&
        (_enableAvroIdl || !string.Equals(format, AvroIdlFormat, StringComparison.OrdinalIgnoreCase)) &&
        (_enableOpenRpc || !string.Equals(format, OpenRpcFormat, StringComparison.OrdinalIgnoreCase)) &&
        (_enableThrift || !string.Equals(format, ThriftFormat, StringComparison.OrdinalIgnoreCase)) &&
        (_enableWsdl || !IsWsdl(format)) &&
        (_enableHttpApi || !IsHttpApi(format)) &&
        (context.EnabledFormats is null || choices.Contains(context.EnabledFormats, format));

    private static bool CompatibilityEnabled(RegistryResourceValidationContext context, string format, string mode,
        CapabilityChoices choices, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return context.EnabledCompatibilities is null ||
            context.EnabledCompatibilities.Any(entry =>
                choices.Matches(entry.Key, format) &&
                choices.Contains(entry.Value, mode));
    }

    private sealed class CapabilityChoices(int maxChoices, long maxWorkingSetBytes, long maxSchemaWork,
        CancellationToken cancellationToken)
    {
        private Dictionary<IReadOnlySet<string>, HashSet<string>>? _normalized;
        private int _work;
        private long _choiceBytes;

        internal long SchemaWork { get; private set; }

        internal bool Matches(string pattern, string format) =>
            RegistryFormatPattern.Matches(pattern, format, SpendSchemaWork, cancellationToken);

        private void SpendSchemaWork(long count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count > maxSchemaWork - SchemaWork)
            {
                throw ServerErrors.Create("operation_limit", "", "The compatibility capability work budget is exhausted.");
            }

            SchemaWork += count;
        }

        internal bool Contains(IReadOnlySet<string> choices, string value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (choices is FrozenSet<string> frozen && ReferenceEquals(frozen.Comparer, RegistryCaseFolding.CapabilityComparer))
            {
                return frozen.Contains(value);
            }
            if (_normalized is not null && _normalized.TryGetValue(choices, out var existing))
            {
                return existing.Contains(value);
            }

            var normalized = new HashSet<string>(RegistryCaseFolding.CapabilityComparer);
            foreach (var choice in choices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(choice);
                var choiceBytes = (long)choice.Length * sizeof(char);
                if (_work >= maxChoices || choiceBytes > maxWorkingSetBytes - _choiceBytes)
                {
                    throw ServerErrors.Create("operation_limit", "", "The capability choice work budget is exhausted.");
                }
                _work++;
                _choiceBytes += choiceBytes;
                normalized.Add(choice);
            }

            (_normalized ??= new(ReferenceEqualityComparer.Instance)).Add(choices, normalized);
            return normalized.Contains(value);
        }
    }

    private static string? Reason(IReadOnlyList<DocumentDiagnostic> diagnostics) => diagnostics.Count == 0 ? null :
        string.Join("; ", diagnostics.Select(static diagnostic => diagnostic.Code + " at " + diagnostic.Path + ": " + diagnostic.Detail));

    private sealed record History(List<ReadOnlyMemory<byte>> Documents, RegistryValidationStatus? Status, string? Reason);
}
