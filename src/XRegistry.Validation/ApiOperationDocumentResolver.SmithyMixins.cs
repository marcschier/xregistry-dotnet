// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using static XRegistry.Validation.ValidationContext;

namespace XRegistry.Validation;

public static partial class ApiOperationDocumentResolver
{
    private static readonly string[] s_smithyListSlots = ["member"];
    private static readonly string[] s_smithyMapSlots = ["key", "value"];
    private static readonly string[] s_smithyServiceReferences = ["operations", "resources", "errors"];

    private sealed class SmithyIdlBinding
    {
        internal JsonObject? Resource { get; set; }
        internal HashSet<string> ElidedMembers { get; } = new(StringComparer.Ordinal);
    }

    private static void FlattenSmithyMixins(JsonObject shapes, JsonObject inheritedApplications,
        IReadOnlyDictionary<string, SmithyIdlBinding> bindings, ValidationContext budget)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        var heights = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, value) in shapes)
        {
            budget.Work();
            if (value is not JsonObject shape) { continue; }
            if (IsResourceMixin(shape)) { CheckResourceMixin(shape, "$/shapes/" + Escape(id)); }
            if (shape.ContainsKey("mixins") || bindings.ContainsKey(id)) { Visit(id, shape, 1); }
        }

        int Visit(string id, JsonObject shape, int depth)
        {
            budget.Node(depth);
            if (heights.TryGetValue(id, out var cachedHeight))
            {
                if (cachedHeight > budget.Options.MaxDepth - depth + 1)
                {
                    Fail(DocumentValidationStatus.Indeterminate, "$/shapes/" + Escape(id), "limit.depth",
                        "The Smithy mixin or resource binding chain exceeds its depth limit.");
                }
                return cachedHeight;
            }
            var hasMixins = shape.TryGetPropertyValue("mixins", out var sources);
            bindings.TryGetValue(id, out var binding);
            if (!hasMixins && binding is null) { return 1; }
            var height = 1;
            var path = "$/shapes/" + Escape(id);
            Require(active.Add(id), path, "smithy.mixin_cycle", "Smithy mixins cannot introduce cycles.");
            var kind = SmithyNodeString(shape["type"]);
            if (kind is not ("structure" or "union" or "enum" or "intEnum" or "list" or "map" or
                "operation" or "service" or "resource" or "blob" or "boolean" or "string" or
                "byte" or "short" or "integer" or "long" or "float" or "double" or "bigInteger" or "bigDecimal" or "timestamp" or "document"))
            {
                Fail(DocumentValidationStatus.Unsupported, path, "smithy.mixin_kind",
                    "This Smithy shape kind is not supported by mixin assembly.");
            }
            Require(!hasMixins || sources is JsonArray { Count: > 0 }, path, "smithy.mixin", "Smithy mixins must be a nonempty array.");
            var traits = new JsonObject();
            var members = new JsonObject();
            var memberNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedMixins = new HashSet<string>(StringComparer.Ordinal);
            var referenceLists = new Dictionary<string, (JsonArray Values, HashSet<string> Ids)>(StringComparer.Ordinal);
            var renames = new JsonObject();
            JsonNode? version = null;
            var inheritsUnitInput = false;
            var inheritsUnitOutput = false;
            foreach (var source in sources as JsonArray ?? [])
            {
                budget.Work();
                var target = source is JsonObject { Count: 1 } reference ? SmithyNodeString(reference["target"]) : null;
                Require(target is not null && IsSmithyShapeId(target) && usedMixins.Add(target), path,
                    "smithy.mixin", "Smithy mixins must be distinct absolute shape references.");
                if (!shapes.TryGetPropertyValue(target, out var value))
                {
                    Fail(DocumentValidationStatus.Indeterminate, path, "dependency.unresolved",
                        "The Smithy model does not supply a required mixin.");
                }
                Require(value is JsonObject, path, "document.shape", "A Smithy mixin must be a shape object.");
                var mixin = (JsonObject)value!;
                var mixinTraits = mixin["traits"] as JsonObject;
                var mixinMarker = mixinTraits?["smithy.api#mixin"] as JsonObject;
                Require(SmithyNodeString(mixin["type"]) == kind && mixinTraits is not null && mixinMarker is not null,
                    path, "smithy.mixin",
                    "A Smithy mixin must be marked with the mixin trait and match the receiving shape's type.");
                var localTraits = ReadMixinLocalTraits(mixinMarker, path, budget);
                height = Math.Max(height, 1 + Visit(target, mixin, depth + 1));
                var resolvedTraits = (JsonObject)mixin["traits"]!;
                if (resolvedTraits.ContainsKey("smithy.api#private"))
                {
                    Require(id.AsSpan(0, id.IndexOf('#')).SequenceEqual(target.AsSpan(0, target.IndexOf('#'))),
                        path, "document.private_access", "A private Smithy mixin can only be used in its own namespace.");
                }
                CopyTraits(resolvedTraits, traits, localTraits, path);
                CopyMembers(mixin);
                if (kind == "operation")
                {
                    inheritsUnitInput |= HasUnitSlot(mixin, "input");
                    inheritsUnitOutput |= HasUnitSlot(mixin, "output");
                    CopyReferences(mixin, "errors");
                }
                if (kind == "service") { CopyServiceProperties(mixin); }
            }
            if (shape.TryGetPropertyValue("traits", out var local)) { CopyTraits(local, traits, null, path); }
            if (traits.Count > 0) { shape["traits"] = traits; }
            if (HasSmithyMembers(kind))
            {
                if (binding is not null) { ResolveElidedMembers(binding); }
                CopyMembers(shape);
                if (inheritedApplications[id] is JsonObject byMember)
                {
                    foreach (var (name, applied) in byMember)
                    {
                        budget.Work(name.Length + 1L);
                        var member = members[name] as JsonObject;
                        var memberPath = "$/shapes/" + Escape(id + "$" + name);
                        Require(member is not null, memberPath, "smithy.apply_member", "The Smithy apply target member is not declared.");
                        CopyTraits(applied, GetOrCreateSmithyObject(member, "traits"), null, memberPath);
                    }
                }
                if (kind is "structure" or "union" or "enum" or "intEnum") { shape["members"] = members; }
                else
                {
                    foreach (var slot in SmithyMemberSlots(kind))
                    {
                        if (!members.Remove(slot, out var member)) { continue; }
                        shape[slot] = member;
                    }
                }
            }
            if (kind == "operation")
            {
                CopyReferences(shape, "errors");
                if (inheritsUnitInput && !shape.ContainsKey("input")) { shape["input"] = UnitReference(); }
                if (inheritsUnitOutput && !shape.ContainsKey("output")) { shape["output"] = UnitReference(); }
                if (traits.ContainsKey("smithy.api#mixin"))
                {
                    _ = HasUnitSlot(shape, "input");
                    _ = HasUnitSlot(shape, "output");
                }
            }
            if (kind == "service")
            {
                CopyServiceProperties(shape);
                if (version is not null) { shape["version"] = version; }
                if (renames.Count > 0) { shape["rename"] = renames; }
            }
            foreach (var (name, references) in referenceLists) { shape[name] = references.Values; }
            if (IsResourceMixin(shape)) { CheckResourceMixin(shape, path); }
            shape.Remove("mixins");
            active.Remove(id);
            heights.Add(id, height);
            return height;

            void ResolveElidedMembers(SmithyIdlBinding authored)
            {
                JsonObject? resource = null;
                if (authored.Resource is not null)
                {
                    var target = SmithyNodeString(authored.Resource["target"])!;
                    if (!shapes.TryGetPropertyValue(target, out var referenced))
                    {
                        Fail(DocumentValidationStatus.Indeterminate, path, "dependency.unresolved",
                            "The Smithy model does not supply the bound resource.");
                    }
                    resource = referenced as JsonObject;
                    Require(resource is not null && SmithyNodeString(resource["type"]) == "resource" &&
                        !IsResourceMixin(resource), path, "smithy.resource_binding", "A Smithy structure must bind a concrete resource.");
                    height = Math.Max(height, 1 + Visit(target, resource, depth + 1));
                    if (resource["traits"] is JsonObject resourceTraits && resourceTraits.ContainsKey("smithy.api#private"))
                    {
                        Require(id.AsSpan(0, id.IndexOf('#')).SequenceEqual(target.AsSpan(0, target.IndexOf('#'))),
                            path, "document.private_access", "A private Smithy resource can only be bound from its own namespace.");
                    }
                }
                foreach (var name in authored.ElidedMembers)
                {
                    budget.Work(name.Length + 1L);
                    var identifier = ResourceMembers("identifiers");
                    var property = ResourceMembers("properties");
                    var reference = identifier?[name] ?? property?[name] ?? members[name];
                    var target = reference is JsonObject targetObject ? SmithyNodeString(targetObject["target"]) : null;
                    Require(target is not null && IsSmithyShapeId(target), path, "smithy.elided_member",
                        "A Smithy elided member must match an exact resource identifier, property, or inherited member.");
                    ((JsonObject)((JsonObject)shape["members"]!)[name]!)["target"] = target;
                }

                JsonObject? ResourceMembers(string key)
                {
                    if (resource is null || !resource.TryGetPropertyValue(key, out var value)) { return null; }
                    Require(value is JsonObject, path, "smithy.resource_binding", "A bound resource's members must be an object.");
                    return (JsonObject)value;
                }
            }

            bool HasUnitSlot(JsonObject operation, string slot)
            {
                if (!operation.TryGetPropertyValue(slot, out var value)) { return false; }
                Require(value is JsonObject { Count: 1 } reference && SmithyNodeString(reference["target"]) == "smithy.api#Unit",
                    path, "smithy.mixin_operation", "An operation mixin can only specify Unit as input or output.");
                return true;
            }

            static JsonObject UnitReference() => new() { ["target"] = "smithy.api#Unit" };

            void CopyReferences(JsonObject entity, string slot)
            {
                if (!entity.TryGetPropertyValue(slot, out var value)) { return; }
                Require(value is JsonArray, path, "document.reference", "Smithy entity reference lists must be arrays.");
                if (!referenceLists.TryGetValue(slot, out var list))
                {
                    list = (new JsonArray(), new HashSet<string>(StringComparer.Ordinal));
                    referenceLists.Add(slot, list);
                }
                foreach (var entry in (JsonArray)value)
                {
                    budget.Work();
                    var target = entry is JsonObject { Count: 1 } reference ? SmithyNodeString(reference["target"]) : null;
                    Require(target is not null && IsSmithyShapeId(target), path, "document.reference",
                        "A Smithy entity reference must identify an absolute shape.");
                    if (list.Ids.Add(target)) { list.Values.Add(Clone(entry)); }
                }
            }

            void CopyServiceProperties(JsonObject service)
            {
                if (service.TryGetPropertyValue("version", out var value))
                {
                    Require(SmithyNodeString(value) is not null, path, "smithy.service_version",
                        "A Smithy service version must be a string.");
                    version = Clone(value);
                }
                foreach (var slot in s_smithyServiceReferences) { CopyReferences(service, slot); }
                if (!service.TryGetPropertyValue("rename", out var authoredRenames)) { return; }
                Require(authoredRenames is JsonObject, path, "smithy.service_rename",
                    "Smithy service renames must be an object.");
                foreach (var (source, name) in (JsonObject)authoredRenames)
                {
                    budget.Work(source.Length + 1L);
                    var localName = SmithyNodeString(name);
                    Require(IsSmithyShapeId(source) && localName is not null && IsSmithyShapeId("example#" + localName),
                        path, "smithy.service_rename", "A Smithy service rename requires an absolute shape ID and simple local name.");
                    renames[source] = Clone(name);
                }
            }

            void CopyMembers(JsonObject source)
            {
                if (kind is "structure" or "union" or "enum" or "intEnum" && source.TryGetPropertyValue("members", out var value))
                {
                    Require(value is JsonObject, path, "document.members", "Smithy mixin members must be an object.");
                    foreach (var (name, node) in (JsonObject)value) { CopyMember(name, node); }
                }
                foreach (var slot in SmithyMemberSlots(kind))
                {
                    if (source.TryGetPropertyValue(slot, out var member)) { CopyMember(slot, member); }
                }
            }

            void CopyMember(string name, JsonNode? node)
            {
                budget.Work(name.Length + 1L);
                Require(node is JsonObject, path, "document.members", "A Smithy mixin member must be an object.");
                var member = (JsonObject)node;
                var hasTraits = member.TryGetPropertyValue("traits", out var memberTraits);
                Require(!hasTraits || memberTraits is JsonObject, path, "document.traits", "Smithy member traits must be an object.");
                if (members[name] is JsonObject previous)
                {
                    var target = SmithyNodeString(member["target"]);
                    Require(target is not null && target == SmithyNodeString(previous["target"]), path,
                        "smithy.mixin_member_conflict", "A Smithy mixin member cannot change its target.");
                    var merged = previous["traits"] as JsonObject ?? new JsonObject();
                    if (hasTraits) { CopyTraits(memberTraits, merged, null, path); }
                    if (merged.Count > 0 && merged.Parent is null) { previous["traits"] = merged; }
                }
                else
                {
                    Require(memberNames.Add(name), path, "smithy.mixin_member_conflict",
                        "Smithy mixin member names must be case-insensitively unique.");
                    members.Add(name, Clone(node));
                }
            }
        }

        void CopyTraits(JsonNode? value, JsonObject target, HashSet<string>? exclude, string path)
        {
            Require(value is JsonObject, path, "document.traits", "Smithy shape traits must be an object.");
            foreach (var (name, trait) in (JsonObject)value)
            {
                budget.Work(name.Length + 1L);
                if (exclude is null || !exclude.Contains(name)) { target[name] = Clone(trait); }
            }
        }

        JsonNode? Clone(JsonNode? value)
        {
            ChargeCopy(value, 1);
            return value?.DeepClone();
        }

        void ChargeCopy(JsonNode? value, int depth)
        {
            budget.Node(depth);
            switch (value)
            {
                case JsonObject obj:
                    foreach (var (name, child) in obj)
                    {
                        budget.Work(name.Length + 1L);
                        ChargeCopy(child, depth + 1);
                    }
                    break;
                case JsonArray array:
                    foreach (var child in array) { ChargeCopy(child, depth + 1); }
                    break;
                case JsonValue scalar:
                    budget.Work(scalar.TryGetValue<string>(out var text) ? text.Length + 1L : scalar.ToJsonString().Length);
                    break;
            }
        }
    }

    private static HashSet<string> ReadMixinLocalTraits(JsonObject mixinTrait, string path, ValidationContext budget)
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { "smithy.api#mixin" };
        Require(mixinTrait.All(static item => item.Key == "localTraits"), path, "smithy.mixin", "Unsupported Smithy mixin trait member.");
        if (!mixinTrait.TryGetPropertyValue("localTraits", out var value)) { return names; }
        Require(value is JsonArray, path, "smithy.mixin", "Smithy mixin localTraits must be an array.");
        foreach (var item in (JsonArray)value!)
        {
            budget.Work();
            var name = SmithyNodeString(item);
            Require(name is not null && IsSmithyShapeId(name), path, "smithy.mixin",
                "A Smithy mixin local trait must be an absolute shape ID.");
            names.Add(name);
        }
        return names;
    }

    private static string? SmithyNodeString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsResourceMixin(JsonObject shape) => SmithyNodeString(shape["type"]) == "resource" &&
        shape["traits"] is JsonObject traits && traits.ContainsKey("smithy.api#mixin");

    private static void CheckResourceMixin(JsonObject shape, string path) =>
        Require(shape.All(static item => item.Key is "type" or "traits" or "mixins"), path,
            "smithy.mixin_resource", "A Smithy resource mixin cannot define resource properties.");

    private static bool HasSmithyMembers(string? kind) =>
        kind is "structure" or "union" or "enum" or "intEnum" or "list" or "map";

    private static string[] SmithyMemberSlots(string? kind) => kind switch
    {
        "list" => s_smithyListSlots,
        "map" => s_smithyMapSlots,
        _ => []
    };
}
