// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static XRegistry.Validation.ValidationContext;

namespace XRegistry.Validation;

public static partial class ApiOperationDocumentResolver
{
    private sealed partial class SmithyIdlSyntax(ValidationContext budget)
    {
        private readonly JsonObject _shapes = new();
        private readonly JsonObject _metadata = new();
        private readonly Dictionary<string, string> _uses = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(JsonObject Node, string Reference)> _references = [];
        private readonly List<(string Target, JsonObject Traits)> _applications = [];
        private readonly Dictionary<string, SmithyIdlBinding> _bindings = new(StringComparer.Ordinal);
        private readonly List<(JsonObject Traits, List<IdlTrait> Entries)> _traitBlocks = [];
        private readonly Dictionary<JsonNode, string> _syntacticNames = new(ReferenceEqualityComparer.Instance);
        private readonly record struct IdlTrait(string Name, JsonNode? Value, bool Omitted);
        private string _source = "";
        private string _namespace = "";
        private string _inputSuffix = "Input";
        private string _outputSuffix = "Output";
        private string _token = "";
        private string? _documentation;
        private int _position;

        internal JsonDocument Read(ReadOnlyMemory<byte> bytes, RegistryDocumentTextEncoding encoding)
        {
            var version = Parse(bytes, encoding);
            ResolveNames(_shapes.ContainsKey, id => IsSmithyListShape(_shapes[id]));
            var inheritedApplications = new JsonObject();
            ApplyTraits(_shapes, inheritedApplications);
            FlattenSmithyMixins(_shapes, inheritedApplications, _bindings, budget);
            var model = new JsonObject { ["smithy"] = version, ["shapes"] = _shapes };
            if (_metadata.Count > 0) { model.Add("metadata", _metadata); }
            return budget.ReadTransformedJson(Encoding.UTF8.GetBytes(model.ToJsonString()));
        }

        internal JsonObject Shapes => _shapes;
        internal JsonObject Metadata => _metadata;
        internal IReadOnlyDictionary<string, SmithyIdlBinding> Bindings => _bindings;

        internal string Parse(ReadOnlyMemory<byte> bytes, RegistryDocumentTextEncoding encoding)
        {
            budget.Bytes(bytes.Length, "$");
            Require(encoding.TryDecode(bytes.Span, out var text), "$", "smithy.encoding",
                "The Smithy IDL is not valid in its declared encoding.");
            _source = text;
            Next();
            var version = "2.0";
            var controls = new HashSet<string>(StringComparer.Ordinal);
            while (_token.StartsWith('$'))
            {
                var directive = _token;
                if (directive is "$version" or "$operationInputSuffix" or "$operationOutputSuffix")
                {
                    Require(controls.Add(directive), "$", directive == "$version" ? "document.smithy_version" : "smithy.syntax",
                        "A recognized Smithy control directive cannot appear twice.");
                }
                Next();
                Expect(":");
                if (directive == "$version")
                {
                    version = StringValue();
                    Require(version is "2" or "2.0", "$", "document.smithy_version", "Smithy IDL requires version '2' or '2.0'.");
                }
                else if (directive == "$operationInputSuffix") { _inputSuffix = StringValue(); }
                else if (directive == "$operationOutputSuffix") { _outputSuffix = StringValue(); }
                else { _ = NodeValue(); }
            }
            while (Take("metadata"))
            {
                var name = _token.StartsWith('"') ? StringValue() : SimpleName();
                Expect("=");
                MergeSmithyMetadataValue(_metadata, name, NodeValue(), budget);
            }
            if (_token.Length == 0) { return version; }
            Expect("namespace");
            _namespace = Name();
            Require(IsSmithyShapeId(_namespace + "#Example"), "$", "document.shape_id", "The Smithy namespace is invalid.");
            while (Take("use"))
            {
                var target = Name();
                Require(IsSmithyShapeId(target), "$", "document.shape_id", "A Smithy use statement requires an absolute root shape ID.");
                var simple = target[(target.IndexOf('#') + 1)..];
                Require(_uses.TryAdd(simple, target), "$", "smithy.use", "Smithy use aliases must be distinct.");
            }
            while (_token.Length > 0)
            {
                if (Take("apply")) { Application(); }
                else { Shape(); }
            }
            return version;
        }

