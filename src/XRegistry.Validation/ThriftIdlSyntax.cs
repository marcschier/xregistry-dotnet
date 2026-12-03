// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using static XRegistry.Validation.ValidationContext;

namespace XRegistry.Validation;

/// <summary>A declared Thrift exception field. An omitted ID stays unspecified.</summary>
public sealed record ThriftExceptionField(short? Id, string Name, string Type)
{
    /// <summary>Gets whether the field has an authored Thrift reference marker.</summary>
    public bool IsReference { get; init; }
}

/// <summary>A native Thrift method parameter. Omitted IDs, requiredness, and defaults stay unspecified.</summary>
public sealed record ThriftParameter(short? Id, string Name, string Type, string? Requiredness, string? DefaultLiteral)
{
    /// <summary>Gets whether the parameter has an authored Thrift reference marker.</summary>
    public bool IsReference { get; init; }
}

/// <summary>A native Thrift method selected from an entry-document service.</summary>
public sealed class ThriftOperationSelection
{
    internal ThriftOperationSelection(string service, string declaringService, string name, string returnType,
        bool isOneway, ThriftParameter[] parameters, ThriftExceptionField[] exceptions, string declaration, Uri? declaringDocumentUri)
    {
        Service = service;
        DeclaringService = declaringService;
        Name = name;
        ReturnType = returnType;
        IsOneway = isOneway;
        Parameters = Array.AsReadOnly(parameters);
        Exceptions = Array.AsReadOnly(exceptions);
        Declaration = declaration;
        DeclaringDocumentUri = declaringDocumentUri;
    }

    /// <summary>The Apache Thrift grammar revision used by the entry-document resolver.</summary>
    public const string GrammarRevision = "0.25.0";

    /// <summary>Gets the service named by the operation locator.</summary>
    public string Service { get; }
    /// <summary>Gets the service that declares the method.</summary>
    public string DeclaringService { get; }
    /// <summary>Gets the declaring document URI when known, including for inherited methods.</summary>
    public Uri? DeclaringDocumentUri { get; }
    /// <summary>Gets the exact method name.</summary>
    public string Name { get; }
    /// <summary>Gets the native return type syntax.</summary>
    public string ReturnType { get; }
    /// <summary>Gets whether the method is declared oneway.</summary>
    public bool IsOneway { get; }
    /// <summary>Gets the native parameters in the declaring document's order.</summary>
    public IReadOnlyList<ThriftParameter> Parameters { get; }
    /// <summary>Gets the declared exception fields in source order.</summary>
    public IReadOnlyList<ThriftExceptionField> Exceptions { get; }
    /// <summary>Gets the method declaration as written, excluding its list separator.</summary>
    public string Declaration { get; }
}

