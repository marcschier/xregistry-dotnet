// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    /// <summary>Prepares qualified security schemes for a specific output map and its captured context.</summary>
    /// <remarks>The output map must contain the original, unmodified definitions under their qualified names.
    /// The result contains only the supplied schemes. It does not validate executable security or contact endpoints.</remarks>
    public static ValueTask<RegistryJson> RelocateProjectionSecurityDefinitionsAsync(
        IReadOnlyList<WotProjectionFormSecurityScheme> schemes, FederationDocument output, Uri outputUri, string outputMapPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        RelocateProjectionSecurityDefinitionsCoreAsync(schemes, output, outputUri, outputMapPointer, capturedContexts,
            budget, cancellationToken);

    private static async ValueTask<RegistryJson> RelocateProjectionSecurityDefinitionsCoreAsync(
        IReadOnlyList<WotProjectionFormSecurityScheme> schemes, FederationDocument output, Uri outputUri, string outputMapPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schemes);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(outputUri);
        ArgumentNullException.ThrowIfNull(outputMapPointer);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        var limits = new RegistryJsonLimits { MaxBytes = readBudget.Limits.MaxResultBytes, MaxDepth = readBudget.Limits.MaxJsonDepth };
        var names = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new BoundedJsonBufferWriter(limits.MaxBytes);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = 256 });
        try
        {
            writer.WriteStartObject();
            foreach (var scheme in schemes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(scheme);
                readBudget.ChargeWork(1L + scheme.Name.Length);
                if (!names.Add(scheme.Name))
                {
                    throw FederationJson.Invalid("Two qualified security definitions claim the same output name.");
                }
                if (scheme.Origin is not { AuthoredPointer: { } pointer } origin)
                {
                    throw new ArgumentException("Each security scheme must retain its captured authoring location.", nameof(schemes));
                }
                FederationJson.RequireObject(scheme.Definition);
                var selection = new WotProjectionAffordanceSelection(origin.Owner, pointer, "securityDefinitions",
                    scheme.Name, scheme.AuthoredDefinition, null, null, [])
                { DefinitionDocumentUri = origin.DocumentUri };
                var destination = AppendPointer(outputMapPointer, scheme.Name, readBudget, cancellationToken);
                var relocated = (await RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, destination,
                    capturedContexts, DefinitionAnnotations.None, readBudget, cancellationToken).ConfigureAwait(false)).RootElement;
                FederationJson.CountWork(scheme.Definition, readBudget, cancellationToken);
                writer.WriteStartObject(scheme.Name);
                if (relocated.TryGetProperty("@context", out var context))
                {
                    writer.WritePropertyName("@context");
                    context.WriteTo(writer);
                }
                foreach (var member in scheme.Definition.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    if (member.Name != "@context") { member.WriteTo(writer); }
                }
                writer.WriteEndObject();
                writer.Flush();
                readBudget.CheckResultBytes(writer.BytesCommitted + 1); // Closing map delimiter.
            }
            writer.WriteEndObject();
            writer.Flush();
            return RegistryJson.Parse(buffer.WrittenSpan, limits);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The relocated security definitions exceed the result budget.", innerException: exception);
        }
        finally
        {
            writer.Reset();
        }
    }

    /// <summary>Prepares a copied definition whose JSON-LD meaning survives relocation to the supplied output location.</summary>
    /// <remarks>The output location must already contain a copy of the source definition. If it expands
    /// differently, this tries an isolated copy of the source document and captured affordance-map context,
    /// then checks the expansion again. Other scoped context recovery may be unsupported. No context is fetched.</remarks>
    public static ValueTask<RegistryJson> RelocateProjectionDefinitionContextAsync(
        WotProjectionAffordanceSelection selection,
        FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.None, budget ?? new(), cancellationToken);

    /// <summary>Relocates an unchanged definition and adds its selector classes without changing other expanded facts.</summary>
    /// <remarks>Other annotation kinds, routing and ordinary TD/TM validation are separate steps.</remarks>
    public static ValueTask<RegistryJson> ApplyProjectionTypeAnnotationsAsync(WotProjectionAffordanceSelection selection,
        FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.Types, budget ?? new(), cancellationToken);

    /// <summary>Relocates an unchanged definition and adds nonconflicting vendor selector annotations.</summary>
    /// <remarks>Rejects annotation additions that would change existing expanded facts or cannot retain
    /// the annotation's original expanded meaning. Other annotation kinds are not applied.</remarks>
    public static ValueTask<RegistryJson> ApplyProjectionVendorAnnotationsAsync(WotProjectionAffordanceSelection selection,
        FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.Vendor, budget ?? new(), cancellationToken);

    /// <summary>Relocates a definition and applies title and description annotations, outermost layer last.</summary>
    /// <remarks>Language maps merge by language tag. A value that cannot retain its authored expanded meaning is rejected.</remarks>
    public static ValueTask<RegistryJson> ApplyProjectionPresentationAnnotationsAsync(WotProjectionAffordanceSelection selection,
        FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.Presentation, budget ?? new(), cancellationToken);

    /// <summary>Relocates a definition and applies its type, vendor and presentation annotations together.</summary>
    /// <remarks>Each change is checked against the expected expanded meaning of the accumulated result.
    /// Forms, security and ordinary TD/TM validation are separate steps.</remarks>
    public static ValueTask<RegistryJson> ApplyProjectionDefinitionAnnotationsAsync(WotProjectionAffordanceSelection selection,
        FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.All,
            budget ?? new(), cancellationToken);

    [Flags]
    private enum DefinitionAnnotations
    {
        None = 0,
        Types = 1,
        Vendor = 2,
        Presentation = 4,
        Provenance = 8,
        All = Types | Vendor | Presentation
    }

    internal static ValueTask<RegistryJson> RelocateProjectionDefinitionWithExpandedNodesAsync(
        WotProjectionAffordanceSelection selection, FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken cancellationToken) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.None, budget, cancellationToken);

    internal static ValueTask<RegistryJson> ApplyProjectionTypeAnnotationsWithExpandedNodesAsync(
        WotProjectionAffordanceSelection selection, FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken cancellationToken) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.Types, budget, cancellationToken);

    internal static ValueTask<RegistryJson> ApplyProjectionVendorAnnotationsWithExpandedNodesAsync(
        WotProjectionAffordanceSelection selection, FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken cancellationToken) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.Vendor, budget, cancellationToken);

    internal static ValueTask<RegistryJson> ApplyProjectionDefinitionAnnotationsWithExpandedNodesAsync(
        WotProjectionAffordanceSelection selection, FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken cancellationToken) =>
        RelocateProjectionDefinitionContextCoreAsync(selection, output, outputUri, outputPointer, capturedContexts,
            DefinitionAnnotations.All, budget, cancellationToken);

    private static async ValueTask<RegistryJson> RelocateProjectionDefinitionContextCoreAsync(
        WotProjectionAffordanceSelection selection, FederationDocument output, Uri outputUri, string outputPointer,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, DefinitionAnnotations annotations,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(outputUri);
        ArgumentNullException.ThrowIfNull(outputPointer);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        cancellationToken.ThrowIfCancellationRequested();
        var source = selection.Owner.Document;
        var sourceUri = selection.DefinitionDocumentUri ??
            throw new ArgumentException("The selection must retain its captured definition URI.", nameof(selection));
        var sourcePointer = selection.SourcePointer;
        FederationJson.RequireObject(selection.Definition);
        FederationJson.CountWork(selection.Definition, readBudget, cancellationToken);
        var sourceInput = ReadProjectionDocument(source, readBudget, cancellationToken);
        var sourceBase = JsonLdDocumentBase(source, sourceUri, readBudget, cancellationToken);
        var outputBase = JsonLdDocumentBase(output, outputUri, readBudget, cancellationToken);
        var directOutput = ReadProjectionDocument(output, readBudget, cancellationToken);
        var directDraft = JsonObject.Create(directOutput)!;
        var directCopy = GetProjectionDraftObject(directDraft, outputPointer, readBudget, cancellationToken);
        string? relocatedIndex = null;
        var outputName = DecodePointerToken(outputPointer[(outputPointer.LastIndexOf('/') + 1)..], cancellationToken);
        var sourceName = DecodePointerToken(sourcePointer[(sourcePointer.LastIndexOf('/') + 1)..], cancellationToken);
        Dictionary<string, string>? directSourceMeanings = null;
        var sourceDraft = JsonObject.Create(sourceInput)!;
        var sourceDefinition = GetProjectionDraftObject(sourceDraft, sourcePointer, readBudget, cancellationToken);
        var selected = JsonObject.Create(selection.Definition)!;
        if (!CompareDirect(sourceDefinition, directCopy) || !CompareDirect(sourceDefinition, selected))
        {
            throw ChangedDraft();
        }
        if (annotations.HasFlag(DefinitionAnnotations.Provenance) ||
            selection.AnnotationLayers.Count != 0 &&
            (annotations & (DefinitionAnnotations.Types | DefinitionAnnotations.Presentation)) != 0)
        {
            directSourceMeanings = new(StringComparer.Ordinal);
        }
        var directSource = ExpandDirect(sourceInput, sourcePointer, sourceBase, sourceName, out var sourceIndex, directSourceMeanings);
        var destination = ExpandDirect(directOutput, outputPointer, outputBase, outputName, out var outputIndex);
        if (sourceName != outputName && sourceIndex is not null && sourceIndex == outputIndex)
        {
            relocatedIndex = sourceIndex;
            directSource.Remove(sourceIndex);
            destination.Remove(sourceIndex);
        }
        JsonElement? addedDirectContext = null;
        JsonElement? amendedDirectTypes = null;
        if (!CompareDirect(directSource, destination))
        {
            InstallAuthoredDraftMember("@context", BuildDirectIsolatedContext(sourceInput, sourcePointer, sourceBase,
                selection, capturedContexts, readBudget, cancellationToken));
            if (!RetainsSourceMeaning()) { throw ChangedMeaning(); }
        }
        if (annotations == DefinitionAnnotations.None) { return WriteDefinition(null, null); }
        string? typeMember = null;
        if (annotations.HasFlag(DefinitionAnnotations.Types) && selection.AnnotationLayers.Count != 0)
        {
            var expectedTypes = ReadDirectTypes(directSource["@type"] as JsonArray);
            var additions = new List<string>();
            foreach (var layer in selection.AnnotationLayers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                foreach (var annotation in layer.Annotations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    foreach (var type in annotation.ExpandedTypes)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + type.Length);
                        if (expectedTypes.Add(type)) { additions.Add(type); }
                    }
                }
            }
            if (additions.Count != 0)
            {
                foreach (var (memberName, _) in SourceMembers())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + memberName.Length);
                    var meaning = memberName.StartsWith('@') ? memberName :
                        await ReadSourceMemberMeaningAsync(memberName).ConfigureAwait(false);
                    if (meaning != "@type") { continue; }
                    if (typeMember is not null)
                    {
                        throw FederationJson.Invalid("A selected definition has competing authored type members.");
                    }
                    typeMember = memberName;
                }
                typeMember ??= "@type";
                {
                    selection.Definition.TryGetProperty(typeMember, out var authoredTypes);
                    var classes = CreateDraft(writer =>
                    {
                        writer.WriteStartArray();
                        switch (authoredTypes.ValueKind)
                        {
                            case JsonValueKind.Array:
                                foreach (var type in authoredTypes.EnumerateArray())
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    readBudget.ChargeWork();
                                    type.WriteTo(writer);
                                }
                                break;
                            case JsonValueKind.String:
                                authoredTypes.WriteTo(writer);
                                break;
                            case JsonValueKind.Undefined:
                                break;
                            default:
                                throw FederationJson.Invalid("A selected definition's authored types must be strings.");
                        }
                        foreach (var type in additions)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + type.Length);
                            writer.WriteStringValue(type);
                        }
                        writer.WriteEndArray();
                    });
                    amendedDirectTypes = classes.RootElement;
                    InstallAuthoredDraftMember(typeMember, classes.RootElement);
                    var expanded = ExpandDirect(ReadDraft(), outputPointer, outputBase, outputName,
                        out var indexProperty);
                    RemoveDirectRelocatedIndex(expanded, indexProperty);
                    var expandedTypes = expanded["@type"] as JsonArray;
                    if (expandedTypes is null || !ReadDirectTypes(expandedTypes).SetEquals(expectedTypes))
                    {
                        throw InvalidTypeChange();
                    }
                    directSource.Remove("@type");
                    expanded.Remove("@type");
                    if (!CompareDirect(directSource, expanded)) { throw InvalidTypeChange(); }
                    if (annotations != DefinitionAnnotations.Types)
                    {
                        // Transfer strings, not nodes borrowing the temporary document.
                        var ownedTypes = new JsonArray();
                        foreach (var value in expandedTypes)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var iri = value!.GetValue<string>();
                            readBudget.ChargeWork(1L + iri.Length);
                            ownedTypes.Add((JsonNode?)iri);
                        }
                        directSource["@type"] = ownedTypes;
                    }
                }
            }
        }

        if (annotations == DefinitionAnnotations.Types)
        {
            return WriteDefinition(typeMember, null);
        }
        var annotationValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (annotations.HasFlag(DefinitionAnnotations.Vendor) && selection.AnnotationLayers.Count != 0)
        {
            var prefixBindings = new Dictionary<string, string>(StringComparer.Ordinal);
            long? directBytes = null;
            foreach (var layer in selection.AnnotationLayers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                JsonObject? directLayer = null;
                foreach (var annotation in layer.Annotations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + annotation.MemberName.Length + annotation.Iri.Length);
                    if (annotation.VendorPrefixIri is not { } prefixIri) { continue; }
                    if (HasDraftMember(annotation.MemberName) || directSource.ContainsKey(annotation.Iri))
                    {
                        throw FederationJson.Invalid("A vendor selector annotation cannot replace an existing definition member.");
                    }
                    directLayer ??= ExpandDirectLayer(layer);
                    var directExpected = directLayer[annotation.Iri] ?? throw MissingVendorValue();
                    var prefix = annotation.MemberName[..annotation.MemberName.IndexOf(':')];
                    readBudget.ChargeWork(1L + prefix.Length + prefixIri.Length);
                    if (prefixBindings.TryGetValue(prefix, out var previousPrefix) && previousPrefix != prefixIri)
                    {
                        throw FederationJson.Invalid("Vendor selector annotations have conflicting prefix meanings.");
                    }
                    prefixBindings[prefix] = prefixIri;
                    FederationJson.CountWork(annotation.Value, readBudget, cancellationToken);
                    annotationValues.Add(annotation.MemberName, annotation.Value);
                    InstallAuthoredDraftMember(annotation.MemberName, annotation.Value);
                    var counter = BeginDirectReplacement(directSource, annotation.Iri, directBytes);
                    CountDirectReplacementValue(directExpected, counter, enclosingContainers: 1);
                    directBytes = counter.ByteCount;
                    directSource.Add(annotation.Iri, directExpected.DeepClone());
                }
            }
            if (annotationValues.Count != 0)
            {
                {
                    AppendDirectContext(writer =>
                    {
                        writer.WriteStartObject();
                        foreach (var (prefix, prefixIri) in prefixBindings)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + prefix.Length + prefixIri.Length);
                            writer.WriteStartObject(prefix);
                            writer.WriteString("@id", prefixIri);
                            writer.WriteBoolean("@prefix", true);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndObject();
                    });
                }
                if (!RetainsSourceMeaning())
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The vendor annotations would change expanded meaning at the output location.");
                }
            }
        }

        if (annotations == DefinitionAnnotations.Vendor)
        {
            return WriteDefinition(null, annotationValues);
        }
        if (annotations.HasFlag(DefinitionAnnotations.Presentation))
        {
            const string title = "https://www.w3.org/2019/wot/td#title";
            const string description = "https://www.w3.org/2019/wot/td#description";
            const string titles = "https://www.w3.org/2019/wot/td#titleInLanguage";
            const string descriptions = "https://www.w3.org/2019/wot/td#descriptionInLanguage";
            var presentation = new Dictionary<string, (JsonElement Authored, ProjectionProofArray Expanded)>(StringComparer.Ordinal);
            var maps = new Dictionary<string, List<(JsonElement Authored, ProjectionProofArray Expanded)>>(StringComparer.Ordinal);
            foreach (var layer in selection.AnnotationLayers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                JsonObject? directLayer = null;
                foreach (var annotation in layer.Annotations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + annotation.Iri.Length);
                    if (annotation.Iri is titles or descriptions)
                    {
                        var languageValues = ReadLayerValues(annotation.Iri);
                        if (languageValues.Count < 0)
                        {
                            throw FederationJson.Invalid("A selector language map requires expanded language-tagged values.");
                        }
                        if (!maps.TryGetValue(annotation.Iri, out var layers))
                        {
                            layers = [];
                            maps.Add(annotation.Iri, layers);
                        }
                        layers.Add((annotation.Value, languageValues));
                        continue;
                    }
                    if (annotation.Iri is not (title or description)) { continue; }
                    if (annotation.Value.ValueKind != JsonValueKind.String)
                    {
                        throw FederationJson.Invalid("A selector title or description must be a string.");
                    }
                    var values = ReadLayerValues(annotation.Iri);
                    if (values.Count != 1 || values[0].Text("@value") is null)
                    {
                        throw new FederationException(FederationErrorCode.UnsupportedOperation,
                            "A selector title or description has no unique expanded string value.");
                    }
                    presentation[annotation.Iri] = (annotation.Value, values);
                }

                ProjectionProofArray ReadLayerValues(string iri)
                {
                    directLayer ??= ExpandDirectLayer(layer);
                    return new ProjectionProofObject(directLayer).Array(iri);
                }
            }
            if (presentation.Count != 0 || maps.Count != 0)
            {
                var authoredNames = new Dictionary<string, string>(StringComparer.Ordinal);
                long? presentationBytes = null;
                foreach (var (memberName, isString) in SourceMembers())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + memberName.Length);
                    if (memberName.StartsWith('@')) { continue; }
                    var meaning = await ReadSourceMemberMeaningAsync(memberName).ConfigureAwait(false);
                    if (meaning is null || (!presentation.ContainsKey(meaning) && !maps.ContainsKey(meaning))) { continue; }
                    if (!authoredNames.TryAdd(meaning, memberName) ||
                        (presentation.ContainsKey(meaning) && !isString))
                    {
                        throw FederationJson.Invalid("A selected definition has competing or non-scalar presentation members.");
                    }
                }
                foreach (var (iri, value) in presentation)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = authoredNames.TryGetValue(iri, out var authored) ? authored : iri == title ? "title" : "description";
                    if (authored is null && HasDraftMember(name))
                    {
                        throw FederationJson.Invalid("A selector annotation would replace an unrelated definition member.");
                    }
                    FederationJson.CountWork(value.Authored, readBudget, cancellationToken);
                    annotationValues.Add(name, value.Authored);
                    InstallAuthoredDraftMember(name, value.Authored);
                    var expected = value.Expanded.Direct!;
                    var counter = BeginDirectReplacement(directSource, iri, presentationBytes);
                    CountDirectReplacementValue(expected, counter, enclosingContainers: 1);
                    presentationBytes = counter.ByteCount;
                    directSource[iri] = expected.DeepClone();
                }
                foreach (var (iri, layers) in maps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = authoredNames.TryGetValue(iri, out var authored) ? authored : iri == titles ? "titles" : "descriptions";
                    var values = new SortedDictionary<string, (string Key, string Text, ProjectionProofArray Array, int Index)>(
                        StringComparer.OrdinalIgnoreCase);
                    if (authored is not null)
                    {
                        var current = new ProjectionProofObject(directSource);
                        MergeLanguageMap(selection.Definition.GetProperty(authored), current.Array(iri));
                    }
                    else if (HasDraftMember(name) || directSource[iri] is not null)
                    {
                        throw FederationJson.Invalid("A selector language map would replace an unrelated definition member.");
                    }
                    foreach (var layer in layers) { MergeLanguageMap(layer.Authored, layer.Expanded); }
                    var counter = BeginDirectReplacement(directSource, iri, presentationBytes);
                    if (readBudget.Limits.MaxJsonDepth < 2)
                    {
                        throw new FederationException(FederationErrorCode.LimitExceeded,
                            "The expanded JSON-LD output exceeds the JSON depth bound.");
                    }
                    counter.ReserveBytes(2);
                    var directExpected = new JsonArray();
                    foreach (var item in values.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + item.Key.Length + item.Text.Length);
                        var value = item.Array.Direct![item.Index]!;
                        if (directExpected.Count != 0) { counter.ReserveBytes(1); }
                        CountDirectReplacementValue(value, counter, enclosingContainers: 2);
                        directExpected.Add(value.DeepClone());
                    }
                    presentationBytes = counter.ByteCount;
                    {
                        var authoredMap = CreateDraft(writer =>
                        {
                            writer.WriteStartObject();
                            foreach (var item in values.Values)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                readBudget.ChargeWork(1L + item.Key.Length + item.Text.Length);
                                writer.WriteString(item.Key, item.Text);
                            }
                            writer.WriteEndObject();
                        }).RootElement;
                        InstallAuthoredDraftMember(name, authoredMap);
                        directSource[iri] = directExpected;
                        annotationValues.Add(name, authoredMap);
                    }

                    void MergeLanguageMap(JsonElement map, ProjectionProofArray expandedMap)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (map.ValueKind != JsonValueKind.Object || expandedMap is not { Count: > 0 })
                        {
                            throw FederationJson.Invalid("A presentation language map must contain language-tagged strings.");
                        }
                        var byLanguage = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        for (var index = 0; index < expandedMap.Count; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork();
                            var literal = expandedMap[index];
                            if (literal.Text("@language") is not { Length: > 0 } language || literal.Text("@value") is null)
                            {
                                throw FederationJson.Invalid("A presentation language map must contain language-tagged strings.");
                            }
                            readBudget.ChargeWork(1L + language.Length);
                            if (!byLanguage.TryAdd(language, index))
                            {
                                throw FederationJson.Invalid("A presentation language map has repeated language tags.");
                            }
                        }
                        foreach (var item in map.EnumerateObject())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + item.Name.Length);
                            if (item.Value.ValueKind != JsonValueKind.String || !byLanguage.Remove(item.Name, out var index) ||
                                expandedMap[index].Text("@value") != item.Value.GetString())
                            {
                                throw FederationJson.Invalid("A presentation language map must retain each authored tag and string.");
                            }
                            var text = item.Value.GetString()!;
                            readBudget.ChargeWork(1L + text.Length);
                            values[item.Name] = (item.Name, text, expandedMap, index);
                        }
                        if (byLanguage.Count != 0) { throw FederationJson.Invalid("A presentation language map has unexpected expanded values."); }
                    }
                }
                if (!RetainsSourceMeaning(SortDirectLanguageMaps))
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The presentation annotations would change expanded meaning at the output location.");
                }

                void SortDirectLanguageMaps(JsonObject expanded)
                {
                    foreach (var iri in maps.Keys)
                    {
                        if (expanded[iri] is not JsonArray expandedMap) { continue; }
                        var sorted = new SortedDictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
                        foreach (var item in expandedMap)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork();
                            if (item is not JsonObject literal ||
                                new ProjectionProofObject(literal).Text("@language") is not { Length: > 0 } language ||
                                !sorted.TryAdd(language, literal))
                            {
                                throw FederationJson.Invalid("A prepared language map requires distinct expanded language tags.");
                            }
                            readBudget.ChargeWork(language.Length);
                        }
                        expandedMap.Clear();
                        foreach (var item in sorted.Values)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork();
                            expandedMap.Add((JsonNode)item);
                        }
                    }
                }
            }
        }

        if (annotations.HasFlag(DefinitionAnnotations.Provenance))
        {
            const string iri = ProjectionVocabulary + "resolvedFrom";
            var (provenance, authoredMember) = await WotRegistryResolver.ReadProjectionProvenanceCoreAsync(
                selection, capturedContexts, readBudget, cancellationToken, directSourceMeanings).ConfigureAwait(false);
            if (provenance is not null)
            {
                var name = authoredMember ?? iri;
                if (authoredMember is null && HasDraftMember(name))
                {
                    throw FederationJson.Invalid("Projection provenance would replace an unrelated definition member.");
                }
                var reference = DocumentUriReference.Serialize(provenance);
                readBudget.ChargeWork(1L + name.Length + reference.Length);
                {
                    AppendDirectContext(writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteStartObject(name);
                        writer.WriteString("@id", iri);
                        writer.WriteString("@type", "@id");
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    });
                    var authoredReference = CreateDraft(writer => writer.WriteStringValue(reference)).RootElement;
                    InstallAuthoredDraftMember(name, authoredReference);
                    annotationValues.Add(name, authoredReference);
                    directSource[iri] = new JsonArray(new JsonObject { ["@id"] = reference });
                }
                if (!RetainsSourceMeaning())
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "Projection provenance would change other expanded definition facts.");
                }
            }
        }

        return WriteDefinition(typeMember, annotationValues);

        ValueTask<string?> ReadSourceMemberMeaningAsync(string name)
        {
            if (directSourceMeanings is null)
            {
                return ExpandMemberIriAsync(source, sourcePointer, name, sourceUri, capturedContexts, readBudget, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + name.Length);
            return ValueTask.FromResult(directSourceMeanings.GetValueOrDefault(name));
        }

        IEnumerable<(string Name, bool IsString)> SourceMembers()
        {
            foreach (var member in selection.Definition.EnumerateObject())
            {
                yield return (member.Name, member.Value.ValueKind == JsonValueKind.String);
            }
        }

        bool HasDraftMember(string name) => directCopy.ContainsKey(name);

        void InstallAuthoredDraftMember(string name, JsonElement value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + name.Length);
            directCopy[name] = MaterializeProjectionDraftValue(value);
            if (name == "@context") { addedDirectContext = value; }
        }

        void AppendDirectContext(Action<Utf8JsonWriter> writeBindings)
        {
            var exists = directCopy.TryGetPropertyValue("@context", out var current);
            if (current is not null) { ChargeDirectComparison(current); }
            var appended = CreateDraft(writer =>
            {
                writer.WriteStartArray();
                if (current is JsonArray array)
                {
                    foreach (var item in array)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (item is null) { writer.WriteNullValue(); }
                        else { item.WriteTo(writer); }
                    }
                }
                else if (current is not null) { current.WriteTo(writer); }
                else if (exists) { writer.WriteNullValue(); }
                writeBindings(writer);
                writer.WriteEndArray();
            });
            InstallAuthoredDraftMember("@context", appended.RootElement);
        }

        JsonElement ReadDraft()
        {
            var counter = new ExpansionOutputCounter(readBudget, cancellationToken, DraftLimits().MaxBytes);
            var measurements = new ExpansionMeasurements(readBudget, counter, cancellationToken);
            _ = measurements.Count(directDraft, enclosingContainers: 0);
            readBudget.ChargeWork(counter.ByteCount);
            return CreateDraft(writer => directDraft.WriteTo(writer)).RootElement;
        }

        RegistryJson CreateDraft(Action<Utf8JsonWriter> write)
        {
            try
            {
                return RegistryJson.Create(write, DraftLimits());
            }
            catch (RegistryException exception)
            {
                throw FederationJson.FromCore(exception);
            }
        }

        RegistryJsonLimits DraftLimits() => new()
        {
            MaxBytes = Math.Max(readBudget.Limits.MaxObjectBytes, readBudget.Limits.MaxResultBytes),
            MaxDepth = readBudget.Limits.MaxJsonDepth,
            MaxNodes = (int)Math.Min(int.MaxValue, readBudget.Limits.MaxWork)
        };

        RegistryJson WriteDefinition(string? classMember, Dictionary<string, JsonElement>? annotationsToWrite)
        {
            try
            {
                var limits = new RegistryJsonLimits
                {
                    MaxBytes = readBudget.Limits.MaxResultBytes,
                    MaxDepth = readBudget.Limits.MaxJsonDepth
                };
                var context = addedDirectContext;
                var classes = amendedDirectTypes;
                return RegistryJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    if (context is { } authoredContext)
                    {
                        writer.WritePropertyName("@context");
                        authoredContext.WriteTo(writer);
                    }
                    if (classes is { } classValues)
                    {
                        writer.WritePropertyName(classMember!);
                        classValues.WriteTo(writer);
                    }
                    foreach (var member in selection.Definition.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + member.Name.Length);
                        if (context is not null && member.Name == "@context") { continue; }
                        if (classes is not null && member.Name == classMember) { continue; }
                        if (annotationsToWrite?.ContainsKey(member.Name) == true) { continue; }
                        member.WriteTo(writer);
                    }
                    if (annotationsToWrite is not null)
                    {
                        foreach (var (name, value) in annotationsToWrite)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + name.Length);
                            writer.WritePropertyName(name);
                            value.WriteTo(writer);
                        }
                    }
                    writer.WriteEndObject();
                }, limits);
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The relocated projection definition exceeds the result budget.", innerException: exception);
            }
        }

        JsonObject ExpandDirect(JsonElement root, string pointer, Uri documentBase, string name, out string? index,
            Dictionary<string, string>? meanings = null)
        {
            readBudget.ChargeWork();
            var indexes = new Dictionary<JsonObject, string>(ReferenceEqualityComparer.Instance);
            var members = meanings is null ? null : new List<ExpandedAuthoredMember>();
            var nodes = ExpandProjectionNodes(root, documentBase, capturedContexts, readBudget, cancellationToken, indexes,
                authoredMembers: members, authoredPointer: pointer);
            if (members is not null)
            {
                foreach (var member in members)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    if (ProjectionMemberMeaning(member) is { } iri)
                    {
                        readBudget.ChargeWork(1L + member.Name.Length);
                        meanings!.TryAdd(member.Name, iri);
                    }
                }
            }
            var expanded = GetExpandedProjectionNode(nodes, pointer, readBudget, cancellationToken);
            index = indexes.TryGetValue(expanded, out var property) && MatchesDirectIndex(expanded, property, name) ? property : null;
            return expanded;
        }

        bool CompareDirect(JsonObject left, JsonObject right)
        {
            ChargeDirectComparison(left);
            ChargeDirectComparison(right);
            var equal = JsonNode.DeepEquals(left, right);
            cancellationToken.ThrowIfCancellationRequested();
            return equal;
        }

        void ChargeDirectComparison(JsonNode node)
        {
            var counter = new ExpansionOutputCounter(readBudget, cancellationToken);
            var measurements = new ExpansionMeasurements(readBudget, counter, cancellationToken);
            _ = measurements.Count(node, enclosingContainers: 0);
            readBudget.ChargeWork(counter.ByteCount);
        }

        ExpansionOutputCounter BeginDirectReplacement(JsonObject node, string key, long? priorBytes)
        {
            var counter = new ExpansionOutputCounter(readBudget, cancellationToken);
            var measurements = new ExpansionMeasurements(readBudget, counter, cancellationToken);
            if (priorBytes is { } bytes)
            {
                counter.ByteCount = bytes;
            }
            else
            {
                _ = measurements.Count(node, enclosingContainers: 0);
                readBudget.ChargeWork(counter.ByteCount);
            }
            if (node.TryGetPropertyValue(key, out var previousValue))
            {
                var previousSize = counter.ByteCount;
                counter.ByteCount = 0;
                _ = measurements.Count(previousValue, enclosingContainers: 1);
                counter.ByteCount = previousSize - counter.ByteCount;
            }
            else
            {
                counter.ReserveBytes(node.Count == 0 ? 1 : 2);
                CountExpansionString(key, counter);
            }
            return counter;
        }

        void CountDirectReplacementValue(JsonNode value, ExpansionOutputCounter counter, int enclosingContainers)
        {
            var prior = counter.ByteCount;
            _ = new ExpansionMeasurements(readBudget, counter, cancellationToken).Count(value, enclosingContainers);
            readBudget.ChargeWork(counter.ByteCount - prior);
        }

        JsonObject ExpandDirectLayer(WotProjectionAnnotationLayer layer)
        {
            var document = layer.Plan.Document;
            var documentBase = JsonLdDocumentBase(document, layer.PlanDocumentUri, readBudget, cancellationToken);
            readBudget.CheckObjectBytes(document.Length);
            readBudget.ChargeWork(document.Length);
            var root = FederationJson.ParseSpan(document.ExactBytes, readBudget, cancellationToken);
            var nodes = ExpandProjectionNodes(root, documentBase, capturedContexts, readBudget, cancellationToken,
                authoredPointer: layer.SelectorPointer);
            return GetExpandedProjectionNode(nodes, layer.SelectorPointer, readBudget, cancellationToken);
        }

        bool RetainsSourceMeaning(Action<JsonObject>? normalize = null)
        {
            var relocated = ExpandDirect(ReadDraft(), outputPointer, outputBase, outputName,
                out var indexProperty);
            RemoveDirectRelocatedIndex(relocated, indexProperty);
            normalize?.Invoke(relocated);
            return CompareDirect(directSource, relocated);
        }

        static FederationException MissingVendorValue() => new(FederationErrorCode.UnsupportedOperation,
            "The vendor annotation has no retained expanded value.");

        static FederationException ChangedDraft() =>
            FederationJson.Invalid("The output location must contain the unchanged definition before context relocation.");

        static FederationException ChangedMeaning() => new(FederationErrorCode.UnsupportedOperation,
            "The source definition's expanded meaning could not be retained at the output location.");

        void RemoveDirectRelocatedIndex(JsonObject node, string? indexProperty)
        {
            if (relocatedIndex is null) { return; }
            if (relocatedIndex != indexProperty)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The relocated definition no longer has its expected generated map index.");
            }
            node.Remove(relocatedIndex);
        }

        HashSet<string> ReadDirectTypes(JsonArray? array)
        {
            var types = new HashSet<string>(StringComparer.Ordinal);
            if (array is null) { return types; }
            foreach (var value in array)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var iri))
                {
                    throw FederationJson.Invalid("A projection root type did not expand to an IRI.");
                }
                AddProjectionType(types, iri, readBudget);
            }
            if (types.Contains(ProjectionVocabulary + "projection"))
            {
                foreach (var type in types)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + type.Length);
                    _ = FederationJson.AbsoluteUri(type);
                }
            }
            return types;
        }

        static FederationException InvalidTypeChange() => new(FederationErrorCode.UnsupportedOperation,
            "Additional projection classes would change other expanded definition facts.");

    }

    private static JsonElement ReadProjectionDocument(FederationDocument document, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.CheckObjectBytes(document.Length);
        budget.ChargeWork(document.Length);
        return FederationJson.ParseSpan(document.ExactBytes, budget, cancellationToken);
    }

    private static JsonObject GetProjectionDraftObject(JsonObject root, string pointer, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pointer.Length == 0) { return root; }
        if (pointer[0] != '/') { throw FederationJson.Invalid("A source pointer must be an RFC 6901 JSON Pointer."); }
        budget.ChargeWork(pointer.Length);
        budget.CheckDepth(FederationJson.CountPointerDepth(pointer, cancellationToken));
        JsonNode? current = root;
        foreach (var encoded in pointer[1..].Split('/'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var name = DecodePointerToken(encoded, cancellationToken);
            current = current switch
            {
                JsonObject obj => obj[name],
                JsonArray array when IsArrayIndex(name, out var index) && index < array.Count => array[index],
                _ => null
            };
        }
        return current as JsonObject ?? throw FederationJson.Invalid("A projection pointer must identify an object.");
    }

    private static JsonNode? MaterializeProjectionDraftValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => JsonObject.Create(value),
        JsonValueKind.Array => JsonArray.Create(value),
        _ => JsonValue.Create(value)
    };

    internal static string? ReadExpandedProjectionMemberIri(FederationDocument document, string pointer, string name,
        Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        var members = ReadExpandedProjectionMembers(document, documentUri, contexts, budget, cancellationToken,
            authoredMemberPointer: pointer);
        return FindExpandedProjectionMemberIri(members, name, budget, cancellationToken);
    }

    private static string? FindExpandedProjectionMemberIri(List<ExpandedAuthoredMember> members, string name,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + Math.Min(name.Length, member.Name.Length));
            if (member.Name == name)
            {
                return ProjectionMemberMeaning(member);
            }
        }
        return null;
    }

    internal sealed record ExpandedProjectionIndex(Dictionary<(string Pointer, string Name), string> Members,
        Dictionary<string, JsonObject> Nodes, HashSet<string> UnresolvedTypePointers);

    internal static ExpandedProjectionIndex ReadExpandedProjectionIndex(FederationDocument document, Uri documentUri,
            IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        var nodes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        var members = ReadExpandedProjectionMeanings(document, documentUri, contexts, budget, cancellationToken, nodes,
            unresolvedTypePointers: unresolved);
        return new(members, nodes, unresolved);
    }

    private static Dictionary<(string Pointer, string Name), string> ReadExpandedProjectionMeanings(
        FederationDocument document, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, CancellationToken cancellationToken, Dictionary<string, JsonObject>? nodes = null,
        string? authoredMemberPointer = null, HashSet<string>? unresolvedTypePointers = null)
    {
        var result = new Dictionary<(string Pointer, string Name), string>();
        foreach (var member in ReadExpandedProjectionMembers(document, documentUri, contexts, budget, cancellationToken, nodes,
            authoredMemberPointer, unresolvedTypePointers))
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + member.ObjectPointer.Length + member.Name.Length);
            if (ProjectionMemberMeaning(member) is { } iri)
            {
                result.TryAdd((member.ObjectPointer, member.Name), iri);
            }
        }
        return result;
    }

    private static string? ProjectionMemberMeaning(ExpandedAuthoredMember member) =>
        member.ExpandedIri is { } iri && (iri.IndexOf(':') > 0 || IsContextKeyword(iri)) ? iri : null;

    private static List<ExpandedAuthoredMember> ReadExpandedProjectionMembers(FederationDocument document, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken cancellationToken,
        Dictionary<string, JsonObject>? nodes = null, string? authoredMemberPointer = null,
        HashSet<string>? unresolvedTypePointers = null)
    {
        var documentBase = JsonLdDocumentBase(document, documentUri, budget, cancellationToken);
        var root = ReadProjectionDocument(document, budget, cancellationToken);
        return ReadExpandedProjectionMembers(root, documentBase, contexts, budget, cancellationToken, nodes,
            authoredMemberPointer, unresolvedTypePointers);
    }

    private static List<ExpandedAuthoredMember> ReadExpandedProjectionMembers(JsonElement root, Uri documentBase,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken cancellationToken,
        Dictionary<string, JsonObject>? nodes = null, string? authoredMemberPointer = null,
        HashSet<string>? unresolvedTypePointers = null)
    {
        var warned = false;
        var source = new CapturedContextSource(contexts, budget, cancellationToken, _ => warned = true);
        var members = new List<ExpandedAuthoredMember>();
        _ = ExpandContextNodes(root, documentBase, source, budget, cancellationToken, authoredMembers: members,
            authoredNodes: nodes, authoredPointer: authoredMemberPointer, unresolvedTypePointers: unresolvedTypePointers);
        if (warned)
        {
            throw FederationJson.Invalid("The projection document produced incomplete JSON-LD expansion.");
        }

        return members;
    }

    private static Dictionary<string, System.Text.Json.Nodes.JsonObject> ExpandProjectionNodes(JsonElement root, Uri documentBase,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken cancellationToken, Dictionary<System.Text.Json.Nodes.JsonObject, string>? generatedIndexes = null,
        List<ExpandedAuthoredMember>? authoredMembers = null, Dictionary<string, ActiveContext>? authoredContexts = null,
        string? authoredPointer = null, HashSet<string>? unresolvedTypePointers = null)
    {
        var warned = false;
        var source = new CapturedContextSource(capturedContexts, budget, cancellationToken, _ => warned = true);
        var nodes = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(StringComparer.Ordinal);
        _ = ExpandContextNodes(root, documentBase, source, budget, cancellationToken, authoredMembers: authoredMembers,
            authoredNodes: nodes, generatedIndexes: generatedIndexes, authoredContexts: authoredContexts,
            authoredPointer: authoredPointer, unresolvedTypePointers: unresolvedTypePointers);
        if (warned)
        {
            throw FederationJson.Invalid("The projection document produced incomplete JSON-LD expansion.");
        }
        return nodes;
    }

    private static System.Text.Json.Nodes.JsonObject GetExpandedProjectionNode(
        Dictionary<string, System.Text.Json.Nodes.JsonObject> nodes, string pointer, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + pointer.Length);
        if (!nodes.TryGetValue(pointer, out var expanded))
        {
            throw FederationJson.Invalid("A projection definition does not identify a complete expanded node.");
        }
        return expanded;
    }

    private static bool MatchesDirectIndex(JsonObject node, string member, string name)
    {
        var value = node[member];
        if (member != "@index")
        {
            if (member.StartsWith('@') || value is not JsonArray { Count: 1 } values ||
                values[0] is not JsonObject { Count: 1 } literal) { return false; }
            value = literal["@value"];
        }
        return value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text == name;
    }

    private static JsonElement BuildDirectIsolatedContext(JsonElement root, string pointer, Uri sourceBase,
        WotProjectionAffordanceSelection selection, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + pointer.Length);
        budget.CheckDepth(FederationJson.CountPointerDepth(pointer, cancellationToken));
        var path = new List<(JsonElement Node, string? Member)> { (root, null) };
        var current = root;
        if (pointer.Length != 0)
        {
            foreach (var encoded in pointer[1..].Split('/'))
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                var name = DecodePointerToken(encoded, cancellationToken);
                if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(name, out var property))
                {
                    current = property;
                    path.Add((current, name));
                }
                else if (current.ValueKind == JsonValueKind.Array && IsArrayIndex(name, out var index) &&
                    index < current.GetArrayLength())
                {
                    current = current[index];
                    path.Add((current, null));
                }
                else
                {
                    throw FederationJson.Invalid("A projection pointer must identify an object.");
                }
            }
        }

        var source = new CapturedContextSource(capturedContexts, budget, cancellationToken);
        var inherited = new List<(JsonElement Context, Uri Base)>();
        var entries = new List<(JsonElement Context, Uri Base)>();
        AppendLocal(root, inherit: true);
        if (selection.Category == "forms" && path.Count >= 3 && path[^2].Node.ValueKind == JsonValueKind.Array &&
            path[^2].Member is { } forms)
        {
            var owner = path.Count - 3;
            if (selection.RoutingOrigin is { IsHostSelected: true }) { AppendAncestors(owner); }
            else
            {
                if (owner == 2 && path[1].Member is { } ownerMap) { AppendTermScope(ownerMap); }
                if (owner > 0) { AppendLocal(path[owner].Node, inherit: true); }
            }
            AppendTermScope(forms);
        }
        else if (selection.Category == "uriVariables" && path.Count >= 2 && path[^1].Member is not null)
        {
            AppendAncestors(path.Count - 2);
        }
        else if (path.Count == 3 && path[1].Member is { } map) { AppendTermScope(map); }
        if (path.Count > 1) { AppendLocal(current, inherit: false); }

        try
        {
            return RegistryJson.Create(writer =>
            {
                writer.WriteStartArray();
                writer.WriteNullValue();
                writer.WriteStartObject();
                writer.WriteString("@base", DocumentUriReference.Serialize(sourceBase));
                writer.WriteEndObject();
                foreach (var (context, contextBase) in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (context.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in context.EnumerateArray()) { WriteEntry(item, contextBase); }
                    }
                    else { WriteEntry(context, contextBase); }
                }
                writer.WriteEndArray();

                void WriteEntry(JsonElement entry, Uri contextBase)
                {
                    FederationJson.CountWork(entry, budget, cancellationToken);
                    if (entry.ValueKind == JsonValueKind.String)
                    {
                        writer.WriteStringValue(DocumentUriReference.Serialize(ResolveContextLocation(entry.GetString()!,
                            contextBase, budget, cancellationToken)));
                    }
                    else { entry.WriteTo(writer); }
                }
            }, new() { MaxBytes = budget.Limits.MaxResultBytes, MaxDepth = budget.Limits.MaxJsonDepth }).RootElement;
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }

        void AppendAncestors(int owner)
        {
            for (var index = 1; index <= owner; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                var (node, member) = path[index];
                if (member is not null) { AppendTermScope(member); }
                AppendLocal(node, inherit: true);
            }
        }

        void AppendLocal(JsonElement node, bool inherit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty("@context", out var local))
            {
                if (inherit) { inherited.Add((local, sourceBase)); }
                entries.Add((local, sourceBase));
            }
        }

        void AppendTermScope(string term)
        {
            if (FindDirectSourceTermScope(inherited, term, source, budget, cancellationToken) is not { } scope) { return; }
            budget.ChargeWork(2);
            inherited.Add((scope.Context, scope.Base));
            entries.Add((scope.Context, scope.Base));
        }
    }

    private static ContextScope? FindDirectSourceTermScope(IEnumerable<(JsonElement Context, Uri Base)> layers, string term,
        CapturedContextSource source, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ContextScope? scope = null;
        foreach (var (context, contextBase) in layers)
        {
            source.VisitLayers(context, contextBase, layer =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + term.Length);
                if (layer.Definitions is null) { scope = null; }
                else if (layer.Definitions.TryGetValue(term, out var definition))
                {
                    if (definition.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var member in definition.EnumerateObject())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            budget.ChargeWork();
                            if (!member.NameEquals("@context"u8)) { continue; }
                            scope = new(member.Value, layer.Base);
                            return;
                        }
                    }
                    scope = null;
                }
            }, cancellationToken);
        }
        return scope;
    }

    private static Uri ResolveContextLocation(string reference, Uri contextBase, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + reference.Length + contextBase.OriginalString.Length);
        FederationJson.UriReference(reference);
        if (!DocumentUriReference.TryResolve(contextBase, reference, out var uri))
        {
            throw FederationJson.Invalid("A captured WoT context URI could not be resolved against its original base.");
        }
        return FederationJson.AbsoluteUri(DocumentUriReference.Serialize(uri));
    }
}
