// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace XRegistry.Validation;

internal sealed class AvroSyntax(string format, ValidationContext context, AvroSyntax? parent = null)
{
    private readonly Dictionary<string, AvroType> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AvroType> _protocolNameOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<AvroField, (JsonElement Value, string Path, bool IdlDeclaration)> _defaults = [];
    private readonly bool _enumDefaults = format.Equals("Avro/1.11.0", StringComparison.OrdinalIgnoreCase);
    private readonly bool _protocol = IsProtocolFormat(format);
    internal IReadOnlyDictionary<string, AvroType> NamedTypes => _names;

    internal static bool IsFormat(string format)
        => format.Equals("Avro/1.8.2", StringComparison.OrdinalIgnoreCase)
        || format.Equals("Avro/1.11.0", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProtocolFormat(string format) =>
        format.Equals("AvroProtocol/1.12.0", StringComparison.OrdinalIgnoreCase);

    internal AvroType Parse(ReadOnlyMemory<byte> bytes, Action<JsonElement, AvroType>? validatedRoot = null)
    {
        using var json = context.ReadJson(bytes);
        var schema = Read(json.RootElement, "", "$");
        ValidateDefaults();
        validatedRoot?.Invoke(json.RootElement, schema);
        return schema;
    }

    internal void ReadProtocol(JsonElement root, JsonElement? importedMainSchemas = null,
        JsonElement? validationTypeSchemas = null, IReadOnlyDictionary<string, string>? messageNamespaces = null,
        IReadOnlySet<int>? idlTypeIndices = null, IReadOnlySet<string>? idlMessageNames = null,
        Action<AvroSyntax>? validateImportedProtocols = null)
    {
        SchemaJson.Object(root, "$");
        var protocol = SchemaJson.String(SchemaJson.Member(root, "protocol", "$"), "$/protocol");
        ValidationContext.Require(FullName(protocol), "$/protocol", "avro.protocol",
            "An Avro protocol name must be a valid fullname.");
        var declaredNamespace = root.TryGetProperty("namespace", out var namespaceValue)
            ? SchemaJson.String(namespaceValue, "$/namespace") : "";
        var lastDot = protocol.LastIndexOf('.');
        var ns = ProtocolNamespace(protocol, declaredNamespace);
        ValidationContext.Require(lastDot >= 0 || ns.Length == 0 || FullName(ns), "$/namespace", "avro.namespace",
            "An Avro protocol namespace must be a dot-separated sequence of names.");
        if (root.TryGetProperty("doc", out var documentation)) { SchemaJson.String(documentation, "$/doc"); }
        if (root.TryGetProperty("types", out var types))
        {
            SchemaJson.Array(types, "$/types");
            var index = 0;
            foreach (var type in types.EnumerateArray())
            {
                var typeIndex = index++;
                var path = "$/types/" + typeIndex.ToString(CultureInfo.InvariantCulture);
                ValidationContext.Require(type.ValueKind == JsonValueKind.Object &&
                    type.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    kind.GetString() is "record" or "error" or "enum" or "fixed", path, "avro.type_declaration",
                    "A protocol type must declare a record, error, enum, or fixed type.");
                if (validationTypeSchemas is null) { Read(type, ns, path, idlTypeIndices?.Contains(typeIndex) == true); }
            }
        }
        if (validationTypeSchemas is { } sourceSchemas)
        {
            SchemaJson.Array(sourceSchemas, "$/import/schema");
            var index = 0;
            foreach (var schema in sourceSchemas.EnumerateArray())
            {
                var typeIndex = index++;
                Read(schema, "", "$/import/schema/" + typeIndex.ToString(CultureInfo.InvariantCulture),
                    idlTypeIndices?.Contains(typeIndex) == true);
            }
        }
        validateImportedProtocols?.Invoke(this);
        if (root.TryGetProperty("messages", out var messages))
        {
            SchemaJson.Object(messages, "$/messages");
            foreach (var message in messages.EnumerateObject())
            {
                var messageNamespace = messageNamespaces is not null &&
                    messageNamespaces.TryGetValue(message.Name, out var sourceNamespace) ? sourceNamespace : ns;
                ReadProtocolMessage(message.Name, message.Value, messageNamespace,
                    idlMessageNames?.Contains(message.Name) == true);
            }
        }
        if (importedMainSchemas is { } schemas)
        {
            var index = 0;
            foreach (var schema in schemas.EnumerateArray())
            {
                Read(schema, "", "$/import/schema/" + (index++).ToString(CultureInfo.InvariantCulture));
            }
        }
        ValidateDefaults();
    }

    internal AvroSyntax CreateImportedProtocolScope() => new(format, context, this);

    internal void ReadImportedProtocolType(JsonElement schema, int index, bool idlDeclaration)
        => Read(schema, "", "$/import/schema/" + index.ToString(CultureInfo.InvariantCulture), idlDeclaration);

    internal void ReadProtocolMessage(string name, JsonElement message, string ns, bool idlDeclaration)
    {
        var path = SchemaJson.Path("$/messages", name);
        ValidationContext.Require(SchemaJson.Identifier(name), path, "avro.message",
            "An Avro message name must be a valid identifier.");
        SchemaJson.Object(message, path);
        if (message.TryGetProperty("doc", out var documentation))
        {
            SchemaJson.String(documentation, path + "/doc");
        }
        ReadFields(new("record"), SchemaJson.Member(message, "request", path), ns,
            path + "/request", idlDeclaration);
        var response = Read(SchemaJson.Member(message, "response", path), ns, path + "/response");
        var errorCount = 0;
        if (message.TryGetProperty("errors", out var errors))
        {
            SchemaJson.Array(errors, path + "/errors");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var error in errors.EnumerateArray())
            {
                var errorPath = path + "/errors/" + (index++).ToString(CultureInfo.InvariantCulture);
                ValidationContext.Require(error.ValueKind == JsonValueKind.String, errorPath, "avro.error",
                    "A declared protocol error must reference an error type by name.");
                var type = Read(error, ns, errorPath);
                ValidationContext.Require(type.IsError, errorPath, "avro.error",
                    "A declared protocol error must resolve to an error type.");
                ValidationContext.Require(names.Add(type.Name!), errorPath, "avro.union",
                    "A declared error union cannot repeat a fullname.");
            }
            errorCount = index;
        }
        if (message.TryGetProperty("one-way", out var oneWay))
        {
            SchemaJson.Boolean(oneWay, path + "/one-way");
            ValidationContext.Require(!oneWay.GetBoolean() || response.Kind == "null" && errorCount == 0,
                path + "/one-way", "avro.one_way",
                "A one-way message requires a null response and no declared errors.");
        }
    }

