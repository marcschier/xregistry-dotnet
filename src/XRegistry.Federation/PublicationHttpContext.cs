// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Client;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>Opens the checked snapshot advertised by an HTTP Publication context link.</summary>
public static class PublicationHttpContext
{
    /// <summary>The absolute relation type for a Publication open record.</summary>
    public const string Relation = "https://xregistry.io/workingdrafts/publication/context";

    /// <summary>Opens the advertised Publication and checks that the actual HTTP root identifies its captured Registry.</summary>
    /// <remarks>Supply the metadata, URI and Link fields from the same successful Registry root response.
    /// This checks the case-sensitive Registry ID, any supplied root XID, and the Core revision
    /// attributes present in both roots. It does not prove that the
    /// rest of the projected graph, navigation, or Document responses match the snapshot.</remarks>
    public static async ValueTask<PublicationOpenedSnapshot> OpenVerifiedAdvertisedSnapshotAsync(Uri responseUri,
        RegistryJson rootMetadata, IEnumerable<string> linkFields,
        Func<Uri, CancellationToken, ValueTask<FederationDocument?>> readContext, PublicationReadClient reader,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootMetadata);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        var root = rootMetadata.RootElement;
        var id = RegistryIdentity(root, budget, cancellationToken);
        try
        {
            var snapshot = await OpenAdvertisedSnapshotAsync(responseUri, linkFields, readContext, reader,
                budget, cancellationToken)
                .ConfigureAwait(false);
            var captured = FederationJson.Parse(snapshot.ReadRetainedRegistryBytes(cancellationToken), budget, cancellationToken);
            snapshot.CheckRetainedContextPolicy(cancellationToken);
            if (!string.Equals(id, RegistryIdentity(captured, budget, cancellationToken), StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The HTTP root identifies a different Registry than its advertised Publication.");
            }
            CheckRegistryRevision(root, captured, budget, cancellationToken);
            snapshot.CheckRetainedContextPolicy(cancellationToken);
            return snapshot;
        }
        catch (PublicationException exception) when (exception.Code == "policy_denied")
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The advertised Publication is no longer authorized.", innerException: exception);
        }
    }

    /// <summary>Reads one advertised open record, then verifies its pinned manifest and Registry.</summary>
    /// <remarks>Supply the URI and Link fields of the actual root response. The caller authorizes the context
    /// destination and any redirects and supplies a Publication reader with its own binding policy.
    /// Cancellation stops waiting for that callback; the callback still owns its work. This does
    /// not prove that the projected HTTP representation or its navigation matches the verified snapshot.</remarks>
    public static async ValueTask<PublicationOpenedSnapshot> OpenAdvertisedSnapshotAsync(Uri responseUri,
        IEnumerable<string> linkFields, Func<Uri, CancellationToken, ValueTask<FederationDocument?>> readContext,
        PublicationReadClient reader, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(responseUri);
        ArgumentNullException.ThrowIfNull(linkFields);
        ArgumentNullException.ThrowIfNull(readContext);
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        RequireHttpDestination(responseUri);
        IReadOnlyList<RegistryHttpLink> links;
        try { links = RegistryHttpLink.Parse(ChargeLinkFields(linkFields, budget, cancellationToken)); }
        catch (InvalidDataException exception)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage, "Invalid HTTP Publication Link fields.",
                innerException: exception);
        }

        RegistryHttpLink? selected = null;
        foreach (var link in links)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + link.Reference.Length);
            if (!link.Relations.Contains(Relation, StringComparer.Ordinal) || link.Parameters.ContainsKey("anchor")) { continue; }
            if (selected is not null)
            {
                throw new FederationException(FederationErrorCode.Ambiguous, "The HTTP response advertises more than one Publication context.");
            }
            selected = link;
        }
        if (selected is null)
        {
            throw new FederationException(FederationErrorCode.NotFound, "The HTTP response does not advertise a Publication context.");
        }
        var absolute = FederationJson.DocumentUrlReference(selected.Reference, budget, cancellationToken);
        CheckAuthority(selected.Reference, absolute);
        if (!DocumentUriReference.TryResolve(responseUri, selected.Reference, out var destination))
        {
            throw FederationJson.Invalid("The Publication context Link target cannot be resolved.");
        }
        if (absolute || selected.Reference.StartsWith("//", StringComparison.Ordinal))
        {
            RejectReinterpretedHost(selected.Reference, destination);
        }
        RequireHttpDestination(destination);
        budget.ReserveReads(0, 1);
        cancellationToken.ThrowIfCancellationRequested();
        FederationDocument? context;
        try
        {
            var pending = readContext(destination, cancellationToken);
            context = pending.IsCompletedSuccessfully ? pending.Result :
                await pending.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Caller policy denied the advertised HTTP Publication context.", innerException: exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The advertised Publication context is unavailable.");
        }
        budget.CheckObjectBytes(context.Length);
        budget.ChargeBytes(context.Length);
        if (context.Origin is { } origin)
        {
            budget.ChargeWork(1L + origin.Length);
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var effective))
            {
                throw FederationJson.Invalid("The Publication context retrieval origin must be an absolute URI.");
            }
            RequireHttpDestination(effective);
        }
        if (context.ContentType is { } contentType)
        {
            budget.ChargeWork(1L + contentType.Length);
            if (!FederationJson.TryParseConcreteMediaType(contentType, out var parsed) ||
                !(string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                    parsed.MediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true))
            {
                throw FederationJson.Invalid("The HTTP Publication context must carry JSON.");
            }
        }
        budget.ChargeWork(context.Length);
        try
        {
            var open = PublicationOpenRecord.Parse(context.ExactBytes, new()
            {
                MaxBytes = budget.Limits.MaxObjectBytes,
                MaxDepth = budget.Limits.MaxJsonDepth
            });
            if (open.Snapshot.Size > budget.Limits.MaxObjectBytes || open.Registry.Size > budget.Limits.MaxObjectBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The advertised manifest or Registry Document exceeds the object limit.");
            }
            ReservePinnedReads((long)open.Snapshot.Size + (long)open.Registry.Size, 2);
            return await reader.OpenRecordAsync(open, budget.Limits.MaxObjectBytes, ReservePinnedReads, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PublicationException exception)
        {
            var code = exception.Code switch
            {
                "unsupported_binding" => FederationErrorCode.UnsupportedBinding,
                "unsupported_version" => FederationErrorCode.UnsupportedVersion,
                "unsupported_operation" or "unsupported_required_extension" or "atomic_capture_provenance_unsupported" or
                    "atomic_capture_unavailable" or "missing_profile_extension" => FederationErrorCode.UnsupportedOperation,
                "binding_mismatch" or "inconsistent_snapshot" or "snapshot_identity_mismatch" or
                    "registry_mapping_mismatch" => FederationErrorCode.InconsistentSnapshot,
                "size_mismatch" or "digest_mismatch" => FederationErrorCode.IntegrityError,
                "policy_denied" => FederationErrorCode.PolicyDenied,
                "unavailable" or "object_not_found" => FederationErrorCode.Unavailable,
                "object_limit" or "byte_limit" or "node_limit" or "depth_limit" => FederationErrorCode.LimitExceeded,
                _ => FederationErrorCode.InvalidPackage
            };
            throw new FederationException(code, "The advertised Publication could not be verified.", innerException: exception);
        }

        void ReservePinnedReads(long bytes, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ReserveReads(bytes, count, sourceCount: 0, workCount: bytes);
        }
    }

    private static IEnumerable<string> ChargeLinkFields(IEnumerable<string> fields, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        using var enumerator = fields.GetEnumerator();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!enumerator.MoveNext()) { yield break; }
            cancellationToken.ThrowIfCancellationRequested();
            var field = enumerator.Current ?? throw new InvalidDataException("An HTTP Link field must not be null.");
            budget.ChargeWork(1L + field.Length);
            yield return field;
        }
    }

    internal static void CheckRegistryRevision(JsonElement observed, JsonElement retained,
        FederationReadBudget budget, CancellationToken token)
    {
        Check("specversion");
        Check("epoch");
        Check("createdat");
        Check("modifiedat");

        void Check(string name)
        {
            token.ThrowIfCancellationRequested();
            if (observed.TryGetProperty(name, out var actual) && retained.TryGetProperty(name, out var expected) &&
                !PublicationJson.Equal(expected, actual, null, token, budget.ChargeWork))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    $"The HTTP Registry root's {name} differs from its retained Publication.");
            }
        }
    }

    internal static string RegistryIdentity(JsonElement root, FederationReadBudget budget, CancellationToken token)
    {
        FederationJson.RequireObject(root);
        var id = FederationJson.String(root, "registryid");
        budget.ChargeWork(1L + id.Length);
        token.ThrowIfCancellationRequested();
        if (!FederationSyntax.Id(id) ||
            root.TryGetProperty("xid", out var xid) && (xid.ValueKind != JsonValueKind.String || xid.GetString() != "/"))
        {
            throw FederationJson.Invalid("A Publication projection root must identify a Registry.");
        }
        return id;
    }

    private static void RequireHttpDestination(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            !uri.IsWellFormedOriginalString() || uri.Fragment.Length != 0)
        {
            throw FederationJson.Invalid("An absolute, credential-free HTTP Publication context URI without a fragment is required.");
        }
        CheckAuthority(uri.OriginalString, absolute: true);
        RejectReinterpretedHost(uri.OriginalString, uri);
    }

    private static void RejectReinterpretedHost(string reference, Uri uri)
    {
        if (DocumentUriReference.ReinterpretsIpv4Host(reference, uri))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The HTTP Publication context host cannot be represented without changing its address.");
        }
    }

    private static void CheckAuthority(string reference, bool absolute)
    {
        if (absolute && !reference.AsSpan(reference.IndexOf(':') + 1).StartsWith("//", StringComparison.Ordinal))
        {
            throw FederationJson.Invalid("An absolute Publication context URI must specify an HTTP authority.");
        }
        if (DocumentUriReference.HasAuthoredUserInfo(reference))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Publication context URIs must not include user information.");
        }
    }
}
