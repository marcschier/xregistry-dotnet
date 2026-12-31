// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>A captured definition requiring a name in one output map, optionally already selected there.</summary>
public sealed record WotProjectionSupportRequest(WotCapturedDependencyNode Owner, string DefinitionPointer,
    string SourceName, string PreferredName, string? SelectedOutputName = null);

/// <summary>An ordinary local reference occurrence and its exact target definition in the captured Version.</summary>
public sealed record WotProjectionLocalDependency(WotAuthoredReferenceOccurrence Reference, string TargetPointer,
    WotResolvedFragment Target);

public static partial class WotRegistryResolver
{
    private static readonly UTF8Encoding s_projectionSupportUtf8 = new(false, true);

    /// <summary>Finds one definition's authored local WoT references and selects their exact captured targets.</summary>
    /// <remarks>Traverses object names in Unicode code-point order and arrays in authored order. It
    /// excludes projection selectors and does not recursively expand targets or follow external references.</remarks>
    public static async ValueTask<IReadOnlyList<WotProjectionLocalDependency>> ReadProjectionLocalDependenciesAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode owner, string definitionPointer,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        (await ReadProjectionLocalDependenciesCoreAsync(graph, owner, definitionPointer, transitive: false,
            budget ?? new(), cancellationToken).ConfigureAwait(false)).Dependencies;

    /// <summary>Follows a definition's captured ordinary references within its exact local Version.</summary>
    /// <remarks>Returns authored occurrences in depth-first order. A repeated target reuses the retained
    /// fragment, including for cycles. This is a dependency inventory, not recursive substitution.</remarks>
    public static async ValueTask<IReadOnlyList<WotProjectionLocalDependency>> ReadProjectionLocalDependencyClosureAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode owner, string definitionPointer,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        (await ReadProjectionLocalDependenciesCoreAsync(graph, owner, definitionPointer, transitive: true,
            budget ?? new(), cancellationToken).ConfigureAwait(false)).Dependencies;

