// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text;

namespace XRegistry.Validation;

internal sealed class ProtobufSyntax(ValidationContext context)
{
    private ValidationContext Context => context;
    internal const int MaximumFieldNumber = 536870911;
    internal static bool IsValidFieldNumber(BigInteger number) =>
        number >= 1 && number <= MaximumFieldNumber && (number < 19000 || number > 19999);

    internal static int? IdempotencyLevelValue(string? name) => name switch
    {
        "IDEMPOTENCY_UNKNOWN" => 0,
        "NO_SIDE_EFFECTS" => 1,
        "IDEMPOTENT" => 2,
        _ => null
    };

    private static string DeriveFieldJsonName(string fieldName)
    {
        var result = new StringBuilder(fieldName.Length);
        var capitalize = false;
        foreach (var character in fieldName)
        {
            if (character == '_') { capitalize = true; continue; }
            result.Append(capitalize ? char.ToUpperInvariant(character) : character);
            capitalize = false;
        }
        return result.ToString();
    }

    internal sealed class JsonFieldNames(ValidationContext context, bool strict)
    {
        private readonly HashSet<string>? _defaults = strict ? new(StringComparer.Ordinal) : null;
        private readonly Dictionary<string, bool> _effective = new(StringComparer.Ordinal);

        internal void Add(string fieldName, string? jsonName, string path)
        {
            context.Work(fieldName.Length + 1L, path);
            var derived = DeriveFieldJsonName(fieldName);
            if (_defaults is not null)
            {
                context.Work(derived.Length + 1L, path);
                ValidationContext.Require(_defaults.Add(derived), path, "protobuf.json_name",
                    "Two Proto3 message fields have the same default JSON name.");
            }
            var name = jsonName ?? derived;
            context.Work(name.Length + 1L, path);
            var custom = name != derived;
            ValidationContext.Require(!custom || name.Length < 2 || name[0] != '[' || name[^1] != ']', path,
                "protobuf.json_name", "A custom JSON field name cannot use the bracketed extension syntax.");
            if (!_effective.TryAdd(name, custom))
            {
                ValidationContext.Require(!strict && (!custom || !_effective[name]), path, "protobuf.json_name",
                    "Two message fields have conflicting JSON names.");
            }
        }
    }

    internal sealed class EnumValueNames
    {
        private readonly ValidationContext _context;
        private readonly string _prefix;
        private readonly Dictionary<string, (string Name, int Number)> _values = new(StringComparer.Ordinal);

        internal EnumValueNames(string enumName, ValidationContext context, string path)
        {
            _context = context;
            context.Work(enumName.Length + 1L, path);
            _prefix = enumName.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
        }

        internal void Add(string name, int number, string path)
        {
            _context.Work(2L * name.Length + 1, path);
            var start = 0;
            foreach (var character in _prefix)
            {
                while (start < name.Length && name[start] == '_') { start++; }
                if (start == name.Length || char.ToLowerInvariant(name[start++]) != character)
                {
                    start = 0;
                    break;
                }
            }
            while (start < name.Length && name[start] == '_') { start++; }
            if (start == name.Length) { start = 0; }

            var label = new StringBuilder(name.Length - start);
            var uppercase = true;
            foreach (var character in name.AsSpan(start))
            {
                if (character == '_') { uppercase = true; continue; }
                label.Append(uppercase ? char.ToUpperInvariant(character) : char.ToLowerInvariant(character));
                uppercase = false;
            }
            var key = label.ToString();
            if (!_values.TryAdd(key, (name, number)))
            {
                var previous = _values[key];
                ValidationContext.Require(previous.Number == number || previous.Name == name, path,
                    "protobuf.enum_name", "Distinct enum numbers cannot share a generated enum value name.");
            }
        }
    }

    internal static string SyntheticMapEntryName(string fieldName)
    {
        var entryName = new StringBuilder(fieldName.Length + 5);
        var capitalize = true;
        foreach (var character in fieldName)
        {
            if (character == '_') { capitalize = true; continue; }
            entryName.Append(capitalize ? char.ToUpperInvariant(character) : character);
            capitalize = false;
        }
        return entryName.Append("Entry").ToString();
    }

