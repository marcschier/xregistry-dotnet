// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace XRegistry.Validation;

internal sealed class JsonSchemaSyntax(string format, ValidationContext context)
{
    private readonly List<JsonDocument> _documents = [];
    private readonly Dictionary<string, SchemaResource> _byUri = new(StringComparer.Ordinal);
    private readonly List<(SchemaResource Resource, string Reference, string Path)> _references = [];
    private readonly int _draft = format.EndsWith("draft-07", StringComparison.OrdinalIgnoreCase) ? 7
        : format.EndsWith("2019-09", StringComparison.OrdinalIgnoreCase) ? 2019 : 2020;

    internal static bool IsFormat(string format)
        => format.Equals("JsonSchema/draft-07", StringComparison.OrdinalIgnoreCase)
        || format.Equals("JsonSchema/draft/2019-09", StringComparison.OrdinalIgnoreCase)
        || format.Equals("JsonSchema/draft/2020-12", StringComparison.OrdinalIgnoreCase);

    internal static void ValidateEmbeddedDraftSeven(JsonElement schema, Uri? documentUri, string path,
        ValidationContext context, Action<string, string>? checkDocumentReference = null,
        EmbeddedDraftSevenComponents? components = null)
    {
        var uri = EmbeddedDocumentUri(documentUri, path, context);
        var syntax = new JsonSchemaSyntax("JsonSchema/draft-07", context);
        var resource = syntax.Load(schema, uri, path);
        if (checkDocumentReference is null) { return; }
        syntax.CheckEmbeddedReferences(resource, uri, path, checkDocumentReference, components?.Syntax,
            components?.AddDependency, 0, syntax._references.Count);
    }

