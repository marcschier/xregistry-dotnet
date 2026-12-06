// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.RegularExpressions;

namespace XRegistry.Validation;

public static partial class ApiOperationDocumentResolver
{
    [GeneratedRegex(@"\A(?:_*[A-Za-z0-9][A-Za-z0-9_]*\.)*_*[A-Za-z0-9][A-Za-z0-9_]*#_*[A-Za-z0-9][A-Za-z0-9_]*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SmithyRootShapeId();

    [GeneratedRegex(@"\A(?:/(?:[^~]|~[01])*)*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SmithyTraitDiffPointer();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z_0-9]*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SmithyEnumConstantName();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?[Zz]\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SmithyUtcTimestamp();

    [GeneratedRegex(@"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SmithyEncodedNumber();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z_0-9-]*(?::[A-Za-z_][A-Za-z_0-9-]*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SmithyXmlName();

    [GeneratedRegex(@"\A[!#$%&'*+.^_`|~0-9A-Za-z-]+\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SmithyHttpHeaderName();

    [GeneratedRegex(@"\A(?:[A-Za-z0-9._~!$&'()*+,;=-]|%[A-Fa-f0-9]{2})*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SmithyHostPrefixLiteral();

    private static bool IsSmithyNamespaceUri(string value) => ApiUriSyntax.IsReference(value, out _);

    private static ApiOperationResolutionResult ResolveSmithyOperation(JsonElement root, string shapeId,
        Uri? documentUri, ValidationContext budget)
    {
        try
        {
            ValidationContext.Require(root.ValueKind == JsonValueKind.Object, "$", "document.root",
                "A Smithy JSON AST must be an object.");
            ValidationContext.Require(root.TryGetProperty("smithy", out var version) &&
                version.ValueKind == JsonValueKind.String && version.GetString() is "2" or "2.0",
                "$/smithy", "document.smithy_version", "The Smithy AST version must be '2' or '2.0'.");
            ValidationContext.Require(root.TryGetProperty("shapes", out var shapes) &&
                shapes.ValueKind == JsonValueKind.Object, "$/shapes", "document.shapes",
                "A Smithy API document must contain a shapes object.");
            ValidationContext.Require(IsSmithyShapeId(shapeId), "$/selector", "selector.shape_id",
                "A Smithy operation selector must be an absolute root shape ID.");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var preludeNames = new HashSet<string>(s_smithyPreludeKinds.Keys, StringComparer.OrdinalIgnoreCase);
            var hasOperation = false;
            foreach (var shape in shapes.EnumerateObject())
            {
                budget.Work();
                var path = "$/shapes/" + Escape(shape.Name);
                ValidationContext.Require(shape.Value.ValueKind == JsonValueKind.Object &&
                    shape.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String,
                    path, "document.shape", "A Smithy shape must be an object with a type.");
                var kind = shape.Value.GetProperty("type").GetString();
                if (kind == "apply" || shape.Value.TryGetProperty("mixins", out _))
                {
                    return ResolveSmithyAstWithAssembly(shapes, shapeId, documentUri, budget);
                }
                ValidationContext.Require(IsSmithyShapeId(shape.Name) && names.Add(shape.Name) &&
                    (!preludeNames.Contains(shape.Name) || SmithyPreludeKind(shape.Name) is not null),
                    path, "document.shape_id", "Smithy root shape IDs must be absolute and case-insensitively unique.");
                hasOperation |= kind == "operation";
            }
            ValidationContext.Require(hasOperation, "$/shapes", "document.operations",
                "A Smithy API model must contain an operation shape.");
            if (!shapes.TryGetProperty(shapeId, out var operation))
            {
                return Failure(ApiOperationResolutionStatus.NotFound, "selection.not_found",
                    "The exact Smithy operation shape ID is absent.");
            }
            if (operation.GetProperty("type").GetString() != "operation")
            {
                return Failure(ApiOperationResolutionStatus.Invalid, "selection.not_operation",
                    "The selected Smithy shape is not an operation.", "$/shapes/" + Escape(shapeId));
            }
            var closure = CheckSmithyOperationClosure(shapes, shapeId, operation, budget);
            return Selected(operation, "$/shapes/" + Escape(shapeId), documentUri, warnings: closure.Warnings);
        }
        catch (ValidationFailure failure)
        {
            return failure.Status == DocumentValidationStatus.Unsupported
                ? Failure(ApiOperationResolutionStatus.Unsupported, failure.Diagnostic.Code,
                    failure.Diagnostic.Detail, failure.Diagnostic.Path)
                : ParseFailure(failure, failure.Diagnostic.Code, failure.Diagnostic.Path);
        }
    }

    private static SmithyClosure CheckSmithyOperationClosure(JsonElement shapes, string shapeId,
        JsonElement operation, ValidationContext budget)
    {
        var closure = new SmithyClosure(shapes, budget);
        closure.Visit(shapeId, 0, "operation");
        closure.ValidateRecursion();
        closure.ValidateInputOutputUsage();
        closure.ValidateResourceDeclarations();
        closure.ValidateResourceOperationIdentifiers(shapeId, operation);
        closure.ValidateServiceBindings(shapeId, operation);
        closure.ValidateResourceContainment();
        closure.ValidateDefaults();
        closure.ValidateStructuralExclusivity();
        closure.ValidateUniqueItems();
        closure.ValidateStreaming();
        closure.ValidateBreakingChangePaths();
        closure.ValidateTraitNodes();
        closure.ValidateResourcePropertyCoverage();
        return closure;
    }

    private static bool IsSmithyShapeId(string value) =>
        SmithyRootShapeId().IsMatch(value) &&
        value.Split('.', '#').All(static part => part[0] is not (>= '0' and <= '9'));

    private static readonly Dictionary<string, string> s_smithyPreludeKinds = new(StringComparer.Ordinal)
    {
        ["smithy.api#Unit"] = "structure",
        ["smithy.api#String"] = "string",
        ["smithy.api#Blob"] = "blob",
        ["smithy.api#Boolean"] = "boolean",
        ["smithy.api#Document"] = "document",
        ["smithy.api#Byte"] = "byte",
        ["smithy.api#Short"] = "short",
        ["smithy.api#Integer"] = "integer",
        ["smithy.api#Long"] = "long",
        ["smithy.api#Float"] = "float",
        ["smithy.api#Double"] = "double",
        ["smithy.api#BigInteger"] = "bigInteger",
        ["smithy.api#BigDecimal"] = "bigDecimal",
        ["smithy.api#Timestamp"] = "timestamp",
        ["smithy.api#PrimitiveBoolean"] = "boolean",
        ["smithy.api#PrimitiveByte"] = "byte",
        ["smithy.api#PrimitiveShort"] = "short",
        ["smithy.api#PrimitiveInteger"] = "integer",
        ["smithy.api#PrimitiveLong"] = "long",
        ["smithy.api#PrimitiveFloat"] = "float",
        ["smithy.api#PrimitiveDouble"] = "double"
    };

    private static string? SmithyPreludeKind(string id) => s_smithyPreludeKinds.GetValueOrDefault(id);

    private static bool IsSmithyPrimitivePrelude(string id) =>
        id is "smithy.api#PrimitiveBoolean" or "smithy.api#PrimitiveByte" or "smithy.api#PrimitiveShort" or
            "smithy.api#PrimitiveInteger" or "smithy.api#PrimitiveLong" or "smithy.api#PrimitiveFloat" or
            "smithy.api#PrimitiveDouble";

    private static bool IsSmithyHttpBinding(string id) =>
        id is "smithy.api#httpLabel" or "smithy.api#httpQuery" or "smithy.api#httpHeader" or
            "smithy.api#httpPrefixHeaders" or "smithy.api#httpPayload" or
            "smithy.api#httpQueryParams" or "smithy.api#httpResponseCode";

    private static bool IsSmithyAuthenticationScheme(string id) =>
        id is "smithy.api#httpBasicAuth" or "smithy.api#httpDigestAuth" or
            "smithy.api#httpBearerAuth" or "smithy.api#httpApiKeyAuth";

    private sealed class SmithyClosure(JsonElement shapes, ValidationContext budget)
    {
        private readonly Dictionary<string, JsonElement> _visited = new(StringComparer.Ordinal);
        private readonly List<(string Id, JsonElement Value, string Path, string Kind, JsonElement Shape, string ShapeId)> _traitNodes = [];
        private Dictionary<string, List<JsonElement>>? _resourcesByOperationStructure;
        private readonly HashSet<string> _inferredCollectionStructures = new(StringComparer.Ordinal);
        private readonly HashSet<string> _associationStructures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, JsonElement> _modeledOperationResources = new(StringComparer.Ordinal);
        private HashSet<string>? _propertyExemptionStructures;
        private HashSet<string>? _operationTopLevelStructures;
        private readonly Dictionary<(string Structure, string Identifier), string> _explicitResourceIdentifiers = new();
        internal List<DocumentDiagnostic> Warnings { get; } = [];

        internal void AddVisitedShapesTo(HashSet<string> shapesSeen)
        {
            foreach (var id in _visited.Keys)
            {
                budget.Work(id.Length + 1L, "$/shapes");
                shapesSeen.Add(id);
            }
        }

        internal void VisitStandaloneShape(string id, JsonElement shape)
        {
            var kind = shape.GetProperty("type").GetString();
            if (kind == "operation" || TryTrait(shape, "smithy.api#mixin", out _))
            {
                return;
            }
            if (kind is "service" or "resource")
            {
                var path = "$/shapes/" + Escape(id);
                Traits(shape, path, 0, id, kind);
                if (kind == "service")
                {
                    if (shape.TryGetProperty("version", out var version))
                    {
                        ValidationContext.Require(version.ValueKind == JsonValueKind.String, path + "/version",
                            "document.service_version", "A Smithy service version must be a string.");
                    }
                    if (shape.TryGetProperty("rename", out var renames))
                    {
                        var renamePath = path + "/rename";
                        ValidationContext.Require(renames.ValueKind == JsonValueKind.Object, renamePath,
                            "document.service_rename", "A Smithy service rename must be a map.");
                        foreach (var rename in renames.EnumerateObject())
                        {
                            var entryPath = renamePath + "/" + Escape(rename.Name);
                            var name = rename.Value.ValueKind == JsonValueKind.String ? rename.Value.GetString() : null;
                            budget.Work(1L + rename.Name.Length + (name?.Length ?? 0), entryPath);
                            ValidationContext.Require(IsSmithyShapeId(rename.Name) && name is not null &&
                                IsSmithyShapeId("example#" + name), entryPath, "document.service_rename",
                                "A Smithy service rename must map an absolute root shape ID to a local shape name.");
                            ValidationContext.Require(!rename.Name.AsSpan(rename.Name.IndexOf('#') + 1).SequenceEqual(name),
                                entryPath, "document.service_rename", "A Smithy service rename must change the local shape name.");
                            ValidationContext.Require(!shapes.TryGetProperty(rename.Name, out var renamedShape) ||
                                ReadSmithyKind(renamedShape) is not ("operation" or "resource"),
                                entryPath, "document.service_rename", "A Smithy service cannot rename an operation or resource.");
                        }
                    }
                    ReadErrors(shape, path, 0, id, requireDistinct: true);
                }
                else
                {
                    if (shape.TryGetProperty("properties", out _)) { _modeledOperationResources.TryAdd(id, shape); }
                    foreach (var name in new[] { "identifiers", "properties" })
                    {
                        if (!shape.TryGetProperty(name, out var declarations)) { continue; }
                        foreach (var declaration in declarations.EnumerateObject())
                        {
                            var declarationPath = path + "/" + name + "/" + Escape(declaration.Name);
                            var target = ReadSmithyTarget(declaration.Value);
                            budget.Work(1L + declaration.Name.Length + (target?.Length ?? 0), declarationPath);
                            ValidateReferenceMembers(declaration.Value, declarationPath, allowTraits: false);
                            if (target is not null && !shapes.TryGetProperty(target, out _) && SmithyPreludeKind(target) is null)
                            {
                                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, declarationPath,
                                    "dependency.unresolved", "The assembled Smithy AST does not supply a Resource identifier or property target.");
                            }
                            if (target is not null)
                            {
                                Visit(target, 1, sourceId: id, referencePath: declarationPath);
                            }
                        }
                    }
                }
                return;
            }
            Visit(id, 0, traitDefinition: TryTrait(shape, "smithy.api#trait", out _));
        }

        internal void Visit(string id, int depth, string? expected = null, bool error = false, bool traitDefinition = false,
            string? sourceId = null, string? referencePath = null)
        {
            budget.Work();
            var path = "$/shapes/" + Escape(id);
            if (depth > Math.Min(Capabilities.MaxReferenceDepth, budget.Options.MaxDepth))
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.reference_depth",
                    "The Smithy shape dependency depth limit was exceeded.");
            }
            if (!shapes.TryGetProperty(id, out var shape))
            {
                var preludeType = SmithyPreludeKind(id);
                if (preludeType is null)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.unresolved",
                        "The assembled Smithy AST does not supply a required shape.");
                }
                ValidationContext.Require(!error && !traitDefinition && (expected is null || expected == preludeType),
                    path, "document.target_type", "A Smithy reference targets the wrong shape type.");
                return;
            }
            if (sourceId is not null) { ValidatePrivateAccess(sourceId, id, shape, referencePath ?? path); }
            var kind = shape.GetProperty("type").GetString();
            ValidationContext.Require(!TryTrait(shape, "smithy.api#mixin", out _), referencePath ?? path,
                "smithy.mixin_reference", "A Smithy mixin cannot be selected or used as a data shape.");
            ValidatePreludeShape(id, shape, kind, path);
            ValidationContext.Require(expected is null ? kind is not ("operation" or "service" or "resource") :
                kind == expected || expected == "string" && kind == "enum",
                path, "document.target_type", "A Smithy reference targets the wrong shape type.");
            ValidationContext.Require(traitDefinition || !shape.TryGetProperty("traits", out var applied) ||
                applied.ValueKind != JsonValueKind.Object || !applied.TryGetProperty("smithy.api#trait", out _),
                path, "document.target_type", "A Smithy data reference cannot target a trait definition.");
            if (error)
            {
                ValidationContext.Require(shape.TryGetProperty("traits", out var traits) &&
                    traits.ValueKind == JsonValueKind.Object && traits.TryGetProperty("smithy.api#error", out var value) &&
                    value.ValueKind == JsonValueKind.String && value.GetString() is "client" or "server",
                    path, "document.error_trait", "A declared Smithy error must be a structure marked with an error trait.");
            }
            if (!_visited.TryAdd(id, shape)) { return; }
            Traits(shape, path, depth, id, kind);
            switch (kind)
            {
                case "operation":
                    foreach (var name in new[] { "input", "output" })
                    {
                        if (shape.TryGetProperty(name, out var target))
                        {
                            Reference(target, path + "/" + name, depth, id, "structure");
                        }
                    }
                    ReadErrors(shape, path, depth, id, requireDistinct: false);
                    ValidateRequestCompression(shape, path);
                    ValidateHttpOperation(shape, path);
                    ValidateHttpPayloads(shape);
                    ValidateEndpoint(shape, path);
                    break;
                case "structure":
                case "union":
                case "enum":
                case "intEnum":
                    if (shape.TryGetProperty("members", out var members))
                    {
                        ValidationContext.Require(members.ValueKind == JsonValueKind.Object,
                            path + "/members", "document.members", "Smithy members must be an object.");
                        ValidationContext.Require(kind == "structure" || members.EnumerateObject().Any(),
                            path + "/members", "document.members", "Smithy union and enum shapes require at least one member.");
                        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var jsonNames = new HashSet<string>(StringComparer.Ordinal);
                        var queryNames = new HashSet<string>(StringComparer.Ordinal);
                        var headerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        string? headerPrefix = null;
                        var enumStrings = new HashSet<string>(StringComparer.Ordinal);
                        var enumIntegers = new HashSet<JsonNumber>();
                        foreach (var member in members.EnumerateObject())
                        {
                            ValidationContext.Require(IsSmithyShapeId("example#" + member.Name) && names.Add(member.Name),
                                path + "/members", "document.member_name", "Smithy member names must be valid and case-insensitively unique.");
                            var memberPath = path + "/members/" + Escape(member.Name);
                            Reference(member.Value, memberPath, depth, id,
                                kind == "union" && TryTrait(shape, "smithy.api#streaming", out _) ? "structure" : null,
                                memberContainer: kind, memberName: member.Name);
                            if (TryTrait(member.Value, "smithy.api#jsonName", out var jsonName))
                            {
                                budget.Work(jsonName.GetString()!.Length, memberPath);
                                ValidationContext.Require(jsonNames.Add(jsonName.GetString()!), memberPath + "/traits/smithy.api#jsonName",
                                    "document.json_name", "Smithy structure or union members cannot repeat an explicit JSON name.");
                            }
                            if (TryTrait(member.Value, "smithy.api#httpQuery", out var queryName))
                            {
                                ValidationContext.Require(queryNames.Add(queryName.GetString()!),
                                    memberPath + "/traits/smithy.api#httpQuery", "document.http_query_name",
                                    "Smithy HTTP query names must be case-sensitively unique within a structure.");
                            }
                            if (TryTrait(member.Value, "smithy.api#httpHeader", out var headerName))
                            {
                                ValidationContext.Require(headerNames.Add(headerName.GetString()!),
                                    memberPath + "/traits/smithy.api#httpHeader", "document.http_header_name",
                                    "Smithy HTTP header names must be case-insensitively unique within a structure.");
                            }
                            if (TryTrait(member.Value, "smithy.api#httpPrefixHeaders", out var prefix))
                            {
                                headerPrefix = prefix.GetString()!;
                            }
                            if (kind is "enum" or "intEnum")
                            {
                                ValidationContext.Require(member.Value.GetProperty("target").GetString() == "smithy.api#Unit",
                                    memberPath, "document.enum_target", "Smithy enum members must target smithy.api#Unit.");
                                var value = member.Value.TryGetProperty("traits", out var traits) &&
                                    traits.TryGetProperty("smithy.api#enumValue", out var enumValue) ? enumValue : default;
                                if (kind == "enum")
                                {
                                    ValidationContext.Require(value.ValueKind == JsonValueKind.Undefined ||
                                        value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 0,
                                        memberPath, "document.enum_value", "A Smithy enum value must be a nonempty string.");
                                    ValidationContext.Require(enumStrings.Add(value.ValueKind == JsonValueKind.Undefined ?
                                        member.Name : value.GetString()!), memberPath, "document.enum_value",
                                        "Smithy enum values must be unique.");
                                }
                                else
                                {
                                    ValidationContext.Require(value.ValueKind == JsonValueKind.Number,
                                        memberPath, "document.enum_value",
                                        "A Smithy intEnum member requires a signed 32-bit integer enumValue.");
                                    var number = JsonNumber.Read(value, budget, memberPath);
                                    ValidationContext.Require(number.IsInteger &&
                                        number.CompareTo(new(true, "2147483648", 0)) >= 0 &&
                                        number.CompareTo(new(false, "2147483647", 0)) <= 0,
                                        memberPath, "document.enum_value",
                                        "A Smithy intEnum value must fit a signed 32-bit integer.");
                                    ValidationContext.Require(enumIntegers.Add(number), memberPath,
                                        "document.enum_value", "Smithy intEnum values must be unique.");
                                }
                            }
                        }
                        ValidationContext.Require(string.IsNullOrEmpty(headerPrefix) ||
                            !headerNames.Any(name => name.StartsWith(headerPrefix, StringComparison.OrdinalIgnoreCase)),
                            path + "/members", "document.http_header_prefix",
                            "An explicit HTTP header cannot start with a nonempty httpPrefixHeaders prefix.");
                    }
                    else
                    {
                        ValidationContext.Require(kind == "structure", path, "document.members",
                            "Smithy union and enum shapes require members.");
                    }
                    break;
                case "list":
                    RequiredReference(shape, "member", path, depth, id);
                    break;
                case "map":
                    RequiredReference(shape, "key", path, depth, id, "string");
                    RequiredReference(shape, "value", path, depth, id);
                    break;
                case "blob":
                case "boolean":
                case "document":
                case "string":
                case "byte":
                case "short":
                case "integer":
                case "long":
                case "float":
                case "double":
                case "bigInteger":
                case "bigDecimal":
                case "timestamp":
                    break;
                default:
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.shape_type",
                        "The required Smithy shape type is not supported.");
                    break;
            }
        }

        internal void ValidateRecursion()
        {
            var containers = new Dictionary<string, (bool AnyTarget, List<string> Targets)>(StringComparer.Ordinal);
            var values = new Dictionary<string, (bool AnyTarget, List<string> Targets)>(StringComparer.Ordinal);
            foreach (var (id, shape) in _visited)
            {
                budget.Work();
                var kind = shape.GetProperty("type").GetString();
                if (kind is "list" or "map")
                {
                    var targets = new List<string>();
                    foreach (var name in kind == "list" ? new[] { "member" } : new[] { "key", "value" })
                    {
                        targets.Add(shape.GetProperty(name).GetProperty("target").GetString()!);
                    }
                    containers.Add(id, (false, targets));
                }
                else if (kind is "structure" or "union")
                {
                    var targets = new List<string>();
                    if (shape.TryGetProperty("members", out var members))
                    {
                        foreach (var member in members.EnumerateObject())
                        {
                            budget.Work();
                            if (kind == "union" || member.Value.TryGetProperty("traits", out var traits) &&
                                traits.TryGetProperty("smithy.api#required", out _))
                            {
                                targets.Add(member.Value.GetProperty("target").GetString()!);
                            }
                        }
                    }
                    values.Add(id, (kind == "union", targets));
                }
            }
            RequireTerminatingShapes(containers,
                "A recursive Smithy list or map must pass through a structure or union.");
            RequireTerminatingShapes(values,
                "Recursive Smithy structures and unions must permit a finite value.");
        }

        private void RequireTerminatingShapes(
            Dictionary<string, (bool AnyTarget, List<string> Targets)> nodes, string detail)
        {
            var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
            var parents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var ready = new Queue<string>();
            foreach (var (id, node) in nodes)
            {
                budget.Work();
                var pending = 0;
                var terminal = false;
                foreach (var target in node.Targets)
                {
                    budget.Work();
                    if (!nodes.ContainsKey(target))
                    {
                        terminal = true;
                        continue;
                    }
                    pending++;
                    if (!parents.TryGetValue(target, out var references))
                    {
                        references = [];
                        parents.Add(target, references);
                    }
                    references.Add(id);
                }
                remaining.Add(id, pending);
                if (node.AnyTarget ? terminal : pending == 0) { ready.Enqueue(id); }
            }

            var terminating = new HashSet<string>(StringComparer.Ordinal);
            while (ready.TryDequeue(out var id))
            {
                budget.Work();
                if (!terminating.Add(id) || !parents.TryGetValue(id, out var references)) { continue; }
                foreach (var parent in references)
                {
                    budget.Work();
                    if (nodes[parent].AnyTarget || --remaining[parent] == 0) { ready.Enqueue(parent); }
                }
            }
            foreach (var id in nodes.Keys)
            {
                budget.Work();
                ValidationContext.Require(terminating.Contains(id), "$/shapes/" + Escape(id),
                    "document.recursion", detail);
            }
        }

        internal void ValidateInputOutputUsage()
        {
            var directions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (id, shape) in _visited)
            {
                budget.Work();
                if (shape.GetProperty("type").GetString() != "structure" ||
                    !shape.TryGetProperty("traits", out var traits)) { continue; }
                if (traits.TryGetProperty("smithy.api#input", out _)) { directions.Add(id, "input"); }
                else if (traits.TryGetProperty("smithy.api#output", out _)) { directions.Add(id, "output"); }
            }
            if (directions.Count == 0) { return; }
            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var shape in shapes.EnumerateObject())
            {
                budget.Work();
                var kind = shape.Value.GetProperty("type").GetString();
                var path = "$/shapes/" + Escape(shape.Name);
                CheckTraits(shape.Value, path);
                switch (kind)
                {
                    case "operation":
                        CheckSingle("input");
                        CheckSingle("output");
                        CheckArray("errors");
                        break;
                    case "structure":
                    case "union":
                    case "enum":
                    case "intEnum":
                        CheckMap("members");
                        break;
                    case "list":
                        CheckSingle("member");
                        break;
                    case "map":
                        CheckSingle("key");
                        CheckSingle("value");
                        break;
                    case "service":
                        CheckArray("operations");
                        CheckArray("resources");
                        CheckArray("errors");
                        break;
                    case "resource":
                        CheckMap("identifiers");
                        CheckMap("properties");
                        foreach (var name in new[] { "create", "put", "read", "update", "delete", "list" })
                        {
                            CheckSingle(name);
                        }
                        CheckArray("operations");
                        CheckArray("collectionOperations");
                        CheckArray("resources");
                        break;
                }

                void CheckTarget(string target, string referencePath, string? slot = null)
                {
                    budget.Work(path: referencePath);
                    if (!directions.TryGetValue(target, out var direction)) { return; }
                    ValidationContext.Require(kind == "operation" && slot == direction, referencePath,
                        "document.input_output_usage",
                        "A Smithy input or output structure can only be referenced in its matching operation slot.");
                    ValidationContext.Require(owners.TryAdd(target, shape.Name) || owners[target] == shape.Name,
                        referencePath, "document.input_output_usage",
                        "A specialized Smithy input or output structure cannot be shared by multiple operations.");
                }

                void CheckTraits(JsonElement value, string referencePath)
                {
                    if (!value.TryGetProperty("traits", out var traits) || traits.ValueKind != JsonValueKind.Object) { return; }
                    foreach (var trait in traits.EnumerateObject())
                    {
                        CheckTarget(trait.Name, referencePath + "/traits/" + Escape(trait.Name));
                    }
                }

                void CheckReference(JsonElement value, string referencePath, string? slot = null)
                {
                    budget.Work(path: referencePath);
                    if (value.ValueKind != JsonValueKind.Object) { return; }
                    CheckTraits(value, referencePath);
                    if (value.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.String)
                    {
                        CheckTarget(target.GetString()!, referencePath, slot);
                    }
                }

                void CheckSingle(string name)
                {
                    if (shape.Value.TryGetProperty(name, out var value)) { CheckReference(value, path + "/" + name, name); }
                }

                void CheckArray(string name)
                {
                    if (!shape.Value.TryGetProperty(name, out var values) || values.ValueKind != JsonValueKind.Array) { return; }
                    var index = 0;
                    foreach (var value in values.EnumerateArray())
                    {
                        CheckReference(value, path + "/" + name + "/" +
                            (index++).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                }

                void CheckMap(string name)
                {
                    if (!shape.Value.TryGetProperty(name, out var values) || values.ValueKind != JsonValueKind.Object) { return; }
                    foreach (var value in values.EnumerateObject())
                    {
                        CheckReference(value.Value, path + "/" + name + "/" + Escape(value.Name));
                    }
                }
            }
        }

        internal void ValidateResourceDeclarations()
        {
            const string inheritanceCode = "document.resource_identifier_inheritance";
            const string declarationCode = "document.resource_identifier";
            foreach (var parent in shapes.EnumerateObject())
            {
                budget.Work();
                var resource = parent.Value.GetProperty("type").GetString() == "resource";
                var shapePath = "$/shapes/" + Escape(parent.Name);
                if (TryTrait(parent.Value, "smithy.api#noReplace", out var noReplace))
                {
                    var traitPath = shapePath + "/traits/smithy.api#noReplace";
                    ValidationContext.Require(resource && parent.Value.TryGetProperty("put", out _), traitPath,
                        "document.trait_target", "Smithy noReplace requires a Resource with a put lifecycle operation.");
                    ValidationContext.Require(noReplace.ValueKind == JsonValueKind.Object && !noReplace.EnumerateObject().MoveNext(),
                        traitPath, "document.trait_value", "Smithy noReplace requires an empty annotation object.");
                }
                if (!resource) { continue; }
                if (parent.Value.TryGetProperty("properties", out var properties))
                {
                    _ = parent.Value.TryGetProperty("identifiers", out var identifiers);
                    ValidateResourcePropertyDeclarations(properties, identifiers, shapePath + "/properties");
                }
                foreach (var binding in parent.Value.EnumerateObject())
                {
                    if (binding.Name is not ("put" or "create" or "read" or "update" or "delete" or "list")) { continue; }
                    var path = shapePath + "/" + binding.Name;
                    var id = ReadSmithyTarget(binding.Value);
                    budget.Work(1L + (id?.Length ?? 0), path);
                    ValidationContext.Require(id is not null && IsSmithyShapeId(id) && SmithyPreludeKind(id) is null,
                        path, "document.resource_lifecycle", "A Smithy lifecycle binding must name an absolute operation shape ID.");
                    if (!shapes.TryGetProperty(id, out var operation)) { continue; }
                    ValidationContext.Require(operation.GetProperty("type").GetString() == "operation", path,
                        "document.resource_lifecycle", "A Smithy lifecycle binding must target an operation.");
                    ValidateLifecycleTraits(operation, binding.Name, path);
                }
                if (!parent.Value.TryGetProperty("identifiers", out var inherited)) { continue; }
                var identifierPath = shapePath + "/identifiers";
                ValidationContext.Require(inherited.ValueKind == JsonValueKind.Object, identifierPath, declarationCode,
                    "Smithy Resource identifiers must be a map.");
                foreach (var identifier in inherited.EnumerateObject())
                {
                    var path = identifierPath + "/" + Escape(identifier.Name);
                    var target = ReadSmithyTarget(identifier.Value);
                    budget.Work(1L + identifier.Name.Length + (target?.Length ?? 0), path);
                    ValidationContext.Require(IsSmithyShapeId("example#" + identifier.Name) &&
                        target is not null && IsSmithyShapeId(target), path, declarationCode,
                        "A Smithy Resource identifier requires a valid name and an absolute target shape ID.");
                    var kind = shapes.TryGetProperty(target, out var suppliedTarget)
                        ? suppliedTarget.GetProperty("type").GetString() : SmithyPreludeKind(target);
                    ValidationContext.Require(kind is null or "string", path, declarationCode,
                        "A Smithy Resource identifier must target a string shape.");
                }
                if (!parent.Value.TryGetProperty("resources", out var children) || children.ValueKind != JsonValueKind.Array) { continue; }
                foreach (var reference in children.EnumerateArray())
                {
                    budget.Work();
                    if (ReadSmithyTarget(reference) is not { } childId || !shapes.TryGetProperty(childId, out var child)) { continue; }
                    var path = "$/shapes/" + Escape(childId) + "/identifiers";
                    ValidationContext.Require(child.GetProperty("type").GetString() == "resource", path, inheritanceCode,
                        "A Smithy child Resource reference must target a Resource.");
                    var supplied = new Dictionary<string, string?>(StringComparer.Ordinal);
                    if (child.TryGetProperty("identifiers", out var identifiers) && identifiers.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var identifier in identifiers.EnumerateObject())
                        {
                            budget.Work(1L + identifier.Name.Length, path);
                            supplied.Add(identifier.Name, ReadSmithyTarget(identifier.Value));
                        }
                    }
                    foreach (var identifier in inherited.EnumerateObject())
                    {
                        budget.Work(1L + identifier.Name.Length, path);
                        var parentTarget = ReadSmithyTarget(identifier.Value);
                        ValidationContext.Require(parentTarget is not null &&
                            supplied.TryGetValue(identifier.Name, out var childTarget) && childTarget == parentTarget,
                            path + "/" + Escape(identifier.Name), inheritanceCode,
                            "A Smithy child Resource must declare each parent identifier with the same target shape.");
                    }
                }
            }
        }

        private void ValidateResourcePropertyDeclarations(JsonElement properties, JsonElement identifiers, string path)
        {
            const string code = "document.resource_property";
            ValidationContext.Require(properties.ValueKind == JsonValueKind.Object, path, code,
                "Smithy Resource properties must be a map.");
            var identifierNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (identifiers.ValueKind == JsonValueKind.Object)
            {
                foreach (var identifier in identifiers.EnumerateObject())
                {
                    budget.Work(1L + identifier.Name.Length, path);
                    identifierNames.Add(identifier.Name);
                }
            }
            foreach (var property in properties.EnumerateObject())
            {
                var memberPath = path + "/" + Escape(property.Name);
                var target = ReadSmithyTarget(property.Value);
                budget.Work(1L + property.Name.Length + (target?.Length ?? 0), memberPath);
                ValidationContext.Require(IsSmithyShapeId("example#" + property.Name) &&
                    target is not null && IsSmithyShapeId(target), memberPath, code,
                    "A Smithy Resource property requires a valid name and an absolute target shape ID.");
                ValidationContext.Require(!identifierNames.Contains(property.Name), memberPath, code,
                    "A Smithy Resource property name cannot also name a Resource identifier, even with different casing.");
                if (shapes.TryGetProperty(target, out var supplied))
                {
                    ValidationContext.Require(ReadSmithyKind(supplied) is not ("operation" or "resource" or "service"),
                        memberPath, code, "A Smithy Resource property must target a data shape.");
                }
            }
        }

        internal void ValidateResourceContainment()
        {
            const string code = "document.resource_containment";
            var edges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var children = new HashSet<string>(StringComparer.Ordinal);
            foreach (var shape in shapes.EnumerateObject())
            {
                budget.Work();
                if (ReadSmithyKind(shape.Value) != "resource") { continue; }
                var targets = new List<string>();
                edges.Add(shape.Name, targets);
                if (!shape.Value.TryGetProperty("resources", out var references)) { continue; }
                var path = "$/shapes/" + Escape(shape.Name) + "/resources";
                ValidationContext.Require(references.ValueKind == JsonValueKind.Array, path, code,
                    "A Smithy child Resource list must be an array.");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var reference in references.EnumerateArray())
                {
                    var target = ReadSmithyTarget(reference);
                    budget.Work(1L + (target?.Length ?? 0), path);
                    ValidationContext.Require(target is not null && IsSmithyShapeId(target) && seen.Add(target),
                        path, code, "A Smithy child Resource list must name distinct absolute shape IDs.");
                    targets.Add(target);
                    children.Add(target);
                    if (!shapes.TryGetProperty(target, out var supplied))
                    {
                        ValidationContext.Require(SmithyPreludeKind(target) is null, path, code,
                            "A Smithy child Resource reference must target a Resource.");
                        continue;
                    }
                    ValidationContext.Require(ReadSmithyKind(supplied) == "resource", path, code,
                        "A Smithy child Resource reference must target a Resource.");
                }
            }
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in edges.Keys)
            {
                budget.Work();
                if (children.Contains(root)) { continue; }
                var seen = new HashSet<string>(StringComparer.Ordinal) { root };
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.TryPop(out var parent))
                {
                    budget.Work();
                    if (!edges.TryGetValue(parent, out var references)) { continue; }
                    covered.Add(parent);
                    foreach (var child in references)
                    {
                        budget.Work();
                        ValidationContext.Require(seen.Add(child), "$/shapes/" + Escape(root) + "/resources", code,
                            "A Smithy Resource closure cannot contain a cycle or bind a child more than once.");
                        pending.Push(child);
                    }
                }
            }
            foreach (var id in edges.Keys)
            {
                budget.Work();
                ValidationContext.Require(covered.Contains(id), "$/shapes/" + Escape(id) + "/resources", code,
                    "Smithy Resources cannot have a cyclical containment hierarchy.");
            }
        }

        private static void ValidateLifecycleTraits(JsonElement operation, string lifecycle, string path)
        {
            var requiresReadOnly = lifecycle is "read" or "list";
            ValidationContext.Require(TryTrait(operation, "smithy.api#readonly", out _) == requiresReadOnly,
                path, "document.resource_lifecycle",
                $"A Smithy {lifecycle} lifecycle operation {(requiresReadOnly ? "requires" : "cannot use")} the readonly trait.");
            if (lifecycle is "put" or "delete")
            {
                ValidationContext.Require(TryTrait(operation, "smithy.api#idempotent", out _),
                    path, "document.resource_lifecycle", $"A Smithy {lifecycle} lifecycle operation requires the idempotent trait.");
            }
        }

        internal void ValidateResourceOperationIdentifiers(string operationId, JsonElement operation)
        {
            const string instanceCode = "document.resource_instance_identifiers";
            const string collectionCode = "document.resource_collection_identifiers";
            var path = "$/shapes/" + Escape(operationId) + "/input";
            Dictionary<string, string?>? implicitBindings = null;
            Dictionary<string, string?>? explicitBindings = null;
            foreach (var resource in shapes.EnumerateObject())
            {
                budget.Work(path: path);
                if (resource.Value.GetProperty("type").GetString() != "resource") { continue; }
                var (instance, collection) = ReadBindings(resource);
                if (!instance && !collection) { continue; }
                var listLifecycle = resource.Value.TryGetProperty("list", out var list) && ReadTarget(list) == operationId;
                ValidateImplicitResourcePropertyTargets(resource.Value, operation, collection, listLifecycle);
                if (resource.Value.TryGetProperty("properties", out var properties) && properties.EnumerateObject().MoveNext())
                {
                    _modeledOperationResources.TryAdd(resource.Name, resource.Value);
                }
                if (implicitBindings is null)
                {
                    implicitBindings = new(StringComparer.Ordinal);
                    explicitBindings = new(StringComparer.Ordinal);
                    if (operation.TryGetProperty("input", out var input) && ReadTarget(input) is { } inputId &&
                        shapes.TryGetProperty(inputId, out var structure) &&
                        structure.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var member in members.EnumerateObject())
                        {
                            budget.Work(1L + member.Name.Length, path);
                            if (!TryTrait(member.Value, "smithy.api#required", out _)) { continue; }
                            var target = ReadTarget(member.Value);
                            if (TryTrait(member.Value, "smithy.api#resourceIdentifier", out var name) &&
                                name.ValueKind == JsonValueKind.String)
                            {
                                explicitBindings.TryAdd(name.GetString()!, target);
                            }
                            else { implicitBindings.Add(member.Name, target); }
                        }
                    }
                }
                var allBound = true;
                if (resource.Value.TryGetProperty("identifiers", out var identifiers) && identifiers.ValueKind == JsonValueKind.Object)
                {
                    foreach (var identifier in identifiers.EnumerateObject())
                    {
                        var matched = IsBound(identifier);
                        if (instance)
                        {
                            ValidationContext.Require(matched, path, instanceCode,
                                $"A Smithy instance operation must bind the Resource identifier '{identifier.Name}' to a required input member with the same target shape.");
                        }
                        allBound &= matched;
                    }
                }
                if (!collection) { continue; }
                ValidationContext.Require(!allBound, path, collectionCode,
                    "A Smithy collection operation must omit at least one identifier of its Resource.");
                foreach (var parent in shapes.EnumerateObject())
                {
                    budget.Work(path: path);
                    if (parent.Value.GetProperty("type").GetString() != "resource" ||
                        !parent.Value.TryGetProperty("resources", out var children) || children.ValueKind != JsonValueKind.Array ||
                        !parent.Value.TryGetProperty("identifiers", out var inherited) || inherited.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var isParent = false;
                    foreach (var child in children.EnumerateArray())
                    {
                        budget.Work(path: path);
                        if (ReadTarget(child) == resource.Name) { isParent = true; break; }
                    }
                    if (!isParent) { continue; }
                    foreach (var identifier in inherited.EnumerateObject())
                    {
                        ValidationContext.Require(IsBound(identifier), path, collectionCode,
                            $"A Smithy collection operation must bind the parent Resource identifier '{identifier.Name}' to a required input member with the same target shape.");
                    }
                }
            }

            bool IsBound(JsonProperty identifier)
            {
                budget.Work(1L + identifier.Name.Length, path);
                var target = ReadTarget(identifier.Value);
                if (!explicitBindings!.TryGetValue(identifier.Name, out var bound))
                {
                    implicitBindings!.TryGetValue(identifier.Name, out bound);
                }
                return target is not null && target == bound;
            }

            (bool Instance, bool Collection) ReadBindings(JsonProperty resource)
            {
                var instance = false;
                var collection = false;
                foreach (var property in resource.Value.EnumerateObject())
                {
                    budget.Work(path: path);
                    if (property.Name is "put" or "read" or "update" or "delete" or "list" or "create")
                    {
                        if (ReadTarget(property.Value) != operationId) { continue; }
                        if (property.Name is "list" or "create") { collection = true; }
                        else { instance = true; }
                    }
                    if (property.Name is not ("operations" or "collectionOperations") ||
                        property.Value.ValueKind != JsonValueKind.Array) { continue; }
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        budget.Work(path: path);
                        if (ReadTarget(item) != operationId) { continue; }
                        if (property.Name == "collectionOperations") { collection = true; }
                        else { instance = true; }
                        break;
                    }
                }
                return (instance, collection);
            }

            static string? ReadTarget(JsonElement reference) => ReadSmithyTarget(reference);
        }

