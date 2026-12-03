// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Validation;

internal sealed class AvroIdlSyntax(ValidationContext context, Action<AvroSyntax>? validateDeclarations = null)
{
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private readonly HashSet<string> _activeDocuments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileResult> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _messageNamespaces = new(StringComparer.Ordinal);
    // IDL union defaults use a different branch rule from imported Avro Protocol JSON.
    private readonly HashSet<int> _idlTypeIndices = [];
    private readonly HashSet<string> _idlMessageNames = new(StringComparer.Ordinal);
    private FileResult? _rootResult;
    private JsonArray? _importedMainSchemas;
    private JsonArray? _validationTypeSchemas;
    private long _expandedFieldTypeNodes;
    private ValidationContext Context => context;

    internal IReadOnlyDictionary<string, string> MessageNamespaces => _messageNamespaces;
    internal IReadOnlySet<int> IdlTypeIndices => _idlTypeIndices;
    internal IReadOnlySet<string> IdlMessageNames => _idlMessageNames;

    internal static bool IsFormat(string format)
        => format.Equals("AvroIDL/1.12.0", StringComparison.OrdinalIgnoreCase);

    internal async ValueTask<JsonDocument> ReadProtocolAsync(ReadOnlyMemory<byte> document, Uri? documentUri)
    {
        var rootKey = "$root";
        if (documentUri is not null)
        {
            context.Work(1L + 3L * documentUri.OriginalString.Length, "$/import");
            rootKey = DocumentUriReference.SerializeDocumentPreservingAuthoredHost(documentUri);
        }
        _activeDocuments.Add(rootKey);
        var result = await ReadIdlAsync(document, documentUri, 0).ConfigureAwait(false);
        _activeDocuments.Remove(rootKey);
        if (!result.IsProtocol)
        {
            ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "avroidl.schema_only",
                "The Avro IDL API profile requires a protocol, not a schema-only document.");
        }
        _rootResult = result;

        var types = new JsonArray();
        _validationTypeSchemas = result.Types.Any(static type => type.SchemaImport && !IsNamedDeclaration(type.Value))
            ? new JsonArray()
            : null;
        _idlTypeIndices.Clear();
        for (var index = 0; index < result.Types.Count; index++)
        {
            var type = result.Types[index];
            if (type.IsIdlDeclaration) { _idlTypeIndices.Add(index); }
            _validationTypeSchemas?.Add(type.Value?.DeepClone());
            if (type.SchemaImport && !IsNamedDeclaration(type.Value))
            {
                AddImportedNamedTypes(type.Value, types);
            }
            else
            {
                types.Add(type.Value);
            }
        }
        var messages = new JsonObject();
        _messageNamespaces.Clear();
        _idlMessageNames.Clear();
        foreach (var (name, message) in result.Messages)
        {
            messages[name] = message.Value;
            _messageNamespaces.Add(name, message.MessageNamespace);
            if (message.IsIdlDeclaration) { _idlMessageNames.Add(name); }
        }
        _importedMainSchemas = new JsonArray();
        foreach (var schema in result.MainSchemas) { _importedMainSchemas.Add(schema.Value); }
        var protocol = new JsonObject
        {
            ["protocol"] = result.ProtocolName,
            ["types"] = types,
            ["messages"] = messages
        };
        if (result.Namespace.Length > 0) { protocol["namespace"] = result.Namespace; }
        foreach (var (name, value) in result.Properties)
        {
            if (name is not ("protocol" or "types" or "messages" or "namespace"))
            {
                protocol[name] = value?.DeepClone();
            }
        }

