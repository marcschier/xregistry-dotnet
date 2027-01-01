// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace XRegistry.Validation;

internal sealed partial class GraphQlSdlSyntax(ValidationContext context)
{
    private readonly Dictionary<string, TypeDeclaration> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _roots = new(StringComparer.Ordinal);
    private readonly HashSet<(string Type, string Value)> _deprecatedEnumValues = [];
    private readonly List<DefaultValue> _defaults = [];
    private readonly List<TypeDeclaration> _typeExtensions = [];
    private readonly List<Dictionary<string, string>> _schemaExtensions = [];
    private readonly Dictionary<string, DirectiveDefinition> _directiveDefinitions = new(StringComparer.Ordinal);
    private readonly List<CustomDirectiveApplication> _customDirectiveApplications = [];
    private readonly Dictionary<(string Location, string Owner), HashSet<string>> _customDirectiveOwners = new();
    private List<Token> _tokens = [];
    private string _source = "";
    private int _position;
    private bool _hasSchema;
    private bool _hasInterfaceSyntax;

    internal static bool IsFormat(string format) =>
        format.Equals("GraphQL/September2025", StringComparison.OrdinalIgnoreCase);

    internal void Validate(ReadOnlyMemory<byte> document, RegistryDocumentTextEncoding? encoding = null)
    {
        Lex(document, encoding);
        while (Current.Kind != TokenKind.End)
        {
            var hasDescription = Current.Kind == TokenKind.String;
            ReadOptionalDescription();
            if (!hasDescription && Current.Text == "{")
            {
                Unsupported("The GraphQL definition is outside the supported SDL subset.");
            }
            var definition = ReadName("A GraphQL definition must begin with a name.");
            switch (definition)
            {
                case "schema":
                    ReadSchema();
                    break;
                case "type":
                    ReadObjectOrInterface(TypeKind.Object);
                    break;
                case "interface":
                    ReadObjectOrInterface(TypeKind.Interface);
                    break;
                case "scalar":
                    ReadScalar();
                    break;
                case "enum":
                    ReadEnum();
                    break;
                case "input":
                    ReadInputObject();
                    break;
                case "union":
                    ReadUnion();
                    break;
                case "extend":
                    ValidationContext.Require(!hasDescription, "$", "graphql.syntax",
                        "A GraphQL type extension cannot have a description.");
                    ReadExtension();
                    break;
                case "directive":
                    ReadDirectiveDefinition();
                    break;
                case "query" or "mutation" or "subscription" or "fragment":
                    Unsupported("The GraphQL definition is outside the supported SDL subset.");
                    break;
                default:
                    Invalid("graphql.syntax", "The GraphQL definition is not recognized.");
                    break;
            }
        }

        ApplySchemaExtensions();
        ApplyTypeExtensions();
        ValidateTypes();
        ValidateCustomDirectives();
        ValidateRoots();
        ValidateDefaults();
    }

    internal GraphQlOperationSelection? Select(string kind, string field)
    {
        context.Work(2L + kind.Length + field.Length);
        if (!_roots.TryGetValue(kind, out var typeName))
        {
            return null;
        }
        if (field == "__typename" || kind == "query" && (field is "__schema" or "__type"))
        {
            Unsupported("GraphQL introspection field selection is not supported.");
        }
        if (!_types[typeName].Fields!.TryGetValue(field, out var definition))
        {
            return null;
        }

        context.Work(1L + definition.End - definition.Start + definition.Arguments.Count);
        return new GraphQlOperationSelection(kind, typeName, field, definition.Type.Syntax,
            _source[definition.Start..definition.End],
            definition.Arguments.Select(static argument => new GraphQlArgument(argument.Name, argument.Type.Syntax)));
    }

    private void Lex(ReadOnlyMemory<byte> document, RegistryDocumentTextEncoding? encoding)
    {
        context.Bytes(document.Length, "$");
        if (encoding is { } declaredEncoding)
        {
            if (!declaredEncoding.TryDecode(document.Span, out var decoded))
            {
                if (declaredEncoding.Encoding.CodePage == Encoding.UTF8.CodePage)
                {
                    Invalid("graphql.utf8", "The GraphQL document is not valid UTF-8.");
                }
                Invalid("graphql.encoding", "The GraphQL document is not valid in its declared character encoding.");
            }
            _source = decoded;
        }
        else
        {
            try
            {
                _source = new UTF8Encoding(false, true).GetString(document.Span);
            }
            catch (DecoderFallbackException)
            {
                Invalid("graphql.utf8", "The GraphQL document is not valid UTF-8.");
            }
        }

        LexSource();
    }

    private void LexSource()
    {
        var index = 0;
        var depth = 0;
        while (index < _source.Length)
        {
            context.Work();
            var character = _source[index];
            if (character is ' ' or '\t' or '\r' or '\n' or ',' or '\uFEFF')
            {
                index++;
                continue;
            }
            if (character == '#')
            {
                index++;
                while (index < _source.Length && _source[index] is not ('\r' or '\n'))
                {
                    context.Work();
                    index++;
                }
                continue;
            }

            var start = index++;
            Token token;
            if (char.IsAsciiLetter(character) || character == '_')
            {
                while (index < _source.Length &&
                    (char.IsAsciiLetterOrDigit(_source[index]) || _source[index] == '_'))
                {
                    context.Work();
                    index++;
                }
                token = new(TokenKind.Name, _source[start..index], start, index);
            }
            else if (character is '{' or '}' or '(' or ')' or '[' or ']' or ':' or '!' or '=' or '|' or '&' or '@' or '$')
            {
                if (character is '{' or '(' or '[') { depth++; }
                token = new(TokenKind.Punctuation, character.ToString(), start, index);
            }
            else if (char.IsAsciiDigit(character) || character == '-')
            {
                var floating = ReadNumber(ref index, character);
                token = new(floating ? TokenKind.Float : TokenKind.Integer, _source[start..index], start, index);
            }
            else if (character == '"')
            {
                ReadString(ref index);
                token = new(TokenKind.String, _source[start..index], start, index);
            }
            else if (character == '.' && _source.AsSpan(index).StartsWith("..", StringComparison.Ordinal))
            {
                index += 2;
                context.Work(2);
                token = new(TokenKind.Punctuation, "...", start, index);
            }
            else
            {
                throw new ValidationFailure(DocumentValidationStatus.Invalid,
                    new("$", "graphql.token", "The GraphQL document contains an invalid source character."));
            }

            context.Node(depth + 1);
            _tokens.Add(token);
            if (character is '}' or ')' or ']') { depth = Math.Max(0, depth - 1); }
        }
        _tokens.Add(new(TokenKind.End, "", _source.Length, _source.Length));
    }

    private void ReadString(ref int index)
    {
        if (index + 1 < _source.Length && _source[index] == '"' && _source[index + 1] == '"')
        {
            index += 2;
            context.Work(2);
            ReadBlockString(ref index);
            return;
        }

        while (index < _source.Length)
        {
            var character = _source[index++];
            context.Work();
            if (character == '"') { return; }
            RequireString(character is not '\r' and not '\n',
                "A GraphQL string cannot contain a line terminator.");
            if (character == '\\')
            {
                RequireString(index < _source.Length, "A GraphQL string escape is incomplete.");
                var escape = _source[index++];
                context.Work();
                if (escape == 'u')
                {
                    _ = ReadUnicodeEscape(ref index);
                }
                else
                {
                    RequireString(escape is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't',
                        "A GraphQL string contains an invalid escape.");
                }
            }
            else
            {
                ReadScalarTail(ref index, character);
            }
        }
        Invalid("graphql.string", "A GraphQL string is not terminated.");
    }

    private void ReadBlockString(ref int index)
    {
        while (index < _source.Length)
        {
            if (index + 2 < _source.Length && _source[index] == '"' &&
                _source[index + 1] == '"' && _source[index + 2] == '"')
            {
                index += 3;
                context.Work(3);
                return;
            }
            if (index + 3 < _source.Length && _source[index] == '\\' && _source[index + 1] == '"' &&
                _source[index + 2] == '"' && _source[index + 3] == '"')
            {
                index += 4;
                context.Work(4);
                continue;
            }
            var character = _source[index++];
            context.Work();
            ReadScalarTail(ref index, character);
        }
        Invalid("graphql.string", "A GraphQL block string is not terminated.");
    }

