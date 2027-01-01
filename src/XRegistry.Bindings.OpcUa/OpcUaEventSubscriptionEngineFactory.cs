// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Opc.Ua;
using Opc.Ua.Client;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

internal sealed class OpcUaEventSubscriptionEngineFactory(int maxRememberedIds) : ISubscriptionEngineFactory
{
    private readonly object gate = new();
    private readonly HashSet<uint> rememberedIds = [];
    private readonly Dictionary<uint, (NodeId SessionId, Subscription Subscription)> active = [];
    private readonly List<SubscriptionAcknowledgement> pending = [];
    private readonly int maxRememberedIds = maxRememberedIds > 0
        ? maxRememberedIds : throw new ArgumentOutOfRangeException(nameof(maxRememberedIds));
    private int reservations;
    private long ignoredResponses;

    public ISubscriptionEngine Create(ISubscriptionEngineContext context) =>
        DefaultSubscriptionEngineFactory.Instance.Create(new GuardedContext(context, this));

    internal long IgnoredResponses => Interlocked.Read(ref ignoredResponses);

    internal void Track(uint id, NodeId sessionId, Subscription subscription)
    {
        lock (gate)
        {
            active.Add(id, (sessionId, subscription));
        }
    }

    internal void Untrack(uint id, Subscription subscription)
    {
        lock (gate)
        {
            if (active.TryGetValue(id, out var entry) && ReferenceEquals(entry.Subscription, subscription))
            {
                active.Remove(id);
                pending.RemoveAll(item => item.SubscriptionId == id);
            }
        }
    }

    private bool Owned(uint id, NodeId sessionId) =>
        active.TryGetValue(id, out var entry) && entry.SessionId == sessionId &&
        entry.Subscription.Created && entry.Subscription.Id == id;

    private void Acknowledge(uint id, uint sequence, NodeId sessionId)
    {
        lock (gate)
        {
            if (Owned(id, sessionId))
            {
                pending.Add(new SubscriptionAcknowledgement { SubscriptionId = id, SequenceNumber = sequence });
            }
        }
    }

    private ArrayOf<SubscriptionAcknowledgement> TakeAcknowledgements(NodeId sessionId,
        ArrayOf<SubscriptionAcknowledgement> original)
    {
        lock (gate)
        {
            if (pending.Count == 0) { return original; }
            pending.RemoveAll(item => !Owned(item.SubscriptionId, sessionId));
            if (pending.Count == 0) { return original; }
            ArrayOf<SubscriptionAcknowledgement> combined = [.. original, .. pending];
            pending.Clear();
            return combined;
        }
    }

