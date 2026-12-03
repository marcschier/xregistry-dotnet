// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Text.Json;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>One explicit source-to-destination Version mapping.</summary>
public sealed class HttpsDeploymentMapping
{
    private HttpsDeploymentMapping(RegistryPath sourceVersion, HttpsDeploymentSyncItem item)
    {
        SourceVersion = sourceVersion;
        Item = item;
    }

    internal HttpsDeploymentSyncItem Item { get; }

    /// <summary>Gets the stable journal identity of this mapping.</summary>
    public string MappingId => Item.MappingId;

    /// <summary>Gets the exact source Version within the configured capture or Publication.</summary>
    public RegistryPath SourceVersion { get; }

    /// <summary>Gets the exact destination Version.</summary>
    public RegistryPath Target => Item.Target;

    /// <summary>Gets the immutable source selection for a Publication mapping, if any.</summary>
    public PublicationOpenRecord? Publication => Item.PublicationSource?.OpenRecord;

    /// <summary>Creates a mapping from a caller-authorized, already captured Version.</summary>
    /// <remarks>An undefined field value represents absence; JSON null is a present value.
    /// Supply a Document opener only with a descriptor. The opener returns a new readable stream
    /// positioned at the start; the sender owns it and disposes it if the open finishes after cancellation.
    /// Supply continuity evidence independently of
    /// the destination's current response.</remarks>
    public static HttpsDeploymentMapping FromCapturedVersion(string mappingId, RegistryPath sourceVersion, RegistryPath target,
        IReadOnlyDictionary<string, JsonElement> fields, DeploymentDescriptor? document,
        Func<CancellationToken, ValueTask<Stream>>? openDocument,
        Func<CancellationToken, ValueTask<bool>> authorizeRedistribution,
        bool continuityVerified = false, bool independentlyNew = false)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(authorizeRedistribution);
        _ = DeploymentRequest.Opaque(mappingId, 128, "/mapping");
        if (sourceVersion is not { Kind: RegistryPathKind.Version, IsDetails: false })
        {
            throw new ArgumentException("Expected an exact captured source Version.", nameof(sourceVersion));
        }
        if (target is not { Kind: RegistryPathKind.Version, IsDetails: false })
        {
            throw new ArgumentException("Expected an exact destination Version.", nameof(target));
        }
        if ((document is null) != (openDocument is null))
        {
            throw new ArgumentException("A Document descriptor and opener must be supplied together.", nameof(openDocument));
        }
        if (document is not null) { DeploymentRequest.ValidateDescriptor(document); }
        var captured = fields.ToDictionary(static field => field.Key,
            static field => field.Value.ValueKind == JsonValueKind.Undefined ? default : field.Value.Clone(), StringComparer.Ordinal);
        return new(sourceVersion, new(mappingId, target, new(document, captured), openDocument is null ? null : OpenAuthorizedAsync,
            continuityVerified, independentlyNew)
        { AuthorizeSource = RequireRedistributionAsync });

        ValueTask RequireRedistributionAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return DeploymentRedistribution.RequireAsync(authorizeRedistribution(token),
                "Source redistribution to this destination is not authorized.", token);
        }

        async ValueTask<Stream> OpenAuthorizedAsync(CancellationToken token)
        {
            await RequireRedistributionAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var stream = await openDocument!(token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                if (stream is not null) { await stream.DisposeAsync().ConfigureAwait(false); }
                token.ThrowIfCancellationRequested();
            }
            return stream ?? throw new InvalidOperationException("The selected source did not return a Document stream.");
        }
    }

    /// <summary>Prepares a mapping that reads only the selected Version from the supplied open Publication.</summary>
    public static async ValueTask<HttpsDeploymentMapping> FromPublicationAsync(PublicationOpenedSnapshot snapshot,
        RegistryPath sourceVersion, RegistryPath target, string mappingId, IReadOnlyList<string> selectedFields,
        Func<PublicationOpenRecord, RegistryPath, RegistryPath, CancellationToken, ValueTask<bool>> authorizeRedistribution,
        bool continuityVerified = false, bool independentlyNew = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorizeRedistribution);
        _ = DeploymentRequest.Opaque(mappingId, 128, "/mapping");
        return new(sourceVersion, await PublicationDeploymentSource.PrepareAsync(snapshot, sourceVersion, target, mappingId, selectedFields,
            (pin, destination, token) => authorizeRedistribution(pin.OpenRecord, pin.Version, destination, token),
            continuityVerified, independentlyNew, cancellationToken).ConfigureAwait(false));
    }
}