    private int ReadUnicodeEscape(ref int index)
    {
        if (index < _source.Length && _source[index] == '{')
        {
            index++;
            context.Work();
            var value = 0;
            var digits = 0;
            while (index < _source.Length && _source[index] != '}')
            {
                var digit = HexValue(_source[index++]);
                context.Work();
                RequireString(digit >= 0 && value <= (0x10FFFF - digit) / 16,
                    "A GraphQL Unicode escape must denote a Unicode scalar value.");
                value = value * 16 + digit;
                digits++;
            }
            RequireString(digits > 0 && index < _source.Length, "A GraphQL Unicode escape is incomplete.");
            index++;
            context.Work();
            RequireString(value is < 0xD800 or > 0xDFFF,
                "A GraphQL Unicode escape must denote a Unicode scalar value.");
            return value;
        }

        var first = ReadFixedUnicodeEscape(ref index);
        if (first is >= 0xD800 and <= 0xDBFF)
        {
            RequireString(index + 1 < _source.Length && _source[index] == '\\' && _source[index + 1] == 'u',
                "A GraphQL Unicode surrogate escape must have a trailing surrogate escape.");
            index += 2;
            context.Work(2);
            var second = ReadFixedUnicodeEscape(ref index);
            RequireString(second is >= 0xDC00 and <= 0xDFFF,
                "A GraphQL Unicode surrogate escape must have a trailing surrogate escape.");
            return 0x10000 + ((first - 0xD800) << 10) + second - 0xDC00;
        }
        else
        {
            RequireString(first is < 0xDC00 or > 0xDFFF,
                "A GraphQL Unicode escape cannot contain an unpaired surrogate.");
        }
        return first;
    }

    private string DecodeString(Token token)
    {
        context.Work(token.Text.Length);
        if (token.Text.StartsWith("\"\"\"", StringComparison.Ordinal))
        {
            var lines = token.Text[3..^3].Replace("\\\"\"\"", "\"\"\"", StringComparison.Ordinal)
                .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            var commonIndent = int.MaxValue;
            var first = -1;
            var last = -1;
            for (var line = 0; line < lines.Length; line++)
            {
                var indent = lines[line].AsSpan().IndexOfAnyExcept(' ', '\t');
                if (indent < 0) { continue; }
                if (first < 0) { first = line; }
                last = line;
                if (line > 0) { commonIndent = Math.Min(commonIndent, indent); }
            }
            if (first < 0) { return ""; }
            if (commonIndent is > 0 and < int.MaxValue)
            {
                for (var line = Math.Max(1, first); line <= last; line++)
                {
                    lines[line] = lines[line][Math.Min(commonIndent, lines[line].Length)..];
                }
            }
            return string.Join('\n', lines, first, last - first + 1);
        }

        if (!token.Text.Contains('\\', StringComparison.Ordinal)) { return token.Text[1..^1]; }
        var result = new StringBuilder(token.Text.Length - 2);
        Span<char> scalar = stackalloc char[2];
        var index = token.Start + 1;
        while (index < token.End - 1)
        {
            var character = _source[index++];
            if (character == '\\')
            {
                character = _source[index++];
                if (character == 'u')
                {
                    var rune = new Rune(ReadUnicodeEscape(ref index));
                    result.Append(scalar[..rune.EncodeToUtf16(scalar)]);
                    continue;
                }
                character = character switch
                {
                    'b' => '\b',
                    'f' => '\f',
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    _ => character
                };
            }
            result.Append(character);
        }
        return result.ToString();
    }

    private int ReadFixedUnicodeEscape(ref int index)
    {
        var value = 0;
        for (var digit = 0; digit < 4; digit++)
        {
            RequireString(index < _source.Length, "A GraphQL Unicode escape is incomplete.");
            var hex = HexValue(_source[index++]);
            context.Work();
            RequireString(hex >= 0, "A GraphQL Unicode escape contains a non-hexadecimal digit.");
            value = value * 16 + hex;
        }
        return value;
    }

    private void ReadScalarTail(ref int index, char character)
    {
        if (char.IsHighSurrogate(character))
        {
            RequireString(index < _source.Length && char.IsLowSurrogate(_source[index]),
                "A GraphQL string contains an unpaired surrogate.");
            index++;
            context.Work();
        }
        else
        {
            RequireString(!char.IsLowSurrogate(character), "A GraphQL string contains an unpaired surrogate.");
        }
    }

    private static int HexValue(char character) => character switch
    {
        >= '0' and <= '9' => character - '0',
        >= 'a' and <= 'f' => character - 'a' + 10,
        >= 'A' and <= 'F' => character - 'A' + 10,
        _ => -1
    };

    private static void RequireString(bool condition, string detail) =>
        ValidationContext.Require(condition, "$", "graphql.string", detail);

    private bool ReadNumber(ref int index, char first)
    {
        if (first == '-')
        {
            ValidationContext.Require(index < _source.Length && char.IsAsciiDigit(_source[index]),
                "$", "graphql.token", "A GraphQL number requires a digit after its sign.");
            context.Work();
            first = _source[index++];
        }

        if (first == '0')
        {
            ValidationContext.Require(index >= _source.Length || !char.IsAsciiDigit(_source[index]),
                "$", "graphql.token", "A GraphQL number cannot have a leading zero.");
        }
        else
        {
            ReadNumberDigits(ref index, required: false);
        }

        var floating = false;
        if (index < _source.Length && _source[index] == '.')
        {
            floating = true;
            context.Work();
            index++;
            ReadNumberDigits(ref index, required: true);
        }
        if (index < _source.Length && _source[index] is 'e' or 'E')
        {
            floating = true;
            context.Work();
            index++;
            if (index < _source.Length && _source[index] is '+' or '-')
            {
                context.Work();
                index++;
            }
            ReadNumberDigits(ref index, required: true);
        }
        ValidationContext.Require(index >= _source.Length ||
            !(char.IsAsciiLetterOrDigit(_source[index]) || _source[index] is '_' or '.'),
            "$", "graphql.token", "A GraphQL number cannot be followed by a name or decimal point.");
        return floating;
    }

    private void ReadNumberDigits(ref int index, bool required)
    {
        var start = index;
        while (index < _source.Length && char.IsAsciiDigit(_source[index]))
        {
            context.Work();
            index++;
        }
        ValidationContext.Require(!required || index != start, "$", "graphql.token",
            "A GraphQL number requires a digit after its decimal point or exponent.");
    }

    private void ReadSchema(bool extension = false)
    {
        var roots = _roots;
        if (extension)
        {
            roots = new Dictionary<string, string>(StringComparer.Ordinal);
            _schemaExtensions.Add(roots);
        }
        else
        {
            ValidationContext.Require(!_hasSchema, "$", "graphql.schema", "A GraphQL document cannot repeat a schema definition.");
            _hasSchema = true;
        }
        var hasDirectives = Current.Text == "@";
        ReadDirectives(customLocation: "SCHEMA", customOwner: "");
        if (!Take("{"))
        {
            ValidationContext.Require(extension && hasDirectives, "$", "graphql.syntax",
                extension
                    ? "A GraphQL schema extension must add root operation types or directives."
                    : "A GraphQL schema definition must contain root operation types.");
            return;
        }
        ValidationContext.Require(Current.Text != "}", "$", "graphql.syntax",
            "A GraphQL schema definition must contain a root operation type.");
        while (!Take("}"))
        {
            var kind = ReadName("A GraphQL root operation kind is required.");
            ValidationContext.Require(kind is "query" or "mutation" or "subscription", "$", "graphql.schema",
                "A GraphQL root operation kind must be query, mutation or subscription.");
            Expect(":");
            var type = ReadReferencedTypeName("A GraphQL root operation type name is required.");
            context.Work(2L + kind.Length + type.Length);
            ValidationContext.Require(roots.TryAdd(kind, type), "$", "graphql.schema",
                "A GraphQL root operation kind cannot be declared more than once.");
        }
    }

