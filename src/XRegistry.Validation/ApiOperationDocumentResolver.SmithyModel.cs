// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static XRegistry.Validation.ValidationContext;

namespace XRegistry.Validation;

/// <summary>One caller-acquired document in a Smithy 2 model.</summary>
/// <param name="Content">The UTF-8 bytes of the IDL or JSON AST document.</param>
/// <param name="ContentType">The declared media type, text/plain or application/json.</param>
/// <param name="DocumentUri">The exact source URI, when known. This is not a retrieval instruction.</param>
public sealed record SmithyModelDocument(ReadOnlyMemory<byte> Content, string ContentType, Uri? DocumentUri = null);

public static partial class ApiOperationDocumentResolver
{
    internal static void ValidateSmithyModel(ReadOnlyMemory<byte> bytes, ValidationContext budget)
    {
        var model = ReadSmithyModel([new(bytes, budget.Options.DocumentContentType ?? "application/json",
            budget.Options.DocumentUri)], "", budget, out _);
        using var ast = budget.ReadTransformedJson(Encoding.UTF8.GetBytes(model.ToJsonString()));
        var shapes = ast.RootElement.GetProperty("shapes");
        var operations = new List<JsonProperty>();
        var preludeNames = new HashSet<string>(s_smithyPreludeKinds.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var shape in shapes.EnumerateObject())
        {
            var path = "$/shapes/" + Escape(shape.Name);
            budget.Work(shape.Name.Length + 1L, path);
            Require(shape.Value.ValueKind == JsonValueKind.Object &&
                shape.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String,
                path, "document.shape", "A Smithy shape must be an object with a type.");
            Require(!preludeNames.Contains(shape.Name) || SmithyPreludeKind(shape.Name) is not null,
                path, "document.shape_id", "Smithy shape IDs cannot conflict with implicit prelude identities.");
            if (shape.Value.GetProperty("type").GetString() == "operation") { operations.Add(shape); }
        }
        Require(operations.Count != 0, "$/shapes", "document.operations", "A Smithy API model must contain an operation shape.");
        var remaining = new SmithyClosure(shapes, budget);
        remaining.ValidateServiceBindings(operationId: null, operation: default);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            CheckSmithyOperationClosure(shapes, operation.Name, operation.Value, budget).AddVisitedShapesTo(covered);
        }
        foreach (var shape in shapes.EnumerateObject())
        {
            budget.Work(shape.Name.Length + 1L, "$/shapes");
            if (!covered.Contains(shape.Name)) { remaining.VisitStandaloneShape(shape.Name, shape.Value); }
        }
        remaining.ValidateRecursion();
        remaining.ValidateInputOutputUsage();
        remaining.ValidateDefaults();
        remaining.ValidateStructuralExclusivity();
        remaining.ValidateUniqueItems();
        remaining.ValidateStreaming();
        remaining.ValidateBreakingChangePaths();
        remaining.ValidateTraitNodes();
        remaining.ValidateResourcePropertyCoverage();
    }

    /// <summary>Resolves an operation from an explicitly supplied set of Smithy 2 model documents.</summary>
    /// <remarks>No file or network requests are made. Shape IDs are not retrieval locations.</remarks>
    public static ApiOperationResolutionResult ResolveSmithyModel(IReadOnlyList<SmithyModelDocument> documents,
        ApiOperationReference reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Selector.Kind != ApiOperationSelectorKind.Operation)
        {
            return Failure(ApiOperationResolutionStatus.Unsupported, "selector.unsupported",
                "A Smithy model requires an absolute operation shape ID selector.");
        }
        if (documents.Count == 0)
        {
            return Failure(ApiOperationResolutionStatus.Invalid, "document.shapes", "Supply at least one Smithy model document.");
        }
        if (documents.Count > Capabilities.MaxReferencedDocuments + 1)
        {
            return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.references",
                "The supplied Smithy model document count exceeds the limit.");
        }
        using var deadline = new CancellationTokenSource(Capabilities.MaxDuration);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var budget = new ValidationContext(new()
        {
            MaxDocumentBytes = Capabilities.MaxDocumentBytes,
            MaxTotalBytes = Capabilities.MaxTotalDocumentBytes,
            MaxDepth = Capabilities.MaxDocumentDepth,
            MaxNodes = Capabilities.MaxDocumentNodes,
            MaxWork = 8_388_608
        }, linked.Token);
        try
        {
            var id = reference.Selector.Tokens[^1];
            var model = ReadSmithyModel(documents, id, budget, out var operationUri);
            using var ast = budget.ReadTransformedJson(Encoding.UTF8.GetBytes(model.ToJsonString()),
                maxBytes: checked((int)Capabilities.MaxTotalDocumentBytes));
            return ResolveSmithyOperation(ast.RootElement, id, operationUri, budget);
        }
        catch (ValidationFailure failure)
        {
            return new(failure.Status switch
            {
                DocumentValidationStatus.Unsupported => ApiOperationResolutionStatus.Unsupported,
                DocumentValidationStatus.Indeterminate => ApiOperationResolutionStatus.Indeterminate,
                _ => ApiOperationResolutionStatus.Invalid
            }, failure.Diagnostic);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Failure(ApiOperationResolutionStatus.Indeterminate, "limit.duration",
                "The Smithy model resolution deadline was exceeded.");
        }
    }

    private static JsonObject ReadSmithyModel(IReadOnlyList<SmithyModelDocument> documents, string selectedId,
        ValidationContext budget, out Uri? operationUri)
    {
        var shapes = new JsonObject();
        var metadata = new JsonObject();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exactNames = new HashSet<string>(StringComparer.Ordinal);
        var listShapes = new HashSet<string>(StringComparer.Ordinal);
        var requiredBindings = new Dictionary<string, int>(StringComparer.Ordinal);
        var duplicates = new List<(string Id, JsonNode? Shape)>();
        var declaredListTraits = new HashSet<string>(StringComparer.Ordinal);
        var idlSources = new List<SmithyIdlSyntax>();
        var astApplications = new List<(string ShapeId, string? Member, JsonObject Traits)>();
        Uri? selectedSource = null;
        var selectedSourceSeen = false;
        foreach (var document in documents)
        {
            budget.Work();
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(document.ContentType);
            if (document.DocumentUri is { IsAbsoluteUri: false })
            {
                throw new ArgumentException("Smithy model document URIs must be absolute.", nameof(documents));
            }
            if (!RegistryDocumentTextEncoding.TryResolve(document.ContentType, out var encoding, out _) ||
                !IsDeclaredMediaType(document.ContentType) ||
                encoding.Encoding is not UTF8Encoding)
            {
                Fail(DocumentValidationStatus.Unsupported, "$", "contenttype.unsupported",
                    "Smithy model documents require unambiguous UTF-8 media types.");
            }
            var mediaType = MediaType(document.ContentType);
            if (mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase))
            {
                var parser = new SmithyIdlSyntax(budget);
                _ = parser.Parse(document.Content, encoding);
                idlSources.Add(parser);
                MergeSmithyMetadata(metadata, parser.Metadata, budget);
                foreach (var (id, shape) in parser.Shapes) { AddId(id, shape); }
            }
            else if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            {
                using var ast = budget.ReadJson(document.Content);
                var root = ast.RootElement;
                Require(root.ValueKind == JsonValueKind.Object, "$", "document.root", "A Smithy JSON AST must be an object.");
                Require(root.TryGetProperty("smithy", out var version) && version.ValueKind == JsonValueKind.String &&
                    version.GetString() is "2" or "2.0", "$/smithy", "document.smithy_version",
                    "The Smithy AST version must be '2' or '2.0'.");
                var hasShapes = root.TryGetProperty("shapes", out var entries);
                Require(!hasShapes || entries.ValueKind == JsonValueKind.Object,
                    "$/shapes", "document.shapes", "A Smithy AST shapes member must be an object.");
                if (root.TryGetProperty("metadata", out var modelMetadata))
                {
                    Require(modelMetadata.ValueKind == JsonValueKind.Object, "$/metadata", "smithy.metadata",
                        "Smithy model metadata must be an object.");
                    MergeSmithyMetadata(metadata, (JsonObject)JsonNode.Parse(modelMetadata.GetRawText())!, budget);
                }
                if (hasShapes)
                {
                    ReadSmithyAstShapes(entries, (id, shape) => { AddId(id, shape); AddShape(id, shape); }, astApplications, budget);
                }
            }
            else
            {
                Fail(DocumentValidationStatus.Unsupported, "$", "contenttype.unsupported",
                    "Smithy model documents require text/plain IDL or an application/json AST.");
            }
            void AddId(string id, JsonNode? shape)
            {
                budget.Work(id.Length + 1L);
                Require(IsSmithyShapeId(id) && (exactNames.Contains(id) || names.Add(id)), "$/shapes", "document.shape_id",
                    "Smithy model shape IDs must be valid and case-insensitively unique across documents.");
                if (!exactNames.Add(id)) { requiredBindings[id] = requiredBindings.GetValueOrDefault(id, 1) + 1; }
                if (IsSmithyListShape(shape)) { listShapes.Add(id); }
                if (id != selectedId) { return; }
                if (!selectedSourceSeen)
                {
                    selectedSource = document.DocumentUri;
                    selectedSourceSeen = true;
                }
                else if (selectedSource is null || document.DocumentUri is null ||
                    !DocumentUriReference.DocumentIdentityComparer.Equals(selectedSource, document.DocumentUri))
                {
                    selectedSource = null;
                }
            }
        }
        foreach (var parser in idlSources)
        {
            parser.ResolveNames(exactNames.Contains, listShapes.Contains);
            foreach (var (id, shape) in parser.Shapes)
            {
                budget.Work();
                AddShape(id, shape?.DeepClone());
            }
        }
        var bindings = new Dictionary<string, SmithyIdlBinding>(StringComparer.Ordinal);
        foreach (var parser in idlSources)
        {
            foreach (var (id, binding) in parser.Bindings)
            {
                budget.Work(id.Length + 1L);
                if (requiredBindings.TryGetValue(id, out var remaining)) { requiredBindings[id] = remaining - 1; }
                if (!bindings.TryAdd(id, binding))
                {
                    var original = bindings[id];
                    var existingTarget = SmithyNodeString(original.Resource?["target"]);
                    var nextTarget = SmithyNodeString(binding.Resource?["target"]);
                    budget.Work(1L + (existingTarget?.Length ?? 0) + (nextTarget?.Length ?? 0));
                    foreach (var member in binding.ElidedMembers) { budget.Work(member.Length + 1L); }
                    if (existingTarget != nextTarget || !original.ElidedMembers.SetEquals(binding.ElidedMembers))
                    {
                        UnsupportedBindingMerge(id);
                    }
                }
            }
        }
        foreach (var (id, remaining) in requiredBindings)
        {
            budget.Work(id.Length + 1L);
            if (remaining != 0 && bindings.ContainsKey(id)) { UnsupportedBindingMerge(id); }
        }
        foreach (var (id, shape) in duplicates) { MergeSmithyDuplicate(shapes, id, shape, declaredListTraits, budget); }
        var inheritedApplications = new JsonObject();
        foreach (var parser in idlSources) { parser.ApplyTraits(shapes, inheritedApplications); }
        foreach (var (id, member, traits) in astApplications)
        {
            ApplySmithyTraits(shapes, id, member, traits, inheritedApplications, budget);
        }
        FlattenSmithyMixins(shapes, inheritedApplications, bindings, budget);
        operationUri = selectedSource;
        var model = new JsonObject { ["smithy"] = "2.0", ["shapes"] = shapes };
        if (metadata.Count > 0) { model.Add("metadata", metadata); }
        return model;

        static void UnsupportedBindingMerge(string id) =>
            Fail(DocumentValidationStatus.Unsupported, "$/shapes/" + Escape(id), "smithy.duplicate_binding",
                "Repeated Smithy shapes must use the same resource binding and elided members for this assembly profile.");

        void AddShape(string id, JsonNode? shape)
        {
            if (IsSmithyListTraitDefinition(shape)) { declaredListTraits.Add(id); }
            if (shapes.ContainsKey(id)) { duplicates.Add((id, shape)); }
            else { shapes.Add(id, shape); }
        }
    }

    private static void ReadSmithyAstShapes(JsonElement entries, Action<string, JsonNode?> add,
        List<(string ShapeId, string? Member, JsonObject Traits)> applications, ValidationContext budget)
    {
        foreach (var entry in entries.EnumerateObject())
        {
            budget.Work(entry.Name.Length + 1L);
            if (entry.Value.ValueKind == JsonValueKind.Object &&
                entry.Value.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String &&
                kind.GetString() == "apply")
            {
                var separator = entry.Name.IndexOf('$');
                var id = separator < 0 ? entry.Name : entry.Name[..separator];
                var member = separator < 0 ? null : entry.Name[(separator + 1)..];
                Require(IsSmithyShapeId(id) && (member is null || IsSmithyShapeId("example#" + member)),
                    "$/shapes", "document.shape_id", "A Smithy AST apply requires an absolute shape or member ID.");
                Require(entry.Value.EnumerateObject().All(static x => x.Name is "type" or "traits"), "$/shapes",
                    "smithy.apply", "A Smithy AST apply entry can only supply traits.");
                Require(entry.Value.TryGetProperty("traits", out var traits) && traits.ValueKind == JsonValueKind.Object,
                    "$/shapes", "document.traits", "A Smithy AST apply entry must supply a traits object.");
                var rawTraits = traits.GetRawText();
                budget.Work(rawTraits.Length);
                applications.Add((id, member, (JsonObject)JsonNode.Parse(rawTraits)!));
                continue;
            }
            var raw = entry.Value.GetRawText();
            budget.Work(raw.Length);
            add(entry.Name, JsonNode.Parse(raw));
        }
    }

    private static ApiOperationResolutionResult ResolveSmithyAstWithAssembly(JsonElement entries, string shapeId,
        Uri? documentUri, ValidationContext budget)
    {
        var shapes = new JsonObject();
        var applications = new List<(string ShapeId, string? Member, JsonObject Traits)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadSmithyAstShapes(entries, (id, shape) =>
        {
            Require(IsSmithyShapeId(id) && names.Add(id), "$/shapes", "document.shape_id",
                "Smithy model shape IDs must be valid and case-insensitively unique.");
            shapes.Add(id, shape);
        }, applications, budget);
        var inheritedApplications = new JsonObject();
        foreach (var (id, member, traits) in applications)
        {
            ApplySmithyTraits(shapes, id, member, traits, inheritedApplications, budget);
        }
        FlattenSmithyMixins(shapes, inheritedApplications, new Dictionary<string, SmithyIdlBinding>(StringComparer.Ordinal), budget);
        var model = new JsonObject { ["smithy"] = "2.0", ["shapes"] = shapes };
        using var ast = budget.ReadTransformedJson(Encoding.UTF8.GetBytes(model.ToJsonString()));
        return ResolveSmithyOperation(ast.RootElement, shapeId, documentUri, budget);
    }

    private static void MergeSmithyDuplicate(JsonObject shapes, string id, JsonNode? candidate,
        IReadOnlySet<string> declaredListTraits, ValidationContext budget)
    {
        var path = "$/shapes/" + Escape(id);
        var original = shapes[id] as JsonObject;
        var next = candidate as JsonObject;
        Require(original is not null && next is not null, path, "document.shape", "Smithy shape definitions must be objects.");
        var kind = SmithyNodeString(original["type"]);
        Require(kind is not null && kind == SmithyNodeString(next["type"]), path, "smithy.shape_conflict",
            "Repeated Smithy shape definitions must have the same kind.");
        var namedMembers = kind is "structure" or "union" or "enum" or "intEnum";
        var slots = SmithyMemberSlots(kind);
        CompareProperties(original, next, IsSpecialProperty);
        if (namedMembers)
        {
            var oldMembers = original.ContainsKey("members") ? original["members"] as JsonObject : new JsonObject();
            var newMembers = next.ContainsKey("members") ? next["members"] as JsonObject : new JsonObject();
            Require(oldMembers is not null && newMembers is not null && oldMembers.Count == newMembers.Count,
                path, "smithy.shape_conflict", "Repeated Smithy shapes must have the same members.");
            foreach (var (name, entry) in newMembers)
            {
                budget.Work(name.Length + 1L);
                MergeMember(oldMembers[name], entry);
            }
        }
        foreach (var slot in slots)
        {
            if (original.ContainsKey(slot) || next.ContainsKey(slot)) { MergeMember(original[slot], next[slot]); }
        }
        MergeTraits(original, next);

        bool IsSpecialProperty(string name) =>
            name == "traits" || namedMembers && name == "members" || slots.Contains(name, StringComparer.Ordinal);

        void CompareProperties(JsonObject left, JsonObject right, Func<string, bool> skip)
        {
            foreach (var (property, value) in left)
            {
                budget.Work(property.Length + 1L);
                if (skip(property)) { continue; }
                Require(right.TryGetPropertyValue(property, out var other) && JsonNode.DeepEquals(value, other),
                    path, "smithy.shape_conflict", "Repeated Smithy definitions cannot change properties or member targets.");
            }
            foreach (var (property, _) in right)
            {
                budget.Work(property.Length + 1L);
                Require(skip(property) || left.ContainsKey(property), path, "smithy.shape_conflict",
                    "Repeated Smithy definitions must declare equivalent properties.");
            }
        }

        void MergeMember(JsonNode? left, JsonNode? right)
        {
            var oldMember = left as JsonObject;
            var newMember = right as JsonObject;
            Require(oldMember is not null && newMember is not null, path, "smithy.shape_conflict",
                "Repeated Smithy shapes must have the same members.");
            CompareProperties(oldMember, newMember, static name => name == "traits");
            MergeTraits(oldMember, newMember);
        }

        void MergeTraits(JsonObject into, JsonObject source)
        {
            if (!source.TryGetPropertyValue("traits", out var value)) { return; }
            Require(value is JsonObject && (!into.ContainsKey("traits") || into["traits"] is JsonObject),
                path, "document.traits", "Smithy shape or member traits must be objects.");
            MergeSmithyTraits(shapes, GetOrCreateSmithyObject(into, "traits"), (JsonObject)value, path, budget,
                declaredListTraits);
        }
    }

    private static void MergeSmithyMetadata(JsonObject modelMetadata, JsonObject sourceMetadata, ValidationContext budget)
    {
        foreach (var (key, value) in sourceMetadata)
        {
            MergeSmithyMetadataValue(modelMetadata, key, value, budget);
        }
    }

    private static void MergeSmithyMetadataValue(JsonObject metadata, string key, JsonNode? value, ValidationContext budget)
    {
        budget.Work(key.Length + 1L);
        if (!metadata.TryGetPropertyValue(key, out var previous))
        {
            metadata.Add(key, value?.Parent is null ? value : value.DeepClone());
        }
        else if (previous is JsonArray previousArray && value is JsonArray nextArray)
        {
            AppendSmithyArray(previousArray, nextArray, budget);
        }
        else
        {
            Require(JsonNode.DeepEquals(previous, value), "$/metadata/" + Escape(key), "smithy.metadata_conflict",
                "Smithy metadata statements cannot assign conflicting values to the same key.");
        }
    }

    private static void ApplySmithyTraits(JsonObject shapes, string id, string? member, JsonObject traits,
        JsonObject inheritedApplications, ValidationContext budget)
    {
        var path = "$/shapes/" + Escape(member is null ? id : id + "$" + member);
        budget.Work(path.Length);
        if (!shapes.TryGetPropertyValue(id, out var value))
        {
            Fail(DocumentValidationStatus.Indeterminate, path, "dependency.unresolved",
                "The Smithy model does not supply the apply target shape.");
        }
        Require(value is JsonObject, path, "document.shape", "A Smithy shape must be an object.");
        var shape = (JsonObject)value!;
        if (member is not null)
        {
            var kind = SmithyNodeString(shape["type"]);
            value = shape["members"] is JsonObject members ? members[member] :
                SmithyMemberSlots(kind).Contains(member, StringComparer.Ordinal) ? shape[member] : null;
            if (value is null && shape.ContainsKey("mixins") && HasSmithyMembers(kind))
            {
                var byMember = GetOrCreateSmithyObject(inheritedApplications, id);
                var applied = GetOrCreateSmithyObject(byMember, member);
                MergeSmithyTraits(shapes, applied, traits, path, budget);
                return;
            }
            Require(value is JsonObject, path, "smithy.apply_member", "The Smithy apply target member is not declared.");
            shape = (JsonObject)value!;
        }
        if (!shape.TryGetPropertyValue("traits", out var existing))
        {
            shape.Add("traits", traits.DeepClone());
            return;
        }
        Require(existing is JsonObject, path, "document.traits", "Smithy shape traits must be an object.");
        MergeSmithyTraits(shapes, (JsonObject)existing!, traits, path, budget);
    }

    private static JsonObject GetOrCreateSmithyObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject child) { return child; }
        child = new JsonObject();
        parent.Add(key, child);
        return child;
    }

    private static void MergeSmithyTraits(JsonObject shapes, JsonObject merged, JsonObject traits, string path,
        ValidationContext budget, IReadOnlySet<string>? declaredListTraits = null)
    {
        foreach (var (name, trait) in traits)
        {
            budget.Work(name.Length + 1L);
            if (!merged.TryGetPropertyValue(name, out var previous)) { merged.Add(name, trait?.DeepClone()); }
            else if (previous is JsonArray previousArray && trait is JsonArray nextArray &&
                (IsSmithyPreludeListTrait(name) || IsSmithyListTraitDefinition(shapes[name]) ||
                    declaredListTraits?.Contains(name) == true))
            {
                AppendSmithyArray(previousArray, nextArray, budget);
            }
            else if (JsonNode.DeepEquals(previous, trait))
            {
                continue;
            }
            else if (previous is JsonArray && trait is JsonArray && !shapes.ContainsKey(name) && name != "smithy.api#default")
            {
                Fail(DocumentValidationStatus.Unsupported, path, "smithy.trait_merge",
                    "Assembly of repeated array-valued Smithy traits is not supported.");
            }
            else
            {
                Fail(DocumentValidationStatus.Invalid, path, "smithy.trait_conflict",
                    "Smithy apply entries cannot assign conflicting values to the same trait.");
            }
        }
    }

    private static bool IsSmithyListTraitDefinition(JsonNode? shape) =>
        shape is JsonObject definition && IsSmithyListShape(definition) &&
        definition["traits"] is JsonObject traits && traits.ContainsKey("smithy.api#trait");

    private static bool IsSmithyPreludeListTrait(string id) =>
        id is "smithy.api#auth" or "smithy.api#enum" or "smithy.api#examples" or "smithy.api#references" or
            "smithy.api#suppress" or "smithy.api#tags" or
            "smithy.api#createsResources" or "smithy.api#putsResources" or "smithy.api#readsResources" or
            "smithy.api#updatesResources" or "smithy.api#deletesResources";

    private static bool IsSmithyListShape(JsonNode? node) =>
        node is JsonObject shape && SmithyNodeString(shape["type"]) == "list";

    private static void AppendSmithyArray(JsonArray target, JsonArray additions, ValidationContext budget)
    {
        foreach (var item in additions)
        {
            budget.Work();
            target.Add(item?.DeepClone());
        }
    }
}
