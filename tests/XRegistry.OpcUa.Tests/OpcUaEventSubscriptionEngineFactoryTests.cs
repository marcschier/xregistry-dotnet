// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Opc.Ua;
using Opc.Ua.Client;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;

namespace XRegistry.OpcUa.Tests;

public class OpcUaEventSubscriptionEngineFactoryTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DispatchPreservesOwnedSubscriptionsAndOnlyConsumesRememberedIds(
        bool remembered, bool ownedBySession)
    {
        var factory = new OpcUaEventSubscriptionEngineFactory(2);
        if (remembered)
        {
            using var reservation = factory.Reserve();
            reservation.Remember(42);
        }
        var session = new DispatchContext(ownedBySession);
        var context = new OpcUaEventSubscriptionEngineFactory.GuardedContext(session, factory);

        var handled = context.TryDispatchToSessionSubscription(42, new NotificationMessage(), default, default, false);

        await Assert.That(handled).IsEqualTo(remembered || ownedBySession);
        await Assert.That(session.DispatchCalls).IsEqualTo(1);
        await Assert.That(session.SubscriptionId).IsEqualTo(42u);
        await Assert.That(factory.IgnoredResponses).IsEqualTo(remembered && !ownedBySession ? 1L : 0L);
    }

    [Test]
    public async Task ReservationLimitIsRetainedAfterTheIdIsRemembered()
    {
        var factory = new OpcUaEventSubscriptionEngineFactory(1);
        using var reservation = factory.Reserve();
        reservation.Remember(42);

        var failure = Assert.Throws<FederationException>(() => factory.Reserve());

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task PendingReservationsCountAgainstTheLimitAndReleaseWhenDisposed()
    {
        var factory = new OpcUaEventSubscriptionEngineFactory(1);
        var first = factory.Reserve();
        var failure = Assert.Throws<FederationException>(() => factory.Reserve());
        first.Dispose();
        first.Dispose();
        using var second = factory.Reserve();
        second.Remember(7);

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(second.IsPending).IsFalse();
    }

    [Test]
    public async Task InvalidSubscriptionIdDoesNotConsumeItsReservation()
    {
        var factory = new OpcUaEventSubscriptionEngineFactory(1);
        using var reservation = factory.Reserve();

        var failure = Assert.Throws<FederationException>(() => reservation.Remember(0));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(reservation.IsPending).IsTrue();

        reservation.Dispose();
        using var replacement = factory.Reserve();
        replacement.Remember(1);
        await Assert.That(replacement.IsPending).IsFalse();
    }

    [Test]
    public async Task ReusedSubscriptionIdIsRejectedWithoutConsumingAnotherSlot()
    {
        var factory = new OpcUaEventSubscriptionEngineFactory(2);
        using var first = factory.Reserve();
        first.Remember(42);
        using var reused = factory.Reserve();

        var failure = Assert.Throws<FederationException>(() => reused.Remember(42));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(failure.Data["OpcUa.SubscriptionId"]).IsEqualTo(42u);
        await Assert.That(failure.Data["OpcUa.SubscriptionIdReused"] is true).IsTrue();
        await Assert.That(failure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] is true).IsTrue();
        await Assert.That(reused.IsPending).IsFalse();
        using var next = factory.Reserve();
        next.Remember(43);
        var limit = Assert.Throws<FederationException>(() => factory.Reserve());
        await Assert.That(limit!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task MultipleReservationsCannotExceedTheLimitConcurrently()
    {
        var factory = new OpcUaEventSubscriptionEngineFactory(1);
        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            try
            {
                return factory.Reserve();
            }
            catch (FederationException failure) when (failure.Code == FederationErrorCode.LimitExceeded)
            {
                return null;
            }
        })).ToArray();

        var reservations = await Task.WhenAll(tasks);
        var admitted = reservations.Where(static item => item is not null).ToArray();
        await Assert.That(admitted.Length).IsEqualTo(1);
        admitted[0]!.Remember(1);
        admitted[0]!.Dispose();
    }

    private sealed class DispatchContext(bool dispatchResult) : ISubscriptionEngineContext
    {
        public int DispatchCalls { get; private set; }
        public uint SubscriptionId { get; private set; }

        public bool TryDispatchToSessionSubscription(uint subscriptionId, NotificationMessage message,
            ArrayOf<uint> availableSequenceNumbers, ArrayOf<string> stringTable, bool moreNotifications)
        {
            DispatchCalls++;
            SubscriptionId = subscriptionId;
            return dispatchResult;
        }

        private static InvalidOperationException Unexpected([CallerMemberName] string? member = null) =>
            new($"Unexpected SDK context call: {member}.");

        public NodeId SessionId => throw Unexpected();
        public bool Reconnecting => throw Unexpected();
        public bool Connected => throw Unexpected();
        public bool Closing => throw Unexpected();
        public bool KeepAliveStopped => throw Unexpected();
        public DateTime LastKeepAliveTime => throw Unexpected();
        public bool Disposed => throw Unexpected();
        public bool DeleteSubscriptionsOnClose => throw Unexpected();
        public int OperationTimeout => throw Unexpected();
        public double SessionTimeout => throw Unexpected();
        public ServerState ServerState => throw Unexpected();
        public DiagnosticsMasks ReturnDiagnostics => throw Unexpected();
        public ITelemetryContext Telemetry => throw Unexpected();
        public IReadOnlyList<Subscription> Subscriptions => throw Unexpected();
        public SemaphoreSlim ReconnectLock => throw Unexpected();
        public int GoodPublishRequestCount => throw Unexpected();
        public ISubscriptionServiceSetClientMethods SubscriptionServiceSet => throw Unexpected();
        public IMonitoredItemServiceSetClientMethods MonitoredItemServiceSet => throw Unexpected();
        public IMethodServiceSetClientMethods MethodServiceSet => throw Unexpected();

        public ValueTask<PublishResponse> PublishAsync(RequestHeader requestHeader,
            ArrayOf<SubscriptionAcknowledgement> acknowledgements, CancellationToken ct = default) => throw Unexpected();
        public ValueTask<TransferSubscriptionsResponse> TransferSubscriptionsAsync(RequestHeader? requestHeader,
            ArrayOf<uint> subscriptionIds, bool sendInitialValues, CancellationToken ct = default) => throw Unexpected();
        public ValueTask<DeleteSubscriptionsResponse> DeleteSubscriptionsAsync(RequestHeader? requestHeader,
            ArrayOf<uint> subscriptionIds, CancellationToken ct = default) => throw Unexpected();
        public void OnKeepAlive(ServerState serverState, DateTime timestamp) => throw Unexpected();
        public void OnPublishError(ServiceResult error, uint subscriptionId, uint sequenceNumber) => throw Unexpected();
        public void OnPublishNotification(Subscription subscription, NotificationEventArgs notification) => throw Unexpected();
        public void OnKeepAliveError(ServiceResult error) => throw Unexpected();
        public void AsyncRequestStarted(Task task, Activity? activity, uint requestHandle, uint requestTypeId) => throw Unexpected();
        public void AsyncRequestCompleted(Task task, uint requestHandle, uint requestTypeId) => throw Unexpected();
        public (List<SubscriptionAcknowledgement> toSend, List<SubscriptionAcknowledgement> updatedPending)
            PrepareAcknowledgementsToSend(List<SubscriptionAcknowledgement> currentAcknowledgements) => throw Unexpected();
        public ValueTask DeleteOrphanedSubscriptionAsync(uint subscriptionId) => throw Unexpected();
    }
}