    private void ApplySchemaExtensions()
    {
        if (_schemaExtensions.Count == 0) { return; }
        HashSet<string>? implicitRoots = null;
        if (!_hasSchema)
        {
            AddDefaultRoot("query", "Query");
            AddDefaultRoot("mutation", "Mutation");
            AddDefaultRoot("subscription", "Subscription");
            if (!_roots.ContainsKey("query"))
            {
                Unsupported("GraphQL schema extensions without an implicit query root are not supported.");
            }
            implicitRoots = new HashSet<string>(_roots.Keys, StringComparer.Ordinal);
        }
        foreach (var extension in _schemaExtensions)
        {
            foreach (var (kind, type) in extension)
            {
                context.Work(2L + kind.Length + type.Length);
                if (implicitRoots?.Contains(kind) == true)
                {
                    Unsupported("GraphQL schema extensions that overlap implicit root operations are not supported.");
                }
                ValidationContext.Require(_roots.TryAdd(kind, type), "$", "graphql.schema",
                    "A GraphQL schema extension cannot repeat a root operation kind.");
            }
        }
    }

    private void ReadExtension()
    {
        var kind = ReadName("A GraphQL extension kind is required.");
        switch (kind)
        {
            case "schema":
                ReadSchema(extension: true);
                break;
            case "type":
                ReadObjectOrInterface(TypeKind.Object, extension: true);
                break;
            case "interface":
                ReadObjectOrInterface(TypeKind.Interface, extension: true);
                break;
            case "scalar":
                ReadScalarExtension();
                break;
            case "input":
                ReadInputObject(extension: true);
                break;
            case "enum":
                ReadEnum(extension: true);
                break;
            case "union":
                ReadUnion(extension: true);
                break;
            default:
                Unsupported("This GraphQL schema or type extension is outside the supported SDL subset.");
                break;
        }
    }

    private void ReadObjectOrInterface(TypeKind kind, bool extension = false)
    {
        var name = ReadUserName("A GraphQL object or interface type name is required.");
        CheckTypeName(name);
        _hasInterfaceSyntax |= kind == TypeKind.Interface;
        var declaration = new TypeDeclaration(name, kind, new(StringComparer.Ordinal),
            ImplementedInterfaces: new(StringComparer.Ordinal));
        if (extension) { _typeExtensions.Add(declaration); }
        else { AddType(declaration); }
        var implements = Take("implements");
        if (implements)
        {
            _hasInterfaceSyntax = true;
            Take("&");
            do
            {
                var implemented = ReadReferencedTypeName("A GraphQL implemented interface name is required.");
                context.Work(implemented.Length + 1L);
                ValidationContext.Require(declaration.ImplementedInterfaces!.Add(implemented), "$", "graphql.interface",
                    "A GraphQL type cannot implement the same interface more than once.");
            }
            while (Take("&"));
        }
        var hasDirectives = Current.Text == "@";
        ReadDirectives(customLocation: kind == TypeKind.Object ? "OBJECT" : "INTERFACE", customOwner: name);
        if (!Take("{"))
        {
            ValidationContext.Require(!extension || implements || hasDirectives, "$", "graphql.syntax",
                "A GraphQL object or interface type extension must add fields, interfaces or directives.");
            return;
        }

        ValidationContext.Require(Current.Text != "}", "$", "graphql.syntax",
            "A GraphQL field definition list cannot be empty.");
        while (!Take("}"))
        {
            var field = ReadField();
            context.Work(field.Name.Length + 1L);
            ValidationContext.Require(declaration.Fields!.TryAdd(field.Name, field), "$", "graphql.field",
                "GraphQL field names must be unique within an object or interface.");
        }
    }

    private void ApplyTypeExtensions()
    {
        foreach (var extension in _typeExtensions)
        {
            context.Work(extension.Name.Length + 1L);
            ValidationContext.Require(_types.TryGetValue(extension.Name, out var declaration) &&
                declaration.Kind == extension.Kind, "$", "graphql.type",
                "A GraphQL type extension must name a defined type of the same kind.");
            if (extension.Kind is TypeKind.Object or TypeKind.Interface)
            {
                foreach (var implemented in extension.ImplementedInterfaces!)
                {
                    context.Work(implemented.Length + 1L);
                    ValidationContext.Require(declaration.ImplementedInterfaces!.Add(implemented), "$", "graphql.interface",
                        "A GraphQL type extension cannot repeat an implemented interface.");
                }
                foreach (var field in extension.Fields!.Values)
                {
                    context.Work(field.Name.Length + 1L);
                    ValidationContext.Require(declaration.Fields!.TryAdd(field.Name, field), "$", "graphql.field",
                        "A GraphQL type extension cannot repeat an existing field.");
                }
            }
            else if (extension.Kind == TypeKind.Enum)
            {
                foreach (var value in extension.EnumValues!)
                {
                    context.Work(value.Length + 1L);
                    ValidationContext.Require(declaration.EnumValues!.Add(value), "$", "graphql.enum",
                        "A GraphQL enum type extension cannot repeat an existing value.");
                }
            }
            else if (extension.Kind == TypeKind.InputObject)
            {
                foreach (var (name, field) in extension.InputFields!)
                {
                    context.Work(name.Length + 1L);
                    ValidationContext.Require(!declaration.IsOneOf ||
                        field.Type.Syntax[^1] != '!' && field.DefaultValue is null, "$", "graphql.oneof",
                        "A GraphQL OneOf input field must be nullable and cannot have a default.");
                    ValidationContext.Require(declaration.InputFields!.TryAdd(name, field), "$", "graphql.input",
                        "A GraphQL input object type extension cannot repeat an existing field.");
                }
            }
            else if (extension.Kind == TypeKind.Union)
            {
                foreach (var member in extension.UnionMembers!)
                {
                    context.Work(member.Length + 1L);
                    ValidationContext.Require(declaration.UnionMembers!.Add(member), "$", "graphql.union",
                        "A GraphQL union type extension cannot repeat an existing member.");
                }
            }
            else if (extension.Kind == TypeKind.Scalar)
            {
                if (extension.HasSpecifiedBy)
                {
                    ValidationContext.Require(!declaration.HasSpecifiedBy, "$", "graphql.directive",
                        "A GraphQL scalar cannot repeat the @specifiedBy directive across its definition and extensions.");
                    _types[extension.Name] = declaration with { HasSpecifiedBy = true };
                }
            }
            else
            {
                throw new InvalidOperationException("The GraphQL type extension kind is not implemented.");
            }
        }
    }

    private void ReadScalar()
    {
        var name = ReadUserName("A GraphQL scalar type name is required.");
        if (IsBuiltInScalar(name))
        {
            ReadDirectives();
            Invalid("graphql.type", "A GraphQL schema document must omit built-in scalar definitions.");
        }
        var directives = ReadDirectives(allowSpecifiedBy: true, customLocation: "SCALAR", customOwner: name,
            dependencyOwner: name);
        AddType(new TypeDeclaration(name, TypeKind.Scalar, null, HasSpecifiedBy: directives.SpecifiedBy));
    }

    private void ReadScalarExtension()
    {
        var name = ReadUserName("A GraphQL scalar extension name is required.");
        ValidationContext.Require(Current.Text == "@", "$", "graphql.syntax",
            "A GraphQL scalar extension requires at least one directive.");
        var builtIn = IsBuiltInScalar(name);
        var directives = ReadDirectives(allowSpecifiedBy: !builtIn, customLocation: builtIn ? null : "SCALAR",
            customOwner: name, dependencyOwner: name);
        _typeExtensions.Add(new TypeDeclaration(name, TypeKind.Scalar, null, HasSpecifiedBy: directives.SpecifiedBy));
    }

