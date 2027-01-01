// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Opc.Ua;
using XRegistry.Federation;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Bindings.OpcUa;

/// <summary>The selected graph and proposed WoTRefreshSummaryDataType fields for an OPC 10100 Refresh.</summary>
public sealed record OpcUaWotRefreshResult(WotCapturedDependencyGraph Graph, OpcUaJsonValue Summary);

/// <summary>Maps the proposed OPC 10100 WoT fields after the host verifies and decodes the companion types.
/// No standard NodeIds, Method signatures or URI-to-manifest mapping are assumed.</summary>
public static class OpcUaWotRefresh
{
    /// <summary>Projects a dependency's optional selectors for a host-supplied WoTDependencyDataType
    /// encoder. Version strings are not converted to floating-point or machine integers.</summary>
    public static OpcUaJsonValue EncodeDependencySelectors(string? requiredVersion, string? requiredCompatibilityLine)
    {
        if (requiredVersion is not null) { ArgumentException.ThrowIfNullOrEmpty(requiredVersion); }
        if (requiredCompatibilityLine is not null) { _ = FederationJson.AbsoluteUri(requiredCompatibilityLine); }
        var fields = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            if (requiredVersion is not null) { writer.WriteString("RequiredVersion", requiredVersion); }
            if (requiredCompatibilityLine is not null) { writer.WriteString("RequiredCompatibilityLine", requiredCompatibilityLine); }
            writer.WriteEndObject();
        });
        return new(fields.RootElement, BuiltInType.ExtensionObject, "WoTDependencyDataType");
    }

    /// <summary>Selects an authorized candidate using string-valued RequiredVersion and the optional
    /// RequiredCompatibilityLine. The target Resource supplies the trusted profile.</summary>
    public static WotResolvedVersion ResolveDependency(OpcUaJsonValue dependency, WotVersionResource target,
        WotReferenceOperator operation)
    {
        ArgumentNullException.ThrowIfNull(target);
        var fields = Structure(dependency, "WoTDependencyDataType");
        var floor = OptionalString(fields, "RequiredVersion");
        var line = OptionalString(fields, "RequiredCompatibilityLine");
        return WotVersionResolver.Resolve(target, new(target.WotId, target.Kind, operation, floor)
        {
            CompatibilityLine = line
        });
    }

    /// <summary>Runs live selection only for absent PublicationContext. Otherwise opens exactly one
    /// authorized channel or pinned manifest and resolves all dependencies from its captured bindings.</summary>
    /// <remarks>URI mapping and access authorization belong to the caller. The manifest opener must
    /// use the supplied digest, never select a channel. The caller supplies independent entry Versions
    /// and trusted immutable contexts. Projection plans require a separate profile.</remarks>
    public static async ValueTask<OpcUaWotRefreshResult> RefreshAsync(OpcUaJsonValue options,
        Func<CancellationToken, ValueTask<WotCapturedDependencyGraph>> live,
        Func<Uri, CancellationToken, ValueTask<PublicationOpenedSnapshot>> openChannel,
        Func<Uri, string, CancellationToken, ValueTask<PublicationOpenedSnapshot>> openManifest,
        IReadOnlyList<string> entryVersions, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(openChannel);
        ArgumentNullException.ThrowIfNull(openManifest);
        ArgumentNullException.ThrowIfNull(entryVersions);
        ArgumentNullException.ThrowIfNull(contexts);
        cancellationToken.ThrowIfCancellationRequested();
        var fields = Structure(options, "WoTRefreshOptionsDataType");
        if (!fields.TryGetProperty("PublicationContext", out var context))
        {
            var liveGraph = await live(cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return Result(liveGraph, null);
        }
        FederationJson.RequireObject(context);
        var uri = FederationJson.AbsoluteUri(FederationJson.String(context, "Uri"));
        var digest = OptionalString(context, "ManifestDigest");
        if (digest is not null && (digest.Length != 71 || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
            !digest.Skip(7).All(char.IsAsciiHexDigitLower)))
        {
            throw Incomplete("A pinned Refresh requires a canonical SHA-256 manifest digest.");
        }
        budget ??= new FederationReadBudget();
        var entries = new List<string>();
        foreach (var entry in entryVersions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(entry);
            budget.ChargeWork(1L + entry.Length);
            entries.Add(entry);
        }
        var retained = WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, budget, cancellationToken);
        budget.ChargeRequest();
        try
        {
            var pending = digest is null ? openChannel(uri, cancellationToken) : openManifest(uri, digest, cancellationToken);
            var snapshot = await pending.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot is null || digest is null && snapshot.OpenRecord.Channel is null ||
                digest is not null && snapshot.OpenRecord.Snapshot.Digest != digest)
            {
                throw Incomplete("Refresh did not open the requested publication context.");
            }
            var graph = await WotPublicationGraphValidator.ReadBoundRefreshAsync(snapshot, entries, retained,
                budget, cancellationToken).ConfigureAwait(false);
            return Result(graph, snapshot.OpenRecord.Snapshot.Digest);
        }
        catch (PublicationException exception) when (exception.Code is "object_not_found" or "unavailable" or
            "bundle_object_missing" or "unsupported_required_extension" or "missing_profile_extension" or
            "unsupported_binding" or "unsupported_operation" or "unsupported_version" or "snapshot_identity_mismatch")
        {
            throw Incomplete("The required publication context or object is unavailable.", exception);
        }
        catch (FederationException exception) when (exception.Diagnostic is null &&
            exception.Code is FederationErrorCode.NotFound or FederationErrorCode.Unavailable or
                FederationErrorCode.UnsupportedOperation or FederationErrorCode.UnsupportedBinding or
                FederationErrorCode.UnsupportedVersion or FederationErrorCode.InvalidPackage or FederationErrorCode.Ambiguous)
        {
            throw Incomplete("Refresh requires complete supported captured bindings.", exception);
        }
    }

    private static OpcUaWotRefreshResult Result(WotCapturedDependencyGraph graph, string? digest)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var summary = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            if (digest is not null) { writer.WriteString("ManifestDigest", digest); }
            writer.WriteEndObject();
        });
        return new(graph, new(summary.RootElement, BuiltInType.ExtensionObject, "WoTRefreshSummaryDataType"));
    }

    private static JsonElement Structure(OpcUaJsonValue value, string name)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.BuiltInType != BuiltInType.ExtensionObject || value.DataTypeName != name ||
            value.Value.ValueKind != JsonValueKind.Object)
        {
            throw FederationJson.Invalid($"Expected a decoded {name} ExtensionObject.");
        }
        return value.Value;
    }

    private static string? OptionalString(JsonElement fields, string name) =>
        fields.TryGetProperty(name, out _) ? FederationJson.String(fields, name) : null;

    private static FederationException Incomplete(string detail, Exception? cause = null) =>
        new(FederationErrorCode.InvalidPackage, detail, "closure-incomplete", cause);
}
