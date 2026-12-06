// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    internal readonly record struct ExpandedAuthoredMember(string ObjectPointer, string NodePointer,
        string Name, JsonElement Value, string? ExpandedIri, ActiveContext Context);

    private sealed class ExpansionPropertyBound
    {
        internal long Bytes { get; set; }
        internal long OutsideBytes { get; set; }
    }

    private sealed class ExpansionArrayBound
    {
        internal ExpansionPropertyBound? Owner { get; set; }
        internal long ItemBytes { get; set; }
        internal int EnclosingContainers { get; init; } = 3;
        internal int MinimumBytes { get; init; } = 6;
        internal long OutsideBytes { get; init; }
        internal long ReverseSiblingBytes { get; set; }
        internal long DetachedSiblingBytes { get; init; }
        internal int ItemOverhead { get; init; }
        internal bool IsListItems { get; init; }
        internal bool IsGraphMapBatch { get; init; }
        internal Action<JsonObject, bool, int>? CountGeneratedMapMetadata { get; init; }
    }

    private sealed record CustomMapIndex(string Property, bool IsReference, string? Text, string? Type,
        string? Language, string? Direction);

    private readonly record struct ReverseExpansionDestination(int EnclosingContainers, long OutsideBytes,
        bool ReverseBodyIncludesSeparator, JsonObject? RetainedReverse,
        Func<string, bool, (long Bytes, long Property, bool HasItems)> ForwardBase);

    internal static JsonArray ExpandContextNodes(JsonElement document, Uri documentBase, CapturedContextSource source,
        FederationReadBudget budget, CancellationToken cancellationToken, ActiveContext? initialContext = null,
        List<ExpandedAuthoredMember>? authoredMembers = null, Dictionary<string, JsonObject>? authoredNodes = null,
        Dictionary<JsonObject, string>? generatedIndexes = null, Dictionary<string, ActiveContext>? authoredContexts = null,
        string? authoredPointer = null, bool allowWotFormTemplates = true, HashSet<string>? unresolvedTypePointers = null,
        bool skipOpaqueWoTPayloads = false)
    {
        const string outsideRequestedPointer = "\0";
        cancellationToken.ThrowIfCancellationRequested();
        CheckCapturedContextUris(document, budget, cancellationToken);
        budget.CheckResultBytes(2);
        var result = CreateArray();
        var outputCounter = new ExpansionOutputCounter(budget, cancellationToken);
        ExpansionOutputCounter? detachedKeyCounter = null;
        var measurements = new ExpansionMeasurements(budget, outputCounter, cancellationToken);
        ConditionalWeakTable<JsonObject, ExpansionPropertyBound>? propertyBounds = null;
        ConditionalWeakTable<JsonArray, ExpansionArrayBound>? arrayBounds = null;
        long retainedBytes = 2;
        Expand(document, initialContext ?? new(documentBase), activeProperty: null, result, depth: 0);
        return result;

        bool Expand(JsonElement element, ActiveContext context, string? activeProperty, JsonArray output, int depth,
            bool fromMap = false, bool included = false, string pointer = "",
            ReverseExpansionDestination? reverseDestination = null, string? activeIri = null,
            bool formTarget = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckDepth(depth);
            budget.ChargeWork();
            switch (element.ValueKind)
            {
                case JsonValueKind.Null:
                    return false;
                case JsonValueKind.Array:
                    var listItems = activeProperty is not null &&
                        context.Terms.Mappings.TryGetValue(activeProperty, out var arrayTerm) &&
                        (arrayTerm.Container & ContextContainer.List) != 0;
                    var position = 0;
                    foreach (var item in element.EnumerateArray())
                    {
                        var itemPointer = TrackIndex(pointer, position++);
                        if (listItems && item.ValueKind == JsonValueKind.Array)
                        {
                            budget.ChargeWork(2);
                            var items = CreateTrackedListItems(output);
                            Expand(item, context, activeProperty, items, depth + 1, fromMap, included, itemPointer);
                            AddNode(output, WrapList(items, output));
                        }
                        else
                        {
                            Expand(item, context, activeProperty, output, depth + 1, fromMap, included, itemPointer,
                                activeIri: activeIri, formTarget: formTarget);
                        }
                    }
                    return true;
                case JsonValueKind.Object:
                    return ExpandObject(element, context, activeProperty, output, depth, fromMap, included, pointer,
                        reverseDestination, activeIri, formTarget);
                default:
                    if (included) { throw InvalidIncluded(); }
                    if (activeProperty is null or "@graph") { return false; }
                    budget.ChargeWork(1L + activeProperty.Length);
                    if (context.Terms.Mappings.TryGetValue(activeProperty, out var term) && term.Scope is { } scope)
                    {
                        context = context.ApplyScope(scope, source, budget, propertyScope: true, cancellationToken);
                        context.Terms.Mappings.TryGetValue(activeProperty, out term);
                    }
                    var expanded = ExpandContextValue(element, term, context, budget, cancellationToken, formTarget);
                    budget.ChargeWork(5);
                    if (expanded.Value.ValueKind == JsonValueKind.Undefined)
                    {
                        if (expanded.Id is not { } id) { return false; }
                        CheckScalar(output, identifier: id);
                        var reference = CreateObject();
                        SetText(reference, "@id", id);
                        AddNode(output, reference);
                        return true;
                    }
                    CheckScalar(output, expanded.Value, type: expanded.Type, language: expanded.Language,
                        direction: expanded.Direction);
                    var scalar = CreateObject();
                    SetLiteral(scalar, expanded.Value);
                    if (expanded.Type is { } type) { SetText(scalar, "@type", type); }
                    if (expanded.Language is { } language) { SetText(scalar, "@language", language); }
                    if (expanded.Direction is { } direction) { SetText(scalar, "@direction", direction); }
                    AddNode(output, scalar);
                    return true;
            }
        }

        void CheckDepth(int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.CheckDepth(depth);
            if (depth > budget.Limits.MaxJsonDepth)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "JSON-LD node expansion exceeds the JSON depth bound.");
            }
        }

        bool ExpandObject(JsonElement element, ActiveContext inherited, string? activeProperty, JsonArray output, int depth,
            bool fromMap, bool included, string pointer,
            ReverseExpansionDestination? reverseDestination,
            string? activeIri, bool formTarget)
        {
            var (context, typeContext) = PrepareNodeContext(element, activeProperty, documentBase, inherited, source,
                budget, fromMap, cancellationToken);
            if (authoredContexts is not null && pointer != outsideRequestedPointer)
            {
                budget.ChargeWork(2L + pointer.Length);
                if (!authoredContexts.TryAdd(pointer, context))
                {
                    throw FederationJson.Invalid("A JSON-LD node has more than one context at its authored pointer.");
                }
            }
            var enclosingContainers = reverseDestination?.EnclosingContainers ?? MinimumEnclosingContainers(output);
            var propertyDepth = enclosingContainers + 2;
            var outsideBytes = reverseDestination?.OutsideBytes ?? MinimumBytesBeforeNextItem(output) - 2;
            var node = CreateObject();
            JsonElement valueLiteral = default;
            var seenReverse = false;
            long forwardedBytes = 0;
            long pendingForwardProperty = 0;
            int pendingForwardSeparator = 0;
            JsonArray? unwrappedRootGraph = null;
            long unwrappedRootGraphItemBytes = 0;
            foreach (var (member, name, property, memberDepth, memberContext, objectPointer) in
                EnumerateMembers(element, depth, context, pointer, nested: false))
            {
                PromoteRootGraph();
                var memberPointer = TrackSegment(objectPointer, name);
                if (activeProperty == "@reverse" && IsContextKeyword(property))
                {
                    throw InvalidJsonLd("invalid reverse property map", "A JSON-LD @reverse map cannot contain expanded keywords.");
                }
                if (property == "@id")
                {
                    if (node.ContainsKey("@id"))
                    {
                        throw InvalidJsonLd("colliding keywords", "A JSON-LD node has colliding @id entries.");
                    }
                    var identifier = ExpandIri(ReadKeywordString(member.Value, "@id", "invalid @id value"), memberContext,
                        useVocabulary: false, documentRelative: true);
                    SetAuthoredMetadata("@id", identifier);
                }
                else if (property == "@type")
                {
                    var retainTypes = node["@reverse"] is JsonObject ||
                        propertyBounds is not null && propertyBounds.TryGetValue(node, out _);
                    var types = retainTypes ? GetForwardValues(property, retainKeyword: true) : GetValues(node, property);
                    if (member.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in member.Value.EnumerateArray()) { AddType(item); }
                    }
                    else { AddType(member.Value); }

                    void AddType(JsonElement item)
                    {
                        budget.ChargeWork();
                        var type = ExpandIri(ReadKeywordString(item, "@type", "invalid type value"),
                            ReferenceEquals(memberContext, context) ? typeContext : memberContext,
                            useVocabulary: true, documentRelative: true);
                        if (type is not null)
                        {
                            budget.ChargeWork(1L + type.Length);
                            PromoteRootGraph(retainsWrapper: true);
                            if ((types.Count == 1 || types.Count == 0 && node["@id"] is JsonValue) &&
                                (propertyBounds is null || !propertyBounds.TryGetValue(node, out _)))
                            {
                                TrackRetainedTypes(types);
                            }
                            if (arrayBounds is not null && arrayBounds.TryGetValue(types, out var typeBound))
                            {
                                var previous = outputCounter.ByteCount;
                                outputCounter.ByteCount = CurrentArrayBound(typeBound);
                                try
                                {
                                    if (types.Count != 0) { outputCounter.ReserveBytes(1); }
                                    CountExpansionString(type, outputCounter);
                                }
                                finally
                                {
                                    outputCounter.ByteCount = previous;
                                }
                            }
                            AddNode(types, type);
                        }
                        else if (unresolvedTypePointers is not null && TracksUnresolvedTypeAt(pointer))
                        {
                            // JSON-LD drops this entry; WoT type checks still need to see that it was authored.
                            budget.ChargeWork(1L + pointer.Length);
                            unresolvedTypePointers.Add(pointer);
                        }
                    }

                    void TrackRetainedTypes(JsonArray types)
                    {
                        // Without an identifier, one type can still become a scalar value-object datatype.
                        var previous = outputCounter.ByteCount;
                        outputCounter.ByteCount = outsideBytes;
                        try
                        {
                            outputCounter.ReserveBytes("[{}]"u8.Length);
                            CountExistingTextMetadata(node);
                            outputCounter.ReserveBytes("\"@type\":"u8.Length);
                            measurements.Count(types, enclosingContainers + 1);
                            budget.ChargeWork(2);
                            propertyBounds ??= new();
                            var bound = propertyBounds.GetOrCreateValue(node);
                            bound.OutsideBytes = outsideBytes;
                            bound.Bytes = outputCounter.ByteCount - outsideBytes;
                            TrackPropertyArray(types, propertyDepth, outsideBytes).Owner = bound;
                        }
                        finally
                        {
                            outputCounter.ByteCount = previous;
                        }
                    }
                }
                else if (property is "@graph" or "@included" or "@list" or "@set")
                {
                    if (included && property == "@list") { throw InvalidIncluded(); }
                    if (property == "@list" && activeProperty is null or "@graph") { continue; }
                    if (member.Value.ValueKind == JsonValueKind.Null && property != "@included") { continue; }
                    if (property != "@included" && node.ContainsKey(property))
                    {
                        throw InvalidJsonLd("colliding keywords", "A JSON-LD node has colliding keyword entries.");
                    }
                    var retainedArray = property is "@included" or "@list" ||
                        property == "@graph" && (activeProperty is not null || depth != 0 || node.Count != 0);
                    var values = retainedArray
                        ? GetForwardValues(property, retainKeyword: true)
                        : GetValues(node, property);
                    // @set and a root @graph may unwrap into the containing array.
                    // Only the array delimiters and retained items are guaranteed here.
                    var movable = retainedArray ? null : TrackMovableBatch(values, output);
                    var childProperty = property switch { "@graph" => "@graph", "@included" => null, _ => activeProperty };
                    Expand(member.Value, memberContext, childProperty, values, memberDepth + 1,
                        included: property == "@included" || included && property == "@set", pointer: memberPointer,
                        activeIri: property == "@set" ? activeIri : null, formTarget: property == "@set" && formTarget);
                    if (property == "@graph" && movable is not null)
                    {
                        unwrappedRootGraph = values;
                        unwrappedRootGraphItemBytes = movable.ItemBytes;
                    }
                }
                else if (property == "@index")
                {
                    if (node.ContainsKey(property))
                    {
                        throw FederationJson.Invalid("A JSON-LD node has colliding @index entries.");
                    }
                    SetAuthoredMetadata(property, ReadKeywordString(member.Value, property, "invalid @index value"));
                }
                else if (property == "@value")
                {
                    if (included) { throw InvalidIncluded(); }
                    PromoteRootGraph();
                    if (valueLiteral.ValueKind != JsonValueKind.Undefined)
                    {
                        throw FederationJson.Invalid("A JSON-LD node has colliding @value entries.");
                    }
                    valueLiteral = member.Value;
                }
                else if (property is "@language" or "@direction")
                {
                    if (node.ContainsKey(property))
                    {
                        throw FederationJson.Invalid("A JSON-LD node has colliding language or direction entries.");
                    }
                    var text = ReadKeywordString(member.Value, property,
                        property == "@language" ? "invalid language-tagged string" : "invalid base direction");
                    budget.ChargeWork(1L + text.Length);
                    if (property == "@direction" && text is not ("ltr" or "rtl"))
                    {
                        throw FederationJson.Invalid("A JSON-LD @direction must be ltr or rtl.");
                    }
                    if (node["@graph"] is JsonArray || node["@reverse"] is JsonObject)
                    {
                        SetAuthoredMetadata(property, text);
                    }
                    else
                    {
                        SetText(node, property, text);
                    }
                }
                else if (property == "@reverse")
                {
                    if (seenReverse) { throw FederationJson.Invalid("A JSON-LD node has colliding @reverse entries."); }
                    seenReverse = true;
                    if (member.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw InvalidJsonLd("invalid @reverse value", "A JSON-LD @reverse entry must be an object.");
                    }
                    budget.ChargeWork();
                    var expanded = CreateArray();
                    var (reverseBodyBytes, includesSeparator) = ReverseBodyOutside();
                    Expand(member.Value, memberContext, "@reverse", expanded, memberDepth + 1, pointer: memberPointer,
                        reverseDestination: new ReverseExpansionDestination(enclosingContainers + 1,
                            reverseBodyBytes - 2 + RetainedReversePayloadBytes(), includesSeparator,
                            node["@reverse"] as JsonObject, ForwardBatchBase));
                    var reverse = (JsonObject)expanded[0]!;
                    foreach (var (key, values) in reverse)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (key == "@reverse")
                        {
                            foreach (var (forwardKey, forwardValues) in (JsonObject)values!)
                            {
                                Drain((JsonArray)forwardValues!, GetForwardValues(forwardKey));
                            }
                        }
                        else
                        {
                            AppendReverse(node, key, (JsonArray)values!, fromExplicitReverse: true);
                        }
                    }
                }
                else if (IsContextKeyword(property))
                {
                    throw Unsupported();
                }
                else if (property.IndexOf(':') > 0)
                {
                    // Expand the value normally, but do not index payload contents as WoT members.
                    if (skipOpaqueWoTPayloads && IsOpaqueSchemaPayload(property))
                    {
                        memberPointer = outsideRequestedPointer;
                    }
                    if (memberContext.Terms.Mappings.TryGetValue(name, out var mapping) && mapping.Type == "@json")
                    {
                        if (mapping.Reverse || (mapping.Container & ~ContextContainer.Set) != 0) { throw Unsupported(); }
                        var literal = member.Value;
                        var destination = GetForwardValues(property);
                        CheckScalar(destination, literal, type: "@json");
                        budget.ChargeWork(3);
                        var value = CreateObject();
                        SetLiteral(value, literal);
                        SetText(value, "@type", "@json");
                        AddNode(destination, value);
                        continue;
                    }
                    if (member.Value.ValueKind == JsonValueKind.Null) { continue; }
                    if ((mapping.Container & ContextContainer.Language) != 0 && member.Value.ValueKind == JsonValueKind.Object)
                    {
                        ExpandLanguageMap(member.Value, mapping, memberContext,
                            GetForwardValues(property), memberDepth + 1);
                        continue;
                    }
                    var mapContainer = mapping.Container & (ContextContainer.Index | ContextContainer.Id | ContextContainer.Type);
                    if (mapContainer != 0 && member.Value.ValueKind == JsonValueKind.Object)
                    {
                        budget.ChargeWork();
                        var mapped = mapping.Reverse
                            ? CreateReverseValues(property)
                            : GetForwardValues(property);
                        ExpandMap(member.Value, mapping, mapContainer, memberContext, name, mapped, memberDepth + 1,
                            memberPointer, property);
                        if (mapping.Reverse) { AppendReverse(node, property, mapped); }
                        continue;
                    }
                    if (mapping.Reverse)
                    {
                        budget.ChargeWork();
                        var reversed = CreateReverseValues(property);
                        if (Expand(member.Value, memberContext, name, reversed, memberDepth + 1, pointer: memberPointer))
                        {
                            AppendReverse(node, property, reversed);
                        }
                        continue;
                    }
                    budget.ChargeWork(1L + property.Length);
                    var existing = node[property] as JsonArray;
                    var values = existing ?? CreateArray();
                    if (existing is null)
                    {
                        var siblings = RetainedForwardMemberBytes();
                        if (siblings != 0) { siblings++; }
                        TrackPropertyArray(values, propertyDepth, outsideBytes, siblings + DetachedKeyBytes(property) + 1);
                    }
                    var hasReverseSibling = ApplyForwardSiblingBound(values);
                    if ((mapping.Container & ContextContainer.List) != 0)
                    {
                        budget.ChargeWork(2);
                        // An explicit list object may be moved without an additional wrapper.
                        var items = member.Value.ValueKind == JsonValueKind.Object
                            ? CreateArray() : CreateTrackedListItems(values,
                                retainsEmptyList: member.Value.ValueKind == JsonValueKind.Array);
                        if (member.Value.ValueKind == JsonValueKind.Object)
                        {
                            TrackMovableBatch(items, values);
                        }
                        if (!Expand(member.Value, memberContext, name, items, memberDepth + 1, pointer: memberPointer)) { continue; }
                        if (member.Value.ValueKind == JsonValueKind.Object && items.Count == 1 &&
                            items[0] is JsonObject explicitList && explicitList.ContainsKey("@list"))
                        {
                            Drain(items, values);
                        }
                        else
                        {
                            AddNode(values, WrapList(items, values));
                        }
                    }
                    else if ((mapping.Container & ContextContainer.Graph) != 0 && mapContainer == 0)
                    {
                        budget.ChargeWork();
                        var items = CreateArray();
                        TrackArray(items, propertyDepth + 2, minimumBytes: 2,
                            outsideBytes: MinimumBytesOutsideNextItem(values), itemOverhead: "{\"@graph\":[]}"u8.Length);
                        if (!Expand(member.Value, memberContext, name, items, memberDepth + 1, pointer: memberPointer)) { continue; }
                        for (var index = 0; index < items.Count; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            budget.ChargeWork();
                            if (Take(items, index) is { } item) { AddNode(values, WrapGraph(item, values)); }
                        }
                    }
                    else if (!Expand(member.Value, memberContext, name, values, memberDepth + 1, pointer: memberPointer,
                        activeIri: property, formTarget: allowWotFormTemplates &&
                            activeIri == WotRegistryResolver.ProjectionFormIri &&
                            property == WotRegistryResolver.ProjectionFormTargetIri))
                    {
                        continue;
                    }
                    if (existing is null)
                    {
                        PromoteRootGraph(retainsWrapper: true);
                        if (values.Count == 0 && hasReverseSibling)
                        {
                            budget.CheckResultBytes(CurrentArrayBound(TrackPropertyArray(values)));
                        }
                        SetNode(node, property, values);
                    }
                }
            }

            void SetAuthoredMetadata(string key, string? value)
            {
                if (value is not null)
                {
                    PromoteRootGraph(retainsWrapper: true);
                }
                ExpansionPropertyBound? bound = null;
                propertyBounds?.TryGetValue(node, out bound);
                if (value is not null && node["@reverse"] is JsonObject reverse)
                {
                    var ordinaryBytes = bound?.Bytes ?? (4 + UnboundMemberBytes());
                    var reverseBytes = MeasureReverseProperty(reverse) - (ordinaryBytes == 4 ? 1 : 0);
                    var previous = outputCounter.ByteCount;
                    outputCounter.ByteCount = outsideBytes + ordinaryBytes + reverseBytes;
                    try
                    {
                        CountTextMetadata(key, value);
                    }
                    finally
                    {
                        outputCounter.ByteCount = previous;
                    }
                }
                else if (value is not null && bound is null &&
                    (key == "@id"
                        ? activeProperty is not (null or "@graph") || node["@index"] is JsonValue ||
                            node["@type"] is JsonArray { Count: > 0 }
                        : node["@id"] is JsonValue))
                {
                    // Free-floating identifiers are dropped unless the node also carries metadata.
                    var previous = outputCounter.ByteCount;
                    outputCounter.ByteCount = outsideBytes;
                    try
                    {
                        outputCounter.ReserveBytes("[{}]"u8.Length - 1); // No comma before the first field.
                        CountExistingMetadata(node, key == "@id" ? "@index" : "@id");
                        CountTextMetadata(key, value);
                        if (node["@type"] is JsonArray { Count: > 0 } types)
                        {
                            outputCounter.ReserveBytes(",\"@type\":"u8.Length);
                            measurements.Count(types, enclosingContainers + 1);
                        }
                    }
                    finally
                    {
                        outputCounter.ByteCount = previous;
                    }
                }
                SetText(node, key, value);
            }

            JsonArray GetForwardValues(string key, bool retainKeyword = false)
            {
                PromoteRootGraph(retainsWrapper: true);
                return GetValues(node, key, propertyDepth, outsideBytes, retainKeyword, ForwardSiblingBytes());
            }

            bool ApplyForwardSiblingBound(JsonArray values)
            {
                var siblingBytes = ForwardSiblingBytes();
                if (siblingBytes == 0) { return false; }
                TrackPropertyArray(values).ReverseSiblingBytes = siblingBytes;
                return true;
            }

            long ForwardSiblingBytes()
            {
                if (reverseDestination is { } destination)
                {
                    // Forwarded properties join the parent, not the temporary reverse map.
                    return forwardedBytes == 0 ? 0 : forwardedBytes + (destination.ReverseBodyIncludesSeparator ? 0 : 1);
                }
                return node["@reverse"] is JsonObject reverse ? MeasureReverseProperty(reverse) : 0;
            }

            JsonArray CreateReverseValues(string key)
            {
                var values = CreateArray();
                if (reverseDestination is { } destination)
                {
                    // This term is reversed again by the caller and becomes a forward property.
                    var (bytes, property, hasItems) = destination.ForwardBase(key, forwardedBytes != 0);
                    var prior = (node["@reverse"] as JsonObject)?[key] as JsonArray;
                    pendingForwardProperty = prior is null ? property : 0;
                    pendingForwardSeparator = hasItems || prior is { Count: > 0 } ? 1 : 0;
                    var reverseBytes = ReverseMergeBytes(destination.RetainedReverse);
                    TrackArray(values, propertyDepth - 1, minimumBytes: 2,
                        outsideBytes: bytes + forwardedBytes + pendingForwardProperty + pendingForwardSeparator +
                            reverseBytes - 2);
                    return values;
                }

                long ReverseMergeBytes(JsonObject? retained)
                {
                    if (propertyBounds is null || !propertyBounds.TryGetValue(node, out var body)) { return 0; }
                    if (retained is null) { return body.Bytes - 2 + ",\"@reverse\":"u8.Length; }

                    // The baseline already includes the parent's reverse map. Count only additions.
                    var previous = outputCounter.ByteCount;
                    var hasMembers = retained.Count != 0;
                    outputCounter.ByteCount = 0;
                    try
                    {
                        foreach (var (key, value) in node)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            budget.ChargeWork(1L + key.Length);
                            if (key == "@reverse" || value is not JsonArray additions) { continue; }
                            if (retained[key] is JsonArray existing)
                            {
                                if (additions.Count == 0) { continue; }
                                if (existing.Count != 0) { outputCounter.ReserveBytes(1); }
                                var start = outputCounter.ByteCount;
                                outputCounter.ByteCount = 0;
                                measurements.Count(additions, propertyDepth - 1);
                                outputCounter.ByteCount = start + outputCounter.ByteCount - 2;
                            }
                            else
                            {
                                outputCounter.ReserveBytes(hasMembers ? 2 : 1);
                                CountExpansionString(key, outputCounter);
                                measurements.Count(additions, propertyDepth - 1);
                                hasMembers = true;
                            }
                        }
                        return outputCounter.ByteCount;
                    }
                    finally
                    {
                        outputCounter.ByteCount = previous;
                    }
                }

                TrackArray(values, propertyDepth + 1, minimumBytes: 2, outsideBytes: ReverseBaseBytes(key, addsItems: true) - 2);
                return values;
            }

            (long Bytes, long Property, bool HasItems) ForwardBatchBase(string key, bool hasForwardedProperties)
            {
                var memberBytes = RetainedForwardMemberBytes();
                if (node["@reverse"] is JsonObject reverse)
                {
                    memberBytes += MeasureReverseProperty(reverse) - (memberBytes == 0 ? 1 : 0);
                }
                var bytes = outsideBytes + 4 + memberBytes;
                return node[key] is JsonArray existing
                    ? (bytes, 0, existing.Count != 0)
                    : (bytes, DetachedKeyBytes(key) + (memberBytes != 0 || hasForwardedProperties ? 4 : 3), false);
            }

            long RetainedForwardMemberBytes()
            {
                var bytes = propertyBounds is not null && propertyBounds.TryGetValue(node, out var bound)
                    ? bound.Bytes - 4 : UnboundMemberBytes();
                // Include a provisional graph wrapper only in bounds for children that will retain it.
                return unwrappedRootGraph is null ? bytes
                    : bytes + (bytes == 0 ? 0 : 1) + "\"@graph\":[]"u8.Length + unwrappedRootGraphItemBytes;
            }

            long UnboundMemberBytes()
            {
                var bytes = TextMemberBytes("@id") + TextMemberBytes("@index") +
                    TextMemberBytes("@language") + TextMemberBytes("@direction");
                if (node["@type"] is JsonArray types)
                {
                    bytes += ",\"@type\":[]"u8.Length + Math.Max(0, types.Count - 1);
                    foreach (var type in types)
                    {
                        bytes += DetachedKeyBytes(type!.GetValue<string>());
                    }
                }
                return bytes == 0 ? 0 : bytes - 1;

                long TextMemberBytes(string name) =>
                    node[name] is JsonValue metadata && metadata.TryGetValue<string>(out var value)
                        ? 4L + name.Length + DetachedKeyBytes(value) : 0;
            }

            (long Bytes, bool IncludesSeparator) ReverseBodyOutside()
            {
                var ordinaryBytes = 4 + RetainedForwardMemberBytes();
                var separator = ordinaryBytes > 4;
                return (outsideBytes + ordinaryBytes + "\"@reverse\":"u8.Length + (separator ? 1 : 0), separator);
            }

            long RetainedReversePayloadBytes()
            {
                if (node["@reverse"] is not JsonObject reverse) { return 0; }
                var previous = outputCounter.ByteCount;
                var bytes = 0L;
                try
                {
                    foreach (var (_, values) in reverse)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        outputCounter.ByteCount = 0;
                        measurements.Count(values, enclosingContainers + 2);
                        // Merging an alias can reuse the key and array, but never discards existing items.
                        bytes += outputCounter.ByteCount - 2;
                    }
                    return bytes;
                }
                finally
                {
                    outputCounter.ByteCount = previous;
                }
            }

            long MeasureReverseProperty(JsonObject reverse)
            {
                var previous = outputCounter.ByteCount;
                outputCounter.ByteCount = 0;
                try
                {
                    // A forward sibling guarantees the comma as well as the reverse property itself.
                    outputCounter.ReserveBytes(",\"@reverse\":"u8.Length);
                    measurements.Count(reverse, enclosingContainers + 1);
                    return outputCounter.ByteCount;
                }
                finally
                {
                    outputCounter.ByteCount = previous;
                }
            }

            long ReverseBaseBytes(string key, bool addsItems)
            {
                var previous = outputCounter.ByteCount;
                outputCounter.ByteCount = ReverseBodyOutside().Bytes;
                long baseBytes;
                try
                {
                    if (node["@reverse"] is JsonObject reverse)
                    {
                        measurements.Count(reverse, enclosingContainers + 1);
                        if (reverse[key] is JsonArray existing)
                        {
                            return outputCounter.ByteCount + (addsItems && existing.Count != 0 ? 1 : 0);
                        }
                        if (reverse.Count != 0) { outputCounter.ByteCount++; }
                    }
                    else
                    {
                        outputCounter.ByteCount += 2;
                    }
                    baseBytes = outputCounter.ByteCount;
                }
                finally
                {
                    outputCounter.ByteCount = previous;
                }
                // A detached batch may expand to nothing. Defer checking the optional
                // property bytes until an entry is retained or the caller attaches the array.
                return baseBytes + DetachedKeyBytes(key) + 3;
            }

            void ExpandMap(JsonElement map, ContextIriMapping mapping, ContextContainer container, ActiveContext context,
                string activeProperty, JsonArray output, int depth, string mapPointer, string activeIri)
            {
                CheckDepth(depth);
                foreach (var member in map.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork(2);
                    var name = member.Name;
                    var mapContext = container is ContextContainer.Id or ContextContainer.Type
                        ? context.Previous ?? context : context;
                    budget.ChargeWork(1L + name.Length);
                    if (container == ContextContainer.Type && mapContext.Terms.Mappings.TryGetValue(name, out var term) &&
                        term.Scope is { } scope)
                    {
                        mapContext = mapContext.Apply(scope.Context, scope.Base, source, budget, cancellationToken);
                    }
                    var index = ExpandIri(name, context, useVocabulary: true, documentRelative: false);
                    var values = CreateArray();
                    // This batch is moved into the map's output. Its own array is not retained.
                    var graphMap = (mapping.Container & ContextContainer.Graph) != 0;
                    CustomMapIndex? customIndex = null;
                    var generatedIdResolved = false;
                    string? generatedId = null;
                    var hasGeneratedMetadata = index != "@none" &&
                        (container is ContextContainer.Index or ContextContainer.Id ||
                         container == ContextContainer.Type && index is not null);
                    TrackMovableBatch(values, output, isGraphMapBatch: graphMap,
                        countGeneratedMapMetadata: hasGeneratedMetadata ? CountGeneratedMapMetadata : null);
                    Expand(member.Value, mapContext, activeProperty, values, depth + 1, fromMap: true,
                        pointer: TrackSegment(mapPointer, name), activeIri: mapping.Reverse ? null : activeIri);
                    for (var position = 0; position < values.Count; position++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (Take(values, position) is not JsonObject node)
                        {
                            throw FederationJson.Invalid("A JSON-LD map entry did not expand to an object.");
                        }
                        if (graphMap && NeedsGraphMapWrapper(node))
                        {
                            node = WrapGraph(node, output);
                        }
                        if (index != "@none")
                        {
                            switch (container)
                            {
                                case ContextContainer.Index when mapping.Index is { } indexTerm:
                                    RecordGeneratedIndex(node, AddCustomIndex(node, output,
                                        customIndex ??= ResolveCustomIndex(indexTerm, name, context)));
                                    break;
                                case ContextContainer.Index when !node.ContainsKey("@index"):
                                    CheckMapMetadata(node, output, "@index", name);
                                    SetText(node, "@index", name);
                                    RecordGeneratedIndex(node, "@index");
                                    break;
                                case ContextContainer.Id when !node.ContainsKey("@id"):
                                    RequireNode(node);
                                    var id = ReadGeneratedId();
                                    CheckMapMetadata(node, output, "@id", id);
                                    SetText(node, "@id", id);
                                    break;
                                case ContextContainer.Type when index is not null:
                                    RequireNode(node);
                                    CheckMapMetadata(node, output, "@type", index, array: true);
                                    var types = GetValues(node, "@type");
                                    budget.ChargeWork(2L + types.Count + index.Length);
                                    measurements.Invalidate(types);
                                    types.Insert(0, index);
                                    break;
                            }
                        }
                        AddNode(output, node);
                    }

                    string? ReadGeneratedId()
                    {
                        if (!generatedIdResolved)
                        {
                            generatedId = ExpandIri(name, context, useVocabulary: false, documentRelative: true);
                            generatedIdResolved = true;
                        }
                        return generatedId;
                    }

                    void CountGeneratedMapMetadata(JsonObject node, bool wrapped, int enclosing)
                    {
                        switch (container)
                        {
                            case ContextContainer.Index when mapping.Index is { } term:
                                if (!wrapped) { RequireNode(node); }
                                var generated = customIndex ??= ResolveCustomIndex(term, name, context);
                                CheckCustomIndexDepth(enclosing);
                                CountCustomIndex(node, generated, wrapped);
                                break;
                            case ContextContainer.Index when wrapped || !node.ContainsKey("@index"):
                                CountMapProperty(node, "@index", array: false, wrapped: wrapped);
                                CountMapText(name);
                                break;
                            case ContextContainer.Id when wrapped || !node.ContainsKey("@id"):
                                if (!wrapped) { RequireNode(node); }
                                CountMapProperty(node, "@id", array: false, wrapped: wrapped);
                                CountMapText(ReadGeneratedId());
                                break;
                            case ContextContainer.Type when index is not null:
                                if (!wrapped) { RequireNode(node); }
                                CheckMapTypeDepth(enclosing);
                                CountMapProperty(node, "@type", array: true, wrapped: wrapped);
                                CountMapText(index);
                                break;
                        }
                    }
                }
            }

            void CheckMapTypeDepth(int enclosing)
            {
                if (enclosing + 2 > budget.Limits.MaxJsonDepth)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "The generated JSON-LD map type exceeds the JSON depth bound.");
                }
            }

            void CheckMapMetadata(JsonObject node, JsonArray output, string key, string? value, bool array = false)
            {
                var enclosing = MinimumEnclosingContainers(output);
                if (array) { CheckMapTypeDepth(enclosing); }
                var previous = outputCounter.ByteCount;
                outputCounter.ByteCount = MinimumBytesBeforeNextItem(output);
                try
                {
                    measurements.Count(node, enclosing);
                    CountMapProperty(node, key, array);
                    CountMapText(value);
                }
                finally
                {
                    outputCounter.ByteCount = previous;
                }
            }

            void CountMapProperty(JsonObject node, string key, bool array, bool wrapped = false)
            {
                if (!wrapped && array && node[key] is JsonArray values)
                {
                    if (values.Count != 0) { outputCounter.ReserveBytes(1); }
                    return;
                }
                outputCounter.ReserveBytes(1L + (wrapped || node.Count != 0 ? 1 : 0) + (array ? 2 : 0));
                CountExpansionString(key, outputCounter);
            }

            void CountMapText(string? value)
            {
                if (value is null) { outputCounter.ReserveBytes(4); }
                else { CountExpansionString(value, outputCounter); }
            }

            CustomMapIndex ResolveCustomIndex(string term, string index, ActiveContext context)
            {
                var property = ExpandIri(term, context, useVocabulary: true, documentRelative: false);
                if (property is null || property.IndexOf(':') <= 0)
                {
                    throw FederationJson.Invalid("A JSON-LD custom index property must expand to an IRI.");
                }
                context.Terms.Mappings.TryGetValue(term, out var mapping);
                var reference = mapping.Type is "@id" or "@vocab";
                var text = reference
                    ? ExpandIri(index, context, useVocabulary: mapping.Type == "@vocab", documentRelative: true)
                    : index;
                var type = !reference && mapping.Type != "@none" ? mapping.Type : null;
                var language = !reference && type is null
                    ? mapping.Language.IsSpecified ? mapping.Language.Value : context.Defaults.Language
                    : null;
                var direction = !reference && type is null
                    ? mapping.Direction.IsSpecified ? mapping.Direction.Value : context.Defaults.Direction
                    : null;
                return new(property, reference, text, type, language, direction);
            }

            void CheckCustomIndexDepth(int enclosing)
            {
                if (enclosing + 3 > budget.Limits.MaxJsonDepth)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "The generated JSON-LD custom index exceeds the JSON depth bound.");
                }
            }

            void CountCustomIndex(JsonObject node, CustomMapIndex index, bool wrapped = false)
            {
                CountMapProperty(node, index.Property, array: true, wrapped: wrapped);
                outputCounter.ReserveBytes(index.IsReference ? "{\"@id\":}"u8.Length : "{\"@value\":}"u8.Length);
                CountMapText(index.Text);
                if (index.Type is { } type) { CountTextMetadata("@type", type); }
                if (index.Language is { } language) { CountTextMetadata("@language", language); }
                if (index.Direction is { } direction) { CountTextMetadata("@direction", direction); }
            }

            string AddCustomIndex(JsonObject node, JsonArray output, CustomMapIndex index)
            {
                RequireNode(node);
                var enclosing = MinimumEnclosingContainers(output);
                CheckCustomIndexDepth(enclosing);
                var previous = outputCounter.ByteCount;
                outputCounter.ByteCount = MinimumBytesBeforeNextItem(output);
                try
                {
                    measurements.Count(node, enclosing);
                    CountCustomIndex(node, index);
                }
                finally
                {
                    outputCounter.ByteCount = previous;
                }
                budget.ChargeWork(4);
                var value = CreateObject();
                SetText(value, index.IsReference ? "@id" : "@value", index.Text);
                if (index.Type is { } type) { SetText(value, "@type", type); }
                if (index.Language is { } language) { SetText(value, "@language", language); }
                if (index.Direction is { } direction) { SetText(value, "@direction", direction); }
                var entries = GetValues(node, index.Property);
                budget.ChargeWork(2L + entries.Count);
                ReserveArrayItem(entries, value);
                measurements.Invalidate(entries);
                entries.Insert(0, value);
                return index.Property;
            }

            void RecordGeneratedIndex(JsonObject node, string property)
            {
                if (generatedIndexes is null) { return; }
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(2L + property.Length);
                generatedIndexes[node] = property;
            }

            JsonObject WrapGraph(JsonNode node, JsonArray destination)
            {
                CheckWrapperContent(node, "@graph", destination, singleton: true);
                budget.ChargeWork(2);
                var graph = CreateArray();
                AddNode(graph, node);
                var wrapper = CreateObject();
                SetNode(wrapper, "@graph", graph);
                return wrapper;
            }

            static void RequireNode(JsonObject node)
            {
                if (node.ContainsKey("@value") || node.ContainsKey("@list"))
                {
                    throw InvalidJsonLd("invalid value object", "A JSON-LD map cannot add node properties to a value or list.");
                }
            }

            JsonNode? Take(JsonArray values, int index)
            {
                var value = values[index];
                measurements.Invalidate(values);
                values[index] = null;
                return value;
            }

            void ExpandLanguageMap(JsonElement map, ContextIriMapping mapping, ActiveContext context, JsonArray output, int depth)
            {
                CheckDepth(depth);
                var direction = mapping.Direction.IsSpecified ? mapping.Direction.Value : context.Defaults.Direction;
                foreach (var member in map.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    var name = member.Name;
                    var isNone = ExpandIri(name, context, useVocabulary: true, documentRelative: false) == "@none";
                    if (!isNone && !WotLanguageTag.IsWellFormed(name))
                    {
                        throw FederationJson.Invalid("A captured JSON-LD language map key is not a well-formed language tag.");
                    }
                    var language = isNone ? null : name.ToLowerInvariant();
                    if (member.Value.ValueKind == JsonValueKind.Array)
                    {
                        CheckDepth(depth + 1);
                        foreach (var value in member.Value.EnumerateArray()) { AddValue(value); }
                    }
                    else { AddValue(member.Value); }

                    void AddValue(JsonElement value)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (value.ValueKind == JsonValueKind.Null) { return; }
                        if (value.ValueKind != JsonValueKind.String)
                        {
                            throw InvalidJsonLd("invalid language map value", "A JSON-LD language map value must be a string or null.");
                        }
                        budget.ChargeWork(3);
                        CheckScalar(output, value, language: language, direction: direction);
                        var literal = CreateObject();
                        SetLiteral(literal, value);
                        if (language is not null) { SetText(literal, "@language", language); }
                        if (direction is not null) { SetText(literal, "@direction", direction); }
                        AddNode(output, literal);
                    }
                }
            }

            void AppendReverse(JsonObject node, string key, JsonArray values, bool fromExplicitReverse = false)
            {
                foreach (var value in values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (value is not JsonObject target || target.ContainsKey("@value") || target.ContainsKey("@list"))
                    {
                        throw InvalidJsonLd("invalid reverse property value",
                            "A JSON-LD reverse property must reference a node, not a value or list.");
                    }
                }
                var retainsRootGraph = unwrappedRootGraph is not null;
                if (retainsRootGraph)
                {
                    PromoteRootGraph(retainsWrapper: true);
                }
                if (reverseDestination is not null && arrayBounds?.TryGetValue(values, out var forwardBound) == true)
                {
                    var separator = values.Count == 0 ? 0 : pendingForwardSeparator;
                    budget.CheckResultBytes(CurrentArrayBound(forwardBound) - pendingForwardSeparator + separator);
                    forwardedBytes += pendingForwardProperty + separator + forwardBound.ItemBytes;
                }
                else if (fromExplicitReverse || retainsRootGraph)
                {
                    var previous = outputCounter.ByteCount;
                    outputCounter.ByteCount = ReverseBaseBytes(key, values.Count != 0);
                    try
                    {
                        budget.CheckResultBytes(outputCounter.ByteCount);
                        var separator = false;
                        foreach (var value in values)
                        {
                            if (separator) { outputCounter.ReserveBytes(1); }
                            measurements.Count(value, propertyDepth + 1);
                            separator = true;
                        }
                    }
                    finally
                    {
                        outputCounter.ByteCount = previous;
                    }
                }
                else if (values.Count == 0 && activeProperty != "@reverse" &&
                    (node["@reverse"] as JsonObject)?[key] is null &&
                    arrayBounds is not null && arrayBounds.TryGetValue(values, out var bound))
                {
                    budget.CheckResultBytes(CurrentArrayBound(bound));
                }
                if (node["@reverse"] is not JsonObject reverse)
                {
                    budget.ChargeWork();
                    reverse = CreateObject();
                    SetNode(node, "@reverse", reverse);
                }
                Drain(values, GetValues(reverse, key));
            }

            if (valueLiteral.ValueKind != JsonValueKind.Undefined)
            {
                return AddValueObject(node, valueLiteral, activeProperty, output);
            }
            if (node.Count == 1 && node.ContainsKey("@language")) { return false; }
            if (node["@set"] is JsonArray set)
            {
                if (node.Count > (node.ContainsKey("@index") ? 2 : 1))
                {
                    throw InvalidJsonLd("invalid set or list object", "A JSON-LD @set object can only also contain @index.");
                }
                Drain(set, output);
                return true;
            }
            if (node.ContainsKey("@list") && node.Count > (node.ContainsKey("@index") ? 2 : 1))
            {
                throw InvalidJsonLd("invalid set or list object", "A JSON-LD @list object can only also contain @index.");
            }
            if (activeProperty is null && depth == 0 && node.Count == 1 && node["@graph"] is JsonArray graph)
            {
                Drain(graph, output);
                return true;
            }
            if (activeProperty is not (null or "@graph") || node.Count > 1 || node.Count == 1 && !node.ContainsKey("@id"))
            {
                AddNode(output, node);
                if (authoredNodes is not null && MatchesAuthoredPointer(pointer))
                {
                    budget.ChargeWork(2L + pointer.Length);
                    if (!authoredNodes.TryAdd(pointer, node))
                    {
                        throw FederationJson.Invalid("A JSON-LD node has more than one expansion at its authored pointer.");
                    }
                }
                return true;
            }
            return false;

            void PromoteRootGraph(bool retainsWrapper = false)
            {
                if (unwrappedRootGraph is not { } graph || !retainsWrapper && node.Count <= 1) { return; }
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(2);
                propertyBounds ??= new();
                var bound = propertyBounds.GetOrCreateValue(node);
                var previous = outputCounter.ByteCount;
                outputCounter.ByteCount = outsideBytes + (bound.Bytes == 0 ? 4 : bound.Bytes);
                try
                {
                    if (bound.Bytes == 0)
                    {
                        CountExistingTextMetadata(node);
                        CountExistingTypes(node, bound, enclosingContainers + 1, outsideBytes);
                    }
                    else
                    {
                        outputCounter.ReserveBytes(1);
                    }
                    outputCounter.ReserveBytes("\"@graph\":"u8.Length);
                    measurements.Count(graph, enclosingContainers + 1);
                    bound.Bytes = outputCounter.ByteCount - outsideBytes;
                    bound.OutsideBytes = outsideBytes;
                    unwrappedRootGraph = null;
                }
                finally
                {
                    outputCounter.ByteCount = previous;
                }
            }

            IEnumerable<(JsonProperty Member, string Name, string Property, int Depth, ActiveContext Context, string Pointer)> EnumerateMembers(
                JsonElement current, int level, ActiveContext currentContext, string currentPointer, bool nested)
            {
                CheckDepth(level);
                List<(JsonElement Value, ContextScope? Scope, string Pointer)>? nests = null;
                var collectMembers = authoredMembers is not null && MatchesAuthoredPointer(currentPointer);
                foreach (var member in current.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (member.NameEquals("@context"u8)) { continue; }
                    var name = member.Name;
                    var property = ExpandIri(name, currentContext, useVocabulary: true, documentRelative: false);
                    if (collectMembers)
                    {
                        budget.ChargeWork(2L + currentPointer.Length + name.Length + (property?.Length ?? 0));
                        authoredMembers!.Add(new(currentPointer, pointer, name, member.Value, property, currentContext));
                    }
                    if (property is null) { continue; }
                    if (nested && property == "@value")
                    {
                        throw InvalidJsonLd("invalid @nest value", "A JSON-LD @nest object cannot contain a value entry.");
                    }
                    if (property == "@nest" && activeProperty != "@reverse")
                    {
                        budget.ChargeWork();
                        currentContext.Terms.Mappings.TryGetValue(name, out var nestTerm);
                        (nests ??= []).Add((member.Value, nestTerm.Scope, TrackSegment(currentPointer, name)));
                    }
                    else
                    {
                        yield return (member, name, property, level, currentContext, currentPointer);
                    }
                }
                if (nests is null) { yield break; }
                foreach (var (nest, scope, nestPointer) in nests)
                {
                    var nestedContext = scope is { } scoped
                        ? currentContext.ApplyScope(scoped, source, budget, propertyScope: true, cancellationToken)
                        : currentContext;
                    if (nest.ValueKind == JsonValueKind.Array)
                    {
                        CheckDepth(level + 1);
                        var position = 0;
                        foreach (var item in nest.EnumerateArray())
                        {
                            foreach (var member in Unfold(item, level + 2, nestedContext, TrackIndex(nestPointer, position++)))
                            {
                                yield return member;
                            }
                        }
                    }
                    else
                    {
                        foreach (var member in Unfold(nest, level + 1, nestedContext, nestPointer)) { yield return member; }
                    }
                }
            }

            IEnumerable<(JsonProperty Member, string Name, string Property, int Depth, ActiveContext Context, string Pointer)> Unfold(
                JsonElement value, int level, ActiveContext nestedContext, string nestedPointer)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (value.ValueKind != JsonValueKind.Object)
                {
                    throw InvalidJsonLd("invalid @nest value", "A JSON-LD @nest entry must contain an object or an array of objects.");
                }
                return EnumerateMembers(value, level, nestedContext, nestedPointer, nested: true);
            }

        }

        bool MatchesAuthoredPointer(string pointer)
        {
            if (pointer == outsideRequestedPointer) { return false; }
            if (authoredPointer is null) { return true; }
            budget.ChargeWork(1L + Math.Min(authoredPointer.Length, pointer.Length));
            return pointer == authoredPointer;
        }

        bool TracksUnresolvedTypeAt(string pointer)
        {
            if (MatchesAuthoredPointer(pointer)) { return true; }
            // A member written inside @nest still belongs to the enclosing expanded node.
            return authoredMembers is not null && pointer != outsideRequestedPointer && authoredPointer is not null &&
                pointer.Length < authoredPointer.Length && authoredPointer[pointer.Length] == '/' &&
                authoredPointer.StartsWith(pointer, StringComparison.Ordinal);
        }

        string TrackSegment(string pointer, string segment)
        {
            if (authoredMembers is null && authoredNodes is null && authoredContexts is null) { return ""; }
            if (pointer == outsideRequestedPointer) { return outsideRequestedPointer; }
            if (authoredPointer is null || authoredContexts is not null)
            {
                return AppendPointer(pointer, segment, budget, cancellationToken);
            }
            if (pointer.Length >= authoredPointer.Length || authoredPointer[pointer.Length] != '/')
            {
                return outsideRequestedPointer;
            }

            var remaining = authoredPointer.AsSpan(pointer.Length + 1);
            budget.ChargeWork(1L + segment.Length);
            foreach (var character in segment)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (character is '~' or '/')
                {
                    if (remaining.Length < 2 || remaining[0] != '~' || remaining[1] != (character == '~' ? '0' : '1'))
                    {
                        return outsideRequestedPointer;
                    }
                    remaining = remaining[2..];
                }
                else
                {
                    if (remaining.IsEmpty || remaining[0] != character) { return outsideRequestedPointer; }
                    remaining = remaining[1..];
                }
            }
            if (!remaining.IsEmpty && remaining[0] != '/') { return outsideRequestedPointer; }
            var length = authoredPointer.Length - remaining.Length;
            budget.ChargeWork(length);
            return authoredPointer[..length];
        }

        string TrackIndex(string pointer, int index)
        {
            if (authoredMembers is null && authoredNodes is null && authoredContexts is null) { return ""; }
            if (pointer == outsideRequestedPointer ||
                authoredContexts is null && authoredPointer is not null && pointer.Length >= authoredPointer.Length)
            {
                return outsideRequestedPointer;
            }
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(11);
            return TrackSegment(pointer, index.ToString(CultureInfo.InvariantCulture));
        }

        bool AddValueObject(JsonObject node, JsonElement literal, string? activeProperty, JsonArray output)
        {
            foreach (var (key, _) in node)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (key is not ("@type" or "@language" or "@direction" or "@index"))
                {
                    throw InvalidJsonLd("invalid value object", "A JSON-LD value object contains a node property.");
                }
            }

            var language = node.ContainsKey("@language");
            var direction = node.ContainsKey("@direction");
            string? type = null;
            if (node["@type"] is JsonArray types)
            {
                if (language || direction)
                {
                    throw InvalidJsonLd("invalid value object", "A typed JSON-LD value cannot have a language or direction.");
                }
                if (types.Count != 1)
                {
                    throw InvalidJsonLd("invalid typed value", "A typed JSON-LD value requires one type.");
                }
                type = types[0]!.GetValue<string>();
                budget.ChargeWork(1L + type.Length);
                if (type != "@json" && (!UriSyntax.IsInternationalizedReference(type, out var absolute) || !absolute))
                {
                    throw InvalidJsonLd("invalid typed value", "A JSON-LD value datatype must be an absolute IRI or @json.");
                }
            }
            var json = type == "@json";
            if (!json && literal.ValueKind == JsonValueKind.Null) { return false; }
            if (!json && literal.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                throw InvalidJsonLd("invalid value object value", "A JSON-LD value must be scalar unless its type is @json.");
            }
            if (language && literal.ValueKind != JsonValueKind.String)
            {
                throw InvalidJsonLd("invalid language-tagged value", "A JSON-LD language-tagged value must be a string.");
            }
            if (activeProperty is null or "@graph") { return false; }

            CheckScalar(output, literal, type: type, language: node["@language"]?.GetValue<string>(),
                direction: node["@direction"]?.GetValue<string>(), index: node["@index"]?.GetValue<string>());
            if (type is not null) { SetText(node, "@type", type); }
            SetLiteral(node, literal);
            AddNode(output, node);
            return true;
        }

        void CheckScalar(JsonArray destination, JsonElement literal = default, string? identifier = null,
            string? type = null, string? language = null, string? direction = null, string? index = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previous = outputCounter.ByteCount;
            var bytesOutside = MinimumBytesBeforeNextItem(destination);
            var start = Math.Max(previous, bytesOutside);
            outputCounter.ByteCount = start;
            try
            {
                var depth = Math.Max(4, MinimumEnclosingContainers(destination) + 1);
                if (identifier is not null)
                {
                    if (depth > budget.Limits.MaxJsonDepth)
                    {
                        throw new FederationException(FederationErrorCode.LimitExceeded,
                            "The expanded JSON-LD identifier exceeds the JSON depth bound.");
                    }
                    outputCounter.ReserveBytes("{\"@id\":}"u8.Length);
                    CountExpansionString(identifier, outputCounter);
                }
                else
                {
                    if (type is not null) { CountTextMetadata("@type", type); }
                    if (language is not null) { CountTextMetadata("@language", language); }
                    if (direction is not null) { CountTextMetadata("@direction", direction); }
                    if (index is not null) { CountTextMetadata("@index", index); }
                    CheckExpansionLiteral(literal, budget, outputCounter, cancellationToken, wrapperDepth: depth);
                }
                previous += outputCounter.ByteCount - start;
            }
            finally
            {
                outputCounter.ByteCount = previous;
            }
        }

        void Drain(JsonArray values, JsonArray output)
        {
            for (var index = 0; index < values.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (values[index] is not { } value) { continue; }
                measurements.Invalidate(values);
                values[index] = null;
                AddNode(output, value);
            }
        }

        JsonArray GetValues(JsonObject node, string key, int enclosingContainers = 3, long outsideBytes = 0,
            bool retainKeyword = false, long reverseSiblingBytes = 0)
        {
            budget.ChargeWork(1L + key.Length);
            if (node[key] is JsonArray array)
            {
                if (reverseSiblingBytes != 0)
                {
                    var existing = TrackPropertyArray(array, enclosingContainers, outsideBytes);
                    existing.ReverseSiblingBytes = reverseSiblingBytes;
                    budget.CheckResultBytes(CurrentArrayBound(existing));
                }
                return array;
            }
            budget.ChargeWork(2L + key.Length);
            var retained = retainKeyword || !IsContextKeyword(key);
            var owner = retained && !node.ContainsKey(key)
                ? ReservePropertyArray(node, key, enclosingContainers, outsideBytes, 0, reverseSiblingBytes)
                : null;
            var values = CreateArray();
            if (retained)
            {
                var bound = TrackPropertyArray(values, enclosingContainers, outsideBytes);
                bound.Owner = owner;
                bound.ReverseSiblingBytes = reverseSiblingBytes;
            }
            measurements.Invalidate(node);
            node[key] = values;
            return values;
        }

        string? ExpandIri(string value, ActiveContext context, bool useVocabulary, bool documentRelative) =>
            ExpandContextIri(value, context.Terms.Mappings, context.Terms.Vocabulary, context.Defaults.Base,
                useVocabulary, documentRelative, budget, cancellationToken);

        static string ReadKeywordString(JsonElement element, string keyword, string diagnostic) =>
            element.ValueKind == JsonValueKind.String ? element.GetString()! :
                throw InvalidJsonLd(diagnostic, $"A JSON-LD {keyword} entry requires a string.");

        void AddNode(JsonArray output, JsonNode node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReferenceEquals(output, result))
            {
                var preflightBytes = outputCounter.ByteCount;
                outputCounter.ByteCount = retainedBytes;
                if (result.Count != 0) { outputCounter.ReserveBytes(1); }
                measurements.Count(node, enclosingContainers: 1);
                retainedBytes = outputCounter.ByteCount;
                outputCounter.ByteCount = preflightBytes;
            }
            budget.ChargeWork(2);
            ReserveArrayItem(output, node);
            measurements.Invalidate(output);
            output.Add(node);
        }

        JsonArray CreateArray()
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            return new JsonArray();
        }

        JsonObject CreateObject()
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            return new JsonObject();
        }

        void SetNode(JsonObject node, string key, JsonNode value, bool retainKeyword = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(2L + key.Length);
            if (value is JsonArray array && (retainKeyword || !IsContextKeyword(key)) && !node.ContainsKey(key))
            {
                var arrayBound = TrackPropertyArray(array);
                arrayBound.Owner = ReservePropertyArray(node, key, arrayBound.EnclosingContainers, arrayBound.OutsideBytes,
                    arrayBound.ItemBytes, arrayBound.ReverseSiblingBytes);
            }
            measurements.Invalidate(node);
            node[key] = value;
        }

        ExpansionPropertyBound ReservePropertyArray(JsonObject node, string key, int enclosingContainers,
            long outsideBytes, long itemBytes, long reverseSiblingBytes)
        {
            if (enclosingContainers > budget.Limits.MaxJsonDepth)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The expanded JSON-LD output exceeds the JSON depth bound.");
            }
            var previous = outputCounter.ByteCount;
            budget.ChargeWork(2);
            propertyBounds ??= new();
            var owner = propertyBounds.GetOrCreateValue(node);
            var contextBytes = outsideBytes + reverseSiblingBytes;
            outputCounter.ByteCount = contextBytes + (owner.Bytes == 0 ? 4 : owner.Bytes);
            try
            {
                outputCounter.ReserveBytes((owner.Bytes == 0 ? 3 : 4) + itemBytes);
                CountExpansionString(key, outputCounter);
                if (owner.Bytes == 0)
                {
                    CountExistingTextMetadata(node);
                    CountExistingTypes(node, owner, enclosingContainers - 1, outsideBytes);
                    owner.OutsideBytes = outsideBytes;
                }
                owner.Bytes = outputCounter.ByteCount - contextBytes;
                return owner;
            }
            finally
            {
                outputCounter.ByteCount = previous;
            }
        }

        ExpansionArrayBound TrackPropertyArray(JsonArray array, int enclosingContainers = 3, long outsideBytes = 0,
            long detachedSiblingBytes = 0)
        {
            return TrackArray(array, enclosingContainers, minimumBytes: 6, outsideBytes, detachedSiblingBytes);
        }

        JsonArray CreateTrackedListItems(JsonArray destination, bool retainsEmptyList = true)
        {
            var listDepth = retainsEmptyList ? CheckListWrapperDepth(destination) : MinimumEnclosingContainers(destination) + 2;
            // The destination bound already includes its array delimiters. Use
            // two placeholder bytes here to replace the document delimiters
            // omitted by MinimumBytesOutsideNextItem, then add the list itself.
            var emptyListBytes = """[{"@list":[]}]"""u8.Length;
            var outsideBytes = MinimumBytesBeforeNextItem(destination) - 2;
            // A scalar can expand away; in that case there is no list to charge.
            if (retainsEmptyList) { budget.CheckResultBytes(outsideBytes + emptyListBytes); }
            var items = CreateArray();
            TrackArray(items, listDepth,
                minimumBytes: emptyListBytes, outsideBytes: outsideBytes, isListItems: true);
            return items;
        }

        static bool NeedsGraphMapWrapper(JsonObject node) =>
            !node.ContainsKey("@graph") || node.Any(static entry => entry.Key is not ("@graph" or "@id" or "@index"));

        ExpansionArrayBound TrackMovableBatch(JsonArray batch, JsonArray destination, bool isGraphMapBatch = false,
            Action<JsonObject, bool, int>? countGeneratedMapMetadata = null)
        {
            ExpansionArrayBound? destinationBound = null;
            arrayBounds?.TryGetValue(destination, out destinationBound);
            return TrackArray(batch, MinimumEnclosingContainers(destination), minimumBytes: 2,
                outsideBytes: MinimumBytesOutsideNextItem(destination), itemOverhead: NextItemOverhead(destination),
                isGraphMapBatch: isGraphMapBatch || destinationBound?.IsGraphMapBatch == true,
                countGeneratedMapMetadata: countGeneratedMapMetadata ?? destinationBound?.CountGeneratedMapMetadata);
        }

        ExpansionArrayBound TrackArray(JsonArray items, int enclosingContainers, int minimumBytes, long outsideBytes = 0,
            long detachedSiblingBytes = 0, bool isListItems = false, int itemOverhead = 0, bool isGraphMapBatch = false,
            Action<JsonObject, bool, int>? countGeneratedMapMetadata = null)
        {
            budget.ChargeWork(2);
            arrayBounds ??= new();
            if (arrayBounds.TryGetValue(items, out var bound)) { return bound; }
            bound = new()
            {
                EnclosingContainers = enclosingContainers,
                MinimumBytes = minimumBytes,
                OutsideBytes = outsideBytes,
                DetachedSiblingBytes = detachedSiblingBytes,
                IsListItems = isListItems,
                ItemOverhead = itemOverhead,
                IsGraphMapBatch = isGraphMapBatch,
                CountGeneratedMapMetadata = countGeneratedMapMetadata
            };
            arrayBounds.Add(items, bound);
            return bound;
        }

        int MinimumEnclosingContainers(JsonArray output) =>
            arrayBounds is not null && arrayBounds.TryGetValue(output, out var bound) ? bound.EnclosingContainers : 1;

        long DetachedKeyBytes(string key)
        {
            detachedKeyCounter ??= new(budget, cancellationToken, int.MaxValue);
            detachedKeyCounter.ByteCount = 0;
            CountExpansionString(key, detachedKeyCounter);
            return detachedKeyCounter.ByteCount;
        }

        long MinimumBytesOutsideNextItem(JsonArray output)
        {
            long bytes;
            if (ReferenceEquals(output, result))
            {
                bytes = retainedBytes;
            }
            else if (arrayBounds is not null && arrayBounds.TryGetValue(output, out var bound))
            {
                bytes = CurrentArrayBound(bound);
            }
            else { return 0; }

            // Nested node bounds already include two bytes for the document array.
            return bytes - 2 + (output.Count == 0 ? 0 : 1);
        }

        long MinimumBytesBeforeNextItem(JsonArray output) =>
            MinimumBytesOutsideNextItem(output) + 2 + NextItemOverhead(output);

        int NextItemOverhead(JsonArray output) =>
            arrayBounds is not null && arrayBounds.TryGetValue(output, out var bound) ? bound.ItemOverhead : 0;

        void ReserveArrayItem(JsonArray array, JsonNode value)
        {
            if (arrayBounds is null) { return; }
            budget.ChargeWork();
            if (!arrayBounds.TryGetValue(array, out var bound)) { return; }
            // Count the completed child before insertion. Temporary arrays used to
            // unwrap or move values do not own any retained output.
            var preflightBytes = outputCounter.ByteCount;
            var previous = CurrentArrayBound(bound);
            outputCounter.ByteCount = previous;
            try
            {
                if (array.Count != 0) { outputCounter.ReserveBytes(1); }
                if (bound.ItemOverhead != 0) { outputCounter.ReserveBytes(bound.ItemOverhead); }
                var enclosingContainers = bound.EnclosingContainers;
                if (value is JsonObject node)
                {
                    var wrapsGraph = bound.IsGraphMapBatch && NeedsGraphMapWrapper(node);
                    if (wrapsGraph)
                    {
                        outputCounter.ReserveBytes("""{"@graph":[]}"""u8.Length);
                        enclosingContainers += 2;
                    }
                    bound.CountGeneratedMapMetadata?.Invoke(node, wrapsGraph, bound.EnclosingContainers);
                }
                measurements.Count(value, enclosingContainers);
                bound.ItemBytes += outputCounter.ByteCount - previous;
                if (bound.Owner is { } owner) { owner.Bytes += outputCounter.ByteCount - previous; }
            }
            finally
            {
                outputCounter.ByteCount = preflightBytes;
            }
        }

        static long CurrentArrayBound(ExpansionArrayBound bound) =>
            bound.OutsideBytes + bound.ReverseSiblingBytes +
            (bound.Owner?.Bytes ?? (bound.MinimumBytes + bound.DetachedSiblingBytes + bound.ItemBytes));

        void SetText(JsonObject node, string key, string? value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(3L + key.Length + (value?.Length ?? 0));
            if (key is "@id" or "@index" or "@language" or "@direction" &&
                value is not null && !node.ContainsKey(key) &&
                propertyBounds is not null && propertyBounds.TryGetValue(node, out var bound))
            {
                // This metadata is retained once the object has an ordinary property.
                var preflightBytes = outputCounter.ByteCount;
                outputCounter.ByteCount = bound.OutsideBytes + bound.Bytes;
                try
                {
                    CountTextMetadata(key, value);
                    bound.Bytes = outputCounter.ByteCount - bound.OutsideBytes;
                }
                finally
                {
                    outputCounter.ByteCount = preflightBytes;
                }
            }
            measurements.Invalidate(node);
            node[key] = value;
        }

        void CountExistingTextMetadata(JsonObject node)
        {
            CountExistingMetadata(node, "@id");
            CountExistingMetadata(node, "@index");
            CountExistingMetadata(node, "@language");
            CountExistingMetadata(node, "@direction");
        }

        void CountExistingMetadata(JsonObject node, string key)
        {
            if (node[key] is JsonValue metadata && metadata.TryGetValue<string>(out var value))
            {
                CountTextMetadata(key, value);
            }
        }

        void CountExistingTypes(JsonObject node, ExpansionPropertyBound owner, int enclosingContainers, long outsideBytes)
        {
            if (node["@type"] is not JsonArray types) { return; }
            outputCounter.ReserveBytes(",\"@type\":"u8.Length);
            measurements.Count(types, enclosingContainers);
            TrackPropertyArray(types, enclosingContainers + 1, outsideBytes).Owner = owner;
        }

        void CountTextMetadata(string key, string value)
        {
            // Comma, quoted ASCII keyword, and colon.
            outputCounter.ReserveBytes(4L + key.Length);
            CountExpansionString(value, outputCounter);
        }

        void SetLiteral(JsonObject node, JsonElement value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(9);
            measurements.Invalidate(node);
            node["@value"] = MaterializeLiteral(value);
        }

        int CheckListWrapperDepth(JsonArray destination)
        {
            var listDepth = MinimumEnclosingContainers(destination) + 2;
            if (listDepth > budget.Limits.MaxJsonDepth)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The expanded JSON-LD list wrapper exceeds the JSON depth bound.");
            }
            return listDepth;
        }

        JsonObject WrapList(JsonArray items, JsonArray destination)
        {
            CheckListWrapperDepth(destination);
            if (arrayBounds is not null && arrayBounds.TryGetValue(items, out var bound) && bound.IsListItems)
            {
                // Every appended item was already measured against this wrapper.
                budget.CheckResultBytes(CurrentArrayBound(bound));
            }
            else
            {
                CheckWrapperContent(items, "@list", destination, singleton: false);
            }
            var wrapper = CreateObject();
            SetNode(wrapper, "@list", items);
            return wrapper;
        }

        void CheckWrapperContent(JsonNode value, string key, JsonArray destination, bool singleton)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var preflightBytes = outputCounter.ByteCount;
            outputCounter.ByteCount = MinimumBytesBeforeNextItem(destination);
            try
            {
                // Object delimiters, quoted keyword, colon, and (for a singleton) new array delimiters.
                outputCounter.ReserveBytes(5L + key.Length + (singleton ? 2 : 0));
                measurements.Count(value, MinimumEnclosingContainers(destination) + (singleton ? 2 : 1));
            }
            finally
            {
                outputCounter.ByteCount = preflightBytes;
            }
        }

        static FederationException InvalidIncluded() =>
            InvalidJsonLd("invalid @included value", "A JSON-LD @included entry must contain node objects, not scalars, values or lists.");

        static JsonNode? MaterializeLiteral(JsonElement literal) => literal.ValueKind switch
        {
            JsonValueKind.Object => JsonObject.Create(literal),
            JsonValueKind.Array => JsonArray.Create(literal),
            _ => JsonValue.Create(literal)
        };

        static FederationException Unsupported() => new(FederationErrorCode.UnsupportedOperation,
            "The replacement JSON-LD node expansion does not yet support this keyword or term mapping.");
    }

    private static FederationException InvalidJsonLd(string diagnostic, string message) =>
        new(FederationErrorCode.InvalidPackage, message, diagnostic);
}