        internal void ResolveNames(Func<string, bool> containsShape, Func<string, bool> isListShape)
        {
            if (_syntacticNames.Count > 0)
            {
                RewriteNode(_shapes);
                foreach (var (_, traits) in _applications) { RewriteNode(traits); }
            }
            foreach (var (traits, entries) in _traitBlocks)
            {
                foreach (var (name, authoredValue, omitted) in entries)
                {
                    var target = ResolveId(name, containsShape, allowTraitPrelude: true);
                    var list = IsSmithyPreludeListTrait(target) || isListShape(target);
                    var value = authoredValue;
                    if (omitted)
                    {
                        value = list ? new JsonArray() : new JsonObject();
                    }
                    else if (_syntacticNames.Count > 0)
                    {
                        if (value is not null && _syntacticNames.TryGetValue(value, out var syntacticName))
                        {
                            value = JsonValue.Create(ResolveNodeId(syntacticName, containsShape));
                        }
                        else { RewriteNode(value); }
                    }
                    if (!traits.TryGetPropertyValue(target, out var previous)) { traits.Add(target, value); }
                    else if (list && previous is JsonArray oldList && value is JsonArray newList)
                    {
                        AppendSmithyArray(oldList, newList, budget);
                    }
                    else
                    {
                        Require(JsonNode.DeepEquals(previous, value), "$", "smithy.syntax",
                            "Repeated Smithy traits cannot assign conflicting values to the same trait.");
                    }
                }
            }
            foreach (var (node, reference) in _references)
            {
                node.Add("target", ResolveId(reference, containsShape));
            }
            void RewriteNode(JsonNode? node)
            {
                budget.Work();
                if (node is JsonObject obj)
                {
                    List<(string Key, string Name)>? changes = null;
                    foreach (var (key, child) in obj)
                    {
                        if (child is not null && _syntacticNames.TryGetValue(child, out var name))
                        {
                            (changes ??= []).Add((key, ResolveNodeId(name, containsShape)));
                        }
                        else { RewriteNode(child); }
                    }
                    if (changes is null) { return; }
                    foreach (var (key, name) in changes) { obj[key] = name; }
                }
                else if (node is JsonArray array)
                {
                    for (var index = 0; index < array.Count; index++)
                    {
                        var child = array[index];
                        if (child is not null && _syntacticNames.TryGetValue(child, out var name))
                        {
                            array[index] = ResolveNodeId(name, containsShape);
                        }
                        else { RewriteNode(child); }
                    }
                }
            }
        }

        private string ResolveId(string reference, Func<string, bool> containsShape, bool allowTraitPrelude = false)
        {
            budget.Work(reference.Length + 1L);
            var local = _namespace + "#" + reference;
            var prelude = "smithy.api#" + reference;
            string target;
            if (reference.Contains('#')) { target = reference; }
            else if (_uses.TryGetValue(reference, out var imported))
            {
                Require(imported.EndsWith("#" + reference, StringComparison.Ordinal), "$", "smithy.use",
                    "A Smithy shape reference must use the exact alias spelling.");
                target = imported;
            }
            else if (containsShape(local)) { target = local; }
            else { target = SmithyPreludeKind(prelude) is not null || allowTraitPrelude && IsSupportedPreludeTrait(prelude) ? prelude : local; }
            Require(IsSmithyShapeId(target), "$", "document.shape_id", "A Smithy reference must identify a root shape.");
            return target;
        }

        private string ResolveNodeId(string name, Func<string, bool> containsShape)
        {
            var separator = name.IndexOf('$');
            var root = separator < 0 ? name : name[..separator];
            var id = _namespace.Length == 0
                ? (root.Contains('#') ? root : "smithy.api#" + root)
                : ResolveId(root, containsShape, allowTraitPrelude: true);
            Require(IsSmithyShapeId(id), "$", "document.shape_id", "A Smithy syntactic shape ID is invalid.");
            return separator < 0 ? id : id + name[separator..];
        }

        private void Application()
        {
            var target = Name();
            if (Take("{"))
            {
                var traits = Traits(includeDocumentation: false);
                Expect("}");
                if (traits is not null) { _applications.Add((target, traits)); }
            }
            else
            {
                var traits = Traits(single: true, includeDocumentation: false);
                Require(traits is not null, "$", "smithy.syntax", "A Smithy apply statement requires a trait or trait block.");
                _applications.Add((target, traits));
            }
        }