        internal void ValidateResourcePropertyCoverage()
        {
            if (_modeledOperationResources.Count == 0) { return; }
            var associations = IndexPropertyAssociations();
            foreach (var (id, resource) in _modeledOperationResources)
            {
                associations.TryGetValue(id, out var bindings);
                ValidateResourcePropertyCoverage(id, resource, resource.GetProperty("properties"), bindings);
            }
        }

        private readonly record struct SmithyPropertyAssociation(JsonElement Operation, string Trait, JsonElement Binding, string Path);

        private Dictionary<string, List<SmithyPropertyAssociation>> IndexPropertyAssociations()
        {
            var associated = new Dictionary<string, List<SmithyPropertyAssociation>>(StringComparer.Ordinal);
            foreach (var shape in shapes.EnumerateObject())
            {
                budget.Work();
                if (ReadSmithyKind(shape.Value) != "operation") { continue; }
                foreach (var (trait, lifecycle) in new[]
                {
                    ("smithy.api#createsResources", "create"), ("smithy.api#putsResources", "put"),
                    ("smithy.api#readsResources", "read"), ("smithy.api#updatesResources", "update")
                })
                {
                    if (!TryTrait(shape.Value, trait, out var bindings) || bindings.ValueKind != JsonValueKind.Array) { continue; }
                    var index = 0;
                    foreach (var binding in bindings.EnumerateArray())
                    {
                        budget.Work();
                        var bindingIndex = index++;
                        if (binding.ValueKind == JsonValueKind.Object &&
                            (binding.TryGetProperty("properties", out _) || binding.TryGetProperty("propertiesFrom", out _)) &&
                            binding.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.String)
                        {
                            var id = resource.GetString()!;
                            budget.Work(id.Length);
                            if (shapes.TryGetProperty(id, out var target) && target.TryGetProperty(lifecycle, out var own) &&
                                ReadSmithyTarget(own) == shape.Name) { continue; }
                            if (!associated.TryGetValue(id, out var entries)) { associated.Add(id, entries = []); }
                            entries.Add(new(shape.Value, trait, binding, "$/shapes/" + Escape(shape.Name) +
                                "/traits/" + Escape(trait) + "/" + bindingIndex));
                        }
                    }
                }
            }
            return associated;
        }

        private void ValidateResourcePropertyCoverage(string id, JsonElement resource, JsonElement properties,
            List<SmithyPropertyAssociation>? associations)
        {
            var path = "$/shapes/" + Escape(id) + "/properties";
            var covered = new HashSet<string>(StringComparer.Ordinal);
            _ = resource.TryGetProperty("identifiers", out var identifiers);
            foreach (var binding in resource.EnumerateObject())
            {
                budget.Work(path: path);
                if (binding.Name is "create" or "put" or "read" or "update" or "delete" or "list")
                {
                    if (!Collect(binding.Value, binding.Name is "create" or "list", binding.Name == "list")) { return; }
                }
                else if (binding.Name is "operations" or "collectionOperations" && binding.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var reference in binding.Value.EnumerateArray())
                    {
                        if (!Collect(reference, binding.Name == "collectionOperations", list: false)) { return; }
                    }
                }
            }
            var incomplete = false;
            if (associations is not null)
            {
                foreach (var association in associations)
                {
                    var located = new HashSet<string>(StringComparer.Ordinal);
                    try
                    {
                        ValidateLifecycleAssociationBinding(association.Operation, association.Trait, association.Binding,
                            association.Path, located);
                        covered.UnionWith(located);
                    }
                    catch (ValidationFailure failure) when (failure.Status == DocumentValidationStatus.Indeterminate &&
                        failure.Diagnostic.Code == "dependency.unresolved")
                    {
                        incomplete = true;
                    }
                }
            }
            if (incomplete) { return; }
            foreach (var property in properties.EnumerateObject())
            {
                budget.Work(1L + property.Name.Length, path);
                ValidationContext.Require(covered.Contains(property.Name), path + "/" + Escape(property.Name),
                    "document.resource_property", "The declared Smithy Resource property is not bound by any operation.");
            }

