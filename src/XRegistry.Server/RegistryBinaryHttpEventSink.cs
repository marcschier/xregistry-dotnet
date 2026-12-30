// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Server;

/// <summary>Delivers committed xRegistry events as binary CloudEvents to one configured HTTP receiver.</summary>
/// <remarks>The caller owns the client, authorizes the receiver, and must configure its transport with
/// automatic redirects disabled. The sink does not retry, follow redirects, or acknowledge the batch itself.
/// A partially delivered batch can be retried by the host; receivers must deduplicate event IDs.</remarks>
public sealed class RegistryBinaryHttpEventSink(HttpClient client, Uri receiver) : IRegistryEventSink
{
    private readonly HttpClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly Uri _receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));

    /// <inheritdoc />
    public async ValueTask PublishAsync(RegistryEventBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        var events = batch.Events.RootElement;
        if (events.ValueKind != JsonValueKind.Array || events.GetArrayLength() == 0)
        {
            throw new InvalidDataException("A committed event batch must contain at least one structured CloudEvent.");
        }
        RegistryChangeEvent.ValidateBinaryReceiver(_receiver);
        var prepared = new List<RegistryChangeEvent.StructuredEvent>(events.GetArrayLength());
        var identities = new HashSet<(string Source, string Id)>();
        var subjects = new Dictionary<(string Source, string Subject, bool IsDeprecation), RegistryEventAction>();
        var interactionTimes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in events.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = RegistryChangeEvent.ReadStructuredEvent(item, batch.CorrelationId);
            if (entry.InteractionTime is { } interactionTime &&
                !interactionTimes.TryAdd(entry.Source, interactionTime) &&
                ScalarValues.CompareTimestamps(interactionTimes[entry.Source], interactionTime) != 0)
            {
                throw new InvalidDataException("Events from one registry interaction disagree on the payload time.");
            }

            if (!identities.Add((entry.Source, entry.Id)))
            {
                throw new InvalidDataException("The committed batch repeats a CloudEvent source and ID.");
            }
            var key = (entry.Source, entry.CanonicalSubject, entry.Action == RegistryEventAction.Deprecated);
            if (!subjects.TryAdd(key, entry.Action))
            {
                if (entry.Entity != RegistryEventEntity.Version || entry.Action != RegistryEventAction.Deleted ||
                    subjects[key] != RegistryEventAction.Created)
                {
                    throw new InvalidDataException("The committed batch repeats a lifecycle or deprecation event for one entity.");
                }
                subjects[key] = RegistryEventAction.Deleted;
            }
            prepared.Add(entry);
        }
        foreach (var item in prepared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = item.CreateRequest(_receiver);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException("The binary CloudEvents receiver did not accept the event.", null, response.StatusCode);
            }
        }
    }
}
