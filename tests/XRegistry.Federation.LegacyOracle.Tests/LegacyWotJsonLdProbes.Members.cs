// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using VDS.RDF.JsonLd;
using VDS.RDF.JsonLd.Syntax;
using XRegistry.Federation;
using static XRegistry.Federation.WotJsonLdBaseResolver;

namespace XRegistry.Federation.Tests;

internal static partial class LegacyWotJsonLdProbes
{

    internal static async ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>> DiscoverOrdinaryMembersAsync(
        FederationDocument document, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        Dictionary<(string Pointer, string Name), string?>? meanings, FederationReadBudget readBudget,
        CancellationToken cancellationToken, HashSet<(string SourcePointer, string Name)>? floorMembers = null,
        List<string>? modelOptionalMembers = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        var contextDocuments = CaptureContextDocuments(capturedContexts, readBudget, cancellationToken);
        var contexts = ContextSnapshot(contextDocuments, readBudget, cancellationToken);
        var root = await ParseDocumentAsync(document, readBudget, cancellationToken).ConfigureAwait(false);
        var documentBase = JsonLdDocumentBase(document, documentUri, readBudget, cancellationToken);
        var loaded = new Dictionary<string, JToken>(StringComparer.Ordinal);
        var baseline = ExpandCapturedDocument(root, documentBase, contextDocuments, loaded, readBudget, cancellationToken);
        var occurrences = new List<WotAuthoredReferenceOccurrence>();
        var candidates = new List<(string Pointer, JProperty Property)>();
        CollectAuthoredMembers(root, "", candidates, readBudget, cancellationToken);
        foreach (var (pointer, property) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (meanings is not null)
            {
                readBudget.ChargeWork(1L + pointer.Length + property.Name.Length);
            }
            if (meanings is null || !meanings.TryGetValue((pointer, property.Name), out var iri))
            {
                iri = await ProbeMemberIriAsync(document, pointer, property.Name, documentBase,
                    contextDocuments, loaded, baseline, readBudget, cancellationToken).ConfigureAwait(false);
                if (meanings is not null)
                {
                    readBudget.ChargeWork(pointer.Length + (long)property.Name.Length);
                    meanings.Add((pointer, property.Name), iri);
                }
            }
            if (floorMembers is not null && iri is ("https://www.w3.org/2019/wot/tm#minVersion" or
                "https://www.w3.org/2019/wot/td#minVersion" or "http://opcfoundation.org/UA/WoT-Binding/minVersion"))
            {
                readBudget.ChargeWork(1L + pointer.Length + property.Name.Length);
                floorMembers.Add((pointer, property.Name));
            }
            if (modelOptionalMembers is not null && pointer.Length == 0 && iri == "https://www.w3.org/2019/wot/tm#optional")
            {
                readBudget.ChargeWork(1L + property.Name.Length);
                modelOptionalMembers.Add(property.Name);
            }
            var operation = iri switch
            {
                TmReferenceIri => "tm:ref",
                TdReferenceIri => "td:ref",
                _ => null
            };
            if (operation is null) { continue; }
            if (property.Value.Type != JTokenType.String)
            {
                throw FederationJson.Invalid("An ordinary WoT reference member must contain an authored string.");
            }
            var href = property.Value.Value<string>()!;
            var target = await ResolveReferenceUriCoreAsync(document, pointer, property.Name, href, documentUri,
                contexts, readBudget, cancellationToken, (documentBase, contextDocuments, loaded, baseline))
                .ConfigureAwait(false);
            occurrences.Add(new(pointer, property.Name, operation, href, target));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return occurrences.AsReadOnly();
    }

    internal static async ValueTask<string?> ExpandLegacyMemberIriAsync(FederationDocument document,
        string sourcePointer, string propertyName, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(sourcePointer);
        ArgumentNullException.ThrowIfNull(propertyName);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        var readBudget = budget ?? new();
        var root = await ParseDocumentAsync(document, readBudget, cancellationToken).ConfigureAwait(false);
        CheckProbeMember(root, sourcePointer, propertyName, readBudget, cancellationToken);
        var documentBase = JsonLdDocumentBase(document, documentUri, readBudget, cancellationToken);
        var contexts = CaptureContextDocuments(capturedContexts, readBudget, cancellationToken);
        var loaded = new Dictionary<string, JToken>(StringComparer.Ordinal);
        var baseline = ExpandCapturedDocument(root, documentBase, contexts, loaded, readBudget, cancellationToken);
        return await ProbeMemberIriCoreAsync(document, sourcePointer, propertyName, documentBase,
            contexts, loaded, baseline, root, readBudget, cancellationToken).ConfigureAwait(false);
    }

    private static JObject CheckProbeMember(JObject root, string sourcePointer, string propertyName,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        var occurrence = ObjectAtPointer(root, sourcePointer, readBudget, cancellationToken);
        readBudget.ChargeWork(propertyName.Length);
        if (propertyName.StartsWith('@') || occurrence.Property(propertyName, StringComparison.Ordinal) is null)
        {
            throw FederationJson.Invalid("Member expansion requires an existing non-keyword authored member.");
        }
        return occurrence;
    }

    private static async ValueTask<string?> ProbeMemberIriAsync(FederationDocument document, string sourcePointer,
        string propertyName, Uri documentBase, Dictionary<string, FederationDocument> contexts,
        Dictionary<string, JToken> loaded, JArray baseline, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        var root = await ParseDocumentAsync(document, readBudget, cancellationToken).ConfigureAwait(false);
        return await ProbeMemberIriCoreAsync(document, sourcePointer, propertyName, documentBase,
            contexts, loaded, baseline, root, readBudget, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<string?> ProbeMemberIriCoreAsync(FederationDocument document, string sourcePointer,
        string propertyName, Uri documentBase, Dictionary<string, FederationDocument> contexts,
        Dictionary<string, JToken> loaded, JArray baseline, JObject root, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        var occurrence = CheckProbeMember(root, sourcePointer, propertyName, readBudget, cancellationToken);
        var marker = CreateProbeDigest(sourcePointer, propertyName, null, readBudget, cancellationToken);
        var probeSuffix = Convert.ToUInt32(marker[..8], 16);
        var probeTerm = "en-x-" + probeSuffix.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        var predicate = "https://xregistry.invalid/.well-known/jsonld-probe/member/" + marker;
        while (ContainsProperty(root, probeTerm, readBudget, cancellationToken) ||
            ContainsJsonStringValue(root, probeTerm, readBudget, cancellationToken) ||
            ContainsProperty(root, predicate, readBudget, cancellationToken) ||
            ContainsProperty(baseline, predicate, readBudget, cancellationToken) ||
            loaded.Values.Any(context => ContainsProperty(context, probeTerm, readBudget, cancellationToken) ||
                ContainsJsonStringValue(context, probeTerm, readBudget, cancellationToken) ||
                ContainsProperty(context, predicate, readBudget, cancellationToken)))
        {
            probeSuffix = unchecked(probeSuffix + 1);
            probeTerm = "en-x-" + probeSuffix.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
            predicate = AppendProbeSuffix(predicate, ":probe", readBudget, cancellationToken);
        }

        // @vocab coercion expands the original member name in the object's active context.
        // Baseline expansion prevents an authored alias from impersonating the synthetic property.
        // A private-use language tag also remains valid when the occurrence is a language map.
        AddMemberProbeContexts(root, probeTerm, predicate, readBudget, cancellationToken);
        if (root.Property("@context", StringComparison.Ordinal) is null)
        {
            root["@context"] = MemberProbeDefinition(probeTerm, predicate);
        }
        occurrence[probeTerm] = propertyName;
        CheckSerializedJson(root, readBudget, cancellationToken);
        JArray expanded;
        try
        {
            expanded = ExpandCapturedDocument(root, documentBase, contexts, loaded, readBudget, cancellationToken,
                context => AddMemberProbeContexts(context, probeTerm, predicate, readBudget, cancellationToken));
        }
        catch (FederationException exception) when (exception.InnerException is JsonLdProcessorException
        { ErrorCode: JsonLdErrorCode.InvalidValueObject or JsonLdErrorCode.InvalidSetOrListObject })
        {
            // Value, set and list objects cannot contain the synthetic predicate. Confirm that the
            // injected contexts alone preserve semantic expansion before treating the member as a keyword.
            var unprobedRoot = await ParseDocumentAsync(document, readBudget, cancellationToken).ConfigureAwait(false);
            AddMemberProbeContexts(unprobedRoot, probeTerm, predicate, readBudget, cancellationToken);
            if (unprobedRoot.Property("@context", StringComparison.Ordinal) is null)
            {
                unprobedRoot["@context"] = MemberProbeDefinition(probeTerm, predicate);
            }
            var unprobed = ExpandCapturedDocument(unprobedRoot, documentBase, contexts, loaded,
                readBudget, cancellationToken,
                context => AddMemberProbeContexts(context, probeTerm, predicate, readBudget, cancellationToken));
            if (!EqualMemberProbeExpansion(baseline, unprobed, readBudget, cancellationToken)) { throw; }
            return null;
        }
        var iris = new HashSet<string>(StringComparer.Ordinal);
        CollectExpandedProbeIds(expanded, predicate, iris, readBudget, cancellationToken);
        return iris.Count switch
        {
            0 => null,
            1 => iris.Single(),
            _ => throw FederationJson.Invalid("One authored member expanded to competing semantic properties.")
        };
    }

    private static JArray ExpandCapturedDocument(JObject root, Uri documentBase,
        Dictionary<string, FederationDocument> contexts, Dictionary<string, JToken> loaded,
        FederationReadBudget readBudget, CancellationToken cancellationToken, Action<JToken>? transform = null)
    {
        var reordered = new List<(JProperty Name, JToken Previous)>();
        try
        {
            OrderWotNameIndexes(root, readBudget, reordered, cancellationToken);
            return ExpandCapturedDocumentCore(root, documentBase, contexts, loaded, readBudget, token =>
            {
                transform?.Invoke(token);
                OrderWotNameIndexes(token, readBudget, null, cancellationToken);
            }, cancellationToken);
        }
        finally
        {
            for (var index = reordered.Count - 1; index >= 0; index--)
            {
                var (name, previous) = reordered[index];
                if (name.Parent is not null && previous.Parent == name.Parent)
                {
                    name.Remove();
                    previous.AddAfterSelf(name);
                }
            }
        }

    }

    private static JArray ExpandCapturedDocumentCore(JObject root, Uri documentBase,
        Dictionary<string, FederationDocument> contexts, Dictionary<string, JToken> loaded,
        FederationReadBudget readBudget, Action<JToken> transform, CancellationToken cancellationToken)
    {
        FederationException? contextFailure = null;
        var options = new JsonLdProcessorOptions
        {
            Base = documentBase,
            ProcessingMode = JsonLdProcessingMode.JsonLd11,
            RemoteContextLimit = (int)Math.Min(readBudget.Limits.MaxDepth, readBudget.Limits.MaxObjects),
            DocumentLoader = (uri, _) => LoadContext(uri, contexts, loaded, readBudget,
                failure => contextFailure = failure, cancellationToken, transform)
        };
        var typeArraySnapshot = ContainsAuthoredTypeArray(root, readBudget, cancellationToken)
            ? CloneJsonToken(root, readBudget, cancellationToken) : null;
        JArray expanded;
        try
        {
            var warnings = new List<JsonLdProcessorWarning>();
            expanded = ExpandJsonLd(root, options, warnings, readBudget, cancellationToken);
            if (warnings.Count != 0)
            {
                throw FederationJson.Invalid("The captured member produced incomplete JSON-LD expansion.");
            }
        }
        catch (JsonLdProcessorException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (contextFailure is not null) { throw contextFailure; }
            if (exception.ErrorCode == JsonLdErrorCode.ContextOverflow)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "Captured JSON-LD expansion exhausted the remote-context traversal limit.",
                    innerException: exception);
            }
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The captured member or its contexts could not be expanded.", innerException: exception);
        }
        catch (NullReferenceException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (contextFailure is not null) { throw contextFailure; }
            // dotNetRDF 3.5.2 mutates the input before crashing on a null-expanded final @type.
            JArray retry = null!;
            var confirmedNullType = typeArraySnapshot is not null &&
                TryExpandWithFinalTypesMoved(typeArraySnapshot, options, readBudget, cancellationToken, out retry);
            if (contextFailure is not null) { throw contextFailure; }
            if (confirmedNullType)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "A captured JSON-LD @type value is disabled by its active context.",
                    innerException: exception);
            }
            throw;
        }
        catch (InvalidOperationException exception) when (exception.InnerException is FormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "Captured JSON-LD expansion could not compare incompatible input values.", innerException: exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        CheckSerializedJson(expanded, readBudget, cancellationToken);
        return expanded;
    }