    private static readonly HashSet<string> Scalars = new(StringComparer.Ordinal)
    {
        "double", "float", "int32", "int64", "uint32", "uint64", "sint32", "sint64",
        "fixed32", "fixed64", "sfixed32", "sfixed64", "bool", "string", "bytes"
    };
    private readonly Dictionary<string, Definition> _definitions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _symbols = new(StringComparer.Ordinal);
    private readonly HashSet<string> _packages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _packageDocuments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _services = new(StringComparer.Ordinal);
    private readonly List<(string Type, string Scope, bool MessageOnly, string Document, int Syntax)> _references = [];
    private readonly List<Field> _fields = [];
    private readonly Dictionary<(string Service, string Method), RpcMethod> _rootMethods = [];
    private bool _hasRootService;
    private readonly HashSet<string> _documents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _liteDocuments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string Document, bool IsPublic)>> _imports = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _visibility = new(StringComparer.Ordinal);
    internal IEnumerable<(string Name, bool Selectable)> RootDeclarations
        => _definitions.Where(p => p.Value.IsRoot).Select(p => (p.Key, !p.Value.IsEnum));

    internal GrpcOperationSelection? SelectRootRpc(string service, string method)
    {
        context.Work((long)service.Length + method.Length + 1);
        if (!_rootMethods.TryGetValue((service, method), out var rpc)) { return null; }
        var visible = VisibleDocuments(rpc.Document);
        var request = Resolve(rpc.Request, rpc.Scope, visible)
            ?? throw new InvalidOperationException("A validated RPC request type was not retained.");
        var response = Resolve(rpc.Response, rpc.Scope, visible)
            ?? throw new InvalidOperationException("A validated RPC response type was not retained.");
        return new(service, method, request.FullName, response.FullName, rpc.ClientStreaming, rpc.ServerStreaming);
    }

    private void ValidateImportGraph(string root, bool nativeSourceTree)
    {
        var heights = new Dictionary<string, int>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(string Document, bool Complete)>();
        pending.Push((root, false));
        while (pending.TryPop(out var item))
        {
            context.Work();
            if (item.Complete)
            {
                var height = 1;
                foreach (var import in _imports[item.Document])
                {
                    context.Work();
                    height = Math.Max(height, 1 + heights[import.Document]);
                }
                active.Remove(item.Document);
                heights.Add(item.Document, height);
                continue;
            }
            if (heights.ContainsKey(item.Document)) { continue; }
            if (!active.Add(item.Document))
            {
                ValidationContext.Fail(nativeSourceTree ? DocumentValidationStatus.Invalid : DocumentValidationStatus.Indeterminate,
                    "$/import", "dependency.cycle",
                    "The Protobuf source import graph contains a dependency cycle.");
            }
            pending.Push((item.Document, true));
            foreach (var import in _imports[item.Document]) { pending.Push((import.Document, false)); }
        }
        CheckImportDepth(heights[root]);
    }

    private void CheckImportDepth(int depth)
    {
        if (depth > context.Options.MaxDepth)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "limit.depth",
                "The Protobuf source import nesting limit was exceeded.");
        }
    }

    internal async ValueTask ValidateAsync(ReadOnlyMemory<byte> document, int syntax, string? rootReference = null,
        bool requireRootService = false, bool requireImportUris = false)
    {
        var sourceTree = context.Options.ProtobufSourceTree;
        var resolveUris = sourceTree is null && rootReference is not null && context.Options.DocumentUri is not null;
        var rootName = sourceTree?.EntryPath ?? rootReference ?? "root.proto";
        if (resolveUris)
        {
            var origin = context.Options.DocumentUri!;
            context.Work(1L + 3L * origin.OriginalString.Length, "$/import");
            rootName = DocumentUriReference.SerializeDocumentPreservingAuthoredHost(origin);
        }
        var pending = new Queue<(string Name, ReadOnlyMemory<byte> Bytes, int? Syntax, int Depth)>();
        _documents.Add(rootName);
        pending.Enqueue((rootName, document, syntax, 1));
        while (pending.TryDequeue(out var item))
        {
            var isRoot = item.Name == rootName;
            var parser = new Parser(this, Lex(item.Bytes), item.Syntax, isRoot, item.Name,
                resolveUris, requireImportUris, sourceTree is not null);
            var imports = parser.Parse();
            if (parser.IsLite) { _liteDocuments.Add(item.Name); }
            Require(!isRoot || !requireRootService || _hasRootService, "grpc.service",
                "A gRPC source document must declare at least one service in the root document.");
            var dependencies = new List<(string Document, bool IsPublic)>();
            _imports.Add(item.Name, dependencies);
            foreach (var import in imports)
            {
                context.Work();
                context.MarkContextDependentReference();
                if (requireImportUris && sourceTree is null)
                {
                    context.Work(import.Name.Length, "$/import");
                    ValidationContext.Require(!import.Name.Any(static character =>
                        char.IsWhiteSpace(character) || char.IsControl(character)) &&
                        ApiUriSyntax.IsReference(import.Name, out _),
                        "$/import", "dependency.uri", "The gRPC import is not a valid document URI reference.");
                }
                var key = import.Name;
                if (resolveUris)
                {
                    context.Work(1L + 3L * item.Name.Length + 3L * import.Name.Length, "$/import");
                    if (string.Equals(import.Name, rootName, StringComparison.Ordinal) &&
                        DocumentUriReference.ReinterpretsIpv4Host(rootName, context.Options.DocumentUri!))
                    {
                        key = rootName;
                    }
                    else
                    {
                        var source = new Uri(item.Name, UriKind.Absolute);
                        if (!DocumentUriReference.TryResolve(source, import.Name, out var resolved)
                            || resolved is null)
                        {
                            ValidationContext.Fail(DocumentValidationStatus.Invalid, "$/import", "dependency.uri",
                                "The gRPC import cannot be resolved against its document URI.");
                        }
                        var overridesAuthority = import.Name.StartsWith("//", StringComparison.Ordinal) ||
                            !import.Name.StartsWith('/') && Uri.TryCreate(import.Name, UriKind.Absolute, out _);
                        var authored = overridesAuthority ? import.Name : source.OriginalString;
                        var authority = overridesAuthority ? resolved : source;
                        if (DocumentUriReference.ReinterpretsIpv4Host(authored, authority))
                        {
                            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, "$/import", "reference.unresolved",
                                "The Protobuf dependency host cannot be represented without changing its authored identity.");
                        }
                        key = DocumentUriReference.Serialize(resolved);
                    }
                }
                dependencies.Add((key, import.IsPublic));
                if (_documents.Add(key))
                {
                    var depth = item.Depth + 1;
                    if (requireRootService || sourceTree is not null) { CheckImportDepth(depth); }
                    var bytes = await context.ResolveAsync(key, "$/import",
                        sourceTree?.ResolveImport ?? context.Options.ResolveReference).ConfigureAwait(false);
                    pending.Enqueue((key, bytes, null, depth));
                }
            }
        }

        if (requireRootService || sourceTree is not null) { ValidateImportGraph(rootName, sourceTree is not null); }

        if (_liteDocuments.Count != 0)
        {
            foreach (var (source, dependencies) in _imports)
            {
                context.Work(source.Length + 1L, "$/import");
                if (_liteDocuments.Contains(source)) { continue; }
                foreach (var (dependency, _) in dependencies)
                {
                    context.Work(dependency.Length + 1L, "$/import");
                    ValidationContext.Require(!_liteDocuments.Contains(dependency), "$/import", "protobuf.lite_import",
                        "A file that does not use LITE_RUNTIME cannot import a LITE_RUNTIME file.");
                }
            }
        }

        foreach (var reference in _references)
        {
            var visible = VisibleDocuments(reference.Document);
            var resolved = Resolve(reference.Type, reference.Scope, visible);
            Require(resolved is not null && (!reference.MessageOnly || !resolved.IsEnum),
                "protobuf.type", "An undeclared, inaccessible or wrong-kind Protobuf type is referenced.");
            Require(reference.Syntax != 3 || resolved is not { IsEnum: true, Syntax: 2 },
                "protobuf.enum_syntax", "Proto3 fields cannot directly use a Proto2 enum.");
        }

        foreach (var field in _fields)
        {
            var resolved = Scalars.Contains(field.Type) ? null :
                Resolve(field.Type, field.Scope, VisibleDocuments(field.Document));
            if (field.Packed)
            {
                Require(field.Label == "repeated" && field.Type is not ("string" or "bytes" or "map") &&
                    (Scalars.Contains(field.Type) || resolved is { IsEnum: true }),
                    "protobuf.packed", "Only repeated packable scalars or enums can set packed to true.");
            }

            if (field.Lazy)
            {
                Require(field.Type == "map" || resolved is { IsEnum: false },
                    "protobuf.lazy", "Only message-type fields can enable lazy options.");
            }

            if (field.Default is { } value)
            {
                ValidateDefault(field, value, resolved);
            }
        }
    }

    internal static bool IsVirtualPath(string value) =>
        value.Length > 0 && !value.Contains('\\', StringComparison.Ordinal) &&
        !(value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':') &&
        !value.Any(char.IsControl) &&
        !value.Split('/').Any(static part => part is "" or "." or "..");

    private HashSet<string> VisibleDocuments(string document)
    {
        if (_visibility.TryGetValue(document, out var cached)) { return cached; }
        var visible = new HashSet<string>(StringComparer.Ordinal) { document };
        var pending = new Stack<string>();
        foreach (var import in _imports[document])
        {
            context.Work();
            if (visible.Add(import.Document)) { pending.Push(import.Document); }
        }

        while (pending.TryPop(out var dependency))
        {
            foreach (var import in _imports[dependency])
            {
                context.Work();
                if (import.IsPublic && visible.Add(import.Document)) { pending.Push(import.Document); }
            }
        }

        _visibility.Add(document, visible);
        return visible;
    }

    private void RegisterSymbol(string name, string scope)
    {
        context.Work(name.Length + scope.Length + 1);
        var fullName = scope.Length == 0 ? name : scope + "." + name;
        Require(!_packages.Contains(fullName) && _symbols.Add(fullName),
            "protobuf.duplicate", "Declaration names must be unique in their containing scope.");
    }

    private Definition? Resolve(string type, string scope, HashSet<string> visible)
    {
        var name = ProtobufTypeLookup.Resolve(type, scope, context, "$",
            candidate => _definitions.TryGetValue(candidate, out var definition) && visible.Contains(definition.Document),
            owner => IsVisibleAggregate(owner, visible),
            (owner, method) => _services.TryGetValue(owner, out var document) && visible.Contains(document) &&
                _symbols.Contains(owner.Length == 0 ? method : owner + "." + method));
        return name is null ? null : _definitions[name];
    }

    private bool IsVisibleAggregate(string name, HashSet<string> visible)
    {
        if ((_definitions.TryGetValue(name, out var definition) && visible.Contains(definition.Document)) ||
            (_services.TryGetValue(name, out var document) && visible.Contains(document)))
        {
            return true;
        }
        if (_packageDocuments.TryGetValue(name, out var documents))
        {
            foreach (var packageDocument in documents)
            {
                context.Work();
                if (visible.Contains(packageDocument)) { return true; }
            }
        }
        return false;
    }

    private static void ValidateDefault(Field field, Token value, Definition? resolved)
    {
        Require(field.Label != "repeated" && field.Type != "map",
            "protobuf.default", "Repeated and map fields have no explicit default.");
        if (field.Type is "string" or "bytes")
        {
            Require(value.Kind == TokenKind.String, "protobuf.default", "A string or bytes default requires a string literal.");
            if (field.Type == "string") { _ = value.Text; }
        }
        else if (field.Type == "bool")
        {
            Require(IsBoolean(value), "protobuf.default", "A boolean default must be true or false.");
        }
        else if (field.Type is "float" or "double")
        {
            if (value.Kind == TokenKind.Number)
            {
                var text = value.Text.AsSpan();
                if (text[0] is '+' or '-') { text = text[1..]; }
                if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                    text.IndexOfAny('.', 'e', 'E') < 0)
                {
                    _ = Integer(value);
                }
                else
                {
                    Require(double.TryParse(value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
                        "protobuf.default", "A floating-point default is malformed.");
                }
            }
            else
            {
                Require(value.Kind == TokenKind.Identifier &&
                    value.Text is "inf" or "-inf" or "+inf" or "nan" or "-nan" or "+nan",
                    "protobuf.default", "A floating-point default is malformed.");
            }
        }
        else if (Scalars.Contains(field.Type))
        {
            var number = Integer(value);
            var bits = field.Type.EndsWith("32", StringComparison.Ordinal) ? 32 : 64;
            var unsigned = field.Type.StartsWith('u') || field.Type.StartsWith("fixed", StringComparison.Ordinal);
            var minimum = unsigned ? BigInteger.Zero : -(BigInteger.One << (bits - 1));
            var maximum = (BigInteger.One << (unsigned ? bits : bits - 1)) - 1;
            Require(number >= minimum && number <= maximum, "protobuf.default", "The integer default is outside its field range.");
        }
        else
        {
            Require(value.Kind == TokenKind.Identifier && resolved is { IsEnum: true } && resolved.EnumNames.Contains(value.Text),
                "protobuf.default", "Only a declared enum member can be a user-type default.");
        }
    }

    private List<Token> Lex(ReadOnlyMemory<byte> document)
    {
        context.Bytes(document.Length, "$");
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(document.Span);
        }
        catch (DecoderFallbackException)
        {
            throw new ValidationFailure(DocumentValidationStatus.Invalid, new("$", "protobuf.utf8", "The schema is not valid UTF-8."));
        }

        var tokens = new List<Token>();
        var depth = 0;
        var index = 0;
        while (index < text.Length)
        {
            context.Work();
            var value = text[index];
            if (char.IsWhiteSpace(value))
            {
                index++;
                continue;
            }

            if (value == '/' && index + 1 < text.Length && text[index + 1] == '/')
            {
                index = text.IndexOf('\n', index + 2);
                if (index < 0)
                {
                    break;
                }

                continue;
            }

            if (value == '/' && index + 1 < text.Length && text[index + 1] == '*')
            {
                var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                Require(end >= 0, "protobuf.comment", "The block comment is unterminated.");
                index = end + 2;
                continue;
            }

            var start = index++;
            Token token;
            if (value is '"' or '\'')
            {
                var content = new StringBuilder();
                var bytes = new List<byte>();
                var closed = false;
                var hasEscapes = false;
                while (index < text.Length)
                {
                    context.Work();
                    var character = text[index++];
                    if (character == value)
                    {
                        closed = true;
                        break;
                    }

                    Require(character is not ('\r' or '\n' or '\0'), "protobuf.string", "A string literal contains a raw line break or NUL.");
                    if (character == '\\')
                    {
                        hasEscapes = true;
                        Require(index < text.Length, "protobuf.string", "A string escape is truncated.");
                        character = text[index++];
                        Require(character is 'a' or 'b' or 'f' or 'n' or 'r' or 't' or 'v' or '\\' or '\'' or '"' ||
                            character is >= '0' and <= '7' || character is 'x' or 'X' or 'u' or 'U',
                            "protobuf.string", "The string escape is not supported by Protobuf syntax.");
                        if (character is 'x' or 'X' or 'u' or 'U')
                        {
                            var digits = character is 'u' ? 4 : character is 'U' ? 8 : 1;
                            if (character is 'x' or 'X' && index + 1 < text.Length && char.IsAsciiHexDigit(text[index + 1]))
                            {
                                digits = 2;
                            }
                            Require(index + digits <= text.Length && text.AsSpan(index, digits).ToArray().All(char.IsAsciiHexDigit),
                                "protobuf.string", "The string hexadecimal escape is malformed.");
                            if (character is 'u' or 'U')
                            {
                                var scalar = uint.Parse(text.AsSpan(index, digits), NumberStyles.AllowHexSpecifier,
                                    CultureInfo.InvariantCulture);
                                Require(scalar <= 0x10FFFF && scalar is not (>= 0xD800 and <= 0xDFFF),
                                    "protobuf.string", "A Unicode escape must identify a Unicode scalar value.");
                                content.Append(char.ConvertFromUtf32((int)scalar));
                            }
                            else
                            {
                                FlushText();
                                bytes.Add(byte.Parse(text.AsSpan(index, digits), NumberStyles.AllowHexSpecifier,
                                    CultureInfo.InvariantCulture));
                            }
                            index += digits;
                            continue;
                        }

                        if (character is >= '0' and <= '7')
                        {
                            var octet = character - '0';
                            for (var digits = 1; digits < 3 && index < text.Length &&
                                text[index] is >= '0' and <= '7'; digits++)
                            {
                                context.Work();
                                octet = octet * 8 + text[index++] - '0';
                            }
                            Require(octet <= byte.MaxValue, "protobuf.string", "An octal escape must fit one byte.");
                            FlushText();
                            bytes.Add((byte)octet);
                            continue;
                        }

                        character = character switch
                        {
                            'a' => '\a',
                            'b' => '\b',
                            'f' => '\f',
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            'v' => '\v',
                            _ => character
                        };
                    }

                    content.Append(character);
                }

                Require(closed, "protobuf.string", "The string literal is unterminated.");
                FlushText();
                token = new(TokenKind.String, "", hasEscapes, bytes.ToArray());

                void FlushText()
                {
                    if (content.Length == 0) { return; }
                    context.Work(content.Length);
                    bytes.AddRange(Encoding.UTF8.GetBytes(content.ToString()));
                    content.Clear();
                }
            }
            else if (char.IsAsciiLetter(value) || value == '_')
            {
                while (index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] == '_'))
                {
                    index++;
                }

                token = new(TokenKind.Identifier, text[start..index]);
            }
            else if (char.IsAsciiDigit(value) ||
                value == '.' && index < text.Length && char.IsAsciiDigit(text[index]))
            {
                while (index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] == '.' ||
                    text[index] is '+' or '-' && text[index - 1] is 'e' or 'E'))
                {
                    index++;
                }

                token = new(TokenKind.Number, text[start..index]);
            }
            else
            {
                Require("{}[]().,;=<>:+-".Contains(value, StringComparison.Ordinal),
                    "protobuf.token", "An invalid character occurs outside a string.");
                if (value == '{')
                {
                    depth++;
                }
                else if (value == '}')
                {
                    Require(depth > 0, "protobuf.brace", "An unmatched closing brace was found.");
                    depth--;
                }

                token = new(TokenKind.Symbol, value.ToString());
            }

            context.Node(depth + 1);
            tokens.Add(token);
        }

        Require(depth == 0, "protobuf.brace", "A declaration is missing a closing brace.");
        tokens.Add(new(TokenKind.End, ""));
        return tokens;
    }

    private static bool IsBoolean(Token token) => token.Kind == TokenKind.Identifier && token.Text is "true" or "false";

    private static BigInteger Integer(Token token)
    {
        Require(token.Kind == TokenKind.Number, "protobuf.integer", "An integer literal is required.");
        var text = token.Text;
        var negative = text.StartsWith('-');
        if (negative || text.StartsWith('+'))
        {
            text = text[1..];
        }

        var radix = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 :
            text.Length > 1 && text[0] == '0' ? 8 : 10;
        if (radix == 16)
        {
            text = text[2..];
        }

        Require(text.Length > 0, "protobuf.integer", "The integer literal has no digits.");
        BigInteger result = 0;
        foreach (var character in text)
        {
            var digit = char.IsAsciiDigit(character) ? character - '0' :
                character is >= 'a' and <= 'f' ? character - 'a' + 10 :
                character is >= 'A' and <= 'F' ? character - 'A' + 10 : -1;
            Require(digit >= 0 && digit < radix, "protobuf.integer", "The integer literal has invalid digits.");
            result = result * radix + digit;
        }

        return negative ? -result : result;
    }

    private static void Require(bool condition, string code, string detail) => ValidationContext.Require(condition, "$", code, detail);
    private static void Unsupported(string detail) => ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "protobuf.unsupported", detail);

    private enum TokenKind { Identifier, Number, String, Symbol, End }
    private enum OptionTarget { File, Message, Oneof, Field, Enum, EnumValue, Service, Method }

    private static void RequireOptionScope(string option, OptionTarget target)
    {
        var allowed = option switch
        {
            "java_package" or "java_outer_classname" or "go_package" or "csharp_namespace" or
            "objc_class_prefix" or "php_namespace" or "php_metadata_namespace" or "ruby_package" or
            "java_multiple_files" or "cc_generic_services" or "java_generic_services" or
            "py_generic_services" or "cc_enable_arenas" or "optimize_for" or "php_class_prefix" or
            "swift_prefix" or "java_string_check_utf8" or "java_generate_equals_and_hash" => target == OptionTarget.File,
            "no_standard_descriptor_accessor" => target == OptionTarget.Message,
            "deprecated_legacy_json_field_conflicts" => target is OptionTarget.Message or OptionTarget.Enum,
            "packed" or "lazy" or "unverified_lazy" or "jstype" or "ctype" or "json_name" or "weak" or "default" => target == OptionTarget.Field,
            "allow_alias" => target == OptionTarget.Enum,
            "idempotency_level" => target == OptionTarget.Method,
            "debug_redact" => target is OptionTarget.Field or OptionTarget.EnumValue,
            "deprecated" => target != OptionTarget.Oneof,
            "map_entry" => target == OptionTarget.Message,
            _ => true
        };
        Require(allowed, "protobuf.option_scope", "The option is not defined for this declaration kind.");
    }
    private sealed record Token(TokenKind Kind, string SourceText, bool HasEscapes = false,
        ReadOnlyMemory<byte> StringBytes = default)
    {
        internal string Text
        {
            get
            {
                if (Kind != TokenKind.String) { return SourceText; }
                try { return new UTF8Encoding(false, true).GetString(StringBytes.Span); }
                catch (DecoderFallbackException)
                {
                    throw new ValidationFailure(DocumentValidationStatus.Invalid,
                        new("$", "protobuf.string", "A string value must contain valid UTF-8."));
                }
            }
        }
    }
    private sealed record Field(string Name, int Number, string Type, string Scope, string Label,
        bool Packed, bool Lazy, Token? Default, string? JsonName, string Document);
    private sealed record RpcMethod(string Request, string Response, string Scope,
        bool ClientStreaming, bool ServerStreaming, string Document);
    private sealed class Definition(string fullName, bool isEnum, bool isRoot, string document, int syntax)
    {
        internal string FullName { get; } = fullName;
        internal bool IsEnum { get; } = isEnum;
        internal bool IsRoot { get; } = isRoot;
        internal string Document { get; } = document;
        internal int Syntax { get; } = syntax;
        internal HashSet<string> EnumNames { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Parser(ProtobufSyntax owner, List<Token> tokens, int? expectedSyntax, bool isRoot,
        string document, bool allowUriImports, bool deferUriValidation, bool nativeSourceTree)
    {
        private int _index;
        private int _syntax = 2;
        private string _package = "";
        private readonly List<(string Name, bool IsPublic)> _imports = [];
        private readonly HashSet<string> _importNames = new(StringComparer.Ordinal);
        private Token Current => tokens[_index];
        internal bool IsLite { get; private set; }

        internal List<(string Name, bool IsPublic)> Parse()
        {
            if (Take("syntax"))
            {
                Expect("=");
                var syntax = Literal(concatenate: false);
                Require(!syntax.HasEscapes && syntax.Text is "proto2" or "proto3",
                    "protobuf.syntax", "The syntax discriminator must be a literal proto2 or proto3 string.");
                _syntax = syntax.Text == "proto3" ? 3 : 2;
                Expect(";");
            }

            Require(expectedSyntax is null || expectedSyntax == _syntax,
                "protobuf.syntax", "The document syntax disagrees with the declared format.");
            _package = FindFilePackage();
            for (var package = _package; package.Length > 0;
                package = package.Contains('.') ? package[..package.LastIndexOf('.')] : "")
            {
                owner.Context.Work(package.Length + 1);
                Require(!owner._symbols.Contains(package), "protobuf.duplicate",
                    "A package prefix cannot reuse a declaration name.");
                owner._packages.Add(package);
                if (!owner._packageDocuments.TryGetValue(package, out var packageDocuments))
                {
                    packageDocuments = [];
                    owner._packageDocuments.Add(package, packageDocuments);
                }
                packageDocuments.Add(document);
            }
            var packageSeen = false;
            var serviceSeen = false;
            var genericServices = false;
            var options = new HashSet<string>(StringComparer.Ordinal);
            while (Current.Kind != TokenKind.End)
            {
                if (Take(";")) { continue; }
                if (Take("package"))
                {
                    Require(!packageSeen, "protobuf.package", "Only one package declaration is allowed.");
                    _package = FullIdentifier();
                    packageSeen = true;
                    Expect(";");
                }
                else if (Take("import"))
                {
                    var isPublic = Take("public");
                    if (!isPublic) { Take("weak"); }
                    var reference = Literal().Text;
                    Require(nativeSourceTree ? IsVirtualPath(reference) :
                        reference.Length > 0 && !reference.Contains('\\', StringComparison.Ordinal) &&
                        (allowUriImports ? deferUriValidation || ApiUriSyntax.IsReference(reference, out _) :
                            !reference.StartsWith('/') && !reference.Split('/').Any(static part => part is "" or "." or "..")),
                        "protobuf.import", "The import name must be an explicit relative schema path.");
                    owner.Context.Work(reference.Length + 1L, "$/import");
                    Require(_importNames.Add(reference), "protobuf.import",
                        "A source file cannot import the same path more than once.");
                    _imports.Add((reference, isPublic));
                    Expect(";");
                }
                else if (Take("message")) { Message(_package); }
                else if (Take("enum")) { Enumeration(_package); }
                else if (Take("service"))
                {
                    Service();
                    serviceSeen = true;
                }
                else if (Take("option"))
                {
                    var (name, value) = Option(OptionTarget.File, options);
                    if (name == "optimize_for") { IsLite = value.Text == "LITE_RUNTIME"; }
                    else if (name is "cc_generic_services" or "java_generic_services") { genericServices |= value.Text == "true"; }
                }
                else if (Take("extend")) { Unsupported("Custom extensions are not yet supported by this validator."); }
                else { Fail("Unexpected top-level declaration."); }
            }

            Require(!IsLite || !serviceSeen || !genericServices, "protobuf.lite_service",
                "LITE_RUNTIME files with services cannot enable C++ or Java generic services.");
            return _imports;
        }

        private string FindFilePackage()
        {
            var start = _index;
            var depth = 0;
            var statementStart = true;
            var package = "";
            while (Current.Kind != TokenKind.End)
            {
                owner.Context.Work();
                if (depth == 0 && statementStart && Take("package"))
                {
                    package = FullIdentifier();
                    Expect(";");
                    statementStart = true;
                    continue;
                }

                var token = tokens[_index++];
                if (token.Kind == TokenKind.Symbol)
                {
                    if (token.Text == "{") { depth++; }
                    else if (token.Text == "}") { depth--; }
                    statementStart = depth == 0 && token.Text is ";" or "}";
                }
                else { statementStart = false; }
            }

            _index = start;
            return package;
        }

        private void Message(string scope)
        {
            var name = Identifier();
            owner.RegisterSymbol(name, scope);
            var full = scope.Length == 0 ? name : scope + "." + name;
            Require(owner._definitions.TryAdd(full, new(full, false, isRoot, document, _syntax)), "protobuf.duplicate", "The type name is duplicated.");
            Expect("{");
            var fields = new List<Field>();
            var numbers = new HashSet<int>();
            var reservedNames = new HashSet<string>(StringComparer.Ordinal);
            var reservedNumbers = new List<(int First, int Last)>();
            var options = new HashSet<string>(StringComparer.Ordinal);
            var legacyJsonFieldConflicts = false;
            while (!Take("}"))
            {
                if (Take(";")) { continue; }
                if (Take("message")) { Message(full); }
                else if (Take("enum")) { Enumeration(full); }
                else if (Take("option"))
                {
                    var option = Option(OptionTarget.Message, options);
                    if (option.Name == "deprecated_legacy_json_field_conflicts")
                    {
                        legacyJsonFieldConflicts = option.Value.Text == "true";
                    }
                }
                else if (Take("extensions") || Take("extend") || Take("group"))
                {
                    Unsupported("Protobuf extensions and groups require a separate declared validator policy.");
                }
                else if (Take("reserved")) { Reserved(reservedNames, reservedNumbers); }
                else if (Take("oneof"))
                {
                    var oneof = Identifier();
                    owner.RegisterSymbol(oneof, full);
                    Expect("{");
                    var oneofOptions = new HashSet<string>(StringComparer.Ordinal);
                    var firstOneofField = fields.Count;
                    while (!Take("}"))
                    {
                        if (Take("option")) { Option(OptionTarget.Oneof, oneofOptions); }
                        else { AddField(Field(full, true)); }
                    }
                    Require(fields.Count != firstOneofField, "protobuf.oneof", "A oneof must contain at least one field.");
                }
                else { AddField(Field(full, false)); }
            }

            var jsonNames = !legacyJsonFieldConflicts && fields.Count > 0
                ? new JsonFieldNames(owner.Context, _syntax == 3) : null;
            foreach (var field in fields)
            {
                owner.Context.Work(field.Name.Length + 1);
                Require(!reservedNames.Contains(field.Name) &&
                    !IsReservedNumber(field.Number, reservedNumbers),
                    "protobuf.reserved", "A field reuses a reserved name or number.");
                jsonNames?.Add(field.Name, field.JsonName, "$");
            }

            void AddField(Field field)
            {
                owner.RegisterSymbol(field.Name, full);
                if (field.Type == "map")
                {
                    owner.Context.Work(field.Name.Length + 1);
                    owner.RegisterSymbol(SyntheticMapEntryName(field.Name), full);
                }
                Require(numbers.Add(field.Number), "protobuf.duplicate", "Message field numbers must be unique.");
                fields.Add(field);
                owner._fields.Add(field);
            }
        }

        private Field Field(string scope, bool oneof)
        {
            var label = oneof ? "oneof" : "";
            if (Current.Kind == TokenKind.Identifier && Current.Text is "optional" or "required" or "repeated")
            {
                Require(!oneof, "protobuf.oneof", "Oneof fields cannot have labels.");
                label = Current.Text;
                _index++;
            }

            Require(_syntax != 3 || label != "required", "protobuf.label", "Proto3 forbids required fields.");
            var map = Take("map");
            string type;
            if (map)
            {
                Require(label.Length == 0, "protobuf.map", "Map fields cannot have labels or belong to a oneof.");
                Expect("<");
                var key = Identifier();
                Require(Scalars.Contains(key) && key is not ("bytes" or "double" or "float"),
                    "protobuf.map", "The map key must be integral, boolean, or string.");
                Expect(",");
                Reference(TypeName(), scope);
                Expect(">");
                type = "map";
            }
            else
            {
                Require(_syntax != 2 || label.Length != 0, "protobuf.label", "Proto2 fields require a label.");
                type = TypeName();
                Reference(type, scope);
            }

            var name = Identifier();
            Expect("=");
            var number = Tag();
            Token? defaultValue = null;
            string? jsonName = null;
            var packed = false;
            var lazy = false;
            if (Take("["))
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                do
                {
                    var option = OptionName();
                    Require(seen.Add(option), "protobuf.option", "Field options must be unique.");
                    Expect("=");
                    var value = Constant();
                    RequireOptionScope(option, OptionTarget.Field);
                    switch (option)
                    {
                        case "default":
                            Require(_syntax == 2, "protobuf.default", "Proto3 fields cannot have explicit defaults.");
                            defaultValue = value;
                            break;
                        case "packed":
                            Require(IsBoolean(value), "protobuf.option", "packed must be boolean.");
                            packed = value.Text == "true";
                            break;
                        case "json_name":
                            Require(value.Kind == TokenKind.String, "protobuf.option", "json_name must be a string.");
                            Require(!value.Text.Contains('\0'), "protobuf.json_name", "json_name cannot contain NUL.");
                            jsonName = value.Text;
                            break;
                        case "deprecated":
                        case "weak":
                        case "debug_redact":
                            Require(IsBoolean(value), "protobuf.option", "This field option must be boolean.");
                            break;
                        case "lazy":
                        case "unverified_lazy":
                            Require(IsBoolean(value), "protobuf.option", "Lazy options must be boolean.");
                            lazy |= value.Text == "true";
                            break;
                        case "jstype":
                            Require(value.Kind == TokenKind.Identifier &&
                                value.Text is "JS_NORMAL" or "JS_STRING" or "JS_NUMBER",
                                "protobuf.option", "jstype must be a declared native JSType constant.");
                            Require(value.Text == "JS_NORMAL" ||
                                type is "int64" or "uint64" or "sint64" or "fixed64" or "sfixed64",
                                "protobuf.jstype", "A non-default jstype is only valid on 64-bit integral fields.");
                            break;
                        case "ctype":
                            Require(value.Kind == TokenKind.Identifier &&
                                value.Text is "STRING" or "CORD" or "STRING_PIECE",
                                "protobuf.option", "ctype must be a declared native CType constant.");
                            break;
                        default:
                            Unsupported("This field option has no implemented validation policy.");
                            break;
                    }
                }
                while (Take(","));
                Expect("]");
            }

            Expect(";");
            return new(name, number, type, scope, label, packed, lazy, defaultValue, jsonName, document);
        }

        private void Enumeration(string scope)
        {
            var name = Identifier();
            owner.RegisterSymbol(name, scope);
            var full = scope.Length == 0 ? name : scope + "." + name;
            var definition = new Definition(full, true, isRoot, document, _syntax);
            Require(owner._definitions.TryAdd(full, definition),
                "protobuf.duplicate", "An enum type name is duplicated.");
            Expect("{");
            var values = new List<(string Name, int Number)>();
            var allowAlias = false;
            var legacyJsonFieldConflicts = false;
            var options = new HashSet<string>(StringComparer.Ordinal);
            var reservedNames = new HashSet<string>(StringComparer.Ordinal);
            var reservedNumbers = new List<(int First, int Last)>();
            while (!Take("}"))
            {
                if (Take(";")) { continue; }
                if (Take("option"))
                {
                    var option = OptionName();
                    Expect("=");
                    var value = Constant();
                    Expect(";");
                    RequireOptionScope(option, OptionTarget.Enum);
                    if (option is not ("allow_alias" or "deprecated" or "deprecated_legacy_json_field_conflicts"))
                    {
                        Unsupported("Unsupported enum option.");
                    }
                    Require(IsBoolean(value), "protobuf.option", "The enum option must be boolean.");
                    Require(options.Add(option), "protobuf.option", "Singular enum options must be assigned only once.");
                    if (option == "allow_alias") { allowAlias = value.Text == "true"; }
                    else if (option == "deprecated_legacy_json_field_conflicts") { legacyJsonFieldConflicts = value.Text == "true"; }
                }
                else if (Take("reserved")) { Reserved(reservedNames, reservedNumbers, enumeration: true); }
                else
                {
                    var member = Identifier();
                    // Enum values occupy the enum's containing scope, not a scope named after the enum.
                    owner.RegisterSymbol(member, scope);
                    Expect("=");
                    var number = Integer(Constant());
                    Require(number >= int.MinValue && number <= int.MaxValue, "protobuf.enum", "Enum values must be Int32.");
                    Require(definition.EnumNames.Add(member), "protobuf.duplicate", "The enum value name is duplicated.");
                    if (Take("["))
                    {
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        do
                        {
                            var option = OptionName();
                            Require(seen.Add(option), "protobuf.option", "Enum value options must be unique.");
                            Expect("=");
                            var value = Constant();
                            RequireOptionScope(option, OptionTarget.EnumValue);
                            if (option is not ("deprecated" or "debug_redact")) { Unsupported("Unsupported enum value option."); }
                            Require(IsBoolean(value), "protobuf.option", "The enum value option must be boolean.");
                        }
                        while (Take(","));
                        Expect("]");
                    }

                    Expect(";");
                    values.Add((member, (int)number));
                }
            }

            Require(values.Count > 0 && (_syntax != 3 || values[0].Number == 0),
                "protobuf.enum", "An enum needs a first value, which must be zero in proto3.");
            Require(allowAlias || values.Select(static value => value.Number).Distinct().Count() == values.Count,
                "protobuf.enum", "Duplicate enum numbers require allow_alias.");
            var generatedNames = values.Count < 2 || _syntax == 2 && legacyJsonFieldConflicts
                ? null : new EnumValueNames(name, owner.Context, "$");
            foreach (var value in values)
            {
                owner.Context.Work(value.Name.Length + 1);
                Require(!reservedNames.Contains(value.Name) && !IsReservedNumber(value.Number, reservedNumbers),
                    "protobuf.reserved", "An enum value uses a reserved name or number.");
                generatedNames?.Add(value.Name, value.Number, "$");
            }
        }

        private bool IsReservedNumber(int number, List<(int First, int Last)> ranges)
        {
            foreach (var range in ranges)
            {
                owner.Context.Work();
                if (number >= range.First && number <= range.Last) { return true; }
            }
            return false;
        }

        private void Reserved(HashSet<string> names, List<(int First, int Last)> ranges, bool enumeration = false)
        {
            var strings = Current.Kind == TokenKind.String;
            do
            {
                if (strings)
                {
                    Require(names.Add(Literal().Text), "protobuf.reserved", "A reserved name is duplicated.");
                }
                else
                {
                    var first = Integer(Constant());
                    var last = first;
                    if (Take("to"))
                    {
                        last = Take("max") ? enumeration ? int.MaxValue : MaximumFieldNumber : Integer(Constant());
                    }

                    Require(first >= (enumeration ? int.MinValue : 1) &&
                        last <= (enumeration ? int.MaxValue : MaximumFieldNumber) && first <= last,
                        "protobuf.reserved", "The reserved number range is invalid.");
                    foreach (var range in ranges)
                    {
                        owner.Context.Work();
                        Require(last < range.First || first > range.Last,
                            "protobuf.reserved", "Reserved number ranges must not overlap.");
                    }

                    ranges.Add(((int)first, (int)last));
                }
            }
            while (Take(","));
            Expect(";");
        }

        private void Service()
        {
            var name = Identifier();
            owner.RegisterSymbol(name, _package);
            var service = _package.Length == 0 ? name : _package + "." + name;
            owner._services.Add(service, document);
            if (isRoot) { owner._hasRootService = true; }
            Expect("{");
            var methods = new HashSet<string>(StringComparer.Ordinal);
            var options = new HashSet<string>(StringComparer.Ordinal);
            while (!Take("}"))
            {
                if (Take(";")) { continue; }
                if (Take("option")) { Option(OptionTarget.Service, options); continue; }
                Expect("rpc");
                var method = Identifier();
                Require(methods.Add(method), "protobuf.duplicate", "RPC names must be unique.");
                owner.RegisterSymbol(method, service);
                Expect("(");
                var clientStreaming = Take("stream");
                var request = TypeName();
                Reference(request, service, true);
                Expect(")"); Expect("returns"); Expect("(");
                var serverStreaming = Take("stream");
                var response = TypeName();
                Reference(response, service, true);
                Expect(")");
                if (Take("{"))
                {
                    var methodOptions = new HashSet<string>(StringComparer.Ordinal);
                    while (!Take("}"))
                    {
                        if (Take(";")) { continue; }
                        Expect("option");
                        Option(OptionTarget.Method, methodOptions);
                    }
                }
                else { Expect(";"); }
                if (isRoot)
                {
                    owner._rootMethods.Add((service, method),
                        new(request, response, service, clientStreaming, serverStreaming, document));
                }
            }
        }

        private (string Name, Token Value) Option(OptionTarget target, HashSet<string> seen)
        {
            var option = OptionName();
            Expect("=");
            var value = Constant();
            Expect(";");
            RequireOptionScope(option, target);
            if (option == "map_entry")
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "protobuf.map_entry",
                    "map_entry cannot be authored in a schema; use map syntax.");
            }
            if (option is "java_package" or "java_outer_classname" or "go_package" or "csharp_namespace" or
                "objc_class_prefix" or "php_namespace" or "php_metadata_namespace" or "ruby_package" or
                "php_class_prefix" or "swift_prefix")
            {
                Require(value.Kind == TokenKind.String, "protobuf.option", "The language namespace option requires a string.");
                _ = value.Text;
            }
            else if (option is "deprecated" or "java_multiple_files" or "cc_generic_services" or
                "java_generic_services" or "py_generic_services" or "cc_enable_arenas" or
                "java_string_check_utf8" or "java_generate_equals_and_hash" or "no_standard_descriptor_accessor" or
                "deprecated_legacy_json_field_conflicts")
            {
                Require(IsBoolean(value), "protobuf.option", "The option requires a boolean.");
            }
            else if (option == "optimize_for")
            {
                Require(value.Kind == TokenKind.Identifier && value.Text is "SPEED" or "CODE_SIZE" or "LITE_RUNTIME",
                    "protobuf.option", "Invalid optimization mode.");
            }
            else if (option == "idempotency_level")
            {
                Require(value.Kind == TokenKind.Identifier && IdempotencyLevelValue(value.Text) is not null,
                    "protobuf.option", "idempotency_level must be a declared native IdempotencyLevel constant.");
            }
            else { Unsupported("This Protobuf option has no implemented validation policy."); }
            Require(seen.Add(option), "protobuf.option", "Singular declaration options must be assigned only once.");
            return (option, value);
        }

        private void Reference(string type, string scope, bool messageOnly = false)
        {
            if (Scalars.Contains(type))
            {
                Require(!messageOnly, "protobuf.type", "RPC arguments require message types.");
            }
            else { owner._references.Add((type, scope, messageOnly, document, _syntax)); }
        }

        private int Tag()
        {
            var number = Integer(Constant());
            Require(IsValidFieldNumber(number),
                "protobuf.tag", "The field number is invalid or reserved.");
            return (int)number;
        }

        private string TypeName()
        {
            var prefix = Take(".") ? "." : "";
            return prefix + FullIdentifier();
        }

        private string OptionName()
        {
            var name = "";
            do
            {
                if (Current.Kind == TokenKind.Symbol && Current.Text == "(")
                {
                    Unsupported("Custom options require an explicit extension policy.");
                }

                name += (name.Length == 0 ? "" : ".") + Identifier();
            }
            while (Take("."));
            return name;
        }

        private string FullIdentifier()
        {
            var name = Identifier();
            while (Take(".")) { name += "." + Identifier(); }
            return name;
        }

        private string Identifier()
        {
            Require(Current.Kind == TokenKind.Identifier, "protobuf.identifier", "An identifier is required.");
            return tokens[_index++].Text;
        }

        private Token Literal(bool concatenate = true)
        {
            Require(Current.Kind == TokenKind.String, "protobuf.string", "A quoted string literal is required.");
            var first = tokens[_index++];
            if (!concatenate || Current.Kind != TokenKind.String) { return first; }
            var content = new List<byte>(first.StringBytes.ToArray());
            var hasEscapes = first.HasEscapes;
            while (Current.Kind == TokenKind.String)
            {
                owner.Context.Work(Current.StringBytes.Length + 1);
                hasEscapes |= Current.HasEscapes;
                content.AddRange(tokens[_index++].StringBytes.ToArray());
            }

            return first with { StringBytes = content.ToArray(), HasEscapes = hasEscapes };
        }

        private Token Constant()
        {
            var sign = Take("-") ? "-" : Take("+") ? "+" : "";
            Require(Current.Kind is TokenKind.String or TokenKind.Identifier or TokenKind.Number,
                "protobuf.constant", "An option or numeric value is required.");
            if (Current.Kind == TokenKind.String)
            {
                Require(sign.Length == 0, "protobuf.constant", "A string cannot have a numeric sign.");
                return Literal();
            }

            var token = tokens[_index++];
            return sign.Length == 0 ? token : token with { SourceText = sign + token.Text };
        }

        private bool Take(string value)
        {
            owner.Context.Work();
            if (Current.Kind is not (TokenKind.Identifier or TokenKind.Symbol) || Current.Text != value) { return false; }
            _index++;
            return true;
        }

        private void Expect(string value) => Require(Take(value), "protobuf.syntax", $"Expected '{value}'.");
        private static void Fail(string message) => ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", "protobuf.syntax", message);
    }
}