    internal static async ValueTask<IReadOnlyList<WotProjectionLocalDependency>> ReadRetainedProjectionLocalDependenciesAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode owner, string definitionPointer,
        bool transitive, string? excludedSubtree, FederationReadBudget budget, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string?>? excludedByTarget = null) =>
        (await ReadProjectionLocalDependenciesCoreAsync(graph, owner, definitionPointer, transitive,
            budget, cancellationToken, excludedSubtree, excludedByTarget).ConfigureAwait(false)).Dependencies;

    /// <summary>Prepares one captured definition and its local support definitions as a single output map.</summary>
    /// <remarks>The returned object contains only the prepared definitions, not previously occupied entries.
    /// The caller supplies the map's location in the eventual document and owns context relocation, category
    /// admission and final validation. The result budget covers the entire map, including escaped names
    /// and object syntax. This method does not follow external references.</remarks>
    public static async ValueTask<RegistryJson> PrepareProjectionSupportMapAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode owner, string definitionPointer, string selectedOutputName, string sourceName,
        string outputMapPointer, IReadOnlyCollection<string> occupiedNames, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedOutputName);
        ArgumentException.ThrowIfNullOrEmpty(sourceName);
        ArgumentNullException.ThrowIfNull(outputMapPointer);
        ArgumentNullException.ThrowIfNull(occupiedNames);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        ValidateSupportPointer(outputMapPointer, readBudget, cancellationToken);
        _ = SupportUtf8Length(outputMapPointer);
        var occupied = CaptureOccupiedNames(occupiedNames, readBudget, cancellationToken);
        if (occupied.Contains(selectedOutputName))
        {
            throw FederationJson.Invalid("The selected output name would replace an existing entry.");
        }
        var (definition, dependencies) = await ReadProjectionLocalDependenciesCoreAsync(graph, owner, definitionPointer,
            transitive: true, readBudget, cancellationToken).ConfigureAwait(false);
        FederationJson.RequireObject(definition.Value);
        var requests = new List<WotProjectionSupportRequest>
        {
            new(owner, definitionPointer, sourceName, selectedOutputName, selectedOutputName)
        };
        var included = new HashSet<string>(StringComparer.Ordinal) { definitionPointer };
        foreach (var dependency in dependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pointer = dependency.TargetPointer;
            readBudget.ChargeWork(1L + pointer.Length);
            if (!included.Add(pointer)) { continue; }
            if (pointer.Length == 0)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "An entire WoT document cannot be copied as a support definition.");
            }
            FederationJson.RequireObject(dependency.Target.Value);
            var name = DecodePointerToken(pointer[(pointer.LastIndexOf('/') + 1)..], readBudget, cancellationToken);
            requests.Add(new(owner, pointer, sourceName, name));
        }
        var names = PlanProjectionSupportNames(requests, occupied, readBudget, cancellationToken);
        var pointers = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < requests.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pointers.Add(requests[index].DefinitionPointer, AppendSupportPointer(outputMapPointer, names[index], readBudget));
        }

        // Reserve the map syntax and at least an empty object for every definition.
        var accountedBytes = 2L + 5L * requests.Count + (requests.Count - 1);
        readBudget.CheckResultBytes(accountedBytes);
        var encodedNames = new JsonEncodedText[requests.Count];
        for (var index = 0; index < requests.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckResultBytes(accountedBytes + SupportUtf8Length(names[index]));
            encodedNames[index] = JsonEncodedText.Encode(names[index]);
            accountedBytes += encodedNames[index].EncodedUtf8Bytes.Length;
            readBudget.CheckResultBytes(accountedBytes);
        }

        var copies = new List<RegistryJson>();
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (fragment, references) = await ReadProjectionLocalDependenciesCoreAsync(graph, owner,
                request.DefinitionPointer, transitive: false, readBudget, cancellationToken).ConfigureAwait(false);
            var remainingBytes = (int)(readBudget.Limits.MaxResultBytes - accountedBytes + 2);
            var rewritten = RewriteProjectionDefinitionReferences(fragment.Value, request.DefinitionPointer, references,
                pointers, null, readBudget, cancellationToken, maxOutputBytes: remainingBytes);
            accountedBytes += rewritten.EncodedByteCount - 2;
            copies.Add(rewritten);
        }
        try
        {
            return RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                for (var index = 0; index < copies.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WritePropertyName(encodedNames[index]);
                    copies[index].RootElement.WriteTo(writer);
                }
                writer.WriteEndObject();
            }, new RegistryJsonLimits { MaxBytes = readBudget.Limits.MaxResultBytes, MaxDepth = readBudget.Limits.MaxJsonDepth });
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The prepared projection map exceeds its result budget.", innerException: exception);
        }
    }

    /// <summary>Copies a captured definition, rebinding its ordinary local references to mapped output pointers.</summary>
    /// <remarks>Keys and values in <paramref name="outputPointers"/> are decoded JSON Pointers. The map
    /// applies to the exact captured owner. An unmapped local reference is an error. External references
    /// and unrelated strings are left unchanged. Each replacement counts toward the output byte limit,
    /// including URI percent-encoding, before the replacement string is allocated.
    /// This does not assemble or validate a resolved TD/TM.</remarks>
    public static async ValueTask<RegistryJson> RewriteProjectionLocalReferencesAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode owner, string definitionPointer, IReadOnlyDictionary<string, string> outputPointers,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outputPointers);
        var readBudget = budget ?? new();
        var pointers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (source, output) in outputPointers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(output);
            readBudget.ChargeWork(1L + source.Length + output.Length);
            if (!pointers.TryAdd(source, output))
            {
                throw FederationJson.Invalid("A captured support definition cannot have competing output pointers.");
            }
        }
        var (definition, dependencies) = await ReadProjectionLocalDependenciesCoreAsync(graph, owner, definitionPointer,
            transitive: false, readBudget, cancellationToken).ConfigureAwait(false);
        return RewriteProjectionDefinitionReferences(definition.Value, definitionPointer, dependencies, pointers, null,
            readBudget, cancellationToken);
    }

    internal static RegistryJson RewriteProjectionDefinitionReferences(JsonElement definition, string definitionPointer,
        IReadOnlyList<WotProjectionLocalDependency> dependencies, IReadOnlyDictionary<string, string> outputPointers,
        string? outputDocumentUri, FederationReadBudget readBudget, CancellationToken cancellationToken,
        IReadOnlyDictionary<(string Pointer, string Member), (string Href, string Output)>? namedReferences = null,
        int? maxOutputBytes = null)
    {
        var outputLimit = maxOutputBytes ?? readBudget.Limits.MaxResultBytes;
        var replacements = new Dictionary<(string, string), (string Href, string Output)>();
        long replacementBytes = 0;
        if (namedReferences is not null)
        {
            foreach (var (key, replacement) in namedReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                replacementBytes += Encoding.UTF8.GetByteCount(replacement.Output) + 2L;
                CheckReplacementBytes();
                replacements.Add(key, replacement);
            }
        }
        foreach (var dependency in dependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + dependency.TargetPointer.Length);
            if (!outputPointers.TryGetValue(dependency.TargetPointer, out var output))
            {
                if (outputDocumentUri is not null)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "A local projection reference requires a support definition not selected for the envelope.");
                }
                throw FederationJson.Invalid("A local projection reference has no mapped output definition.");
            }
            ValidateSupportPointer(output, readBudget, cancellationToken);
            readBudget.ChargeWork(1L + 12L * output.Length);
            readBudget.ChargeWork(outputDocumentUri?.Length ?? 0);
            // Every rewritten pointer becomes an output string, even when occurrences share a target.
            replacementBytes += MinimumProjectionOutputReferenceBytes(outputDocumentUri, output);
            CheckReplacementBytes();
            var reference = ProjectionOutputReference(outputDocumentUri, output);
            replacements.Add((dependency.Reference.SourcePointer, dependency.Reference.PropertyName), (dependency.Reference.Href, reference));
        }

        try
        {
            return RegistryJson.Create(writer =>
            {
                WriteValue(writer, definition, definitionPointer, 0);
                if (replacements.Count != 0)
                {
                    throw FederationJson.Invalid("The prepared definition no longer contains a captured local reference.");
                }
            }, new RegistryJsonLimits { MaxBytes = outputLimit, MaxDepth = readBudget.Limits.MaxJsonDepth });
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The rewritten projection definition exceeds its result budget.", innerException: exception);
        }

        void CheckReplacementBytes()
        {
            if (replacementBytes > outputLimit)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The local projection reference replacements exceed the result byte budget.");
            }
        }

        void WriteValue(Utf8JsonWriter writer, JsonElement value, string pointer, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckDepth(depth);
            readBudget.ChargeWork(1L + pointer.Length);
            if (value.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (var member in value.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    if (replacements.Remove((pointer, member.Name), out var reference))
                    {
                        if (member.Value.ValueKind != JsonValueKind.String || member.Value.GetString() != reference.Href)
                        {
                            throw FederationJson.Invalid("The prepared definition changed a captured local reference.");
                        }
                        writer.WriteString(member.Name, reference.Output);
                    }
                    else
                    {
                        writer.WritePropertyName(member.Name);
                        WriteValue(writer, member.Value, AppendSupportPointer(pointer, member.Name, readBudget), depth + 1);
                    }
                }
                writer.WriteEndObject();
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    WriteValue(writer, item, pointer + "/" + index.ToString(CultureInfo.InvariantCulture), depth + 1);
                    index++;
                }
                writer.WriteEndArray();
            }
            else
            {
                FederationJson.CountWork(value, readBudget, cancellationToken);
                value.WriteTo(writer);
            }
        }
    }

    internal static string ProjectionOutputReference(string? documentUri, string pointer) =>
        documentUri + "#" + Uri.EscapeDataString(pointer).Replace("%2F", "/", StringComparison.Ordinal);

    internal static long MinimumProjectionOutputReferenceBytes(string? documentUri, string pointer)
    {
        // The writer accounts for any additional JSON escaping in the document URI.
        var bytes = (documentUri is null ? 0 : Encoding.UTF8.GetByteCount(documentUri)) + 3L + 3L * SupportUtf8Length(pointer);
        foreach (var character in pointer)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~' or '/')
            {
                bytes -= 2;
            }
        }
        return bytes;
    }

    private static async ValueTask<(WotResolvedFragment Definition, IReadOnlyList<WotProjectionLocalDependency> Dependencies)>
        ReadProjectionLocalDependenciesCoreAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode owner, string definitionPointer, bool transitive,
        FederationReadBudget readBudget, CancellationToken cancellationToken, string? excludedSubtree = null,
        IReadOnlyDictionary<string, string?>? excludedByTarget = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(definitionPointer);
        cancellationToken.ThrowIfCancellationRequested();
        readBudget.ChargeWork(1L + graph.Nodes.Count + 12L * definitionPointer.Length);
        if (!graph.Nodes.Any(node => ReferenceEquals(node, owner)))
        {
            throw FederationJson.Invalid("The support definition owner must be a node in the selected graph.");
        }
        var definition = await SelectFragmentAsync(owner.Document, "#" + Uri.EscapeDataString(definitionPointer),
            readBudget, cancellationToken).ConfigureAwait(false);
        var selectors = new HashSet<WotAuthoredReferenceOccurrence>(ReferenceEqualityComparer.Instance);
        foreach (var selector in owner.Inventory.ProjectionSelectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            selectors.Add(selector.Reference);
        }
        var local = new Dictionary<(string, string), WotAuthoredReferenceOccurrence>();
        // A different URI can be bound to this exact revision. Copy its support definitions
        // only after graph selection has established that identity, never by URI inference.
        var sameRevision = new HashSet<WotAuthoredReferenceOccurrence>(ReferenceEqualityComparer.Instance);
        foreach (var edge in graph.Edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (ReferenceEquals(edge.Source, owner) && ReferenceEquals(edge.Target, owner))
            {
                sameRevision.Add(edge.Reference);
            }
        }
        foreach (var reference in owner.Inventory.OrdinaryReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + reference.SourcePointer.Length + reference.PropertyName.Length);
            if ((reference.Target.IsDocumentLocal || sameRevision.Contains(reference)) && !selectors.Contains(reference) &&
                !local.TryAdd((reference.SourcePointer, reference.PropertyName), reference))
            {
                throw FederationJson.Invalid("A captured local reference occurrence is ambiguous.");
            }
        }
        var comparer = Comparer<string>.Create((left, right) =>
        {
            readBudget.ChargeWork(1L + left.Length + right.Length);
            return CompareProjectionNames(left, right, cancellationToken);
        });
        var result = new List<WotProjectionLocalDependency>();
        var targets = new Dictionary<string, WotResolvedFragment>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var reported = new HashSet<WotAuthoredReferenceOccurrence>(ReferenceEqualityComparer.Instance);
        long resultBytes = 0;
        if (local.Count != 0) { await VisitAsync(definition, definitionPointer, 0).ConfigureAwait(false); }
        return (definition, result.AsReadOnly());

        async ValueTask VisitAsync(WotResolvedFragment selected, string pointer, int hops)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + pointer.Length);
            if (!visited.Add(pointer)) { return; }
            readBudget.CheckHops(hops);
            readBudget.CheckDepth(hops);
            if (hops > 64)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "Local WoT support dependencies exceed 64 levels.");
            }
            var ordered = new List<WotAuthoredReferenceOccurrence>();
            var excluded = hops == 0 ? excludedSubtree : excludedByTarget?.GetValueOrDefault(pointer);
            Walk(selected.Value, pointer, 0, ordered, excluded);
            foreach (var reference in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (!reported.Add(reference)) { continue; }
                var fragment = CompositionFragment(reference);
                readBudget.ChargeWork(1L + fragment.Length);
                var targetPointer = DecodeFragment(fragment, readBudget, cancellationToken);
                if (!targets.TryGetValue(targetPointer, out var target))
                {
                    target = targetPointer == definitionPointer ? definition :
                        await SelectFragmentAsync(owner.Document, fragment, readBudget, cancellationToken).ConfigureAwait(false);
                    targets.Add(targetPointer, target);
                    resultBytes += Encoding.UTF8.GetByteCount(target.Value.GetRawText());
                }
                resultBytes += (long)Encoding.UTF8.GetByteCount(targetPointer) + Encoding.UTF8.GetByteCount(reference.SourcePointer) +
                    Encoding.UTF8.GetByteCount(reference.PropertyName) + Encoding.UTF8.GetByteCount(reference.Href);
                readBudget.CheckResultBytes(resultBytes);
                result.Add(new(reference, targetPointer, target));
                if (transitive) { await VisitAsync(target, targetPointer, hops + 1).ConfigureAwait(false); }
            }
        }

        void Walk(JsonElement value, string pointer, int depth, List<WotAuthoredReferenceOccurrence> ordered, string? excluded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckDepth(depth);
            readBudget.ChargeWork(1L + pointer.Length);
            if (pointer == excluded) { return; }
            if (value.ValueKind == JsonValueKind.Object)
            {
                var members = new SortedDictionary<string, JsonElement>(comparer);
                foreach (var property in value.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + property.Name.Length);
                    members.Add(property.Name, property.Value);
                }
                foreach (var member in members)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Key.Length);
                    if (local.TryGetValue((pointer, member.Key), out var reference)) { ordered.Add(reference); }
                    if (member.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        Walk(member.Value, AppendSupportPointer(pointer, member.Key, readBudget), depth + 1, ordered, excluded);
                    }

                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        Walk(item, pointer + "/" + index.ToString(CultureInfo.InvariantCulture), depth + 1, ordered, excluded);
                    }
                    index++;
                }
            }
        }
    }

    private static string AppendSupportPointer(string parent, string name, FederationReadBudget budget)
    {
        budget.ChargeWork(1L + parent.Length + 3L * name.Length);
        return parent + "/" + name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }

    /// <summary>Maps dependencies to names in one output map, in the caller's closure traversal order.</summary>
    /// <remarks>Already selected names are reserved before allocating new support names. References to the same captured
    /// node and pointer reuse the first selected name, or the first allocated name if the definition was not selected.</remarks>
    public static IReadOnlyList<string> PlanProjectionSupportNames(IReadOnlyList<WotProjectionSupportRequest> requests,
        IReadOnlyCollection<string> occupiedNames, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(occupiedNames);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        var occupied = CaptureOccupiedNames(occupiedNames, readBudget, cancellationToken);
        var comparer = new GraphObjectIdentityComparer();
        var mapped = new Dictionary<(WotCapturedDependencyNode Node, string Pointer), string>(comparer);
        var selected = new Dictionary<string, (WotCapturedDependencyNode Node, string Pointer)>(StringComparer.Ordinal);
        var captured = new List<WotProjectionSupportRequest>();
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Owner);
            ValidateSupportCoordinates(request.PreferredName, request.SourceName, request.DefinitionPointer, readBudget, cancellationToken);
            captured.Add(request);
            if (request.SelectedOutputName is not { } output) { continue; }
            readBudget.ChargeWork(1L + output.Length);
            var identity = (request.Owner, request.DefinitionPointer);
            if (selected.TryGetValue(output, out var previous) && !comparer.Equals(previous, identity))
            {
                throw FederationJson.Invalid("Different captured definitions cannot claim the same selected output name.");
            }
            selected[output] = identity;
            occupied.Add(output);
            mapped.TryAdd(identity, output);
        }

        var names = new List<string>(captured.Count);
        long resultBytes = 0;
        foreach (var request in captured)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + request.DefinitionPointer.Length);
            var identity = (request.Owner, request.DefinitionPointer);
            if (!mapped.TryGetValue(identity, out var name))
            {
                name = ChooseSupportName(request.PreferredName, request.SourceName, request.DefinitionPointer,
                    occupied, readBudget, cancellationToken);
                occupied.Add(name);
                mapped.Add(identity, name);
            }
            readBudget.ChargeWork(1L + name.Length);
            resultBytes += SupportUtf8Length(name);
            readBudget.CheckResultBytes(resultBytes);
            names.Add(name);
        }
        return names.AsReadOnly();
    }

    /// <summary>Chooses a support definition name without replacing an already allocated name.</summary>
    /// <remarks>Call in closure traversal order with the names already reserved in the output map.
    /// This does not fetch or compare definitions, or reserve the returned name for the caller.</remarks>
    public static string AllocateProjectionSupportName(string preferredName, string sourceName, string sourcePointer,
        IReadOnlyCollection<string> occupiedNames, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(occupiedNames);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        ValidateSupportCoordinates(preferredName, sourceName, sourcePointer, readBudget, cancellationToken);
        return ChooseSupportName(preferredName, sourceName, sourcePointer,
            CaptureOccupiedNames(occupiedNames, readBudget, cancellationToken), readBudget, cancellationToken);
    }

    private static void ValidateSupportCoordinates(string preferredName, string sourceName, string sourcePointer,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preferredName);
        ArgumentException.ThrowIfNullOrEmpty(sourceName);
        ArgumentNullException.ThrowIfNull(sourcePointer);
        readBudget.ChargeWork(1L + sourceName.Length + preferredName.Length);
        ValidateSupportPointer(sourcePointer, readBudget, cancellationToken);
        _ = SupportUtf8Length(preferredName);
        _ = SupportUtf8Length(sourceName);
        _ = SupportUtf8Length(sourcePointer);
    }

    private static void ValidateSupportPointer(string sourcePointer, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        readBudget.ChargeWork(1L + sourcePointer.Length);
        if (sourcePointer.Length != 0 && sourcePointer[0] != '/')
        {
            throw FederationJson.Invalid("A support definition requires a decoded JSON Pointer.");
        }
        readBudget.CheckDepth(FederationJson.CountPointerDepth(sourcePointer, cancellationToken));
        try
        {
            foreach (var token in sourcePointer.Split('/'))
            {
                _ = DecodePointerToken(token, readBudget, cancellationToken);
            }
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
    }

    private static HashSet<string> CaptureOccupiedNames(IReadOnlyCollection<string> occupiedNames,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in occupiedNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(name);
            readBudget.ChargeWork(1L + name.Length);
            occupied.Add(name);
        }
        return occupied;
    }

    private static string ChooseSupportName(string preferredName, string sourceName, string sourcePointer,
        HashSet<string> occupied, FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        if (!occupied.Contains(preferredName))
        {
            readBudget.CheckResultBytes(SupportUtf8Length(preferredName));
            return preferredName;
        }
        var qualified = "q:d:" + Encode(sourceName) + ":" + Encode(sourcePointer);
        var candidate = qualified;
        for (long suffix = 1; ; suffix++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + candidate.Length);
            readBudget.CheckResultBytes(candidate.Length);
            if (!occupied.Contains(candidate)) { return candidate; }
            candidate = qualified + ":" + suffix.ToString(CultureInfo.InvariantCulture);
        }

        string Encode(string value)
        {
            var length = SupportUtf8Length(value);
            readBudget.ChargeWork(1L + length);
            readBudget.CheckResultBytes((4L * length + 2) / 3);
            return Convert.ToBase64String(s_projectionSupportUtf8.GetBytes(value)).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
        }
    }

    private static int SupportUtf8Length(string value)
    {
        try { return s_projectionSupportUtf8.GetByteCount(value); }
        catch (EncoderFallbackException exception)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "A projection support name or pointer contains invalid Unicode.", innerException: exception);
        }
    }
}
