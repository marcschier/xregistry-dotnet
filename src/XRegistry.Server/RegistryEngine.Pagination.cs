// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private readonly QueryCursorStore _queryCursors;

    private WotDiscoveryVisibility DiscoveryVisibility(RegistryOperationContext context)
    {
        var visibility = _options.WotDiscoveryAccess?.Invoke(context.Caller) ?? WotDiscoveryVisibility.None;
        return Enum.IsDefined(visibility) ? visibility : throw new InvalidOperationException("Unknown WoT discovery visibility.");
    }

    private async ValueTask<RegistryResult> ContinueQueryAsync(RegistryOperation operation, RegistryOperationContext context,
        RequestFlags flags, CancellationToken cancellationToken)
    {
        using var budget = new QueryBudget(_options.QueryLimits, _options.TimeProvider, cancellationToken);
        var found = _queryCursors.Find(flags.Cursor!, ServerJson.Key(operation.Path) + operation.Path.ViewSuffix, PublicRoot.AbsoluteUri.TrimEnd('/'),
            QueryBinding.Caller(context.Caller, budget, DiscoveryVisibility(context)));
        if (found.Cursor.CheckCapabilities)
        {
            using var configuration = await _persistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (LoadCapabilities(configuration, cancellationToken).Revision != found.Cursor.CapabilitiesRevision)
            {
                _queryCursors.Invalidate(found.Cursor);
                throw ServerErrors.Create("bad_cursor", operation.Path.EscapedPath, "The enabled capability profile changed; start a new query.");
            }
        }

        foreach (var dependency in found.Cursor.Dependencies)
        {
            var allowed = await budget.AuthorizeAsync(ct => _authorization.AuthorizeAsync(context.Caller, RegistryAccess.Read,
                RegistryPath.Parse(dependency), ct)).ConfigureAwait(false);
            if (!allowed)
            {
                _queryCursors.Invalidate(found.Cursor);
                throw ServerErrors.Create("forbidden", operation.Path.EscapedPath, "Authorization for the retained result set has been revoked.");
            }
        }

        _queryCursors.Check(found.Cursor);
        var result = found.Cursor.Result(found.Page, operation.Path, Limits.Json with { MaxBytes = Math.Min(Limits.MaxResponseBytes, _options.QueryLimits.MaxPageBytes) });
        if (context.PrepareResponseAsync is { } prepare)
        {
            await budget.PrepareAsync(ct => prepare(result, ct)).ConfigureAwait(false);
        }

        budget.Spend();
        _queryCursors.Check(found.Cursor);
        return result;
    }

    /// <summary>Describes a request with query parameters, including a model-independent retained-page continuation.</summary>
    public async ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
        RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        await AuthorizeRequestAsync(action, path, context, cancellationToken).ConfigureAwait(false);
        if (parameters.Any(static parameter => parameter.Key == "cursor"))
        {
            var flags = RequestFlags.Parse(new(action, path) { Parameters = parameters }, Limits);
            using var budget = new QueryBudget(_options.QueryLimits, _options.TimeProvider, cancellationToken);
            var page = _queryCursors.Find(flags.Cursor!, ServerJson.Key(path) + path.ViewSuffix, PublicRoot.AbsoluteUri.TrimEnd('/'),
                QueryBinding.Caller(context.Caller, budget, DiscoveryVisibility(context)));
            return new(path, page.Cursor.ModelRevision, null, [RegistryAction.Read, RegistryAction.Head]);
        }

        return await DescribeCoreAsync(action, path, context, parameters, cancellationToken).ConfigureAwait(false);
    }

    private sealed partial class Request
    {
        private PreparedQueryCursor? _pendingCursor;

        private bool ShouldStartPagination() =>
            _capabilities.Pagination && (_operation.Action is RegistryAction.Read or RegistryAction.Head) &&
            (!_operation.RequireExplicitPageLimit || _flags.Limit.HasValue);

        private async ValueTask<RegistryResult> PreparePageAsync(RegistryPath path)
        {
            QueryWork.Spend();
            _readDependencies.Add(ServerJson.Key(path));
            var children = await OrderedChildrenAsync(path, "").ConfigureAwait(false);

            if (children.Count > _engine._options.QueryLimits.MaxCursorRecords)
            {
                throw ServerErrors.Create("too_large", path.EscapedPath, "The frozen result set exceeds its record budget.");
            }

            var maximum = Math.Min(_engine.Limits.MaxResponseBytes, _engine._options.QueryLimits.MaxPageBytes);
            var perPage = (int)Math.Min(_flags.Limit ?? ulong.MaxValue, (ulong)_engine._options.QueryLimits.MaxPageRecords);
            var pages = new List<FrozenQueryPage>();
            var current = new JsonObject();
            Dictionary<string, InlinedRegistryDocument>? currentDocuments = null;
            List<NestedDescriptorMetadata>? currentDescriptors = null;
            long currentBytes = 2;
            long bytes = 0;
            var total = 0;
            foreach (var entity in children)
            {
                QueryWork.Spend();
                var logical = LogicalChild(path, entity);
                if (!await IsReadablePageEntityAsync(logical).ConfigureAwait(false))
                {
                    continue;
                }

                var id = LeafId(entity.Key);
                _inlinedDocuments = null;
                _nestedDescriptors = null;
                var metadata = await RenderEntityAsync(logical, _flags.Inline, "/" + Pointer(id)).ConfigureAwait(false);
                var own = ServerJson.Own(metadata, _engine.Limits.Json with { MaxBytes = maximum });
                var itemBytes = PropertyNameSize(id) + own.EncodedByteCount;
                if (itemBytes + 2 > maximum)
                {
                    throw ServerErrors.Create("too_large", logical.EscapedPath, "One projected record cannot fit within the page byte budget.");
                }

                if (current.Count >= perPage || currentBytes + itemBytes + (current.Count == 0 ? 0 : 1) > maximum)
                {
                    Finish();
                }

                currentBytes += itemBytes + (current.Count == 0 ? 0 : 1);
                current[id] = metadata;
                if (_inlinedDocuments is { } documents)
                {
                    QueryWork.Spend(documents.Count);
                    currentDocuments ??= new(StringComparer.Ordinal);
                    foreach (var item in documents) { currentDocuments.TryAdd(item.Key, item.Value); }
                }
                if (_nestedDescriptors is { } descriptors)
                {
                    QueryWork.Spend(descriptors.Count);
                    (currentDescriptors ??= []).AddRange(descriptors);
                }
                total++;
                if (bytes + currentBytes > _engine._options.QueryLimits.MaxCursorBytes)
                {
                    throw ServerErrors.Create("too_large", path.EscapedPath, "The frozen result set exceeds its byte budget.");
                }
            }

            if (current.Count != 0 || pages.Count == 0)
            {
                Finish();
            }

            if (pages.Count == 1 && !_operation.RetainSinglePageCursor)
            {
                var self = new RegistryPageLink("self", new Uri("", UriKind.Relative))
                {
                    Offset = total == 0 ? null : 0UL,
                    Limit = _flags.Limit ?? (ulong)_engine._options.QueryLimits.MaxPageRecords
                };
                return new(RegistryResultKind.Success, path, RegistryJson.Parse(pages[0].Json, _engine.Limits.Json with { MaxBytes = maximum }))
                {
                    ContentType = "application/json; charset=utf-8",
                    InlinedDocuments = pages[0].InlinedDocuments,
                    NestedDescriptors = pages[0].NestedDescriptors,
                    Page = new((ulong)total, null, [self])
                };
            }

            var candidate = new PreparedQueryCursor(ServerJson.Key(path) + path.ViewSuffix, _engine.PublicRoot.AbsoluteUri.TrimEnd('/'),
                ModelRevision(_snapshot), QueryBinding.Caller(_context.Caller, QueryWork, _discoveryVisibility),
                QueryBinding.Query(_operation.Parameters, _flags.FilterGroups,
                    _operation.InlinePaths.Count == 0 ? [] : _flags.Inline, QueryWork),
                pages.ToArray(), _readDependencies.Order(StringComparer.Ordinal).ToArray(), total,
                _flags.Limit ?? (ulong)_engine._options.QueryLimits.MaxPageRecords,
                _engine._options.TimeProvider.GetUtcNow() + _engine._options.QueryLimits.CursorLifetime,
                _engine._options.TimeProvider.GetTimestamp(), _capabilities.Revision,
                _engine._options.AllowCapabilityUpdates || _capabilities.Mutable("capabilities") || _snapshot.Find(CapabilitiesKey) is not null);
            if (candidate.ChargedBytes > _engine._options.QueryLimits.MaxCursorBytes)
            {
                throw ServerErrors.Create("too_large", path.EscapedPath, "The complete cursor metadata exceeds its retention budget.");
            }

            _pendingCursor = candidate;
            return candidate.Result(0, path, _engine.Limits.Json with { MaxBytes = maximum });

            void Finish()
            {
                QueryWork.Spend(current.Count + 1);
                if (pages.Count >= _engine._options.QueryLimits.MaxCursorTokens)
                {
                    throw ServerErrors.Create("too_large", path.EscapedPath, "The result requires too many retained page tokens.");
                }

                var json = ServerJson.Encode(current, maximum);
                _ = RegistryJson.Parse(json, _engine.Limits.Json with { MaxBytes = maximum });
                pages.Add(new(json, current.Count, (ulong)(total - current.Count), currentDocuments?.Values.ToArray() ?? [],
                    currentDescriptors?.ToArray() ?? []));
                bytes += json.Length;
                current = new JsonObject();
                currentDocuments = null;
                currentDescriptors = null;
                currentBytes = 2;
            }
        }

        private async ValueTask<bool> IsReadablePageEntityAsync(RegistryPath path)
        {
            if (!await CanReadAsync(path).ConfigureAwait(false))
            {
                return false;
            }

            return path.Kind != RegistryPathKind.Resource || Require(ResourceKey(path)).Attributes["xref"] is not null ||
                await VersionForReadAsync(path).ConfigureAwait(false) is not null;
        }
    }
}