    internal static string ProtocolNamespace(JsonElement protocol)
    {
        var name = protocol.GetProperty("protocol").GetString()!;
        var declaredNamespace = protocol.TryGetProperty("namespace", out var namespaceValue)
            ? namespaceValue.GetString()! : "";
        return ProtocolNamespace(name, declaredNamespace);
    }

    private static string ProtocolNamespace(string name, string declaredNamespace)
    {
        var separator = name.LastIndexOf('.');
        return separator >= 0 ? name[..separator] : declaredNamespace;
    }

    private void RegisterProtocolName(string name, AvroType type, string path)
    {
        context.Work(name.Length + 1, path);
        ValidationContext.Require(!_protocolNameOwners.TryGetValue(name, out var owner) || ReferenceEquals(owner, type),
            path, "avro.alias", "An Avro fullname or alias cannot belong to different named types.");
        _protocolNameOwners.TryAdd(name, type);
    }

    internal void ValidateDefaults()
    {
        foreach (var (field, value) in _defaults)
        {
            Default(field.Type, value.Value, value.Path, 1, value.IdlDeclaration);
        }
    }

    private AvroType Read(JsonElement schema, string ns, string path, bool idlDeclaration = false)
    {
        context.Work(1, path);
        if (schema.ValueKind == JsonValueKind.String)
        {
            return Reference(schema.GetString()!, ns, path);
        }
        if (schema.ValueKind == JsonValueKind.Array)
        {
            ValidationContext.Require(schema.GetArrayLength() > 0, path, "avro.union", "An Avro union requires at least one branch.");
            var union = new AvroType("union");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in schema.EnumerateArray())
            {
                ValidationContext.Require(element.ValueKind != JsonValueKind.Array, path, "avro.union", "Unions cannot directly contain unions.");
                var branch = Read(element, ns, path + "/" + union.Branches.Count.ToString(CultureInfo.InvariantCulture),
                    idlDeclaration);
                ValidationContext.Require(keys.Add(branch.Name ?? branch.Kind), path, "avro.union", "A union cannot repeat a type or fullname.");
                union.Branches.Add(branch);
            }
            return union;
        }