        internal void ApplyTraits(JsonObject shapes, JsonObject inheritedApplications)
        {
            foreach (var (target, traits) in _applications)
            {
                var separator = target.IndexOf('$');
                var id = ResolveId(separator < 0 ? target : target[..separator], shapes.ContainsKey);
                var member = separator < 0 ? null : target[(separator + 1)..];
                ApplySmithyTraits(shapes, id, member, traits, inheritedApplications, budget);
            }
        }

        private void Shape()
        {
            var traits = Traits();
            var kind = Name();
            if (kind is not ("operation" or "service" or "resource" or "enum" or "intEnum" or
                "structure" or "union" or "list" or "map" or "blob" or "boolean" or "string" or
                "byte" or "short" or "integer" or "long" or "float" or "double" or "bigInteger" or "bigDecimal" or "timestamp" or "document"))
            {
                OutsideSubset();
            }
            var simple = SimpleName();
            var shape = AddShape(simple, kind, traits);
            ReadResourceBinding(simple, kind);
            ReadMixins(shape);
            if (kind is not ("operation" or "service" or "resource" or "enum" or "intEnum" or
                "structure" or "union" or "list" or "map")) { return; }
            Expect("{");
            if (kind is "enum" or "intEnum")
            {
                EnumMembers(shape);
                return;
            }
            if (kind is "service" or "resource")
            {
                EntityProperties(shape, kind);
                return;
            }
            if (kind == "operation")
            {
                while (!Take("}"))
                {
                    var slot = SimpleName();
                    Require(slot is "input" or "output" or "errors", "$", "smithy.syntax", "The Smithy operation slot is invalid.");
                    Require(!shape.ContainsKey(slot), "$", "smithy.syntax", "A Smithy operation slot cannot appear twice.");
                    if (slot != "errors" && Take(":="))
                    {
                        shape.Add(slot, InlineStructure(simple, slot));
                    }
                    else
                    {
                        Expect(":");
                        shape.Add(slot, slot == "errors" ? ReferenceList() : Reference());
                    }
                    _ = Take(",");
                }
                return;
            }
            ShapeMembers(shape, kind, simple);
        }

        private void EnumMembers(JsonObject shape)
        {
            var members = new JsonObject();
            shape.Add("members", members);
            while (!Take("}"))
            {
                var traits = Traits();
                var name = SimpleName();
                if (Take("="))
                {
                    traits ??= new();
                    AddNode(traits, "smithy.api#enumValue", NodeValue());
                }
                var member = new JsonObject { ["target"] = "smithy.api#Unit" };
                if (traits is not null) { member.Add("traits", traits); }
                AddNode(members, name, member);
                _ = Take(",");
            }
        }

        private void EntityProperties(JsonObject shape, string kind)
        {
            while (!Take("}"))
            {
                var name = SimpleName();
                Expect(":");
                JsonNode? value;
                if (name is "operations" or "resources" ||
                    kind == "service" && name == "errors" || kind == "resource" && name == "collectionOperations")
                {
                    value = ReferenceList();
                }
                else if (kind == "resource" && name is "create" or "put" or "read" or "update" or "delete" or "list")
                {
                    value = Reference();
                }
                else if (kind == "resource" && name is "identifiers" or "properties")
                {
                    var fields = new JsonObject();
                    Expect("{");
                    while (!Take("}"))
                    {
                        var field = SimpleName();
                        Expect(":");
                        AddNode(fields, field, Reference());
                        _ = Take(",");
                    }
                    value = fields;
                }
                else if (kind == "service" && name == "version")
                {
                    value = JsonValue.Create(StringValue());
                }
                else if (kind == "service" && name == "rename")
                {
                    value = NodeValue();
                }
                else
                {
                    OutsideSubset();
                    return;
                }
                AddNode(shape, name, value);
                _ = Take(",");
            }
        }