/// <summary>A confirmed destination write, separate from a convergence observation.</summary>
public sealed record HttpsDeploymentWrite(bool Created, ulong Epoch, DeploymentDescriptor? Document);

/// <summary>The outcome for one mapping, including any rejection or failure evidence.</summary>
public sealed record HttpsDeploymentItemResult(string MappingId, RegistryPath Target, HttpsDeploymentSyncStatus Status,
    HttpsDeploymentWrite? Write, string? RejectionCode, Exception? Failure);

/// <summary>Ordered item outcomes, or the rejection of the initial limits exchange.</summary>
public sealed record HttpsDeploymentBatchResult(IReadOnlyList<HttpsDeploymentItemResult> Items, string? LimitsRejectionCode);

/// <summary>Runs explicit synchronization batches against one configured HTTPS deployment endpoint.</summary>
public sealed class HttpsDeploymentSender : IDisposable
{
    private readonly HttpsDeploymentClient _client;
    private readonly HttpsDeploymentSynchronization _synchronization;
    private int _state;

    /// <summary>Configures a sender and its private durable recovery journal.</summary>
    /// <remarks>Use the exact binding entry point, a stable non-secret grant incarnation identity, and a
    /// field comparer that implements the applicable model's equality. Do not share the journal with
    /// another active sender for the same destination and grant. Allow private origins only for a trusted endpoint.</remarks>
    public HttpsDeploymentSender(Uri entryPoint, AuthenticationHeaderValue? authorization, string journalDirectory,
        string grantIdentity, Func<string, JsonElement, JsonElement, bool> equivalentValue,
        bool allowPrivateOrigin = false)
        : this(() => new(entryPoint, authorization, new(), 64 * 1024, TimeSpan.FromSeconds(30), allowPrivateOrigin),
            journalDirectory, grantIdentity, equivalentValue)
    { }

    internal HttpsDeploymentSender(Func<HttpsDeploymentClient> createClient, string journalDirectory,
        string grantIdentity, Func<string, JsonElement, JsonElement, bool> equivalentValue)
    {
        ValidateGrantIdentity(grantIdentity);
        ArgumentNullException.ThrowIfNull(equivalentValue);
        var journal = new HttpsDeploymentJournal(journalDirectory);
        _client = createClient();
        _synchronization = new(_client, journal, grantIdentity, equivalentValue);
    }

    internal static void ValidateGrantIdentity(string grantIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(grantIdentity);
        if (grantIdentity.Length > 256 || grantIdentity.Any(char.IsControl))
        {
            throw new ArgumentException("Expected a bounded opaque grant identity.", nameof(grantIdentity));
        }
    }

    /// <summary>Runs one batch. Concurrent calls on this sender are rejected.</summary>
    public async ValueTask<HttpsDeploymentBatchResult> RunAsync(IReadOnlyList<HttpsDeploymentMapping> mappings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(mappings.Count, HttpsDeploymentSynchronization.MaxItems);
        var previous = Interlocked.CompareExchange(ref _state, 1, 0);
        ObjectDisposedException.ThrowIf(previous == 2, this);
        if (previous != 0) { throw new InvalidOperationException("The sender already has an active batch."); }
        try
        {
            var batch = await _synchronization.RunAsync(mappings.Select(static mapping =>
                    (mapping ?? throw new ArgumentException("A batch cannot contain null mappings.", nameof(mappings))).Item).ToArray(),
                cancellationToken).ConfigureAwait(false);
            return new(Array.AsReadOnly(batch.Items.Select(static result => new HttpsDeploymentItemResult(
                result.Item.MappingId, result.Item.Target, result.Status,
                result.Write is { } write ? new(write.Created, write.Epoch, write.Descriptor) : null,
                result.Rejection?.Code, result.Failure)).ToArray()), batch.LimitsRejection?.Code);
        }
        finally
        {
            Volatile.Write(ref _state, 0);
        }
    }

    /// <summary>Disposes the HTTPS client after the active batch, if any, has finished.</summary>
    public void Dispose()
    {
        var previous = Interlocked.CompareExchange(ref _state, 2, 0);
        if (previous == 1) { throw new InvalidOperationException("Wait for the active batch before disposing the sender."); }
        if (previous == 0) { _client.Dispose(); }
    }
}