    internal Reservation Reserve()
    {
        lock (gate)
        {
            if (rememberedIds.Count >= maxRememberedIds - reservations)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The OPC UA Session has reached its limit for remembered event Subscription IDs.");
            }
            reservations++;
        }
        return new Reservation(this);
    }

    private bool Remember(uint id)
    {
        lock (gate)
        {
            reservations--;
            return rememberedIds.Add(id);
        }
    }

    private void Release()
    {
        lock (gate)
        {
            reservations--;
        }
    }

    private bool ConsumeRemembered(uint id)
    {
        lock (gate)
        {
            if (!rememberedIds.Contains(id))
            {
                return false;
            }
        }
        Interlocked.Increment(ref ignoredResponses);
        return true;
    }

    internal sealed class Reservation(OpcUaEventSubscriptionEngineFactory owner) : IDisposable
    {
        private OpcUaEventSubscriptionEngineFactory? owner = owner;

        internal bool IsPending => owner is not null;

        internal void Remember(uint id)
        {
            if (id == 0)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The OPC UA Server returned a null event Subscription ID.");
            }
            var current = Interlocked.Exchange(ref owner, null) ??
                throw new InvalidOperationException("The event Subscription ID reservation is no longer active.");
            if (!current.Remember(id))
            {
                var failure = new FederationException(FederationErrorCode.Unavailable,
                    "The OPC UA Server reused an event Subscription ID remembered by this connection.");
                failure.Data["OpcUa.SubscriptionId"] = id;
                failure.Data["OpcUa.SubscriptionIdReused"] = true;
                failure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] = true;
                throw failure;
            }
        }

        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release();
    }

    internal sealed class GuardedContext(
        ISubscriptionEngineContext inner, OpcUaEventSubscriptionEngineFactory owner) : ISubscriptionEngineContext
    {
        public NodeId SessionId => inner.SessionId;
        public bool Reconnecting => inner.Reconnecting;
        public bool Connected => inner.Connected;
        public bool Closing => inner.Closing;
        public bool KeepAliveStopped => inner.KeepAliveStopped;
        public DateTime LastKeepAliveTime => inner.LastKeepAliveTime;
        public bool Disposed => inner.Disposed;
        public bool DeleteSubscriptionsOnClose => inner.DeleteSubscriptionsOnClose;
        public int OperationTimeout => inner.OperationTimeout;
        public double SessionTimeout => inner.SessionTimeout;
        public ServerState ServerState => inner.ServerState;
        public DiagnosticsMasks ReturnDiagnostics => inner.ReturnDiagnostics;
        public ITelemetryContext Telemetry => inner.Telemetry;
        public IReadOnlyList<Subscription> Subscriptions => inner.Subscriptions;
        public SemaphoreSlim ReconnectLock => inner.ReconnectLock;
        public int GoodPublishRequestCount => inner.GoodPublishRequestCount;
        public ISubscriptionServiceSetClientMethods SubscriptionServiceSet => inner.SubscriptionServiceSet;
        public IMonitoredItemServiceSetClientMethods MonitoredItemServiceSet => inner.MonitoredItemServiceSet;
        public IMethodServiceSetClientMethods MethodServiceSet => inner.MethodServiceSet;

        public async ValueTask<PublishResponse> PublishAsync(RequestHeader requestHeader,
            ArrayOf<SubscriptionAcknowledgement> acknowledgements, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var sent = owner.TakeAcknowledgements(inner.SessionId, acknowledgements);
            var response = await inner.PublishAsync(requestHeader, sent, ct).ConfigureAwait(false);
            var count = acknowledgements.Count;
            if (sent.Count == count) { return response; }

            // The manager validates one result per acknowledgment that it supplied.
            ClientBase.ValidateResponse(response.Results, sent);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, sent);
            for (var index = count; index < sent.Count; index++)
            {
                if (!StatusCode.IsGood(response.Results[index]))
                {
                    inner.OnPublishError(new ServiceResult(response.Results[index]),
                        sent[index].SubscriptionId, sent[index].SequenceNumber);
                }
            }
            response.Results = [.. response.Results.Span[..count]];
            if (response.DiagnosticInfos.Count != 0)
            {
                response.DiagnosticInfos = [.. response.DiagnosticInfos.Span[..count]];
            }
            return response;
        }

        public ValueTask<TransferSubscriptionsResponse> TransferSubscriptionsAsync(RequestHeader? requestHeader,
            ArrayOf<uint> subscriptionIds, bool sendInitialValues, CancellationToken ct = default) =>
            inner.TransferSubscriptionsAsync(requestHeader, subscriptionIds, sendInitialValues, ct);

        public ValueTask<DeleteSubscriptionsResponse> DeleteSubscriptionsAsync(RequestHeader? requestHeader,
            ArrayOf<uint> subscriptionIds, CancellationToken ct = default) =>
            inner.DeleteSubscriptionsAsync(requestHeader, subscriptionIds, ct);

        public void OnKeepAlive(ServerState serverState, DateTime timestamp) =>
            inner.OnKeepAlive(serverState, timestamp);

        public void OnPublishError(ServiceResult error, uint subscriptionId, uint sequenceNumber) =>
            inner.OnPublishError(error, subscriptionId, sequenceNumber);

        public void OnPublishNotification(Subscription subscription, NotificationEventArgs notification) =>
            inner.OnPublishNotification(subscription, notification);

        public void OnKeepAliveError(ServiceResult error) => inner.OnKeepAliveError(error);

        public void AsyncRequestStarted(Task task, Activity? activity, uint requestHandle, uint requestTypeId) =>
            inner.AsyncRequestStarted(task, activity, requestHandle, requestTypeId);

        public void AsyncRequestCompleted(Task task, uint requestHandle, uint requestTypeId) =>
            inner.AsyncRequestCompleted(task, requestHandle, requestTypeId);

        public (List<SubscriptionAcknowledgement> toSend, List<SubscriptionAcknowledgement> updatedPending)
            PrepareAcknowledgementsToSend(List<SubscriptionAcknowledgement> currentAcknowledgements) =>
            inner.PrepareAcknowledgementsToSend(currentAcknowledgements);

        public ValueTask DeleteOrphanedSubscriptionAsync(uint subscriptionId) =>
            inner.DeleteOrphanedSubscriptionAsync(subscriptionId);

        public bool TryDispatchToSessionSubscription(uint subscriptionId, NotificationMessage message,
            ArrayOf<uint> availableSequenceNumbers, ArrayOf<string> stringTable, bool moreNotifications)
        {
            if (!inner.TryDispatchToSessionSubscription(subscriptionId, message, availableSequenceNumbers, stringTable,
                moreNotifications))
            {
                return owner.ConsumeRemembered(subscriptionId);
            }
            // The SDK manager only queues acknowledgments for its own subscriptions,
            // not classic Session subscriptions dispatched through this fallback.
            if (message.NotificationData.Count != 0)
            {
                owner.Acknowledge(subscriptionId, message.SequenceNumber, inner.SessionId);
            }
            return true;
        }
    }
}