        SchemaJson.Object(schema, path);
        var kind = SchemaJson.String(SchemaJson.Member(schema, "type", path), path + "/type");
        if (schema.TryGetProperty("logicalType", out var logicalType))
        {
            SchemaJson.String(logicalType, path + "/logicalType");
        }
        if (schema.TryGetProperty("doc", out var documentation))
        {
            SchemaJson.String(documentation, path + "/doc");
        }
        var isError = _protocol && kind == "error";
        if (isError) { kind = "record"; }
        if (kind is not ("record" or "enum" or "fixed" or "array" or "map"))
        {
            var referenced = Reference(kind, ns, path + "/type");
            if (Primitive(kind)) { ApplyDecimal(referenced, schema, path); }
            return referenced;
        }

        var type = new AvroType(kind) { IsError = isError };
        if (kind is "record" or "enum" or "fixed")
        {
            var name = SchemaJson.String(SchemaJson.Member(schema, "name", path), path + "/name");
            var declaredNamespace = schema.TryGetProperty("namespace", out var namespaceValue)
                ? SchemaJson.String(namespaceValue, path + "/namespace") : ns;
            ValidationContext.Require(FullName(name) && !Primitive(name.Split('.')[^1]), path + "/name",
                "avro.name", "An Avro fullname cannot be invalid or redefine a primitive.");
            if (!name.Contains('.'))
            {
                ValidationContext.Require(declaredNamespace.Length == 0 || FullName(declaredNamespace), path + "/namespace",
                    "avro.namespace", "The namespace must be a dot-separated sequence of names.");
                name = declaredNamespace.Length == 0 ? name : declaredNamespace + "." + name;
            }
            type.Name = name;
            type.DeclarationPath = path;
            var lastDot = name.LastIndexOf('.');
            ns = lastDot < 0 ? "" : name[..lastDot];
            ValidationContext.Require(_names.TryAdd(name, type), path + "/name", "avro.duplicate_name", "An Avro fullname is already defined.");
            if (_protocol) { RegisterProtocolName(name, type, path + "/name"); }
            if (schema.TryGetProperty("aliases", out var aliases))
            {
                type.Aliases.AddRange(SchemaJson.Strings(aliases, path + "/aliases"));
                if (_protocol)
                {
                    var fullNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var alias in type.Aliases)
                    {
                        context.Work(alias.Length + ns.Length, path + "/aliases");
                        var fullName = alias.Contains('.') || ns.Length == 0 ? alias : ns + "." + alias;
                        ValidationContext.Require(fullNames.Add(fullName), path + "/aliases", "avro.alias",
                            "An Avro type cannot repeat an alias fullname.");
                        RegisterProtocolName(fullName, type, path + "/aliases");
                    }
                }
            }
        }

        switch (kind)
        {
            case "record":
                var fields = SchemaJson.Member(schema, "fields", path);
                ReadFields(type, fields, ns, path + "/fields", idlDeclaration);
                break;
            case "enum":
                var symbols = SchemaJson.Member(schema, "symbols", path);
                foreach (var symbol in SchemaJson.Strings(symbols, path + "/symbols"))
                {
                    ValidationContext.Require(SchemaJson.Identifier(symbol), path + "/symbols", "avro.symbol", "Invalid enum symbol.");
                    type.Symbols.Add(symbol);
                }
                if ((_enumDefaults || _protocol) && schema.TryGetProperty("default", out var enumDefault))
                {
                    type.EnumDefault = SchemaJson.String(enumDefault, path + "/default");
                    ValidationContext.Require(type.Symbols.Contains(type.EnumDefault), path + "/default", "avro.default", "An enum default must name a declared symbol.");
                }
                break;
            case "fixed":
                var size = SchemaJson.Member(schema, "size", path);
                ValidationContext.Require(size.ValueKind == JsonValueKind.Number && size.TryGetInt32(out var length) && length >= 0,
                    path + "/size", "avro.fixed_size", "A fixed size must be a nonnegative 32-bit integer.");
                type.Size = size.GetInt32();
                break;
            case "array":
                type.Item = Read(SchemaJson.Member(schema, "items", path), ns, path + "/items", idlDeclaration);
                break;
            case "map":
                type.Item = Read(SchemaJson.Member(schema, "values", path), ns, path + "/values", idlDeclaration);
                break;
        }
        ApplyDecimal(type, schema, path);
        return type;
    }

    private void ApplyDecimal(AvroType type, JsonElement schema, string path)
    {
        if (_protocol || !schema.TryGetProperty("logicalType", out var logicalType) ||
            logicalType.GetString() != "decimal" || type.Kind is not ("bytes" or "fixed"))
        {
            return;
        }
        if (!schema.TryGetProperty("precision", out var precisionValue) ||
            !Integer(precisionValue, out var precision) || precision <= 0)
        {
            return;
        }
        var scale = BigInteger.Zero;
        if (schema.TryGetProperty("scale", out var scaleValue) &&
            (!Integer(scaleValue, out scale) || scale < 0 || scale > precision))
        {
            return;
        }
        if (type.Kind == "fixed")
        {
            if (type.Size == 0 || precision > (long)type.Size * 3) { return; }
            var size = (long)type.Size + 1;
            if (size > context.Options.MaxWork / size)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path + "/precision", "limit.work",
                    "Exact fixed decimal capacity checking exceeds the integer work budget.");
            }
            context.Work(size * size, path + "/precision");
            var digits = precision + 1;
            if (digits > context.Options.MaxWork / digits || type.Size > int.MaxValue / 8)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path + "/precision", "limit.work",
                    "Exact fixed decimal capacity checking exceeds the integer work budget.");
            }
            context.Work((long)(digits * digits), path + "/precision");
            var maximum = (BigInteger.One << (type.Size * 8 - 1)) - 1;
            if (BigInteger.Pow(10, (int)precision) > maximum) { return; }
        }
        type.DecimalPrecision = precision;
        type.DecimalScale = scale;

        bool Integer(JsonElement value, out BigInteger number)
        {
            number = default;
            if (value.ValueKind != JsonValueKind.Number) { return false; }
            var text = value.GetRawText();
            var length = text.Length + 1L;
            if (length > context.Options.MaxWork / length)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.work",
                    "Decimal annotation integer parsing exceeds the text work budget.");
            }
            context.Work(length * length, path);
            return BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
        }
    }

    private void ReadFields(AvroType type, JsonElement fields, string ns, string path, bool idlDeclaration = false)
    {
        SchemaJson.Array(fields, path);
        var owners = _protocol ? new Dictionary<string, AvroField>(StringComparer.Ordinal) : null;
        foreach (var fieldValue in fields.EnumerateArray())
        {
            context.Work(path: path);
            var fieldPath = path + "/" + type.Fields.Count.ToString(CultureInfo.InvariantCulture);
            SchemaJson.Object(fieldValue, fieldPath);
            var name = SchemaJson.String(SchemaJson.Member(fieldValue, "name", fieldPath), fieldPath + "/name");
            ValidationContext.Require(SchemaJson.Identifier(name), fieldPath + "/name", "avro.field_name", "Invalid record field name.");
            var fieldType = Read(SchemaJson.Member(fieldValue, "type", fieldPath), ns, fieldPath + "/type",
                idlDeclaration);
            var field = new AvroField(name, fieldType, fieldValue.TryGetProperty("default", out var defaultValue));
            ValidationContext.Require(type.Fields.TryAdd(name, field), fieldPath, "avro.duplicate_field", "Record field names must be unique.");
            RegisterName(name, field, fieldPath + "/name");
            if (field.HasDefault)
            {
                _defaults.Add(field, (defaultValue, fieldPath + "/default", idlDeclaration));
            }
            if (fieldValue.TryGetProperty("aliases", out var aliases))
            {
                field.Aliases.AddRange(SchemaJson.Strings(aliases, fieldPath + "/aliases"));
                if (owners is not null)
                {
                    foreach (var alias in field.Aliases)
                    {
                        RegisterName(alias, field, fieldPath + "/aliases");
                    }
                }
            }
            if (fieldValue.TryGetProperty("doc", out var doc))
            {
                SchemaJson.String(doc, fieldPath + "/doc");
            }
            if (fieldValue.TryGetProperty("order", out var order))
            {
                ValidationContext.Require(SchemaJson.String(order, fieldPath + "/order") is "ascending" or "descending" or "ignore",
                    fieldPath + "/order", "avro.order", "Unknown field ordering.");
            }

        }

        void RegisterName(string name, AvroField field, string namePath)
        {
            if (owners is null)
            {
                return;
            }
            context.Work(name.Length + 1, namePath);
            ValidationContext.Require(!owners.TryGetValue(name, out var owner) || ReferenceEquals(owner, field),
                namePath, "avro.alias", "Field names and aliases must have unique owners within a record.");
            owners.TryAdd(name, field);
        }
    }

    private AvroType Reference(string name, string ns, string path)
    {
        if (Primitive(name))
        {
            return new(name);
        }
        var fullName = name.Contains('.') || ns.Length == 0 ? name : ns + "." + name;
        ValidationContext.Require(_names.TryGetValue(fullName, out var type) ||
            parent is not null && parent._names.TryGetValue(fullName, out type), path, "avro.unknown_name",
            $"'{name}' is not a primitive or a previously declared fullname.");
        return type!;
    }

    private void Default(AvroType type, JsonElement value, string path, int depth, bool firstUnionBranchOnly = false)
    {
        context.Work(1, path);
        if (depth > context.Options.MaxDepth)
        {
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.depth", "Avro default expansion exceeded the nesting limit.");
        }
        var valid = type.Kind switch
        {
            "null" => value.ValueKind == JsonValueKind.Null,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "int" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
            "long" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "float" => value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out var number) && float.IsFinite(number),
            "double" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number),
            "string" => value.ValueKind == JsonValueKind.String,
            "bytes" or "fixed" => value.ValueKind == JsonValueKind.String && value.GetString()!.All(c => c <= 255)
                && (type.Kind == "bytes" || value.GetString()!.Length == type.Size),
            "enum" => value.ValueKind == JsonValueKind.String && type.Symbols.Contains(value.GetString()!),
            "record" or "map" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "union" => true,
            _ => false,
        };
        ValidationContext.Require(valid, path, "avro.default", $"The default does not conform to its '{type.Kind}' schema.");
        switch (type.Kind)
        {
            case "union":
                if (!_protocol || firstUnionBranchOnly)
                {
                    Default(type.Branches[0], value, path, depth + 1);
                    break;
                }
                foreach (var branch in type.Branches)
                {
                    try
                    {
                        Default(branch, value, path, depth + 1);
                        return;
                    }
                    catch (ValidationFailure failure) when (failure.Status == DocumentValidationStatus.Invalid &&
                        failure.Diagnostic.Code == "avro.default")
                    {
                        // Avro 1.12 defaults use the first matching union schema.
                    }
                }
                ValidationContext.Fail(DocumentValidationStatus.Invalid, path, "avro.default",
                    "The default does not conform to any union branch.");
                break;
            case "array":
                foreach (var item in value.EnumerateArray())
                {
                    Default(type.Item!, item, path, depth + 1);
                }
                break;
            case "map":
                foreach (var property in value.EnumerateObject())
                {
                    Default(type.Item!, property.Value, SchemaJson.Path(path, property.Name), depth + 1);
                }
                break;
            case "record":
                foreach (var field in type.Fields.Values)
                {
                    if (!value.TryGetProperty(field.Name, out var fieldValue))
                    {
                        ValidationContext.Require(_defaults.TryGetValue(field, out var fieldDefault) ||
                            parent is not null && parent._defaults.TryGetValue(field, out fieldDefault),
                            SchemaJson.Path(path, field.Name),
                            "avro.default", "A record default is missing a field with no default.");
                        fieldValue = fieldDefault.Value;
                    }
                    Default(field.Type, fieldValue, SchemaJson.Path(path, field.Name), depth + 1);
                }
                break;
        }
    }

    internal static bool FullName(string name) => name.Split('.').All(SchemaJson.Identifier);
    internal static bool Primitive(string name) => name is "null" or "boolean" or "int" or "long" or "float" or "double" or "bytes" or "string";
}

internal sealed class AvroType(string kind)
{
    internal bool IsError { get; init; }
    internal string Kind { get; } = kind;
    internal string? Name { get; set; }
    internal string DeclarationPath { get; set; } = "$";
    internal AvroType? Item { get; set; }
    internal List<AvroType> Branches { get; } = [];
    internal Dictionary<string, AvroField> Fields { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> Symbols { get; } = new(StringComparer.Ordinal);
    internal List<string> Aliases { get; } = [];
    internal string? EnumDefault { get; set; }
    internal int Size { get; set; }
    internal BigInteger? DecimalPrecision { get; set; }
    internal BigInteger DecimalScale { get; set; }
}

internal sealed class AvroField(string name, AvroType type, bool hasDefault)
{
    internal string Name { get; } = name;
    internal AvroType Type { get; } = type;
    internal bool HasDefault { get; } = hasDefault;
    internal List<string> Aliases { get; } = [];
}