        private JsonObject AddShape(string name, string kind, JsonObject? traits)
        {
            Require(!_uses.ContainsKey(name), "$", "smithy.use", "An imported alias conflicts with a local Smithy shape.");
            var id = _namespace + "#" + name;
            Require(IsSmithyShapeId(id) && !_shapes.ContainsKey(id), "$", "document.shape_id",
                "Smithy shape IDs must be valid and distinct.");
            var shape = new JsonObject { ["type"] = kind };
            if (traits is not null) { shape.Add("traits", traits); }
            _shapes.Add(id, shape);
            return shape;
        }

        private JsonObject InlineStructure(string operation, string slot)
        {
            var traits = Traits() ?? new JsonObject();
            var direction = "smithy.api#" + slot;
            if (!traits.ContainsKey(direction)) { traits.Add(direction, new JsonObject()); }
            var name = operation + (slot == "input" ? _inputSuffix : _outputSuffix);
            var shape = AddShape(name, "structure", traits);
            ReadResourceBinding(name, "structure");
            ReadMixins(shape);
            Expect("{");
            ShapeMembers(shape, "structure", name);
            return new JsonObject { ["target"] = _namespace + "#" + name };
        }

        private void ShapeMembers(JsonObject shape, string kind, string simpleName)
        {
            var members = kind is "structure" or "union" ? new JsonObject() : shape;
            if (!ReferenceEquals(members, shape)) { shape.Add("members", members); }
            while (!Take("}"))
            {
                var memberTraits = Traits();
                string name;
                JsonObject member;
                if (_token.StartsWith('$'))
                {
                    if (kind is not ("structure" or "union")) { OutsideSubset(); }
                    name = _token[1..];
                    Next();
                    GetBinding(simpleName).ElidedMembers.Add(name);
                    member = new JsonObject();
                }
                else
                {
                    name = SimpleName();
                    Expect(":");
                    member = Reference();
                }
                if (Take("="))
                {
                    if (kind != "structure") { OutsideSubset(); }
                    memberTraits ??= new();
                    AddNode(memberTraits, "smithy.api#default", NodeValue());
                }
                if (memberTraits is not null) { member.Add("traits", memberTraits); }
                Require(!members.ContainsKey(name) && (kind is not ("list" or "map") ||
                    (kind == "list" ? name == "member" : name is "key" or "value")), "$", "smithy.syntax",
                    "The Smithy member name is invalid or duplicated.");
                members.Add(name, member);
                _ = Take(",");
            }
        }

        private JsonObject? Traits(bool single = false, bool includeDocumentation = true)
        {
            JsonObject? traits = includeDocumentation && _documentation is not null
                ? new JsonObject { ["smithy.api#documentation"] = _documentation } : null;
            List<IdlTrait>? entries = null;
            while (Take("@"))
            {
                var name = Name();
                var value = TraitValue(out var omitted);
                (entries ??= []).Add(new(name, value, omitted));
                if (single) { break; }
            }
            if (entries is not null)
            {
                traits ??= new();
                _traitBlocks.Add((traits, entries));
            }
            return traits;
        }

        private static bool IsSupportedPreludeTrait(string trait) =>
            trait is "smithy.api#error" or "smithy.api#required" or "smithy.api#input" or "smithy.api#output" or
                "smithy.api#createsResources" or "smithy.api#putsResources" or "smithy.api#readsResources" or
                "smithy.api#updatesResources" or "smithy.api#deletesResources" or
                "smithy.api#documentation" or "smithy.api#default" or "smithy.api#http" or "smithy.api#httpLabel" or
                "smithy.api#httpHeader" or "smithy.api#httpQuery" or "smithy.api#httpPayload" or
                "smithy.api#httpError" or "smithy.api#readonly" or "smithy.api#idempotent" or "smithy.api#deprecated" or
                "smithy.api#range" or "smithy.api#length" or "smithy.api#pattern" or "smithy.api#jsonName" or
                "smithy.api#enumValue" or "smithy.api#tags" or "smithy.api#mixin" or "smithy.api#private" or
                "smithy.api#trait" or "smithy.api#addedDefault" or "smithy.api#auth" or "smithy.api#authDefinition" or
                "smithy.api#clientOptional" or "smithy.api#endpoint" or "smithy.api#enum" or "smithy.api#eventHeader" or
                "smithy.api#eventPayload" or "smithy.api#examples" or "smithy.api#externalDocumentation" or
                "smithy.api#hostLabel" or "smithy.api#httpChecksumRequired" or "smithy.api#httpPrefixHeaders" or
                "smithy.api#httpQueryParams" or "smithy.api#httpResponseCode" or "smithy.api#idempotencyToken" or
                "smithy.api#idRef" or "smithy.api#internal" or "smithy.api#longPoll" or "smithy.api#mediaType" or
                "smithy.api#nestedProperties" or "smithy.api#noReplace" or "smithy.api#notProperty" or
                "smithy.api#optionalAuth" or "smithy.api#paginated" or
                "smithy.api#property" or "smithy.api#protocolDefinition" or "smithy.api#recommended" or
                "smithy.api#references" or "smithy.api#resourceIdentifier" or "smithy.api#requestCompression" or
                "smithy.api#requiresLength" or "smithy.api#retryable" or
                "smithy.api#sensitive" or "smithy.api#since" or "smithy.api#sparse" or "smithy.api#streaming" or
                "smithy.api#suppress" or "smithy.api#timestampFormat" or "smithy.api#title" or "smithy.api#traitValidators" or
                "smithy.api#uniqueItems" or "smithy.api#unitType" or "smithy.api#unstable" or "smithy.api#xmlAttribute" or
                "smithy.api#xmlFlattened" or "smithy.api#xmlName" or "smithy.api#xmlNamespace";