            bool Collect(JsonElement reference, bool collection, bool list)
            {
                budget.Work(path: path);
                if (ReadSmithyTarget(reference) is not { } operationId || !shapes.TryGetProperty(operationId, out var operation) ||
                    ReadSmithyKind(operation) != "operation") { return false; }
                foreach (var side in new[] { "input", "output" })
                {
                    if (!operation.TryGetProperty(side, out var io)) { continue; }
                    var target = ReadSmithyTarget(io);
                    if (target == "smithy.api#Unit") { continue; }
                    if (target is null || !shapes.TryGetProperty(target, out var wrapper) ||
                        ReadSmithyKind(wrapper) != "structure") { return false; }
                    if (!wrapper.TryGetProperty("members", out var members)) { continue; }
                    if (members.ValueKind != JsonValueKind.Object) { return false; }
                    string? root = null;
                    foreach (var member in members.EnumerateObject())
                    {
                        budget.Work(path: path);
                        if (!TryTrait(member.Value, "smithy.api#nestedProperties", out _)) { continue; }
                        if (root is not null) { return false; }
                        root = collection ? ReadCollectionElementStructure(member.Value) : ReadSmithyTarget(member.Value);
                        if (root is null) { return false; }
                    }
                    if (root is null && collection)
                    {
                        if (!list || side != "output") { continue; }
                        root = InferCollectionElementStructure(members, path, out var complete);
                        if (!complete) { return false; }
                        if (root is null) { continue; }
                    }
                    if (root is not null)
                    {
                        if (!shapes.TryGetProperty(root, out var nested) || ReadSmithyKind(nested) != "structure") { return false; }
                        if (!nested.TryGetProperty("members", out members)) { continue; }
                        if (members.ValueKind != JsonValueKind.Object) { return false; }
                    }
                    foreach (var member in members.EnumerateObject())
                    {
                        budget.Work(1L + member.Name.Length, path);
                        var explicitProperty = TryTrait(member.Value, "smithy.api#property", out var property);
                        if (!explicitProperty && ((root is null || collection) && IsExemptFromPropertyBinding(member.Value, path) ||
                            IsImplicitResourceIdentifier(identifiers, member, ReadSmithyTarget(member.Value)))) { continue; }
                        var name = member.Name;
                        if (explicitProperty)
                        {
                            if (property.ValueKind != JsonValueKind.Object || !property.TryGetProperty("name", out var authoredName) ||
                                authoredName.ValueKind != JsonValueKind.String) { return false; }
                            name = authoredName.GetString()!;
                        }
                        budget.Work(1L + name.Length, path);
                        if (properties.TryGetProperty(name, out _)) { covered.Add(name); }
                    }
                }
                return true;
            }
        }

        private void ValidateImplicitResourcePropertyTargets(JsonElement resource, JsonElement operation, bool collection, bool listLifecycle)
        {
            _ = resource.TryGetProperty("properties", out var properties);
            _ = resource.TryGetProperty("identifiers", out var identifiers);
            foreach (var side in new[] { "input", "output" })
            {
                if (!operation.TryGetProperty(side, out var reference) || ReadSmithyTarget(reference) is not { } id ||
                    !shapes.TryGetProperty(id, out var structure) || !structure.TryGetProperty("members", out var members) ||
                    members.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var path = "$/shapes/" + Escape(id) + "/members";
                string? nestedId = null;
                foreach (var member in members.EnumerateObject())
                {
                    budget.Work(path: path);
                    if (!TryTrait(member.Value, "smithy.api#nestedProperties", out _)) { continue; }
                    var memberPath = path + "/" + Escape(member.Name);
                    ValidationContext.Require(nestedId is null, memberPath, "document.resource_property",
                        "A Smithy operation input or output can name only one nested property root.");
                    nestedId = NestedPropertyStructure(member.Value, collection, memberPath);
                }
                if (nestedId is not null)
                {
                    foreach (var member in members.EnumerateObject())
                    {
                        budget.Work(path: path);
                        ValidationContext.Require(!TryTrait(member.Value, "smithy.api#property", out _),
                            path + "/" + Escape(member.Name), "document.resource_property",
                            "Top-level members cannot bind Resource properties alongside a nested property root.");
                    }
                    path = "$/shapes/" + Escape(nestedId) + "/members";
                    if (!shapes.TryGetProperty(nestedId, out var nested) ||
                        !nested.TryGetProperty("members", out members) || members.ValueKind != JsonValueKind.Object) { continue; }
                }
                else if (collection)
                {
                    if (listLifecycle && side == "output" && InferCollectionElementStructure(members, path, out _) is { } inferred)
                    {
                        ValidateInferredCollectionProperties(inferred, properties, identifiers);
                    }
                    continue;
                }
                else if (properties.ValueKind != JsonValueKind.Object) { continue; }
                var boundProperties = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in members.EnumerateObject())
                {
                    budget.Work(1L + member.Name.Length, path);
                    var memberPath = path + "/" + Escape(member.Name);
                    var explicitProperty = TryTrait(member.Value, "smithy.api#property", out var propertyTrait);
                    if (nestedId is not null && !collection)
                    {
                        ValidationContext.Require(!explicitProperty && !TryTrait(member.Value, "smithy.api#notProperty", out _),
                            memberPath, "document.resource_property",
                            "Members under a Smithy nested instance property root cannot use property or notProperty.");
                    }
                    var target = ReadSmithyTarget(member.Value);
                    if (!explicitProperty && ((nestedId is null || collection) && IsExemptFromPropertyBinding(member.Value, path) ||
                        IsImplicitResourceIdentifier(identifiers, member, target)))
                    {
                        continue;
                    }
                    var name = explicitProperty ? ReadResourcePropertyName(propertyTrait, memberPath) : member.Name;
                    budget.Work(1L + name.Length, memberPath);
                    JsonElement property = default;
                    ValidationContext.Require(properties.ValueKind == JsonValueKind.Object &&
                        properties.TryGetProperty(name, out property), memberPath, "document.resource_property",
                        "A Smithy member without an exemption must bind a declared Resource identifier or property.");
                    ValidationContext.Require(target == ReadSmithyTarget(property), memberPath, "document.resource_property",
                        "A Smithy member bound by name must target the same shape as its Resource property.");
                    ValidationContext.Require(boundProperties.Add(name), memberPath, "document.resource_property",
                        "A Smithy input or output cannot bind the same Resource property through multiple members.");
                }
            }
        }

        private void ValidateInferredCollectionProperties(string id, JsonElement properties, JsonElement identifiers)
        {
            var structure = shapes.GetProperty(id);
            if (!structure.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Object) { return; }
            var path = "$/shapes/" + Escape(id) + "/members";
            var bound = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in members.EnumerateObject())
            {
                budget.Work(1L + member.Name.Length, path);
                var memberPath = path + "/" + Escape(member.Name);
                var target = ReadSmithyTarget(member.Value);
                if (TryTrait(member.Value, "smithy.api#resourceIdentifier", out _) ||
                    IsImplicitResourceIdentifier(identifiers, member, target))
                {
                    continue;
                }
                var explicitProperty = TryTrait(member.Value, "smithy.api#property", out var trait);
                if (!explicitProperty && IsExemptFromPropertyBinding(member.Value, memberPath)) { continue; }
                var name = explicitProperty ? ReadResourcePropertyName(trait, memberPath) : member.Name;
                budget.Work(1L + name.Length, memberPath);
                if (properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(name, out var property))
                {
                    if (!explicitProperty) { continue; }
                    Warnings.Add(new(memberPath, "document.resource_property", "The inferred binding names an undeclared Resource property."));
                }
                else if (target != ReadSmithyTarget(property))
                {
                    Warnings.Add(new(memberPath, "document.resource_property", "The inferred member must target the same shape as its Resource property."));
                }
                if (!bound.Add(name))
                {
                    Warnings.Add(new(memberPath, "document.resource_property", "The inferred element binds the same Resource property through multiple members."));
                }
            }
        }

        private static bool IsImplicitResourceIdentifier(JsonElement identifiers, JsonProperty member, string? target) =>
            target is not null && identifiers.ValueKind == JsonValueKind.Object &&
            identifiers.TryGetProperty(member.Name, out var identifier) && target == ReadSmithyTarget(identifier) &&
            TryTrait(member.Value, "smithy.api#required", out _);

        private string NestedPropertyStructure(JsonElement member, bool? collection, string path)
        {
            const string code = "document.resource_property";
            var target = ReadSmithyTarget(member);
            var kind = ResolveKind(target, out var shape);
            if (kind == "list" && collection != false)
            {
                target = shape.TryGetProperty("member", out var item) ? ReadSmithyTarget(item) : null;
                kind = ResolveKind(target, out _);
            }
            else if (collection == true)
            {
                ValidationContext.Fail(DocumentValidationStatus.Invalid, path, code,
                    "A Smithy collection nested property root must target a list of structures.");
            }
            ValidationContext.Require(kind == "structure", path, code,
                "A Smithy nested property root must target a structure, or a list of structures for a collection operation.");
            return target!;

            string? ResolveKind(string? id, out JsonElement definition)
            {
                definition = default;
                if (id is null) { return null; }
                budget.Work(1L + id.Length, path);
                if (shapes.TryGetProperty(id, out definition)) { return ReadSmithyKind(definition); }
                var prelude = SmithyPreludeKind(id);
                if (prelude is null)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.unresolved",
                        "The Smithy model does not supply the nested property target.");
                }
                return prelude;
            }
        }

        private bool IsExemptFromPropertyBinding(JsonElement member, string path)
        {
            if (member.ValueKind != JsonValueKind.Object ||
                !member.TryGetProperty("traits", out var traits) || traits.ValueKind != JsonValueKind.Object) { return false; }
            foreach (var trait in traits.EnumerateObject())
            {
                budget.Work(1L + trait.Name.Length, path);
                if (trait.Name is "smithy.api#notProperty" or "smithy.api#idempotencyToken" or "smithy.api#resourceIdentifier" ||
                    shapes.TryGetProperty(trait.Name, out var definition) && TryTrait(definition, "smithy.api#notProperty", out _))
                {
                    return true;
                }
            }
            return false;
        }

        internal void ValidateDefaults()
        {
            foreach (var (id, shape) in _visited)
            {
                budget.Work();
                var path = "$/shapes/" + Escape(id);
                var kind = shape.GetProperty("type").GetString()!;
                if (TryDefault(shape, out var value)) { ValidateDefault(kind, shape, value, path, member: false); }
                else if (IsSmithyPrimitivePrelude(id))
                {
                    using var implicitDefault = JsonDocument.Parse(kind == "boolean" ? "false" : "0");
                    ValidateDefault(kind, shape, implicitDefault.RootElement, path, member: false);
                }
                if (kind != "structure" || !shape.TryGetProperty("members", out var members)) { continue; }
                foreach (var member in members.EnumerateObject())
                {
                    budget.Work();
                    var targetId = member.Value.GetProperty("target").GetString()!;
                    var target = shapes.TryGetProperty(targetId, out var definition) ? definition : default;
                    var targetKind = target.ValueKind == JsonValueKind.Object
                        ? target.GetProperty("type").GetString()! : SmithyPreludeKind(targetId)!;
                    var memberPath = path + "/members/" + Escape(member.Name);
                    var hasDefault = TryDefault(member.Value, out var memberDefault);
                    if (target.ValueKind == JsonValueKind.Object && TryDefault(target, out var targetDefault))
                    {
                        ValidationContext.Require(hasDefault && (memberDefault.ValueKind == JsonValueKind.Null ||
                            SchemaJson.Equal(memberDefault, targetDefault, budget)), memberPath + "/traits/smithy.api#default",
                            "document.default_repeat",
                            "A structure member must repeat its target's default or explicitly override it with null.");
                    }
                    else if (IsSmithyPrimitivePrelude(targetId))
                    {
                        ValidationContext.Require(hasDefault && (memberDefault.ValueKind == JsonValueKind.Null ||
                            MatchesPrimitiveDefault(targetKind, memberDefault, memberPath + "/traits/smithy.api#default")),
                            memberPath + "/traits/smithy.api#default", "document.default_repeat",
                            "A structure member must repeat its primitive prelude default or explicitly override it with null.");
                    }
                    if (hasDefault)
                    {
                        ValidateDefault(targetKind, target, memberDefault, memberPath, member: true,
                        memberShape: member.Value);
                    }
                }
            }
        }

        internal void ValidateStructuralExclusivity()
        {
            foreach (var (id, shape) in _visited)
            {
                budget.Work();
                if (shape.GetProperty("type").GetString() != "structure" ||
                    !shape.TryGetProperty("members", out var members)) { continue; }
                var owners = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var member in members.EnumerateObject())
                {
                    var path = "$/shapes/" + Escape(id) + "/members/" + Escape(member.Name);
                    budget.Work(path: path);
                    Check(member.Value, "member", member.Name, path);
                    if (shapes.TryGetProperty(member.Value.GetProperty("target").GetString()!, out var target))
                    {
                        Check(target, "target", member.Name, path);
                    }
                }
                if (owners.ContainsKey("smithy.api#eventPayload"))
                {
                    foreach (var member in members.EnumerateObject())
                    {
                        var path = "$/shapes/" + Escape(id) + "/members/" + Escape(member.Name);
                        budget.Work(path: path);
                        ValidationContext.Require(TryTrait(member.Value, "smithy.api#eventPayload", out _) ||
                            TryTrait(member.Value, "smithy.api#eventHeader", out _), path, "document.event_binding",
                            "Every other member of a structure with an event payload must be an event header.");
                    }
                }

                void Check(JsonElement value, string mode, string memberName, string path)
                {
                    if (!value.TryGetProperty("traits", out var traits)) { return; }
                    foreach (var trait in traits.EnumerateObject())
                    {
                        budget.Work(path: path);
                        if (trait.Name is "smithy.api#idempotencyToken" or "smithy.api#eventPayload" or
                            "smithy.api#httpResponseCode" or "smithy.api#httpPayload" or
                            "smithy.api#httpQueryParams" or "smithy.api#httpPrefixHeaders" && mode == "member")
                        {
                            ValidationContext.Require(owners.TryAdd(trait.Name, memberName), path,
                                "document.trait_exclusivity",
                                "Only one member of a Smithy structure can carry this exclusive member trait.");
                            continue;
                        }
                        if (!shapes.TryGetProperty(trait.Name, out var definition) ||
                            !definition.TryGetProperty("traits", out var markers) ||
                            markers.ValueKind != JsonValueKind.Object ||
                            !markers.TryGetProperty("smithy.api#trait", out var marker) ||
                            marker.ValueKind != JsonValueKind.Object ||
                            !marker.TryGetProperty("structurallyExclusive", out var exclusive) ||
                            exclusive.ValueKind != JsonValueKind.String ||
                            exclusive.GetString() != mode) { continue; }
                        ValidationContext.Require(owners.TryAdd(trait.Name, memberName) ||
                            owners[trait.Name] == memberName, path, "document.trait_exclusivity",
                            "A structurally exclusive Smithy trait can select only one member of a structure.");
                    }
                }
            }
        }

        internal void ValidateUniqueItems()
        {
            foreach (var (id, shape) in _visited)
            {
                budget.Work();
                if (shape.GetProperty("type").GetString() != "list" ||
                    !shape.TryGetProperty("traits", out var traits) ||
                    !traits.TryGetProperty("smithy.api#uniqueItems", out _)) { continue; }
                var path = "$/shapes/" + Escape(id) + "/traits/smithy.api#uniqueItems";
                var pending = new Stack<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                pending.Push(shape.GetProperty("member").GetProperty("target").GetString()!);
                while (pending.TryPop(out var targetId))
                {
                    budget.Work(path: path);
                    if (!seen.Add(targetId)) { continue; }
                    var target = shapes.TryGetProperty(targetId, out var supplied) ? supplied : default;
                    var kind = target.ValueKind == JsonValueKind.Object
                        ? target.GetProperty("type").GetString() : SmithyPreludeKind(targetId);
                    ValidationContext.Require(kind is not ("float" or "double" or "document"), path,
                        "document.unique_items_target",
                        "A Smithy uniqueItems list cannot transitively contain floats, doubles or documents.");
                    if (target.ValueKind != JsonValueKind.Object) { continue; }
                    switch (kind)
                    {
                        case "structure":
                        case "union":
                            if (target.TryGetProperty("members", out var members))
                            {
                                foreach (var member in members.EnumerateObject())
                                {
                                    budget.Work(path: path);
                                    pending.Push(member.Value.GetProperty("target").GetString()!);
                                }
                            }
                            break;
                        case "list":
                            pending.Push(target.GetProperty("member").GetProperty("target").GetString()!);
                            break;
                        case "map":
                            pending.Push(target.GetProperty("key").GetProperty("target").GetString()!);
                            pending.Push(target.GetProperty("value").GetProperty("target").GetString()!);
                            break;
                    }
                }
            }
        }

        private void ValidateRequestCompression(JsonElement operation, string path)
        {
            if (!TryTrait(operation, "smithy.api#requestCompression", out _) ||
                !operation.TryGetProperty("input", out var input) ||
                !shapes.TryGetProperty(input.GetProperty("target").GetString()!, out var structure) ||
                !structure.TryGetProperty("members", out var members)) { return; }
            foreach (var member in members.EnumerateObject())
            {
                budget.Work();
                if (!shapes.TryGetProperty(member.Value.GetProperty("target").GetString()!, out var target)) { continue; }
                ValidationContext.Require(!TryTrait(target, "smithy.api#streaming", out _) ||
                    !TryTrait(target, "smithy.api#requiresLength", out _),
                    path + "/traits/smithy.api#requestCompression", "document.request_compression",
                    "Request compression cannot combine streaming and requiresLength on an input member target.");
            }
        }

        internal void ValidateStreaming()
        {
            var streams = _visited.Where(static entry => TryTrait(entry.Value, "smithy.api#streaming", out _))
                .ToDictionary(static entry => entry.Key, static entry => entry.Value, StringComparer.Ordinal);
            if (streams.Count == 0) { return; }
            var inputs = new HashSet<string>(StringComparer.Ordinal);
            var outputs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var shape in shapes.EnumerateObject())
            {
                budget.Work();
                if (shape.Value.GetProperty("type").GetString() != "operation") { continue; }
                foreach (var slot in new[] { "input", "output" })
                {
                    if (shape.Value.TryGetProperty(slot, out var reference) &&
                        reference.ValueKind == JsonValueKind.Object &&
                        reference.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.String)
                    {
                        (slot == "input" ? inputs : outputs).Add(target.GetString()!);
                    }
                }
            }
            var containers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var shape in shapes.EnumerateObject())
            {
                budget.Work();
                var kind = shape.Value.GetProperty("type").GetString();
                if (!Members(shape.Name, shape.Value, kind).Any(entry =>
                    entry.Member.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.String &&
                    streams.ContainsKey(target.GetString()!))) { continue; }
                var count = 0;
                foreach (var (member, memberPath) in Members(shape.Name, shape.Value, kind))
                {
                    if (!member.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.String ||
                        !shapes.TryGetProperty(target.GetString()!, out var stream) ||
                        !TryTrait(stream, "smithy.api#streaming", out _)) { continue; }
                    ValidationContext.Require(kind == "structure" &&
                        (inputs.Contains(shape.Name) || outputs.Contains(shape.Name)), memberPath,
                        "document.streaming_usage", "Streaming shapes require top-level operation input or output members.");
                    ValidationContext.Require(++count == 1, memberPath, "document.trait_exclusivity",
                        "Only one member of a Smithy structure can target a streaming shape.");
                    if (stream.GetProperty("type").GetString() == "blob")
                    {
                        ValidationContext.Require(TryTrait(member, "smithy.api#required", out _) ||
                            TryDefault(member, out _), memberPath, "document.streaming_member",
                            "A member targeting a streaming blob requires a required or default trait.");
                    }
                    if (TryTrait(stream, "smithy.api#requiresLength", out _))
                    {
                        ValidationContext.Require(inputs.Contains(shape.Name) && !outputs.Contains(shape.Name), memberPath,
                            "document.streaming_usage", "A requiresLength blob can only be referenced by operation input members.");
                    }
                    containers.Add(shape.Name);
                }
            }
            foreach (var shape in shapes.EnumerateObject())
            {
                budget.Work();
                foreach (var (member, memberPath) in Members(shape.Name, shape.Value, shape.Value.GetProperty("type").GetString()))
                {
                    ValidationContext.Require(!member.TryGetProperty("target", out var target) ||
                        target.ValueKind != JsonValueKind.String || !containers.Contains(target.GetString()!),
                        memberPath, "document.streaming_usage",
                        "A structure containing a streaming member cannot be targeted by another member.");
                }
            }

            IEnumerable<(JsonElement Member, string Path)> Members(string id, JsonElement shape, string? kind)
            {
                var path = "$/shapes/" + Escape(id);
                if (kind is "structure" or "union" or "enum" or "intEnum" &&
                    shape.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Object)
                {
                    foreach (var member in members.EnumerateObject())
                    {
                        budget.Work();
                        if (member.Value.ValueKind == JsonValueKind.Object)
                        { yield return (member.Value, path + "/members/" + Escape(member.Name)); }
                    }
                }
                foreach (var name in kind == "list" ? new[] { "member" } : kind == "map" ? new[] { "key", "value" } : [])
                {
                    budget.Work();
                    if (shape.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.Object)
                    { yield return (member, path + "/" + name); }
                }
            }
        }

        private static bool TryDefault(JsonElement shape, out JsonElement value)
        {
            value = default;
            return shape.TryGetProperty("traits", out var traits) && traits.ValueKind == JsonValueKind.Object &&
                traits.TryGetProperty("smithy.api#default", out value);
        }

        private bool MatchesPrimitiveDefault(string kind, JsonElement value, string path) =>
            kind == "boolean" ? value.ValueKind == JsonValueKind.False :
                value.ValueKind == JsonValueKind.Number && JsonNumber.Read(value, budget, path).IsZero;

        private void ValidatePreludeShape(string id, JsonElement shape, string? kind, string path)
        {
            var preludeKind = SmithyPreludeKind(id);
            if (preludeKind is null) { return; }
            ValidationContext.Require(kind == preludeKind, path + "/type", "document.prelude_shape",
                "A supplied Smithy prelude data shape must retain its predefined kind.");
            if (id == "smithy.api#Unit")
            {
                ValidationContext.Require(!shape.TryGetProperty("members", out var members) ||
                    members.ValueKind == JsonValueKind.Object && !members.EnumerateObject().Any(),
                    path + "/members", "document.prelude_shape",
                    "The Smithy Unit prelude shape cannot declare members.");
            }
            if (IsSmithyPrimitivePrelude(id) && TryDefault(shape, out var value))
            {
                ValidationContext.Require(MatchesPrimitiveDefault(preludeKind, value, path + "/traits/smithy.api#default"),
                    path + "/traits/smithy.api#default", "document.prelude_default",
                    "A supplied primitive Smithy prelude shape must retain its predefined default.");
            }
        }

        private void ValidateDefault(string kind, JsonElement target, JsonElement value, string path, bool member,
            JsonElement memberShape = default)
        {
            path += "/traits/smithy.api#default";
            budget.Work(path: path);
            ValidationContext.Require(kind is "blob" or "boolean" or "document" or "string" or
                "byte" or "short" or "integer" or "long" or "float" or "double" or
                "bigInteger" or "bigDecimal" or "timestamp" or "enum" or "intEnum" or "list" or "map",
                path, "document.trait_target", "Smithy defaults require a simple, list or map target.");
            if (value.ValueKind == JsonValueKind.Null)
            {
                ValidationContext.Require(member, path, "document.default_value",
                    "A root Smithy default cannot be null.");
                return;
            }
            if (value.ValueKind == JsonValueKind.String && kind is "float" or "double")
            {
                ValidationContext.Require(value.GetString() is "NaN" or "Infinity" or "-Infinity", path,
                    "document.default_value", "A string floating-point default must be NaN, Infinity or -Infinity.");
                if (TryTrait(memberShape, "smithy.api#range", out _) || TryTrait(target, "smithy.api#range", out _))
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.special_range_default",
                        "Range checks on special floating-point defaults are not supported.");
                }
                return;
            }
            var encodedNumber = value.ValueKind == JsonValueKind.String && kind is "bigInteger" or "bigDecimal"
                ? ReadSmithyNumber(value, path, "smithy.numeric_string_default") : (JsonNumber?)null;
            var valid = kind switch
            {
                "string" or "enum" or "blob" => value.ValueKind == JsonValueKind.String,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "bigInteger" or "bigDecimal" => value.ValueKind == JsonValueKind.Number || encodedNumber.HasValue,
                "list" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0,
                "map" => value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any(),
                "document" => value.ValueKind != JsonValueKind.Array && value.ValueKind != JsonValueKind.Object ||
                    value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0 ||
                    value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any(),
                "timestamp" => value.ValueKind is JsonValueKind.Number or JsonValueKind.String,
                _ => value.ValueKind == JsonValueKind.Number
            };
            ValidationContext.Require(valid, path, "document.default_value",
                "The Smithy default value is incompatible with its target type.");
            if (kind == "timestamp")
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    ValidateTimestampString(value.GetString()!, path);
                    return;
                }
                ValidateTimestampNumber(value, path, "document.default_timestamp");
                return;
            }
            var length = 0;
            if (kind == "blob")
            {
                var text = value.GetString()!;
                budget.Work(text.Length, path);
                ValidationContext.Require(Convert.TryFromBase64String(text, new byte[text.Length], out length),
                    path, "document.default_value", "A Smithy blob default must contain valid base64.");
            }
            if (kind is "byte" or "short" or "integer" or "long" or "bigInteger" or "intEnum")
            {
                var number = encodedNumber ?? JsonNumber.Read(value, budget, path);
                ValidationContext.Require(number.IsInteger && FitsNumericRange(kind, number), path, "document.default_value",
                    "A Smithy integer default must be integral and fit its target range.");
            }
            if (kind is "float" or "double")
            {
                ValidationContext.Require(kind == "float"
                    ? value.TryGetSingle(out var single) && float.IsFinite(single)
                    : value.TryGetDouble(out var number) && double.IsFinite(number),
                    path, "document.default_value", "A Smithy floating-point default must fit its target range.");
            }
            if (kind is "enum" or "intEnum")
            {
                var found = false;
                foreach (var item in target.GetProperty("members").EnumerateObject())
                {
                    budget.Work(path: path);
                    if (item.Value.TryGetProperty("traits", out var traits) &&
                        traits.TryGetProperty("smithy.api#enumValue", out var enumValue))
                    {
                        found |= SchemaJson.Equal(value, enumValue, budget);
                    }
                    else { found |= kind == "enum" && value.GetString() == item.Name; }
                }
                ValidationContext.Require(found, path, "document.default_value",
                    "A Smithy enum default must match a declared value.");
            }
            if (kind == "string" && TryTrait(target, "smithy.api#enum", out var legacyEnum))
            {
                ValidationContext.Require(MatchesLegacyEnum(value.GetString()!, legacyEnum, path), path, "document.default_enum",
                    "A Smithy string default must match a declared enum trait value.");
            }
            if (kind is "string" or "enum" &&
                (TryTrait(memberShape, "smithy.api#pattern", out _) || TryTrait(target, "smithy.api#pattern", out _)))
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.pattern_default",
                    "Pattern matching on Smithy defaults is not supported.");
            }
            if (kind is "string" or "enum" or "blob" or "list" or "map")
            {
                var hasLength = TryTrait(memberShape, "smithy.api#length", out var constraint) ||
                    TryTrait(target, "smithy.api#length", out constraint);
                if (!hasLength) { return; }
                if (kind is "string" or "enum")
                {
                    var text = value.GetString()!;
                    budget.Work(text.Length, path);
                    foreach (var rune in text.EnumerateRunes()) { length++; }
                }
                var number = new JsonNumber(false, length.ToString(System.Globalization.CultureInfo.InvariantCulture), 0);
                if (constraint.TryGetProperty("min", out var min))
                {
                    ValidationContext.Require(number.CompareTo(JsonNumber.Read(min, budget, path)) >= 0,
                        path, "document.default_length", "The Smithy default is shorter than its effective length minimum.");
                }
                if (constraint.TryGetProperty("max", out var max))
                {
                    ValidationContext.Require(number.CompareTo(JsonNumber.Read(max, budget, path)) <= 0,
                        path, "document.default_length", "The Smithy default exceeds its effective length maximum.");
                }
            }
            if (IsNumericKind(kind) &&
                (TryTrait(memberShape, "smithy.api#range", out var range) || TryTrait(target, "smithy.api#range", out range)))
            {
                var number = encodedNumber ?? JsonNumber.Read(value, budget, path);
                if (range.TryGetProperty("min", out var min))
                {
                    ValidationContext.Require(number.CompareTo(ReadSmithyNumber(min, path, "smithy.numeric_string_range")) >= 0,
                        path, "document.default_range", "The Smithy default is below its effective range minimum.");
                }
                if (range.TryGetProperty("max", out var max))
                {
                    ValidationContext.Require(number.CompareTo(ReadSmithyNumber(max, path, "smithy.numeric_string_range")) <= 0,
                        path, "document.default_range", "The Smithy default exceeds its effective range maximum.");
                }
            }
        }

        private static bool TryTrait(JsonElement shape, string name, out JsonElement value)
        {
            value = default;
            return shape.ValueKind == JsonValueKind.Object &&
                shape.TryGetProperty("traits", out var traits) && traits.ValueKind == JsonValueKind.Object &&
                traits.TryGetProperty(name, out value);
        }

        private JsonNumber ReadSmithyNumber(JsonElement value, string path, string unsupportedCode)
        {
            if (value.ValueKind != JsonValueKind.String) { return JsonNumber.Read(value, budget, path); }
            var text = value.GetString()!;
            budget.Work(text.Length, path);
            if (text.Length > 256)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.number",
                    "Numeric values are limited to 256 source characters.");
            }
            if (!SmithyEncodedNumber().IsMatch(text))
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, unsupportedCode,
                    "Only JSON-number spellings of string-encoded Smithy numbers are supported.");
            }
            using var parsed = JsonDocument.Parse(text);
            return JsonNumber.Read(parsed.RootElement, budget, path);
        }

        private void ValidateTimestampNumber(JsonElement value, string path, string code)
        {
            var seconds = JsonNumber.Read(value, budget, path);
            ValidationContext.Require((seconds.IsZero || seconds.Exponent >= -3) &&
                seconds.CompareTo(new(true, "62135596800", 0)) >= 0 &&
                seconds.CompareTo(new(false, "253402300799999", -3)) <= 0,
                path, code,
                "A Smithy timestamp must be epoch seconds within years 0001 through 9999 at millisecond resolution.");
        }

        private void ValidateTimestampString(string text, string path)
        {
            budget.Work(text.Length, path);
            ValidationContext.Require(SmithyUtcTimestamp().IsMatch(text), path, "document.default_timestamp",
                "A Smithy string timestamp default must use RFC 3339 UTC Z syntax without an offset.");
            var year = Part(0, 4);
            var month = Part(5, 2);
            var day = Part(8, 2);
            var hour = Part(11, 2);
            var minute = Part(14, 2);
            var second = Part(17, 2);
            ValidationContext.Require(year >= 1 && month is >= 1 and <= 12 &&
                day >= 1 && day <= DateTime.DaysInMonth(year, month) &&
                hour <= 23 && minute <= 59 && second <= 60,
                path, "document.default_timestamp", "The Smithy timestamp default must contain a valid Gregorian date and time.");
            if (second == 60 || text.Length > 24 && text.AsSpan(23, text.Length - 24).ContainsAnyExcept('0'))
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.timestamp_default",
                    "Leap seconds and sub-millisecond string timestamp defaults are not supported.");
            }

            int Part(int start, int count) => int.Parse(text.AsSpan(start, count),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        }

        private static bool IsNumericKind(string? kind) => kind is "byte" or "short" or "integer" or "long" or
            "float" or "double" or "bigInteger" or "bigDecimal" or "intEnum";

        private static readonly string s_floatMaximum = new System.Numerics.BigInteger(float.MaxValue)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        private static readonly string s_doubleMaximum = new System.Numerics.BigInteger(double.MaxValue)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

        private static bool FitsNumericRange(string? kind, JsonNumber number)
        {
            var bounds = kind switch
            {
                "byte" => ("128", "127"),
                "short" => ("32768", "32767"),
                "integer" or "intEnum" => ("2147483648", "2147483647"),
                "long" => ("9223372036854775808", "9223372036854775807"),
                "float" => (s_floatMaximum, s_floatMaximum),
                "double" => (s_doubleMaximum, s_doubleMaximum),
                _ => ((string, string)?)null
            };
            return bounds is null || number.CompareTo(new(true, bounds.Value.Item1, 0)) >= 0 &&
                number.CompareTo(new(false, bounds.Value.Item2, 0)) <= 0;
        }

        private void ValidateEndpoint(JsonElement operation, string path)
        {
            if (!TryTrait(operation, "smithy.api#endpoint", out var endpoint)) { return; }
            var prefixPath = path + "/traits/smithy.api#endpoint/hostPrefix";
            var prefix = endpoint.GetProperty("hostPrefix").GetString()!;
            budget.Work(prefix.Length, prefixPath);
            var labels = new HashSet<string>(StringComparer.Ordinal);
            var position = 0;
            var previousLabel = false;
            while (position < prefix.Length)
            {
                var open = prefix.IndexOf('{', position);
                var end = open < 0 ? prefix.Length : open;
                var literal = prefix.AsSpan(position, end - position);
                ValidationContext.Require(SmithyHostPrefixLiteral().IsMatch(literal),
                    prefixPath, "document.endpoint_prefix",
                    "A Smithy host prefix permits only RFC 3986 registered-name literals and label placeholders.");
                if (open < 0) { break; }
                var close = prefix.IndexOf('}', open + 1);
                ValidationContext.Require(close >= 0 && (!previousLabel || literal.Length > 0),
                    prefixPath, "document.endpoint_prefix",
                    "Smithy endpoint labels must be closed and cannot be adjacent.");
                var name = prefix[(open + 1)..close];
                ValidationContext.Require(IsSmithyShapeId("example#" + name) && labels.Add(name),
                    prefixPath, "document.endpoint_prefix",
                    "Smithy endpoint labels require valid, distinct member names.");
                position = close + 1;
                previousLabel = true;
            }
            if (labels.Count == 0) { return; }
            var members = default(JsonElement);
            if (operation.TryGetProperty("input", out var input) &&
                shapes.TryGetProperty(input.GetProperty("target").GetString()!, out var inputShape))
            {
                inputShape.TryGetProperty("members", out members);
            }
            foreach (var name in labels)
            {
                budget.Work(path: prefixPath);
                ValidationContext.Require(members.ValueKind == JsonValueKind.Object &&
                    members.TryGetProperty(name, out var member) &&
                    TryTrait(member, "smithy.api#required", out _) &&
                    TryTrait(member, "smithy.api#hostLabel", out _),
                    prefixPath, "document.endpoint_label",
                    "Every endpoint label requires an exact-name required string input member marked with hostLabel.");
            }
        }

        private void ValidateHttpBindingTarget(JsonElement member, string trait, string path)
        {
            var kind = TargetKind(member, out var target);
            if (trait is "smithy.api#httpPrefixHeaders" or "smithy.api#httpQueryParams")
            {
                ValidationContext.Require(kind is null or "map", path, "document.trait_target",
                    "This Smithy HTTP binding requires a map target.");
                if (kind is null) { return; }
                ValidationContext.Require(trait != "smithy.api#httpPrefixHeaders" ||
                    !TryTrait(target, "smithy.api#sparse", out _), path, "document.trait_target",
                    "Smithy httpPrefixHeaders cannot target a sparse map.");
                if (!target.TryGetProperty("value", out var value)) { return; }
                kind = TargetKind(value, out target);
            }
            if (kind == "list" && trait != "smithy.api#httpPrefixHeaders")
            {
                if (!target.TryGetProperty("member", out var item)) { return; }
                kind = TargetKind(item, out _);
            }
            var allowed = kind is null or "string" or "enum" ||
                trait is "smithy.api#httpHeader" or "smithy.api#httpQuery" &&
                (kind is "boolean" or "timestamp" or "intEnum" || IsNumericKind(kind));
            ValidationContext.Require(allowed, path, "document.trait_target",
                "The Smithy HTTP binding target does not match its required scalar, list or map value types.");

            string? TargetKind(JsonElement reference, out JsonElement shape)
            {
                shape = default;
                if (reference.ValueKind != JsonValueKind.Object ||
                    !reference.TryGetProperty("target", out var id) || id.ValueKind != JsonValueKind.String) { return null; }
                return shapes.TryGetProperty(id.GetString()!, out shape)
                    ? shape.GetProperty("type").GetString() : SmithyPreludeKind(id.GetString()!);
            }
        }

        private void ValidateHttpPayloads(JsonElement operation)
        {
            var httpBound = TryTrait(operation, "smithy.api#http", out _);
            foreach (var name in new[] { "input", "output" })
            {
                if (operation.TryGetProperty(name, out var reference))
                {
                    ValidateContainer(reference, isInput: name == "input", requireStreamingPayload: httpBound);
                }
            }
            if (operation.TryGetProperty("errors", out var errors))
            {
                foreach (var reference in errors.EnumerateArray())
                {
                    ValidateContainer(reference, isInput: false, requireStreamingPayload: false);
                }
            }

            void ValidateContainer(JsonElement reference, bool isInput, bool requireStreamingPayload)
            {
                var id = reference.GetProperty("target").GetString()!;
                if (!shapes.TryGetProperty(id, out var container) ||
                    !container.TryGetProperty("members", out var members)) { return; }
                var path = "$/shapes/" + Escape(id) + "/members";
                var hasPayload = false;
                foreach (var member in members.EnumerateObject())
                {
                    var memberPath = path + "/" + Escape(member.Name);
                    budget.Work(path: memberPath);
                    var payload = TryTrait(member.Value, "smithy.api#httpPayload", out _);
                    hasPayload |= payload;
                    if (requireStreamingPayload)
                    {
                        var targetId = member.Value.GetProperty("target").GetString()!;
                        ValidationContext.Require(payload || !shapes.TryGetProperty(targetId, out var target) ||
                            !TryTrait(target, "smithy.api#streaming", out _),
                            memberPath, "document.http_streaming_payload",
                            "An HTTP-bound operation must mark streaming input and output members with httpPayload.");
                    }
                }
                if (!hasPayload) { return; }
                foreach (var member in members.EnumerateObject())
                {
                    var memberPath = path + "/" + Escape(member.Name);
                    budget.Work(path: memberPath);
                    ValidationContext.Require(TryTrait(member.Value, "smithy.api#httpPayload", out _) ||
                        TryTrait(member.Value, "smithy.api#httpHeader", out _) ||
                        TryTrait(member.Value, "smithy.api#httpPrefixHeaders", out _) ||
                        isInput && (TryTrait(member.Value, "smithy.api#httpLabel", out _) ||
                            TryTrait(member.Value, "smithy.api#httpQuery", out _) ||
                            TryTrait(member.Value, "smithy.api#httpQueryParams", out _)),
                        memberPath, "document.http_payload_binding",
                        "A top-level HTTP payload requires every sibling member to use an allowed non-body binding.");
                }
            }
        }

        private void ValidateHttpOperation(JsonElement operation, string path)
        {
            if (!TryTrait(operation, "smithy.api#http", out var http)) { return; }
            var uriPath = path + "/traits/smithy.api#http/uri";
            var uri = http.GetProperty("uri").GetString()!;
            budget.Work(uri.Length, uriPath);
            var queryIndex = uri.IndexOf('?');
            var pattern = queryIndex < 0 ? uri : uri[..queryIndex];
            ValidationContext.Require(uri.StartsWith('/') && !pattern.Contains("//", StringComparison.Ordinal) &&
                !uri.Contains('#') && !uri.EndsWith('?') &&
                (queryIndex < 0 || ApiUriSyntax.Fragment().IsMatch(uri.AsSpan(queryIndex + 1))),
                uriPath, "document.http_uri", "A Smithy HTTP URI requires a valid origin-form pattern without empty path segments or fragments.");
            var labels = new Dictionary<string, bool>(StringComparer.Ordinal);
            var hasGreedyLabel = false;
            foreach (var segment in pattern.Split('/'))
            {
                budget.Work(path: uriPath);
                if (segment.StartsWith('{') && segment.EndsWith('}'))
                {
                    var name = segment[1..^1];
                    var greedy = name.EndsWith('+');
                    if (greedy) { name = name[..^1]; }
                    ValidationContext.Require(IsSmithyShapeId("example#" + name) &&
                        labels.TryAdd(name, greedy) && (!greedy || !hasGreedyLabel),
                        uriPath, "document.http_uri", "HTTP URI labels require distinct member names and at most one greedy label.");
                    hasGreedyLabel |= greedy;
                }
                else
                {
                    ValidationContext.Require(segment is not ("." or "..") && ApiUriSyntax.Fragment().IsMatch(segment),
                        uriPath, "document.http_uri", "HTTP path segments must be URI literals or whole-segment labels, without dot segments.");
                }
            }
            var members = default(JsonElement);
            if (operation.TryGetProperty("input", out var input) &&
                shapes.TryGetProperty(input.GetProperty("target").GetString()!, out var inputShape))
            {
                inputShape.TryGetProperty("members", out members);
            }
            foreach (var (name, greedy) in labels)
            {
                budget.Work(path: uriPath);
                ValidationContext.Require(members.ValueKind == JsonValueKind.Object &&
                    members.TryGetProperty(name, out var member) &&
                    TryTrait(member, "smithy.api#required", out _) &&
                    TryTrait(member, "smithy.api#httpLabel", out _),
                    uriPath, "document.http_label", "Every HTTP URI label requires an exact-name required input member marked with httpLabel.");
                var targetId = members.GetProperty(name).GetProperty("target").GetString()!;
                var targetKind = shapes.TryGetProperty(targetId, out var target)
                    ? target.GetProperty("type").GetString() : SmithyPreludeKind(targetId);
                ValidationContext.Require(!greedy || targetKind is "string" or "enum",
                    uriPath, "document.http_label", "A greedy HTTP URI label must target a string.");
            }
            if (members.ValueKind != JsonValueKind.Object) { return; }
            foreach (var member in members.EnumerateObject())
            {
                budget.Work(path: uriPath);
                ValidationContext.Require(!TryTrait(member.Value, "smithy.api#httpLabel", out _) ||
                    labels.ContainsKey(member.Name), uriPath, "document.http_label",
                    "Every httpLabel input member requires a matching HTTP URI label.");
            }
        }

        private void RequiredReference(JsonElement shape, string name, string path, int depth, string sourceId,
            string? expected = null)
        {
            ValidationContext.Require(shape.TryGetProperty(name, out var value), path + "/" + name,
                "document.target", "The Smithy shape is missing a required member reference.");
            Reference(value, path + "/" + name, depth, sourceId, expected,
                memberContainer: shape.GetProperty("type").GetString(), memberName: name);
        }

        private void ReadErrors(JsonElement shape, string path, int depth, string id, bool requireDistinct)
        {
            if (!shape.TryGetProperty("errors", out var errors)) { return; }
            var errorsPath = path + "/errors";
            ValidationContext.Require(errors.ValueKind == JsonValueKind.Array, errorsPath, "document.errors",
                "Smithy errors must be an array.");
            var seen = requireDistinct ? new HashSet<string>(StringComparer.Ordinal) : null;
            var index = 0;
            foreach (var target in errors.EnumerateArray())
            {
                var targetPath = errorsPath + "/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                Reference(target, targetPath, depth, id, "structure", error: true);
                ValidationContext.Require(seen is null || seen.Add(target.GetProperty("target").GetString()!),
                    targetPath, "document.errors", "A Smithy service cannot repeat an error target.");
            }
        }

        private void Reference(JsonElement value, string path, int depth, string sourceId,
            string? expected = null, bool error = false,
            string? memberContainer = null, string? memberName = null)
        {
            budget.Work();
            ValidationContext.Require(value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.String &&
                IsSmithyShapeId(target.GetString()!), path, "document.target",
                "A Smithy shape reference must have an absolute root target ID.");
            ValidateReferenceMembers(value, path, allowTraits: memberContainer is not null);
            if (memberContainer is not null)
            {
                Traits(value, path, depth, sourceId, memberContainer: memberContainer, memberName: memberName);
            }
            Visit(value.GetProperty("target").GetString()!, depth + 1, expected, error,
                sourceId: sourceId, referencePath: path);
        }

        private void ValidateReferenceMembers(JsonElement reference, string path, bool allowTraits)
        {
            foreach (var property in reference.EnumerateObject())
            {
                var propertyPath = path + "/" + Escape(property.Name);
                budget.Work(path: propertyPath);
                ValidationContext.Require(property.Name == "target" ||
                    allowTraits && property.Name == "traits",
                    propertyPath, "document.reference_property",
                    "A Smithy shape reference permits only target; a member can also declare traits.");
            }
        }

        private void Traits(JsonElement shape, string path, int depth, string sourceId, string? kind = null,
            string? memberContainer = null, string? memberName = null)
        {
            if (!shape.TryGetProperty("traits", out var traits)) { return; }
            ValidationContext.Require(traits.ValueKind == JsonValueKind.Object,
                path + "/traits", "document.traits", "Smithy traits must be an object.");
            foreach (var trait in traits.EnumerateObject())
            {
                budget.Work();
                ValidationContext.Require(IsSmithyShapeId(trait.Name), path + "/traits", "document.trait_id",
                    "A Smithy trait ID must be an absolute root shape ID.");
                var traitPath = path + "/traits/" + Escape(trait.Name);
                ValidationContext.Require(trait.Name != "smithy.api#box", traitPath, "document.smithy2_box",
                    "The box trait cannot be used in Smithy 2.0 models.");
                var targetAllowed = trait.Name switch
                {
                    "smithy.api#unitType" => memberContainer is null && kind == "structure" &&
                        sourceId == "smithy.api#Unit",
                    "smithy.api#auth" => memberContainer is null && kind is "service" or "operation",
                    "smithy.api#traitValidators" => memberContainer is null &&
                        traits.TryGetProperty("smithy.api#trait", out _),
                    "smithy.api#authDefinition" or "smithy.api#protocolDefinition" =>
                        memberContainer is null &&
                        traits.TryGetProperty("smithy.api#trait", out _),
                    "smithy.api#retryable" => memberContainer is null && kind == "structure" &&
                        traits.TryGetProperty("smithy.api#error", out _),
                    "smithy.api#httpError" => memberContainer is null && kind == "structure" &&
                        traits.TryGetProperty("smithy.api#error", out _),
                    "smithy.api#http" or "smithy.api#endpoint" or "smithy.api#httpChecksumRequired" or
                        "smithy.api#optionalAuth" =>
                        memberContainer is null && kind == "operation",
                    "smithy.api#hostLabel" => memberContainer == "structure",
                    "smithy.api#httpLabel" or "smithy.api#httpPayload" or "smithy.api#httpHeader" or
                        "smithy.api#httpPrefixHeaders" or "smithy.api#httpQuery" or "smithy.api#httpQueryParams" =>
                        memberContainer == "structure",
                    "smithy.api#httpResponseCode" => memberContainer == "structure" &&
                        !TryTrait(shapes.GetProperty(sourceId), "smithy.api#input", out _),
                    "smithy.api#idempotencyToken" => memberContainer == "structure",
                    "smithy.api#eventPayload" or "smithy.api#eventHeader" => memberContainer == "structure",
                    "smithy.api#jsonName" => memberContainer is "structure" or "union",
                    "smithy.api#mediaType" => memberContainer is null && kind is "blob" or "string" or "enum",
                    "smithy.api#xmlName" => memberContainer is not null ||
                        kind is "structure" or "union",
                    "smithy.api#xmlAttribute" => memberContainer == "structure",
                    "smithy.api#xmlFlattened" => memberContainer is "structure" or "union",
                    "smithy.api#xmlNamespace" => memberContainer is not null || kind is
                        "service" or "blob" or "boolean" or "document" or "string" or
                        "byte" or "short" or "integer" or "long" or "float" or "double" or
                        "bigInteger" or "bigDecimal" or "timestamp" or "enum" or "intEnum" or
                        "list" or "map" or "structure" or "union",
                    "smithy.api#requestCompression" => memberContainer is null && kind == "operation",
                    "smithy.api#streaming" => memberContainer is null && kind is "blob" or "union",
                    "smithy.api#requiresLength" => memberContainer is null && kind == "blob" &&
                        traits.TryGetProperty("smithy.api#streaming", out _),
                    "smithy.api#sensitive" => memberContainer is null && kind is not ("service" or "operation" or "resource"),
                    "smithy.api#enum" => memberContainer is null && kind == "string",
                    "smithy.api#required" or "smithy.api#clientOptional" or "smithy.api#recommended" =>
                        memberContainer == "structure",
                    "smithy.api#addedDefault" => memberContainer == "structure" &&
                        traits.TryGetProperty("smithy.api#default", out _),
                    "smithy.api#sparse" => kind is "list" or "map",
                    "smithy.api#uniqueItems" => kind == "list",
                    "smithy.api#enumValue" => memberContainer is "enum" or "intEnum",
                    "smithy.api#input" or "smithy.api#output" or "smithy.api#error" => kind == "structure",
                    "smithy.api#readonly" or "smithy.api#idempotent" or "smithy.api#examples" or
                        "smithy.api#longPoll" => kind == "operation",
                    "smithy.api#trait" => memberContainer is null && kind is
                        "blob" or "boolean" or "document" or "string" or "byte" or "short" or "integer" or "long" or
                        "float" or "double" or "bigInteger" or "bigDecimal" or "timestamp" or
                        "list" or "map" or "structure" or "union" or "enum" or "intEnum",
                    _ => true
                };
                ValidationContext.Require(targetAllowed, traitPath, "document.trait_target",
                    "The recognized Smithy prelude trait is not applicable to this shape.");
                var conflict = trait.Name switch
                {
                    "smithy.api#recommended" => traits.TryGetProperty("smithy.api#required", out _),
                    "smithy.api#eventPayload" => traits.TryGetProperty("smithy.api#eventHeader", out _),
                    "smithy.api#eventHeader" => traits.TryGetProperty("smithy.api#eventPayload", out _),
                    "smithy.api#xmlAttribute" => traits.TryGetProperty("smithy.api#xmlNamespace", out _),
                    "smithy.api#xmlNamespace" => traits.TryGetProperty("smithy.api#xmlAttribute", out _),
                    _ when IsSmithyHttpBinding(trait.Name) => traits.EnumerateObject().Any(other =>
                        other.Name != trait.Name && IsSmithyHttpBinding(other.Name)),
                    "smithy.api#required" => traits.TryGetProperty("smithy.api#recommended", out _),
                    "smithy.api#readonly" => traits.TryGetProperty("smithy.api#idempotent", out _),
                    "smithy.api#input" => traits.TryGetProperty("smithy.api#output", out _) ||
                        traits.TryGetProperty("smithy.api#error", out _),
                    "smithy.api#output" => traits.TryGetProperty("smithy.api#input", out _) ||
                        traits.TryGetProperty("smithy.api#error", out _),
                    "smithy.api#error" => traits.TryGetProperty("smithy.api#trait", out _),
                    "smithy.api#sparse" => traits.TryGetProperty("smithy.api#uniqueItems", out _),
                    "smithy.api#uniqueItems" => traits.TryGetProperty("smithy.api#sparse", out _),
                    _ => false
                };
                ValidationContext.Require(!conflict, traitPath, "document.trait_conflict",
                    "Conflicting Smithy prelude traits cannot be applied to the same shape.");
                switch (trait.Name)
                {
                    case "smithy.api#traitValidators":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "Smithy traitValidators requires an object keyed by nonempty event IDs.");
                        foreach (var validator in trait.Value.EnumerateObject())
                        {
                            var validatorPath = traitPath + "/" + Escape(validator.Name);
                            budget.Work(validator.Name.Length, validatorPath);
                            ValidationContext.Require(validator.Name.Length > 0 &&
                                validator.Value.ValueKind == JsonValueKind.Object, validatorPath,
                                "document.trait_validator", "A Smithy trait validator requires a nonempty event ID and an object value.");
                            ValidationContext.Require(validator.Value.TryGetProperty("selector", out var validatorSelector) &&
                                validatorSelector.ValueKind == JsonValueKind.String, validatorPath + "/selector",
                                "document.trait_validator", "A Smithy trait validator requires a selector string.");
                            if (validator.Value.TryGetProperty("message", out var validatorMessage))
                            {
                                ValidationContext.Require(validatorMessage.ValueKind == JsonValueKind.String,
                                    validatorPath + "/message", "document.trait_validator",
                                    "A Smithy trait validator message must be a string.");
                            }
                            if (validator.Value.TryGetProperty("severity", out var validatorSeverity))
                            {
                                ValidationContext.Require(validatorSeverity.ValueKind == JsonValueKind.String &&
                                    validatorSeverity.GetString() is "ERROR" or "DANGER" or "WARNING" or "NOTE",
                                    validatorPath + "/severity", "document.trait_validator",
                                    "A Smithy trait validator severity must be recognized.");
                            }
                        }
                        continue;
                    case "smithy.api#auth":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Array, traitPath,
                            "document.trait_value", "The Smithy auth trait requires an ordered array of authentication scheme IDs.");
                        var schemes = new HashSet<string>(StringComparer.Ordinal);
                        var schemeIndex = 0;
                        foreach (var scheme in trait.Value.EnumerateArray())
                        {
                            var schemePath = traitPath + "/" +
                                (schemeIndex++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            budget.Work(path: schemePath);
                            ValidationContext.Require(scheme.ValueKind == JsonValueKind.String &&
                                IsSmithyShapeId(scheme.GetString()!) && schemes.Add(scheme.GetString()!),
                                schemePath, "document.auth_scheme",
                                "Smithy authentication scheme IDs must be absolute root IDs without duplicates.");
                            var schemeId = scheme.GetString()!;
                            if (shapes.TryGetProperty(schemeId, out var schemeShape))
                            {
                                ValidationContext.Require(TryTrait(schemeShape, "smithy.api#trait", out _) &&
                                    TryTrait(schemeShape, "smithy.api#authDefinition", out _),
                                    schemePath, "document.auth_scheme",
                                    "An explicit authentication scheme must be a trait marked with authDefinition.");
                                Visit(schemeId, depth + 1, traitDefinition: true, sourceId: sourceId,
                                    referencePath: schemePath);
                            }
                            else if (!IsSmithyAuthenticationScheme(schemeId))
                            {
                                Visit(schemeId, depth + 1, traitDefinition: true, sourceId: sourceId,
                                    referencePath: schemePath);
                            }
                        }
                        continue;
                    case "smithy.api#authDefinition":
                    case "smithy.api#protocolDefinition":
                        var isProtocolDefinition = trait.Name == "smithy.api#protocolDefinition";
                        var requiredTraitCode = isProtocolDefinition ?
                            "document.protocol_required_trait" : "document.auth_required_trait";
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "A Smithy authentication or protocol definition requires an object value.");
                        if (isProtocolDefinition && trait.Value.TryGetProperty("noInlineDocumentSupport", out var noInline))
                        {
                            ValidationContext.Require(noInline.ValueKind is JsonValueKind.True or JsonValueKind.False,
                                traitPath + "/noInlineDocumentSupport", "document.trait_value",
                                "The Smithy protocol inline-document support flag requires a Boolean value.");
                        }
                        if (trait.Value.TryGetProperty("traits", out var requiredTraits))
                        {
                            ValidationContext.Require(requiredTraits.ValueKind == JsonValueKind.Array,
                                traitPath + "/traits", "document.trait_value",
                                "Smithy authentication or protocol required traits must be an array of trait shape IDs.");
                            var requiredIndex = 0;
                            foreach (var requiredTrait in requiredTraits.EnumerateArray())
                            {
                                var requiredPath = traitPath + "/traits/" +
                                    (requiredIndex++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                                budget.Work(path: requiredPath);
                                ValidationContext.Require(requiredTrait.ValueKind == JsonValueKind.String &&
                                    IsSmithyShapeId(requiredTrait.GetString()!), requiredPath,
                                    requiredTraitCode, "An authentication or protocol dependency requires an absolute trait shape ID.");
                                var requiredId = requiredTrait.GetString()!;
                                if (shapes.TryGetProperty(requiredId, out var requiredShape))
                                {
                                    ValidationContext.Require(TryTrait(requiredShape, "smithy.api#trait", out _),
                                        requiredPath, requiredTraitCode,
                                        "An authentication or protocol dependency must refer to a trait definition.");
                                }
                                Visit(requiredId, depth + 1, traitDefinition: true, sourceId: sourceId,
                                    referencePath: requiredPath);
                            }
                        }
                        continue;
                    case "smithy.api#unstable":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy unstable trait requires an object value.");
                        if (trait.Value.TryGetProperty("featureId", out var featureId))
                        {
                            var featurePath = traitPath + "/featureId";
                            ValidationContext.Require(featureId.ValueKind == JsonValueKind.String, featurePath,
                                "document.trait_value", "A Smithy unstable featureId must be a string.");
                            var featureText = featureId.GetString()!;
                            budget.Work(featureText.Length, featurePath);
                            var featureLength = 0;
                            foreach (var rune in featureText.EnumerateRunes()) { featureLength++; }
                            ValidationContext.Require(featureLength <= 100, featurePath, "document.unstable_feature",
                                "A Smithy unstable featureId cannot exceed 100 Unicode scalar values.");
                        }
                        continue;
                    case "smithy.api#endpoint":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy endpoint trait requires an object value.");
                        ValidationContext.Require(trait.Value.TryGetProperty("hostPrefix", out var hostPrefix) &&
                            hostPrefix.ValueKind == JsonValueKind.String, traitPath + "/hostPrefix",
                            "document.endpoint_prefix", "The Smithy endpoint trait requires a string hostPrefix.");
                        continue;
                    case "smithy.api#hostLabel":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy hostLabel annotation requires an object value.");
                        var hostTargetId = shape.GetProperty("target").GetString()!;
                        var hostKind = shapes.TryGetProperty(hostTargetId, out var hostTarget)
                            ? hostTarget.GetProperty("type").GetString() : SmithyPreludeKind(hostTargetId);
                        ValidationContext.Require(traits.TryGetProperty("smithy.api#required", out _) &&
                            hostKind is null or "string" or "enum", traitPath, "document.trait_target",
                            "A Smithy hostLabel requires a required structure member targeting a string.");
                        continue;
                    case "smithy.api#httpHeader":
                    case "smithy.api#httpPrefixHeaders":
                    case "smithy.api#httpQuery":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.String, traitPath,
                            "document.trait_value", "Smithy named HTTP bindings require string values.");
                        var bindingName = trait.Value.GetString()!;
                        budget.Work(bindingName.Length, traitPath);
                        ValidationContext.Require(trait.Name == "smithy.api#httpPrefixHeaders" ||
                            bindingName.Length > 0, traitPath, "document.trait_value",
                            "A Smithy HTTP header or query binding name cannot be empty.");
                        ValidationContext.Require(trait.Name != "smithy.api#httpHeader" ||
                            SmithyHttpHeaderName().IsMatch(bindingName), traitPath, "document.http_header_name",
                            "The Smithy HTTP header name must satisfy the HTTP field-name token grammar.");
                        ValidateHttpBindingTarget(shape, trait.Name, traitPath);
                        continue;
                    case "smithy.api#httpQueryParams":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy httpQueryParams annotation requires an object value.");
                        ValidateHttpBindingTarget(shape, trait.Name, traitPath);
                        continue;
                    case "smithy.api#http":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy http trait requires an object value.");
                        foreach (var field in new[] { "method", "uri" })
                        {
                            ValidationContext.Require(trait.Value.TryGetProperty(field, out var text) &&
                                text.ValueKind == JsonValueKind.String, traitPath + "/" + field,
                                "document.http_binding", "The Smithy http trait requires string method and uri values.");
                        }
                        if (trait.Value.TryGetProperty("code", out var code))
                        {
                            ValidationContext.Require(code.ValueKind == JsonValueKind.Number, traitPath + "/code",
                                "document.http_code", "The Smithy HTTP success code requires an integer from 100 to 999.");
                            var status = JsonNumber.Read(code, budget, traitPath + "/code");
                            ValidationContext.Require(status.IsInteger && status.CompareTo(new(false, "100", 0)) >= 0 &&
                                status.CompareTo(new(false, "999", 0)) <= 0, traitPath + "/code",
                                "document.http_code", "The Smithy HTTP success code requires an integer from 100 to 999.");
                        }
                        continue;
                    case "smithy.api#httpLabel":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy httpLabel annotation requires an object value.");
                        var labelTargetId = shape.GetProperty("target").GetString()!;
                        var labelKind = shapes.TryGetProperty(labelTargetId, out var labelTarget)
                            ? labelTarget.GetProperty("type").GetString() : SmithyPreludeKind(labelTargetId);
                        ValidationContext.Require(traits.TryGetProperty("smithy.api#required", out _) &&
                            (labelKind is null or "string" or "enum" or "boolean" or "timestamp" or "intEnum" ||
                                IsNumericKind(labelKind)),
                            traitPath, "document.trait_target", "A Smithy httpLabel requires a required structure member targeting a string, number, boolean or timestamp.");
                        continue;
                    case "smithy.api#httpError":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Number, traitPath,
                            "document.trait_value", "The Smithy httpError trait requires an integer value.");
                        var errorStatus = JsonNumber.Read(trait.Value, budget, traitPath);
                        ValidationContext.Require(errorStatus.IsInteger && FitsNumericRange("integer", errorStatus),
                            traitPath, "document.http_error", "The Smithy HTTP error code must fit a signed 32-bit integer.");
                        continue;
                    case "smithy.api#httpResponseCode":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy httpResponseCode annotation requires an object value.");
                        var statusTargetId = shape.GetProperty("target").GetString()!;
                        var statusKind = shapes.TryGetProperty(statusTargetId, out var statusTarget)
                            ? statusTarget.GetProperty("type").GetString() : SmithyPreludeKind(statusTargetId);
                        ValidationContext.Require(statusKind is null or "integer" or "intEnum", traitPath,
                            "document.trait_target", "A Smithy HTTP response code member must target an integer.");
                        continue;
                    case "smithy.api#longPoll":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy longPoll trait requires an object value.");
                        var timeoutPath = traitPath + "/timeoutMillis";
                        ValidationContext.Require(trait.Value.TryGetProperty("timeoutMillis", out var timeout) &&
                            timeout.ValueKind == JsonValueKind.Number, timeoutPath, "document.long_poll_timeout",
                            "Smithy longPoll requires a numeric timeoutMillis value.");
                        var millis = JsonNumber.Read(timeout, budget, timeoutPath);
                        ValidationContext.Require(millis.IsInteger && FitsNumericRange("integer", millis) &&
                            millis.CompareTo(new(false, "1", 0)) >= 0, timeoutPath, "document.long_poll_timeout",
                            "Smithy longPoll timeoutMillis must be a positive signed 32-bit integer.");
                        continue;
                    case "smithy.api#mediaType":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.String, traitPath,
                            "document.trait_value", "The Smithy mediaType trait requires a string value.");
                        var mediaTypeText = trait.Value.GetString()!;
                        budget.Work(mediaTypeText.Length, traitPath);
                        ValidationContext.Require(IsDeclaredMediaType(mediaTypeText),
                            traitPath, "document.media_type",
                            "The Smithy media type requires RFC 6838 type/subtype names and valid parameters.");
                        continue;
                    case "smithy.api#xmlNamespace":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy xmlNamespace trait requires an object value.");
                        ValidationContext.Require(trait.Value.TryGetProperty("uri", out var namespaceUri) &&
                            namespaceUri.ValueKind == JsonValueKind.String && namespaceUri.GetString()!.Length > 0,
                            traitPath + "/uri", "document.xml_namespace", "An XML namespace requires a nonempty URI reference.");
                        var namespaceText = namespaceUri.GetString()!;
                        budget.Work(namespaceText.Length, traitPath + "/uri");
                        ValidationContext.Require(IsSmithyNamespaceUri(namespaceText),
                            traitPath + "/uri", "document.xml_namespace", "The XML namespace URI reference is malformed.");
                        if (trait.Value.TryGetProperty("prefix", out var namespacePrefix))
                        {
                            ValidationContext.Require(namespacePrefix.ValueKind == JsonValueKind.String,
                                traitPath + "/prefix", "document.xml_namespace", "An XML namespace prefix must be a string.");
                            var prefixText = namespacePrefix.GetString()!;
                            budget.Work(prefixText.Length, traitPath + "/prefix");
                            ValidationContext.Require(!prefixText.Contains(':') && SmithyXmlName().IsMatch(prefixText),
                                traitPath + "/prefix", "document.xml_namespace",
                                "An XML namespace prefix must follow the Smithy ASCII identifier grammar.");
                        }
                        continue;
                    case "smithy.api#xmlName":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.String, traitPath,
                            "document.trait_value", "The Smithy xmlName trait requires a string value.");
                        var xmlName = trait.Value.GetString()!;
                        budget.Work(xmlName.Length, traitPath);
                        ValidationContext.Require(SmithyXmlName().IsMatch(xmlName), traitPath,
                            "document.xml_name", "The Smithy XML name must follow its ASCII identifier or prefix:identifier grammar.");
                        continue;
                    case "smithy.api#xmlAttribute":
                    case "smithy.api#xmlFlattened":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "Smithy XML binding annotations require object values.");
                        var xmlTargetId = shape.GetProperty("target").GetString()!;
                        var xmlKind = shapes.TryGetProperty(xmlTargetId, out var xmlTarget)
                            ? xmlTarget.GetProperty("type").GetString() : SmithyPreludeKind(xmlTargetId);
                        ValidationContext.Require(xmlKind is null || (trait.Name == "smithy.api#xmlFlattened"
                            ? xmlKind is "list" or "map"
                            : IsNumericKind(xmlKind) || xmlKind is "intEnum" or "boolean" or "string" or "enum" or "timestamp"),
                            traitPath, "document.trait_target", "The Smithy XML binding has an ineligible member target.");
                        continue;
                    case "smithy.api#jsonName":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.String, traitPath,
                            "document.trait_value", "The Smithy jsonName trait requires a string value.");
                        continue;
                    case "smithy.api#idRef":
                        var referenceKind = kind;
                        if (memberContainer is not null)
                        {
                            var referenceTargetId = shape.GetProperty("target").GetString()!;
                            referenceKind = shapes.TryGetProperty(referenceTargetId, out var referenceTarget)
                                ? referenceTarget.GetProperty("type").GetString() : SmithyPreludeKind(referenceTargetId);
                        }
                        ValidationContext.Require(memberContainer is not null && referenceKind is null ||
                            referenceKind is "string" or "enum", traitPath, "document.trait_target",
                            "Smithy idRef requires a string or a member targeting one.");
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy idRef trait requires an object value.");
                        foreach (var referenceProperty in trait.Value.EnumerateObject())
                        {
                            budget.Work(path: traitPath);
                            if (referenceProperty.Name is "selector" or "errorMessage")
                            {
                                ValidationContext.Require(referenceProperty.Value.ValueKind == JsonValueKind.String,
                                    traitPath + "/" + referenceProperty.Name, "document.trait_value",
                                    "Smithy reference selectors and error messages require string values.");
                            }
                            else if (referenceProperty.Name == "failWhenMissing")
                            {
                                ValidationContext.Require(referenceProperty.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                                    traitPath + "/failWhenMissing", "document.trait_value",
                                    "The Smithy reference missing-target flag requires a Boolean value.");
                            }
                        }
                        continue;
                    case "smithy.api#timestampFormat":
                        var timestampKind = kind;
                        if (memberContainer is not null)
                        {
                            var targetId = shape.GetProperty("target").GetString()!;
                            timestampKind = shapes.TryGetProperty(targetId, out var timestampTarget)
                                ? timestampTarget.GetProperty("type").GetString() : SmithyPreludeKind(targetId);
                        }
                        ValidationContext.Require(memberContainer is not null && timestampKind is null ||
                            timestampKind == "timestamp", traitPath, "document.trait_target",
                            "Smithy timestampFormat requires a timestamp or a member targeting one.");
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.String &&
                            trait.Value.GetString() is "date-time" or "http-date" or "epoch-seconds", traitPath,
                            "document.trait_value", "The Smithy timestamp format must be a recognized format.");
                        continue;
                    case "smithy.api#retryable":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy retryable trait requires an object value.");
                        if (trait.Value.TryGetProperty("throttling", out var throttling))
                        {
                            ValidationContext.Require(throttling.ValueKind is JsonValueKind.True or JsonValueKind.False,
                                traitPath + "/throttling", "document.trait_value",
                                "Smithy retryable throttling must be a Boolean value.");
                        }
                        continue;
                    case "smithy.api#eventPayload":
                    case "smithy.api#eventHeader":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "Smithy event binding annotations require object values.");
                        var eventTargetId = shape.GetProperty("target").GetString()!;
                        var eventKind = shapes.TryGetProperty(eventTargetId, out var eventTarget)
                            ? eventTarget.GetProperty("type").GetString() : SmithyPreludeKind(eventTargetId);
                        ValidationContext.Require(eventKind is null || (trait.Name == "smithy.api#eventPayload"
                            ? eventKind is "blob" or "string" or "enum" or "structure" or "union"
                            : eventKind is "boolean" or "byte" or "short" or "integer" or "intEnum" or "long" or
                                "blob" or "string" or "enum" or "timestamp"),
                            traitPath, "document.trait_target", "The Smithy event binding has an ineligible member target.");
                        continue;
                    case "smithy.api#idempotencyToken":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy idempotencyToken annotation requires an object value.");
                        var tokenTargetId = shape.GetProperty("target").GetString()!;
                        var tokenKind = shapes.TryGetProperty(tokenTargetId, out var tokenTarget)
                            ? tokenTarget.GetProperty("type").GetString() : SmithyPreludeKind(tokenTargetId);
                        ValidationContext.Require(tokenKind is null or "string" or "enum", traitPath,
                            "document.trait_target", "A Smithy idempotency token must target a string.");
                        continue;
                    case "smithy.api#examples":
                        ValidateExamples(shape, trait.Value, traitPath);
                        continue;
                    case "smithy.api#suppress":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Array, traitPath,
                            "document.trait_value", "Smithy suppress requires an array of nonempty event ID strings.");
                        var suppressionIndex = 0;
                        foreach (var suppression in trait.Value.EnumerateArray())
                        {
                            var suppressionPath = traitPath + "/" +
                                (suppressionIndex++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            budget.Work(path: suppressionPath);
                            ValidationContext.Require(suppression.ValueKind == JsonValueKind.String &&
                                suppression.GetString()!.Length > 0, suppressionPath,
                                "document.trait_value", "A Smithy suppressed event ID must be a nonempty string.");
                        }
                        continue;
                    case "smithy.api#tags":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Array, traitPath,
                            "document.trait_value", "Smithy tags require an array of strings.");
                        var tagIndex = 0;
                        foreach (var tag in trait.Value.EnumerateArray())
                        {
                            var tagPath = traitPath + "/" + (tagIndex++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            budget.Work(path: tagPath);
                            ValidationContext.Require(tag.ValueKind == JsonValueKind.String, tagPath,
                                "document.trait_value", "Smithy tags must be strings.");
                        }
                        continue;
                    case "smithy.api#deprecated":
                    case "smithy.api#recommended":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "Smithy lifecycle annotations require object values.");
                        foreach (var name in trait.Name == "smithy.api#deprecated"
                            ? new[] { "message", "since" } : new[] { "reason" })
                        {
                            budget.Work(path: traitPath);
                            if (trait.Value.TryGetProperty(name, out var text))
                            {
                                ValidationContext.Require(text.ValueKind == JsonValueKind.String, traitPath + "/" + name,
                                    "document.trait_value", "Smithy lifecycle annotation text must be a string.");
                            }
                        }
                        continue;
                    case "smithy.api#enum":
                        ValidateLegacyEnum(trait.Value, traitPath);
                        continue;
                    case "smithy.api#pattern":
                        var patternKind = kind;
                        if (memberContainer is not null)
                        {
                            var targetId = shape.GetProperty("target").GetString()!;
                            patternKind = shapes.TryGetProperty(targetId, out var patternTarget)
                                ? patternTarget.GetProperty("type").GetString() : SmithyPreludeKind(targetId);
                        }
                        ValidationContext.Require(memberContainer is not null && patternKind is null ||
                            patternKind is "string" or "enum", traitPath, "document.trait_target",
                            "Smithy pattern requires a string or a member targeting a string.");
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.String, traitPath,
                            "document.trait_value", "The Smithy pattern trait requires a string value.");
                        SchemaPattern.Validate(trait.Value.GetString()!, budget, traitPath);
                        continue;
                    case "smithy.api#range":
                        var rangeKind = kind;
                        if (memberContainer is not null)
                        {
                            var targetId = shape.GetProperty("target").GetString()!;
                            rangeKind = shapes.TryGetProperty(targetId, out var rangeTarget)
                                ? rangeTarget.GetProperty("type").GetString() : SmithyPreludeKind(targetId);
                        }
                        ValidationContext.Require(memberContainer is not null && rangeKind is null || IsNumericKind(rangeKind),
                            traitPath, "document.trait_target",
                            "Smithy range requires a numeric shape or a member targeting one.");
                        ValidateRangeDeclaration(trait.Value, rangeKind, traitPath);
                        continue;
                    case "smithy.api#length":
                        var lengthKind = kind;
                        if (memberContainer is not null)
                        {
                            var targetId = shape.GetProperty("target").GetString()!;
                            lengthKind = shapes.TryGetProperty(targetId, out var lengthTarget)
                                ? lengthTarget.GetProperty("type").GetString() : SmithyPreludeKind(targetId);
                        }
                        ValidationContext.Require(memberContainer is not null && lengthKind is null ||
                            lengthKind is "string" or "enum" or "blob" or "list" or "map",
                            traitPath, "document.trait_target",
                            "Smithy length requires a string, blob, list or map, or a member targeting one.");
                        ValidateLengthDeclaration(trait.Value, traitPath);
                        continue;
                    case "smithy.api#requestCompression":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy requestCompression trait requires an object value.");
                        ValidationContext.Require(trait.Value.TryGetProperty("encodings", out var encodings) &&
                            encodings.ValueKind == JsonValueKind.Array && encodings.GetArrayLength() > 0,
                            traitPath + "/encodings", "document.request_compression",
                            "Request compression requires a nonempty encodings array.");
                        var encodingIndex = 0;
                        foreach (var encoding in encodings.EnumerateArray())
                        {
                            budget.Work();
                            ValidationContext.Require(encoding.ValueKind == JsonValueKind.String &&
                                string.Equals(encoding.GetString(), "gzip", StringComparison.OrdinalIgnoreCase),
                                traitPath + "/encodings/" + (encodingIndex++).ToString(System.Globalization.CultureInfo.InvariantCulture),
                                "document.request_compression", "Only the case-insensitive gzip compression algorithm is defined.");
                        }
                        continue;
                    case "smithy.api#externalDocumentation":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object &&
                            trait.Value.EnumerateObject().Any(), traitPath, "document.external_documentation",
                            "Smithy external documentation requires a nonempty map of named URLs.");
                        foreach (var link in trait.Value.EnumerateObject())
                        {
                            var linkPath = traitPath + "/" + Escape(link.Name);
                            budget.Work(link.Name.Length, linkPath);
                            ValidationContext.Require(link.Name.Length > 0, linkPath, "document.external_documentation",
                                "An external documentation link requires a nonempty name.");
                            ValidationContext.Require(link.Value.ValueKind == JsonValueKind.String &&
                                link.Value.GetString()!.Length > 0, linkPath, "document.external_documentation",
                                "An external documentation link requires a nonempty URL string.");
                            var linkText = link.Value.GetString()!;
                            budget.Work(linkText.Length, linkPath);
                            ValidationContext.Require(!HasRawUriWhitespaceOrControls(linkText) &&
                                Uri.TryCreate(linkText, UriKind.Absolute, out _) &&
                                Uri.IsWellFormedUriString(linkText, UriKind.Absolute), linkPath,
                                "document.external_documentation", "An external documentation link requires a well-formed absolute URL.");
                        }
                        continue;
                    case "smithy.api#documentation":
                    case "smithy.api#title":
                    case "smithy.api#since":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.String, traitPath,
                            "document.trait_value", "The Smithy documentation annotation requires a string value.");
                        continue;
                    case "smithy.api#error":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.String &&
                            trait.Value.GetString() is "client" or "server", traitPath,
                            "document.trait_value", "The Smithy error trait requires client or server.");
                        continue;
                    case "smithy.api#required":
                    case "smithy.api#httpChecksumRequired":
                    case "smithy.api#optionalAuth":
                    case "smithy.api#httpPayload":
                    case "smithy.api#streaming":
                    case "smithy.api#requiresLength":
                    case "smithy.api#unitType":
                    case "smithy.api#internal":
                    case "smithy.api#sensitive":
                    case "smithy.api#clientOptional":
                    case "smithy.api#addedDefault":
                    case "smithy.api#sparse":
                    case "smithy.api#uniqueItems":
                    case "smithy.api#private":
                    case "smithy.api#input":
                    case "smithy.api#output":
                    case "smithy.api#readonly":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "Smithy annotation traits require object values.");
                        continue;
                    case "smithy.api#idempotent":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy idempotent trait requires an object value.");
                        ValidateIdempotent(shape, trait.Value, traitPath);
                        continue;
                    case "smithy.api#trait":
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object, traitPath,
                            "document.trait_value", "The Smithy trait marker requires an object value.");
                        ValidateTraitMarker(trait.Value, traitPath);
                        continue;
                    case "smithy.api#default":
                        ValidationContext.Require(memberContainer is null && kind is not null ||
                            memberContainer == "structure", traitPath, "document.trait_target",
                            "A Smithy default requires a root shape or structure member.");
                        continue;
                    case "smithy.api#enumValue":
                        continue;
                    case "smithy.api#references":
                        ValidationContext.Require(memberContainer is null && kind is "structure" or "string", traitPath,
                            "document.trait_target", "Smithy references can only apply to a structure or string shape.");
                        ValidateDesignReferences(shape, kind!, trait.Value, traitPath);
                        continue;
                    case "smithy.api#createsResources":
                    case "smithy.api#putsResources":
                    case "smithy.api#readsResources":
                    case "smithy.api#updatesResources":
                    case "smithy.api#deletesResources":
                        ValidationContext.Require(memberContainer is null && kind == "operation", traitPath,
                            "document.trait_target", "A Smithy lifecycle association requires an operation.");
                        ValidateLifecycleAssociation(shape, trait.Name, trait.Value, traitPath);
                        continue;
                    case "smithy.api#resourceIdentifier":
                        ValidationContext.Require(memberContainer == "structure" &&
                            traits.TryGetProperty("smithy.api#required", out _), traitPath, "document.trait_target",
                            "Smithy resourceIdentifier requires a required structure member.");
                        ValidateResourceIdentifier(sourceId, memberName!, shape, trait.Value, traitPath);
                        continue;
                    case "smithy.api#paginated":
                        ValidationContext.Require(memberContainer is null && kind is "operation" or "service", traitPath,
                            "document.trait_target", "Smithy paginated can only apply to an operation or service.");
                        ValidatePagination(shape, kind!, trait.Value, traitPath);
                        continue;
                    case "smithy.api#noReplace":
                        ValidationContext.Require(memberContainer is null && kind == "resource" &&
                            shape.TryGetProperty("put", out _), traitPath, "document.trait_target",
                            "Smithy noReplace requires a Resource with a put lifecycle operation.");
                        continue;
                    case "smithy.api#property":
                        ValidationContext.Require(memberContainer == "structure", traitPath, "document.trait_target",
                            "Smithy property requires a structure member.");
                        ValidateResourceProperty(sourceId, shape, trait.Value, traitPath);
                        continue;
                    case "smithy.api#notProperty":
                        ValidationContext.Require(memberContainer == "structure" && IsOperationPropertyStructure(sourceId, traitPath) ||
                            memberContainer is null && traits.TryGetProperty("smithy.api#trait", out _),
                            traitPath, "document.trait_target", "Smithy notProperty requires an operation member or a trait definition.");
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object && !trait.Value.EnumerateObject().MoveNext(),
                            traitPath, "document.trait_value", "Smithy notProperty requires an empty annotation object.");
                        continue;
                    case "smithy.api#nestedProperties":
                        ValidationContext.Require(memberContainer == "structure" &&
                            IsOperationPropertyStructure(sourceId, traitPath, topLevelOnly: true), traitPath,
                            "document.trait_target", "Smithy nestedProperties requires a top-level operation member.");
                        ValidationContext.Require(trait.Value.ValueKind == JsonValueKind.Object && !trait.Value.EnumerateObject().MoveNext(),
                            traitPath, "document.trait_value", "Smithy nestedProperties requires an empty annotation object.");
                        _ = NestedPropertyStructure(shape, collection: null, traitPath);
                        continue;
                }
                if (shapes.TryGetProperty(trait.Name, out var definition))
                {
                    ValidationContext.Require(definition.TryGetProperty("traits", out var markers) &&
                        markers.ValueKind == JsonValueKind.Object && markers.TryGetProperty("smithy.api#trait", out _),
                        path + "/traits", "document.trait_definition", "An applied custom trait must target a trait definition.");
                    var marker = definition.GetProperty("traits").GetProperty("smithy.api#trait");
                    if (marker.ValueKind == JsonValueKind.Object && marker.TryGetProperty("conflicts", out var conflicts) &&
                        conflicts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var other in conflicts.EnumerateArray())
                        {
                            budget.Work(path: traitPath);
                            ValidationContext.Require(other.ValueKind != JsonValueKind.String ||
                                !traits.TryGetProperty(other.GetString()!, out _), traitPath, "document.trait_conflict",
                                "An applied Smithy trait conflicts with another trait on this shape.");
                        }
                    }
                }
                Visit(trait.Name, depth + 1, traitDefinition: true, sourceId: sourceId, referencePath: traitPath);
                _traitNodes.Add((trait.Name, trait.Value, traitPath, memberContainer is null ? kind! : "member",
                    shape, memberName is null ? sourceId : sourceId + "$" + memberName));
            }
        }

        internal void ValidateServiceBindings(string? operationId, JsonElement operation)
        {
            const string traitId = "smithy.api#paginated";
            var paginated = TryTrait(operation, traitId, out var authored);
            var requireCompleteClosure = operationId is null;
            var checkedResources = requireCompleteClosure ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (var service in shapes.EnumerateObject())
            {
                budget.Work();
                if (service.Value.GetProperty("type").GetString() != "service") { continue; }
                if (requireCompleteClosure && TryTrait(service.Value, "smithy.api#mixin", out _)) { continue; }
                var containsOperation = ContainsSingleBinding(service);
                if (!paginated || !containsOperation) { continue; }
                var path = "$/shapes/" + Escape(service.Name) + "/traits/" + Escape(traitId);
                var inherited = default(JsonElement);
                if (TryTrait(service.Value, traitId, out inherited))
                {
                    ValidatePagination(operation, "operation", inherited, path, authored);
                }
                foreach (var name in new[] { "inputToken", "outputToken" })
                {
                    budget.Work(path: path);
                    ValidationContext.Require(authored.TryGetProperty(name, out _) ||
                        inherited.ValueKind == JsonValueKind.Object && inherited.TryGetProperty(name, out _),
                        path + "/" + name, "document.paginated",
                        "A paginated Smithy operation bound to a service requires an input and output token.");
                }
            }
            if (checkedResources is not null)
            {
                foreach (var resource in shapes.EnumerateObject())
                {
                    budget.Work();
                    if (resource.Value.GetProperty("type").GetString() == "resource" &&
                        !checkedResources.Contains(resource.Name) && !TryTrait(resource.Value, "smithy.api#mixin", out _))
                    {
                        _ = ContainsSingleBinding(resource, standaloneResource: true);
                    }
                }
            }

            bool ContainsSingleBinding(JsonProperty root, bool standaloneResource = false)
            {
                var owners = new Dictionary<string, string>(StringComparer.Ordinal);
                var pending = new Stack<(string Id, JsonElement Shape, int Depth)>();
                var operationOwners = new Dictionary<string, string>(StringComparer.Ordinal);
                var bindingPath = "$/shapes/" + Escape(root.Name);
                pending.Push((root.Name, root.Value, 0));
                while (pending.TryPop(out var container))
                {
                    if (requireCompleteClosure && container.Depth > Math.Min(Capabilities.MaxReferenceDepth, budget.Options.MaxDepth))
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Indeterminate, SlotPath(container.Id, "resources"),
                            "limit.reference_depth", "The Smithy service resource binding depth limit was exceeded.");
                    }
                    var isResource = standaloneResource || container.Id != root.Name;
                    if (isResource) { checkedResources?.Add(container.Id); }
                    foreach (var binding in container.Shape.EnumerateObject())
                    {
                        budget.Work();
                        if (isResource && binding.Name is "put" or "create" or "read" or "update" or "delete" or "list")
                        {
                            CheckOperation(RequireTarget(binding.Value, "operation", container.Id,
                                SlotPath(container.Id, binding.Name)), container.Id);
                        }
                        else if (binding.Name == "operations" || isResource && binding.Name == "collectionOperations")
                        {
                            foreach (var id in ReadBindings(binding, container.Id, "operation"))
                            {
                                CheckOperation(id, container.Id);
                            }
                        }
                        else if (binding.Name == "resources")
                        {
                            foreach (var id in ReadBindings(binding, container.Id, "resource"))
                            {
                                if (owners.TryAdd(id, container.Id))
                                {
                                    if (!standaloneResource && shapes.TryGetProperty(id, out var resource))
                                    {
                                        pending.Push((id, resource, container.Depth + 1));
                                    }
                                }
                                else
                                {
                                    ValidationContext.Require(owners[id] == container.Id, bindingPath, "document.service_binding",
                                        "A Smithy Resource cannot be bound to multiple shapes within a Service.");
                                }
                            }
                        }
                    }
                }
                if (requireCompleteClosure && !standaloneResource)
                {
                    ValidateServiceClosureNames(root, owners.Keys.Concat(operationOwners.Keys));
                }
                return operationId is not null && operationOwners.ContainsKey(operationId);

                void CheckOperation(string target, string owner)
                {
                    ValidationContext.Require(operationOwners.TryAdd(target, owner) || operationOwners[target] == owner,
                        bindingPath, "document.service_binding",
                        "A Smithy operation cannot be bound to multiple shapes within a Service.");
                }

                IEnumerable<string> ReadBindings(JsonProperty binding, string owner, string kind)
                {
                    var path = SlotPath(owner, binding.Name);
                    ValidationContext.Require(binding.Value.ValueKind == JsonValueKind.Array, path, "document.service_binding",
                        "A Smithy Service or Resource binding list must be an array.");
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var reference in binding.Value.EnumerateArray())
                    {
                        var target = RequireTarget(reference, kind, owner, path);
                        ValidationContext.Require(seen.Add(target), path, "document.service_binding",
                            "A Smithy Service or Resource binding list cannot repeat a target.");
                        yield return target;
                    }
                }

                string RequireTarget(JsonElement reference, string kind, string owner, string path)
                {
                    var id = ReadSmithyTarget(reference);
                    budget.Work(1L + (id?.Length ?? 0), path);
                    ValidationContext.Require(id is not null && IsSmithyShapeId(id), path, "document.service_binding",
                        "A Smithy Service or Resource binding must name an absolute shape ID.");
                    if (requireCompleteClosure) { ValidateReferenceMembers(reference, path, allowTraits: false); }
                    ValidationContext.Require((!shapes.TryGetProperty(id, out var supplied) || supplied.GetProperty("type").GetString() == kind) &&
                        SmithyPreludeKind(id) is null, path, "document.service_binding",
                        $"A Smithy {kind} binding targets the wrong shape kind.");
                    if (requireCompleteClosure && supplied.ValueKind == JsonValueKind.Undefined)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.unresolved",
                            "The assembled Smithy AST does not supply a required Service or Resource binding target.");
                    }
                    if (requireCompleteClosure)
                    {
                        ValidatePrivateAccess(owner, id, supplied, path);
                        ValidationContext.Require(!TryTrait(supplied, "smithy.api#mixin", out _), path,
                            "smithy.mixin_reference", "A Smithy binding cannot target a mixin.");
                    }
                    return id;
                }

                static string SlotPath(string owner, string name) => "$/shapes/" + Escape(owner) + "/" + name;
            }
        }

        private void ValidateServiceClosureNames(JsonProperty service, IEnumerable<string> bindings)
        {
            var servicePath = "$/shapes/" + Escape(service.Name);
            var path = servicePath + "/rename";
            var hasRenames = service.Value.TryGetProperty("rename", out var renames) &&
                renames.ValueKind == JsonValueKind.Object;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<string>();
            Add(service.Name);
            foreach (var binding in bindings) { Add(binding); }
            AddList(service.Value, "errors");
            while (pending.TryDequeue(out var target))
            {
                budget.Work(path: path);
                if (!shapes.TryGetProperty(target, out var shape)) { continue; }
                switch (ReadSmithyKind(shape))
                {
                    case "operation":
                        AddMember(shape, "input");
                        AddMember(shape, "output");
                        AddList(shape, "errors");
                        break;
                    case "resource":
                        AddMap(shape, "identifiers");
                        AddMap(shape, "properties");
                        break;
                    case "structure" or "union" or "enum" or "intEnum":
                        AddMap(shape, "members");
                        break;
                    case "list":
                        AddMember(shape, "member");
                        break;
                    case "map":
                        AddMember(shape, "key");
                        AddMember(shape, "value");
                        break;
                }
            }
            var unchangedNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in seen)
            {
                budget.Work(id.Length + 1L, path);
                if (hasRenames && renames.TryGetProperty(id, out _)) { continue; }
                if (!shapes.TryGetProperty(id, out _) && SmithyPreludeKind(id) is null) { continue; }
                var name = id[(id.IndexOf('#') + 1)..];
                ValidationContext.Require(unchangedNames.TryAdd(name, id) || Compatible(id, unchangedNames[name], allowList: true),
                    servicePath, "document.service_shape_name",
                    "Incompatible shapes in a Smithy service closure must have distinct names, ignoring case.");
            }
            if (!hasRenames) { return; }
            var renamedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rename in renames.EnumerateObject())
            {
                budget.Work(rename.Name.Length + 1L, path);
                var entryPath = path + "/" + Escape(rename.Name);
                ValidationContext.Require(seen.Contains(rename.Name), entryPath,
                    "document.service_rename", "A Smithy service can only rename shapes in its closure.");
                if (rename.Value.ValueKind == JsonValueKind.String)
                {
                    var name = rename.Value.GetString()!;
                    budget.Work(name.Length + 1L, entryPath);
                    ValidationContext.Require(!unchangedNames.ContainsKey(name) && renamedNames.Add(name), entryPath,
                        "document.service_shape_name", "A renamed shape must have a distinct name within its service, ignoring case.");
                }
            }

            bool Compatible(string left, string right, bool allowList)
            {
                budget.Work(1L + left.Length + right.Length, servicePath);
                shapes.TryGetProperty(left, out var a);
                shapes.TryGetProperty(right, out var b);
                var kind = ReadSmithyKind(a) ?? SmithyPreludeKind(left);
                if (kind != (ReadSmithyKind(b) ?? SmithyPreludeKind(right))) { return false; }
                if (kind is "blob" or "boolean" or "document" or "string" or "byte" or "short" or "integer" or "long" or
                    "float" or "double" or "bigInteger" or "bigDecimal" or "timestamp")
                {
                    var implicitA = IsSmithyPrimitivePrelude(left) &&
                        (a.ValueKind == JsonValueKind.Undefined || !TryDefault(a, out _));
                    var implicitB = IsSmithyPrimitivePrelude(right) &&
                        (b.ValueKind == JsonValueKind.Undefined || !TryDefault(b, out _));
                    if (implicitA != implicitB)
                    {
                        var implicitShape = implicitA ? a : b;
                        var explicitTraits = TraitsOf(implicitA ? b : a);
                        if (explicitTraits.ValueKind != JsonValueKind.Object ||
                            !explicitTraits.TryGetProperty("smithy.api#default", out var value) ||
                            !MatchesPrimitiveDefault(kind, value, servicePath)) { return false; }
                        var implicitTraits = TraitsOf(implicitShape);
                        var count = 0;
                        foreach (var trait in explicitTraits.EnumerateObject())
                        {
                            budget.Work(trait.Name.Length + 1L, servicePath);
                            if (trait.NameEquals("smithy.api#default")) { continue; }
                            if (implicitTraits.ValueKind != JsonValueKind.Object ||
                                !implicitTraits.TryGetProperty(trait.Name, out var other) ||
                                !SchemaJson.Equal(trait.Value, other, budget)) { return false; }
                            count++;
                        }
                        if (implicitTraits.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var _ in implicitTraits.EnumerateObject()) { budget.Work(path: servicePath); count--; }
                        }
                        return count == 0;
                    }
                    return EqualTraits(a, b);
                }
                return allowList && kind == "list" && EqualTraits(a, b) &&
                    a.TryGetProperty("member", out var aMember) && b.TryGetProperty("member", out var bMember) &&
                    EqualTraits(aMember, bMember) && ReadSmithyTarget(aMember) is { } aTarget &&
                    ReadSmithyTarget(bMember) is { } bTarget && Compatible(aTarget, bTarget, allowList: false);
            }
            bool EqualTraits(JsonElement left, JsonElement right)
            {
                var a = TraitsOf(left);
                var b = TraitsOf(right);
                var emptyA = a.ValueKind == JsonValueKind.Undefined ||
                    a.ValueKind == JsonValueKind.Object && !a.EnumerateObject().MoveNext();
                var emptyB = b.ValueKind == JsonValueKind.Undefined ||
                    b.ValueKind == JsonValueKind.Object && !b.EnumerateObject().MoveNext();
                return emptyA || emptyB ? emptyA && emptyB : SchemaJson.Equal(a, b, budget);
            }
            static JsonElement TraitsOf(JsonElement shape) =>
                shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("traits", out var traits) ? traits : default;

            void Add(string id)
            {
                budget.Work(id.Length + 1L, path);
                if (seen.Add(id)) { pending.Enqueue(id); }
            }
            void AddReference(JsonElement reference)
            {
                budget.Work(path: path);
                if (ReadSmithyTarget(reference) is { } id) { Add(id); }
            }
            void AddMember(JsonElement shape, string member)
            {
                if (shape.TryGetProperty(member, out var reference)) { AddReference(reference); }
            }
            void AddList(JsonElement shape, string member)
            {
                if (!shape.TryGetProperty(member, out var list) || list.ValueKind != JsonValueKind.Array) { return; }
                foreach (var reference in list.EnumerateArray()) { AddReference(reference); }
            }
            void AddMap(JsonElement shape, string member)
            {
                if (!shape.TryGetProperty(member, out var map) || map.ValueKind != JsonValueKind.Object) { return; }
                foreach (var entry in map.EnumerateObject()) { AddReference(entry.Value); }
            }
        }

        private static void ValidatePrivateAccess(string owner, string target, JsonElement shape, string path)
        {
            if (TryTrait(shape, "smithy.api#private", out _))
            {
                ValidationContext.Require(owner.AsSpan(0, owner.IndexOf('#')).SequenceEqual(target.AsSpan(0, target.IndexOf('#'))),
                    path, "document.private_access", "A private Smithy shape can only be referenced from its own namespace.");
            }
        }

        private void ValidatePagination(JsonElement operation, string kind, JsonElement trait, string path,
            JsonElement overrides = default)
        {
            const string code = "document.paginated";
            ValidationContext.Require(trait.ValueKind == JsonValueKind.Object, path, code, "Smithy pagination settings must be an object.");
            foreach (var setting in trait.EnumerateObject())
            {
                var fieldPath = path + "/" + Escape(setting.Name);
                budget.Work(1L + setting.Name.Length, fieldPath);
                var input = setting.Name is "inputToken" or "pageSize";
                ValidationContext.Require((input || setting.Name is "outputToken" or "items") &&
                    setting.Value.ValueKind == JsonValueKind.String, fieldPath, code,
                    "A Smithy pagination setting must name a supported member or path.");
                var text = setting.Value.GetString()!;
                budget.Work(1L + text.Length, fieldPath);
                var names = text.Split('.');
                ValidationContext.Require((!input || names.Length == 1) &&
                    names.All(static name => !name.Contains('#') && IsSmithyShapeId("example#" + name)),
                    fieldPath, code, "A Smithy pagination member path must use nonempty identifiers; input names cannot be nested.");
                if (kind == "service" || overrides.ValueKind == JsonValueKind.Object &&
                    overrides.TryGetProperty(setting.Name, out _)) { continue; }
                var slot = input ? "input" : "output";
                var target = operation.TryGetProperty(slot, out var reference) ? ReadSmithyTarget(reference) : null;
                JsonElement member = default;
                foreach (var name in names)
                {
                    budget.Work(1L + name.Length, fieldPath);
                    ValidationContext.Require(target is not null && shapes.TryGetProperty(target, out var structure) &&
                        structure.GetProperty("type").GetString() == "structure" &&
                        structure.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Object &&
                        members.TryGetProperty(name, out member), fieldPath, code,
                        "A Smithy pagination path must resolve through structure members.");
                    target = ReadSmithyTarget(member);
                }
                ValidationContext.Require(target is not null, fieldPath, code, "A Smithy pagination member requires a target shape.");
                var targetKind = shapes.TryGetProperty(target, out var supplied) ? supplied.GetProperty("type").GetString() : SmithyPreludeKind(target);
                var validTarget = setting.Name switch
                {
                    "items" => targetKind is "list" or "map",
                    "pageSize" => targetKind is "byte" or "short" or "integer" or "long",
                    _ => targetKind is "string" or "map"
                };
                ValidationContext.Require(validTarget, fieldPath, code, "The Smithy pagination member targets an incompatible shape.");
                ValidationContext.Require(setting.Name != "inputToken" || !TryTrait(member, "smithy.api#required", out _),
                    fieldPath, code, "A Smithy pagination input token cannot be required.");
            }
        }

        private void ValidateLifecycleAssociation(JsonElement operation, string trait, JsonElement value, string path)
        {
            const string code = "document.resource_association";
            ValidationContext.Require(value.ValueKind == JsonValueKind.Array, path, code,
                "A Smithy lifecycle association must be a list of Resource bindings.");
            var index = 0;
            foreach (var binding in value.EnumerateArray())
            {
                ValidateLifecycleAssociationBinding(operation, trait, binding, path + "/" + index++);
            }
        }

        private void ValidateLifecycleAssociationBinding(JsonElement operation, string trait, JsonElement binding, string bindingPath,
            HashSet<string>? locatedProperties = null)
        {
            const string code = "document.resource_association";
            var deletion = trait == "smithy.api#deletesResources";
            budget.Work(path: bindingPath);
            JsonElement reference = default;
            ValidationContext.Require(binding.ValueKind == JsonValueKind.Object &&
                binding.TryGetProperty("resource", out reference) && reference.ValueKind == JsonValueKind.String &&
                IsSmithyShapeId(reference.GetString()!), bindingPath + "/resource", code,
                "A Smithy lifecycle association must name an absolute Resource shape ID.");
            var id = reference.GetString()!;
            budget.Work(1L + id.Length, bindingPath);
            if (!shapes.TryGetProperty(id, out var resource) && SmithyPreludeKind(id) is null)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, bindingPath + "/resource",
                    "dependency.unresolved", "The Smithy lifecycle association Resource is not supplied.");
            }
            ValidationContext.Require(ReadSmithyKind(resource) == "resource", bindingPath + "/resource", code,
                "A Smithy lifecycle association must target a Resource.");
            if (locatedProperties is null && resource.TryGetProperty("properties", out var propertyDeclarations) &&
                propertyDeclarations.ValueKind == JsonValueKind.Object && propertyDeclarations.EnumerateObject().MoveNext())
            {
                _modeledOperationResources.TryAdd(id, resource);
            }
            foreach (var field in binding.EnumerateObject())
            {
                budget.Work(1L + field.Name.Length, bindingPath);
                var fieldPath = bindingPath + "/" + Escape(field.Name);
                switch (field.Name)
                {
                    case "resource":
                        break;
                    case "identifiersFrom":
                    case "propertiesFrom" when !deletion:
                        RequireLocator(field.Value, fieldPath);
                        var memberKind = field.Name == "identifiersFrom" ? "identifiers" : "properties";
                        ValidateInferredLifecycleBindings(operation, binding, resource, memberKind,
                            LifecycleAssociationSide(memberKind, trait), field.Value.GetString()!, fieldPath, locatedProperties);
                        break;
                    case "identifiers":
                    case "properties" when !deletion:
                        ValidationContext.Require(field.Value.ValueKind == JsonValueKind.Object, fieldPath, code,
                            "Smithy lifecycle association member bindings must be a map.");
                        List<string>? identifierProjection = null;
                        foreach (var member in field.Value.EnumerateObject())
                        {
                            var memberPath = fieldPath + "/" + Escape(member.Name);
                            budget.Work(1L + member.Name.Length, memberPath);
                            JsonElement declaration = default;
                            ValidationContext.Require(resource.TryGetProperty(field.Name, out var declarations) &&
                                declarations.ValueKind == JsonValueKind.Object && declarations.TryGetProperty(member.Name, out declaration), memberPath, code,
                                "The Smithy lifecycle association names an undeclared Resource member.");
                            JsonElement locator = default;
                            ValidationContext.Require(member.Value.ValueKind == JsonValueKind.Object &&
                                member.Value.TryGetProperty("path", out locator) && member.Value.EnumerateObject().Count() == 1,
                                memberPath, code, "A Smithy Resource member binding must contain only a path.");
                            RequireLocator(locator, memberPath + "/path");
                            var locatorPath = memberPath + "/path";
                            List<string>? projection = field.Name == "identifiers" ? [] : null;
                            var target = ResolveLifecycleLocator(operation, LifecycleAssociationSide(field.Name, trait),
                                locator.GetString()!, locatorPath, projection: projection);
                            var expected = UnwrapLifecycleList(ReadSmithyTarget(declaration)!, locatorPath);
                            ValidationContext.Require(target == expected, locatorPath, code,
                                "The Smithy lifecycle association locator must resolve to the Resource member's base shape.");
                            if (projection is { Count: > 0 })
                            {
                                budget.Work(projection.Count, locatorPath);
                                ValidationContext.Require(identifierProjection is null ||
                                    identifierProjection.SequenceEqual(projection, StringComparer.Ordinal), locatorPath, code,
                                    "Composite Smithy Resource identifiers project through different lists and have ambiguous cardinality.");
                                identifierProjection ??= projection;
                            }
                            if (field.Name == "properties") { locatedProperties?.Add(member.Name); }
                        }
                        break;
                    default:
                        ValidationContext.Fail(DocumentValidationStatus.Invalid, fieldPath, code,
                            "The Smithy lifecycle association contains an unexpected field.");
                        break;
                }
            }

            void RequireLocator(JsonElement locator, string locatorPath)
            {
                ValidationContext.Require(locator.ValueKind == JsonValueKind.String && locator.GetString()!.Length != 0,
                    locatorPath, code, "A Smithy lifecycle association locator must be a nonempty string.");
                budget.Work(locator.GetString()!.Length, locatorPath);
            }
        }

        private static string LifecycleAssociationSide(string memberKind, string trait) =>
            (memberKind, trait) is ("identifiers", "smithy.api#createsResources") or ("properties", "smithy.api#readsResources")
                ? "output" : "input";

        private void ValidateInferredLifecycleBindings(JsonElement operation, JsonElement binding, JsonElement resource,
            string memberKind, string side, string locator, string path, HashSet<string>? locatedProperties)
        {
            const string code = "document.resource_association";
            var id = ResolveLifecycleLocator(operation, side, locator, path, infer: true);
            _associationStructures.Add(id);
            var structure = ReadLifecycleLocatorShape(id, path);
            _ = resource.TryGetProperty("identifiers", out var identifiers);
            _ = resource.TryGetProperty("properties", out var properties);
            _ = binding.TryGetProperty(memberKind, out var overrides);
            var matched = false;
            var boundIds = new HashSet<string>(StringComparer.Ordinal);
            var boundProperties = new HashSet<string>(StringComparer.Ordinal);
            if (structure.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Object)
            {
                foreach (var member in members.EnumerateObject())
                {
                    budget.Work(1L + member.Name.Length, path);
                    if (TryTrait(member.Value, "smithy.api#notProperty", out _)) { continue; }
                    var renamedId = TryTrait(member.Value, "smithy.api#resourceIdentifier", out var identifierTrait);
                    var renamedProperty = TryTrait(member.Value, "smithy.api#property", out var propertyTrait);
                    ValidationContext.Require(!renamedId || identifierTrait.ValueKind == JsonValueKind.String, path, code,
                        "A Smithy lifecycle association identifier alias must be a string.");
                    var identifierName = renamedId ? identifierTrait.GetString()! : member.Name;
                    var propertyName = renamedProperty ? ReadResourcePropertyName(propertyTrait, path) : member.Name;
                    var exempt = IsExemptFromPropertyBinding(member.Value, path);
                    var kind = "identifiers";
                    var name = identifierName;
                    if (!renamedProperty && Find(identifiers, identifierName, out var declaration))
                    {
                        ValidationContext.Require(boundIds.Add(name), path, code, "Multiple members infer the same Smithy Resource identifier.");
                    }
                    else if (!exempt && Find(properties, propertyName, out declaration))
                    {
                        kind = "properties";
                        name = propertyName;
                        ValidationContext.Require(boundProperties.Add(name), path, code, "Multiple members infer the same Smithy Resource property.");
                    }
                    else
                    {
                        ValidationContext.Require(exempt && !renamedId, path, code,
                            $"The inferred Smithy member '{member.Name}' binds neither a Resource identifier nor a property.");
                        continue;
                    }
                    matched |= kind == memberKind;
                    if (kind == memberKind && Find(overrides, name, out _)) { continue; }
                    var target = ReadSmithyTarget(member.Value);
                    var expected = ReadSmithyTarget(declaration);
                    ValidationContext.Require(target is not null && expected is not null &&
                        UnwrapLifecycleList(target, path) == UnwrapLifecycleList(expected, path), path, code,
                        $"The inferred Smithy member '{member.Name}' must match the declared Resource member's base shape.");
                    if (kind == "properties" && memberKind == kind) { locatedProperties?.Add(name); }
                }
            }
            ValidationContext.Require(matched, path, code, $"The Smithy lifecycle locator does not infer any Resource {memberKind}.");

            static bool Find(JsonElement map, string name, out JsonElement value)
            {
                value = default;
                return map.ValueKind == JsonValueKind.Object && map.TryGetProperty(name, out value);
            }
        }

        private string ResolveLifecycleLocator(JsonElement operation, string side, string locator, string path, bool infer = false,
            List<string>? projection = null)
        {
            const string code = "document.resource_association";
            var target = operation.TryGetProperty(side, out var reference) ? ReadSmithyTarget(reference) : null;
            ValidationContext.Require(target is not null && target != "smithy.api#Unit", path, code,
                $"A Smithy lifecycle association locator requires an operation {side} structure.");
            var position = 0;
            var accessedMember = false;
            SkipSpace();
            ReadSegment();
            while (position < locator.Length)
            {
                budget.Work(path: path);
                if (locator[position] == '[')
                {
                    position++;
                    SkipSpace();
                    var wildcard = position < locator.Length && locator[position] == '*';
                    if (wildcard)
                    {
                        position++;
                        SkipSpace();
                    }
                    ValidationContext.Require(position < locator.Length && locator[position++] == ']', path, code,
                        "A Smithy lifecycle locator supports only list wildcard or flatten brackets.");
                    var list = ReadLifecycleLocatorShape(target!, path);
                    JsonElement item = default;
                    ValidationContext.Require(ReadSmithyKind(list) == "list" && list.TryGetProperty("member", out item) &&
                        ReadSmithyTarget(item) is not null, path, code, "A Smithy lifecycle locator projection requires a list.");
                    projection?.Add(target!);
                    target = ReadSmithyTarget(item);
                    if (!wildcard)
                    {
                        var nested = ReadLifecycleLocatorShape(target!, path);
                        if (ReadSmithyKind(nested) == "list")
                        {
                            target = nested.TryGetProperty("member", out var nestedItem) ? ReadSmithyTarget(nestedItem) : null;
                            ValidationContext.Require(target is not null, path, code, "A flattened Smithy list requires a member target.");
                        }
                    }
                    SkipSpace();
                }
                else
                {
                    ValidationContext.Require(locator[position++] == '.', path, code,
                        "The Smithy lifecycle locator is outside the supported structural JMESPath subset.");
                    SkipSpace();
                    ValidationContext.Require(position < locator.Length && locator[position] != '[', path, code,
                        "A Smithy lifecycle locator requires a member after a dot.");
                    ReadSegment();
                }
            }
            if (!infer) { return UnwrapLifecycleList(target!, path, projection); }
            ValidationContext.Require(accessedMember && ReadSmithyKind(ReadLifecycleLocatorShape(target!, path)) == "structure",
                path, code, "A Smithy inferred lifecycle locator must resolve to a nested structure or projection of structures.");
            return target!;

            void SkipSpace()
            {
                while (position < locator.Length && locator[position] is ' ' or '\t' or '\r' or '\n') { position++; }
            }

            void ReadSegment()
            {
                if (position < locator.Length && locator[position] == '@')
                {
                    position++;
                    SkipSpace();
                    return;
                }
                if (position < locator.Length && locator[position] == '[') { return; }
                var start = position;
                string member;
                if (position < locator.Length && locator[position] == '"')
                {
                    position++;
                    while (position < locator.Length && locator[position] != '"')
                    {
                        if (locator[position++] == '\\' && position < locator.Length) { position++; }
                    }
                    ValidationContext.Require(position < locator.Length, path, code, "A Smithy lifecycle locator has an unclosed quoted member.");
                    position++;
                    try
                    {
                        using var quoted = JsonDocument.Parse(locator.AsMemory(start, position - start));
                        member = quoted.RootElement.GetString()!;
                    }
                    catch (JsonException)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Invalid, path, code, "A Smithy lifecycle locator has an invalid quoted member.");
                        throw;
                    }
                }
                else
                {
                    ValidationContext.Require(position < locator.Length && IsNameStart(locator[position]), path, code,
                        "A Smithy lifecycle locator requires a structural member name or the current node.");
                    while (++position < locator.Length && (IsNameStart(locator[position]) || locator[position] is >= '0' and <= '9')) { }
                    member = locator[start..position];
                }
                var structure = ReadLifecycleLocatorShape(target!, path);
                JsonElement field = default;
                ValidationContext.Require(ReadSmithyKind(structure) == "structure" && structure.TryGetProperty("members", out var members) &&
                    members.ValueKind == JsonValueKind.Object && members.TryGetProperty(member, out field) &&
                    ReadSmithyTarget(field) is not null, path, code, "The Smithy lifecycle locator does not resolve through structure members.");
                target = ReadSmithyTarget(field);
                accessedMember = true;
                SkipSpace();
            }

            static bool IsNameStart(char c) => c is '_' or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');
        }

        private string UnwrapLifecycleList(string target, string path, List<string>? projection = null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var shape = ReadLifecycleLocatorShape(target, path);
                if (ReadSmithyKind(shape) != "list") { return target; }
                var next = shape.TryGetProperty("member", out var member) ? ReadSmithyTarget(member) : null;
                ValidationContext.Require(next is not null && seen.Add(target), path, "document.resource_association",
                    "A Smithy lifecycle locator requires an acyclic list chain with a member target.");
                projection?.Add(target);
                target = next;
            }
        }

        private JsonElement ReadLifecycleLocatorShape(string target, string path)
        {
            budget.Work(1L + target.Length, path);
            if (shapes.TryGetProperty(target, out var shape)) { return shape; }
            if (SmithyPreludeKind(target) is not null) { return default; }
            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "dependency.unresolved",
                "A shape required to evaluate the Smithy lifecycle locator is not supplied.");
            return default;
        }

        private static string? ReadSmithyTarget(JsonElement reference) =>
            reference.ValueKind == JsonValueKind.Object && reference.TryGetProperty("target", out var target) &&
            target.ValueKind == JsonValueKind.String ? target.GetString() : null;

        private void ValidateResourceIdentifier(string structureId, string memberName, JsonElement member, JsonElement value, string path)
        {
            const string code = "document.resource_identifier";
            ValidationContext.Require(value.ValueKind == JsonValueKind.String && value.GetString()!.Length != 0,
                path, code, "A Smithy resourceIdentifier must name an identifier.");
            var identifier = value.GetString()!;
            budget.Work(1L + identifier.Length + memberName.Length, path);
            var key = (structureId, identifier);
            ValidationContext.Require(_explicitResourceIdentifiers.TryAdd(key, memberName) ||
                _explicitResourceIdentifiers[key] == memberName, path, code,
                "Two Smithy structure members cannot explicitly bind the same Resource identifier.");
            var target = ReadSmithyTarget(member);
            var suppliedKind = target is not null && shapes.TryGetProperty(target, out var supplied) ? ReadSmithyKind(supplied) : null;
            ValidationContext.Require(target is not null && (suppliedKind ?? SmithyPreludeKind(target)) == "string",
                path, code, "A Smithy resourceIdentifier member must target a string shape.");
            _resourcesByOperationStructure ??= IndexBoundStructures(path);
            if (!_resourcesByOperationStructure.ContainsKey(structureId) && _associationStructures.Contains(structureId)) { return; }
            ValidationContext.Require(_resourcesByOperationStructure.TryGetValue(structureId, out var resources), path, code,
                "A Smithy resourceIdentifier requires a structure used by a resource-bound operation.");
            foreach (var resource in resources)
            {
                budget.Work(path: path);
                JsonElement boundIdentifier = default;
                ValidationContext.Require(resource.TryGetProperty("identifiers", out var ids) &&
                    ids.ValueKind == JsonValueKind.Object && ids.TryGetProperty(identifier, out boundIdentifier),
                    path, code, "The referenced identifier is not declared by the bound Smithy resource.");
                ValidationContext.Require(ReadSmithyTarget(boundIdentifier) == target, path, code,
                    "The Smithy resourceIdentifier member must target the same shape as the bound Resource identifier.");
            }
        }

        private bool IsOperationPropertyStructure(string structureId, string path, bool topLevelOnly = false)
        {
            if (_propertyExemptionStructures is not null)
            {
                return (topLevelOnly ? _operationTopLevelStructures! : _propertyExemptionStructures).Contains(structureId);
            }
            var targets = new HashSet<string>(StringComparer.Ordinal);
            var topLevel = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in shapes.EnumerateObject())
            {
                budget.Work(path: path);
                if (ReadSmithyKind(entry.Value) != "operation") { continue; }
                foreach (var side in new[] { "input", "output" })
                {
                    if (!entry.Value.TryGetProperty(side, out var reference) || ReadSmithyTarget(reference) is not { } target ||
                        !topLevel.Add(target) || !shapes.TryGetProperty(target, out var structure) ||
                        !structure.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    targets.Add(target);
                    foreach (var member in members.EnumerateObject())
                    {
                        budget.Work(path: path);
                        if (ReadCollectionElementStructure(member.Value) is { } elementId)
                        {
                            targets.Add(elementId);
                        }
                    }
                }
            }
            _propertyExemptionStructures = targets;
            _operationTopLevelStructures = topLevel;
            return (topLevelOnly ? topLevel : targets).Contains(structureId);
        }

        private string ReadResourcePropertyName(JsonElement value, string path)
        {
            const string code = "document.resource_property";
            JsonElement name = default;
            ValidationContext.Require(value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("name", out name) && name.ValueKind == JsonValueKind.String &&
                name.GetString()!.Length != 0, path, code, "A Smithy property trait requires a property name.");
            foreach (var field in value.EnumerateObject())
            {
                budget.Work(path: path);
                ValidationContext.Require(field.Name == "name", path, code, "A Smithy property trait has an unknown member.");
            }
            return name.GetString()!;
        }

        private void ValidateResourceProperty(string structureId, JsonElement member, JsonElement value, string path)
        {
            const string code = "document.resource_property";
            var property = ReadResourcePropertyName(value, path);
            var target = ReadSmithyTarget(member);
            budget.Work(1L + property.Length + (target?.Length ?? 0), path);
            _resourcesByOperationStructure ??= IndexBoundStructures(path);
            if (!_resourcesByOperationStructure.ContainsKey(structureId) &&
                (_inferredCollectionStructures.Contains(structureId) || _associationStructures.Contains(structureId))) { return; }
            ValidationContext.Require(_resourcesByOperationStructure.TryGetValue(structureId, out var resources), path, code,
                "A Smithy property trait requires a Resource-bound operation member or an explicit collection element member.");
            foreach (var resource in resources)
            {
                budget.Work(path: path);
                JsonElement bound = default;
                ValidationContext.Require(resource.TryGetProperty("properties", out var properties) &&
                    properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(property, out bound),
                    path, code, "The referenced property is not declared by the bound Smithy Resource.");
                ValidationContext.Require(target is not null && ReadSmithyTarget(bound) == target, path, code,
                    "A Smithy property member must target the same shape as the bound Resource property.");
            }
        }

        private Dictionary<string, List<JsonElement>> IndexBoundStructures(string path)
        {
            var index = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
            foreach (var entry in shapes.EnumerateObject())
            {
                budget.Work(path: path);
                var resource = entry.Value;
                if (ReadSmithyKind(resource) != "resource") { continue; }
                var structures = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in resource.EnumerateObject())
                {
                    budget.Work(path: path);
                    if (property.Name is "create" or "put" or "read" or "update" or "delete" or "list")
                    {
                        AddOperation(property.Value, property.Name is "list" or "create", property.Name == "list");
                    }
                    else if (property.Name is "operations" or "collectionOperations" && property.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var operation in property.Value.EnumerateArray())
                        {
                            AddOperation(operation, property.Name == "collectionOperations");
                        }
                    }
                }
                foreach (var bound in structures)
                {
                    budget.Work(path: path);
                    if (!index.TryGetValue(bound, out var values)) { index.Add(bound, values = []); }
                    values.Add(resource);
                }
                void AddOperation(JsonElement reference, bool collection, bool listLifecycle = false)
                {
                    budget.Work(path: path);
                    if (ReadSmithyTarget(reference) is not { } id || !shapes.TryGetProperty(id, out var operation) ||
                        ReadSmithyKind(operation) != "operation") { return; }
                    foreach (var side in new[] { "input", "output" })
                    {
                        if (operation.TryGetProperty(side, out var shapeReference) && ReadSmithyTarget(shapeReference) is { } bound)
                        {
                            budget.Work(1L + bound.Length, path);
                            structures.Add(bound);
                            if (!collection || !shapes.TryGetProperty(bound, out var wrapper) ||
                                !wrapper.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }
                            foreach (var member in members.EnumerateObject())
                            {
                                budget.Work(path: path);
                                if (TryTrait(member.Value, "smithy.api#nestedProperties", out _) &&
                                    ReadCollectionElementStructure(member.Value) is { } elementId)
                                {
                                    budget.Work(1L + elementId.Length, path);
                                    structures.Add(elementId);
                                }
                                if (listLifecycle && side == "output" && InferCollectionElementStructure(members, path, out _) is { } inferred)
                                {
                                    _inferredCollectionStructures.Add(inferred);
                                }
                            }
                        }
                    }
                }
            }
            return index;
        }

        private string? ReadCollectionElementStructure(JsonElement member) =>
            ReadSmithyTarget(member) is { } listId && shapes.TryGetProperty(listId, out var list) &&
            ReadSmithyKind(list) == "list" && list.TryGetProperty("member", out var item) &&
            ReadSmithyTarget(item) is { } elementId && shapes.TryGetProperty(elementId, out var element) &&
            ReadSmithyKind(element) == "structure" ? elementId : null;

        private string? InferCollectionElementStructure(JsonElement members, string path, out bool complete)
        {
            complete = true;
            string? found = null;
            foreach (var member in members.EnumerateObject())
            {
                budget.Work(path: path);
                if (TryTrait(member.Value, "smithy.api#nestedProperties", out _)) { return null; }
                var targetId = ReadSmithyTarget(member.Value);
                if (targetId is null ||
                    (!shapes.TryGetProperty(targetId, out var definition) && SmithyPreludeKind(targetId) is null) ||
                    (ReadSmithyKind(definition) == "list" &&
                     (!definition.TryGetProperty("member", out var item) || ReadSmithyTarget(item) is not { } itemId ||
                      !shapes.TryGetProperty(itemId, out _) && SmithyPreludeKind(itemId) is null)))
                {
                    complete = false;
                    continue;
                }
                if (ReadCollectionElementStructure(member.Value) is not { } target) { continue; }
                if (found is not null)
                {
                    complete = true;
                    return null;
                }
                found = target;
            }
            return complete ? found : null;
        }

        private static string? ReadSmithyKind(JsonElement shape) =>
            shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("type", out var kind) &&
            kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;

        private void ValidateDesignReferences(JsonElement shape, string kind, JsonElement value, string path)
        {
            const string code = "document.references";
            ValidationContext.Require(value.ValueKind == JsonValueKind.Array, path, code, "Smithy references must be an array.");
            foreach (var item in value.EnumerateArray())
            {
                budget.Work(path: path);
                ValidationContext.Require(item.ValueKind == JsonValueKind.Object, path, code, "A Smithy reference must be an object.");
                foreach (var property in item.EnumerateObject())
                {
                    budget.Work(path: path);
                    ValidationContext.Require(property.Name is "resource" or "service" or "ids" or "rel", path, code,
                        "A Smithy reference has an unknown member.");
                }
                ValidationContext.Require(item.TryGetProperty("resource", out var resource), path, code,
                    "A Smithy reference requires a resource shape ID.");
                var resourceShape = ReadTarget(resource, "resource");
                if (item.TryGetProperty("service", out var service)) { _ = ReadTarget(service, "service"); }
                if (item.TryGetProperty("rel", out var relation))
                {
                    ValidationContext.Require(relation.ValueKind == JsonValueKind.String, path, code, "A Smithy reference rel must be a string.");
                }
                var identifiers = resourceShape.ValueKind == JsonValueKind.Object &&
                    resourceShape.TryGetProperty("identifiers", out var declared) ? declared : default;
                var hasResource = resourceShape.ValueKind == JsonValueKind.Object;
                ValidationContext.Require(identifiers.ValueKind is JsonValueKind.Undefined or JsonValueKind.Object, path, code,
                    "The referenced Smithy resource identifiers must be a map.");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                if (identifiers.ValueKind == JsonValueKind.Object)
                {
                    foreach (var identifier in identifiers.EnumerateObject())
                    {
                        budget.Work(1L + identifier.Name.Length, path);
                        ids.Add(identifier.Name);
                    }
                }
                if (item.TryGetProperty("ids", out var mappings))
                {
                    ValidationContext.Require(kind == "structure" && mappings.ValueKind == JsonValueKind.Object, path, code,
                        "A Smithy reference ids map is allowed only on structures.");
                    var count = 0;
                    foreach (var mapping in mappings.EnumerateObject())
                    {
                        budget.Work(path: path);
                        ValidationContext.Require(mapping.Value.ValueKind == JsonValueKind.String &&
                            (!hasResource || ids.Contains(mapping.Name)),
                            path, code, "A Smithy reference mapping must name a resource identifier and a structure member.");
                        CheckMember(mapping.Value.GetString()!);
                        count++;
                    }
                    ValidationContext.Require(!hasResource || count == ids.Count, path, code, "A Smithy reference must map each resource identifier.");
                }
                else if (hasResource)
                {
                    if (kind == "string")
                    {
                        ValidationContext.Require(ids.Count == 1,
                            path, code, "A Smithy string reference requires a resource with one identifier.");
                    }
                    else
                    {
                        foreach (var identifier in ids) { CheckMember(identifier); }
                    }
                }
            }

            JsonElement ReadTarget(JsonElement target, string expectedKind)
            {
                ValidationContext.Require(target.ValueKind == JsonValueKind.String, path, code, "A Smithy reference requires an absolute shape ID.");
                var id = target.GetString()!;
                budget.Work(1L + id.Length, path);
                ValidationContext.Require(IsSmithyShapeId(id), path, code, "A Smithy reference requires an absolute shape ID.");
                if (!shapes.TryGetProperty(id, out var supplied))
                {
                    ValidationContext.Require(SmithyPreludeKind(id) is null, path, code, "The referenced Smithy shape has the wrong type.");
                    return default;
                }
                ValidationContext.Require(supplied.ValueKind == JsonValueKind.Object && supplied.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String && type.GetString() == expectedKind,
                    path, code, "The referenced Smithy shape has the wrong type.");
                return supplied;
            }

            void CheckMember(string name)
            {
                budget.Work(1L + name.Length, path);
                JsonElement member = default;
                ValidationContext.Require(shape.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Object &&
                    members.TryGetProperty(name, out member) && member.ValueKind == JsonValueKind.Object, path, code,
                    "A Smithy reference must map to a declared structure member.");
                var target = member.TryGetProperty("target", out var reference) && reference.ValueKind == JsonValueKind.String
                    ? reference.GetString()! : "";
                var memberKind = shapes.TryGetProperty(target, out var declaration) && declaration.ValueKind == JsonValueKind.Object &&
                    declaration.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    ? type.GetString() : SmithyPreludeKind(target);
                ValidationContext.Require(memberKind == "string", path, code, "A Smithy reference member must target a string shape.");
            }
        }

        internal void ValidateTraitNodes()
        {
            foreach (var (id, value, path, kind, shape, shapeId) in _traitNodes)
            {
                var definition = shapes.GetProperty(id);
                if (TryTrait(definition, "smithy.api#trait", out var marker) &&
                    marker.TryGetProperty("selector", out var selector))
                {
                    var text = selector.GetString()!;
                    budget.Work(text.Length, path);
                    var matches = MatchSmithySelector(text, kind, path, shape, shapeId);
                    if (matches is null)
                    {
                        ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.trait_selector",
                            "This custom Smithy trait requires unsupported selector evaluation.");
                    }
                    ValidationContext.Require(matches.Value, path, "document.trait_selector_target",
                        "A custom Smithy trait must be applied to a shape matching its selector.");
                }
                ValidateTraitNode(id, value, path, 0);
            }
        }

        private void ValidateTraitNode(string id, JsonElement value, string path, int depth,
            JsonElement memberShape = default)
        {
            budget.Work(path: path);
            if (depth > Capabilities.MaxReferenceDepth)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.reference_depth",
                    "The Smithy trait value dependency depth limit was exceeded.");
            }
            var supplied = shapes.TryGetProperty(id, out var shape);
            var kind = supplied ? shape.GetProperty("type").GetString() : SmithyPreludeKind(id);
            if (kind == "document") { return; }
            var compatible = kind switch
            {
                "string" or "enum" or "blob" => value.ValueKind == JsonValueKind.String,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "timestamp" or "bigInteger" or "bigDecimal" or "float" or "double" =>
                    value.ValueKind is JsonValueKind.String or JsonValueKind.Number,
                "byte" or "short" or "integer" or "long" or "intEnum" => value.ValueKind == JsonValueKind.Number,
                "list" => value.ValueKind == JsonValueKind.Array,
                "map" or "structure" or "union" => value.ValueKind == JsonValueKind.Object,
                _ => false
            };
            ValidationContext.Require(compatible, path, "document.trait_node",
                "The Smithy trait node value is incompatible with its declared shape.");
            if (kind == "blob")
            {
                var text = value.GetString()!;
                budget.Work(text.Length, path);
                ValidationContext.Require(Convert.TryFromBase64String(text, new byte[text.Length], out _),
                    path, "document.trait_node", "A Smithy blob trait value must contain valid base64.");
            }
            if (IsNumericKind(kind) || kind == "intEnum")
            {
                if (kind is "float" or "double" && value.ValueKind == JsonValueKind.String)
                {
                    ValidationContext.Require(value.GetString() is "NaN" or "Infinity" or "-Infinity",
                        path, "document.trait_node", "A floating-point trait string must be NaN, Infinity or -Infinity.");
                }
                else
                {
                    var number = kind is "bigInteger" or "bigDecimal"
                        ? ReadSmithyNumber(value, path, "smithy.numeric_string_trait")
                        : JsonNumber.Read(value, budget, path);
                    ValidationContext.Require((kind is not ("byte" or "short" or "integer" or "long" or "bigInteger" or "intEnum") ||
                        number.IsInteger) && FitsNumericRange(kind!, number),
                        path, "document.trait_node", "A numeric Smithy trait value must fit its declared type.");
                    if (kind is "float" or "double")
                    {
                        ValidationContext.Require(kind == "float"
                            ? value.TryGetSingle(out var single) && float.IsFinite(single)
                            : value.TryGetDouble(out var real) && double.IsFinite(real),
                            path, "document.trait_node", "A floating-point Smithy trait value must fit its declared type.");
                    }
                }
            }
            if (kind == "timestamp")
            {
                if (value.ValueKind == JsonValueKind.String) { ValidateTimestampString(value.GetString()!, path); }
                else { ValidateTimestampNumber(value, path, "document.trait_timestamp"); }
            }
            ValidateTraitNodeConstraints(kind!, shape, memberShape, value, path);
            if (kind == "list")
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    var itemPath = path + "/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    budget.Work(path: itemPath);
                    if (item.ValueKind == JsonValueKind.Null && TryTrait(shape, "smithy.api#sparse", out _)) { continue; }
                    var listMember = shape.GetProperty("member");
                    ValidateTraitNode(listMember.GetProperty("target").GetString()!, item, itemPath, depth + 1, listMember);
                }
                if (TryTrait(shape, "smithy.api#uniqueItems", out _))
                {
                    var target = shape.GetProperty("member").GetProperty("target").GetString()!;
                    var items = value.EnumerateArray().ToArray();
                    budget.Work(items.Length, path);
                    for (var current = 1; current < items.Length; current++)
                    {
                        var itemPath = path + "/" + current.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        for (var previous = 0; previous < current; previous++)
                        {
                            ValidationContext.Require(!TraitNodeEquals(target, items[previous], items[current], itemPath, depth + 1),
                                itemPath, "document.trait_unique_items",
                                "A Smithy uniqueItems trait list must not contain equal values.");
                        }
                    }
                }
            }
            if (kind == "map")
            {
                foreach (var item in value.EnumerateObject())
                {
                    var itemPath = path + "/" + Escape(item.Name);
                    budget.Work(item.Name.Length, itemPath);
                    var keyMember = shape.GetProperty("key");
                    using var keyDocument = JsonDocument.Parse("\"" + JsonEncodedText.Encode(item.Name).ToString() + "\"");
                    ValidateTraitNode(keyMember.GetProperty("target").GetString()!,
                        keyDocument.RootElement, itemPath, depth + 1, keyMember);
                    if (item.Value.ValueKind == JsonValueKind.Null && TryTrait(shape, "smithy.api#sparse", out _)) { continue; }
                    var valueMember = shape.GetProperty("value");
                    ValidateTraitNode(valueMember.GetProperty("target").GetString()!, item.Value, itemPath, depth + 1, valueMember);
                }
            }
            if (kind is "structure" or "union")
            {
                var hasMembers = supplied && shape.TryGetProperty("members", out _);
                var members = hasMembers ? shape.GetProperty("members") : default;
                ValidationContext.Require(kind != "union" || value.EnumerateObject().Count() == 1,
                    path, "document.trait_node", "A Smithy union trait value must select exactly one member.");
                foreach (var item in value.EnumerateObject())
                {
                    var itemPath = path + "/" + Escape(item.Name);
                    budget.Work(path: itemPath);
                    ValidationContext.Require(hasMembers && members.TryGetProperty(item.Name, out _),
                        itemPath, "document.trait_node", "A Smithy trait value contains an undeclared structure or union member.");
                    var structureMember = members.GetProperty(item.Name);
                    ValidateTraitNode(structureMember.GetProperty("target").GetString()!,
                        item.Value, itemPath, depth + 1, structureMember);
                }
                if (kind == "structure" && hasMembers)
                {
                    foreach (var member in members.EnumerateObject())
                    {
                        budget.Work(path: path);
                        ValidationContext.Require(!TryTrait(member.Value, "smithy.api#required", out _) ||
                            value.TryGetProperty(member.Name, out _), path + "/" + Escape(member.Name),
                            "document.trait_node", "A Smithy trait value must supply every required structure member.");
                    }
                }
            }
        }

        private bool TraitNodeEquals(string id, JsonElement left, JsonElement right, string path, int depth)
        {
            budget.Work(path: path);
            if (depth > Capabilities.MaxReferenceDepth)
            {
                ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.reference_depth",
                    "The Smithy trait value comparison depth limit was exceeded.");
            }
            if (left.ValueKind == JsonValueKind.Null || right.ValueKind == JsonValueKind.Null)
            {
                return left.ValueKind == right.ValueKind;
            }
            var supplied = shapes.TryGetProperty(id, out var shape);
            var kind = supplied ? shape.GetProperty("type").GetString() : SmithyPreludeKind(id);
            if (kind is "string" or "enum")
            {
                var a = left.GetString()!;
                var b = right.GetString()!;
                budget.Work((long)a.Length + b.Length, path);
                return string.Equals(a, b, StringComparison.Ordinal);
            }
            if (kind == "boolean") { return left.ValueKind == right.ValueKind; }
            if (kind == "blob")
            {
                var a = left.GetString()!;
                var b = right.GetString()!;
                budget.Work((long)a.Length + b.Length, path);
                return Convert.FromBase64String(a).AsSpan().SequenceEqual(Convert.FromBase64String(b));
            }
            if (IsNumericKind(kind) || kind == "intEnum")
            {
                var a = kind is "bigInteger" or "bigDecimal"
                    ? ReadSmithyNumber(left, path, "smithy.numeric_string_trait") : JsonNumber.Read(left, budget, path);
                var b = kind is "bigInteger" or "bigDecimal"
                    ? ReadSmithyNumber(right, path, "smithy.numeric_string_trait") : JsonNumber.Read(right, budget, path);
                return a.CompareTo(b) == 0;
            }
            if (kind == "timestamp")
            {
                return TraitTimestampTicks(left, path) == TraitTimestampTicks(right, path);
            }
            if (kind == "list")
            {
                if (left.GetArrayLength() != right.GetArrayLength()) { return false; }
                var target = shape.GetProperty("member").GetProperty("target").GetString()!;
                var otherItems = right.EnumerateArray();
                foreach (var item in left.EnumerateArray())
                {
                    otherItems.MoveNext();
                    if (!TraitNodeEquals(target, item, otherItems.Current, path, depth + 1)) { return false; }
                }
                return true;
            }
            var other = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var item in right.EnumerateObject())
            {
                budget.Work(item.Name.Length + 1L, path);
                other.Add(item.Name, item.Value);
            }
            var count = 0;
            foreach (var item in left.EnumerateObject())
            {
                budget.Work(item.Name.Length + 1L, path);
                count++;
                if (!other.TryGetValue(item.Name, out var value)) { return false; }
                var target = kind == "map" ? shape.GetProperty("value").GetProperty("target").GetString()!
                    : shape.GetProperty("members").GetProperty(item.Name).GetProperty("target").GetString()!;
                if (!TraitNodeEquals(target, item.Value, value, path, depth + 1)) { return false; }
            }
            return count == other.Count;
        }

        private long TraitTimestampTicks(JsonElement value, string path)
        {
            if (value.ValueKind == JsonValueKind.Number)
            {
                var number = JsonNumber.Read(value, budget, path);
                if (number.IsZero) { return DateTime.UnixEpoch.Ticks; }
                var ticks = System.Numerics.BigInteger.Parse(number.Digits,
                    System.Globalization.CultureInfo.InvariantCulture) *
                    System.Numerics.BigInteger.Pow(10, (int)number.Exponent + 7);
                return DateTime.UnixEpoch.Ticks + (long)(number.Negative ? -ticks : ticks);
            }
            var text = value.GetString()!;
            budget.Work(text.Length, path);
            var date = new DateTime(Part(0, 4), Part(5, 2), Part(8, 2),
                Part(11, 2), Part(14, 2), Part(17, 2), DateTimeKind.Utc);
            var fractionLength = Math.Min(3, text.Length - 21);
            var milliseconds = fractionLength <= 0 ? 0
                : Part(20, fractionLength) * (fractionLength == 1 ? 100 : fractionLength == 2 ? 10 : 1);
            return date.Ticks + milliseconds * TimeSpan.TicksPerMillisecond;

            int Part(int start, int count) => int.Parse(text.AsSpan(start, count),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        }

        private void ValidateTraitNodeConstraints(string kind, JsonElement shape, JsonElement member,
            JsonElement value, string path)
        {
            if (TryTrait(member, "smithy.api#length", out var length) ||
                TryTrait(shape, "smithy.api#length", out length))
            {
                var count = 0;
                if (kind is "string" or "enum")
                {
                    var text = value.GetString()!;
                    budget.Work(text.Length, path);
                    foreach (var rune in text.EnumerateRunes()) { count++; }
                }
                else if (kind == "blob")
                {
                    var text = value.GetString()!;
                    budget.Work(text.Length, path);
                    ValidationContext.Require(Convert.TryFromBase64String(text, new byte[text.Length], out count),
                        path, "document.trait_node", "A Smithy blob trait value must contain valid base64.");
                }
                else if (kind == "list") { count = value.GetArrayLength(); }
                else
                {
                    foreach (var item in value.EnumerateObject()) { budget.Work(path: path); count++; }
                }
                var size = new JsonNumber(false, count.ToString(System.Globalization.CultureInfo.InvariantCulture), 0);
                ValidationContext.Require(
                    (!length.TryGetProperty("min", out var min) || size.CompareTo(JsonNumber.Read(min, budget, path)) >= 0) &&
                    (!length.TryGetProperty("max", out var max) || size.CompareTo(JsonNumber.Read(max, budget, path)) <= 0),
                    path, "document.trait_length", "A Smithy trait value must satisfy its effective length constraint.");
            }
            if (TryTrait(member, "smithy.api#range", out var range) ||
                TryTrait(shape, "smithy.api#range", out range))
            {
                if (value.ValueKind == JsonValueKind.String && kind is "float" or "double")
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.special_range_trait",
                        "Range checks on special floating-point trait values are not supported.");
                }
                var number = kind is "bigInteger" or "bigDecimal"
                    ? ReadSmithyNumber(value, path, "smithy.numeric_string_trait")
                    : JsonNumber.Read(value, budget, path);
                ValidationContext.Require(
                    (!range.TryGetProperty("min", out var min) ||
                        number.CompareTo(ReadSmithyNumber(min, path, "smithy.numeric_string_range")) >= 0) &&
                    (!range.TryGetProperty("max", out var max) ||
                        number.CompareTo(ReadSmithyNumber(max, path, "smithy.numeric_string_range")) <= 0),
                    path, "document.trait_range", "A Smithy trait value must satisfy its effective range constraint.");
            }
            if (TryTrait(member, "smithy.api#pattern", out _) || TryTrait(shape, "smithy.api#pattern", out _))
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.pattern_trait",
                    "Pattern matching on Smithy trait values is not supported.");
            }
            if (kind == "string" && TryTrait(shape, "smithy.api#enum", out var legacyEnum))
            {
                ValidationContext.Require(MatchesLegacyEnum(value.GetString()!, legacyEnum, path),
                    path, "document.trait_enum", "A Smithy string trait value must match a declared enum trait value.");
            }
            if (TryTrait(member, "smithy.api#idRef", out var reference) ||
                TryTrait(shape, "smithy.api#idRef", out reference))
            {
                ValidateTraitNodeReference(value.GetString()!, reference, path);
            }
        }

        private void ValidateTraitNodeReference(string value, JsonElement reference, string path)
        {
            budget.Work(value.Length, path);
            var separator = value.IndexOf('$');
            var rootId = separator < 0 ? value : value[..separator];
            var member = separator < 0 ? null : value[(separator + 1)..];
            ValidationContext.Require((member is null || IsSmithyShapeId("example#" + member)) &&
                (IsSmithyShapeId(rootId) || IsSmithyShapeId("example#" + rootId)),
                path, "document.trait_id_ref", "A Smithy idRef trait value must contain a valid shape ID.");
            if (!rootId.Contains('#', StringComparison.Ordinal))
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.relative_id_ref",
                    "Relative Smithy idRef trait values require model assembly and are not supported.");
            }
            var found = shapes.TryGetProperty(rootId, out var target);
            var implicitKind = found ? null : SmithyPreludeKind(rootId);
            if (member is not null)
            {
                found = found && (target.GetProperty("type").GetString() switch
                {
                    "structure" or "union" or "enum" or "intEnum" =>
                        target.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Object &&
                        members.TryGetProperty(member, out _),
                    "list" => member == "member" && target.TryGetProperty(member, out _),
                    "map" => member is "key" or "value" && target.TryGetProperty(member, out _),
                    _ => false
                });
            }
            else { found |= implicitKind is not null; }
            var required = reference.TryGetProperty("failWhenMissing", out var missing) && missing.GetBoolean();
            var selectorText = reference.TryGetProperty("selector", out var selector) ? selector.GetString()! : "*";
            budget.Work(selectorText.Length, path);
            selectorText = selectorText.Trim(' ', '\t', '\r', '\n');
            var wildcard = selectorText == "*";
            if (!found && implicitKind is null && rootId.StartsWith("smithy.api#", StringComparison.Ordinal) &&
                !shapes.TryGetProperty(rootId, out _) && (required || !wildcard))
            {
                ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.prelude_id_ref",
                    "Existence checks for this implicit Smithy prelude reference are not supported.");
            }
            ValidationContext.Require(found || !required, path, "document.trait_id_ref_missing",
                reference.TryGetProperty("errorMessage", out var missingMessage) ? missingMessage.GetString()! :
                    "A required Smithy idRef trait target is absent from the assembled model.");
            if (found && !wildcard)
            {
                var kind = member is not null ? "member" : implicitKind ?? target.GetProperty("type").GetString()!;
                var selectedShape = target;
                if (member is not null)
                {
                    selectedShape = target.GetProperty("type").GetString() is "list" or "map"
                        ? target.GetProperty(member) : target.GetProperty("members").GetProperty(member);
                }
                var matches = MatchSmithySelector(selectorText, kind, path, selectedShape, value);
                if (matches is null)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Unsupported, path, "smithy.id_ref_selector",
                        "This Smithy idRef selector requires unsupported selector evaluation.");
                }
                ValidationContext.Require(matches.Value, path, "document.trait_id_ref_selector",
                    reference.TryGetProperty("errorMessage", out var selectorMessage) ? selectorMessage.GetString()! :
                        "The Smithy idRef target must match its type selector.");
            }
        }

        private enum SmithyAttributeKind { Node, Traits, Identity, Text, Length, Service }

        private readonly record struct SmithyAttribute(
            SmithyAttributeKind Kind, JsonElement Node = default, string? Text = null, int Length = 0);

        private bool? MatchSmithySelector(string text, string kind, string path, JsonElement shape, string shapeId)
        {
            var position = 0;
            var result = Sequence(0);
            return position == text.Length ? result : null;

            bool? Sequence(int depth, bool evaluate = true)
            {
                if (depth > Capabilities.MaxReferenceDepth)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.reference_depth",
                        "The Smithy selector nesting limit was exceeded.");
                }
                var matched = true;
                var count = 0;
                SkipWhitespace();
                while (position < text.Length && text[position] is not (',' or ')'))
                {
                    budget.Work(path: path);
                    bool? current;
                    if (text[position] == '*')
                    {
                        position++;
                        current = true;
                    }
                    else if (text[position] == '[')
                    {
                        position++;
                        SkipWhitespace();
                        var scoped = position < text.Length && text[position] == '@';
                        List<SmithyAttribute>? contexts = null;
                        if (scoped)
                        {
                            position++;
                            SkipWhitespace();
                            if (position < text.Length && text[position] != ':')
                            {
                                if (!AttributePath(out var scopeAttribute, out var scopeProperties)) { return null; }
                                contexts = evaluate ? AttributeValues(scopeAttribute, scopeProperties) : [];
                                if (contexts is null) { return null; }
                            }
                            if (position == text.Length || text[position++] != ':') { return null; }
                            SkipWhitespace();
                        }
                        var assertionStart = position;
                        var scopeIndex = 0;
                        var scopeMatch = false;
                        do
                        {
                            position = assertionStart;
                            var evaluateAssertion = evaluate && (contexts is null || contexts.Count > 0);
                            var context = contexts is { Count: > 0 } ? contexts[scopeIndex] : (SmithyAttribute?)null;
                            var assertionsMatch = true;
                            bool moreAssertions;
                            do
                            {
                                budget.Work(path: path);
                                string? literal = null;
                                if (scoped && position < text.Length && text[position] != '@')
                                {
                                    var numericLiteral = char.IsAsciiDigit(text[position]) || text[position] == '-';
                                    literal = numericLiteral ? NumericOperand() : AttributeName();
                                    if (literal is null) { return null; }
                                    SkipWhitespace();
                                    if (numericLiteral && (position == text.Length ||
                                        text[position] is not ('>' or '<') &&
                                        (text[position] is not ('=' or '!' or '^' or '$' or '*') ||
                                            CanonicalSelectorInteger(literal) is null)))
                                    {
                                        return null;
                                    }
                                }
                                else if (scoped)
                                {
                                    if (position == text.Length || text[position++] != '@') { return null; }
                                    SkipWhitespace();
                                    if (position == text.Length || text[position++] != '{') { return null; }
                                    SkipWhitespace();
                                }
                                var attribute = "literal";
                                List<(string Name, bool Function)>? properties = null;
                                if (literal is null && !AttributePath(out attribute, out properties, contexts is not null)) { return null; }
                                if (scoped && literal is null)
                                {
                                    if (position == text.Length || text[position++] != '}') { return null; }
                                    SkipWhitespace();
                                }
                                var numericComparator = '\0';
                                var inclusive = false;
                                List<JsonNumber?>? numericOperands = null;
                                List<(bool Projection, List<string> Values)>? subsetOperands = null;
                                var properSubset = false;
                                var stringComparator = '\0';
                                List<string>? stringOperands = null;
                                if (position < text.Length && text[position] == '{')
                                {
                                    position++;
                                    if (position == text.Length || text[position++] != '<') { return null; }
                                    properSubset = position < text.Length && text[position] == '<';
                                    if (properSubset) { position++; }
                                    if (position == text.Length || text[position++] != '}') { return null; }
                                    subsetOperands = [];
                                    while (true)
                                    {
                                        SkipWhitespace();
                                        var projection = false;
                                        List<string> texts = [];
                                        if (scoped && position < text.Length && text[position] == '@')
                                        {
                                            var operands = ProjectionContextValues(evaluateAssertion, context,
                                                contexts is not null, out projection);
                                            if (operands is null) { return null; }
                                            foreach (var operand in operands)
                                            {
                                                budget.Work(path: path);
                                                var value = AttributeText(operand);
                                                if (value is null) { return null; }
                                                texts.Add(value);
                                            }
                                        }
                                        else
                                        {
                                            if (position == text.Length || char.IsAsciiDigit(text[position]) || text[position] == '-')
                                            {
                                                return null;
                                            }
                                            var operand = AttributeName();
                                            if (operand is null) { return null; }
                                            texts.Add(operand);
                                        }
                                        subsetOperands.Add((projection, texts));
                                        SkipWhitespace();
                                        if (position == text.Length || text[position] != ',') { break; }
                                        position++;
                                    }
                                }
                                else if (position < text.Length && text[position] is '>' or '<')
                                {
                                    numericComparator = text[position++];
                                    inclusive = position < text.Length && text[position] == '=';
                                    if (inclusive) { position++; }
                                    numericOperands = [];
                                    while (true)
                                    {
                                        SkipWhitespace();
                                        if (scoped && position < text.Length && text[position] == '@')
                                        {
                                            var operands = ContextValues(evaluateAssertion, context, contexts is not null);
                                            if (operands is null) { return null; }
                                            foreach (var operand in operands)
                                            {
                                                budget.Work(path: path);
                                                numericOperands.Add(AttributeNumber(operand));
                                            }
                                        }
                                        else
                                        {
                                            var operand = NumericOperand();
                                            if (operand is null) { return null; }
                                            numericOperands.Add(evaluateAssertion ? SelectorNumber(operand) : null);
                                        }
                                        SkipWhitespace();
                                        if (position == text.Length || text[position] != ',') { break; }
                                        position++;
                                    }
                                }
                                else if (position < text.Length && text[position] is '=' or '!' or '^' or '$' or '*' or '?')
                                {
                                    stringComparator = text[position++];
                                    if (stringComparator != '=' &&
                                        (position == text.Length || text[position++] != '=')) { return null; }
                                    stringOperands = [];
                                    while (true)
                                    {
                                        SkipWhitespace();
                                        if (scoped && position < text.Length && text[position] == '@')
                                        {
                                            var operands = ContextValues(evaluateAssertion, context, contexts is not null);
                                            if (operands is null) { return null; }
                                            foreach (var operand in operands)
                                            {
                                                budget.Work(path: path);
                                                var value = AttributeText(operand, allowInteger: stringComparator != '?');
                                                if (value is null) { return null; }
                                                stringOperands.Add(value);
                                            }
                                        }
                                        else
                                        {
                                            if (position == text.Length) { return null; }
                                            var operand = char.IsAsciiDigit(text[position]) || text[position] == '-'
                                                ? stringComparator != '?' && NumericOperand() is { } number
                                                    ? CanonicalSelectorInteger(number) : null
                                                : AttributeName();
                                            if (operand is null) { return null; }
                                            stringOperands.Add(operand);
                                        }
                                        SkipWhitespace();
                                        if (position == text.Length || text[position] != ',') { break; }
                                        position++;
                                    }
                                }
                                else if (scoped) { return null; }
                                var ignoreCase = (stringOperands is not null || subsetOperands is not null || numericOperands is not null) &&
                                    position < text.Length && text[position] == 'i';
                                if (ignoreCase)
                                {
                                    position++;
                                    SkipWhitespace();
                                    foreach (var operand in stringOperands ?? [])
                                    {
                                        if (evaluateAssertion && !AsciiText(operand)) { return null; }
                                    }
                                    foreach (var operand in subsetOperands ?? [])
                                    {
                                        foreach (var value in operand.Values)
                                        {
                                            if (evaluateAssertion && !AsciiText(value)) { return null; }
                                        }
                                    }
                                }
                                moreAssertions = scoped && position + 1 < text.Length &&
                                    text[position] == '&' && text[position + 1] == '&';
                                if (moreAssertions)
                                {
                                    position += 2;
                                    SkipWhitespace();
                                }
                                else if (position == text.Length || text[position++] != ']') { return null; }
                                if (!evaluateAssertion)
                                {
                                    assertionsMatch = false;
                                    continue;
                                }
                                var leftProjection = false;
                                var values = literal is not null
                                    ? [new SmithyAttribute(SmithyAttributeKind.Text, Text: literal)]
                                    : ProjectionAttributeValues(attribute, properties, out leftProjection, context);
                                if (values is null) { return null; }
                                current = false;
                                if (subsetOperands is not null)
                                {
                                    List<string> leftValues = [];
                                    foreach (var selected in values)
                                    {
                                        budget.Work(path: path);
                                        var value = AttributeText(selected);
                                        if (value is null || ignoreCase && !AsciiText(value)) { return null; }
                                        leftValues.Add(value);
                                    }
                                    foreach (var operand in subsetOperands)
                                    {
                                        budget.Work(path: path);
                                        if (!leftProjection || !operand.Projection) { continue; }
                                        var subset = ContainsEvery(leftValues, operand.Values, ignoreCase);
                                        var same = !properSubset || ContainsEvery(operand.Values, leftValues, ignoreCase);
                                        current |= subset && (!properSubset || !same);
                                    }
                                }
                                else if (stringOperands is not null && stringComparator == '?')
                                {
                                    var expected = values.Count > 0 ? "true" : "false";
                                    foreach (var operand in stringOperands)
                                    {
                                        budget.Work(expected.Length + operand.Length + 1L, path);
                                        current |= expected.Equals(operand,
                                            ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                                    }
                                }
                                else if (stringOperands is not null)
                                {
                                    foreach (var selected in values)
                                    {
                                        budget.Work(path: path);
                                        var value = AttributeText(selected, allowInteger: true);
                                        if (value is null) { return null; }
                                        if (ignoreCase && !AsciiText(value)) { return null; }
                                        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                                        foreach (var operand in stringOperands)
                                        {
                                            budget.Work(value.Length + operand.Length + 1L, path);
                                            current |= stringComparator switch
                                            {
                                                '=' => value.Equals(operand, comparison),
                                                '!' => !value.Equals(operand, comparison),
                                                '^' => value.StartsWith(operand, comparison),
                                                '$' => value.EndsWith(operand, comparison),
                                                _ => value.Contains(operand, comparison)
                                            };
                                        }
                                    }
                                }
                                else if (numericOperands is null)
                                {
                                    current = values.Count > 0;
                                }
                                else
                                {
                                    foreach (var selected in values)
                                    {
                                        budget.Work(path: path);
                                        var number = AttributeNumber(selected);
                                        if (number is not { } left) { continue; }
                                        foreach (var operand in numericOperands)
                                        {
                                            budget.Work(path: path);
                                            if (operand is not { } right) { continue; }
                                            budget.Work(left.Digits.Length + right.Digits.Length, path);
                                            var comparison = left.CompareTo(right);
                                            current |= (inclusive && comparison == 0) ||
                                                (numericComparator == '>' ? comparison > 0 : comparison < 0);
                                        }
                                    }
                                }
                                assertionsMatch &= current.Value;
                            }
                            while (moreAssertions);
                            scopeMatch |= assertionsMatch;
                            scopeIndex++;
                        }
                        while (contexts is not null && scopeIndex < contexts.Count);
                        current = scopeMatch;
                    }
                    else if (text[position] == ':')
                    {
                        position++;
                        SkipWhitespace();
                        var function = Identifier();
                        SkipWhitespace();
                        var known = function is "test" or "not" or "is" or "in";
                        if (!IsSmithyShapeId("example#" + function) ||
                            function is "root" or "recursive" or "topdown" or "each" ||
                            position == text.Length || text[position++] != '(')
                        {
                            return null;
                        }
                        var any = false;
                        while (true)
                        {
                            var argument = Sequence(depth + 1, evaluate && known);
                            if (argument is null) { return null; }
                            any |= argument.Value;
                            if (position == text.Length) { return null; }
                            var delimiter = text[position++];
                            if (delimiter == ')') { break; }
                            if (delimiter != ',' || function is "not" or "in") { return null; }
                        }
                        current = evaluate && known && (function == "not" ? !any : any);
                    }
                    else
                    {
                        var token = Identifier();
                        current = token.Length == 0 ? null : MatchSmithyTypeSelector(token, kind);
                    }
                    if (current is null) { return null; }
                    matched &= current.Value;
                    count++;
                    SkipWhitespace();
                }
                return count == 0 ? null : matched;
            }

            bool AttributePath(out string attribute, out List<(string Name, bool Function)>? properties, bool relative = false)
            {
                attribute = relative ? "context" : Identifier();
                properties = null;
                if (!relative && attribute is not ("trait" or "id" or "service")) { return false; }
                SkipWhitespace();
                var projection = false;
                var first = relative;
                while (first || position < text.Length && text[position] == '|')
                {
                    if (!first) { position++; }
                    first = false;
                    SkipWhitespace();
                    var function = position < text.Length && text[position] == '(';
                    string? property;
                    if (function)
                    {
                        position++;
                        SkipWhitespace();
                        property = Identifier();
                        SkipWhitespace();
                        if (property is not ("length" or "keys" or "values" or "first") ||
                            position == text.Length || text[position++] != ')') { return false; }
                        if (property == "first")
                        {
                            if (!projection) { return false; }
                            projection = false;
                        }
                        else if (property is "keys" or "values") { projection = true; }
                    }
                    else
                    {
                        property = position < text.Length && (char.IsAsciiDigit(text[position]) || text[position] == '-')
                            ? NumericOperand() : AttributeName();
                    }
                    if (property is null) { return false; }
                    if (attribute == "trait" && properties is null && !function &&
                        !IsSmithyShapeId(property.Contains('#', StringComparison.Ordinal)
                            ? property : "smithy.api#" + property)) { return false; }
                    if (attribute is "id" or "service" && function && property != "length") { return false; }
                    (properties ??= []).Add((property, function));
                    SkipWhitespace();
                }
                return true;
            }

            bool ContainsEvery(List<string> source, List<string> target, bool ignoreCase)
            {
                var all = true;
                foreach (var value in source)
                {
                    budget.Work(path: path);
                    var found = false;
                    foreach (var candidate in target)
                    {
                        budget.Work(value.Length + candidate.Length + 1L, path);
                        found |= value.Equals(candidate, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                    }
                    all &= found;
                }
                return all;
            }

            List<SmithyAttribute>? ContextValues(bool evaluate, SmithyAttribute? context, bool relative) =>
                ProjectionContextValues(evaluate, context, relative, out _);

            List<SmithyAttribute>? ProjectionContextValues(bool evaluate, SmithyAttribute? context, bool relative,
                out bool projection)
            {
                projection = false;
                position++;
                SkipWhitespace();
                if (position == text.Length || text[position++] != '{') { return null; }
                SkipWhitespace();
                if (!AttributePath(out var attribute, out var properties, relative)) { return null; }
                if (position == text.Length || text[position++] != '}') { return null; }
                SkipWhitespace();
                return evaluate ? ProjectionAttributeValues(attribute, properties, out projection, context) : [];
            }

            List<SmithyAttribute>? AttributeValues(string attribute, List<(string Name, bool Function)>? properties,
                SmithyAttribute? context = null) => ProjectionAttributeValues(attribute, properties, out _, context);

            List<SmithyAttribute>? ProjectionAttributeValues(string attribute, List<(string Name, bool Function)>? properties,
                out bool projection, SmithyAttribute? context = null)
            {
                projection = false;
                List<SmithyAttribute> values = [];
                if (context is { } scopedValue) { values.Add(scopedValue); }
                else if (attribute == "trait")
                {
                    if (shape.ValueKind != JsonValueKind.Object) { return null; }
                    if (shape.TryGetProperty("traits", out var traits))
                    {
                        ValidationContext.Require(traits.ValueKind == JsonValueKind.Object,
                            path, "document.traits", "Smithy traits must be an object.");
                        values.Add(new(SmithyAttributeKind.Traits, traits));
                    }
                    else { values.Add(new(SmithyAttributeKind.Traits)); }
                }
                else if (attribute == "id") { values.Add(new(SmithyAttributeKind.Identity, Text: shapeId)); }
                else if (kind == "service") { values.Add(new(SmithyAttributeKind.Service, shape, shapeId)); }
                if (properties is null) { return values; }
                foreach (var property in properties)
                {
                    if (property.Function && property.Name == "first")
                    {
                        projection = false;
                        budget.Work(values.Count, path);
                        if (values.Count > 1) { values.RemoveRange(1, values.Count - 1); }
                        continue;
                    }
                    var next = new List<SmithyAttribute>();
                    foreach (var value in values)
                    {
                        budget.Work(path: path);
                        if (property.Function && property.Name is "keys" or "values" &&
                            (value.Kind == SmithyAttributeKind.Traits ||
                             value.Kind == SmithyAttributeKind.Node &&
                             (value.Node.ValueKind == JsonValueKind.Object ||
                              property.Name == "values" && value.Node.ValueKind == JsonValueKind.Array)))
                        {
                            projection = true;
                        }
                        if (!SelectProperty(value, property.Name, property.Function, next)) { return null; }
                    }
                    values = next;
                }
                return values;
            }

            string? AttributeText(SmithyAttribute value, bool allowInteger = false) => value.Kind switch
            {
                SmithyAttributeKind.Identity or SmithyAttributeKind.Text or SmithyAttributeKind.Service => value.Text!,
                SmithyAttributeKind.Length => value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => value.Node.ValueKind switch
                {
                    JsonValueKind.Number when allowInteger => CanonicalSelectorInteger(value.Node.GetRawText()),
                    JsonValueKind.Number => null,
                    JsonValueKind.String => value.Node.GetString()!,
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => ""
                }
            };

            string? CanonicalSelectorInteger(string value)
            {
                budget.Work(value.Length, path);
                var digits = value.AsSpan(value.StartsWith('-') ? 1 : 0);
                if (digits.IsEmpty || digits[0] == '0' && value != "0") { return null; }
                foreach (var digit in digits)
                {
                    if (!char.IsAsciiDigit(digit)) { return null; }
                }
                if (value.Length > 256)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.number",
                        "Numeric selector values are limited to 256 source characters.");
                }
                return value;
            }

            JsonNumber? AttributeNumber(SmithyAttribute value) => value.Kind switch
            {
                SmithyAttributeKind.Length => new JsonNumber(false,
                    value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), 0),
                SmithyAttributeKind.Identity or SmithyAttributeKind.Text or SmithyAttributeKind.Service =>
                    SelectorNumber(value.Text!),
                SmithyAttributeKind.Node => value.Node.ValueKind switch
                {
                    JsonValueKind.Number => JsonNumber.Read(value.Node, budget, path),
                    JsonValueKind.String => SelectorNumber(value.Node.GetString()!),
                    _ => (JsonNumber?)null
                },
                _ => null
            };

            bool SelectProperty(SmithyAttribute value, string name, bool function, List<SmithyAttribute> result)
            {
                if (value.Kind == SmithyAttributeKind.Service)
                {
                    if (!function && name == "id") { result.Add(new(SmithyAttributeKind.Identity, Text: value.Text)); }
                    else if (!function && name == "version" && value.Node.TryGetProperty("version", out var version))
                    {
                        ValidationContext.Require(version.ValueKind == JsonValueKind.String,
                            path, "document.service_version", "A Smithy service version must be a string.");
                        result.Add(new(SmithyAttributeKind.Text, Text: version.GetString()!));
                    }
                    return true;
                }
                if (value.Kind == SmithyAttributeKind.Identity)
                {
                    var identity = value.Text!;
                    budget.Work(identity.Length, path);
                    if (function && name == "length") { result.Add(new(SmithyAttributeKind.Length, Length: identity.Length)); }
                    else if (!function)
                    {
                        var namespaceEnd = identity.IndexOf('#');
                        var memberStart = identity.IndexOf('$');
                        var part = name switch
                        {
                            "namespace" => identity[..namespaceEnd],
                            "name" => identity[(namespaceEnd + 1)..(memberStart < 0 ? identity.Length : memberStart)],
                            "member" => memberStart < 0 ? null : identity[(memberStart + 1)..],
                            _ => null
                        };
                        if (part is not null) { result.Add(new(SmithyAttributeKind.Text, Text: part)); }
                    }
                    return true;
                }
                if (value.Kind == SmithyAttributeKind.Text)
                {
                    if (function && name == "length")
                    {
                        result.Add(new(SmithyAttributeKind.Length, Length: CharacterLength(value.Text!)));
                    }
                    return true;
                }
                if (value.Kind == SmithyAttributeKind.Length) { return true; }
                var node = value.Node;
                if (function)
                {
                    if (name == "length")
                    {
                        int? length = value.Kind == SmithyAttributeKind.Traits && node.ValueKind == JsonValueKind.Undefined ? 0 : null;
                        if (node.ValueKind == JsonValueKind.String)
                        {
                            var textValue = node.GetString()!;
                            length = CharacterLength(textValue);
                        }
                        else if (node.ValueKind == JsonValueKind.Array) { length = node.GetArrayLength(); }
                        else if (node.ValueKind == JsonValueKind.Object) { length = ObjectLength(node); }
                        if (length is { } count) { result.Add(new(SmithyAttributeKind.Length, Length: count)); }
                    }
                    else if (node.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var item in node.EnumerateObject())
                        {
                            budget.Work(item.Name.Length + 1L, path);
                            if (value.Kind == SmithyAttributeKind.Traits && name == "keys")
                            {
                                ValidationContext.Require(IsSmithyShapeId(item.Name), path, "document.trait_id",
                                    "A Smithy trait ID must be an absolute root shape ID.");
                            }
                            result.Add(name == "values" ? new(SmithyAttributeKind.Node, item.Value)
                                : new(value.Kind == SmithyAttributeKind.Traits ? SmithyAttributeKind.Identity : SmithyAttributeKind.Text,
                                    Text: item.Name));
                        }
                    }
                    else if (name == "values" && node.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in node.EnumerateArray())
                        {
                            budget.Work(path: path);
                            result.Add(new(SmithyAttributeKind.Node, item));
                        }
                    }
                }
                else
                {
                    if (value.Kind == SmithyAttributeKind.Traits && !name.Contains('#', StringComparison.Ordinal))
                    {
                        name = "smithy.api#" + name;
                    }
                    var selected = Property(node, name);
                    if (selected.ValueKind != JsonValueKind.Undefined) { result.Add(new(SmithyAttributeKind.Node, selected)); }
                }
                return true;
            }

            int CharacterLength(string value)
            {
                budget.Work(value.Length, path);
                var count = 0;
                foreach (var rune in value.EnumerateRunes()) { count++; }
                return count;
            }

            string Identifier()
            {
                var start = position;
                while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] == '_'))
                {
                    budget.Work(path: path);
                    position++;
                }
                return text[start..position];
            }

            string? AttributeName()
            {
                if (position == text.Length) { return null; }
                if (text[position] is '\'' or '"')
                {
                    var quote = text[position++];
                    var start = position;
                    while (position < text.Length && text[position] != quote)
                    {
                        budget.Work(path: path);
                        if (text[position] < ' ' || text[position] == '\\') { return null; }
                        position++;
                    }
                    if (position == text.Length || position == start) { return null; }
                    var name = text[start..position];
                    position++;
                    return name;
                }
                else
                {
                    var start = position;
                    while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) ||
                        text[position] is '_' or '.' or '#'))
                    {
                        budget.Work(path: path);
                        position++;
                    }
                    var name = text[start..position];
                    return IsSmithyShapeId(name.Contains('#', StringComparison.Ordinal) ? name : "smithy.api#" + name)
                        ? name : null;
                }
            }

            JsonElement Property(JsonElement node, string name)
            {
                budget.Work(path: path);
                if (node.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in node.EnumerateObject())
                    {
                        budget.Work(property.Name.Length + 1L, path);
                        if (property.Name == name) { return property.Value; }
                    }
                }
                return default;
            }

            bool AsciiText(string value)
            {
                budget.Work(value.Length, path);
                foreach (var character in value)
                {
                    if (!char.IsAscii(character)) { return false; }
                }
                return true;
            }

            int ObjectLength(JsonElement node)
            {
                var length = 0;
                foreach (var entry in node.EnumerateObject())
                {
                    budget.Work(entry.Name.Length + 1L, path);
                    length++;
                }
                return length;
            }

            string? NumericOperand()
            {
                if (position < text.Length && text[position] is '\'' or '"') { return AttributeName(); }
                var start = position;
                while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) ||
                    text[position] is '_' or '.' or '#' or '-' or '+'))
                {
                    budget.Work(path: path);
                    position++;
                }
                var value = text[start..position];
                return SmithyEncodedNumber().IsMatch(value) ||
                    IsSmithyShapeId(value.Contains('#', StringComparison.Ordinal) ? value : "smithy.api#" + value)
                    ? value : null;
            }

            JsonNumber? SelectorNumber(string value)
            {
                budget.Work(value.Length, path);
                if (!SmithyEncodedNumber().IsMatch(value)) { return null; }
                if (value.Length > 256)
                {
                    ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.number",
                        "Numeric selector values are limited to 256 source characters.");
                }
                using var parsed = JsonDocument.Parse(value);
                return JsonNumber.Read(parsed.RootElement, budget, path);
            }

            void SkipWhitespace()
            {
                while (position < text.Length && text[position] is ' ' or '\t' or '\r' or '\n')
                {
                    budget.Work(path: path);
                    position++;
                }
            }
        }

        private static bool? MatchSmithyTypeSelector(string selector, string kind)
        {
            var simple = IsNumericKind(kind) || kind is "blob" or "boolean" or "document" or "string" or "enum" or "timestamp";
            var aggregate = kind is "list" or "map" or "structure" or "union";
            return selector switch
            {
                "*" => true,
                "number" => IsNumericKind(kind),
                "simpleType" => simple,
                "aggregateType" => aggregate,
                "dataType" => simple || aggregate,
                "serviceType" => kind is "service" or "operation" or "resource",
                "collection" or "set" => kind == "list",
                "string" => kind is "string" or "enum",
                "integer" => kind is "integer" or "intEnum",
                "blob" or "boolean" or "document" or "byte" or "short" or "long" or "float" or "double" or
                    "bigDecimal" or "bigInteger" or "timestamp" or "list" or "map" or "structure" or "union" or
                    "service" or "operation" or "resource" or "member" or "enum" or "intEnum" => selector == kind,
                _ => null
            };
        }

        private bool MatchesLegacyEnum(string value, JsonElement declaration, string path)
        {
            budget.Work(value.Length, path);
            foreach (var item in declaration.EnumerateArray())
            {
                var declared = item.GetProperty("value").GetString()!;
                budget.Work(declared.Length, path);
                if (string.Equals(value, declared, StringComparison.Ordinal)) { return true; }
            }
            return false;
        }

        private void ValidateLegacyEnum(JsonElement value, string path)
        {
            ValidationContext.Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0,
                path, "document.enum_trait", "A Smithy enum trait requires a nonempty array.");
            var values = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            bool? named = null;
            foreach (var item in value.EnumerateArray())
            {
                var at = path + "/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                budget.Work(path: at);
                ValidationContext.Require(item.ValueKind == JsonValueKind.Object, at, "document.enum_trait",
                    "A Smithy enum definition must be an object.");
                ValidationContext.Require(item.TryGetProperty("value", out var entry) &&
                    entry.ValueKind == JsonValueKind.String && entry.GetString()!.Length > 0,
                    at + "/value", "document.enum_trait_value", "A Smithy enum definition requires a nonempty string value.");
                var text = entry.GetString()!;
                budget.Work(text.Length, at + "/value");
                ValidationContext.Require(values.Add(text), at + "/value", "document.enum_trait_value",
                    "Smithy enum trait values must be unique.");
                var hasName = item.TryGetProperty("name", out var name);
                ValidationContext.Require(named is null || named == hasName, at + "/name", "document.enum_trait_name",
                    "Smithy enum trait definitions must either all declare names or all omit them.");
                named = hasName;
                if (hasName)
                {
                    ValidationContext.Require(name.ValueKind == JsonValueKind.String, at + "/name",
                        "document.enum_trait_name", "A Smithy enum constant name must be a string.");
                    var label = name.GetString()!;
                    budget.Work(label.Length, at + "/name");
                    ValidationContext.Require(SmithyEnumConstantName().IsMatch(label) && names.Add(label),
                        at + "/name", "document.enum_trait_name",
                        "Smithy enum constant names must be valid ASCII identifiers and unique.");
                }
                if (item.TryGetProperty("documentation", out var documentation))
                {
                    ValidationContext.Require(documentation.ValueKind == JsonValueKind.String,
                        at + "/documentation", "document.enum_trait_metadata", "Enum documentation must be a string.");
                }
                if (item.TryGetProperty("deprecated", out var deprecated))
                {
                    ValidationContext.Require(deprecated.ValueKind is JsonValueKind.True or JsonValueKind.False,
                        at + "/deprecated", "document.enum_trait_metadata", "Enum deprecated must be a boolean.");
                }
                if (item.TryGetProperty("tags", out var tags))
                {
                    ValidationContext.Require(tags.ValueKind == JsonValueKind.Array, at + "/tags",
                        "document.enum_trait_metadata", "Enum tags must be an array of nonempty strings.");
                    var tagIndex = 0;
                    foreach (var tag in tags.EnumerateArray())
                    {
                        var tagPath = at + "/tags/" + (tagIndex++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        budget.Work(path: tagPath);
                        ValidationContext.Require(tag.ValueKind == JsonValueKind.String && tag.GetString()!.Length > 0,
                            tagPath, "document.enum_trait_metadata", "Enum tags must be nonempty strings.");
                    }
                }
            }
        }

        private void ValidateLengthDeclaration(JsonElement value, string path)
        {
            ValidationContext.Require(value.ValueKind == JsonValueKind.Object &&
                (value.TryGetProperty("min", out _) || value.TryGetProperty("max", out _)),
                path, "document.length_bounds", "A Smithy length requires at least one min or max bound.");
            foreach (var name in new[] { "min", "max" })
            {
                if (!value.TryGetProperty(name, out var bound)) { continue; }
                var at = path + "/" + name;
                budget.Work(path: at);
                ValidationContext.Require(bound.ValueKind == JsonValueKind.Number, at, "document.length_bound",
                    "A Smithy length bound must be a signed 64-bit integer.");
                var number = JsonNumber.Read(bound, budget, at);
                ValidationContext.Require(number.IsInteger &&
                    number.CompareTo(new(true, "9223372036854775808", 0)) >= 0 &&
                    number.CompareTo(new(false, "9223372036854775807", 0)) <= 0,
                    at, "document.length_bound", "A Smithy length bound must be a signed 64-bit integer.");
            }
        }

        private void ValidateRangeDeclaration(JsonElement value, string? kind, string path)
        {
            ValidationContext.Require(value.ValueKind == JsonValueKind.Object &&
                (value.TryGetProperty("min", out _) || value.TryGetProperty("max", out _)),
                path, "document.range_bounds", "A Smithy range requires at least one min or max bound.");
            foreach (var name in new[] { "min", "max" })
            {
                if (!value.TryGetProperty(name, out var bound)) { continue; }
                var at = path + "/" + name;
                budget.Work(path: at);
                ValidationContext.Require(bound.ValueKind is JsonValueKind.Number or JsonValueKind.String, at, "document.range_bound",
                    "A Smithy range bound must be numeric.");
                var number = ReadSmithyNumber(bound, at, "smithy.numeric_string_range");
                ValidationContext.Require((kind is null or "float" or "double" or "bigDecimal" || number.IsInteger) &&
                    FitsNumericRange(kind, number), at, "document.range_bound",
                    "A Smithy range bound must fit its target numeric kind.");
            }
        }

        private void ValidateTraitMarker(JsonElement marker, string path)
        {
            if (marker.TryGetProperty("selector", out var selector))
            {
                ValidationContext.Require(selector.ValueKind == JsonValueKind.String, path + "/selector",
                    "document.trait_selector", "A Smithy trait selector must be a string.");
            }
            if (marker.TryGetProperty("structurallyExclusive", out var exclusive))
            {
                ValidationContext.Require(exclusive.ValueKind == JsonValueKind.String &&
                    exclusive.GetString() is "member" or "target", path + "/structurallyExclusive",
                    "document.trait_exclusive", "Smithy structural exclusivity must be member or target.");
            }
            if (marker.TryGetProperty("breakingChanges", out var rules))
            {
                ValidateBreakingChanges(rules, path + "/breakingChanges");
            }
            if (!marker.TryGetProperty("conflicts", out var conflicts)) { return; }
            ValidationContext.Require(conflicts.ValueKind == JsonValueKind.Array, path + "/conflicts",
                "document.trait_conflicts", "Smithy trait conflicts must be an array of absolute trait IDs.");
            var index = 0;
            foreach (var conflict in conflicts.EnumerateArray())
            {
                var at = path + "/conflicts/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                budget.Work(path: at);
                ValidationContext.Require(conflict.ValueKind == JsonValueKind.String &&
                    IsSmithyShapeId(conflict.GetString()!), at, "document.trait_conflicts",
                    "A Smithy trait conflict must name an absolute root trait ID.");
            }
        }

        internal void ValidateBreakingChangePaths()
        {
            foreach (var (id, shape) in _visited)
            {
                budget.Work();
                if (!TryTrait(shape, "smithy.api#trait", out var marker) ||
                    !marker.TryGetProperty("breakingChanges", out var rules)) { continue; }
                var index = 0;
                foreach (var rule in rules.EnumerateArray())
                {
                    var path = "$/shapes/" + Escape(id) + "/traits/smithy.api#trait/breakingChanges/" +
                        (index++).ToString(System.Globalization.CultureInfo.InvariantCulture) + "/path";
                    budget.Work(path: path);
                    if (!rule.TryGetProperty("path", out var pointer) || pointer.GetString()!.Length == 0) { continue; }
                    var target = id;
                    var depth = 0;
                    foreach (var segment in pointer.GetString()![1..].Split('/'))
                    {
                        budget.Work(segment.Length + 1L, path);
                        if (++depth > Capabilities.MaxReferenceDepth)
                        {
                            ValidationContext.Fail(DocumentValidationStatus.Indeterminate, path, "limit.reference_depth",
                                "The Smithy breaking-change schema path depth limit was exceeded.");
                        }
                        var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                        var supplied = shapes.TryGetProperty(target, out var current);
                        var kind = supplied ? current.GetProperty("type").GetString() : SmithyPreludeKind(target);
                        var member = default(JsonElement);
                        if (supplied && kind is "structure" or "union" &&
                            current.TryGetProperty("members", out var members))
                        {
                            foreach (var candidate in members.EnumerateObject())
                            {
                                budget.Work(candidate.Name.Length + 1L, path);
                                if (candidate.Name == name) { member = candidate.Value; }
                            }
                        }
                        else if (supplied && (kind == "list" && name == "member" ||
                            kind == "map" && name is "key" or "value"))
                        {
                            current.TryGetProperty(name, out member);
                        }
                        ValidationContext.Require(member.ValueKind == JsonValueKind.Object, path,
                            "document.trait_pointer_target",
                            "A Smithy breaking-change path must identify members in the trait's modeled schema.");
                        target = member.GetProperty("target").GetString()!;
                    }
                }
            }
        }

        private void ValidateBreakingChanges(JsonElement rules, string path)
        {
            ValidationContext.Require(rules.ValueKind == JsonValueKind.Array && rules.GetArrayLength() > 0,
                path, "document.trait_breaking_changes", "Smithy breakingChanges must be a nonempty array.");
            var index = 0;
            foreach (var rule in rules.EnumerateArray())
            {
                var at = path + "/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                budget.Work(path: at);
                ValidationContext.Require(rule.ValueKind == JsonValueKind.Object, at,
                    "document.trait_breaking_changes", "A Smithy breaking-change rule must be an object.");
                ValidationContext.Require(rule.TryGetProperty("change", out var change) &&
                    change.ValueKind == JsonValueKind.String &&
                    change.GetString() is "add" or "remove" or "update" or "any" or "presence",
                    at + "/change", "document.trait_change", "A Smithy breaking-change rule requires a valid change type.");
                if (rule.TryGetProperty("severity", out var severity))
                {
                    ValidationContext.Require(severity.ValueKind == JsonValueKind.String &&
                        severity.GetString() is "ERROR" or "DANGER" or "WARNING" or "NOTE",
                        at + "/severity", "document.trait_severity", "A Smithy breaking-change severity must be recognized.");
                }
                if (rule.TryGetProperty("message", out var message))
                {
                    ValidationContext.Require(message.ValueKind == JsonValueKind.String, at + "/message",
                        "document.trait_message", "A Smithy breaking-change message must be a string.");
                }
                if (rule.TryGetProperty("path", out var pointer))
                {
                    ValidationContext.Require(pointer.ValueKind == JsonValueKind.String, at + "/path",
                        "document.trait_pointer", "A Smithy breaking-change path must be a JSON Pointer string.");
                    var text = pointer.GetString()!;
                    budget.Work(text.Length, at + "/path");
                    ValidationContext.Require(SmithyTraitDiffPointer().IsMatch(text), at + "/path",
                        "document.trait_pointer", "A Smithy breaking-change path must have valid JSON Pointer syntax.");
                }
            }
        }

        private HashSet<string> DeclaredErrors(JsonElement operation, string path)
        {
            var declaredErrors = new HashSet<string>(StringComparer.Ordinal);
            if (operation.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var error in errors.EnumerateArray())
                {
                    budget.Work(path: path);
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("target", out var target) &&
                        target.ValueKind == JsonValueKind.String)
                    {
                        declaredErrors.Add(target.GetString()!);
                    }
                }
            }
            return declaredErrors;
        }

        private void ValidateExamples(JsonElement operation, JsonElement trait, string path)
        {
            ValidationContext.Require(trait.ValueKind == JsonValueKind.Array, path, "document.examples",
                "Smithy operation examples require an array.");
            var declaredErrors = DeclaredErrors(operation, path);
            var index = 0;
            foreach (var example in trait.EnumerateArray())
            {
                var at = path + "/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                budget.Work(path: at);
                ValidationContext.Require(example.ValueKind == JsonValueKind.Object, at, "document.example",
                    "A Smithy operation example must be an object.");
                ValidationContext.Require(example.TryGetProperty("title", out var title) &&
                    title.ValueKind == JsonValueKind.String, at + "/title", "document.example_title",
                    "A Smithy operation example requires a string title.");
                if (example.TryGetProperty("documentation", out var documentation))
                {
                    ValidationContext.Require(documentation.ValueKind == JsonValueKind.String, at + "/documentation",
                        "document.example_documentation", "Smithy example documentation must be a string.");
                }
                var hasError = example.TryGetProperty("error", out var error);
                ValidationContext.Require(!hasError || !example.TryGetProperty("output", out _), at,
                    "document.example_conflict", "A Smithy example cannot define both output and error.");
                if (example.TryGetProperty("allowConstraintErrors", out var allow))
                {
                    ValidationContext.Require(hasError && allow.ValueKind is JsonValueKind.True or JsonValueKind.False,
                        at + "/allowConstraintErrors", "document.example_constraints",
                        "Smithy allowConstraintErrors requires a Boolean value and an error example.");
                }
                if (!hasError) { continue; }
                ValidationContext.Require(error.ValueKind == JsonValueKind.Object, at + "/error",
                    "document.example_error", "A Smithy error example must be an object.");
                if (error.TryGetProperty("shapeId", out var shapeId))
                {
                    var targetPath = at + "/error/shapeId";
                    ValidationContext.Require(shapeId.ValueKind == JsonValueKind.String &&
                        IsSmithyShapeId(shapeId.GetString()!) && declaredErrors.Contains(shapeId.GetString()!),
                        targetPath, "document.example_error",
                        "A Smithy example error shape ID must be declared in this operation's errors list.");
                }
            }
        }

        private void ValidateIdempotent(JsonElement operation, JsonElement trait, string path)
        {
            ValidationContext.Require(!trait.TryGetProperty("exists", out _) ||
                !trait.TryGetProperty("notFound", out _), path, "document.idempotent_conflict",
                "Smithy idempotent exists and notFound properties are mutually exclusive.");
            var declaredErrors = DeclaredErrors(operation, path);
            foreach (var member in new[] { "exists", "notFound" })
            {
                if (!trait.TryGetProperty(member, out var values)) { continue; }
                var memberPath = path + "/" + member;
                ValidationContext.Require(values.ValueKind == JsonValueKind.Array, memberPath,
                    "document.idempotent_errors", "Smithy idempotent error declarations must be arrays.");
                var index = 0;
                foreach (var value in values.EnumerateArray())
                {
                    var valuePath = memberPath + "/" + (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    budget.Work(path: valuePath);
                    ValidationContext.Require(value.ValueKind == JsonValueKind.String &&
                        IsSmithyShapeId(value.GetString()!), valuePath, "document.idempotent_error",
                        "A Smithy idempotent error must be an absolute root shape ID.");
                    ValidationContext.Require(declaredErrors.Contains(value.GetString()!), valuePath, "document.idempotent_error",
                        "A Smithy idempotent error must be declared in this operation's errors list.");
                }
            }
        }
    }
}
