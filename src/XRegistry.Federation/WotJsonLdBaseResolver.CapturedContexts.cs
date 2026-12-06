// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    private static void CheckCapturedContextUris(JsonElement root, FederationReadBudget budget, CancellationToken token)
    {
        Visit(root, context: false);

        void Visit(JsonElement value, bool context)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray()) { Visit(item, context); }
            }
            else if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var member in value.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (member.NameEquals("@context"u8))
                    {
                        Visit(member.Value, context: true);
                    }
                    else if (context && member.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var field in member.Value.EnumerateObject())
                        {
                            token.ThrowIfCancellationRequested();
                            budget.ChargeWork();
                            if (field.NameEquals("@context"u8)) { Visit(field.Value, context: true); }
                            else if (field.NameEquals("@id"u8) || field.NameEquals("@reverse"u8) ||
                                field.NameEquals("@type"u8)) { CheckUri(field.Value); }
                            else if (field.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                            {
                                Visit(field.Value, context: false);
                            }
                        }
                    }
                    else if (context && member.Value.ValueKind == JsonValueKind.String)
                    {
                        CheckUri(member.Value);
                    }
                    else if (member.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        Visit(member.Value, context: false);
                    }
                }
            }
            else if (context)
            {
                CheckUri(value);
            }
        }

        void CheckUri(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String) { return; }
            var text = value.GetString()!;
            budget.ChargeWork(text.Length);
            RequireSupportedJsonLdUriReference(text);
        }
    }

    internal readonly record struct CapturedContextLayer(JsonElement Context, Uri Base, bool IsRemote,
        IReadOnlyDictionary<string, JsonElement>? Definitions, bool Propagate, int Depth);

    internal sealed class CapturedContextSource
    {
        private readonly Dictionary<string, FederationDocument> documents;
        private readonly Dictionary<string, JsonElement> loaded = new(StringComparer.Ordinal);
        private readonly FederationReadBudget budget;
        private readonly Action<string>? warning;

        internal CapturedContextSource(IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
            FederationReadBudget budget, CancellationToken cancellationToken, Action<string>? warning = null)
        {
            this.budget = budget;
            this.warning = warning;
            documents = CaptureContextDocuments(capturedContexts, budget, cancellationToken);
        }

        internal void ReportWarning(string message) => warning?.Invoke(message);

        internal IEnumerable<JsonElement> LoadedContexts => loaded.Values;

        internal (Uri Base, JsonElement Context) Load(Uri uri, CancellationToken cancellationToken)
        {
            var (key, document, documentBase) = ResolveCapturedContext(uri, documents, budget, cancellationToken,
                missingDiagnostic: "loading remote context failed");
            if (!loaded.TryGetValue(key, out var context))
            {
                JsonElement json;
                try
                {
                    json = ReadCapturedContext(document, budget, cancellationToken);
                    CheckCapturedContextUris(json, budget, cancellationToken);
                }
                catch (FederationException error) when (error.Code == FederationErrorCode.InvalidPackage)
                {
                    throw new FederationException(error.Code, "The captured JSON-LD context document is invalid.",
                        "invalid remote context", error);
                }
                // JsonElement property lookup is linear in the number of properties.
                budget.ChargeWork(document.Length);
                if (!json.TryGetProperty("@context", out context))
                {
                    throw InvalidJsonLd("invalid remote context", "A captured remote JSON-LD document must contain @context.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                loaded.Add(key, context);
            }

            return (documentBase, context);
        }

        internal void VisitLayers(JsonElement context, Uri contextBase, Action<CapturedContextLayer> apply,
            CancellationToken cancellationToken, bool propagate = true, Action<bool>? beginContext = null,
            HashSet<string>? remotePath = null, bool validatingScope = false, int initialDepth = 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var active = remotePath ?? new HashSet<string>(StringComparer.Ordinal);
            Visit(context, contextBase, initialDepth, hops: 0, begin: true, propagate);

            void Visit(JsonElement entry, Uri entryBase, int depth, int hops, bool begin, bool inheritedPropagation)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                CheckDepth(depth);

                var propagation = inheritedPropagation;
                Dictionary<string, JsonElement>? definitions = null;
                JsonElement import = default;
                if (entry.ValueKind == JsonValueKind.Object)
                {
                    definitions = ReadObject(entry, allowImport: true, out import);
                    if (definitions.TryGetValue("@version", out var version) &&
                        (version.ValueKind != JsonValueKind.Number || !version.TryGetDecimal(out var number) || number != 1.1m))
                    {
                        throw InvalidJsonLd("invalid @version value", "A JSON-LD @version must be the number 1.1.");
                    }
                    if (definitions.TryGetValue("@propagate", out var directive))
                    {
                        if (directive.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            throw InvalidJsonLd("invalid @propagate value", "A JSON-LD @propagate must be a boolean.");
                        }
                        if (begin) { propagation = directive.GetBoolean(); }
                    }
                }
                if (begin) { beginContext?.Invoke(propagation); }

                switch (entry.ValueKind)
                {
                    case JsonValueKind.Null:
                        Apply(new(entry, entryBase, IsRemote: hops != 0, Definitions: null, propagation, depth));
                        break;
                    case JsonValueKind.Object:
                        var local = definitions!;
                        if (import.ValueKind != JsonValueKind.Undefined)
                        {
                            if (import.ValueKind != JsonValueKind.String)
                            {
                                throw InvalidJsonLd("invalid @import value", "A JSON-LD @import must be a URI string.");
                            }

                            budget.CheckHops(active.Count + 1);
                            CheckDepth(depth + 1);
                            var importUri = ResolveContextLocation(import.GetString()!, entryBase, budget, cancellationToken);
                            var (_, importedContext) = Load(importUri, cancellationToken);
                            var merged = ReadObject(importedContext, allowImport: false, out _);
                            foreach (var (name, value) in local)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                budget.ChargeWork(1L + name.Length);
                                merged[name] = value;
                            }
                            local = merged;
                        }
                        if (local.TryGetValue("@propagate", out var mergedDirective) &&
                            mergedDirective.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            throw InvalidJsonLd("invalid @propagate value", "A JSON-LD @propagate must be a boolean.");
                        }
                        Apply(new(entry, entryBase, IsRemote: hops != 0, local, propagation, depth));
                        break;
                    case JsonValueKind.Array when begin:
                        foreach (var item in entry.EnumerateArray())
                        {
                            Visit(item, entryBase, depth + 1, hops, begin: false, propagation);
                        }
                        break;
                    case JsonValueKind.String:
                        var uri = ResolveContextLocation(entry.GetString()!, entryBase, budget, cancellationToken);
                        var key = uri.AbsoluteUri;
                        budget.ChargeWork(2L * key.Length);
                        if (validatingScope && active.Contains(key)) { break; }
                        budget.CheckHops(active.Count + 1);
                        CheckDepth(depth + 1);
                        if (!active.Add(key))
                        {
                            throw InvalidJsonLd("recursive context inclusion", "A captured JSON-LD context contains a remote context cycle.");
                        }

                        try
                        {
                            var (effectiveBase, remote) = Load(uri, cancellationToken);
                            Visit(remote, effectiveBase, depth + 1, hops + 1, begin: true, inheritedPropagation: true);
                        }
                        finally
                        {
                            active.Remove(key);
                        }
                        break;
                    default:
                        throw InvalidJsonLd("invalid local context",
                            "A JSON-LD context must be null, an object, a URI, or an array of those values.");
                }
            }

            void CheckDepth(int depth)
            {
                budget.CheckDepth(depth);
                if (depth > 256)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "Captured JSON-LD context traversal exceeds 256 levels.");
                }
            }

            void Apply(CapturedContextLayer layer)
            {
                apply(layer);
                cancellationToken.ThrowIfCancellationRequested();
            }

            Dictionary<string, JsonElement> ReadObject(JsonElement entry, bool allowImport, out JsonElement import)
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    throw InvalidJsonLd("invalid remote context", "An imported JSON-LD context must be an object.");
                }

                import = default;
                var definitions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in entry.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (property.NameEquals("@import"u8))
                    {
                        if (!allowImport)
                        {
                            throw InvalidJsonLd("invalid context entry", "An imported JSON-LD context must not contain @import.");
                        }
                        if (import.ValueKind != JsonValueKind.Undefined)
                        {
                            throw FederationJson.Invalid("A JSON-LD context contains a duplicate @import.");
                        }
                        import = property.Value;
                        continue;
                    }

                    var name = property.Name;
                    budget.ChargeWork(name.Length);
                    if (!definitions.TryAdd(name, property.Value))
                    {
                        throw FederationJson.Invalid("A JSON-LD context contains a duplicate definition.");
                    }
                }
                return definitions;
            }
        }
    }
}