        private JsonNode? TraitValue(out bool omitted)
        {
            omitted = !Take("(") || Take(")");
            if (omitted) { return null; }
            if (IsName(_token) || _token.StartsWith('"'))
            {
                var first = _token;
                Next();
                if (Take(":"))
                {
                    var fields = new JsonObject();
                    AddNode(fields, NodeKey(first), NodeValue());
                    ReadNodeProperties(fields, ")");
                    return fields;
                }
                var atom = NodeAtom(first);
                Expect(")");
                return atom;
            }
            var value = NodeValue();
            Expect(")");
            return value;
        }

        private JsonNode? NodeValue(int depth = 1)
        {
            budget.Node(depth);
            if (Take("{"))
            {
                var result = new JsonObject();
                ReadNodeProperties(result, "}", depth);
                return result;
            }
            if (Take("["))
            {
                var result = new JsonArray();
                while (!Take("]"))
                {
                    result.Add(NodeValue(depth + 1));
                    _ = Take(",");
                }
                return result;
            }
            var token = _token;
            Next();
            return NodeAtom(token);
        }

        private void ReadNodeProperties(JsonObject node, string end, int depth = 1)
        {
            _ = Take(",");
            while (!Take(end))
            {
                var key = NodeKey(_token);
                Next();
                Expect(":");
                AddNode(node, key, NodeValue(depth + 1));
                _ = Take(",");
            }
        }

        private static string NodeKey(string token)
        {
            if (token.StartsWith('"'))
            {
                Require(!token.StartsWith("\"\"\"", StringComparison.Ordinal), "$", "smithy.syntax",
                    "A Smithy text block cannot be an object key.");
                return DecodeString(token);
            }
            Require(IsName(token) && !token.Contains('.') && !token.Contains('#') && !token.Contains('$'), "$", "smithy.syntax",
                "A Smithy node key must be quoted text or a simple identifier.");
            return token;
        }

        private JsonNode? NodeAtom(string token)
        {
            if (token.StartsWith('"')) { return JsonValue.Create(DecodeString(token)); }
            if (token == "null") { return null; }
            if (token is "true" or "false") { return JsonValue.Create(token == "true"); }
            if (IsName(token))
            {
                if (_namespace.Length == 0) { return JsonValue.Create(ResolveNodeId(token, static _ => false)); }
                var name = JsonValue.Create(token);
                _syntacticNames.Add(name, token);
                return name;
            }
            Require(token.Length > 0 && (char.IsAsciiDigit(token[0]) || token[0] == '-'), "$", "smithy.syntax",
                "A Smithy node value is required.");
            return JsonNode.Parse(token);
        }

        private static void AddNode(JsonObject node, string key, JsonNode? value)
        {
            Require(!node.ContainsKey(key), "$", "smithy.syntax", "A Smithy node key cannot appear twice.");
            node.Add(key, value);
        }

        private JsonObject Reference()
        {
            var node = new JsonObject();
            _references.Add((node, Name()));
            return node;
        }

