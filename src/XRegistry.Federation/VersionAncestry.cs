// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

internal static class VersionAncestry
{
    internal static void Validate(IReadOnlyDictionary<string, string> ancestors, bool singleRoot,
        FederationReadBudget budget, CancellationToken cancellationToken, Func<string, bool>? isExternal = null)
    {
        var depths = new Dictionary<string, int>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();
        var roots = 0;
        foreach (var (version, ancestor) in ancestors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (version == ancestor) { roots++; }
            active.Clear();
            path.Clear();
            var current = version;
            var tailDepth = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (depths.TryGetValue(current, out tailDepth)) { break; }
                if (!active.Add(current))
                {
                    throw FederationJson.Invalid("Captured Version ancestry contains a cycle.");
                }
                path.Add(current);
                budget.CheckDepth(path.Count);
                if (!ancestors.TryGetValue(current, out var next))
                {
                    if (isExternal?.Invoke(current) == true) { break; }
                    throw FederationJson.Invalid("Captured Version ancestry names an absent Version.");
                }
                if (next == current) { break; }
                current = next;
            }
            for (var index = path.Count - 1; index >= 0; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                budget.CheckDepth(++tailDepth);
                depths.Add(path[index], tailDepth);
            }
        }
        if (singleRoot && roots != 1)
        {
            throw FederationJson.Invalid("The captured Resource requires exactly one Version ancestry root.");
        }
    }
}