internal sealed partial class ThriftIdlSyntax(ValidationContext budget, Uri? documentUri,
    ApiOperationDocumentContentResolver? resolveContent = null)
{
    private readonly Dictionary<string, Service> _services = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, TypeExpression>> _recordFields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConstantValue> _constants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _enumMembers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Alias> _aliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResolvedType> _resolvedAliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _aliasHeights = new(StringComparer.Ordinal);
    private readonly List<(TypeExpression Type, TypeUse Use)> _references = [];
    private readonly List<(TypeExpression Type, ConstantValue Value)> _initializers = [];
    private readonly Dictionary<string, string> _includes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ThriftIdlSyntax> _dependencies = new(StringComparer.Ordinal);
    private (byte[] Bytes, RegistryDocumentTextEncoding Encoding)? _representation;
    private int _includeHeight;
    private string _source = "";
    private int _position;
    private int _previousEnd;
    private Token _current;

    internal async ValueTask<ThriftOperationSelection?> SelectAsync(ReadOnlyMemory<byte> bytes,
        RegistryDocumentTextEncoding encoding, string service, string operation)
    {
        await ValidateAsync(bytes, encoding).ConfigureAwait(false);
        return Select(service, operation);
    }

    internal async ValueTask ValidateAsync(ReadOnlyMemory<byte> bytes, RegistryDocumentTextEncoding? encoding = null)
    {
        var documents = new Dictionary<string, ThriftIdlSyntax>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        if (DocumentUri is not null) { active.Add(DocumentUriReference.SerializeDocument(DocumentUri)); }
        Parse(bytes, encoding ?? Utf8Encoding);
        await LoadIncludesAsync(documents, active, 1).ConfigureAwait(false);
        ValidateServiceInheritance(documents.Values.Distinct());
    }

    private void Parse(ReadOnlyMemory<byte> bytes, RegistryDocumentTextEncoding encoding)
    {
        budget.Bytes(bytes.Length, "$");
        Require(encoding.TryDecode(bytes.Span, out var text), "$", "thrift.encoding", "The Thrift source is not valid in its declared encoding.");
        _source = text;
        Read();
        while (_current.Text is "namespace" or "include" or "cpp_include")
        {
            if (Take("namespace"))
            {
                var wildcard = Take("*");
                if (!wildcard) { _ = NonKeywordIdentifier(qualified: true); }
                _ = NonKeywordIdentifier(qualified: true);
                if (!wildcard) { Annotations(); }
                continue;
            }
            var include = Take("include");
            if (!include) { Expect("cpp_include"); }
            Require(_current.Kind == Kind.Literal, "$", "thrift.syntax", "A Thrift include path must be a string literal.");
            var path = _current.Text[1..^1];
            Read();
            if (!include) { continue; }
            string key;
            if (budget.Options.ResolveThriftInclude is not null)
            {
                path = DecodeIncludePath(path);
                var name = path.AsSpan(path.LastIndexOf('/') + 1);
                if (path.Any(char.IsControl) || path.Contains('\\', StringComparison.Ordinal) ||
                    name.IsEmpty || name.SequenceEqual(".") || name.SequenceEqual(".."))
                {
                    Fail(DocumentValidationStatus.Unsupported, "$", "thrift.include_path",
                        "A caller-resolved Thrift include requires a slash-separated file path.");
                }
                key = path;
            }
            else
            {
                if (!IncludePath().IsMatch(path))
                {
                    Fail(DocumentValidationStatus.Unsupported, "$", "thrift.include_path",
                        "Thrift includes require a portable relative .thrift path.");
                }
                key = path[(path.LastIndexOf('/') + 1)..^7];
            }
            Require(_includes.TryAdd(key, path), "$", "thrift.include_alias",
                "Thrift includes cannot repeat the same lookup path or URI-mode qualifier.");
        }
        while (_current.Kind != Kind.End)
        {
            var declaration = Identifier();
            if (declaration == "const")
            {
                var type = Type();
                var nameOfConstant = NonKeywordIdentifier();
                Expect("=");
                var value = Constant();
                Require(_constants.TryAdd(nameOfConstant, value), "$", "thrift.duplicate_constant",
                    "Thrift constant declarations must have distinct names.");
                _initializers.Add((type, value));
                Separator();
                continue;
            }
            var firstReference = _references.Count;
            var aliasType = declaration == "typedef" ? Type() : null;
            var name = NonKeywordIdentifier();
            Require(!_services.ContainsKey(name) && !_types.ContainsKey(name) && !_aliases.ContainsKey(name),
                "$", "thrift.duplicate_declaration", "Thrift top-level declarations must have distinct names.");
            switch (declaration)
            {
                case "service":
                    ServiceDeclaration(name);
                    break;
                case "struct" or "union" or "exception":
                    _types.Add(name, declaration);
                    if (declaration != "exception") { _ = Take("xsd_all"); }
                    Expect("{");
                    var fields = new Dictionary<string, TypeExpression>(StringComparer.Ordinal);
                    _ = Fields("}", exception: false, recordFields: fields, union: declaration == "union");
                    _recordFields.Add(name, fields);
                    break;
                case "enum":
                    _types.Add(name, declaration);
                    _enumMembers.Add(name, EnumValues());
                    break;
                case "typedef":
                    _aliases.Add(name, new(aliasType!,
                        _references.GetRange(firstReference, _references.Count - firstReference).ConvertAll(static x => x.Type.Name)));
                    break;
                default:
                    Fail(DocumentValidationStatus.Unsupported, "$", "thrift.declaration_unsupported",
                        "This Thrift declaration is outside the entry-file service selection profile.");
                    break;
            }
            Annotations();
            Separator();
        }
    }

    private static string DecodeIncludePath(string literal)
    {
        if (!literal.Contains('\\', StringComparison.Ordinal)) { return literal; }
        var path = new StringBuilder(literal.Length);
        for (var index = 0; index < literal.Length; index++)
        {
            var value = literal[index];
            path.Append(value != '\\' ? value : literal[++index] switch
            {
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                var escaped => escaped
            });
        }
        return path.ToString();
    }

    private async ValueTask LoadIncludesAsync(Dictionary<string, ThriftIdlSyntax> documents,
        HashSet<string> active, int depth)
    {
        budget.Node(depth);
        foreach (var (includeKey, path) in _includes)
        {
            CheckIncludeDepth(depth, 1);
            budget.Work(path.Length);
            var origin = DocumentUri;
            if (origin is null)
            {
                Fail(DocumentValidationStatus.Indeterminate, "$/include", "dependency.base_uri",
                    "Relative Thrift includes require an absolute source document URI.");
            }
            budget.Work(origin.OriginalString.Length, "$/include");
            var requested = budget.Options.ResolveThriftInclude is null ? ResolveIncludeUri(origin, path) : null;
            var key = requested is null ? null : DocumentUriReference.SerializeDocument(requested);
            ThriftIdlSyntax? dependency = null;
            if (key is not null)
            {
                Require(!active.Contains(key), "$/include", "thrift.include_cycle", "Thrift includes contain a cycle.");
                documents.TryGetValue(key, out dependency);
            }
            if (dependency is null)
            {
                var (bytes, effectiveUri, encoding) = await AcquireIncludeAsync(origin, path, key, requested).ConfigureAwait(false);
                var effectiveKey = DocumentUriReference.SerializeDocument(effectiveUri);
                Require(!active.Contains(effectiveKey), "$/include", "thrift.include_cycle", "Thrift includes contain a cycle.");
                if (documents.TryGetValue(effectiveKey, out dependency))
                {
                    budget.Bytes(bytes.Length, "$/include");
                    budget.Work(bytes.Length, "$/include");
                    Require(DocumentUriReference.SerializeDocument(dependency.DocumentUri!) == effectiveKey &&
                        dependency._representation is { } known && known.Encoding.Encoding.Equals(encoding.Encoding) &&
                        bytes.Span.SequenceEqual(known.Bytes), "$/include", "thrift.include_identity",
                        "Thrift include routes disagree on the effective document or its representation.");
                }
                else
                {
                    dependency = new ThriftIdlSyntax(budget, effectiveUri, resolveContent);
                    if (resolveContent is not null || budget.Options.ResolveThriftInclude is not null)
                    {
                        budget.CheckBytes(bytes.Length, "$/include");
                        budget.Work(bytes.Length, "$/include");
                        var owned = bytes.ToArray();
                        dependency._representation = (owned, encoding);
                        bytes = owned;
                    }
                    dependency.Parse(bytes, encoding);
                    if (key is not null) { active.Add(key); }
                    active.Add(effectiveKey);
                    await dependency.LoadIncludesAsync(documents, active, depth + 1).ConfigureAwait(false);
                    if (key is not null) { active.Remove(key); }
                    active.Remove(effectiveKey);
                    if (effectiveKey != key) { documents.Add(effectiveKey, dependency); }
                }
                if (key is not null) { documents.Add(key, dependency); }
            }
            var includeHeight = 1 + dependency._includeHeight;
            CheckIncludeDepth(depth, includeHeight);
            _includeHeight = Math.Max(_includeHeight, includeHeight);
            var alias = budget.Options.ResolveThriftInclude is null
                ? includeKey : ResolveIncludeAlias(path, dependency.DocumentUri!);
            Require(_dependencies.TryAdd(alias, dependency), "$/include", "thrift.include_alias",
                "Thrift include qualifiers must be distinct in the containing document.");
        }
        var activeAliases = new HashSet<(ThriftIdlSyntax Document, string Alias)>();
        foreach (var alias in _aliases.Keys) { ValidateAlias(alias, activeAliases, 1); }
        foreach (var (type, use) in _references)
        {
            var resolved = ResolveType(type);
            Require(resolved is not null && (use != TypeUse.Throws || resolved.Value.Kind == "exception"),
                "$", "thrift.type", "A Thrift type must be declared locally or in a direct include; throws requires an exception type.");
            Require(use != TypeUse.Member || resolved.Value.Kind != "exception", "$", "thrift.exception_type",
                "A Thrift exception cannot be used directly as a record member, method parameter, or return type.");
        }
        var activeConstants = new HashSet<(ThriftIdlSyntax Document, string Name)>();
        foreach (var (type, value) in _initializers)
        {
            ValidateConstant(type, value, this, activeConstants, 1);
        }
    }

    private string ResolveIncludeAlias(string path, Uri effective)
    {
        var source = effective.IsFile ? effective.AbsolutePath : path;
        budget.Work(source.Length + 1L, "$/include");
        var name = source[(source.LastIndexOf('/') + 1)..];
        if (effective.IsFile) { name = Uri.UnescapeDataString(name); }
        var dot = name.LastIndexOf('.');
        var alias = dot < 0 ? name : name[..dot];
        Require(IncludeAlias().IsMatch(alias), "$/include", "thrift.include_alias",
            "The Thrift include filename does not give a usable program qualifier.");
        return alias;
    }

    private static Uri ResolveIncludeUri(Uri origin, string path)
    {
        if (DocumentUriReference.ReinterpretsIpv4Host(origin.OriginalString, origin) ||
            DocumentUriReference.HasIpv6Scope(origin))
        {
            Fail(DocumentValidationStatus.Indeterminate, "$/include", "dependency.host",
                "The authored Thrift include authority cannot be preserved when resolving relative paths.");
        }
        Require(DocumentUriReference.TryResolve(origin, path, out var uri) && uri is not null,
            "$/include", "dependency.uri", "The Thrift include cannot be resolved against its document URI.");
        return uri;
    }

    private void CheckIncludeDepth(int depth, int includeHeight)
    {
        if (includeHeight > budget.Options.MaxDepth - depth)
        {
            Fail(DocumentValidationStatus.Indeterminate, "$/include", "limit.depth",
                "The Thrift include nesting limit was exceeded.");
        }
    }

    private async ValueTask<(ReadOnlyMemory<byte> Bytes, Uri Uri, RegistryDocumentTextEncoding Encoding)>
        AcquireIncludeAsync(Uri origin, string includePath, string? key, Uri? requested)
    {
        const string path = "$/include";
        var resolveInclude = budget.Options.ResolveThriftInclude;
        if (resolveContent is null && resolveInclude is null)
        {
            return (await budget.ResolveAsync(key!, path).ConfigureAwait(false), requested!, Utf8Encoding);
        }
        budget.ReserveReference(path);
        var token = budget.CancellationToken;
        var acquisition = resolveInclude is null ? resolveContent!(key!, token) : resolveInclude(origin, includePath, token);
        var acquired = await acquisition.AsTask().WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (acquired is null)
        {
            Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                "The caller-supplied resolver did not return the Thrift document.");
        }
        budget.Work(1L + acquired.ContentType.Length, path);
        var separator = acquired.ContentType.IndexOf(';');
        var mediaType = (separator < 0 ? acquired.ContentType : acquired.ContentType[..separator]).Trim();
        if (!RegistryDocumentTextEncoding.TryResolve(acquired.ContentType, out var encoding, out _) ||
            !ApiOperationDocumentResolver.IsDeclaredMediaType(acquired.ContentType) ||
            !mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase))
        {
            Fail(DocumentValidationStatus.Unsupported, path, "contenttype.unsupported",
                "A Thrift dependency requires text/plain with a supported character encoding.");
        }
        var effective = acquired.EffectiveUri is { } finalUri
            ? ApiOperationDocumentResolver.ParseEffectiveDependencyUri(finalUri, budget, path) : requested;
        if (effective is null)
        {
            Fail(DocumentValidationStatus.Indeterminate, path, "dependency.effective_uri",
                "A caller-resolved Thrift include requires an absolute effective document URI.");
        }
        return (acquired.Content, effective, encoding);
    }

    private void ValidateConstant(TypeExpression type, ConstantValue value, ThriftIdlSyntax valueOwner,
        HashSet<(ThriftIdlSyntax Document, string Name)> active, int depth)
    {
        budget.Node(depth);
        var target = ResolveType(type);
        if (value.Kind == ConstantKind.Reference)
        {
            var name = value.Text!;
            var (constantOwner, constantName) = valueOwner.ResolveName(name);
            if (constantOwner is not null && constantOwner._constants.TryGetValue(constantName, out var constant))
            {
                var key = (constantOwner, constantName);
                Require(active.Add(key), "$", "thrift.constant_cycle", "Thrift constants contain a reference cycle.");
                ValidateConstant(type, constant, constantOwner, active, depth + 1);
                active.Remove(key);
                return;
            }

            var separator = name.LastIndexOf('.');
            if (separator < 0 && target is { Kind: "enum", DeclaredName: not null } enumType &&
                enumType.Owner._enumMembers[enumType.DeclaredName].ContainsKey(name))
            {
                return;
            }
            if (separator > 0)
            {
                var (enumOwner, enumName) = valueOwner.ResolveName(name[..separator]);
                if (enumOwner is not null && enumOwner._enumMembers.TryGetValue(enumName, out var members) &&
                    members.TryGetValue(name[(separator + 1)..], out var number))
                {
                    if (target is { Kind: "enum" })
                    {
                        Require(target.Value.Owner == enumOwner && target.Value.DeclaredName == enumName, "$",
                            "thrift.constant_type", "The Thrift enum value belongs to a different enum.");
                        return;
                    }
                    value = new(ConstantKind.Integer, Integer: number);
                }
            }
            Require(value.Kind != ConstantKind.Reference, "$", "thrift.constant_reference",
                "The Thrift constant reference does not name a declared constant or enum member.");
        }
        var matches = target?.Kind switch
        {
            "bool" or "byte" or "i8" or "i16" or "i32" or "i64" => value.Kind == ConstantKind.Integer,
            "double" => value.Kind is ConstantKind.Integer or ConstantKind.Floating,
            "string" or "binary" or "uuid" => value.Kind == ConstantKind.String,
            "list" or "set" => value.Kind == ConstantKind.List,
            "map" or "struct" or "union" or "exception" => value.Kind == ConstantKind.Map,
            "enum" => value.Kind == ConstantKind.Integer &&
                ContainsEnumValue(target.Value, value.Integer),
            _ => false
        };
        Require(matches && target is not null, "$", "thrift.constant_type",
            "The Thrift literal is not compatible with its declared type.");
        var (owner, expression, kind, declaredName) = target.Value;
        var inRange = kind switch
        {
            "byte" or "i8" => value.Integer is >= sbyte.MinValue and <= sbyte.MaxValue,
            "i16" => value.Integer is >= short.MinValue and <= short.MaxValue,
            "i32" => value.Integer is >= int.MinValue and <= int.MaxValue,
            _ => true
        };
        Require(inRange, "$", "thrift.constant_range", "The Thrift integer literal is outside its declared signed type's range.");
        if (kind == "uuid")
        {
            Require(value.Text is { Length: 38 or 40 } literal && IsUuidText(literal.AsSpan(1, literal.Length - 2)),
                "$", "thrift.constant_uuid", "A Thrift uuid literal must contain a UUID in hyphenated hexadecimal form.");
        }
        if (value.Items is not { } items) { return; }
        Require(kind != "union" || items.Count == 2, "$", "thrift.constant_union",
            "A Thrift union literal must initialize exactly one member.");
        if (expression.First is { } first)
        {
            for (var index = 0; index < items.Count; index++)
            {
                var itemType = expression.Second is { } second && index % 2 == 1 ? second : first;
                owner.ValidateConstant(itemType, items[index], valueOwner, active, depth + 1);
            }
        }
        else if (declaredName is not null && owner._recordFields.TryGetValue(declaredName, out var fields))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < items.Count; index += 2)
            {
                budget.Work();
                var field = valueOwner.ResolveRecordKey(items[index], active, depth + 1);
                budget.Work(field.Length);
                Require(fields.TryGetValue(field, out var fieldType) && seen.Add(field), "$", "thrift.constant_field",
                    "A Thrift record literal must name distinct declared fields.");
                owner.ValidateConstant(fieldType, items[index + 1], valueOwner, active, depth + 1);
            }
        }
    }

    private static bool IsUuidText(ReadOnlySpan<char> text)
    {
        if (text.Length == 38 && text[0] == '{' && text[^1] == '}')
        {
            text = text[1..^1];
        }
        if (text.Length != 36) { return false; }
        for (var index = 0; index < text.Length; index++)
        {
            if (index is 8 or 13 or 18 or 23 ? text[index] != '-' : !char.IsAsciiHexDigit(text[index]))
            {
                return false;
            }
        }
        return true;
    }

    private string ResolveRecordKey(ConstantValue value, HashSet<(ThriftIdlSyntax Document, string Name)> active, int depth)
    {
        budget.Node(depth);
        if (value.Kind == ConstantKind.Reference)
        {
            var (owner, name) = ResolveName(value.Text!);
            ConstantValue constant = default;
            Require(owner is not null && owner._constants.TryGetValue(name, out constant), "$",
                "thrift.constant_reference", "The Thrift record key does not name a declared constant.");
            var key = (owner, name);
            Require(active.Add(key), "$", "thrift.constant_cycle", "Thrift constants contain a reference cycle.");
            var result = owner.ResolveRecordKey(constant, active, depth + 1);
            active.Remove(key);
            return result;
        }
        Require(value.Kind == ConstantKind.String && value.Text is not null, "$", "thrift.constant_field",
            "A Thrift record literal must name its fields with strings.");
        return value.Text[1..^1];
    }

    private bool ContainsEnumValue(ResolvedType target, long number)
    {
        foreach (var candidate in target.Owner._enumMembers[target.DeclaredName!].Values)
        {
            budget.Work();
            if (candidate == number) { return true; }
        }
        return false;
    }

    private void ValidateServiceInheritance(IEnumerable<ThriftIdlSyntax> includes)
    {
        var children = new Dictionary<Service, List<Service>>(ReferenceEqualityComparer.Instance);
        var roots = new List<Service>();
        var serviceCount = 0;
        RegisterDocument(this);
        foreach (var document in includes) { RegisterDocument(document); }

        var pending = new Stack<(Service Service, int Depth, bool Entering)>();
        var methods = new HashSet<string>(StringComparer.Ordinal);
        var visited = 0;
        foreach (var root in roots)
        {
            pending.Push((root, 1, true));
            while (pending.TryPop(out var entry))
            {
                var (service, depth, entering) = entry;
                budget.Work();
                if (entering && depth > budget.Options.MaxDepth)
                {
                    Fail(DocumentValidationStatus.Indeterminate, "$", "limit.depth",
                        "The Thrift service inheritance nesting limit was exceeded.");
                }
                foreach (var name in service.Methods.Keys)
                {
                    budget.Work(name.Length + 1L);
                    if (entering)
                    {
                        Require(methods.Add(name), "$", "thrift.ambiguous",
                            "A method is declared more than once in the service inheritance chain.");
                    }
                    else
                    {
                        methods.Remove(name);
                    }
                }
                if (!entering) { continue; }
                visited++;
                pending.Push((service, depth, false));
                if (!children.TryGetValue(service, out var derived)) { continue; }
                foreach (var child in derived) { pending.Push((child, depth + 1, true)); }
            }
        }
        Require(visited == serviceCount, "$", "thrift.extends", "The service inheritance graph contains a cycle.");

        void RegisterDocument(ThriftIdlSyntax document)
        {
            foreach (var service in document._services.Values)
            {
                budget.Work();
                serviceCount++;
                if (service.Base is null)
                {
                    roots.Add(service);
                    continue;
                }
                var (owner, localName) = document.ResolveName(service.Base);
                var parent = owner?._services.GetValueOrDefault(localName);
                Require(parent is not null, "$", "thrift.extends",
                    "The base service must be declared locally or in a direct Thrift include.");
                if (!children.TryGetValue(parent, out var derived))
                {
                    derived = [];
                    children.Add(parent, derived);
                }
                derived.Add(service);
            }
        }
    }

    private (ThriftIdlSyntax? Document, string LocalName) ResolveName(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 ? (this, name) : (_dependencies.GetValueOrDefault(name[..dot]), name[(dot + 1)..]);
    }

    private int ValidateAlias(string name, HashSet<(ThriftIdlSyntax Document, string Alias)> active, int depth)
    {
        budget.Work();
        if (_aliasHeights.TryGetValue(name, out var cachedHeight))
        {
            if (cachedHeight > budget.Options.MaxDepth - depth + 1)
            {
                Fail(DocumentValidationStatus.Indeterminate, "$", "limit.depth",
                    "The Thrift type alias nesting limit was exceeded.");
            }
            return cachedHeight;
        }
        budget.Node(depth);
        Require(active.Add((this, name)), "$", "thrift.typedef_cycle", "Thrift type aliases contain a cycle.");
        var height = 1;
        foreach (var reference in _aliases[name].References)
        {
            budget.Work(reference.Length);
            var (owner, localName) = ResolveName(reference);
            if (owner is not null && owner._aliases.ContainsKey(localName))
            {
                height = Math.Max(height, 1 + owner.ValidateAlias(localName, active, depth + 1));
            }
        }
        active.Remove((this, name));
        _aliasHeights.Add(name, height);
        return height;
    }

    private ResolvedType? ResolveType(TypeExpression type)
    {
        var document = this;
        List<(ThriftIdlSyntax Document, string Alias)>? visited = null;
        ResolvedType? result = null;
        while (true)
        {
            var name = type.Name;
            budget.Work(name.Length + 1L);
            if (IsBuiltIn(name) || type.First is not null)
            {
                result = new(document, type, name);
                break;
            }
            var (owner, localName) = document.ResolveName(name);
            if (owner is null) { break; }
            if (owner._types.TryGetValue(localName, out var kind))
            {
                result = new(owner, type, kind, localName);
                break;
            }
            if (owner._resolvedAliases.TryGetValue(localName, out var cached))
            {
                result = cached;
                break;
            }
            if (!owner._aliases.TryGetValue(localName, out var alias)) { break; }
            (visited ??= []).Add((owner, localName));
            document = owner;
            type = alias.Target;
        }
        if (result is { } resolved && visited is not null)
        {
            foreach (var (owner, alias) in visited) { owner._resolvedAliases.Add(alias, resolved); }
        }
        return result;
    }

    private ThriftOperationSelection? Select(string service, string operation)
    {
        if (!_services.TryGetValue(service, out var current)) { return null; }
        var document = this;
        var owner = service;
        while (true)
        {
            budget.Work();
            if (current.Methods.TryGetValue(operation, out var method))
            {
                var parameters = new ThriftParameter[method.Parameters.Length];
                for (var index = 0; index < parameters.Length; index++)
                {
                    var parameter = method.Parameters[index];
                    budget.Work(1L + (parameter.DefaultEnd - parameter.DefaultStart));
                    parameters[index] = new(parameter.Id, parameter.Name, parameter.Type, parameter.Requiredness,
                        parameter.DefaultStart < 0 ? null : document._source[parameter.DefaultStart..parameter.DefaultEnd])
                    {
                        IsReference = parameter.IsReference
                    };
                }
                return new(service, owner, operation, method.ReturnType, method.Oneway, parameters, method.Throws,
                    document._source[method.Start..method.End], document.DocumentUri);
            }
            if (current.Base is null) { return null; }
            var (baseDocument, baseName) = document.ResolveName(current.Base);
            document = baseDocument!;
            owner = baseName;
            current = document._services[owner];
        }
    }

    private Uri? DocumentUri { get; } = documentUri;

    private static readonly RegistryDocumentTextEncoding Utf8Encoding =
        RegistryDocumentTextEncoding.TryResolve("text/plain; charset=utf-8", out var encoding, out _)
            ? encoding : throw new InvalidOperationException("UTF-8 Thrift dependency decoding is unavailable.");

    private void ServiceDeclaration(string service)
    {
        var baseService = Take("extends") ? NonKeywordIdentifier(qualified: true) : null;
        Expect("{");
        var methods = new Dictionary<string, Method>(StringComparer.Ordinal);
        while (!Take("}"))
        {
            var start = _current.Start;
            var oneway = Take("oneway") || Take("async");
            var returnType = Take("void") ? "void" : Type(use: TypeUse.Member).Syntax;
            var name = NonKeywordIdentifier();
            Expect("(");
            var parameters = new List<Parameter>();
            _ = Fields(")", exception: false, parameters: parameters);
            var throws = Take("throws") ? ReadThrows() : [];
            Require(!oneway || returnType == "void" && throws.Length == 0, "$", "thrift.oneway",
                "A oneway method must return void and cannot declare exceptions.");
            Annotations();
            var end = _previousEnd;
            Separator();
            Require(methods.TryAdd(name, new Method(returnType, oneway, parameters.ToArray(), throws, start, end)), "$", "thrift.ambiguous",
                "A Thrift service cannot declare a method more than once.");
        }
        _services.Add(service, new Service(baseService, methods));
    }

    private ThriftExceptionField[] ReadThrows()
    {
        Expect("(");
        return Fields(")", exception: true);
    }

    private ThriftExceptionField[] Fields(string closing, bool exception, int depth = 1,
        Dictionary<string, TypeExpression>? recordFields = null, List<Parameter>? parameters = null, bool union = false)
    {
        budget.Node(depth);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<short>();
        var entries = new List<ThriftExceptionField>();
        var unionHasDefault = false;
        while (!Take(closing))
        {
            short? id = null;
            if (_current.Kind == Kind.Number || _current.Text is "true" or "false")
            {
                Require(TryReadInteger(_current.Text, out var value) && value is >= short.MinValue and <= short.MaxValue &&
                    ids.Add((short)value), "$", "thrift.field_id", "Explicit Thrift field IDs must be distinct signed 16-bit integers.");
                id = (short)value;
                Read();
                Expect(":");
            }
            var requiredness = Take("required") ? "required" : Take("optional") ? "optional" : null;
            var use = exception ? TypeUse.Throws :
                recordFields is not null || parameters is not null ? TypeUse.Member : TypeUse.Other;
            var type = Type(use: use);
            var isReference = Take("&");
            var name = Identifier();
            Require(name is not ("true" or "false" or "cpp_type" or "xsd_all" or "xsd_optional" or "xsd_nillable" or "xsd_attrs"),
                "$", "thrift.syntax", "This Thrift language keyword cannot be used as a field name.");
            Require(names.Add(name), "$", "thrift.field", "Thrift field names must be distinct within their record.");
            recordFields?.Add(name, type);
            var defaultStart = -1;
            var defaultEnd = -1;
            if (Take("="))
            {
                if (union)
                {
                    Require(!unionHasDefault, "$", "thrift.union_default",
                        "A Thrift union cannot declare more than one field default.");
                    unionHasDefault = true;
                }
                defaultStart = _current.Start;
                _initializers.Add((type, Constant()));
                defaultEnd = _previousEnd;
            }
            parameters?.Add(new(id, name, type.Syntax, requiredness, defaultStart, defaultEnd, isReference));
            _ = Take("xsd_optional");
            _ = Take("xsd_nillable");
            if (Take("xsd_attrs"))
            {
                Expect("{");
                _ = Fields("}", exception: false, depth + 1);
            }
            Annotations();
            if (exception) { entries.Add(new(id, name, type.Syntax) { IsReference = isReference }); }
            Separator();
        }
        return entries.ToArray();
    }

    private Dictionary<string, int> EnumValues()
    {
        Expect("{");
        var members = new Dictionary<string, int>(StringComparer.Ordinal);
        long next = 0;
        while (!Take("}"))
        {
            var name = NonKeywordIdentifier();
            if (Take("="))
            {
                Require(TryReadInteger(_current.Text, out var value) && value is >= int.MinValue and <= int.MaxValue, "$", "thrift.enum",
                    "A Thrift enum value must be a signed 32-bit integer.");
                next = value;
                Read();
            }
            Require(next <= int.MaxValue, "$", "thrift.enum", "The implicit Thrift enum value is out of range.");
            Require(members.TryAdd(name, (int)next), "$", "thrift.enum", "Thrift enum member names must be distinct.");
            next++;
            Annotations();
            Separator();
        }
        return members;
    }

    private TypeExpression Type(int depth = 1, TypeUse use = TypeUse.Other)
    {
        budget.Node(depth);
        var name = Identifier(qualified: true);
        if (use != TypeUse.Throws && IsContainerName(name))
        {
            if (Take("cpp_type")) { Literal(); }
            Expect("<");
            var first = Type(depth + 1);
            TypeExpression? second = null;
            if (name == "map")
            {
                Expect(",");
                second = Type(depth + 1);
            }
            Expect(">");
            if (name == "list" && Take("cpp_type")) { Literal(); }
            Annotations();
            budget.Work(first.Syntax.Length + (second?.Syntax.Length ?? 0L));
            var syntax = second is not null ? $"{name}<{first.Syntax},{second.Syntax}>" : $"{name}<{first.Syntax}>";
            return new(name, syntax, first, second);
        }
        var type = new TypeExpression(name, name);
        if (use == TypeUse.Throws || !IsBuiltIn(name))
        {
            _references.Add((type, use));
        }
        else
        {
            Annotations();
        }
        return type;
    }

    private static bool IsContainerName(string name) => name is "list" or "set" or "map";

    private void Annotations()
    {
        if (!Take("(")) { return; }
        while (!Take(")"))
        {
            _ = NonKeywordIdentifier(qualified: true);
            if (Take("=")) { Literal(); }
            Separator();
        }
    }

    private void Literal()
    {
        Require(_current.Kind == Kind.Literal, "$", "thrift.syntax", "A Thrift string literal is required.");
        Read();
    }

    private ConstantValue Constant(int depth = 1)
    {
        budget.Node(depth);
        if (Take("["))
        {
            var items = new List<ConstantValue>();
            while (!Take("]")) { items.Add(Constant(depth + 1)); Separator(); }
            return new(ConstantKind.List, items);
        }
        else if (Take("{"))
        {
            var items = new List<ConstantValue>();
            while (!Take("}"))
            {
                items.Add(Constant(depth + 1));
                Expect(":");
                items.Add(Constant(depth + 1));
                Separator();
            }
            return new(ConstantKind.Map, items);
        }
        else if (_current.Kind is Kind.Name or Kind.Number or Kind.Literal)
        {
            var token = _current;
            Read();
            if (token.Kind == Kind.Literal) { return new(ConstantKind.String, Text: token.Text); }
            if (token.Kind == Kind.Name)
            {
                return token.Text switch
                {
                    "true" => new(ConstantKind.Integer, Integer: 1),
                    "false" => new(ConstantKind.Integer),
                    _ => new(ConstantKind.Reference, Text: token.Text)
                };
            }
            if (!HasHexPrefix(token.Text) && token.Text.AsSpan().IndexOfAny('.', 'e', 'E') >= 0)
            {
                Require(double.TryParse(token.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var floating) &&
                    double.IsFinite(floating), "$", "thrift.constant_range",
                    "A Thrift floating-point literal must fit a finite double.");
                return new(ConstantKind.Floating);
            }
            Require(TryReadInteger(token.Text, out var integer),
                "$", "thrift.constant_range", "Thrift integer literals must fit the compiler's signed 64-bit integer range.");
            return new(ConstantKind.Integer, Integer: integer);
        }
        else
        {
            throw new ValidationFailure(DocumentValidationStatus.Invalid,
                new("$", "thrift.syntax", "A Thrift constant value is required."));
        }
    }

    private static bool HasHexPrefix(ReadOnlySpan<char> text) =>
        text[(text.Length != 0 && text[0] is '+' or '-' ? 1 : 0)..].StartsWith("0x", StringComparison.Ordinal);

    private static bool TryReadInteger(ReadOnlySpan<char> text, out long value)
    {
        if (text.SequenceEqual("true")) { value = 1; return true; }
        if (text.SequenceEqual("false")) { value = 0; return true; }
        if (!HasHexPrefix(text))
        {
            return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }
        var offset = text[0] is '+' or '-' ? 3 : 2;
        if (!ulong.TryParse(text[offset..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var magnitude) ||
            magnitude > long.MaxValue)
        {
            value = 0;
            return false;
        }
        value = text[0] == '-' ? -(long)magnitude : (long)magnitude;
        return true;
    }

    private string Identifier(bool qualified = false)
    {
        Require(_current.Kind == Kind.Name && (qualified || !_current.Text.Contains('.')), "$", "thrift.syntax",
            "A Thrift identifier is required.");
        var value = _current.Text;
        Read();
        return value;
    }

    private string NonKeywordIdentifier(bool qualified = false)
    {
        var name = Identifier(qualified);
        Require(!IsBuiltIn(name) && !IsContainerName(name) &&
            name is not ("true" or "false" or "namespace" or "cpp_include" or "cpp_type" or
                "xsd_all" or "xsd_optional" or "xsd_nillable" or "xsd_attrs" or "include" or "void" or
                "oneway" or "async" or "typedef" or "struct" or "union" or "exception" or "extends" or
                "throws" or "service" or "enum" or "const" or "required" or "optional"),
            "$", "thrift.syntax", "A Thrift identifier in this position cannot be a language keyword.");
        return name;
    }

    private void Separator() { if (!Take(",")) { _ = Take(";"); } }
    private void Expect(string token) => Require(Take(token), "$", "thrift.syntax", $"The Thrift source requires {token}.");
    private bool Take(string token)
    {
        if (_current.Text != token) { return false; }
        Read();
        return true;
    }

    private void Read()
    {
        _previousEnd = _position;
        while (_position < _source.Length)
        {
            var match = Lexeme().Match(_source, _position);
            Require(match.Success, "$", "thrift.syntax", "The Thrift source contains an invalid or unterminated token.");
            budget.Work(match.Length);
            _position += match.Length;
            if (match.Groups["skip"].Success) { continue; }
            budget.Node(1);
            var kind = match.Groups["name"].Success ? Kind.Name : match.Groups["number"].Success ? Kind.Number :
                match.Groups["literal"].Success ? Kind.Literal : Kind.Punctuation;
            _current = new(kind, match.Value, match.Index);
            return;
        }
        _current = new(Kind.End, "", _position);
    }

    private static bool IsBuiltIn(string name) =>
        name is "bool" or "byte" or "i8" or "i16" or "i32" or "i64" or "double" or "string" or "binary" or "uuid";

    [GeneratedRegex("""\G(?:(?<skip>[ \t\r\n]+|//[^\r\n]*|\#[^\r\n]*|/\*(?:[^*]|\*(?!/))*\*/)|(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)*)(?![A-Za-z0-9_.])|(?<number>[+-]?(?:0x[0-9A-Fa-f]+|(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?))|(?<literal>"(?:[^"\\\r\n]|\\["'\\nrt])*"|'(?:[^'\\\r\n]|\\["'\\nrt])*')|[{}()<>\[\]:,;=*&])""", RegexOptions.CultureInvariant)]
    private static partial Regex Lexeme();

    [GeneratedRegex(@"\A(?:[A-Za-z0-9_][A-Za-z0-9_.-]*/|\.\.?/)*[A-Za-z_][A-Za-z0-9_]*\.thrift\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex IncludePath();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IncludeAlias();

    private enum Kind { End, Name, Number, Literal, Punctuation }
    private enum TypeUse { Other, Member, Throws }
    private enum ConstantKind { Reference, Integer, Floating, String, List, Map }
    private readonly record struct Token(Kind Kind, string Text, int Start);
    private sealed record Alias(TypeExpression Target, List<string> References);
    private sealed record TypeExpression(string Name, string Syntax, TypeExpression? First = null, TypeExpression? Second = null);
    private readonly record struct ResolvedType(ThriftIdlSyntax Owner, TypeExpression Expression, string Kind,
        string? DeclaredName = null);
    private readonly record struct ConstantValue(ConstantKind Kind, List<ConstantValue>? Items = null, string? Text = null,
        long Integer = 0);
    private sealed record Service(string? Base, Dictionary<string, Method> Methods);
    private readonly record struct Parameter(short? Id, string Name, string Type, string? Requiredness,
        int DefaultStart, int DefaultEnd, bool IsReference);
    private sealed record Method(string ReturnType, bool Oneway, Parameter[] Parameters, ThriftExceptionField[] Throws, int Start, int End);
}
