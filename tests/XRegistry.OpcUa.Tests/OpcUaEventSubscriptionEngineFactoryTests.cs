// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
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
        var session = DispatchProxy.Create<ISubscriptionEngineContext, ContextProxy>();
        var proxy = (ContextProxy)(object)session;
        proxy.DispatchResult = ownedBySession;
        var context = new OpcUaEventSubscriptionEngineFactory.GuardedContext(session, factory);

        var handled = context.TryDispatchToSessionSubscription(42, new NotificationMessage(), default, default, false);

        await Assert.That(handled).IsEqualTo(remembered || ownedBySession);
        await Assert.That(proxy.DispatchCalls).IsEqualTo(1);
        await Assert.That(proxy.SubscriptionId).IsEqualTo(42u);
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

    public class ContextProxy : DispatchProxy
    {
        public bool DispatchResult { get; set; }
        public int DispatchCalls { get; private set; }
        public uint SubscriptionId { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ISubscriptionEngineContext.TryDispatchToSessionSubscription) ||
                args is null)
            {
                throw new InvalidOperationException($"Unexpected SDK context call: {targetMethod?.Name}.");
            }
            DispatchCalls++;
            SubscriptionId = (uint)args[0]!;
            return DispatchResult;
        }
    }
}
