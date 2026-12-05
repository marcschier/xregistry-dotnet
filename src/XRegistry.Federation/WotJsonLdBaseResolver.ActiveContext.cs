// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    internal sealed record ActiveContext(ContextDefaults Defaults, ContextTerms Terms, ActiveContext? Previous = null)
    {
        internal ActiveContext(Uri documentBase) : this(new ContextDefaults(documentBase), new ContextTerms()) { }

        internal ActiveContext Apply(JsonElement context, Uri contextBase, CapturedContextSource source,
            FederationReadBudget budget, CancellationToken cancellationToken, bool propagate = true,
            bool overrideProtected = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ApplyCore(context, contextBase, source, budget, propagate, overrideProtected,
                new(StringComparer.Ordinal), contextDepth: 0, cancellationToken);
        }

        private ActiveContext ApplyCore(JsonElement context, Uri contextBase, CapturedContextSource source,
            FederationReadBudget budget, bool propagate, bool overrideProtected, HashSet<string> remotePath,
            int contextDepth, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = this;
            source.VisitLayers(context, contextBase, ApplyLayer, cancellationToken, propagate, BeginContext,
                remotePath, validatingScope: contextDepth > 0, initialDepth: contextDepth);
            return result;

            void BeginContext(bool propagates)
            {
                if (!propagates && result.Previous is null)
                {
                    budget.ChargeWork();
                    result = result with { Previous = result };
                }
            }

            void ApplyLayer(CapturedContextLayer layer)
            {
                var defaults = result.Defaults.Apply(layer, budget, cancellationToken);
                var terms = result.Terms.Apply(layer, defaults.Base, budget, cancellationToken,
                    overrideProtected: overrideProtected && !layer.IsRemote, warning: source.ReportWarning);
                var previous = layer.Definitions is null && layer.Propagate ? null : result.Previous;
                budget.ChargeWork();
                result = new(defaults, terms, previous);

                if (layer.Definitions is not { } definitions) { return; }
                foreach (var (name, authored) in definitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + name.Length);
                    if (authored.ValueKind == JsonValueKind.Object &&
                        terms.Mappings.TryGetValue(name, out var term) && term.Scope is { } scope)
                    {
                        try
                        {
                            _ = result.ApplyCore(scope.Context, scope.Base, source, budget, propagate: true,
                                overrideProtected: true, remotePath, layer.Depth + 1, cancellationToken);
                        }
                        catch (FederationException error) when (error.Code == FederationErrorCode.InvalidPackage)
                        {
                            throw new FederationException(error.Code, "A JSON-LD term has an invalid scoped @context.",
                                "invalid scoped context", error);
                        }
                    }
                }
            }
        }

        internal ActiveContext ApplyScope(ContextScope scope, CapturedContextSource source, FederationReadBudget budget,
            bool propertyScope, CancellationToken cancellationToken) =>
            Apply(scope.Context, scope.Base, source, budget, cancellationToken,
                propagate: propertyScope, overrideProtected: propertyScope);
    }
}