    private void CheckEmbeddedReferences(SchemaResource resource, string uri, string path,
        Action<string, string>? checkDocumentReference, JsonSchemaSyntax? components,
        Action<DraftSevenDependency>? addDependency,
        int firstReference, int endReference)
    {
        string? documentKey = null;
        for (var i = firstReference; i < endReference; i++)
        {
            var (source, reference, referencePath) = _references[i];
            context.Work(1, referencePath);
            var fragmentAt = reference.IndexOf('#');
            var target = source;
            if (fragmentAt == 0)
            {
                if (checkDocumentReference is not null && source == resource && resource.BaseUri == uri)
                {
                    checkDocumentReference(reference, referencePath);
                    continue;
                }
            }
            else
            {
                var location = fragmentAt < 0 ? reference : reference[..fragmentAt];
                var resolved = ResolveUri(source.BaseUri, location, referencePath, out var reinterpretedHost);
                var key = ResourceKey(resolved, referencePath, context);
                documentKey ??= ResourceKey(uri, path, context);
                if (checkDocumentReference is not null && key == documentKey)
                {
                    if (fragmentAt >= 0) { checkDocumentReference(reference[fragmentAt..], referencePath); }
                    continue;
                }
                if (!_byUri.TryGetValue(key, out target) &&
                    (components is null || !components._byUri.TryGetValue(key, out target)))
                {
                    if (addDependency is not null)
                    {
                        context.MarkContextDependentReference();
                        ValidationContext.Require(UriSyntax.IsReference(resolved, out var absolute, out var credentials) &&
                            !credentials, referencePath, "dependency.uri", "A schema dependency URI must not contain credentials.");
                        if (!absolute || reinterpretedHost || HasEscapedDotSegment(resolved))
                        {
                            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, referencePath, "dependency.unresolved",
                                "The schema dependency URI cannot be resolved without changing its identity.");
                        }
                        var encoded = fragmentAt < 0 ? "" : reference[(fragmentAt + 1)..];
                        var fragment = SchemaJson.DecodeFragment(encoded, referencePath, "reference.pointer", context);
                        ValidationContext.Require(!fragment.StartsWith('/') || SchemaJson.HasValidPointerEscapes(fragment),
                            referencePath, "reference.pointer", "The schema reference has a malformed JSON Pointer.");
                        addDependency(new(resolved, encoded, referencePath));
                    }
                    continue;
                }
            }

            CheckEmbeddedFragment(target, fragmentAt < 0 ? "" : reference[(fragmentAt + 1)..], referencePath, context);
        }
    }

    private static void CheckEmbeddedFragment(SchemaResource target, string encodedFragment, string path,
        ValidationContext context)
    {
        var fragment = SchemaJson.DecodeFragment(encodedFragment, path, "reference.pointer", context);
        if (fragment.Length == 0) { return; }
        if (fragment.StartsWith('/'))
        {
            var (_, localPath) = SchemaJson.DecodedPointer(target.Root, fragment, path, context);
            RequireEmbeddedSchemaPosition(target, target.Path + localPath[1..], path, context);
        }
        else
        {
            context.Work(fragment.Length + 1L, path);
            ValidationContext.Require(target.Anchors.ContainsKey(fragment), path,
                "reference.not_found", $"The anchor '{fragment}' is not defined.");
        }
    }

    internal readonly record struct DraftSevenDependency(string Uri, string Fragment, string Path);

    internal sealed class ExternalDraftSevenSchemas(ValidationContext context)
    {
        private readonly JsonSchemaSyntax _syntax = new("JsonSchema/draft-07", context);

        internal Action<string, string> Add(JsonElement schema, Uri? documentUri, Action<DraftSevenDependency> addDependency)
        {
            var uri = EmbeddedDocumentUri(documentUri, "$", context);
            var start = _syntax._references.Count;
            var resource = _syntax.Load(schema, uri, "$");
            _syntax.CheckEmbeddedReferences(resource, uri, "$", null, null, addDependency, start, _syntax._references.Count);
            return (fragment, path) => CheckEmbeddedFragment(resource, fragment, path, context);
        }

        internal bool TryCheckReference(string key, DraftSevenDependency dependency)
        {
            if (!_syntax._byUri.TryGetValue(key, out var resource)) { return false; }
            CheckEmbeddedFragment(resource, dependency.Fragment, dependency.Path, context);
            return true;
        }
    }

    internal sealed class EmbeddedDraftSevenComponents(Uri? documentUri, ValidationContext context,
        Action<DraftSevenDependency> addDependency)
    {
        internal JsonSchemaSyntax Syntax { get; } = new("JsonSchema/draft-07", context);
        internal Action<DraftSevenDependency> AddDependency { get; } = addDependency;
        private readonly Dictionary<string, (SchemaResource Resource, int Start, int End)> _entries =
            new(StringComparer.Ordinal);

        internal void Add(JsonElement schema, string path)
        {
            var uri = EmbeddedDocumentUri(documentUri, path, context);
            var start = Syntax._references.Count;
            // The retrieval URI identifies the OpenRPC document, not any one component.
            var resource = Syntax.Load(schema, uri, path, registerRetrievalUri: false);
            _entries.Add(path, (resource, start, Syntax._references.Count));
        }

        internal bool CheckReferences(string path, Action<string, string> checkDocumentReference)
        {
            if (!_entries.TryGetValue(path, out var entry)) { return false; }
            Syntax.CheckEmbeddedReferences(entry.Resource, EmbeddedDocumentUri(documentUri, path, context), path,
                checkDocumentReference, null, AddDependency, entry.Start, entry.End);
            return true;
        }

        internal bool TryCheckPosition(string componentPath, string targetPath, string referencePath)
        {
            if (!_entries.TryGetValue(componentPath, out var entry)) { return false; }
            RequireEmbeddedSchemaPosition(entry.Resource, targetPath, referencePath, context);
            return true;
        }
    }

    internal static void RequireEmbeddedDraftSevenSchemaPosition(JsonElement schema, Uri? documentUri,
        string schemaPath, string targetPath, string referencePath, ValidationContext context)
    {
        var uri = EmbeddedDocumentUri(documentUri, schemaPath, context);
        var resource = new JsonSchemaSyntax("JsonSchema/draft-07", context).Load(schema, uri, schemaPath);
        RequireEmbeddedSchemaPosition(resource, targetPath, referencePath, context);
    }

    private static void RequireEmbeddedSchemaPosition(SchemaResource resource, string targetPath,
        string referencePath, ValidationContext context)
    {
        context.Work(targetPath.Length + 1L, referencePath);
        ValidationContext.Require(resource.Document.Visited.Contains(targetPath), referencePath,
            "reference.not_found", "The JSON Pointer does not identify a Draft-07 schema position.");
    }

    private static string EmbeddedDocumentUri(Uri? documentUri, string path, ValidationContext context)
    {
        if (documentUri is null) { return ""; }
        context.Work(1L + 3L * documentUri.OriginalString.Length, path);
        return DocumentUriReference.SerializeDocumentPreservingAuthoredHost(documentUri);
    }

    internal async ValueTask ValidateAsync(ReadOnlyMemory<byte> bytes,
        Action<JsonElement, IReadOnlySet<string>>? validatedRoot = null)
    {
        try
        {
            var documentUri = "";
            if (context.Options.DocumentUri is { } originUri)
            {
                context.Work(1L + 2L * originUri.OriginalString.Length, "$");
                if (originUri.HostNameType == UriHostNameType.IPv4)
                {
                    context.Work(1L + 3L * originUri.OriginalString.Length, "$");
                }
                documentUri = DocumentUriReference.SerializeDocument(originUri);
                if (DocumentUriReference.ReinterpretsIpv4Host(originUri.OriginalString, originUri))
                {
                    context.Work(1L + 2L * documentUri.Length, "$");
                    if (!TryPreserveAuthority(documentUri, originUri.OriginalString, out documentUri))
                    {
                        documentUri = DocumentUriReference.SerializeDocumentPreservingAuthoredHost(originUri);
                    }
                }
            }
            var root = Load(bytes, documentUri);
            var declaredPaths = validatedRoot is null ? null : new HashSet<string>(root.Document.Visited, StringComparer.Ordinal);
            for (var i = 0; i < _references.Count; i++)
            {
                var (source, reference, path) = _references[i];
                context.Work(1, path);
                var referenceFragmentAt = reference.IndexOf('#');
                var location = referenceFragmentAt < 0 ? reference : reference[..referenceFragmentAt];
                var fragment = referenceFragmentAt < 0 ? "" : SchemaJson.DecodeFragment(
                    reference[(referenceFragmentAt + 1)..], path, "reference.pointer", context);
                var target = source;
                if (location.Length != 0)
                {
                    context.MarkContextDependentReference();
                    var key = ResolveUri(source.BaseUri, location, path, out var reinterpretedHost);
                    if (!_byUri.TryGetValue(ResourceKey(key, path, context), out target))
                    {
                        if (reinterpretedHost)
                        {
                            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                                "The schema reference host cannot be represented without changing its authored identity.");
                        }
                        target = Load(await context.ResolveAsync(key, path).ConfigureAwait(false), key);
                    }
                }

                if (fragment.Length == 0 || fragment.StartsWith('/'))
                {
                    var (value, localPath) = SchemaJson.DecodedPointer(target.Root, fragment, path, context);
                    var targetPath = target.Path + localPath[1..];
                    Validate(value, Scope(target, targetPath), targetPath);
                }
                else
                {
                    ValidationContext.Require(target.Anchors.TryGetValue(fragment, out var targetPath),
                        path, "reference.not_found", $"The anchor '{fragment}' is not defined.");
                    var (value, _) = SchemaJson.DecodedPointer(target.Document.Root, targetPath[1..], path, context);
                    Validate(value, Scope(target, targetPath), targetPath);
                }
            }
            validatedRoot?.Invoke(root.Root, declaredPaths!);
        }
        finally
        {
            foreach (var document in _documents)
            {
                document.Dispose();
            }
        }
    }

    private SchemaResource Load(ReadOnlyMemory<byte> bytes, string uri)
    {
        var json = context.ReadJson(bytes);
        _documents.Add(json);
        return Load(json.RootElement, uri, "$");
    }

    private SchemaResource Load(JsonElement root, string uri, string path, bool registerRetrievalUri = true)
    {
        var document = new SchemaDocument(root, path);
        var idPath = SchemaJson.Path(path, "$id");
        var baseUri = uri;
        string? rootAnchor = null;
        if (root.ValueKind == JsonValueKind.Object
            && !(_draft == 7 && root.TryGetProperty("$ref", out _))
            && root.TryGetProperty("$id", out var id))
        {
            var identifier = SchemaJson.String(id, idPath);
            baseUri = Identifier(identifier, uri, idPath);
            rootAnchor = DraftSevenAnchor(identifier);
        }
        var resource = new SchemaResource(document, root, path, baseUri);
        document.Resources.Add(path, resource);
        if (registerRetrievalUri) { Register(uri, resource, path); }
        if (registerRetrievalUri || baseUri != uri) { Register(baseUri, resource, idPath); }
        if (rootAnchor is not null)
        {
            AddAnchor(resource, rootAnchor, path, idPath);
        }
        Validate(root, resource, path);
        return resource;
    }

    private void Register(string uri, SchemaResource resource, string path)
    {
        var key = ResourceKey(uri, path, context);
        ValidationContext.Require(!_byUri.TryGetValue(key, out var existing) || existing == resource,
            path, "schema.duplicate_id", "Different schema resources declare the same identifier.");
        _byUri[key] = resource;
    }

    private SchemaResource Scope(SchemaResource resource, string path)
    {
        var candidate = path;
        while (true)
        {
            context.Work(1, path);
            if (resource.Document.Resources.TryGetValue(candidate, out var scope))
            {
                return scope;
            }
            candidate = candidate[..candidate.LastIndexOf('/')];
        }
    }

    private void Validate(JsonElement schema, SchemaResource resource, string path)
    {
        var document = resource.Document;
        context.Work(1, path);
        if (!document.Visited.Add(path) || schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return;
        }

        SchemaJson.Object(schema, path);
        if (_draft == 7 && schema.TryGetProperty("$ref", out var draftSevenReference))
        {
            var referencePath = SchemaJson.Path(path, "$ref");
            var reference = SchemaJson.String(draftSevenReference, referencePath);
            CheckUri(reference, referencePath, false);
            _references.Add((resource, reference, referencePath));
            return;
        }
        if (path != resource.Path && schema.TryGetProperty("$id", out var embeddedId))
        {
            var idPath = SchemaJson.Path(path, "$id");
            var identifier = SchemaJson.String(embeddedId, idPath);
            var baseUri = Identifier(identifier, resource.BaseUri, idPath);
            var anchor = DraftSevenAnchor(identifier);
            if (anchor is not null)
            {
                AddAnchor(resource, anchor, path, idPath);
            }
            else
            {
                context.Work(baseUri.Length, idPath);
                resource = new SchemaResource(document, schema, path, baseUri);
                document.Resources.Add(path, resource);
                Register(baseUri, resource, idPath);
            }
        }
        foreach (var property in schema.EnumerateObject())
        {
            var childPath = SchemaJson.Path(path, property.Name);
            var value = property.Value;
            switch (property.Name)
            {
                case "$schema":
                    var dialectUri = SchemaJson.String(value, childPath);
                    CheckUri(dialectUri, childPath, true);
                    ValidationContext.Require(path == document.RootPath || _draft != 7 && path == resource.Path,
                        childPath, "schema.dialect_location", "A dialect declaration requires a schema resource root.");
                    var dialect = dialectUri.TrimEnd('#');
                    var expected = _draft switch
                    {
                        7 => "http://json-schema.org/draft-07/schema",
                        2019 => "https://json-schema.org/draft/2019-09/schema",
                        _ => "https://json-schema.org/draft/2020-12/schema",
                    };
                    if (dialect != expected)
                    {
                        var recognized = dialect is "http://json-schema.org/draft-07/schema"
                            or "https://json-schema.org/draft/2019-09/schema" or "https://json-schema.org/draft/2020-12/schema";
                        var mismatch = recognized && path == document.RootPath;
                        ValidationContext.Fail(mismatch ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Unsupported,
                            childPath, mismatch ? "schema.dialect_mismatch" : "schema.dialect_unsupported",
                            "The schema dialect does not match the explicitly supported format.");
                    }
                    break;
                case "$id":
                    break;
                case "$ref":
                    var reference = SchemaJson.String(value, childPath);
                    CheckUri(reference, childPath, false);
                    _references.Add((resource, reference, childPath));
                    break;
                case "$anchor" when _draft != 7:
                    var anchor = SchemaJson.String(value, childPath);
                    CheckAnchor(anchor, childPath);
                    AddAnchor(resource, anchor, path, childPath);
                    break;
                case "$dynamicRef" when _draft == 2020:
                case "$recursiveRef" when _draft != 7:
                    CheckUri(SchemaJson.String(value, childPath), childPath, false);
                    Unsupported(childPath, "schema.dynamic_reference", "Dynamic/recursive reference semantics are not implemented.");
                    break;
                case "$dynamicAnchor" when _draft == 2020:
                case "$recursiveAnchor" when _draft == 2020:
                    CheckAnchor(SchemaJson.String(value, childPath), childPath);
                    Unsupported(childPath, "schema.dynamic_reference", "Dynamic/recursive reference semantics are not implemented.");
                    break;
                case "$recursiveAnchor" when _draft == 2019:
                    SchemaJson.Boolean(value, childPath);
                    Unsupported(childPath, "schema.dynamic_reference", "Dynamic/recursive reference semantics are not implemented.");
                    break;
                case "$vocabulary" when _draft != 7:
                    ValidationContext.Require(path == "$", childPath, "schema.vocabulary_location",
                        "A vocabulary declaration must not appear in a subschema.");
                    SchemaJson.Object(value, childPath);
                    foreach (var vocabulary in value.EnumerateObject())
                    {
                        CheckUri(vocabulary.Name, childPath, true);
                        SchemaJson.Boolean(vocabulary.Value, childPath);
                    }
                    break;
                case "type":
                    CheckTypeDeclaration(value, childPath);
                    break;
                case "$defs" when _draft != 7:
                    goto case "properties";
                case "dependentSchemas" when _draft != 7:
                    goto case "properties";
                case "properties":
                case "definitions":
                case "patternProperties":
                    SchemaJson.Object(value, childPath);
                    foreach (var child in value.EnumerateObject())
                    {
                        if (property.Name == "patternProperties")
                        {
                            SchemaPattern.Validate(child.Name, context, childPath);
                        }
                        Validate(child.Value, resource, SchemaJson.Path(childPath, child.Name));
                    }
                    break;
                case "dependencies":
                    SchemaJson.Object(value, childPath);
                    foreach (var child in value.EnumerateObject())
                    {
                        if (child.Value.ValueKind == JsonValueKind.Array)
                        {
                            SchemaJson.Strings(child.Value, SchemaJson.Path(childPath, child.Name));
                        }
                        else
                        {
                            Validate(child.Value, resource, SchemaJson.Path(childPath, child.Name));
                        }
                    }
                    break;
                case "dependentRequired" when _draft != 7:
                    SchemaJson.Object(value, childPath);
                    foreach (var child in value.EnumerateObject())
                    {
                        SchemaJson.Strings(child.Value, SchemaJson.Path(childPath, child.Name));
                    }
                    break;
                case "required":
                    SchemaJson.Strings(value, childPath);
                    break;
                case "minimum":
                case "maximum":
                case "exclusiveMinimum":
                case "exclusiveMaximum":
                    CheckNumericBound(value, childPath);
                    break;
                case "multipleOf":
                    CheckPositiveNumber(value, childPath, context);
                    break;
                case "maxContains" when _draft != 7:
                case "minContains" when _draft != 7:
                    goto case "minItems";
                case "minItems":
                case "maxItems":
                case "minLength":
                case "maxLength":
                case "minProperties":
                case "maxProperties":
                    CheckCount(value, childPath, context);
                    break;
                case "prefixItems" when _draft == 2020:
                    SchemaArray(value, resource, childPath);
                    break;
                case "items":
                    if (_draft != 2020 && value.ValueKind == JsonValueKind.Array)
                    {
                        SchemaArray(value, resource, childPath);
                        break;
                    }
                    Validate(value, resource, childPath);
                    break;
                case "allOf":
                case "anyOf":
                case "oneOf":
                    SchemaArray(value, resource, childPath);
                    break;
                case "unevaluatedItems" when _draft != 7:
                case "unevaluatedProperties" when _draft != 7:
                case "contentSchema" when _draft != 7:
                    goto case "not";
                case "not":
                case "if":
                case "then":
                case "else":
                case "contains":
                case "additionalItems" when _draft != 2020:
                case "additionalProperties":
                case "propertyNames":
                    Validate(value, resource, childPath);
                    break;
                case "enum":
                    SchemaJson.Array(value, childPath);
                    if (_draft == 7)
                    {
                        ValidationContext.Require(value.GetArrayLength() > 0, childPath, "schema.empty", "Draft-07 enums must not be empty.");
                        SchemaJson.UniqueValues(value, context, childPath);
                    }
                    break;
                case "readOnly":
                case "writeOnly":
                case "deprecated" when _draft != 7:
                case "uniqueItems":
                    SchemaJson.Boolean(value, childPath);
                    break;
                case "pattern":
                    SchemaPattern.Validate(SchemaJson.String(value, childPath), context, childPath);
                    break;
                case "title":
                case "description":
                case "$comment":
                case "format":
                case "contentMediaType":
                case "contentEncoding":
                    SchemaJson.String(value, childPath);
                    break;
                case "examples":
                    SchemaJson.Array(value, childPath);
                    break;
                    // Unknown individual keywords are annotations under the standard dialects.
            }
        }
    }

    private void SchemaArray(JsonElement value, SchemaResource resource, string path)
    {
        SchemaJson.Array(value, path);
        ValidationContext.Require(value.GetArrayLength() > 0, path, "schema.empty", "A schema array must not be empty.");
        for (var i = 0; i < value.GetArrayLength(); i++)
        {
            Validate(value[i], resource, SchemaJson.Path(path, i.ToString(CultureInfo.InvariantCulture)));
        }
    }

    internal static void CheckNumericBound(JsonElement value, string path) =>
        ValidationContext.Require(value.ValueKind == JsonValueKind.Number,
            path, "schema.number", "A numeric bound is required.");

    internal static void CheckPositiveNumber(JsonElement value, string path, ValidationContext context)
    {
        var number = JsonNumber.Read(value, context, path);
        ValidationContext.Require(!number.Negative && !number.IsZero, path, "schema.positive", "A positive number is required.");
    }

    internal static void CheckCount(JsonElement value, string path, ValidationContext context)
    {
        var number = JsonNumber.Read(value, context, path);
        ValidationContext.Require(!number.Negative && number.IsInteger, path,
            "schema.nonnegative_integer", "A nonnegative integer is required.");
    }

    internal static void CheckTypeDeclaration(JsonElement value, string path, ValidationContext? context = null)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var type in SchemaJson.Strings(value, path, nonempty: true, context: context))
            {
                CheckType(type, path);
            }
        }
        else
        {
            var type = SchemaJson.String(value, path);
            context?.Work(1L + type.Length, path);
            CheckType(type, path);
        }
    }

    private static void CheckType(string type, string path)
        => ValidationContext.Require(type is "null" or "boolean" or "object" or "array"
            or "number" or "integer" or "string", path, "schema.type", $"'{type}' is not a JSON Schema type.");

    private void CheckAnchor(string anchor, string path)
        => ValidationContext.Require(IsAnchorName(anchor, _draft == 2020),
            path, "schema.anchor", "Invalid schema anchor for the selected dialect.");

    internal static bool IsAnchorName(string anchor, bool draft2020) =>
        anchor.Length > 0 &&
        (char.IsAsciiLetter(anchor[0]) || draft2020 && anchor[0] == '_') &&
        anchor.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' || !draft2020 && c == ':');

    private void AddAnchor(SchemaResource resource, string anchor, string targetPath, string path)
    {
        context.Work(anchor.Length, path);
        ValidationContext.Require(resource.Anchors.TryAdd(anchor, targetPath), path,
            "schema.duplicate_anchor", "A schema anchor must be unique within a resource.");
    }

    private string? DraftSevenAnchor(string identifier)
        => _draft == 7 && identifier.Length > 1 && identifier[0] == '#' ? identifier[1..] : null;

    private string Identifier(string value, string baseUri, string path)
    {
        CheckUri(value, path, false);
        var resolved = ResolveUri(baseUri, value, path, out _);
        if (_draft == 7)
        {
            var fragment = value.IndexOf('#');
            if (fragment >= 0 && fragment < value.Length - 1)
            {
                if (fragment != 0 || value[1] == '/')
                {
                    Unsupported(path, "schema.id_fragment_unsupported", "Draft-07 defines only fragment-only plain-name identifiers.");
                }
                CheckAnchor(value[1..], path);
                return baseUri;
            }
            var resolvedFragment = resolved.IndexOf('#');
            return resolvedFragment < 0 ? resolved : resolved[..resolvedFragment];
        }
        var fragmentAt = value.IndexOf('#');
        ValidationContext.Require(fragmentAt < 0 || fragmentAt == value.Length - 1,
            path, "schema.id_fragment", "Modern schema identifiers must not have nonempty fragments.");
        ValidationContext.Require(IsAbsoluteIdentifier(resolved),
            path, "schema.id_absolute", "A modern schema identifier must resolve to an absolute URI.");
        var resolvedFragmentAt = resolved.IndexOf('#');
        return resolvedFragmentAt < 0 ? resolved : resolved[..resolvedFragmentAt];
    }

    private static void CheckUri(string value, string path, bool absolute)
    {
        if (UriSyntax.IsReference(value, out var isAbsolute))
        {
            var valid = !absolute || isAbsolute;
            if (isAbsolute)
            {
                var colon = value.IndexOf(':');
                if (ApiUriSyntax.IsHttpScheme(value.AsSpan(0, colon)))
                {
                    valid &= ApiUriSyntax.HasAuthorityWithHost(value.AsSpan(colon + 1));
                }
            }
            ValidationContext.Require(valid, path, "schema.uri", "A valid URI reference is required.");
            return;
        }

        var separator = value.IndexOf('#');
        var document = separator < 0 ? value : value[..separator];
        var fragmentValid = separator < 0 || Uri.IsWellFormedUriString(
            "urn:schema-fragment#" + value[(separator + 1)..], UriKind.Absolute);
        ValidationContext.Require(!value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) &&
            !value.Contains('\\', StringComparison.Ordinal) && fragmentValid &&
            (document.Length == 0 && !absolute || Uri.IsWellFormedUriString(document,
                absolute ? UriKind.Absolute : UriKind.RelativeOrAbsolute)),
            path, "schema.uri", "A valid URI reference is required.");
    }

    private string ResolveUri(string baseUri, string reference, string path, out bool reinterpretedHost)
    {
        if (baseUri.Length != 0)
        {
            context.Work(1L + 2L * baseUri.Length + 2L * reference.Length, path);
        }
        reinterpretedHost = false;
        var surrogateBase = false;
        if (!Uri.TryCreate(baseUri, UriKind.Absolute, out var absolute) &&
            TryCreateAuthoritySurrogate(baseUri, path, out absolute))
        {
            surrogateBase = true;
        }

        var overridesAuthority = reference.StartsWith("//", StringComparison.Ordinal) ||
            IsAbsoluteIdentifier(reference);
        if (absolute is null)
        {
            if (baseUri.Length == 0 || IsAbsoluteIdentifier(reference))
            {
                return ResolveStandalone(reference, path, out reinterpretedHost);
            }
            if (reference.StartsWith("//", StringComparison.Ordinal) && IsAbsoluteIdentifier(baseUri))
            {
                var scheme = baseUri[..baseUri.IndexOf(':')];
                if (ApiUriSyntax.IsHttpScheme(scheme))
                {
                    ValidationContext.Require(ApiUriSyntax.HasAuthorityWithHost(reference),
                        path, "schema.uri", "An HTTP schema reference must have an authority host.");
                }
                return ResolveStandalone(scheme + ":" + reference, path, out reinterpretedHost);
            }
            if (reference.StartsWith('/') && IsAbsoluteIdentifier(baseUri) &&
                TryAuthorityRange(baseUri, out var authorityStart, out var authorityLength))
            {
                // An absolute path replaces the base path and query.
                var authorityBase = baseUri[..(authorityStart + authorityLength)] + "/";
                if (!authorityBase.Equals(baseUri, StringComparison.Ordinal))
                {
                    return ResolveUri(authorityBase, reference, path, out reinterpretedHost);
                }
            }
            if (reference.Length == 0 || reference.StartsWith('#'))
            {
                var fragment = baseUri.IndexOf('#');
                return (fragment < 0 ? baseUri : baseUri[..fragment]) + reference;
            }
            if (reference.StartsWith('?'))
            {
                var end = baseUri.IndexOfAny(['?', '#']);
                return (end < 0 ? baseUri : baseUri[..end]) + reference;
            }
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                "The schema reference cannot be resolved against its supplied base URI.");
        }

        if (reference.StartsWith("//", StringComparison.Ordinal) &&
            ApiUriSyntax.IsHttpScheme(absolute.Scheme.AsSpan()))
        {
            ValidationContext.Require(ApiUriSyntax.HasAuthorityWithHost(reference),
                path, "schema.uri", "An HTTP schema reference must have an authority host.");
        }

        if (surrogateBase)
        {
            context.Work(1L + 2L * reference.Length, path);
            if (HasEscapedDotSegment(reference))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                    "The schema reference path cannot be resolved without changing its escaped dot segments.");
            }
        }

        if (!DocumentUriReference.TryResolve(absolute, reference, out var resolved))
        {
            if (overridesAuthority)
            {
                var target = reference.StartsWith("//", StringComparison.Ordinal)
                    ? absolute.Scheme + ":" + reference : reference;
                return ResolveStandalone(target, path, out reinterpretedHost);
            }
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                "The schema reference cannot be resolved against its supplied base URI.");
        }

        if (reference.StartsWith("//", StringComparison.Ordinal) &&
            !resolved.Scheme.Equals(absolute.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return ResolveStandalone(absolute.Scheme + ":" + reference, path, out reinterpretedHost);
        }

        if (surrogateBase && !overridesAuthority)
        {
            var serialized = DocumentUriReference.Serialize(resolved);
            context.Work(1L + 2L * serialized.Length, path);
            if (TryPreserveAuthority(serialized, baseUri, out var identity))
            {
                return identity;
            }
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                "The schema reference cannot preserve its authored authority.");
        }

        var authored = overridesAuthority ? reference : baseUri;
        if (resolved.HostNameType == UriHostNameType.IPv4)
        {
            context.Work(1L + 4L * baseUri.Length + 4L * reference.Length, path);
            reinterpretedHost = DocumentUriReference.ReinterpretsIpv4Host(authored, resolved);
            if (reinterpretedHost)
            {
                var serialized = DocumentUriReference.Serialize(resolved);
                context.Work(1L + 2L * serialized.Length, path);
                if (TryPreserveAuthority(serialized, authored, out var identity))
                {
                    return identity;
                }
                if (overridesAuthority && Uri.TryCreate(reference, UriKind.Absolute, out _))
                {
                    return reference;
                }
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "reference.unresolved",
                    "The schema URI cannot be represented without changing its authored host.");
            }
        }
        return DocumentUriReference.Serialize(resolved);
    }

    private string ResolveStandalone(string reference, string path, out bool reinterpretedHost)
    {
        reinterpretedHost = false;
        if (!IsAbsoluteIdentifier(reference))
        {
            return reference;
        }

        if (Uri.TryCreate(reference, UriKind.Absolute, out var absolute))
        {
            if (absolute.HostNameType != UriHostNameType.IPv4)
            {
                return reference;
            }
            context.Work(1L + 3L * reference.Length, path);
            reinterpretedHost = DocumentUriReference.ReinterpretsIpv4Host(reference, absolute);
            if (!reinterpretedHost)
            {
                return reference;
            }
            var serialized = DocumentUriReference.Serialize(absolute);
            context.Work(1L + 2L * serialized.Length, path);
            return TryPreserveAuthority(serialized, reference, out var identity) ? identity : reference;
        }

        if (TryCreateAuthoritySurrogate(reference, path, out var surrogate))
        {
            var serialized = DocumentUriReference.Serialize(surrogate);
            context.Work(1L + 2L * serialized.Length, path);
            if (TryPreserveAuthority(serialized, reference, out var identity))
            {
                return identity;
            }
        }
        return reference;
    }

    private bool TryCreateAuthoritySurrogate(string value, string path, [NotNullWhen(true)] out Uri? surrogate)
    {
        surrogate = null;
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        context.Work(1L + 4L * value.Length, path);
        if (!UriSyntax.IsReference(value, out var absolute) || !absolute ||
            !TryAuthorityRange(value, out var start, out var length) ||
            HasEscapedDotSegment(value))
        {
            return false;
        }
        var authority = value.AsSpan(start, length);
        var host = authority[(authority.LastIndexOf('@') + 1)..];
        if (host.IsEmpty)
        {
            return false;
        }

        if (host[0] == '[')
        {
            if (host.Length < 4 || host[1] is not ('v' or 'V')) { return false; }
        }
        else
        {
            var port = host.IndexOf(':');
            var registeredName = port < 0 ? host : host[..port];
            if (!registeredName.Contains('%')) { return false; }
        }

        var substitute = value[..start] + "xregistry.invalid" + value[(start + length)..];
        return Uri.TryCreate(substitute, UriKind.Absolute, out surrogate);
    }

    internal static bool HasEscapedDotSegment(string value)
    {
        var pathStart = 0;
        if (TryAuthorityRange(value, out var authorityStart, out var authorityLength))
        {
            pathStart = authorityStart + authorityLength;
        }
        else
        {
            var colon = value.IndexOf(':');
            var delimiter = value.AsSpan().IndexOfAny('/', '?', '#');
            if (colon >= 0 && (delimiter < 0 || colon < delimiter))
            {
                pathStart = colon + 1;
            }
        }

        var path = value.AsSpan(pathStart);
        var end = path.IndexOfAny('?', '#');
        if (end >= 0) { path = path[..end]; }
        while (true)
        {
            var slash = path.IndexOf('/');
            var segment = slash < 0 ? path : path[..slash];
            var dots = 0;
            var escaped = false;
            while (!segment.IsEmpty)
            {
                if (segment[0] == '.')
                {
                    segment = segment[1..];
                }
                else if (segment.Length >= 3 && segment[0] == '%' && segment[1] == '2' &&
                    segment[2] is 'e' or 'E')
                {
                    segment = segment[3..];
                    escaped = true;
                }
                else
                {
                    break;
                }
                dots++;
            }
            if (segment.IsEmpty && escaped && dots is 1 or 2)
            {
                return true;
            }
            if (slash < 0) { return false; }
            path = path[(slash + 1)..];
        }
    }

    private static bool IsAbsoluteIdentifier(string value)
    {
        if (UriSyntax.IsReference(value, out var absolute))
        {
            return absolute;
        }
        var colon = value.IndexOf(':');
        return colon > 0 && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            value.AsSpan(0, colon).Equals(uri.Scheme, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResourceKey(string uri, string path, ValidationContext context)
    {
        var key = SyntaxResourceKey(uri, path, context);
        key = HttpAuthorityResourceKey(key, path, context);
        return DotSegmentResourceKey(key, path, context);
    }

    private static string HttpAuthorityResourceKey(string key, string path, ValidationContext context)
    {
        var http = key.StartsWith("http://", StringComparison.Ordinal);
        if (!http && !key.StartsWith("https://", StringComparison.Ordinal))
        {
            return key;
        }

        if (!TryAuthorityRange(key, out var authorityStart, out var authorityLength))
        {
            return key;
        }
        var authorityEnd = authorityStart + authorityLength;
        var authority = key.AsSpan(authorityStart, authorityLength);
        var hostStart = authority.LastIndexOf('@') + 1;
        var host = authority[hostStart..];
        if (host.IsEmpty) { return key; }

        var colon = host[0] == '[' ? host.IndexOf(']') + 1 : host.IndexOf(':');
        if (host[0] == '[' && (colon <= 0 || colon >= host.Length || host[colon] != ':'))
        {
            colon = -1;
        }

        var removePort = false;
        var normalizePort = false;
        var zeroPort = false;
        ReadOnlySpan<char> significantPort = default;
        if (colon >= 0)
        {
            var port = host[(colon + 1)..];
            var first = 0;
            while (first < port.Length && port[first] == '0') { first++; }
            significantPort = port[first..];
            zeroPort = !port.IsEmpty && significantPort.IsEmpty;
            removePort = port.IsEmpty || significantPort.SequenceEqual((http ? "80" : "443").AsSpan());
            normalizePort = !removePort && port.Length > 1 && first > 0;
        }

        var emptyPath = authorityEnd == key.Length || key[authorityEnd] is '?' or '#';
        if (!removePort && !normalizePort && !emptyPath)
        {
            return key;
        }

        context.Work(1L + 3L * key.Length, path);
        var builder = new StringBuilder(key.Length + 1);
        if (removePort || normalizePort)
        {
            builder.Append(key.AsSpan(0, authorityStart + hostStart + colon));
            if (normalizePort)
            {
                builder.Append(':');
                if (zeroPort) { builder.Append('0'); }
                else { builder.Append(significantPort); }
            }
        }
        else
        {
            builder.Append(key.AsSpan(0, authorityEnd));
        }
        if (emptyPath) { builder.Append('/'); }
        builder.Append(key.AsSpan(authorityEnd));
        return builder.ToString();
    }

    private static string DotSegmentResourceKey(string key, string path, ValidationContext context)
    {
        var colon = key.IndexOf(':');
        var delimiter = key.AsSpan().IndexOfAny('/', '?', '#');
        // File URI resolution may protect drive or share roots from dot-segment removal.
        if (colon <= 0 || delimiter >= 0 && delimiter < colon ||
            !key.AsSpan(colon + 1).StartsWith("//", StringComparison.Ordinal) ||
            key.AsSpan(0, colon).Equals("urn", StringComparison.OrdinalIgnoreCase) ||
            key.AsSpan(0, colon).Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            return key;
        }

        var authorityStart = colon + 3;
        var authorityEnd = key.AsSpan(authorityStart).IndexOfAny('/', '?', '#');
        var pathStart = authorityEnd < 0 ? key.Length : authorityStart + authorityEnd;
        var remainder = key.AsSpan(pathStart);
        var pathLength = remainder.IndexOfAny('?', '#');
        if (pathLength < 0) { pathLength = remainder.Length; }
        var input = remainder[..pathLength];
        if (input.IsEmpty || input[0] != '/' || !HasLiteralDotSegment(input) ||
            HasEscapedDotSegment(key))
        {
            return key;
        }

        context.Work(1L + 4L * key.Length, path);
        var builder = new StringBuilder(key.Length);
        builder.Append(key.AsSpan(0, pathStart));
        var segments = new List<int>();
        while (!input.IsEmpty)
        {
            if (input.StartsWith("../", StringComparison.Ordinal))
            {
                input = input[3..];
            }
            else if (input.StartsWith("./", StringComparison.Ordinal))
            {
                input = input[2..];
            }
            else if (input.StartsWith("/./", StringComparison.Ordinal))
            {
                input = input[2..];
            }
            else if (input.SequenceEqual("/.".AsSpan()))
            {
                builder.Append('/');
                break;
            }
            else if (input.StartsWith("/../", StringComparison.Ordinal))
            {
                RemoveLastSegment();
                input = input[3..];
            }
            else if (input.SequenceEqual("/..".AsSpan()))
            {
                RemoveLastSegment();
                builder.Append('/');
                break;
            }
            else if (input.SequenceEqual(".".AsSpan()) || input.SequenceEqual("..".AsSpan()))
            {
                break;
            }
            else
            {
                var next = input[0] == '/' ? input[1..].IndexOf('/') : input.IndexOf('/');
                if (next >= 0 && input[0] == '/') { next++; }
                if (next < 0) { next = input.Length; }
                segments.Add(builder.Length);
                builder.Append(input[..next]);
                input = input[next..];
            }
        }
        builder.Append(remainder[pathLength..]);
        return builder.ToString();

        void RemoveLastSegment()
        {
            if (segments.Count == 0) { return; }
            builder.Length = segments[^1];
            segments.RemoveAt(segments.Count - 1);
        }
    }

    private static bool HasLiteralDotSegment(ReadOnlySpan<char> path)
    {
        while (true)
        {
            var slash = path.IndexOf('/');
            var segment = slash < 0 ? path : path[..slash];
            if (segment.SequenceEqual(".".AsSpan()) || segment.SequenceEqual("..".AsSpan()))
            {
                return true;
            }
            if (slash < 0) { return false; }
            path = path[(slash + 1)..];
        }
    }

    private static string SyntaxResourceKey(string uri, string path, ValidationContext context)
    {
        if (uri.Length == 0)
        {
            return uri;
        }
        context.Work(uri.Length, path);
        var colon = uri.IndexOf(':');
        var delimiter = uri.AsSpan().IndexOfAny('/', '?', '#');
        var schemeLength = colon > 0 && (delimiter < 0 || colon < delimiter) ? colon : 0;
        var normalizeScheme = false;
        foreach (var character in uri.AsSpan(0, schemeLength))
        {
            normalizeScheme |= character is >= 'A' and <= 'Z';
        }

        var hostStart = 0;
        var hostLength = 0;
        var normalizeHost = false;
        var registeredName = false;
        var hasPercent = false;
        if (TryAuthorityRange(uri, out var authorityStart, out var authorityLength))
        {
            var authority = uri.AsSpan(authorityStart, authorityLength);
            hostStart = authorityStart + authority.LastIndexOf('@') + 1;
            var host = uri.AsSpan(hostStart, authorityStart + authorityLength - hostStart);
            if (!host.IsEmpty && host[0] == '[')
            {
                var hostEnd = host.IndexOf(']');
                if (hostEnd >= 0)
                {
                    var scope = host[..hostEnd].IndexOf('%');
                    var addressEnd = scope < 0 ? hostEnd : scope;
                    if (addressEnd > 1 && host[1] is not ('v' or 'V'))
                    {
                        context.Work(1L + 3L * uri.Length, path);
                        var addressText = host[1..addressEnd];
                        if (IPAddress.TryParse(addressText, out var address) &&
                            address.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            var canonical = address.ToString();
                            if (!normalizeScheme && addressText.SequenceEqual(canonical.AsSpan())) { return uri; }
                            var ipv6Prefix = normalizeScheme
                                ? uri[..schemeLength].ToLowerInvariant() + uri[schemeLength..hostStart]
                                : uri[..hostStart];
                            return ipv6Prefix + "[" + canonical + uri[(hostStart + addressEnd)..];
                        }
                        return normalizeScheme
                            ? uri[..schemeLength].ToLowerInvariant() + uri[schemeLength..]
                            : uri;
                    }
                    hostLength = scope < 0 ? hostEnd + 1 : scope;
                }
            }
            else
            {
                registeredName = true;
                var port = host.IndexOf(':');
                hostLength = port < 0 ? host.Length : port;
            }

            var ascii = true;
            foreach (var character in host[..hostLength])
            {
                ascii &= character <= 0x7f;
                normalizeHost |= character is >= 'A' and <= 'Z';
                hasPercent |= registeredName && character == '%';
            }
            normalizeHost |= hasPercent;
            normalizeHost &= ascii;
        }

        if (!normalizeScheme && !normalizeHost) { return uri; }
        context.Work(1L + 3L * uri.Length, path);
        if (!normalizeHost)
        {
            return uri[..schemeLength].ToLowerInvariant() + uri[schemeLength..];
        }
        var prefix = normalizeScheme
            ? uri[..schemeLength].ToLowerInvariant() + uri[schemeLength..hostStart]
            : uri[..hostStart];
        var hostKey = hasPercent
            ? NormalizeRegisteredName(uri.AsSpan(hostStart, hostLength), path)
            : uri.Substring(hostStart, hostLength).ToLowerInvariant();
        return prefix + hostKey +
            uri[(hostStart + hostLength)..];
    }

    private static string NormalizeRegisteredName(ReadOnlySpan<char> host, string path)
    {
        var result = new StringBuilder(host.Length);
        for (var index = 0; index < host.Length; index++)
        {
            var character = host[index];
            if (character != '%')
            {
                result.Append(char.ToLowerInvariant(character));
                continue;
            }

            ValidationContext.Require(index + 2 < host.Length && char.IsAsciiHexDigit(host[index + 1]) &&
                char.IsAsciiHexDigit(host[index + 2]), path, "schema.uri", "Invalid host percent escape.");
            var decoded = (char)((Uri.FromHex(host[index + 1]) << 4) | Uri.FromHex(host[index + 2]));
            if (char.IsAsciiLetterOrDigit(decoded) || decoded is '-' or '.' or '_' or '~')
            {
                result.Append(char.ToLowerInvariant(decoded));
            }
            else
            {
                result.Append('%').Append(char.ToUpperInvariant(host[index + 1]))
                    .Append(char.ToUpperInvariant(host[index + 2]));
            }
            index += 2;
        }
        return result.ToString();
    }

    private static bool TryPreserveAuthority(string serialized, string authored, out string identity)
    {
        if (TryAuthorityRange(authored, out var authoredStart, out var authoredLength) &&
            TryAuthorityRange(serialized, out var serializedStart, out var serializedLength))
        {
            identity = string.Concat(serialized.AsSpan(0, serializedStart),
                authored.AsSpan(authoredStart, authoredLength), serialized.AsSpan(serializedStart + serializedLength));
            return true;
        }
        identity = serialized;
        return false;
    }

    private static bool TryAuthorityRange(string value, out int start, out int length)
    {
        var authorityStart = 2;
        if (!value.StartsWith("//", StringComparison.Ordinal))
        {
            var scheme = value.IndexOf(':');
            var delimiter = value.AsSpan().IndexOfAny('/', '?', '#');
            if (scheme < 0 || delimiter >= 0 && delimiter < scheme ||
                !value.AsSpan(scheme + 1).StartsWith("//", StringComparison.Ordinal))
            {
                start = length = 0;
                return false;
            }
            authorityStart = scheme + 3;
        }

        var authority = value.AsSpan(authorityStart);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) { authority = authority[..end]; }
        start = authorityStart;
        length = authority.Length;
        return length != 0;
    }

    private static void Unsupported(string path, string code, string detail)
        => ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, code, detail);

    private sealed class SchemaDocument(JsonElement root, string rootPath)
    {
        internal JsonElement Root { get; } = root;
        internal string RootPath { get; } = rootPath;
        internal HashSet<string> Visited { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, SchemaResource> Resources { get; } = new(StringComparer.Ordinal);
    }

    private sealed class SchemaResource(SchemaDocument document, JsonElement root, string path, string baseUri)
    {
        internal SchemaDocument Document { get; } = document;
        internal JsonElement Root { get; } = root;
        internal string Path { get; } = path;
        internal string BaseUri { get; } = baseUri;
        internal Dictionary<string, string> Anchors { get; } = new(StringComparer.Ordinal);
    }
}