    private void ReadEnum(bool extension = false)
    {
        var name = ReadUserName("A GraphQL enum type name is required.");
        CheckTypeName(name);
        var values = new HashSet<string>(StringComparer.Ordinal);
        var declaration = new TypeDeclaration(name, TypeKind.Enum, null, EnumValues: values);
        if (extension) { _typeExtensions.Add(declaration); }
        else { AddType(declaration); }
        var hasDirectives = Current.Text == "@";
        ReadDirectives(customLocation: "ENUM", customOwner: name, dependencyOwner: name);
        if (!Take("{"))
        {
            ValidationContext.Require(!extension || hasDirectives, "$", "graphql.syntax",
                "A GraphQL enum type extension must add values or directives.");
            return;
        }

        ValidationContext.Require(Current.Text != "}", "$", "graphql.syntax",
            "A GraphQL enum value definition list cannot be empty.");
        while (!Take("}"))
        {
            ReadOptionalDescription();
            var value = ReadUserName("A GraphQL enum value name is required.");
            ValidationContext.Require(value is not ("true" or "false" or "null"), "$", "graphql.enum",
                "GraphQL enum values cannot use the names true, false or null.");
            context.Work(value.Length + 1L);
            ValidationContext.Require(values.Add(value), "$", "graphql.enum",
                "GraphQL enum value names must be unique within an enum type.");
            if (ReadDirectives(allowDeprecated: true, customLocation: "ENUM_VALUE", dependencyOwner: name).Deprecated)
            {
                _deprecatedEnumValues.Add((name, value));
            }
        }
    }

    private void ReadInputObject(bool extension = false)
    {
        var name = ReadUserName("A GraphQL input object type name is required.");
        CheckTypeName(name);
        var hasDirectives = Current.Text == "@";
        var oneOf = ReadDirectives(allowOneOf: !extension, customLocation: "INPUT_OBJECT", customOwner: name,
            dependencyOwner: name).OneOf;
        var declaration = new TypeDeclaration(name, TypeKind.InputObject, null, new(StringComparer.Ordinal),
            IsOneOf: oneOf);
        if (extension) { _typeExtensions.Add(declaration); }
        else { AddType(declaration); }
        if (!Take("{"))
        {
            ValidationContext.Require(!extension || hasDirectives, "$", "graphql.syntax",
                "A GraphQL input object type extension must add fields or directives.");
            return;
        }

        ValidationContext.Require(Current.Text != "}", "$", "graphql.syntax",
            "A GraphQL input field definition list cannot be empty.");
        while (!Take("}"))
        {
            ReadOptionalDescription();
            var fieldName = ReadUserName("A GraphQL input field name is required.");
            Expect(":");
            var type = ReadType();
            var defaultValue = ReadDefault(type);
            var directives = ReadDirectives(allowDeprecated: true, requiredInput: type.Syntax[^1] == '!' && defaultValue is null,
                customLocation: "INPUT_FIELD_DEFINITION", dependencyOwner: name);
            ValidationContext.Require(!oneOf || type.Syntax[^1] != '!' && defaultValue is null,
                "$", "graphql.oneof", "A GraphQL OneOf input field must be nullable and cannot have a default.");
            context.Work(fieldName.Length + 1L);
            ValidationContext.Require(declaration.InputFields!.TryAdd(fieldName, new InputField(type, defaultValue, directives.Deprecated)),
                "$", "graphql.input",
                "GraphQL input field names must be unique within an input object.");
        }
    }

    private void ReadUnion(bool extension = false)
    {
        var name = ReadUserName("A GraphQL union type name is required.");
        CheckTypeName(name);
        var declaration = new TypeDeclaration(name, TypeKind.Union, null,
            UnionMembers: new(StringComparer.Ordinal));
        if (extension) { _typeExtensions.Add(declaration); }
        else { AddType(declaration); }
        var hasDirectives = Current.Text == "@";
        ReadDirectives(customLocation: "UNION", customOwner: name);
        if (!Take("="))
        {
            ValidationContext.Require(!extension || hasDirectives, "$", "graphql.syntax",
                "A GraphQL union type extension must add members or directives.");
            return;
        }

        Take("|");
        do
        {
            var member = ReadReferencedTypeName("A GraphQL union member type name is required.");
            context.Work(member.Length + 1L);
            ValidationContext.Require(declaration.UnionMembers!.Add(member), "$", "graphql.union",
                "GraphQL union member types must be unique.");
        }
        while (Take("|"));
    }

    private static void CheckTypeName(string name)
    {
        if (IsBuiltInScalar(name))
        {
            Invalid("graphql.type", "A GraphQL type definition or extension cannot use a built-in scalar name.");
        }
    }

    private void AddType(TypeDeclaration declaration)
    {
        context.Work(declaration.Name.Length + 1L);
        ValidationContext.Require(_types.TryAdd(declaration.Name, declaration), "$", "graphql.type",
            "GraphQL type names must be unique.");
    }

    private Field ReadField()
    {
        var start = Current.Start;
        ReadOptionalDescription();
        var name = ReadUserName("A GraphQL field name is required.");
        var arguments = new List<Argument>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (Take("("))
        {
            ValidationContext.Require(Current.Text != ")", "$", "graphql.syntax",
                "A GraphQL argument definition list cannot be empty.");
            while (!Take(")"))
            {
                ReadOptionalDescription();
                var argumentName = ReadUserName("A GraphQL argument name is required.");
                context.Work(argumentName.Length + 1L);
                ValidationContext.Require(names.Add(argumentName), "$", "graphql.argument",
                    "GraphQL argument names must be unique within a field.");
                Expect(":");
                var argumentType = ReadType();
                var defaultValue = ReadDefault(argumentType);
                var argumentDirectives = ReadDirectives(allowDeprecated: true,
                    requiredInput: argumentType.Syntax[^1] == '!' && defaultValue is null,
                    customLocation: "ARGUMENT_DEFINITION");
                arguments.Add(new Argument(argumentName, argumentType, defaultValue, argumentDirectives.Deprecated));
            }
        }
        Expect(":");
        var type = ReadType();
        var directives = ReadDirectives(allowDeprecated: true, customLocation: "FIELD_DEFINITION");
        return new Field(name, type, arguments, start, _tokens[_position - 1].End, directives.Deprecated);
    }