        return WriteJson(protocol);
    }

    internal JsonDocument? ReadImportedMainSchemas()
        => _importedMainSchemas is { Count: > 0 } schemas ? WriteJson(schemas) : null;

    internal JsonDocument? ReadValidationTypeSchemas()
        => _validationTypeSchemas is { Count: > 0 } schemas ? WriteJson(schemas) : null;

    internal void ValidateHiddenProtocols(AvroSyntax parent)
    {
        var result = _rootResult ?? throw new InvalidOperationException("The Avro IDL protocol has not been read.");
        if (result.HiddenProtocols.Count == 0) { return; }

        var visibleMessages = new HashSet<SourcedNode>();
        foreach (var (_, message) in result.Messages)
        {
            context.Work(path: "$/messages");
            visibleMessages.Add(message);
        }
        foreach (var hidden in result.HiddenProtocols)
        {
            var needsValidation = false;
            foreach (var (_, message) in hidden.Messages)
            {
                context.Work(path: "$/import/protocol");
                if (!visibleMessages.Contains(message)) { needsValidation = true; }
            }
            if (!needsValidation) { continue; }

            var scope = parent.CreateImportedProtocolScope();
            var documents = new List<JsonDocument>();
            try
            {
                for (var index = 0; index < hidden.Types.Count; index++)
                {
                    var type = hidden.Types[index];
                    var document = WriteJson(type.Value);
                    documents.Add(document);
                    scope.ReadImportedProtocolType(document.RootElement, index, type.IsIdlDeclaration);
                }
                foreach (var (name, message) in hidden.Messages)
                {
                    var document = WriteJson(message.Value);
                    documents.Add(document);
                    scope.ReadProtocolMessage(name, document.RootElement, message.MessageNamespace,
                        message.IsIdlDeclaration);
                }
                scope.ValidateDefaults();
                validateDeclarations?.Invoke(scope);
            }
            finally
            {
                foreach (var document in documents) { document.Dispose(); }
            }
        }
    }

    private async ValueTask<FileResult> ReadIdlAsync(ReadOnlyMemory<byte> bytes, Uri? uri, int importDepth)
    {
        if (importDepth > ApiOperationDocumentResolver.Capabilities.MaxReferenceDepth)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "limit.reference_depth",
                "The Avro IDL import-chain depth limit was exceeded.");
        }

        context.Bytes(bytes.Length, "$");
        string source;
        try
        {
            source = s_utf8.GetString(bytes.Span);
        }
        catch (DecoderFallbackException)
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "avroidl.utf8",
                "The Avro IDL document must contain valid UTF-8.");
            throw;
        }
        if (source.StartsWith('\uFEFF')) { source = source[1..]; }

        return await new Parser(this, source, uri, importDepth).ParseAsync().ConfigureAwait(false);
    }

    private async ValueTask ImportAsync(FileResult owner, Uri? ownerUri, int importDepth, string kind,
        string reference, string path)
    {
        context.Work(1L + 4L * reference.Length, path);
        var fragment = reference.IndexOf('#');
        var documentPart = fragment < 0 ? reference : reference[..fragment];
        if (reference.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            (documentPart.Length != 0 && !Uri.IsWellFormedUriString(documentPart, UriKind.RelativeOrAbsolute)) ||
            (fragment >= 0 && !Uri.IsWellFormedUriString("urn:avro-fragment#" + reference[(fragment + 1)..], UriKind.Absolute)))
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "dependency.uri",
                "The Avro IDL import is not a valid URI reference.");
        }

        if (!reference.StartsWith('/') && Uri.TryCreate(reference, UriKind.Absolute, out _) &&
            _activeDocuments.Contains(reference))
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.cycle",
                "The Avro IDL import graph contains a dependency cycle.");
        }

        Uri target;
        if (!reference.StartsWith('/') && Uri.TryCreate(reference, UriKind.Absolute, out var absolute))
        {
            target = absolute;
            if (DocumentUriReference.ReinterpretsIpv4Host(reference, target))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                    "The Avro IDL dependency host cannot be represented without changing its authored identity.");
            }
        }
        else if (ownerUri is { IsAbsoluteUri: true })
        {
            Uri? resolved = null;
            if (!DocumentUriReference.TryResolve(ownerUri, ".", out var baseUri) || baseUri is null ||
                !DocumentUriReference.TryResolve(baseUri, reference, out resolved) || resolved is null)
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "dependency.uri",
                    "The Avro IDL import cannot be resolved against its document URI.");
            }
            target = resolved;
            if (reference.StartsWith("//", StringComparison.Ordinal))
            {
                if (DocumentUriReference.ReinterpretsIpv4Host(reference, target))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                        "The Avro IDL dependency host cannot be represented without changing its authored identity.");
                }
            }
            else
            {
                context.Work(1L + 3L * ownerUri.OriginalString.Length, path);
                if (DocumentUriReference.ReinterpretsIpv4Host(ownerUri.OriginalString, ownerUri))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                        "The Avro IDL dependency host cannot be represented without changing its authored identity.");
                }
            }
        }
        else
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.base_uri",
                "A relative Avro IDL import requires an absolute document URI.");
            throw new InvalidOperationException();
        }

        if (!target.IsAbsoluteUri)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.base_uri",
                "The Avro IDL import did not resolve to an absolute document URI.");
        }
        var key = DocumentUriReference.Serialize(target);
        if (_activeDocuments.Contains(key))
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.cycle",
                "The Avro IDL import graph contains a dependency cycle.");
        }
        if (!_documents.TryGetValue(key, out var imported))
        {
            _activeDocuments.Add(key);
            try
            {
                var bytes = await context.ResolveAsync(key, path).ConfigureAwait(false);
                imported = kind switch
                {
                    "idl" => await ReadIdlAsync(bytes, target, importDepth + 1).ConfigureAwait(false),
                    "protocol" => ReadProtocolImport(bytes),
                    "schema" => ReadSchemaImport(bytes),
                    _ => throw new InvalidOperationException("Unknown Avro IDL import kind.")
                };
                _documents.Add(key, imported);
            }
            finally
            {
                _activeDocuments.Remove(key);
            }
        }
        else if (!string.Equals(imported.ImportKind, kind, StringComparison.Ordinal))
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "avroidl.import_kind",
                "The same Avro IDL document cannot be imported using different formats.");
        }

        if (!owner.ImportedDocuments.Add(key)) { return; }
        foreach (var type in imported.Types)
        {
            context.Work(path: path);
            owner.AddType(type);
        }
        foreach (var schema in imported.MainSchemas)
        {
            context.Work(path: path);
            owner.AddMainSchema(schema);
        }
        foreach (var protocol in imported.HiddenProtocols)
        {
            context.Work(path: path);
            owner.AddHiddenProtocol(protocol);
        }
        if (imported.IsProtocol)
        {
            if (owner.IsProtocol)
            {
                foreach (var (name, message) in imported.Messages)
                {
                    context.Work(path: path);
                    owner.AddMessage(name, message);
                }
            }
            else if (imported.ImportKind == "idl")
            {
                owner.AddHiddenProtocol(imported);
            }
        }
    }

    private FileResult ReadProtocolImport(ReadOnlyMemory<byte> bytes)
    {
        using var parsed = context.ReadJson(bytes);
        var root = parsed.RootElement;
        var protocolName = root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("protocol", out var protocol) && protocol.ValueKind == JsonValueKind.String
                ? protocol.GetString()
                : null;
        if (string.IsNullOrEmpty(protocolName))
        {
            ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "avro.protocol",
                "An imported Avro protocol must declare a non-empty protocol name.");
        }
        var syntax = new AvroSyntax("AvroProtocol/1.12.0", context);
        syntax.ReadProtocol(root);
        validateDeclarations?.Invoke(syntax);
        var result = new FileResult { IsProtocol = true, ProtocolName = protocolName!, ImportKind = "protocol" };
        result.Namespace = AvroSyntax.ProtocolNamespace(root);
        if (root.TryGetProperty("types", out var types))
        {
            if (types.ValueKind != JsonValueKind.Array)
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/types", "avro.types",
                    "An imported Avro protocol types member must be an array.");
            }
            var index = 0;
            foreach (var type in types.EnumerateArray())
            {
                var path = "$/types/" + (index++).ToString(CultureInfo.InvariantCulture);
                ValidationContext.Require(type.ValueKind == JsonValueKind.Object &&
                    type.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    kind.GetString() is "record" or "error" or "enum" or "fixed", path, "avro.type_declaration",
                    "An imported protocol type must declare a record, error, enum, or fixed type.");
                result.AddType(NormalizeNamespace(ReadImportedNode(type, path), result.Namespace));
            }
        }
        if (root.TryGetProperty("messages", out var messages))
        {
            if (messages.ValueKind != JsonValueKind.Object)
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/messages", "avro.messages",
                    "An imported Avro protocol messages member must be an object.");
            }
            foreach (var message in messages.EnumerateObject())
            {
                var path = SchemaJson.Path("$/messages", message.Name);
                result.AddMessage(message.Name, QualifyMessage(ReadImportedNode(message.Value, path), result.Namespace),
                    result.Namespace);
            }
        }
        return result;
    }

    private FileResult ReadSchemaImport(ReadOnlyMemory<byte> bytes)
    {
        using var parsed = context.ReadJson(bytes);
        var result = new FileResult { ImportKind = "schema" };
        result.AddType(NormalizeNamespace(ReadImportedNode(parsed.RootElement, "$/import/schema"), ""),
            schemaImport: true);
        return result;
    }

    private JsonNode? ReadImportedNode(JsonElement value, string path)
    {
        var raw = value.GetRawText();
        context.Work(Encoding.UTF8.GetByteCount(raw), path);
        return JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { MaxDepth = context.Options.MaxDepth });
    }

    private void AddImportedNamedTypes(JsonNode? schema, JsonArray types)
    {
        context.Work(path: "$/import/schema");
        if (IsNamedDeclaration(schema))
        {
            types.Add(schema!.DeepClone());
        }
        else if (schema is JsonArray branches)
        {
            foreach (var branch in branches) { AddImportedNamedTypes(branch, types); }
        }
        else if (schema is JsonObject obj)
        {
            switch (GetString(obj["type"]))
            {
                case "array":
                    AddImportedNamedTypes(obj["items"], types);
                    break;
                case "map":
                    AddImportedNamedTypes(obj["values"], types);
                    break;
            }
        }
    }

    private static bool IsNamedDeclaration(JsonNode? schema)
        => schema is JsonObject obj &&
            GetString(obj["type"]) is "record" or "error" or "enum" or "fixed";

    private JsonDocument WriteJson(JsonNode? value)
    {
        CheckTransformedDepth(value, 1);
        try
        {
            using var output = new BoundedStream(context.Options.MaxDocumentBytes);
            using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions
            {
                MaxDepth = context.Options.MaxDepth
            }))
            {
                if (value is null) { writer.WriteNullValue(); }
                else { value.WriteTo(writer); }
                writer.Flush();
            }
            return context.ReadTransformedJson(output.GetBuffer().AsMemory(0, checked((int)output.Length)));
        }
        catch (JsonException exception)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.depth",
                $"The generated Avro representation exceeds the nesting limit: {exception.Message}");
            throw;
        }
    }

    private void CheckTransformedDepth(JsonNode? node, int depth)
    {
        context.Work(path: "$");
        if (depth > context.Options.MaxDepth)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.depth",
                "The generated Avro representation exceeds the nesting limit.");
        }
        if (node is JsonObject obj)
        {
            foreach (var (_, value) in obj) { CheckTransformedDepth(value, depth + 1); }
        }
        else if (node is JsonArray array)
        {
            foreach (var value in array) { CheckTransformedDepth(value, depth + 1); }
        }
    }

    private long CountFieldTypeNodes(JsonNode? type)
    {
        long count = 0;
        Count(type);
        return count;

        void Count(JsonNode? node)
        {
            context.Work(path: "$/types");
            if (++count > context.Options.MaxNodes)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/types", "limit.nodes",
                    "The generated Avro field types exceed the parsed node limit.");
            }
            if (node is JsonObject obj)
            {
                foreach (var (_, value) in obj) { Count(value); }
            }
            else if (node is JsonArray array)
            {
                foreach (var value in array) { Count(value); }
            }
        }
    }

    private void ReserveFieldTypeClone(long count)
    {
        if (count > context.Options.MaxNodes - _expandedFieldTypeNodes)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/types", "limit.nodes",
                "The generated Avro field types exceed the parsed node limit.");
        }
        context.Work(count, "$/types");
        _expandedFieldTypeNodes += count;
    }

    private JsonNode? QualifyMessage(JsonNode? message, string ns)
    {
        context.Work(path: "$/import/protocol");
        if (message is not JsonObject obj) { return message; }
        if (obj["request"] is JsonArray request)
        {
            foreach (var field in request)
            {
                context.Work(path: "$/import/protocol");
                if (field is JsonObject fieldObject)
                {
                    QualifySchemaProperty(fieldObject, "type", ns);
                }
            }
        }
        QualifySchemaProperty(obj, "response", ns);
        if (obj["errors"] is JsonArray errors)
        {
            for (var index = 0; index < errors.Count; index++)
            {
                context.Work(path: "$/import/protocol");
                if (errors[index] is JsonValue value && value.TryGetValue<string>(out var name))
                {
                    errors[index] = QualifyName(name, ns);
                }
            }
        }
        return obj;
    }

    private JsonNode? QualifySchema(JsonNode? schema, string ns)
    {
        context.Work(path: "$/import/protocol");
        if (schema is JsonValue value && value.TryGetValue<string>(out var name))
        {
            return JsonValue.Create(QualifyName(name, ns));
        }
        if (schema is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                var original = array[index];
                var qualified = QualifySchema(original, ns);
                if (!ReferenceEquals(original, qualified)) { array[index] = qualified; }
            }
        }
        else if (schema is JsonObject obj)
        {
            if (GetString(obj["type"]) is { } type)
            {
                if (type is "record" or "error" or "enum" or "fixed")
                {
                    if (!obj.ContainsKey("namespace")) { obj["namespace"] = ns; }
                    var typeNs = SchemaNamespace(obj, ns);
                    QualifySchemaMembers(obj, typeNs);
                }
                else if (type == "array")
                {
                    QualifySchemaProperty(obj, "items", ns);
                }
                else if (type == "map")
                {
                    QualifySchemaProperty(obj, "values", ns);
                }
                else
                {
                    obj["type"] = QualifyName(type, ns);
                }
            }
            else if (obj["type"] is JsonObject)
            {
                QualifySchemaProperty(obj, "type", ns);
            }
        }
        return schema;
    }

    private void QualifySchemaProperty(JsonObject parent, string property, string ns)
    {
        if (parent[property] is not { } schema) { return; }
        var qualified = QualifySchema(schema, ns);
        if (!ReferenceEquals(schema, qualified)) { parent[property] = qualified; }
    }

    private static string? GetString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string SchemaNamespace(JsonObject schema, string inheritedNamespace)
    {
        var name = GetString(schema["name"]);
        if (name is not null)
        {
            var separator = name.LastIndexOf('.');
            if (separator >= 0) { return name[..separator]; }
        }
        return GetString(schema["namespace"]) ?? inheritedNamespace;
    }

    private void QualifySchemaMembers(JsonObject schema, string ns)
    {
        if (schema["fields"] is not JsonArray fields) { return; }
        foreach (var field in fields)
        {
            context.Work(path: "$/import/protocol");
            if (field is JsonObject item)
            {
                QualifySchemaProperty(item, "type", ns);
            }
        }
    }

    private JsonNode? NormalizeNamespace(JsonNode? schema, string ns)
    {
        context.Work(path: "$/import");
        if (schema is JsonObject obj)
        {
            var type = GetString(obj["type"]);
            if (type is ("record" or "error" or "enum" or "fixed") && obj["name"] is not null &&
                !obj.ContainsKey("namespace"))
            {
                obj["namespace"] = ns;
            }
            var localNamespace = SchemaNamespace(obj, ns);
            if (type is "record" or "error" &&
                obj["fields"] is JsonArray fields)
            {
                foreach (var field in fields)
                {
                    context.Work(path: "$/import");
                    if (field is JsonObject fieldObject && fieldObject["type"] is { } fieldType)
                    {
                        NormalizeNamespace(fieldType, localNamespace);
                    }
                }
            }
            else if (type == "array" && obj["items"] is { } items)
            {
                NormalizeNamespace(items, ns);
            }
            else if (type == "map" && obj["values"] is { } values)
            {
                NormalizeNamespace(values, ns);
            }
            else if (type is null && obj["type"] is JsonObject nestedType)
            {
                NormalizeNamespace(nestedType, ns);
            }
        }
        else if (schema is JsonArray array)
        {
            foreach (var branch in array)
            {
                NormalizeNamespace(branch, ns);
            }
        }
        return schema;
    }

    private static string QualifyName(string name, string ns)
        => AvroSyntax.Primitive(name) || name.Contains('.') || ns.Length == 0 ? name : ns + "." + name;

    private sealed class SourcedNode(
        JsonNode? value, bool schemaImport = false, string messageNamespace = "", bool isIdlDeclaration = false)
    {
        internal JsonNode? Value { get; } = value;
        internal bool SchemaImport { get; } = schemaImport;
        internal string MessageNamespace { get; } = messageNamespace;
        internal bool IsIdlDeclaration { get; } = isIdlDeclaration;
    }

    private sealed class FileResult
    {
        private readonly HashSet<SourcedNode> _typeSources = [];
        private readonly HashSet<SourcedNode> _mainSchemaSources = [];
        private readonly HashSet<SourcedNode> _messageSources = [];
        private readonly HashSet<FileResult> _hiddenProtocolSources = [];

        internal bool IsProtocol { get; set; }
        internal string? ProtocolName { get; set; }
        internal string Namespace { get; set; } = "";
        internal List<SourcedNode> Types { get; } = [];
        internal List<SourcedNode> MainSchemas { get; } = [];
        internal List<(string Name, SourcedNode Message)> Messages { get; } = [];
        internal List<FileResult> HiddenProtocols { get; } = [];
        internal JsonObject Properties { get; } = [];
        internal HashSet<string> ImportedDocuments { get; } = new(StringComparer.Ordinal);
        internal string? ImportKind { get; set; }

        internal void AddType(JsonNode? value, bool schemaImport = false, bool isIdlDeclaration = false)
            => AddType(new SourcedNode(value, schemaImport, isIdlDeclaration: isIdlDeclaration));
        internal void AddType(SourcedNode value)
        {
            if (_typeSources.Add(value)) { Types.Add(value); }
        }

        internal void AddMainSchema(JsonNode? value) => AddMainSchema(new SourcedNode(value));
        internal void AddMainSchema(SourcedNode value)
        {
            if (_mainSchemaSources.Add(value)) { MainSchemas.Add(value); }
        }

        internal void AddMessage(string name, JsonNode? value, string ns, bool isIdlDeclaration = false)
            => AddMessage(name, new SourcedNode(value, messageNamespace: ns, isIdlDeclaration: isIdlDeclaration));
        internal void AddMessage(string name, SourcedNode value)
        {
            if (_messageSources.Add(value)) { Messages.Add((name, value)); }
        }

        internal void AddHiddenProtocol(FileResult value)
        {
            if (_hiddenProtocolSources.Add(value)) { HiddenProtocols.Add(value); }
        }

        internal void ValidateMessages(ValidationContext context)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, _) in Messages)
            {
                context.Work(name.Length + 1L, "$/messages");
                ValidationContext.Require(names.Add(name), "$/messages", "avro.duplicate_message",
                    "Imported and local protocol messages must have unique names.");
            }
        }
    }

    private sealed class Parser
    {
        private readonly AvroIdlSyntax _owner;
        private readonly ValidationContext _context;
        private readonly Lexer _lexer;
        private readonly Uri? _uri;
        private readonly int _importDepth;
        private Token _current;
        private string? _leadingDocumentation;
        private FileResult _result = new();
        private string _defaultNamespace = "";
        private bool _hasRootSchema;

        internal Parser(AvroIdlSyntax owner, string source, Uri? uri, int importDepth)
        {
            _owner = owner;
            _context = owner.Context;
            _lexer = new Lexer(source, _context);
            _uri = uri;
            _importDepth = importDepth;
            _current = _lexer.Next();
            CollectLeadingDocumentation();
        }

        internal async ValueTask<FileResult> ParseAsync()
        {
            _result.ImportKind = "idl";
            var schemaFile = false;
            var canDeclareNamespace = true;
            var canDeclareMainSchema = true;
            while (_current.Kind != TokenKind.End)
            {
                var documentation = ReadDocumentation();
                if (_current.Kind == TokenKind.End) { break; }
                var annotations = ReadAnnotations();
                documentation ??= ReadDocumentation();
                if (Keyword("namespace"))
                {
                    RequireNoAnnotations(annotations);
                    ValidationContext.Require(_defaultNamespace.Length == 0, "$", "avroidl.namespace",
                        "An Avro IDL document cannot declare its default namespace more than once.");
                    if (!canDeclareNamespace) { Syntax("A namespace declaration must come first."); }
                    schemaFile = true;
                    canDeclareNamespace = false;
                    Advance();
                    _defaultNamespace = ReadQualifiedName();
                    Expect(";");
                    continue;
                }
                if (Keyword("protocol"))
                {
                    if (schemaFile) { Syntax("A protocol cannot follow schema-only declarations."); }
                    ParseProtocolHeader(documentation, annotations);
                    await ParseProtocolBodyAsync().ConfigureAwait(false);
                    break;
                }
                if (Keyword("schema"))
                {
                    RequireNoAnnotations(annotations);
                    ValidationContext.Require(!_hasRootSchema, "$", "avroidl.schema",
                        "An Avro IDL document cannot declare more than one main schema.");
                    if (!canDeclareMainSchema) { Syntax("A main schema must precede imports and named schemas."); }
                    _hasRootSchema = true;
                    schemaFile = true;
                    canDeclareNamespace = false;
                    canDeclareMainSchema = false;
                    Advance();
                    var schema = ParseType(allowVoid: false, _defaultNamespace, out var nullable);
                    _result.AddMainSchema(nullable
                        ? new JsonArray(JsonValue.Create("null"), schema)
                        : schema);
                    Expect(";");
                    continue;
                }
                if (Keyword("import"))
                {
                    RequireNoAnnotations(annotations);
                    schemaFile = true;
                    canDeclareNamespace = false;
                    canDeclareMainSchema = false;
                    await ParseImportAsync().ConfigureAwait(false);
                    continue;
                }
                if (IsTypeDeclaration(_current))
                {
                    schemaFile = true;
                    canDeclareNamespace = false;
                    canDeclareMainSchema = false;
                    _result.AddType(ParseNamedSchema(documentation, annotations, _defaultNamespace),
                        isIdlDeclaration: true);
                    continue;
                }
                Syntax("Expected a protocol, schema declaration, import, or named schema.");
            }
            if (_result.IsProtocol) { ReadDocumentation(); }
            if (_current.Kind != TokenKind.End)
            {
                Syntax("Unexpected content after the Avro IDL protocol.");
            }
            if (_result.IsProtocol) { _result.ValidateMessages(_context); }
            return _result;
        }

        private void ParseProtocolHeader(string? documentation, List<Annotation> annotations)
        {
            Advance();
            var name = ReadQualifiedName();
            var protocolNamespace = NamespaceAnnotation(annotations) ?? _defaultNamespace;
            ValidationContext.Require(AvroSyntax.FullName(name), "$/protocol", "avro.protocol",
                "An Avro protocol name must be a valid fullname.");
            var nameSeparator = name.LastIndexOf('.');
            ValidationContext.Require(nameSeparator >= 0 || protocolNamespace.Length == 0 ||
                protocolNamespace.Split('.').All(SchemaJson.Identifier), "$/namespace", "avroidl.namespace",
                "The protocol namespace must be a dot-separated sequence of identifiers.");
            if (nameSeparator >= 0) { protocolNamespace = name[..nameSeparator]; }
            _result.IsProtocol = true;
            _result.ProtocolName = name;
            _result.Namespace = protocolNamespace;
            if (documentation is not null) { _result.Properties["doc"] = documentation; }
            ApplyProperties(_result.Properties, annotations, AnnotationScope.Protocol);
            if (_result.Properties.TryGetPropertyValue("doc", out var protocolDocumentation))
            {
                ValidationContext.Require(GetString(protocolDocumentation) is not null,
                    "$/doc", "schema.string", "A string is required.");
            }
            if (protocolNamespace.Length > 0) { _result.Namespace = protocolNamespace; }
            Expect("{");
        }

        private async ValueTask ParseProtocolBodyAsync()
        {
            while (!Symbol("}") && _current.Kind != TokenKind.End)
            {
                var documentation = ReadDocumentation();
                if (Symbol("}")) { break; }
                var annotations = ReadAnnotations();
                documentation ??= ReadDocumentation();
                if (IsProtocolImportDeclaration())
                {
                    RequireNoAnnotations(annotations);
                    await ParseImportAsync().ConfigureAwait(false);
                }
                else if (IsProtocolTypeDeclaration())
                {
                    _result.AddType(ParseNamedSchema(documentation, annotations, _result.Namespace),
                        isIdlDeclaration: true);
                }
                else
                {
                    ParseMessage(documentation, annotations);
                }
            }
            Expect("}");
        }

        private async ValueTask ParseImportAsync()
        {
            ExpectKeyword("import");
            if (_current.Kind != TokenKind.Identifier) { Syntax("Expected an Avro IDL import kind."); }
            var kind = _current.Value;
            ValidationContext.Require(!_current.Escaped && kind is ("idl" or "protocol" or "schema"),
                "$/import", "avroidl.import_kind", "An Avro IDL import must use an unescaped idl, protocol, or schema keyword.");
            Advance();
            if (_current.Kind != TokenKind.String)
            {
                Syntax("An Avro IDL import requires a quoted URI reference.");
            }
            var reference = _current.Value;
            Advance();
            Expect(";");
            await _owner.ImportAsync(_result, _uri, _importDepth, kind, reference, "$/import")
                .ConfigureAwait(false);
        }

        private JsonObject ParseNamedSchema(string? documentation, List<Annotation> annotations, string inheritedNamespace)
        {
            var kind = _current.Value;
            Advance();
            var name = ReadQualifiedName();
            var ns = NamespaceAnnotation(annotations) ?? inheritedNamespace;
            var nameSeparator = name.LastIndexOf('.');
            var typeNamespace = nameSeparator >= 0 ? name[..nameSeparator] : ns;
            ValidationContext.Require(nameSeparator >= 0 || ns.Length == 0 ||
                ns.Split('.').All(SchemaJson.Identifier), "$/namespace",
                "avroidl.namespace", "A schema namespace must be a dot-separated sequence of identifiers.");
            var schema = new JsonObject
            {
                ["type"] = kind,
                ["name"] = name,
                ["namespace"] = ns
            };
            if (documentation is not null) { schema["doc"] = documentation; }
            var scope = kind switch
            {
                "record" or "error" => AnnotationScope.Record,
                "enum" => AnnotationScope.Enum,
                _ => AnnotationScope.Fixed
            };
            ApplyProperties(schema, annotations, scope);
            if (kind is "record" or "error")
            {
                Expect("{");
                var fields = new JsonArray();
                while (!Symbol("}") && _current.Kind != TokenKind.End)
                {
                    var fieldDocumentation = ReadDocumentation();
                    if (Symbol("}")) { break; }
                    ParseFieldDeclaration(typeNamespace, fields, fieldDocumentation);
                }
                Expect("}");
                schema["fields"] = fields;
            }
            else if (kind == "enum")
            {
                Expect("{");
                var symbols = new JsonArray();
                if (!Symbol("}"))
                {
                    while (true)
                    {
                        ReadDocumentation();
                        var symbolAnnotations = ReadAnnotations();
                        ReadDocumentation();
                        if (Symbol("}") && symbolAnnotations.Count == 0) { break; }
                        var symbol = ReadIdentifier();
                        if (symbolAnnotations.Count > 0)
                        {
                            ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "avroidl.enum_symbol_annotation",
                                "Enum symbol annotations cannot be represented in the generated Avro protocol.");
                        }
                        symbols.Add((JsonNode?)JsonValue.Create(symbol));
                        ReadDocumentation();
                        if (!Symbol(",")) { break; }
                        Advance();
                        ReadDocumentation();
                        if (Symbol("}")) { Syntax("Expected an enum symbol after ','."); }
                    }
                }
                Expect("}");
                schema["symbols"] = symbols;
                if (Symbol("="))
                {
                    Advance();
                    schema["default"] = ReadIdentifier();
                    Expect(";");
                }
            }
            else
            {
                Expect("(");
                var size = ReadInteger("$");
                Expect(")");
                schema["size"] = size;
                Expect(";");
            }
            return schema;
        }

        private void ParseFieldDeclaration(string ns, JsonArray fields, string? declarationDocumentation)
        {
            var type = ParseType(allowVoid: false, ns, out var nullable);
            long? typeNodes = null;
            while (true)
            {
                var documentation = ReadDocumentation() ?? declarationDocumentation;
                var annotations = ReadAnnotations();
                var name = ReadIdentifier();
                JsonNode? defaultValue = null;
                var hasDefault = Symbol("=");
                if (hasDefault)
                {
                    Advance();
                    defaultValue = ParseJsonValue(1);
                }
                typeNodes ??= _owner.CountFieldTypeNodes(type);
                _owner.ReserveFieldTypeClone(typeNodes.Value);
                var fieldType = type?.DeepClone();
                if (nullable)
                {
                    fieldType = hasDefault && defaultValue is not null &&
                        defaultValue.GetValueKind() != JsonValueKind.Null
                        ? new JsonArray(fieldType, JsonValue.Create("null"))
                        : new JsonArray(JsonValue.Create("null"), fieldType);
                }
                var field = new JsonObject { ["name"] = name, ["type"] = fieldType };
                if (hasDefault) { field["default"] = defaultValue; }
                if (documentation is not null) { field["doc"] = documentation; }
                ApplyProperties(field, annotations, AnnotationScope.Field);
                fields.Add((JsonNode?)field);

                if (!Symbol(",")) { break; }
                Advance();
            }
            Expect(";");
        }

        private void ParseMessage(string? documentation, List<Annotation> annotations)
        {
            var response = ParseType(allowVoid: true, _result.Namespace, out var nullable);
            if (nullable) { response = new JsonArray(JsonValue.Create("null"), response); }
            var name = ReadIdentifier();
            Expect("(");
            var request = new JsonArray();
            if (!Symbol(")"))
            {
                while (true)
                {
                    request.Add((JsonNode?)ParseFieldWithoutTerminator(_result.Namespace));
                    if (!Symbol(",")) { break; }
                    Advance();
                }
            }
            Expect(")");
            var errors = new JsonArray();
            if (Keyword("throws"))
            {
                Advance();
                while (true)
                {
                    errors.Add((JsonNode?)ParseNamedTypeReference(_result.Namespace));
                    if (!Symbol(",")) { break; }
                    Advance();
                }
            }
            var oneWay = Keyword("oneway");
            if (oneWay) { Advance(); }
            Expect(";");

            var message = new JsonObject { ["request"] = request, ["response"] = response };
            if (errors.Count > 0) { message["errors"] = errors; }
            if (oneWay) { message["one-way"] = true; }
            if (documentation is not null) { message["doc"] = documentation; }
            ApplyProperties(message, annotations, AnnotationScope.Message);
            _result.AddMessage(name, message, _result.Namespace, isIdlDeclaration: true);
        }

        private JsonObject ParseFieldWithoutTerminator(string ns)
        {
            var documentation = ReadDocumentation();
            var type = ParseType(allowVoid: false, ns, out var nullable);
            documentation = ReadDocumentation() ?? documentation;
            var annotations = ReadAnnotations();
            var name = ReadIdentifier();
            JsonNode? defaultValue = null;
            var hasDefault = Symbol("=");
            if (hasDefault)
            {
                Advance();
                defaultValue = ParseJsonValue(1);
            }
            if (nullable)
            {
                type = hasDefault && defaultValue is not null && defaultValue.GetValueKind() != JsonValueKind.Null
                    ? new JsonArray(type, JsonValue.Create("null"))
                    : new JsonArray(JsonValue.Create("null"), type);
            }
            var field = new JsonObject { ["name"] = name, ["type"] = type };
            if (hasDefault) { field["default"] = defaultValue; }
            if (documentation is not null) { field["doc"] = documentation; }
            ApplyProperties(field, annotations, AnnotationScope.Field);
            return field;
        }

        private JsonNode? ParseType(bool allowVoid, string ns, out bool nullable, int depth = 1)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            if (depth > _context.Options.MaxDepth)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.depth",
                    "An Avro IDL type exceeds the nesting limit.");
            }
            var annotations = ReadAnnotations();
            JsonNode? schema;
            if (_current.Kind != TokenKind.Identifier) { Syntax("Expected an Avro type."); }
            RequireIdentifier();
            var token = _current;
            Advance();
            var qualifiedName = Symbol(".");
            var name = ReadQualifiedName(token.Value);
            var canBeNullable = true;
            if (qualifiedName)
            {
                ValidationContext.Require(annotations.Count == 0, "$", "avroidl.type_annotation",
                    "An Avro named type reference cannot have type annotations.");
                schema = JsonValue.Create(QualifyName(name, ns));
            }
            else if (!token.Escaped && token.Value is ("array" or "map") && Symbol("<"))
            {
                canBeNullable = false;
                Expect("<");
                var child = ParseNestedType(ns, depth + 1);
                Expect(">");
                schema = token.Value == "array"
                    ? new JsonObject { ["type"] = "array", ["items"] = child }
                    : new JsonObject { ["type"] = "map", ["values"] = child };
            }
            else if (!token.Escaped && token.Value == "union" && Symbol("{"))
            {
                canBeNullable = false;
                Expect("{");
                var branches = new JsonArray();
                while (true)
                {
                    branches.Add(ParseNestedType(ns, depth + 1));
                    if (!Symbol(",")) { break; }
                    Advance();
                }
                Expect("}");
                schema = branches;
            }
            else if (!token.Escaped && token.Value == "decimal" && Symbol("("))
            {
                Expect("(");
                var precision = ReadInteger("$");
                var scale = 0;
                if (Symbol(","))
                {
                    Advance();
                    scale = ReadInteger("$");
                }
                Expect(")");
                ValidationContext.Require(precision > 0 && scale <= precision, "$", "avroidl.decimal",
                    "An Avro IDL decimal requires positive precision and a scale no greater than the precision.");
                schema = new JsonObject
                {
                    ["type"] = "bytes",
                    ["logicalType"] = "decimal",
                    ["precision"] = precision,
                    ["scale"] = scale
                };
            }
            else if (!token.Escaped && token.Value is "date" or "time_ms" or "timestamp_ms" or
                "local_timestamp_ms" or "uuid")
            {
                schema = token.Value switch
                {
                    "date" => Logical("int", "date"),
                    "time_ms" => Logical("int", "time-millis"),
                    "timestamp_ms" => Logical("long", "timestamp-millis"),
                    "local_timestamp_ms" => Logical("long", "local-timestamp-millis"),
                    _ => Logical("string", "uuid")
                };
            }
            else if (!token.Escaped && token.Value == "void" && allowVoid && !Symbol("?"))
            {
                canBeNullable = false;
                schema = JsonValue.Create("null");
            }
            else if (!token.Escaped && AvroSyntax.Primitive(token.Value))
            {
                schema = JsonValue.Create(token.Value);
            }
            else
            {
                ValidationContext.Require(annotations.Count == 0, "$", "avroidl.type_annotation",
                    "An Avro named type reference cannot have type annotations.");
                schema = JsonValue.Create(QualifyName(name, ns));
            }

            nullable = Symbol("?");
            if (nullable)
            {
                if (!canBeNullable)
                {
                    Syntax("Nullable shorthand requires a primitive or named type.");
                }
                Advance();
            }
            return ApplyTypeProperties(schema, annotations);
        }

        private JsonNode? ParseNestedType(string ns, int depth)
        {
            var type = ParseType(allowVoid: false, ns, out var nullable, depth);
            return nullable ? new JsonArray(JsonValue.Create("null"), type) : type;
        }

        private JsonNode? ParseJsonValue(int depth)
        {
            _context.Work(path: "$");
            if (depth > _context.Options.MaxDepth)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.depth",
                    "An Avro IDL default or annotation exceeds the nesting limit.");
            }
            if (_current.Kind == TokenKind.String)
            {
                var result = JsonValue.Create(_current.Value);
                Advance();
                return result;
            }
            if (_current.Kind == TokenKind.Number)
            {
                var number = _current.Value;
                Advance();
                return JsonNode.Parse(number);
            }
            if (_current.Kind == TokenKind.Identifier && !_current.Escaped &&
                (_current.Value is "NaN" or "Infinity") && !_lexer.HasImmediateIdentifierContinuation())
            {
                NonFiniteNumber();
            }
            if (Symbol("+") || Symbol("-"))
            {
                if (!_lexer.HasImmediateNonFinite()) { Syntax("Expected a numeric literal after the sign."); }
                Advance();
                if (_current.Kind == TokenKind.Identifier && !_current.Escaped &&
                    _current.Value is "NaN" or "Infinity")
                {
                    NonFiniteNumber();
                }
                Syntax("Expected a numeric literal after the sign.");
            }
            if (_current.Kind == TokenKind.Identifier && !_current.Escaped &&
                _current.Value is "true" or "false" or "null")
            {
                var literal = _current.Value;
                Advance();
                return literal switch
                {
                    "true" => JsonValue.Create(true),
                    "false" => JsonValue.Create(false),
                    _ => null
                };
            }
            if (Symbol("["))
            {
                Advance();
                var array = new JsonArray();
                if (!Symbol("]"))
                {
                    while (true)
                    {
                        array.Add(ParseJsonValue(depth + 1));
                        if (!Symbol(",")) { break; }
                        Advance();
                    }
                }
                Expect("]");
                return array;
            }
            if (Symbol("{"))
            {
                Advance();
                var obj = new JsonObject();
                if (!Symbol("}"))
                {
                    while (true)
                    {
                        if (_current.Kind != TokenKind.String) { Syntax("JSON object keys in defaults must be quoted strings."); }
                        var key = _current.Value;
                        Advance();
                        Expect(":");
                        ValidationContext.Require(!obj.ContainsKey(key), "$", "json.duplicate_property",
                            "An Avro IDL JSON expression cannot repeat an object member.");
                        obj[key] = ParseJsonValue(depth + 1);
                        if (!Symbol(",")) { break; }
                        Advance();
                    }
                }
                Expect("}");
                return obj;
            }
            Syntax("Expected a JSON expression for an Avro IDL default or annotation.");
            throw new InvalidOperationException();
        }

        private List<Annotation> ReadAnnotations()
        {
            var annotations = new List<Annotation>();
            while (Symbol("@"))
            {
                Advance();
                var name = new StringBuilder(ReadIdentifier());
                while (Symbol(".") || Symbol("-"))
                {
                    AppendJoinedIdentifier(name);
                }
                Expect("(");
                var value = ParseJsonValue(1);
                Expect(")");
                annotations.Add(new(name.ToString(), value));
            }
            return annotations;
        }

        private string? ReadDocumentation()
        {
            var documentation = _leadingDocumentation;
            _leadingDocumentation = null;
            return documentation;
        }

        private void ApplyProperties(JsonObject target, IEnumerable<Annotation> annotations, AnnotationScope scope)
        {
            string? firstName = null;
            HashSet<string>? names = null;
            foreach (var annotation in annotations)
            {
                _context.Work(annotation.Name.Length + 1L, "$");
                if (annotation.Name == "namespace" &&
                    scope is AnnotationScope.Protocol or AnnotationScope.Record or AnnotationScope.Enum or AnnotationScope.Fixed)
                {
                    continue;
                }
                if (annotation.Name == "aliases" &&
                    scope is AnnotationScope.Record or AnnotationScope.Enum or AnnotationScope.Fixed or AnnotationScope.Field)
                {
                    ValidateAliases(annotation.Value);
                }
                if (annotation.Name == "order" && scope == AnnotationScope.Field)
                {
                    ValidateOrder(annotation.Value);
                }
                if (firstName is null)
                {
                    firstName = annotation.Name;
                }
                else if (!(names ??= new HashSet<string>(StringComparer.Ordinal) { firstName }).Add(annotation.Name))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "avroidl.duplicate_property",
                        "Repeated Avro IDL annotations on the same declaration are not supported.");
                }
                if (IsStructuralProperty(target, scope, annotation.Name))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "avroidl.reserved_property",
                        $"An Avro IDL annotation cannot be applied to the structural '{annotation.Name}' member.");
                }
                if (target.TryGetPropertyValue(annotation.Name, out var existing))
                {
                    if (scope == AnnotationScope.Type &&
                        annotation.Name is ("logicalType" or "precision" or "scale") &&
                        SameIntrinsicProperty(existing, annotation.Value))
                    {
                        continue;
                    }
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "avroidl.annotation_conflict",
                        $"The Avro IDL annotation '{annotation.Name}' conflicts with another declaration.");
                }
                target[annotation.Name] = annotation.Value?.DeepClone();
            }
        }

        private JsonNode? ApplyTypeProperties(JsonNode? schema, IEnumerable<Annotation> annotations)
        {
            var items = annotations.ToArray();
            if (items.Length == 0) { return schema; }
            if (schema is JsonArray)
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "avroidl.union_annotation",
                    "Avro IDL annotations on union types cannot be represented in Avro Protocol JSON.");
            }
            var obj = schema as JsonObject;
            if (obj is null)
            {
                obj = new JsonObject { ["type"] = schema?.DeepClone() };
                schema = obj;
            }
            ApplyProperties(obj, items, AnnotationScope.Type);
            return schema;
        }

        private string? NamespaceAnnotation(IEnumerable<Annotation> annotations)
        {
            string? result = null;
            var found = false;
            foreach (var annotation in annotations)
            {
                _context.Work(path: "$/namespace");
                if (annotation.Name != "namespace") { continue; }
                string? text = null;
                if (annotation.Value is not JsonValue value || !value.TryGetValue<string>(out text))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/namespace", "avroidl.namespace",
                        "The namespace annotation must contain one string value.");
                }
                if (found)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$/namespace", "avroidl.duplicate_property",
                        "Repeated Avro IDL namespace annotations are not supported.");
                }
                result = text;
                found = true;
            }
            return result;
        }

        private void ValidateAliases(JsonNode? value)
        {
            var aliases = value as JsonArray;
            ValidationContext.Require(aliases is not null, "$/aliases", "avroidl.aliases",
                "The aliases annotation must contain an array of strings.");
            foreach (var alias in aliases!)
            {
                _context.Work(path: "$/aliases");
                if (alias is not JsonValue item || !item.TryGetValue<string>(out _))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/aliases", "avroidl.aliases",
                        "The aliases annotation must contain an array of strings.");
                }
            }
        }

        private static void ValidateOrder(JsonNode? value)
        {
            if (value is not JsonValue item || !item.TryGetValue<string>(out var order) ||
                order is not ("ascending" or "descending" or "ignore"))
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/order", "avroidl.order",
                    "The order annotation must be 'ascending', 'descending', or 'ignore'.");
            }
        }

        private bool SameIntrinsicProperty(JsonNode? existing, JsonNode? annotation)
        {
            if (existing is not JsonValue left || annotation is not JsonValue right) { return false; }
            if (left.TryGetValue<string>(out var leftText)) { _context.Work(leftText.Length + 1L, "$"); }
            if (right.TryGetValue<string>(out var rightText)) { _context.Work(rightText.Length + 1L, "$"); }
            if (left.TryGetValue<int>(out var integer))
            {
                return right.TryGetValue<JsonElement>(out var element) &&
                    element.ValueKind == JsonValueKind.Number &&
                    element.TryGetInt32(out var annotatedInteger) && integer == annotatedInteger;
            }
            return JsonNode.DeepEquals(left, right);
        }

        private static bool IsStructuralProperty(JsonObject target, AnnotationScope scope, string name)
            => scope switch
            {
                AnnotationScope.Protocol => name is "protocol" or "types" or "messages",
                AnnotationScope.Record => name is "type" or "name" or "fields",
                AnnotationScope.Enum => name is "type" or "name" or "symbols" or "default",
                AnnotationScope.Fixed => name is "type" or "name" or "size",
                AnnotationScope.Field => name is "name" or "type" or "default",
                AnnotationScope.Message => name is "request" or "response" or "errors" or "one-way",
                AnnotationScope.Type => name == "type" ||
                    name == "items" && GetString(target["type"]) == "array" ||
                    name == "values" && GetString(target["type"]) == "map",
                _ => false
            };

        private static void RequireNoAnnotations(List<Annotation> annotations)
        {
            if (annotations.Count > 0) { Syntax("This declaration cannot have annotations."); }
        }

        private string ParseNamedTypeReference(string ns)
        {
            if (_current.Kind != TokenKind.Identifier) { Syntax("Expected a named Avro type."); }
            return QualifyName(ReadQualifiedName(), ns);
        }

        private string ReadQualifiedName() => ReadQualifiedName(ReadIdentifier());

        private string ReadQualifiedName(string first)
        {
            if (!Symbol(".")) { return first; }
            var result = new StringBuilder(first);
            while (Symbol("."))
            {
                AppendJoinedIdentifier(result);
            }
            return result.ToString();
        }

        private void AppendJoinedIdentifier(StringBuilder result)
        {
            if (_current.HasLeadingTrivia) { Syntax("An identifier cannot contain whitespace or comments."); }
            var separator = _current.Value;
            Advance();
            if (_current.HasLeadingTrivia) { Syntax("An identifier cannot contain whitespace or comments."); }
            result.Append(separator).Append(ReadIdentifier(joinedPart: true));
        }

        private int ReadInteger(string path)
        {
            var value = 0;
            if (_current.Kind != TokenKind.Number || !_current.IsInteger ||
                !int.TryParse(_current.Value, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            {
                Syntax("Expected a nonnegative 32-bit integer.");
            }
            _context.Work(_current.Value.Length + 1L, path);
            Advance();
            return value;
        }

        private string ReadIdentifier(bool joinedPart = false)
        {
            RequireIdentifier(joinedPart);
            var value = _current.Value;
            Advance();
            return value;
        }

        private void RequireIdentifier(bool joinedPart = false)
        {
            if (_current.Kind != TokenKind.Identifier) { Syntax("Expected an Avro IDL identifier."); }
            if (!joinedPart && !_current.Escaped && (_current.Value is "NaN" or "Infinity") &&
                !_lexer.HasImmediateIdentifierContinuation())
            {
                Syntax("A non-finite numeric literal cannot be used as an unescaped identifier.");
            }
        }

        private static bool IsTypeDeclaration(Token token)
            => token.Kind == TokenKind.Identifier && !token.Escaped &&
                token.Value is "record" or "error" or "enum" or "fixed";

        private bool IsProtocolTypeDeclaration()
            => IsTypeDeclaration(_current) && !IsProtocolMessageBeginningWithKeyword();

        private bool IsProtocolImportDeclaration()
            => Keyword("import") && !IsProtocolMessageBeginningWithKeyword();

        private bool IsProtocolMessageBeginningWithKeyword()
            => _lexer.HasImmediateIdentifierContinuation() || _lexer.StartsMessageAfterTypeKeyword(_current.Value);

        private static JsonObject Logical(string type, string logicalType)
            => new() { ["type"] = type, ["logicalType"] = logicalType };

        private bool Keyword(string value)
            => _current.Kind == TokenKind.Identifier && !_current.Escaped && _current.Value == value;

        private bool Symbol(string value) => _current.Kind == TokenKind.Symbol && _current.Value == value;

        private void ExpectKeyword(string value)
        {
            if (!Keyword(value)) { Syntax($"Expected '{value}'."); }
            Advance();
        }

        private void Expect(string value)
        {
            if (!Symbol(value)) { Syntax($"Expected '{value}'."); }
            Advance();
        }

        private void Advance()
        {
            MoveNext();
            CollectLeadingDocumentation();
        }

        private void CollectLeadingDocumentation()
        {
            _leadingDocumentation = null;
            if (_current.Kind != TokenKind.Documentation) { return; }
            var docs = new List<string>();
            do
            {
                docs.Add(_current.Value);
                MoveNext();
            }
            while (_current.Kind == TokenKind.Documentation);
            _leadingDocumentation = string.Join("\n", docs);
            _current = _current with { HasLeadingTrivia = true };
        }

        private void MoveNext()
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            _context.Work(path: "$");
            _current = _lexer.Next();
        }

        private static void Syntax(string detail)
            => ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "avroidl.syntax", detail);

        private enum AnnotationScope { Protocol, Record, Enum, Fixed, Field, Message, Type }

        private sealed record Annotation(string Name, JsonNode? Value);
    }

    private enum TokenKind { Identifier, String, Number, Symbol, Documentation, End }

    private sealed record Token(
        TokenKind Kind, string Value, bool Escaped = false, bool IsInteger = false, bool HasLeadingTrivia = false);

    private sealed class Lexer
    {
        private readonly string _source;
        private readonly ValidationContext _context;
        private int _position;

        internal Lexer(string source, ValidationContext context)
        {
            _source = source;
            _context = context;
        }

        internal Token Next()
        {
            var beforeTrivia = _position;
            var doc = SkipTrivia();
            var hasLeadingTrivia = _position != beforeTrivia;
            if (doc is not null) { return new(TokenKind.Documentation, doc, HasLeadingTrivia: hasLeadingTrivia); }
            if (_position >= _source.Length) { return new(TokenKind.End, "", HasLeadingTrivia: hasLeadingTrivia); }
            var current = _source[_position];
            // IDL treats SUB as an end-of-file marker outside strings and comments.
            if (current == '\u001a')
            {
                _position = _source.Length;
                return new(TokenKind.End, "", HasLeadingTrivia: hasLeadingTrivia);
            }
            if (current == '"')
            {
                return ReadString(hasLeadingTrivia);
            }
            if (current == '`')
            {
                return ReadEscapedIdentifier(hasLeadingTrivia);
            }
            if (IsNumberStart())
            {
                return ReadNumber(hasLeadingTrivia);
            }
            if (Rune.TryGetRuneAt(_source, _position, out var character) &&
                AvroIdlIdentifier.IsStart(character))
            {
                var start = _position;
                var count = 0;
                do
                {
                    if ((count++ & 1023) == 0) { _context.CancellationToken.ThrowIfCancellationRequested(); }
                    _position += character.Utf16SequenceLength;
                }
                while (_position < _source.Length && Rune.TryGetRuneAt(_source, _position, out character) &&
                    AvroIdlIdentifier.IsContinue(character));
                _context.Work(_position - start + 1L);
                return new(TokenKind.Identifier, _source[start.._position], HasLeadingTrivia: hasLeadingTrivia);
            }
            if ("@{}()[]<>?,;=:.+-".Contains(current, StringComparison.Ordinal))
            {
                _position++;
                return new(TokenKind.Symbol, current.ToString(), HasLeadingTrivia: hasLeadingTrivia);
            }
            Syntax("An unsupported character occurs in the Avro IDL source.");
            throw new InvalidOperationException();
        }

        private string? SkipTrivia()
        {
            while (_position < _source.Length)
            {
                if (_source[_position] is ' ' or '\t' or '\r' or '\n' or '\f')
                {
                    _position++;
                    continue;
                }
                if (_source[_position] != '/' || _position + 1 >= _source.Length) { break; }
                if (_source[_position + 1] == '/')
                {
                    _position += 2;
                    while (_position < _source.Length && _source[_position] is not ('\r' or '\n')) { _position++; }
                    continue;
                }
                if (_source[_position + 1] == '*')
                {
                    if (_position + 3 < _source.Length && _source[_position + 2] == '*' &&
                        _source[_position + 3] == '/')
                    {
                        _position += 4;
                        continue;
                    }
                    var documentation = _position + 2 < _source.Length && _source[_position + 2] == '*';
                    var start = _position + (documentation ? 3 : 2);
                    var end = _source.IndexOf("*/", start, StringComparison.Ordinal);
                    if (end < 0) { Syntax("An Avro IDL block comment is not terminated."); }
                    _position = end + 2;
                    if (documentation) { return StripDocumentation(_source[start..end]); }
                    continue;
                }
                break;
            }
            return null;
        }

        private Token ReadString(bool hasLeadingTrivia)
        {
            _position++;
            var value = new StringBuilder();
            var pendingHighSurrogate = false;

            void Append(char character)
            {
                if (char.IsHighSurrogate(character))
                {
                    if (pendingHighSurrogate) { Syntax("An Avro IDL string literal contains an invalid Unicode escape."); }
                    pendingHighSurrogate = true;
                }
                else if (char.IsLowSurrogate(character))
                {
                    if (!pendingHighSurrogate) { Syntax("An Avro IDL string literal contains an invalid Unicode escape."); }
                    pendingHighSurrogate = false;
                }
                else if (pendingHighSurrogate)
                {
                    Syntax("An Avro IDL string literal contains an invalid Unicode escape.");
                }
                _context.Work();
                value.Append(character);
            }

            while (_position < _source.Length)
            {
                _context.Work();
                var current = _source[_position++];
                if (current == '"')
                {
                    if (pendingHighSurrogate) { Syntax("An Avro IDL string literal contains an invalid Unicode escape."); }
                    return new(TokenKind.String, value.ToString(), HasLeadingTrivia: hasLeadingTrivia);
                }
                if (current == '\\')
                {
                    if (_position == _source.Length) { Syntax("An Avro IDL string escape is not terminated."); }
                    _context.Work();
                    var escape = _source[_position++];
                    switch (escape)
                    {
                        case '\\':
                        case '"':
                        case '\'':
                            Append(escape);
                            break;
                        case 'n': Append('\n'); break;
                        case 'r': Append('\r'); break;
                        case 'b': Append('\b'); break;
                        case 'f': Append('\f'); break;
                        case 't': Append('\t'); break;
                        case 'u':
                            if (_source.Length - _position < 4)
                            {
                                Syntax("An Avro IDL Unicode escape requires four hexadecimal digits.");
                            }
                            _context.Work(4);
                            var scalar = 0;
                            for (var index = 0; index < 4; index++)
                            {
                                var digit = HexDigit(_source[_position++]);
                                if (digit < 0) { Syntax("An Avro IDL Unicode escape has invalid digits."); }
                                scalar = (scalar << 4) | digit;
                            }
                            Append((char)scalar);
                            break;
                        case >= '0' and <= '7':
                            var octal = escape - '0';
                            // Three-digit octal escapes are limited to values through 377.
                            var maximumDigits = escape <= '3' ? 3 : 2;
                            for (var count = 1; count < maximumDigits && _position < _source.Length &&
                                _source[_position] is >= '0' and <= '7'; count++)
                            {
                                _context.Work();
                                octal = (octal << 3) | (_source[_position++] - '0');
                            }
                            Append((char)octal);
                            break;
                        default:
                            Syntax("An Avro IDL string literal has an invalid escape.");
                            break;
                    }
                    continue;
                }
                if (current is '\r' or '\n' or '\b' or '\f' or '\t')
                {
                    Syntax("An Avro IDL string literal contains an unescaped control character.");
                }
                Append(current);
            }
            Syntax("An Avro IDL string literal is not terminated.");
            throw new InvalidOperationException();
        }

        private Token ReadEscapedIdentifier(bool hasLeadingTrivia)
        {
            _position++;
            var start = _position;
            while (_position < _source.Length && _source[_position] != '`')
            {
                if (((_position - start) & 1023) == 0) { _context.CancellationToken.ThrowIfCancellationRequested(); }
                _position++;
            }
            _context.Work(_position - start + 1L);
            if (_position == _source.Length) { Syntax("An escaped Avro IDL identifier is not terminated."); }
            var value = _source[start.._position++];
            if (!AvroIdlIdentifier.IsPart(value, _context.CancellationToken))
            {
                Syntax("An escaped Avro IDL identifier is invalid.");
            }
            return new(TokenKind.Identifier, value, Escaped: true, HasLeadingTrivia: hasLeadingTrivia);
        }

        private Token ReadNumber(bool hasLeadingTrivia)
        {
            var start = _position;
            if (_source[_position] is '-' or '+') { _position++; }

            var hexadecimal = _position + 1 < _source.Length && _source[_position] == '0' &&
                _source[_position + 1] is 'x' or 'X';
            if (hexadecimal) { _position += 2; }
            var digits = ReadDigits(hexadecimal);
            var hasPoint = _position < _source.Length && _source[_position] == '.';
            if (hasPoint)
            {
                _position++;
                digits += ReadDigits(hexadecimal);
            }
            if (digits == 0) { Syntax("An Avro IDL number requires digits."); }

            var hasExponent = _position < _source.Length && (hexadecimal
                ? _source[_position] is 'p' or 'P'
                : _source[_position] is 'e' or 'E');
            if (hasExponent)
            {
                _position++;
                if (_position < _source.Length && _source[_position] is '+' or '-') { _position++; }
                if (ReadDigits(hexadecimal: false) == 0) { Syntax("An Avro IDL exponent requires digits."); }
            }
            if (hexadecimal && hasPoint && !hasExponent)
            {
                Syntax("A hexadecimal floating-point literal requires a binary exponent.");
            }

            var floating = hasPoint || hasExponent;
            if ((!hexadecimal || hasExponent) && _position < _source.Length &&
                _source[_position] is 'f' or 'F' or 'd' or 'D')
            {
                floating = true;
                _position++;
            }
            else if (!floating && _position < _source.Length && _source[_position] is 'l' or 'L')
            {
                _position++;
            }

            var text = _source.AsSpan(start, _position - start);
            _context.Work(text.Length + 1L);
            if (!floating)
            {
                if (text[0] == '+') { Syntax("An Avro IDL integer cannot have a leading plus sign."); }
                return new(TokenKind.Number, ReadIntegerLiteral(text), IsInteger: true,
                    HasLeadingTrivia: hasLeadingTrivia);
            }

            if (text[^1] is 'f' or 'F' or 'd' or 'D') { text = text[..^1]; }
            double number;
            if (hexadecimal)
            {
                number = ReadHexFloat(text);
            }
            else if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                Syntax("An Avro IDL floating-point literal is invalid.");
            }
            if (!double.IsFinite(number)) { NonFiniteNumber(); }
            var jsonNumber = number.ToString("R", CultureInfo.InvariantCulture);
            if (!jsonNumber.Contains('.') && !jsonNumber.Contains('E') && !jsonNumber.Contains('e'))
            {
                // Keep integral-valued floating literals distinct from integer defaults.
                jsonNumber += ".0";
            }
            return new(TokenKind.Number, jsonNumber, HasLeadingTrivia: hasLeadingTrivia);
        }

        private bool IsNumberStart()
        {
            var current = _source[_position];
            if (char.IsAsciiDigit(current)) { return true; }
            if (current == '.')
            {
                return _position + 1 < _source.Length && char.IsAsciiDigit(_source[_position + 1]);
            }
            if (current is not ('+' or '-') || _position + 1 >= _source.Length) { return false; }
            var next = _source[_position + 1];
            return char.IsAsciiDigit(next) ||
                next == '.' && _position + 2 < _source.Length && char.IsAsciiDigit(_source[_position + 2]);
        }

        internal bool HasImmediateNonFinite()
        {
            var remaining = _source.AsSpan(_position);
            var length = remaining.StartsWith("NaN", StringComparison.Ordinal) ? 3 :
                remaining.StartsWith("Infinity", StringComparison.Ordinal) ? 8 : 0;
            return length != 0 && (remaining.Length == length ||
                !char.IsAsciiLetterOrDigit(remaining[length]) && remaining[length] is not ('_' or '.' or '-'));
        }

        internal bool HasImmediateIdentifierContinuation()
        {
            if (_position + 1 >= _source.Length || _source[_position] is not ('.' or '-')) { return false; }
            var next = _position + 1;
            return _source[next] == '`' ||
                Rune.TryGetRuneAt(_source, next, out var character) && AvroIdlIdentifier.IsStart(character);
        }

        internal bool StartsMessageAfterTypeKeyword(string keyword)
        {
            var position = _position;
            try
            {
                var name = ReadLookaheadToken();
                if (name.Kind == TokenKind.Symbol && name.Value == "?") { return true; }
                if (name.Kind != TokenKind.Identifier) { return false; }
                if (!ReadLookaheadSymbol('(')) { return false; }
                // A fixed declaration starts with a numeric size; a message starts with a parameter type.
                return keyword != "fixed" || ReadLookaheadToken().Kind != TokenKind.Number;
            }
            finally
            {
                _position = position;
            }
        }

        private Token ReadLookaheadToken()
        {
            Token token;
            do
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                _context.Work(path: "$");
                token = Next();
            }
            while (token.Kind == TokenKind.Documentation);
            return token;
        }

        private bool ReadLookaheadSymbol(char symbol)
        {
            string? documentation;
            do
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                _context.Work(path: "$");
                documentation = SkipTrivia();
            }
            while (documentation is not null);
            if (_position >= _source.Length || _source[_position] != symbol) { return false; }
            _position++;
            return true;
        }

        private int ReadDigits(bool hexadecimal)
        {
            var start = _position;
            while (_position < _source.Length &&
                (hexadecimal ? HexDigit(_source[_position]) >= 0 : char.IsAsciiDigit(_source[_position])))
            {
                _position++;
            }
            return _position - start;
        }

        private string ReadIntegerLiteral(ReadOnlySpan<char> text)
        {
            var negative = text[0] == '-';
            if (negative) { text = text[1..]; }
            if (text[^1] is 'l' or 'L') { text = text[..^1]; }
            var radix = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 :
                text.Length > 1 && text[0] == '0' ? 8 : 10;
            if (radix == 16) { text = text[2..]; }

            var maximum = negative ? 1UL << 63 : (ulong)long.MaxValue;
            ulong magnitude = 0;
            var exceedsLong = false;
            for (var index = 0; index < text.Length; index++)
            {
                if ((index & 1023) == 0) { _context.CancellationToken.ThrowIfCancellationRequested(); }
                var digit = HexDigit(text[index]);
                if (digit < 0 || digit >= radix)
                {
                    Syntax("An Avro IDL integer has invalid digits.");
                }
                if (!exceedsLong)
                {
                    if (magnitude > (maximum - (uint)digit) / (uint)radix)
                    {
                        exceedsLong = true;
                    }
                    else
                    {
                        magnitude = magnitude * (uint)radix + (uint)digit;
                    }
                }
            }
            if (exceedsLong)
            {
                var maxNumberCharacters = new RegistryJsonLimits().MaxNumberCharacters;
                if (radix == 10)
                {
                    if (text.Length + (negative ? 1L : 0L) > maxNumberCharacters) { NumberLimit(); }
                    return (negative ? "-" : "") + text.ToString();
                }

                var digits = text.TrimStart('0');
                if (digits.Length > 2L * maxNumberCharacters) { NumberLimit(); }
                _context.Work(2L * digits.Length * digits.Length);
                var number = BigInteger.Zero;
                for (var index = 0; index < digits.Length; index++)
                {
                    if ((index & 1023) == 0) { _context.CancellationToken.ThrowIfCancellationRequested(); }
                    number = number * radix + HexDigit(digits[index]);
                }
                var result = (negative ? -number : number).ToString(CultureInfo.InvariantCulture);
                if (result.Length > maxNumberCharacters) { NumberLimit(); }
                return result;
            }

            var value = negative
                ? magnitude == 1UL << 63 ? long.MinValue : -(long)magnitude
                : (long)magnitude;
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static void NumberLimit()
            => ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.number",
                "The generated Avro IDL number exceeds its character budget.");

        private double ReadHexFloat(ReadOnlySpan<char> text)
        {
            var negative = text[0] == '-';
            var start = text[0] is '-' or '+' ? 3 : 2;
            var exponentIndex = text.IndexOfAny('p', 'P');
            var mantissa = text[start..exponentIndex];
            var pointIndex = mantissa.IndexOf('.');
            var fractionalDigits = pointIndex < 0 ? 0 : mantissa.Length - pointIndex - 1;
            _context.Work((long)mantissa.Length * 4 + 1);

            ulong leading = 0;
            var captured = 0;
            long bits = 0;
            var tail = false;
            for (var index = 0; index < mantissa.Length; index++)
            {
                if ((index & 1023) == 0) { _context.CancellationToken.ThrowIfCancellationRequested(); }
                if (mantissa[index] == '.') { continue; }
                var digit = HexDigit(mantissa[index]);
                for (var mask = 8; mask != 0; mask >>= 1)
                {
                    var set = (digit & mask) != 0;
                    if (bits == 0 && !set) { continue; }
                    bits++;
                    if (captured < 54)
                    {
                        leading = (leading << 1) | (set ? 1UL : 0UL);
                        captured++;
                    }
                    else
                    {
                        tail |= set;
                    }
                }
            }

            var sign = negative ? 1UL << 63 : 0UL;
            if (bits == 0) { return BitConverter.Int64BitsToDouble(unchecked((long)sign)); }
            var exponent = ClampedExponent(text[(exponentIndex + 1)..]) - (long)fractionalDigits * 4;
            var highestExponent = bits - 1 + exponent;
            if (highestExponent > 1023) { NonFiniteNumber(); }
            if (highestExponent < -1075)
            {
                return BitConverter.Int64BitsToDouble(unchecked((long)sign));
            }

            var normal = highestExponent >= -1022;
            var retained = normal ? 53 : (int)(highestExponent + 1075);
            var significand = RoundSignificand(leading, captured, bits, tail, retained);
            ulong encoded;
            if (normal)
            {
                if (significand == 1UL << 53)
                {
                    significand >>= 1;
                    if (++highestExponent > 1023) { NonFiniteNumber(); }
                }
                encoded = (ulong)(highestExponent + 1023) << 52 |
                    significand & ((1UL << 52) - 1);
            }
            else
            {
                encoded = significand;
            }
            return BitConverter.Int64BitsToDouble(unchecked((long)(sign | encoded)));
        }

        private static ulong RoundSignificand(ulong leading, int captured, long bits, bool tail, int retained)
        {
            if (bits <= retained) { return leading << (retained - (int)bits); }
            var guardShift = captured - retained - 1;
            var value = retained == 0 ? 0UL : leading >> (guardShift + 1);
            var guard = (leading & (1UL << guardShift)) != 0;
            var lower = guardShift == 0 ? 0UL : leading & ((1UL << guardShift) - 1);
            if (guard && (lower != 0 || tail || (value & 1) != 0)) { value++; }
            return value;
        }

        private static long ClampedExponent(ReadOnlySpan<char> text)
        {
            var negative = text[0] == '-';
            if (text[0] is '-' or '+') { text = text[1..]; }
            const long maximum = 1_000_000_000_000;
            long magnitude = 0;
            foreach (var character in text)
            {
                var digit = character - '0';
                magnitude = magnitude > (maximum - digit) / 10 ? maximum : magnitude * 10 + digit;
            }
            return negative ? -magnitude : magnitude;
        }

        private static int HexDigit(char character)
            => character is >= '0' and <= '9' ? character - '0' :
                character is >= 'a' and <= 'f' ? character - 'a' + 10 :
                character is >= 'A' and <= 'F' ? character - 'A' + 10 : -1;

        private static string StripDocumentation(string value)
        {
            var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index].TrimStart();
                lines[index] = line.StartsWith('*') ? line[1..].TrimStart() : line;
            }
            return string.Join("\n", lines).Trim();
        }

        private static void Syntax(string detail)
            => ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "avroidl.syntax", detail);
    }

    private sealed class BoundedStream(int maximumLength) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureCapacity(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureCapacity(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            EnsureCapacity(1);
            base.WriteByte(value);
        }

        private void EnsureCapacity(int count)
        {
            if (count > maximumLength - Length)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.bytes",
                    "The generated Avro protocol exceeds the per-document byte limit.");
            }
        }
    }

    private static void Syntax(string detail)
        => ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "avroidl.syntax", detail);

    private static void NonFiniteNumber()
        => ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "avroidl.nonfinite",
            "A non-finite Avro IDL number cannot be represented in protocol JSON.");
}