        private JsonArray ReferenceList()
        {
            Expect("[");
            var array = new JsonArray();
            while (!Take("]"))
            {
                array.Add((JsonNode)Reference());
                _ = Take(",");
            }
            return array;
        }

        private void ReadMixins(JsonObject shape)
        {
            if (Take("with")) { shape.Add("mixins", ReferenceList()); }
        }

        private void ReadResourceBinding(string name, string kind)
        {
            if (!Take("for")) { return; }
            Require(kind == "structure", "$", "smithy.resource_binding", "Only a Smithy structure can bind a resource.");
            GetBinding(name).Resource = Reference();
        }

        private SmithyIdlBinding GetBinding(string name)
        {
            var id = _namespace + "#" + name;
            if (_bindings.TryGetValue(id, out var binding)) { return binding; }
            binding = new SmithyIdlBinding();
            _bindings.Add(id, binding);
            return binding;
        }

        private string SimpleName()
        {
            var value = Name();
            Require(!value.Contains('.') && !value.Contains('#') && !value.Contains('$'), "$", "document.shape_id",
                "A simple Smithy identifier is required.");
            return value;
        }

        private string Name()
        {
            Require(IsName(_token), "$", "smithy.syntax",
                "A Smithy identifier or shape ID is required.");
            var value = _token;
            Next();
            return value;
        }

        private static bool IsName(string token) => token.Length > 0 && (token[0] == '_' || char.IsAsciiLetter(token[0]));

        private string StringValue()
        {
            Require(_token.StartsWith('"'), "$", "smithy.syntax", "A Smithy quoted string is required.");
            var value = DecodeString(_token);
            Next();
            return value;
        }

        private static string DecodeString(string token)
        {
            var content = token.StartsWith("\"\"\"", StringComparison.Ordinal)
                ? NormalizeTextBlock(token)
                : token[1..^1].Replace("\r\n", "\n", StringComparison.Ordinal);
            var output = new StringBuilder(content.Length);
            for (var index = 0; index < content.Length; index++)
            {
                var c = content[index];
                if (c != '\\')
                {
                    Require(c >= ' ' || c is '\t' or '\n', "$", "smithy.syntax",
                        "A Smithy string contains an invalid literal character.");
                    output.Append(c);
                    continue;
                }
                Require(++index < content.Length, "$", "smithy.syntax", "The Smithy string ends inside an escape.");
                var escaped = content[index];
                switch (escaped)
                {
                    case '\n' or '\r': break;
                    case '"' or '\\' or '/': output.Append(escaped); break;
                    case 'b': output.Append('\b'); break;
                    case 'f': output.Append('\f'); break;
                    case 'n': output.Append('\n'); break;
                    case 'r': output.Append('\r'); break;
                    case 't': output.Append('\t'); break;
                    case 'u':
                        Require(index + 4 < content.Length, "$", "smithy.syntax", "A Smithy Unicode escape needs four hexadecimal digits.");
                        Require(ushort.TryParse(content.AsSpan(index + 1, 4), NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture, out var value), "$", "smithy.syntax",
                            "A Smithy Unicode escape contains a non-hexadecimal digit.");
                        output.Append((char)value);
                        index += 4;
                        break;
                    default:
                        Fail(DocumentValidationStatus.Invalid, "$", "smithy.syntax", "The Smithy string contains an invalid escape.");
                        break;
                }
            }
            for (var index = 0; index < output.Length; index++)
            {
                if (!char.IsSurrogate(output[index])) { continue; }
                Require(index + 1 < output.Length && char.IsSurrogatePair(output[index], output[index + 1]), "$",
                    "smithy.syntax", "A Smithy string contains an unpaired Unicode surrogate.");
                index++;
            }
            return output.ToString();
        }