    private void ReadDirectiveDefinition()
    {
        Expect("@");
        var name = ReadUserName("A GraphQL directive definition requires a name.");
        var standard = GraphQlIntrospectionSyntax.StandardDirective(name);
        var arguments = new Dictionary<string, Argument>(StringComparer.Ordinal);
        if (Take("("))
        {
            ValidationContext.Require(Current.Text != ")", "$", "graphql.syntax",
                "A GraphQL directive argument definition list cannot be empty.");
            while (!Take(")"))
            {
                ReadOptionalDescription();
                var argumentName = ReadUserName("A GraphQL directive argument name is required.");
                context.Work(argumentName.Length + 1L);
                Expect(":");
                var type = ReadType();
                var defaultValue = ReadDefault(type);
                ValidationContext.Require(arguments.TryAdd(argumentName, new(argumentName, type, defaultValue)),
                    "$", "graphql.directive", "GraphQL directive argument names must be unique.");
                ValidationContext.Require(standard.Locations is null || Current.Text != "@", "$", "graphql.directive",
                    "A standard GraphQL directive argument cannot have additional directives.");
                ReadDirectives(allowDeprecated: true, requiredInput: type.Syntax[^1] == '!' && defaultValue is null,
                    customLocation: "ARGUMENT_DEFINITION", dependencyOwner: "@" + name);
            }
        }
        var repeatable = Take("repeatable");
        Expect("on");
        _ = Take("|");
        var locations = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var location = ReadName("A GraphQL directive location is required.");
            context.Work(location.Length + 1L);
            ValidationContext.Require(GraphQlIntrospectionSyntax.IsDirectiveLocation(location) && locations.Add(location),
                "$", "graphql.directive", "GraphQL directive locations must be defined and distinct.");
        }
        while (Take("|"));
        if (standard.Locations is not null)
        {
            var validArguments = standard.Argument is null
                ? arguments.Count == 0
                : arguments.Count == 1 && arguments.TryGetValue(standard.Argument, out var argument) &&
                    argument.Type.Syntax == standard.Type && (standard.HasDefault
                        ? argument.DefaultValue?.Scalar is { Kind: TokenKind.String } token &&
                            DecodeString(token) == "No longer supported"
                        : argument.DefaultValue is null);
            ValidationContext.Require(!repeatable && validArguments && locations.SetEquals(standard.Locations),
                "$", "graphql.directive", "A built-in GraphQL directive must have its standard argument signature and locations.");
        }
        context.Work(1L + name.Length);
        ValidationContext.Require(_directiveDefinitions.TryAdd(name, new(arguments, repeatable, locations)),
            "$", "graphql.directive", "GraphQL directive names must be unique.");
    }

    private DirectiveApplications ReadDirectives(
        bool allowDeprecated = false, bool requiredInput = false, bool allowOneOf = false,
        bool allowSpecifiedBy = false, string? customLocation = null, string? customOwner = null, string? dependencyOwner = null)
    {
        var deprecated = false;
        var oneOf = false;
        var specifiedBy = false;
        HashSet<string>? customSeen = null;
        while (Take("@"))
        {
            var name = ReadName("A GraphQL directive name is required.");
            context.Work(name.Length + 1L);
            if (name is "skip" or "include")
            {
                Invalid("graphql.directive", $"The @{name} directive can only be used in executable GraphQL documents.");
            }
            if (name == "specifiedBy")
            {
                ValidationContext.Require(allowSpecifiedBy, "$", "graphql.directive",
                    "The @specifiedBy directive can only be applied to a custom scalar type.");
                ValidationContext.Require(!specifiedBy, "$", "graphql.directive",
                    "The @specifiedBy directive cannot be repeated at the same location.");
                specifiedBy = true;
                ValidationContext.Require(Take("("), "$", "graphql.directive",
                    "The @specifiedBy directive requires a url argument.");
                ValidationContext.Require(Current.Text != ")", "$", "graphql.syntax",
                    "A GraphQL directive argument list cannot be empty.");
                var hasUrl = false;
                while (!Take(")"))
                {
                    var argument = ReadName("A GraphQL directive argument name is required.");
                    context.Work(argument.Length + 1L);
                    ValidationContext.Require(argument == "url" && !hasUrl, "$", "graphql.directive",
                        "The @specifiedBy directive accepts one url argument.");
                    hasUrl = true;
                    Expect(":");
                    var value = ReadDefaultValue();
                    ValidationContext.Require(value.Scalar is { Kind: TokenKind.String }, "$", "graphql.directive",
                        "The @specifiedBy url must be a non-null string literal.");
                    ValidationContext.Require(UriSyntax.IsReference(DecodeString(value.Scalar), out var absolute) && absolute,
                        "$", "graphql.directive", "The @specifiedBy url must be an absolute URI.");
                }
                ValidationContext.Require(hasUrl, "$", "graphql.directive",
                    "The @specifiedBy directive requires a url argument.");
                continue;
            }
            if (name == "oneOf")
            {
                ValidationContext.Require(allowOneOf, "$", "graphql.directive",
                    "The @oneOf directive can only be applied to an input-object definition.");
                ValidationContext.Require(!oneOf, "$", "graphql.directive",
                    "The @oneOf directive cannot be repeated at the same location.");
                oneOf = true;
                if (Take("("))
                {
                    ValidationContext.Require(Current.Text != ")", "$", "graphql.syntax",
                        "A GraphQL directive argument list cannot be empty.");
                    _ = ReadName("A GraphQL directive argument name is required.");
                    Invalid("graphql.directive", "The @oneOf directive does not accept arguments.");
                }
                continue;
            }
            if (name != "deprecated")
            {
                if (customLocation is null)
                {
                    Unsupported("This GraphQL directive is outside the supported SDL subset.");
                }
                if (customSeen is null)
                {
                    if (customOwner is null) { customSeen = new(StringComparer.Ordinal); }
                    else if (!_customDirectiveOwners.TryGetValue((customLocation, customOwner), out customSeen))
                    {
                        customSeen = new(StringComparer.Ordinal);
                        _customDirectiveOwners.Add((customLocation, customOwner), customSeen);
                    }
                }
                _customDirectiveApplications.Add(new(name, customLocation, !customSeen.Add(name), ReadCustomDirectiveArguments(),
                    dependencyOwner));
                continue;
            }
            ValidationContext.Require(allowDeprecated && !requiredInput, "$", "graphql.directive",
                "The @deprecated directive cannot be applied at this location or to a required input.");
            ValidationContext.Require(!deprecated, "$", "graphql.directive",
                "The @deprecated directive cannot be repeated at the same location.");
            deprecated = true;
            if (!Take("(")) { continue; }

            ValidationContext.Require(Current.Text != ")", "$", "graphql.syntax",
                "A GraphQL directive argument list cannot be empty.");
            var hasReason = false;
            while (!Take(")"))
            {
                var argument = ReadName("A GraphQL directive argument name is required.");
                ValidationContext.Require(argument == "reason" && !hasReason, "$", "graphql.directive",
                    "The @deprecated directive accepts one reason argument.");
                hasReason = true;
                Expect(":");
                var value = ReadDefaultValue();
                // September 2025 declares reason as String! with a default.
                ValidationContext.Require(value.Scalar is { Kind: TokenKind.String }, "$", "graphql.directive",
                    "The @deprecated reason must be a non-null string literal.");
            }
        }
        return new DirectiveApplications(deprecated, oneOf, specifiedBy);
    }

    private Dictionary<string, ConstantValue> ReadCustomDirectiveArguments()
    {
        var values = new Dictionary<string, ConstantValue>(StringComparer.Ordinal);
        if (!Take("(")) { return values; }
        ValidationContext.Require(Current.Text != ")", "$", "graphql.syntax",
            "A GraphQL directive argument list cannot be empty.");
        while (!Take(")"))
        {
            var name = ReadName("A GraphQL directive argument name is required.");
            context.Work(1L + name.Length);
            Expect(":");
            var value = ReadDefaultValue();
            ValidationContext.Require(values.TryAdd(name, value), "$", "graphql.directive",
                "A GraphQL directive application cannot repeat an argument.");
        }
        return values;
    }

    private void ValidateCustomDirectives()
    {
        foreach (var definition in _directiveDefinitions.Values)
        {
            foreach (var argument in definition.Arguments.Values)
            {
                CheckTypeReference(argument.Type, input: true);
            }
        }
        foreach (var application in _customDirectiveApplications)
        {
            context.Work(1L + application.Name.Length);
            if (!_directiveDefinitions.TryGetValue(application.Name, out var definition))
            {
                Unsupported("This GraphQL directive is outside the supported SDL subset.");
            }
            ValidationContext.Require(definition.Locations.Contains(application.Location), "$", "graphql.directive",
                "A custom GraphQL directive is used outside its declared locations.");
            ValidationContext.Require(definition.Repeatable || !application.Repeated, "$", "graphql.directive",
                "A non-repeatable GraphQL directive cannot be repeated at the same location.");
            foreach (var (name, value) in application.Arguments)
            {
                context.Work(1L + name.Length);
                ValidationContext.Require(definition.Arguments.TryGetValue(name, out var argument), "$", "graphql.directive",
                    "A GraphQL directive application must use declared arguments.");
                _defaults.Add(new DefaultValue(argument.Type, value));
            }
            foreach (var argument in definition.Arguments.Values)
            {
                context.Work(1L + argument.Name.Length);
                ValidationContext.Require(argument.Type.Syntax[^1] != '!' || argument.DefaultValue is not null ||
                    application.Arguments.ContainsKey(argument.Name), "$", "graphql.directive",
                    "A GraphQL directive application is missing a required argument.");
            }
        }
        ValidateDirectiveDependencies();
    }

    private void ValidateDirectiveDependencies()
    {
        var edges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var application in _customDirectiveApplications)
        {
            context.Work();
            if (application.DependencyOwner is { } owner) { AddEdge(owner, "@" + application.Name); }
        }
        if (edges.Count == 0) { return; }
        foreach (var (name, definition) in _directiveDefinitions)
        {
            foreach (var argument in definition.Arguments.Values) { AddEdge("@" + name, argument.Type.Name); }
        }
        foreach (var type in _types.Values)
        {
            context.Work();
            if (type.InputFields is not { } fields) { continue; }
            foreach (var field in fields.Values) { AddEdge(type.Name, field.Type.Name); }
        }
        foreach (var directive in _directiveDefinitions.Keys)
        {
            context.Work();
            var start = "@" + directive;
            var visited = new HashSet<string>(StringComparer.Ordinal) { start };
            var pending = new Stack<string>();
            pending.Push(start);
            while (pending.TryPop(out var current))
            {
                context.Work();
                if (!edges.TryGetValue(current, out var references)) { continue; }
                foreach (var reference in references)
                {
                    context.Work();
                    ValidationContext.Require(reference != start, "$", "graphql.directive_cycle",
                        "A GraphQL directive definition cannot reference itself directly or through other directives or input types.");
                    if (visited.Add(reference)) { pending.Push(reference); }
                }
            }
        }

        void AddEdge(string owner, string reference)
        {
            context.Work(1L + owner.Length + reference.Length);
            if (!edges.TryGetValue(owner, out var references)) { edges.Add(owner, references = []); }
            references.Add(reference);
        }
    }

    private TypeReference ReadType()
    {
        var syntax = new StringBuilder();
        var lists = 0;
        while (Take("["))
        {
            syntax.Append('[');
            lists++;
        }
        var name = ReadReferencedTypeName("A GraphQL type reference requires a named type.");
        syntax.Append(name);
        if (Take("!")) { syntax.Append('!'); }
        while (lists-- > 0)
        {
            Expect("]");
            syntax.Append(']');
            if (Take("!")) { syntax.Append('!'); }
        }
        context.Work(syntax.Length + 1L);
        return new TypeReference(name, syntax.ToString());
    }

    private ConstantValue? ReadDefault(TypeReference type)
    {
        if (!Take("=")) { return null; }
        var value = ReadDefaultValue();
        _defaults.Add(new DefaultValue(type, value));
        return value;
    }

    private ConstantValue ReadDefaultValue()
    {
        var containers = new Stack<ConstantContainer>();
        ConstantValue? completed = null;
        while (true)
        {
            context.Work();
            if (completed is not null)
            {
                if (!containers.TryPeek(out var parent)) { return completed; }
                if (parent.Items is { } items)
                {
                    items.Add(completed);
                }
                else
                {
                    var name = parent.PendingName;
                    ValidationContext.Require(name is not null, "$", "graphql.syntax",
                        "A GraphQL input-object value requires a field name.");
                    parent.Fields!.Add(name, completed);
                    parent.PendingName = null;
                }
                completed = null;
                continue;
            }

            if (containers.TryPeek(out var container))
            {
                if (container.Items is not null)
                {
                    if (Take("]"))
                    {
                        containers.Pop();
                        completed = new ConstantValue(null, container.Items, null);
                        continue;
                    }
                }
                else if (container.PendingName is null)
                {
                    if (Take("}"))
                    {
                        containers.Pop();
                        completed = new ConstantValue(null, null, container.Fields);
                        continue;
                    }
                    var name = ReadName("A GraphQL input-object value requires a field name.");
                    context.Work(name.Length + 1L);
                    ValidationContext.Require(!container.Fields!.ContainsKey(name), "$", "graphql.default",
                        "A GraphQL input-object value cannot repeat a field name.");
                    Expect(":");
                    container.PendingName = name;
                }
            }

            if (Take("["))
            {
                containers.Push(new ConstantContainer(isList: true));
            }
            else if (Take("{"))
            {
                containers.Push(new ConstantContainer(isList: false));
            }
            else
            {
                ValidationContext.Require(
                    Current.Kind is TokenKind.Name or TokenKind.Integer or TokenKind.Float or TokenKind.String,
                    "$", "graphql.syntax", "A GraphQL default value is required.");
                completed = new ConstantValue(_tokens[_position++], null, null);
            }
        }
    }

    private void ValidateDefaults()
    {
        var hasCustomScalarDefault = false;
        foreach (var value in _defaults)
        {
            var pending = new Stack<(ConstantValue Value, TypeReference Type, int Start, int End)>();
            pending.Push((value.Value, value.Type, 0, value.Type.Syntax.Length));
            while (pending.TryPop(out var frame))
            {
                var type = frame.Type;
                var token = frame.Value.Scalar;
                var end = frame.End;
                context.Work(end - frame.Start + (long)(token?.Text.Length ?? 0) + 1);
                var nonNull = type.Syntax[end - 1] == '!';
                if (token is { Kind: TokenKind.Name, Text: "null" })
                {
                    ValidationContext.Require(!nonNull, "$", "graphql.default",
                        "A GraphQL non-null type cannot have a null default.");
                    continue;
                }

                if (nonNull) { end--; }
                if (type.Syntax[frame.Start] == '[')
                {
                    if (frame.Value.Items is { } items)
                    {
                        for (var index = items.Count - 1; index >= 0; index--)
                        {
                            context.Work();
                            pending.Push((items[index], type, frame.Start + 1, end - 1));
                        }
                    }
                    else
                    {
                        pending.Push((frame.Value, type, frame.Start + 1, end - 1));
                    }
                    continue;
                }

                var declaration = IsBuiltInScalar(type.Name) ? null : _types[type.Name];
                if (declaration?.Kind == TypeKind.Scalar)
                {
                    hasCustomScalarDefault = true;
                    continue;
                }
                if (declaration is { Kind: TypeKind.InputObject, InputFields: { } fields } &&
                    frame.Value.Fields is { } supplied)
                {
                    if (declaration.IsOneOf)
                    {
                        ValidationContext.Require(supplied.Count == 1, "$", "graphql.oneof",
                            "A GraphQL OneOf input value must contain exactly one field.");
                        foreach (var suppliedValue in supplied.Values)
                        {
                            context.Work();
                            ValidationContext.Require(suppliedValue.Scalar is not { Kind: TokenKind.Name, Text: "null" },
                                "$", "graphql.oneof", "A GraphQL OneOf input field value cannot be null.");
                        }
                    }
                    foreach (var (name, suppliedValue) in supplied)
                    {
                        context.Work(name.Length + 1L);
                        ValidationContext.Require(fields.TryGetValue(name, out var field), "$", "graphql.default",
                            "A GraphQL input-object value cannot contain an undefined field.");
                        pending.Push((suppliedValue, field.Type, 0, field.Type.Syntax.Length));
                    }
                    foreach (var (name, field) in fields)
                    {
                        context.Work(name.Length + 1L);
                        ValidationContext.Require(field.Type.Syntax[^1] != '!' || field.DefaultValue is not null ||
                            supplied.ContainsKey(name), "$", "graphql.default",
                            "A GraphQL input-object value must contain each required field.");
                    }
                    continue;
                }
                ValidationContext.Require(token is not null, "$", "graphql.default",
                    "A GraphQL default value must be compatible with its declared input type.");
                var valid = type.Name switch
                {
                    "Int" => token.Kind == TokenKind.Integer &&
                        int.TryParse(token.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
                    "Float" => IsValidFloatDefault(token),
                    "String" => token.Kind == TokenKind.String,
                    "Boolean" => token.Kind == TokenKind.Name && token.Text is "true" or "false",
                    "ID" => token.Kind is TokenKind.String or TokenKind.Integer,
                    _ => declaration is { Kind: TypeKind.Enum, EnumValues: { } values } &&
                        token.Kind == TokenKind.Name && values.Contains(token.Text)
                };
                ValidationContext.Require(valid, "$", "graphql.default",
                    "A GraphQL default value must be compatible with its declared input type.");
            }
        }
        ValidateDefaultCycles();
        if (hasCustomScalarDefault)
        {
            Unsupported("GraphQL custom scalar default values cannot be checked without their coercion rules.");
        }
    }

    private bool IsValidFloatDefault(Token token)
    {
        if (token.Kind is not (TokenKind.Integer or TokenKind.Float) ||
            !double.TryParse(token.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
            !double.IsFinite(number))
        {
            return false;
        }
        if (number != 0) { return true; }
        foreach (var character in token.Text)
        {
            context.Work();
            if (character is 'e' or 'E') { break; }
            if (character is >= '1' and <= '9') { return false; }
        }
        return true;
    }

    private void ValidateTypes()
    {
        foreach (var type in _types.Values)
        {
            context.Work(type.Name.Length + 1L);
            if (type.Kind == TypeKind.Enum)
            {
                ValidationContext.Require(type.EnumValues!.Count != 0, "$", "graphql.enum",
                    "A GraphQL enum type must define at least one value.");
                continue;
            }
            if (type.Kind == TypeKind.Union)
            {
                ValidationContext.Require(type.UnionMembers!.Count != 0, "$", "graphql.union",
                    "A GraphQL union must define at least one member type.");
                foreach (var member in type.UnionMembers)
                {
                    context.Work(member.Length + 1L);
                    ValidationContext.Require(_types.TryGetValue(member, out var target) &&
                        target.Kind == TypeKind.Object, "$", "graphql.union",
                        "A GraphQL union member must be a defined object type.");
                }
                continue;
            }
            if (type.Kind == TypeKind.InputObject)
            {
                ValidationContext.Require(type.InputFields!.Count != 0, "$", "graphql.input",
                    "A GraphQL input object must define at least one field.");
                foreach (var inputField in type.InputFields.Values)
                {
                    CheckTypeReference(inputField.Type, input: true);
                }
                continue;
            }
            if (type.Fields is null) { continue; }
            ValidationContext.Require(type.Fields.Count != 0, "$", "graphql.type",
                "A GraphQL object or interface type must define at least one field.");
            foreach (var field in type.Fields.Values)
            {
                CheckTypeReference(field.Type, input: false);
                foreach (var argument in field.Arguments)
                {
                    CheckTypeReference(argument.Type, input: true);
                }
            }
        }

        if (_hasInterfaceSyntax) { ValidateInterfaces(); }
        ValidateInputCycles();
    }

    private void CheckTypeReference(TypeReference type, bool input)
    {
        context.Work(type.Name.Length + 1L);
        if (IsBuiltInScalar(type.Name)) { return; }
        ValidationContext.Require(_types.TryGetValue(type.Name, out var declaration), "$", "graphql.type",
            "A GraphQL field or argument type must be defined.");
        if (input)
        {
            ValidationContext.Require(declaration.Kind is TypeKind.Scalar or TypeKind.Enum or TypeKind.InputObject,
                "$", "graphql.type", "GraphQL arguments and input fields must use input types.");
        }
        else
        {
            ValidationContext.Require(declaration.Kind is TypeKind.Scalar or TypeKind.Enum or TypeKind.Object or
                TypeKind.Interface or TypeKind.Union,
                "$", "graphql.type", "A GraphQL field must use an output type.");
        }
    }

    private void ValidateInterfaces()
    {
        var dependencies = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var type in _types.Values)
        {
            context.Work();
            if (type.ImplementedInterfaces is not { } interfaces) { continue; }
            foreach (var name in interfaces)
            {
                context.Work(name.Length + 1L);
                ValidationContext.Require(_types.TryGetValue(name, out var target) &&
                    target.Kind == TypeKind.Interface && name != type.Name, "$", "graphql.interface",
                    "A GraphQL type must implement a defined, distinct interface.");
            }
            if (type.Kind == TypeKind.Interface)
            {
                context.Work(interfaces.Count + 1L);
                dependencies.Add(type.Name, interfaces.ToArray());
            }
        }

        var states = new Dictionary<string, byte>(StringComparer.Ordinal);
        var pending = new Stack<(string Name, int NextDependency)>();
        foreach (var name in dependencies.Keys)
        {
            context.Work(name.Length + 1L);
            if (states.ContainsKey(name)) { continue; }
            states.Add(name, 1);
            pending.Push((name, 0));
            while (pending.TryPop(out var frame))
            {
                context.Work(frame.Name.Length + 1L);
                var implemented = dependencies[frame.Name];
                if (frame.NextDependency == implemented.Length)
                {
                    states[frame.Name] = 2;
                    continue;
                }

                pending.Push((frame.Name, frame.NextDependency + 1));
                var dependency = implemented[frame.NextDependency];
                var state = states.GetValueOrDefault(dependency);
                ValidationContext.Require(state != 1, "$", "graphql.interface_cycle",
                    "GraphQL interfaces cannot form an implementation cycle.");
                if (state == 0)
                {
                    states.Add(dependency, 1);
                    pending.Push((dependency, 0));
                }
            }
        }

        foreach (var type in _types.Values)
        {
            context.Work();
            if (type.ImplementedInterfaces is not { } interfaces) { continue; }
            foreach (var name in interfaces)
            {
                context.Work(name.Length + 1L);
                var implemented = _types[name];
                foreach (var ancestor in implemented.ImplementedInterfaces!)
                {
                    context.Work(ancestor.Length + 1L);
                    ValidationContext.Require(interfaces.Contains(ancestor), "$", "graphql.interface",
                        "A GraphQL implementing type must declare each interface implemented by its interfaces.");
                }
                ValidateInterfaceFields(type, implemented);
            }
        }
    }

    private void ValidateInterfaceFields(TypeDeclaration type, TypeDeclaration implemented)
    {
        foreach (var required in implemented.Fields!.Values)
        {
            context.Work(required.Name.Length + 1L);
            ValidationContext.Require(type.Fields!.TryGetValue(required.Name, out var field), "$", "graphql.interface",
                "A GraphQL implementing type must define each interface field.");
            ValidationContext.Require(!field.Deprecated || required.Deprecated, "$", "graphql.interface",
                "An implementing field cannot be deprecated unless the interface field is deprecated.");
            ValidationContext.Require(IsValidInterfaceFieldType(field.Type, required.Type), "$", "graphql.interface",
                "An implementing field must return the interface field's type or a subtype.");

            var arguments = new Dictionary<string, Argument>(StringComparer.Ordinal);
            foreach (var argument in field.Arguments)
            {
                context.Work(argument.Name.Length + 1L);
                arguments.Add(argument.Name, argument);
            }
            foreach (var argument in required.Arguments)
            {
                context.Work(argument.Name.Length + argument.Type.Syntax.Length + 1L);
                ValidationContext.Require(arguments.TryGetValue(argument.Name, out var provided) &&
                    provided.Type.Syntax == argument.Type.Syntax, "$", "graphql.interface",
                    "An implementing field must retain each interface argument with the same type.");
                arguments.Remove(argument.Name);
            }
            foreach (var additional in arguments.Values)
            {
                context.Work(additional.Name.Length + 1L);
                ValidationContext.Require(additional.Type.Syntax[^1] != '!' || additional.DefaultValue is not null,
                    "$", "graphql.interface", "An additional implementing-field argument cannot be required.");
            }
        }
    }

    private bool IsValidInterfaceFieldType(TypeReference actual, TypeReference expected)
    {
        var actualStart = 0;
        var actualEnd = actual.Syntax.Length;
        var expectedStart = 0;
        var expectedEnd = expected.Syntax.Length;
        while (true)
        {
            context.Work();
            if (actual.Syntax[actualEnd - 1] == '!')
            {
                actualEnd--;
                if (expected.Syntax[expectedEnd - 1] == '!') { expectedEnd--; }
            }
            else if (expected.Syntax[expectedEnd - 1] == '!')
            {
                return false;
            }

            var actualList = actual.Syntax[actualStart] == '[';
            var expectedList = expected.Syntax[expectedStart] == '[';
            if (actualList != expectedList) { return false; }
            if (actualList)
            {
                actualStart++;
                actualEnd--;
                expectedStart++;
                expectedEnd--;
                continue;
            }
            break;
        }

        context.Work(actual.Name.Length + expected.Name.Length + 1L);
        if (actual.Name == expected.Name) { return true; }
        if (!_types.TryGetValue(actual.Name, out var actualType) ||
            !_types.TryGetValue(expected.Name, out var expectedType))
        {
            return false;
        }
        if (expectedType.Kind == TypeKind.Interface &&
            (actualType.Kind is TypeKind.Object or TypeKind.Interface))
        {
            return actualType.ImplementedInterfaces!.Contains(expected.Name);
        }
        if (expectedType.Kind == TypeKind.Union && actualType.Kind == TypeKind.Object)
        {
            foreach (var member in expectedType.UnionMembers!)
            {
                context.Work(member.Length + 1L);
                if (member == actual.Name) { return true; }
            }
        }
        return false;
    }

    private void ValidateInputCycles()
    {
        var dependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var type in _types.Values)
        {
            if (type.Kind != TypeKind.InputObject) { continue; }
            var required = new List<string>();
            foreach (var field in type.InputFields!.Values)
            {
                context.Work(field.Type.Name.Length + 1L);
                if (field.Type.IsRequiredSingular && _types.TryGetValue(field.Type.Name, out var target) &&
                    target.Kind == TypeKind.InputObject)
                {
                    required.Add(target.Name);
                }
            }
            dependencies.Add(type.Name, required);
        }

        var states = new Dictionary<string, byte>(StringComparer.Ordinal);
        var pending = new Stack<(string Name, int NextDependency)>();
        foreach (var name in dependencies.Keys)
        {
            if (states.ContainsKey(name)) { continue; }
            states.Add(name, 1);
            pending.Push((name, 0));
            while (pending.TryPop(out var frame))
            {
                context.Work();
                var required = dependencies[frame.Name];
                if (frame.NextDependency == required.Count)
                {
                    states[frame.Name] = 2;
                    continue;
                }

                pending.Push((frame.Name, frame.NextDependency + 1));
                var dependency = required[frame.NextDependency];
                var state = states.GetValueOrDefault(dependency);
                ValidationContext.Require(state != 1, "$", "graphql.input_cycle",
                    "GraphQL input objects cannot form a cycle through required singular fields.");
                if (state == 0)
                {
                    states.Add(dependency, 1);
                    pending.Push((dependency, 0));
                }
            }
        }
    }

    private void ValidateDefaultCycles()
    {
        var visited = new HashSet<(string Owner, string Field)>();
        foreach (var type in _types.Values)
        {
            if (type.Kind != TypeKind.InputObject) { continue; }
            var pending = new Stack<DefaultCycleStep>();
            pending.Push(new VisitInputValue(type, null));
            while (pending.TryPop(out var step))
            {
                context.Work();
                switch (step)
                {
                    case LeaveInputDefault leave:
                        visited.Remove((leave.Owner, leave.Field));
                        break;
                    case EnterInputDefault enter:
                        ValidationContext.Require(visited.Add((enter.Owner, enter.Field)), "$",
                            "graphql.default_cycle",
                            "GraphQL input-object defaults cannot form a cycle.");
                        pending.Push(new LeaveInputDefault(enter.Owner, enter.Field));
                        pending.Push(new VisitInputValue(enter.Type, enter.Value));
                        break;
                    case VisitInputValue visit:
                        if (visit.Value?.Items is { } items)
                        {
                            for (var index = items.Count - 1; index >= 0; index--)
                            {
                                context.Work();
                                pending.Push(new VisitInputValue(visit.Type, items[index]));
                            }
                            break;
                        }
                        if (visit.Value?.Scalar is not null) { break; }

                        var supplied = visit.Value?.Fields;
                        foreach (var (name, field) in visit.Type.InputFields!)
                        {
                            context.Work(name.Length + 1L);
                            if (!_types.TryGetValue(field.Type.Name, out var target) ||
                                target.Kind != TypeKind.InputObject)
                            {
                                continue;
                            }
                            if (supplied is not null && supplied.TryGetValue(name, out var value))
                            {
                                pending.Push(new VisitInputValue(target, value));
                            }
                            else if (field.DefaultValue is { } defaultValue)
                            {
                                pending.Push(new EnterInputDefault(target, defaultValue, visit.Type.Name, name));
                            }
                        }
                        break;
                }
            }
        }
    }

    private void ValidateRoots()
    {
        if (!_hasSchema && _schemaExtensions.Count == 0)
        {
            AddDefaultRoot("query", "Query");
            AddDefaultRoot("mutation", "Mutation");
            AddDefaultRoot("subscription", "Subscription");
        }

        ValidationContext.Require(_roots.ContainsKey("query"), "$", "graphql.schema",
            "A GraphQL schema must define a query root type.");
        var usedTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in _roots.Values)
        {
            context.Work(root.Length + 1L);
            ValidationContext.Require(_types.TryGetValue(root, out var declaration) && declaration.Kind == TypeKind.Object,
                "$", "graphql.schema", "A GraphQL root operation type must be a defined object type.");
            ValidationContext.Require(usedTypes.Add(root), "$", "graphql.schema",
                "GraphQL root operation types must be distinct.");
        }
    }

    private void AddDefaultRoot(string kind, string name)
    {
        context.Work(name.Length + 1L);
        if (_types.ContainsKey(name))
        {
            _roots.Add(kind, name);
        }
    }

    private static bool IsBuiltInScalar(string name) =>
        name is "Int" or "Float" or "String" or "Boolean" or "ID";

    private string ReadReferencedTypeName(string detail)
    {
        var name = ReadName(detail);
        if (name.StartsWith("__", StringComparison.Ordinal))
        {
            Unsupported("GraphQL introspection type references are not supported.");
        }
        return name;
    }

    private string ReadUserName(string detail)
    {
        var name = ReadName(detail);
        ValidationContext.Require(!name.StartsWith("__", StringComparison.Ordinal), "$", "graphql.name",
            "GraphQL names beginning with two underscores are reserved.");
        return name;
    }

    private string ReadName(string detail)
    {
        ValidationContext.Require(Current.Kind == TokenKind.Name, "$", "graphql.syntax", detail);
        return _tokens[_position++].Text;
    }

    private void ReadOptionalDescription()
    {
        if (Current.Kind == TokenKind.String) { _position++; }
    }

    private bool Take(string punctuation)
    {
        if (Current.Text != punctuation) { return false; }
        _position++;
        return true;
    }

    private void Expect(string punctuation) =>
        ValidationContext.Require(Take(punctuation), "$", "graphql.syntax",
            $"The GraphQL document requires '{punctuation}'.");

    private Token Current => _tokens[_position];

    [DoesNotReturn]
    private static void Invalid(string code, string detail) =>
        ValidationContext.Fail(DocumentValidationStatus.Invalid, "$", code, detail);

    [DoesNotReturn]
    private static void Unsupported(string detail) =>
        ValidationContext.Fail(DocumentValidationStatus.Unsupported, "$", "graphql.unsupported", detail);

    private enum TokenKind { Name, Punctuation, Integer, Float, String, End }

    private enum TypeKind { Object, Interface, Scalar, Enum, InputObject, Union }

    private sealed record Token(TokenKind Kind, string Text, int Start, int End);

    private sealed record TypeReference(string Name, string Syntax)
    {
        internal bool IsRequiredSingular => Syntax[0] != '[' && Syntax[^1] == '!';
    }

    private sealed record Argument(string Name, TypeReference Type, ConstantValue? DefaultValue, bool Deprecated = false);
    private sealed record DirectiveDefinition(Dictionary<string, Argument> Arguments, bool Repeatable, HashSet<string> Locations);
    private sealed record CustomDirectiveApplication(string Name, string Location, bool Repeated,
        Dictionary<string, ConstantValue> Arguments, string? DependencyOwner);

    private readonly record struct DirectiveApplications(bool Deprecated, bool OneOf, bool SpecifiedBy);

    private sealed record InputField(TypeReference Type, ConstantValue? DefaultValue, bool Deprecated);

    private sealed record ConstantValue(Token? Scalar, List<ConstantValue>? Items,
        Dictionary<string, ConstantValue>? Fields);

    private sealed class ConstantContainer(bool isList)
    {
        internal List<ConstantValue>? Items { get; } = isList ? [] : null;
        internal Dictionary<string, ConstantValue>? Fields { get; } = isList ? null : new(StringComparer.Ordinal);
        internal string? PendingName { get; set; }
    }

    private sealed record DefaultValue(TypeReference Type, ConstantValue Value);

    private abstract record DefaultCycleStep;

    private sealed record VisitInputValue(TypeDeclaration Type, ConstantValue? Value) : DefaultCycleStep;

    private sealed record EnterInputDefault(TypeDeclaration Type, ConstantValue Value, string Owner, string Field)
        : DefaultCycleStep;

    private sealed record LeaveInputDefault(string Owner, string Field) : DefaultCycleStep;

    private sealed record Field(string Name, TypeReference Type, List<Argument> Arguments, int Start, int End,
        bool Deprecated);

    private sealed record TypeDeclaration(string Name, TypeKind Kind, Dictionary<string, Field>? Fields,
        Dictionary<string, InputField>? InputFields = null, HashSet<string>? UnionMembers = null,
        HashSet<string>? EnumValues = null, bool IsOneOf = false, HashSet<string>? ImplementedInterfaces = null,
        bool HasSpecifiedBy = false);
}