    private static void OrderWotNameIndexes(JToken root, FederationReadBudget budget,
        List<(JProperty Name, JToken Previous)>? changes, CancellationToken cancellationToken)
    {
        Visit(root, isContext: false);

        void Visit(JToken value, bool isContext)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (value is JObject obj)
            {
                // dotNetRDF validates @index before creating a later term definition in the same context.
                if (isContext && obj.Property("name", StringComparison.Ordinal) is { Previous: { } previous } name &&
                    (name.Value is JObject term ? term["@id"] : name.Value) is JValue
                    { Value: "td:name" or "https://www.w3.org/2019/wot/td#name" })
                {
                    for (var earlier = obj.First; earlier is JProperty property && !ReferenceEquals(earlier, name); earlier = earlier.Next)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (property.Value is not JObject definition || definition["@index"] is not JValue { Value: "name" }) { continue; }
                        changes?.Add((name, previous));
                        name.Remove();
                        property.AddBeforeSelf(name);
                        break;
                    }
                }
                foreach (var property in obj.Properties())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (property.Value is JContainer) { Visit(property.Value, property.Name == "@context"); }
                }
            }
            else if (value is JArray array)
            {
                foreach (var item in array)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (item is JContainer) { Visit(item, isContext); }
                }
            }
        }
    }

    private static JArray ExpandJsonLd(JObject root, JsonLdProcessorOptions options,
        List<JsonLdProcessorWarning> warnings, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ReserveJsonTokenWork(root, budget, cancellationToken);
        var expanded = JsonLdProcessor.Expand(root, options, warnings);
        cancellationToken.ThrowIfCancellationRequested();
        return expanded;
    }

    internal static bool ContainsAuthoredTypeArray(JToken token, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            if (obj.Property("@type", StringComparison.Ordinal)?.Value is JArray { Count: > 1 }) { return true; }
            foreach (var property in obj.Properties())
            {
                if (property.Name != "@context" &&
                    ContainsAuthoredTypeArray(property.Value, budget, cancellationToken)) { return true; }
            }
        }
        else if (token is JArray array)
        {
            foreach (var child in array.Children())
            {
                if (ContainsAuthoredTypeArray(child, budget, cancellationToken)) { return true; }
            }
        }
        return false;
    }

    private static bool TryExpandWithFinalTypesMoved(JObject root, JsonLdProcessorOptions options,
        FederationReadBudget readBudget, CancellationToken cancellationToken, out JArray expanded)
    {
        cancellationToken.ThrowIfCancellationRequested();
        expanded = null!;
        var authoredJson = SerializeJsonToken(root, readBudget, cancellationToken);
        var probeType = CreateTypeArrayProbe(authoredJson, readBudget, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var typeArrayCount = CountAuthoredTypeArrays(root, readBudget, cancellationToken);
        readBudget.ChargeWork(typeArrayCount);
        for (var targetIndex = 0; targetIndex < typeArrayCount; targetIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var retryRoot = CloneJsonToken(root, readBudget, cancellationToken);
            var currentIndex = 0;
            if (!MoveFinalTypeValues(retryRoot, ref currentIndex, targetIndex, probeType, readBudget,
                cancellationToken)) { continue; }

            try
            {
                var warnings = new List<JsonLdProcessorWarning>();
                var retryExpanded = ExpandJsonLd(retryRoot, options, warnings, readBudget, cancellationToken);
                if (warnings.Count != 0) { continue; }
                CheckSerializedJson(retryExpanded, readBudget, cancellationToken);
                if (!ContainsNullFinalTypeExpansionWithProbe(retryExpanded, probeType, readBudget, cancellationToken))
                {
                    continue;
                }
                expanded = retryExpanded;
                return true;
            }
            catch (JsonLdProcessorException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }
            catch (NullReferenceException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }
            catch (InvalidOperationException exception) when (exception.InnerException is FormatException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }
        }
        return false;
    }

    internal static string CreateTypeArrayProbe(string authoredJson, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + authoredJson.Length);
        var probeType = "urn:xregistry:internal:jsonld-type-probe:" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(authoredJson)))
                .ToLowerInvariant();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + authoredJson.Length + probeType.Length);
            if (!authoredJson.Contains(probeType, StringComparison.Ordinal)) { return probeType; }
            budget.ChargeWork(1L + probeType.Length);
            probeType += "-probe";
        }
    }

    internal static int CountAuthoredTypeArrays(JToken token, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            var count = obj.Property("@type", StringComparison.Ordinal)?.Value is JArray { Count: > 1 } ? 1 : 0;
            foreach (var property in obj.Properties())
            {
                if (property.Name != "@context")
                {
                    count = checked(count + CountAuthoredTypeArrays(property.Value, budget, cancellationToken));
                }
            }
            return count;
        }
        if (token is JArray array)
        {
            var count = 0;
            foreach (var child in array.Children())
            {
                count = checked(count + CountAuthoredTypeArrays(child, budget, cancellationToken));
            }
            return count;
        }
        return 0;
    }

    internal static bool MoveFinalTypeValues(JToken token, ref int currentIndex, int targetIndex, string probeType,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            if (obj.Property("@type", StringComparison.Ordinal)?.Value is JArray { Count: > 1 } types)
            {
                if (currentIndex == targetIndex)
                {
                    budget.ChargeWork(types.Count);
                    var last = CloneJsonToken(types[types.Count - 1]!, budget, cancellationToken);
                    types.RemoveAt(types.Count - 1);
                    types.Insert(0, last);
                    types.Add(probeType);
                    return true;
                }
                currentIndex++;
            }
            foreach (var property in obj.Properties().Where(property => property.Name != "@context"))
            {
                if (MoveFinalTypeValues(property.Value, ref currentIndex, targetIndex, probeType, budget,
                    cancellationToken)) { return true; }
            }
        }
        else if (token is JArray array)
        {
            foreach (var child in array.Children())
            {
                if (MoveFinalTypeValues(child, ref currentIndex, targetIndex, probeType, budget,
                    cancellationToken)) { return true; }
            }
        }
        return false;
    }

    internal static bool ContainsNullFinalTypeExpansionWithProbe(JToken token, string probeType,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            if (obj.Property("@type", StringComparison.Ordinal)?.Value is JArray types)
            {
                var containsProbe = false;
                foreach (var type in types)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (type.Type != JTokenType.String) { continue; }
                    var value = type.Value<string>();
                    if (value?.Length != probeType.Length) { continue; }
                    budget.ChargeWork(probeType.Length);
                    if (StringComparer.Ordinal.Equals(value, probeType))
                    {
                        containsProbe = true;
                        break;
                    }
                }
                if (containsProbe && types.Count > 0 &&
                    (types[0].Type == JTokenType.Null ||
                        types[0].Type == JTokenType.String && types[0].Value<string>() is null))
                {
                    return true;
                }
            }
            foreach (var property in obj.Properties())
            {
                if (ContainsNullFinalTypeExpansionWithProbe(property.Value, probeType, budget,
                    cancellationToken)) { return true; }
            }
        }
        else if (token is JArray array)
        {
            foreach (var child in array.Children())
            {
                if (ContainsNullFinalTypeExpansionWithProbe(child, probeType, budget,
                    cancellationToken)) { return true; }
            }
        }
        return false;
    }

    private static Uri? ResolveReferenceValue(JObject root, JObject occurrence,
        string propertyName, string reference, string digest, Uri documentBase,
        Dictionary<string, FederationDocument> contexts, Dictionary<string, JToken> loaded,
        JArray baseline, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        var marker = "xregistry-reference-" + digest;
        var occupied = new List<string>();
        CollectMarkedIdObjects(baseline, "", marker, occupied, budget, cancellationToken);
        while (occupied.Count != 0)
        {
            marker = AppendProbeSuffix(marker, "-probe", budget, cancellationToken);
            occupied.Clear();
            CollectMarkedIdObjects(baseline, "", marker, occupied, budget, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + 2L * reference.Length + marker.Length);
        var fragment = reference.IndexOf('#', StringComparison.Ordinal);
        var markedReference = (fragment < 0 ? reference : reference[..fragment]) + "#" + marker;
        var authored = occurrence[propertyName]!;
        // A bare @id object keeps the original term's property-scoped context and the
        // JSON-LD exception to non-propagating-context reversion for scalar identifiers.
        occurrence[propertyName] = new JObject { ["@id"] = markedReference };
        var marked = ExpandCapturedDocument(root, documentBase, contexts, loaded, budget, cancellationToken);
        var paths = new List<string>();
        CollectMarkedIdObjects(marked, "", marker, paths, budget, cancellationToken);
        if (paths.Count == 0)
        {
            occurrence[propertyName] = authored;
            return null;
        }
        if (paths.Count != 1)
        {
            throw FederationJson.Invalid("The authored reference value has competing expanded target occurrences.");
        }
        occurrence[propertyName] = new JObject { ["@id"] = reference };
        var resolved = ExpandCapturedDocument(root, documentBase, contexts, loaded, budget, cancellationToken);
        var resolvedObject = ObjectAtPointer(resolved, paths[0], budget, cancellationToken);
        if (resolvedObject["@id"] is not JValue { Type: JTokenType.String } target)
        {
            throw FederationJson.Invalid("The authored reference did not retain its expanded identifier location.");
        }
        var markedObject = ObjectAtPointer(marked, paths[0], budget, cancellationToken);
        markedObject["@id"] = CloneJsonToken(target, budget, cancellationToken);
        CollectMarkedIdObjects(resolved, "", marker, [], budget, cancellationToken);
        ReserveJsonTokenWork(marked, budget, cancellationToken);
        ReserveJsonTokenWork(resolved, budget, cancellationToken);
        if (!JToken.DeepEquals(marked, resolved))
        {
            throw FederationJson.Invalid("The authored reference changed its expanded structure during URI resolution.");
        }
        occurrence[propertyName] = authored;
        return FederationJson.AbsoluteUri(target.Value<string>()!);
    }

    internal static void CollectMarkedIdObjects(JToken token, string pointer, string marker, List<string> paths,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + marker.Length);
        CollectMarkedIdObjectsCore(token, pointer, "#" + marker, paths, budget, cancellationToken);
    }

    private static void CollectMarkedIdObjectsCore(JToken token, string pointer, string markerSuffix,
        List<string> paths,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            if (obj.Property("@value", StringComparison.Ordinal) is not null) { return; }
            if (obj["@id"] is JValue { Type: JTokenType.String } id)
            {
                var idText = id.Value<string>()!;
                if (idText.Length >= markerSuffix.Length)
                {
                    budget.ChargeWork(markerSuffix.Length);
                    if (idText.EndsWith(markerSuffix, StringComparison.Ordinal)) { paths.Add(pointer); }
                }
            }
            foreach (var property in obj.Properties())
            {
                CollectMarkedIdObjectsCore(property.Value,
                    AppendPointer(pointer, property.Name, budget, cancellationToken),
                    markerSuffix, paths, budget, cancellationToken);
            }
        }
        else if (token is JArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                CollectMarkedIdObjectsCore(array[index], AppendPointer(pointer, index.ToString(
                    System.Globalization.CultureInfo.InvariantCulture), budget, cancellationToken),
                    markerSuffix, paths, budget, cancellationToken);
            }
        }
    }

    private static JObject MemberProbeDefinition(string probeTerm, string predicate) => new()
    {
        [probeTerm] = new JObject
        {
            ["@id"] = predicate,
            ["@type"] = "@vocab",
            ["@protected"] = false
        }
    };

    private static void AddMemberProbeContexts(JToken token, string probeTerm, string predicate,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            foreach (var property in SnapshotJsonProperties(obj, budget, cancellationToken))
            {
                if (property.Name == "@context")
                {
                    property.Value = AugmentMemberContext(property.Value, probeTerm, predicate, budget, cancellationToken);
                }
                else
                {
                    AddMemberProbeContexts(property.Value, probeTerm, predicate, budget, cancellationToken);
                }
            }
        }
        else if (token is JArray array)
        {
            foreach (var item in SnapshotJsonItems(array, budget, cancellationToken))
            {
                AddMemberProbeContexts(item, probeTerm, predicate, budget, cancellationToken);
            }
        }
    }

    private static JToken AugmentMemberContext(JToken context, string probeTerm, string predicate,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (context is JObject obj)
        {
            AddMemberProbeContexts(obj, probeTerm, predicate, budget, cancellationToken);
            if (obj.Property(probeTerm, StringComparison.Ordinal) is not null)
            {
                throw FederationJson.Invalid("A captured context conflicts with a member-expansion probe.");
            }
            obj.Add(probeTerm, CloneJsonToken(MemberProbeDefinition(probeTerm, predicate)[probeTerm]!,
                budget, cancellationToken));
        }
        else if (context is JArray array)
        {
            var augmented = new JArray();
            foreach (var item in array)
            {
                var value = AugmentMemberContext(CloneJsonToken(item, budget, cancellationToken), probeTerm,
                    predicate, budget, cancellationToken);
                if (item.Type == JTokenType.Null && value is JArray reset)
                {
                    foreach (var entry in reset) { augmented.Add(CloneJsonToken(entry, budget, cancellationToken)); }
                }
                else { augmented.Add(value); }
            }
            return augmented;
        }
        else if (context.Type == JTokenType.Null)
        {
            return new JArray(JValue.CreateNull(), MemberProbeDefinition(probeTerm, predicate));
        }
        return context;
    }

    internal static void CollectExpandedProbeIds(JToken token, string predicate, HashSet<string> iris,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            if (obj.Property("@value", StringComparison.Ordinal) is not null) { return; }
            JArray? entries = null;
            foreach (var property in obj.Properties())
            {
                if (ProbePropertyMatches(property.Name, predicate, budget, cancellationToken))
                {
                    entries = property.Value as JArray;
                    break;
                }
            }
            if (entries is not null)
            {
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (entry is JObject item && item["@id"] is JValue { Type: JTokenType.String } iri &&
                        iri.Value<string>() is { } value)
                    {
                        budget.ChargeWork(value.Length);
                        iris.Add(value);
                    }
                }
            }
            foreach (var property in obj.Properties())
            {
                CollectExpandedProbeIds(property.Value, predicate, iris, budget, cancellationToken);
            }
        }
        else if (token is JArray array)
        {
            foreach (var item in array) { CollectExpandedProbeIds(item, predicate, iris, budget, cancellationToken); }
        }
    }

    internal static bool EqualMemberProbeExpansion(JToken left, JToken right, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (left.Type != right.Type) { return false; }
        if (left is JObject leftObject && right is JObject rightObject)
        {
            if (leftObject.Count != rightObject.Count) { return false; }
            var jsonLiteral = leftObject["@type"] is JValue { Type: JTokenType.String } leftType &&
                rightObject["@type"] is JValue { Type: JTokenType.String } rightType &&
                leftType.Value<string>() == "@json" && rightType.Value<string>() == "@json";
            foreach (var property in leftObject.Properties())
            {
                budget.ChargeWork(property.Name.Length);
                if (!rightObject.TryGetValue(property.Name, StringComparison.Ordinal, out var value)) { return false; }
                // Discovery never interprets the contents of an @json literal as JSON-LD.
                if (jsonLiteral && property.Name == "@value") { continue; }
                if (!EqualMemberProbeExpansion(property.Value, value!, budget, cancellationToken)) { return false; }
            }
            return true;
        }
        if (left is JArray leftArray && right is JArray rightArray)
        {
            if (leftArray.Count != rightArray.Count) { return false; }
            for (var index = 0; index < leftArray.Count; index++)
            {
                if (!EqualMemberProbeExpansion(leftArray[index], rightArray[index], budget, cancellationToken))
                {
                    return false;
                }
            }
            return true;
        }
        ReserveJsonTokenWork(left, budget, cancellationToken);
        ReserveJsonTokenWork(right, budget, cancellationToken);
        var equal = JToken.DeepEquals(left, right);
        cancellationToken.ThrowIfCancellationRequested();
        return equal;
    }

    private static void CollectAuthoredMembers(JToken token, string pointer,
        List<(string Pointer, JProperty Property)> members, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            foreach (var property in obj.Properties())
            {
                if (property.Name == "@context") { continue; }
                if (!property.Name.StartsWith('@')) { members.Add((pointer, property)); }
                CollectAuthoredMembers(property.Value, AppendPointer(pointer, property.Name, budget, cancellationToken),
                    members, budget, cancellationToken);
            }
        }
        else if (token is JArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                CollectAuthoredMembers(array[index], AppendPointer(pointer, index.ToString(
                    System.Globalization.CultureInfo.InvariantCulture), budget, cancellationToken),
                    members, budget, cancellationToken);
            }
        }
    }
}
