// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;

namespace XRegistry.Validation;

internal sealed class XmlSchemaSyntax(ValidationContext context)
{
    private const string Namespace = "http://www.w3.org/2001/XMLSchema";
    private readonly Dictionary<(string Reference, bool Catalog), XmlSchema> _schemas = [];
    private readonly Dictionary<(string Reference, bool Catalog), XElement> _containers = [];
    private readonly Dictionary<(XElement Root, bool Catalog), XmlSchema> _selectedSchemas = [];
    private readonly Dictionary<XmlSchema, List<XmlSchema>> _dependencies = [];
    private long _elements;
    private long _occurrenceCost = 1;
    private bool _hasPatterns;
    private bool _hasPatternValues;

    internal async ValueTask ValidateAsync(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            var origin = "";
            if (context.Options.DocumentUri is { } documentUri)
            {
                context.Work(1L + 3L * documentUri.OriginalString.Length);
                origin = DocumentUriReference.ReinterpretsIpv4Host(documentUri.OriginalString, documentUri)
                    ? documentUri.OriginalString : DocumentUriReference.Serialize(documentUri);
            }
            var schema = await LoadAsync(bytes, origin, 1).ConfigureAwait(false);
            CheckDependencyDepth(schema, [], 1);
            context.Work(CompilationWork());
            var schemas = new XmlSchemaSet { XmlResolver = null };
            schemas.ValidationEventHandler += OnValidation;
            schemas.Add(schema);
            context.CancellationToken.ThrowIfCancellationRequested();
            schemas.Compile();
            context.CancellationToken.ThrowIfCancellationRequested();
            ValidationContext.Require(schemas.IsCompiled, "$", "xsd.compilation", "The XML Schema did not compile.");
        }
        catch (XmlException error)
        {
            throw new ValidationFailure(DocumentValidationStatus.Invalid,
                new(LinePath(error.LineNumber, error.LinePosition), "xml.syntax", "The document is not permitted well-formed XML (DTDs are prohibited)."));
        }
        catch (XmlSchemaException error)
        {
            throw new ValidationFailure(DocumentValidationStatus.Invalid,
                new(LinePath(error.LineNumber, error.LinePosition), "xsd.schema", error.Message));
        }
    }

    internal void ValidateEmbedded(IReadOnlyList<XElement> roots,
        IReadOnlyDictionary<XElement, XElement[]>? dependencies = null)
    {
        try
        {
            var schemas = new XmlSchemaSet { XmlResolver = null };
            schemas.ValidationEventHandler += OnValidation;
            var parsed = new Dictionary<XElement, XmlSchema>();
            foreach (var root in roots)
            {
                var bytes = Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting));
                context.Work(bytes.Length);
                Preflight(bytes, prepaid: true);
                using var stream = new MemoryStream(bytes, false);
                using var reader = XmlReader.Create(stream, Settings(embedded: true));
                var schema = XmlSchema.Read(reader, OnValidation);
                ValidationContext.Require(schema is not null, "$", "xsd.schema", "An XML Schema document is required.");
                if (schema.Includes.Count > 0 && dependencies is null)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "xsd.embedded_dependency",
                        "This embedded-schema policy does not resolve schema imports or includes.");
                }
                parsed.Add(root, schema);
            }
            context.Work(CompilationWork());
            foreach (var (root, schema) in parsed)
            {
                if (schema.Includes.Count == 0) { continue; }
                XElement[]? targets = null;
                ValidationContext.Require(dependencies is not null && dependencies.TryGetValue(root, out targets) &&
                    targets.Length == schema.Includes.Count, "$", "xsd.embedded_dependency",
                    "Each embedded schema dependency requires an explicitly resolved schema.");
                for (var index = 0; index < schema.Includes.Count; index++)
                {
                    ((XmlSchemaExternal)schema.Includes[index]).Schema = parsed[targets[index]];
                }
            }
            foreach (var schema in parsed.Values) { schemas.Add(schema); }
            context.CancellationToken.ThrowIfCancellationRequested();
            schemas.Compile();
            context.CancellationToken.ThrowIfCancellationRequested();
            ValidationContext.Require(schemas.IsCompiled, "$", "xsd.compilation", "The embedded XML Schemas did not compile.");
        }
        catch (XmlException error)
        {
            throw new ValidationFailure(DocumentValidationStatus.Invalid,
                new(LinePath(error.LineNumber, error.LinePosition), "xml.syntax",
                    "The embedded schema is not permitted well-formed XML (DTDs are prohibited)."));
        }
        catch (XmlSchemaException error)
        {
            throw new ValidationFailure(DocumentValidationStatus.Invalid,
                new(LinePath(error.LineNumber, error.LinePosition), "xsd.schema", error.Message));
        }
    }

    private async ValueTask<XmlSchema> LoadAsync(ReadOnlyMemory<byte> bytes, string uri, int depth, bool catalogOrigin = false)
    {
        context.Node(depth);
        var separator = catalogOrigin ? -1 : uri.IndexOf('#');
        var documentUri = separator < 0 ? uri : uri[..separator];
        var pointer = catalogOrigin ? null : XmlSchemaFragment.ParseReference(uri, context);
        var preflighted = false;
        if (!_containers.TryGetValue((documentUri, catalogOrigin), out var container))
        {
            context.Bytes(bytes.Length, "$");
            if (pointer is null) { Preflight(bytes); preflighted = true; }
            else { PreflightContainer(bytes); }
            using var stream = new MemoryStream(bytes.ToArray(), false);
            using var reader = XmlReader.Create(stream, Settings());
            context.Work(bytes.Length);
            container = XDocument.Load(reader, LoadOptions.SetLineInfo).Root!;
            _containers.Add((documentUri, catalogOrigin), container);
        }
        var root = pointer is null ? container : XmlSchemaFragment.Select(
            container, pointer, context, "$", "xsd.schema_fragment_duplicate");
        if (_selectedSchemas.TryGetValue((root, catalogOrigin), out var existing))
        {
            _schemas.Add((uri, catalogOrigin), existing);
            return existing;
        }
        var copy = pointer is null ? root : NamespaceComplete(root);
        if (!preflighted)
        {
            var selectedBytes = Encoding.UTF8.GetBytes(copy.ToString(SaveOptions.DisableFormatting));
            context.Work(selectedBytes.Length);
            Preflight(selectedBytes, prepaid: true);
        }
        using var schemaReader = copy.CreateReader();
        var schema = XmlSchema.Read(schemaReader, OnValidation);
        ValidationContext.Require(schema is not null, "$", "xsd.schema", "An XML Schema document is required.");
        _schemas.Add((uri, catalogOrigin), schema);
        _selectedSchemas.Add((root, catalogOrigin), schema);
        var targets = new List<XmlSchema>();
        _dependencies.Add(schema, targets);
        var declarations = root.Elements().Where(element => element.Name == XName.Get("import", Namespace) ||
            element.Name == XName.Get("include", Namespace) ||
            element.Name == XName.Get("redefine", Namespace)).ToArray();
        ValidationContext.Require(declarations.Length == schema.Includes.Count, "$", "xsd.schema",
            "Every schema dependency must correspond to its authored declaration.");
        for (var index = 0; index < schema.Includes.Count; index++)
        {
            context.Work();
            var external = (XmlSchemaExternal)schema.Includes[index];
            var reference = external.SchemaLocation;
            var catalog = false;
            if (string.IsNullOrEmpty(reference))
            {
                reference = external is XmlSchemaImport import ? import.Namespace : null;
                catalog = true;
            }
            if (string.IsNullOrEmpty(reference))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "reference.unresolved",
                    "An XML Schema import has no explicit location or namespace registration.");
            }
            if (catalog || !reference.StartsWith('#') ||
                declarations[index].AncestorsAndSelf().Any(static element =>
                    element.Attribute(XNamespace.Xml + "base") is { Value.Length: > 0 }))
            {
                context.MarkContextDependentReference();
            }
            var key = catalog ? reference : DependencyUri(declarations[index], reference, catalogOrigin ? "" : documentUri);
            if (!_schemas.TryGetValue((key, catalog), out var dependency))
            {
                var fragment = catalog ? -1 : key.IndexOf('#');
                var retrieval = fragment < 0 ? key : key[..fragment];
                var supplied = _containers.ContainsKey((retrieval, catalog)) ? ReadOnlyMemory<byte>.Empty :
                    await context.ResolveAsync(retrieval, "$").ConfigureAwait(false);
                dependency = await LoadAsync(supplied, key, depth + 1, catalog).ConfigureAwait(false);
            }
            external.Schema = dependency;
            targets.Add(dependency);
        }
        return schema;
    }

    private string DependencyUri(XElement declaration, string reference, string origin)
    {
        if (origin.Length != 0) { context.Work(1L + 3L * origin.Length); }
        Uri.TryCreate(origin, UriKind.Absolute, out var baseUri);
        var reinterpretedHost = baseUri is not null &&
            DocumentUriReference.ReinterpretsIpv4Host(origin, baseUri);
        var hasXmlBase = false;
        foreach (var element in declaration.AncestorsAndSelf().Reverse())
        {
            if (element.Attribute(XNamespace.Xml + "base") is { } xmlBase)
            {
                if (xmlBase.Value.Length == 0) { continue; }
                hasXmlBase = true;
                var value = Resolve(xmlBase.Value, baseUri, ref reinterpretedHost);
                if (!Uri.TryCreate(value, UriKind.Absolute, out baseUri))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "dependency.base",
                        "A relative XML base requires an absolute containing schema origin.");
                }
            }
        }
        var result = Resolve(reference, baseUri, ref reinterpretedHost, allowFragment: true);
        if (reinterpretedHost)
        {
            if (!hasXmlBase && origin.Length != 0 && reference.StartsWith('#'))
            {
                context.Work(1L + origin.Length + reference.Length);
                return origin + reference;
            }
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "reference.unresolved",
                "The schema dependency host cannot be represented without changing its authored identity.");
        }
        return result;

        string Resolve(string value, Uri? relativeTo, ref bool changedHost, bool allowFragment = false)
        {
            context.Work(1L + 4L * value.Length);
            var separator = value.IndexOf('#');
            var documentPart = allowFragment && separator >= 0 ? value[..separator] : value;
            if (allowFragment && separator >= 0)
            {
                var fragment = value[(separator + 1)..];
                ValidationContext.Require(Uri.IsWellFormedUriString("urn:schema-fragment#" + fragment, UriKind.Absolute),
                    "$", "dependency.uri", "A schema fragment must be well-formed URI-fragment data.");
                _ = XmlSchemaFragment.Parse(Uri.UnescapeDataString(fragment), context, "$", "xsd.schema_fragment");
            }
            ValidationContext.Require(!value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) &&
                !value.Contains('\\', StringComparison.Ordinal) &&
                (allowFragment || separator < 0) &&
                (documentPart.Length == 0 || Uri.IsWellFormedUriString(documentPart, UriKind.RelativeOrAbsolute)),
                "$", "dependency.uri", "A schema location must be a well-formed URI reference.");
            if (!value.StartsWith('/') && Uri.TryCreate(value, UriKind.Absolute, out var absolute))
            {
                changedHost = DocumentUriReference.ReinterpretsIpv4Host(value, absolute);
                return DocumentUriReference.Serialize(absolute);
            }
            if (relativeTo is null)
            {
                if (allowFragment && separator >= 0 && documentPart.Length == 0)
                {
                    return origin + value;
                }
                if (value.StartsWith('/'))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "dependency.base",
                        "A rooted schema location requires an absolute containing schema origin.");
                }
                return value;
            }
            ValidationContext.Require(DocumentUriReference.TryResolve(relativeTo, value, out var resolved), "$", "dependency.uri",
                "The schema dependency URI cannot be resolved against its containing base.");
            if (value.StartsWith("//", StringComparison.Ordinal))
            {
                changedHost = DocumentUriReference.ReinterpretsIpv4Host(value, resolved);
            }
            return DocumentUriReference.Serialize(resolved);
        }
    }

    private void PreflightContainer(ReadOnlyMemory<byte> bytes)
    {
        using var stream = new MemoryStream(bytes.ToArray(), false);
        using var reader = XmlReader.Create(stream, Settings());
        while (reader.Read())
        {
            context.Work();
            if (reader.NodeType != XmlNodeType.Element) { continue; }
            context.Node(reader.Depth + 1);
            for (var index = 0; index < reader.AttributeCount; index++) { context.Node(reader.Depth + 2); }
        }
    }

    private XElement NamespaceComplete(XElement root)
    {
        var copy = new XElement(root);
        var seen = new HashSet<XName>();
        foreach (var element in root.AncestorsAndSelf())
        {
            foreach (var attribute in element.Attributes())
            {
                context.Work();
                if (attribute.IsNamespaceDeclaration && seen.Add(attribute.Name))
                {
                    copy.SetAttributeValue(attribute.Name, attribute.Value);
                }
            }
        }
        return copy;
    }

    private void CheckDependencyDepth(XmlSchema schema, HashSet<XmlSchema> path, int depth)
    {
        context.Work();
        if (!path.Add(schema)) { return; }
        if (depth > context.Options.MaxDepth)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.depth",
                "The completed schema dependency graph exceeds the depth limit.");
        }
        foreach (var dependency in _dependencies[schema])
        {
            CheckDependencyDepth(dependency, path, depth + 1);
        }
        path.Remove(schema);
    }

    private void Preflight(ReadOnlyMemory<byte> bytes, bool prepaid = false)
    {
        using var stream = new MemoryStream(bytes.ToArray(), false);
        using var reader = XmlReader.Create(stream, Settings(embedded: prepaid));
        var sawRoot = false;
        var unionMembers = new Dictionary<int, long>();
        var choiceBranches = new Dictionary<int, long>();
        while (reader.Read())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.EndElement && unionMembers.Remove(reader.Depth, out var members))
            {
                ReserveExpansion(members, "union");
            }
            if (reader.NodeType == XmlNodeType.EndElement && choiceBranches.Remove(reader.Depth, out var branches))
            {
                ReserveExpansion(branches, "choice");
            }
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (prepaid) { context.Work(); }
            else { context.Node(reader.Depth + 1); }
            if (!sawRoot)
            {
                ValidationContext.Require(reader.LocalName == "schema" && reader.NamespaceURI == Namespace,
                    "$", "xsd.root", "The root must be the W3C XML Schema 'schema' element.");
                sawRoot = true;
            }
            _elements++;
            if (reader.NamespaceURI == Namespace)
            {
                if (reader.LocalName == "pattern")
                {
                    _hasPatterns = true;
                    PreflightPattern(reader.GetAttribute("value") ?? "");
                }
                if (reader.LocalName == "enumeration" ||
                    reader.LocalName is "element" or "attribute" &&
                    (reader.GetAttribute("default") is not null || reader.GetAttribute("fixed") is not null))
                {
                    _hasPatternValues = true;
                }
                if (_hasPatterns && _hasPatternValues)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "xsd.pattern_value_unsupported",
                        "Schemas combining patterns with enumerations or default/fixed values require unqualified pattern matching.");
                }
                var minimum = Occurrence(reader.GetAttribute("minOccurs"), allowUnbounded: false);
                var maximum = Occurrence(reader.GetAttribute("maxOccurs"), allowUnbounded: true);
                _occurrenceCost *= Math.Max(1, Math.Max(minimum, maximum));
                if (reader.LocalName == "complexContent")
                {
                    ReserveExpansion(2, "base/local content composition");
                }
                if (reader.LocalName == "redefine")
                {
                    ReserveExpansion(2, "schema redefinition composition");
                }
                if (reader.LocalName is "group" or "attributeGroup" && reader.GetAttribute("ref") is not null)
                {
                    ReserveExpansion(2, "named group reference");
                }
                if (reader.LocalName is "selector" or "field")
                {
                    var length = (reader.GetAttribute("xpath")?.Length ?? 0) + 1L;
                    if (length > context.Options.MaxWork / length)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.work",
                            "XML Schema identity XPath compilation exceeds the conservative text budget.");
                    }
                    context.Work(length * length);
                }
                if (reader.LocalName is "element" or "choice" or "sequence" or "any" or "group" &&
                    choiceBranches.ContainsKey(reader.Depth - 1))
                {
                    choiceBranches[reader.Depth - 1]++;
                }
                if (reader.LocalName == "choice" && !reader.IsEmptyElement)
                {
                    choiceBranches.Add(reader.Depth, 0);
                }
                if (reader.LocalName == "simpleType" && unionMembers.ContainsKey(reader.Depth - 1))
                {
                    unionMembers[reader.Depth - 1]++;
                }
                if (reader.LocalName == "union")
                {
                    var text = reader.GetAttribute("memberTypes") ?? "";
                    context.Work(text.Length + 1L);
                    long count = 0;
                    var inToken = false;
                    foreach (var character in text)
                    {
                        if (character is ' ' or '\t' or '\r' or '\n') { inToken = false; }
                        else if (!inToken) { count++; inToken = true; }
                    }
                    if (reader.IsEmptyElement) { ReserveExpansion(count, "union"); }
                    else { unionMembers.Add(reader.Depth, count); }
                }
            }
            for (var i = 0; i < reader.AttributeCount; i++)
            {
                if (prepaid) { context.Work(); }
                else { context.Node(reader.Depth + 2); }
            }
        }
        ValidationContext.Require(sawRoot, "$", "xsd.root", "An XML Schema root is required.");

    }

    private void ReserveExpansion(long members, string construct)
    {
        if (members > context.Options.MaxWork / _occurrenceCost)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.work",
                $"XML Schema {construct} expansion exceeds the compilation budget.");
        }
        _occurrenceCost *= Math.Max(1, members);
    }

    private void PreflightPattern(string text)
    {
        var length = text.Length + 1L;
        if (length > context.Options.MaxWork / length)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.work",
                "XML Schema pattern compilation exceeds the conservative text budget.");
        }
        context.Work(length * length);
        var index = 0;
        Expression(1);
        Require(index == text.Length);

        void Require(bool condition) => ValidationContext.Require(condition, "$", "xsd.schema",
            "The pattern must use XML Schema 1.0 regular-expression grammar.");

        void Depth(int depth)
        {
            context.Work();
            if (depth > context.Options.MaxDepth)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.depth",
                    "XML Schema pattern nesting exceeds the depth limit.");
            }
        }

        void Expression(int depth)
        {
            Depth(depth);
            while (index < text.Length && text[index] != ')')
            {
                context.Work();
                if (text[index] == '|') { index++; continue; }
                var character = text[index++];
                switch (character)
                {
                    case '(':
                        Expression(depth + 1);
                        Require(index < text.Length && text[index++] == ')');
                        break;
                    case '[':
                        CharacterClass(depth + 1);
                        break;
                    case '\\':
                        Escape();
                        break;
                    default:
                        Require(character is not ('?' or '*' or '+' or '{' or '}' or ']'));
                        break;
                }
                if (index < text.Length && text[index] is '?' or '*' or '+') { index++; }
                else if (index < text.Length && text[index] == '{')
                {
                    index++;
                    var minimum = Quantity();
                    var maximum = minimum;
                    if (index < text.Length && text[index] == ',')
                    {
                        index++;
                        maximum = index < text.Length && text[index] == '}' ? minimum : Quantity();
                    }
                    Require(index < text.Length && text[index++] == '}' && maximum >= minimum);
                    ReserveExpansion(Math.Max(minimum, maximum), "pattern repetition");
                }
            }
        }

        long Quantity()
        {
            var start = index;
            while (index < text.Length && text[index] is >= '0' and <= '9') { index++; }
            Require(index > start);
            return Occurrence(text[start..index], allowUnbounded: false);
        }

        void CharacterClass(int depth)
        {
            Depth(depth);
            if (index < text.Length && text[index] == '^') { index++; }
            var members = 0;
            while (index < text.Length && text[index] != ']')
            {
                context.Work();
                if (members > 0 && text[index] == '-' && index + 1 < text.Length && text[index + 1] == '[')
                {
                    index += 2;
                    CharacterClass(depth + 1);
                    Require(index < text.Length && text[index] == ']');
                    break;
                }
                if (text[index] == '-')
                {
                    Require(members == 0 || index + 1 < text.Length && text[index + 1] == ']');
                    index++;
                }
                else
                {
                    var single = ClassUnit();
                    if (index + 1 < text.Length && text[index] == '-' && text[index + 1] is not (']' or '['))
                    {
                        index++;
                        Require(single && ClassUnit());
                    }
                }
                members++;
            }
            Require(members > 0 && index < text.Length && text[index++] == ']');
        }

        bool ClassUnit()
        {
            Require(index < text.Length);
            var character = text[index++];
            Require(character is not ('[' or ']' or '-'));
            return character != '\\' || Escape();
        }

        bool Escape()
        {
            Require(index < text.Length);
            var character = text[index++];
            if (character is 'p' or 'P')
            {
                Require(index < text.Length && text[index++] == '{');
                var start = index;
                while (index < text.Length && text[index] != '}') { index++; }
                Require(index > start && index < text.Length && text[start..index] != "Cs");
                var property = text[start..index];
                var category = property is "L" or "Lu" or "Ll" or "Lt" or "Lm" or "Lo" or
                    "M" or "Mn" or "Mc" or "Me" or "N" or "Nd" or "Nl" or "No" or
                    "P" or "Pc" or "Pd" or "Ps" or "Pe" or "Pi" or "Pf" or "Po" or
                    "Z" or "Zs" or "Zl" or "Zp" or "S" or "Sm" or "Sc" or "Sk" or "So" or
                    "C" or "Cc" or "Cf" or "Co" or "Cn";
                var block = property.StartsWith("Is", StringComparison.Ordinal) && property.Length > 2;
                foreach (var nameCharacter in property.AsSpan(Math.Min(2, property.Length)))
                {
                    block &= nameCharacter is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-';
                }
                Require(category || block);
                index++;
                return false;
            }
            Require("nrt\\|.?*+(){}-[]^sSdDwWiIcC".Contains(character, StringComparison.Ordinal));
            return !"sSdDwWiIcC".Contains(character, StringComparison.Ordinal);
        }
    }

    private long Occurrence(string? text, bool allowUnbounded)
    {
        if (text is null) { return 1; }
        context.Work(text.Length + 1L);
        var value = text.AsSpan().Trim(" \t\r\n");
        if (allowUnbounded && value.SequenceEqual("unbounded")) { return 1; }
        var negative = value.Length > 0 && value[0] == '-';
        if (value.Length > 0 && value[0] is '+' or '-') { value = value[1..]; }
        ValidationContext.Require(value.Length > 0, "$", "xsd.schema",
            "Schema occurrence values must be nonnegative integers or permitted unbounded values.");
        var limit = context.Options.MaxWork / _occurrenceCost;
        long result = 0;
        var exceeded = false;
        var nonzero = false;
        foreach (var character in value)
        {
            ValidationContext.Require(character is >= '0' and <= '9', "$", "xsd.schema",
                "Schema occurrence values must use XML Schema integer syntax.");
            var digit = character - '0';
            nonzero |= digit != 0;
            if (result > limit / 10 || result == limit / 10 && digit > limit % 10)
            {
                exceeded = true;
            }
            else if (!exceeded) { result = result * 10 + digit; }
        }
        ValidationContext.Require(!negative || !nonzero, "$", "xsd.schema",
            "Schema occurrence values cannot be negative.");
        if (exceeded)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.work",
                "XML Schema occurrence expansion exceeds the compilation budget.");
        }
        return result;
    }

    private long CompilationWork()
    {
        var remaining = context.Options.MaxWork / _occurrenceCost;
        if (_elements > remaining / Math.Max(1, _elements))
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$", "limit.work",
                "XML Schema compilation exceeds the conservative structural budget.");
        }
        return _elements * _elements * _occurrenceCost;
    }

    internal XmlReaderSettings Settings(bool embedded = false) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = embedded ? context.Options.MaxWork : context.Options.MaxDocumentBytes,
        MaxCharactersFromEntities = 1_024,
        IgnoreComments = true,
    };

    private static void OnValidation(object? sender, ValidationEventArgs args)
        => ValidationContext.Fail(args.Severity == XmlSeverityType.Error
            ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Indeterminate,
            LinePath(args.Exception.LineNumber, args.Exception.LinePosition),
            args.Severity == XmlSeverityType.Error ? "xsd.schema" : "xsd.unresolved", args.Message);

    private static string LinePath(int line, int position)
        => string.Create(CultureInfo.InvariantCulture, $"$/line/{line}/column/{position}");
}