        private static string NormalizeTextBlock(string token)
        {
            var firstBreak = token.IndexOf('\n');
            var content = token[(firstBreak + 1)..^3].Replace("\r\n", "\n", StringComparison.Ordinal);
            var lines = content.Split('\n');
            var indent = int.MaxValue;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var spaces = 0;
                while (spaces < line.Length && line[spaces] == ' ') { spaces++; }
                if (line.AsSpan(spaces).IndexOfAnyExcept(' ', '\t') >= 0 || i == lines.Length - 1)
                {
                    indent = Math.Min(indent, spaces);
                }
            }
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var spaces = 0;
                while (spaces < line.Length && spaces < indent && line[spaces] == ' ') { spaces++; }
                lines[i] = line[spaces..].TrimEnd(' ');
            }
            return string.Join('\n', lines);
        }

        private void Expect(string token) => Require(Take(token), "$", "smithy.syntax", $"The Smithy IDL requires '{token}'.");

        private bool Take(string token)
        {
            if (_token != token) { return false; }
            Next();
            return true;
        }

        private void Next()
        {
            _documentation = null;
            StringBuilder? documentation = null;
            while (_position < _source.Length)
            {
                if (_source.AsSpan(_position).StartsWith("\"\"\"", StringComparison.Ordinal))
                {
                    ReadTextBlock();
                    _documentation = documentation?.ToString();
                    return;
                }
                var match = Lexeme().Match(_source, _position);
                Require(match.Success, "$", "smithy.syntax", "The Smithy IDL contains an invalid or unterminated token.");
                budget.Work(match.Length);
                _position += match.Length;
                if (match.Groups["doc"].Success)
                {
                    if (!StartsDocumentationLine(match.Index)) { documentation = null; continue; }
                    var content = _source.AsSpan(match.Index + 3, match.Length - 3);
                    if (content.StartsWith(" ", StringComparison.Ordinal)) { content = content[1..]; }
                    if (documentation is null) { documentation = new StringBuilder(); }
                    else { documentation.Append('\n'); }
                    documentation.Append(content);
                    continue;
                }
                if (match.Groups["skip"].Success)
                {
                    if (documentation is not null)
                    {
                        var skipped = _source.AsSpan(match.Index, match.Length);
                        var firstBreak = skipped.IndexOf('\n');
                        if (skipped.StartsWith("//", StringComparison.Ordinal) ||
                            firstBreak >= 0 && skipped[(firstBreak + 1)..].Contains('\n'))
                        {
                            documentation = null;
                        }
                    }
                    continue;
                }
                budget.Node(1);
                _token = match.Value;
                _documentation = documentation?.ToString();
                return;
            }
            _token = "";
        }

        private void ReadTextBlock()
        {
            var start = _position;
            var index = start + 3;
            while (index < _source.Length && _source[index] is ' ' or '\t') { index++; }
            if (index < _source.Length && _source[index] == '\r') { index++; }
            Require(index < _source.Length && _source[index] == '\n', "$", "smithy.syntax",
                "A Smithy text block opening delimiter must be followed by a line break.");
            for (index++; index < _source.Length; index++)
            {
                budget.Work();
                if (_source[index] == '\\') { index++; continue; }
                if (!_source.AsSpan(index).StartsWith("\"\"\"", StringComparison.Ordinal)) { continue; }
                _position = index + 3;
                budget.Node(1);
                _token = _source[start.._position];
                return;
            }
            Fail(DocumentValidationStatus.Invalid, "$", "smithy.syntax", "The Smithy text block is unterminated.");
        }

        private bool StartsDocumentationLine(int start)
        {
            for (var index = start - 1; index >= 0; index--)
            {
                if (_source[index] == '\n') { return true; }
                if (_source[index] is not (' ' or '\t')) { return false; }
            }
            return true;
        }

        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private static void OutsideSubset() => Fail(DocumentValidationStatus.Unsupported, "$", "smithy.idl_subset",
            "The Smithy IDL uses a feature outside the supported single-document subset; supply an assembled Smithy JSON AST.");

        [GeneratedRegex("""\G(?:(?<doc>///[^\r\n]*)|(?<skip>[ \t\r\n]+|//[^\r\n]*)|\$[A-Za-z_][A-Za-z0-9_]*|[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*(?:\#[A-Za-z_][A-Za-z0-9_]*)?(?:\$[A-Za-z_][A-Za-z0-9_]*)?|"(?:[^"\\\r]|\r\n|\\(?:\r\n|[\s\S]))*"|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?(?![A-Za-z0-9_.])|:=|[{}()\[\]@,:=])""",
            RegexOptions.CultureInvariant)]
        private static partial Regex Lexeme();
    }
}
