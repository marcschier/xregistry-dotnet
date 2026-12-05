// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text;
using Newtonsoft.Json.Linq;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class WotJsonLdProbeBudgetTests
{
    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task ProbeDigestsReserveConcatenationAndUtf8Work(bool includeThird, int delta)
    {
        var third = includeThird ? "c" : null;
        var requiredWork = includeThird ? 21L : 13L;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.CreateProbeDigest("a", "b", third, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded probe hashing.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(0L);
        }
        else
        {
            var digest = LegacyWotJsonLdProbes.CreateProbeDigest("a", "b", third, budget, CancellationToken.None);
            await Assert.That(digest).IsEqualTo(includeThird
                ? "ea7fb08b7a2dc4619ffb7c7bb38d95a2047935fa165d71b12efd3852a2e6d0cc"
                : "7e18f737311b2dc3b2f269dd78396b0351f14fb66efa879f768cb23181883c78");
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var longInput = new string('x', 2048);
        var beforeHash = new FederationReadBudget(new(maxWork: 64));
        var hashFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CreateProbeDigest(longInput, "b", third, beforeHash, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected rejection before probe hashing.");
        await Assert.That(hashFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeHash.Work).IsEqualTo(0L);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.CreateProbeDigest("a", "b", third, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task ProbeDigestsRetainUtf8IdentityAndConsumeCumulativeWork()
    {
        var unicodeBudget = new FederationReadBudget(new(maxWork: 17));
        var unicode = LegacyWotJsonLdProbes.CreateProbeDigest("a", "\U0001F600", null, unicodeBudget,
            CancellationToken.None);
        await Assert.That(unicode).IsEqualTo("d9c44936a72fa6c8dc9af77fc922523a1b56cd78386cbd1c34363cd402b6707a");
        await Assert.That(unicodeBudget.Work).IsEqualTo(17L);

        var emptyReferenceBudget = new FederationReadBudget(new(maxWork: 17));
        var emptyReference = LegacyWotJsonLdProbes.CreateProbeDigest("a", "b", "", emptyReferenceBudget,
            CancellationToken.None);
        await Assert.That(emptyReference).IsEqualTo("911169ddaaf146aff539f58c26c489af3b892dff0fe283c1c264c65ae5aa59a2");
        await Assert.That(emptyReferenceBudget.Work).IsEqualTo(17L);

        var unpairedSurrogateBudget = new FederationReadBudget(new(maxWork: 13));
        var unpairedSurrogate = LegacyWotJsonLdProbes.CreateProbeDigest("a", "\uD800", null,
            unpairedSurrogateBudget, CancellationToken.None);
        await Assert.That(unpairedSurrogate).IsEqualTo("ac5a1ade9125187311e1de43fd5214cbf1a2b23bde7f4fa1f4e94f340972ecfb");
        await Assert.That(unpairedSurrogateBudget.Work).IsEqualTo(13L);

        var bounded = new FederationReadBudget(new(maxWork: 33));
        var first = LegacyWotJsonLdProbes.CreateProbeDigest("a", "b", null, bounded, CancellationToken.None);
        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CreateProbeDigest("a", "b", "c", bounded, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative probe hashing exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(bounded.Work).IsEqualTo(13L);

        var exact = new FederationReadBudget(new(maxWork: 34));
        await Assert.That(LegacyWotJsonLdProbes.CreateProbeDigest("a", "b", null, exact, CancellationToken.None))
            .IsEqualTo(first);
        await Assert.That(LegacyWotJsonLdProbes.CreateProbeDigest("a", "b", "c", exact, CancellationToken.None))
            .IsEqualTo("ea7fb08b7a2dc4619ffb7c7bb38d95a2047935fa165d71b12efd3852a2e6d0cc");
        await Assert.That(exact.Work).IsEqualTo(34L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ProbeSuffixGrowthReservesWorkBeforeAllocation(int delta)
    {
        var value = new string('x', 2048);
        const string suffix = ":probe";
        var requiredWork = 1L + value.Length + suffix.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.AppendProbeSuffix(value, suffix, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded probe growth.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(0L);
        }
        else
        {
            var result = LegacyWotJsonLdProbes.AppendProbeSuffix(value, suffix, budget, CancellationToken.None);
            await Assert.That(result).IsEqualTo(value + suffix);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }
        await Assert.That(value.Length).IsEqualTo(2048);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.AppendProbeSuffix(value, suffix, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task ProbeSuffixGrowthSharesCumulativeWork()
    {
        const string value = "prefix";
        const string suffix = ":probe";
        const long requiredWork = 13;
        var budget = new FederationReadBudget(new(maxWork: 2 * requiredWork - 1));
        await Assert.That(LegacyWotJsonLdProbes.AppendProbeSuffix(value, suffix, budget, CancellationToken.None))
            .IsEqualTo("prefix:probe");
        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.AppendProbeSuffix(value, suffix, budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative probe growth exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(requiredWork);

        var exact = new FederationReadBudget(new(maxWork: 2 * requiredWork));
        LegacyWotJsonLdProbes.AppendProbeSuffix(value, suffix, exact, CancellationToken.None);
        LegacyWotJsonLdProbes.AppendProbeSuffix(value, suffix, exact, CancellationToken.None);
        await Assert.That(exact.Work).IsEqualTo(2 * requiredWork);
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task ProbeSnapshotsReserveEachElementBeforeMaterialization(bool arraySnapshot, int delta)
    {
        var obj = new JObject { ["first"] = 1, ["second"] = 2 };
        var array = new JArray(1, 2);
        var budget = new FederationReadBudget(new(maxWork: 2L + delta));

        JToken[] Snapshot() => arraySnapshot
            ? LegacyWotJsonLdProbes.SnapshotJsonItems(array, budget, CancellationToken.None)
            : LegacyWotJsonLdProbes.SnapshotJsonProperties(obj, budget, CancellationToken.None);

        if (delta < 0)
        {
            var failure = await Assert.That(() => Snapshot())
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded snapshot work.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(0L);
        }
        else
        {
            var snapshot = Snapshot();
            var first = arraySnapshot ? array[0] : obj.Property("first");
            var second = arraySnapshot ? array[1] : obj.Property("second");
            await Assert.That(snapshot.Length).IsEqualTo(2);
            await Assert.That(ReferenceEquals(snapshot[0], first)).IsTrue();
            await Assert.That(ReferenceEquals(snapshot[1], second)).IsTrue();
            await Assert.That(budget.Work).IsEqualTo(2L);
        }
        await Assert.That(obj.Count).IsEqualTo(2);
        await Assert.That(array.Count).IsEqualTo(2);

        var cancelled = new FederationReadBudget();
        await Assert.That(() => arraySnapshot
                ? LegacyWotJsonLdProbes.SnapshotJsonItems(array, cancelled, new CancellationToken(true))
                : LegacyWotJsonLdProbes.SnapshotJsonProperties(obj, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task EmptyProbeSnapshotsPreserveBudget()
    {
        var budget = new FederationReadBudget();
        await Assert.That(LegacyWotJsonLdProbes.SnapshotJsonProperties(new JObject(), budget,
            CancellationToken.None).Length).IsEqualTo(0);
        await Assert.That(LegacyWotJsonLdProbes.SnapshotJsonItems(new JArray(), budget,
            CancellationToken.None).Length).IsEqualTo(0);
        await Assert.That(budget.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task ProbeSnapshotsConsumeTheSameCumulativeBudget()
    {
        var obj = new JObject { ["first"] = 1, ["second"] = 2 };
        var array = new JArray(1, 2);
        var budget = new FederationReadBudget(new(maxWork: 3));
        LegacyWotJsonLdProbes.SnapshotJsonProperties(obj, budget, CancellationToken.None);
        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.SnapshotJsonItems(array, budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative snapshot exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(2L);

        var exact = new FederationReadBudget(new(maxWork: 4));
        LegacyWotJsonLdProbes.SnapshotJsonProperties(obj, exact, CancellationToken.None);
        LegacyWotJsonLdProbes.SnapshotJsonItems(array, exact, CancellationToken.None);
        await Assert.That(exact.Work).IsEqualTo(4L);
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task MarkedIdentifierScansReserveSuffixComparisonWork(bool matches, int delta)
    {
        var marker = new string('x', 2048);
        var id = "prefix#" + (matches ? marker : marker[..^1] + "y");
        var root = new JObject { ["@id"] = id };
        var suffixLength = 1L + marker.Length;
        var requiredWork = 2L * suffixLength + 9;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));
        var paths = new List<string>();

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.CollectMarkedIdObjects(root, "", marker, paths, budget,
                        CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded marker scanning.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(requiredWork - 1);
        }
        else
        {
            LegacyWotJsonLdProbes.CollectMarkedIdObjects(root, "", marker, paths, budget, CancellationToken.None);
            await Assert.That(paths.Count).IsEqualTo(matches ? 1 : 0);
            if (matches) { await Assert.That(paths[0]).IsEqualTo(""); }
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var beforeSuffix = new FederationReadBudget(new(maxWork: marker.Length));
        var beforeSuffixPaths = new List<string>();
        var suffixFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CollectMarkedIdObjects(root, "", marker, beforeSuffixPaths, beforeSuffix,
                    CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a bounded suffix allocation.");
        await Assert.That(suffixFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeSuffix.Work).IsEqualTo(0L);
        await Assert.That(beforeSuffixPaths.Count).IsEqualTo(0);

        var beforeComparison = new FederationReadBudget(new(maxWork: suffixLength + 1));
        var earlyPaths = new List<string>();
        var earlyFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CollectMarkedIdObjects(root, "", marker, earlyPaths, beforeComparison,
                    CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a bounded comparison.");
        await Assert.That(earlyFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeComparison.Work).IsEqualTo(suffixLength + 1);
        await Assert.That(earlyPaths.Count).IsEqualTo(0);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.CollectMarkedIdObjects(root, "", marker, [], cancelled,
                    new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task MarkedIdentifierScansShortCircuitShortIdsAndRetainPointers()
    {
        var marker = new string('x', 128);
        var shortId = new JObject { ["@id"] = "short" };
        var shortBudget = new FederationReadBudget(new(maxWork: marker.Length + 10L));
        var shortPaths = new List<string>();
        LegacyWotJsonLdProbes.CollectMarkedIdObjects(shortId, "", marker, shortPaths, shortBudget,
            CancellationToken.None);
        await Assert.That(shortPaths.Count).IsEqualTo(0);
        await Assert.That(shortBudget.Work).IsEqualTo(marker.Length + 10L);

        var root = JObject.Parse("""{"a/b":[{"@id":"urn:test#marker"},{"@value":"marker"}]}""");
        var paths = new List<string>();
        LegacyWotJsonLdProbes.CollectMarkedIdObjects(root, "", "marker", paths, new FederationReadBudget(),
            CancellationToken.None);
        await Assert.That(paths.Count).IsEqualTo(1);
        await Assert.That(paths[0]).IsEqualTo("/a~1b/0");
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task PropertyProbesChargeLongComparisonsOnlyForEqualLengthNames(int delta)
    {
        var name = new string('x', 2048);
        var root = new JObject { ["outer"] = new JObject { [new string('y', name.Length)] = new JObject() } };
        var requiredWork = 4L + name.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.ContainsProperty(root, name, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded property probing.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(requiredWork - 1);
        }
        else
        {
            await Assert.That(LegacyWotJsonLdProbes.ContainsProperty(root, name, budget, CancellationToken.None))
                .IsFalse();
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.ContainsProperty(root, name, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StringProbesReserveComparisonWorkBeforeInspectingEqualLengthValues(bool matches)
    {
        var expected = new string('x', 2048) + "a";
        var actual = matches ? expected : expected[..^1] + "b";
        var root = new JArray(actual);
        var budget = new FederationReadBudget(new(maxWork: 64));

        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.ContainsJsonStringValue(root, expected, budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded string probing.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(2L);

        var requiredWork = 2L + expected.Length;
        foreach (var delta in new[] { -1, 0, 1 })
        {
            var bounded = new FederationReadBudget(new(maxWork: requiredWork + delta));
            if (delta < 0)
            {
                var boundaryFailure = await Assert.That(() =>
                        LegacyWotJsonLdProbes.ContainsJsonStringValue(root, expected, bounded, CancellationToken.None))
                    .Throws<FederationException>() ?? throw new InvalidOperationException("Expected adjacent work exhaustion.");
                await Assert.That(boundaryFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            }
            else
            {
                await Assert.That(LegacyWotJsonLdProbes.ContainsJsonStringValue(root, expected, bounded,
                    CancellationToken.None)).IsEqualTo(matches);
                await Assert.That(bounded.Work).IsEqualTo(requiredWork);
            }
        }

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.ContainsJsonStringValue(root, expected, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task ProbeShortCircuitsChargeOnlyInspectedValues()
    {
        var name = new string('x', 2048);
        var root = new JObject { [name] = new JObject() };
        var propertyBudget = new FederationReadBudget(new(maxWork: 1L + name.Length));
        await Assert.That(LegacyWotJsonLdProbes.ContainsProperty(root, name, propertyBudget, CancellationToken.None))
            .IsTrue();
        await Assert.That(propertyBudget.Work).IsEqualTo(1L + name.Length);

        var valueBudget = new FederationReadBudget(new(maxWork: 2));
        await Assert.That(LegacyWotJsonLdProbes.ContainsJsonStringValue(new JArray("short"), name, valueBudget,
            CancellationToken.None)).IsFalse();
        await Assert.That(valueBudget.Work).IsEqualTo(2L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task MemberIriCollectionReservesPredicateHashWork(int delta)
    {
        var predicate = new string('x', 2048);
        var root = new JObject { [new string('y', predicate.Length)] = 1 };
        var requiredWork = 2L + predicate.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));
        var iris = new HashSet<string>(StringComparer.Ordinal);

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, iris, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded member IRI collection.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(1L + predicate.Length);
        }
        else
        {
            LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, iris, budget, CancellationToken.None);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }
        await Assert.That(iris.Count).IsEqualTo(0);

        var beforeLookup = new FederationReadBudget(new(maxWork: predicate.Length));
        var lookupFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, [], beforeLookup, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected rejection before predicate lookup.");
        await Assert.That(lookupFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeLookup.Work).IsEqualTo(1L);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, [], cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task MemberIriCollectionChargesEntriesAndIdentityHashBeforeInsertion()
    {
        const string predicate = "p";
        var iri = "urn:test:" + new string('x', 2048);
        var root = new JObject { [predicate] = new JArray(new JObject { ["@id"] = iri }) };
        var iris = new HashSet<string>(StringComparer.Ordinal);
        var beforeEntry = new FederationReadBudget(new(maxWork: 2));
        var entryFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, iris, beforeEntry, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded entry scanning.");
        await Assert.That(entryFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeEntry.Work).IsEqualTo(2L);
        await Assert.That(iris.Count).IsEqualTo(0);

        var beforeHash = new FederationReadBudget(new(maxWork: 2L + iri.Length));
        var hashFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, iris, beforeHash, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected rejection before identity hashing.");
        await Assert.That(hashFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeHash.Work).IsEqualTo(3L);
        await Assert.That(iris.Count).IsEqualTo(0);

        var requiredWork = iri.Length + 7L;
        var exact = new FederationReadBudget(new(maxWork: requiredWork));
        LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, iris, exact, CancellationToken.None);
        await Assert.That(exact.Work).IsEqualTo(requiredWork);
        await Assert.That(iris.Count).IsEqualTo(1);
        await Assert.That(iris.Contains(iri)).IsTrue();

        var cumulative = new FederationReadBudget(new(maxWork: 2 * requiredWork - 1));
        var cumulativeIris = new HashSet<string>(StringComparer.Ordinal);
        LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, cumulativeIris, cumulative,
            CancellationToken.None);
        var cumulativeFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, cumulativeIris, cumulative,
                    CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative collection exhaustion.");
        await Assert.That(cumulativeFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(cumulative.Work).IsEqualTo(2 * requiredWork - 1);
        await Assert.That(cumulativeIris.Count).IsEqualTo(1);
        await Assert.That(cumulativeIris.Contains(iri)).IsTrue();
    }

    [Test]
    public async Task MemberIriCollectionSkipsLiteralsAndRetainsDistinctIdentities()
    {
        const string predicate = "p";
        var literal = new JObject { ["@value"] = new JObject { [predicate] = new JArray() } };
        var literalBudget = new FederationReadBudget(new(maxWork: 1));
        var iris = new HashSet<string>(StringComparer.Ordinal);
        LegacyWotJsonLdProbes.CollectExpandedProbeIds(literal, predicate, iris, literalBudget, CancellationToken.None);
        await Assert.That(literalBudget.Work).IsEqualTo(1L);
        await Assert.That(iris.Count).IsEqualTo(0);

        var root = new JArray(
            new JObject
            {
                [predicate] = new JArray(1, JValue.CreateNull(),
                    new JObject { ["@id"] = 9 },
                    new JObject { ["@id"] = JValue.CreateNull() },
                    new JObject { ["@id"] = "urn:test:one" },
                    new JObject { ["@id"] = "urn:test:one" },
                    new JObject { ["@id"] = "urn:test:ONE" },
                    new JObject { ["@id"] = "urn:test:two" })
            },
            literal);
        LegacyWotJsonLdProbes.CollectExpandedProbeIds(root, predicate, iris, new FederationReadBudget(),
            CancellationToken.None);
        await Assert.That(iris.Count).IsEqualTo(3);
        await Assert.That(iris.Contains("urn:test:one")).IsTrue();
        await Assert.That(iris.Contains("urn:test:ONE")).IsTrue();
        await Assert.That(iris.Contains("urn:test:two")).IsTrue();
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task MemberProbeEqualityReservesPropertyAndScalarWork(bool matches, int delta)
    {
        var name = new string('n', 2048);
        var text = new string('x', 2048);
        var left = new JObject { [name] = text };
        var right = new JObject { [name] = matches ? text : text[..^1] + "y" };
        var requiredWork = 4L + name.Length + 2L * text.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.EqualMemberProbeExpansion(left, right, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded member comparison.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(4L + name.Length + text.Length);
        }
        else
        {
            await Assert.That(LegacyWotJsonLdProbes.EqualMemberProbeExpansion(left, right, budget,
                CancellationToken.None)).IsEqualTo(matches);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.EqualMemberProbeExpansion(left, right, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task MemberProbeEqualityShortCircuitsAndIgnoresJsonLiteralContents()
    {
        var name = new string('n', 2048);
        var left = new JObject { [name] = "value" };
        var right = new JObject { [name[..^1] + "m"] = "value" };
        var missingBudget = new FederationReadBudget(new(maxWork: 1L + name.Length));
        await Assert.That(LegacyWotJsonLdProbes.EqualMemberProbeExpansion(left, right, missingBudget,
            CancellationToken.None)).IsFalse();
        await Assert.That(missingBudget.Work).IsEqualTo(1L + name.Length);

        var firstLiteral = new JObject
        {
            ["@type"] = "@json",
            ["@value"] = new JObject { ["secret"] = new string('x', 2048) }
        };
        var secondLiteral = new JObject
        {
            ["@type"] = "@json",
            ["@value"] = new JObject { ["secret"] = new string('y', 2048) }
        };
        var literalBudget = new FederationReadBudget(new(maxWork: 25));
        await Assert.That(LegacyWotJsonLdProbes.EqualMemberProbeExpansion(firstLiteral, secondLiteral,
            literalBudget, CancellationToken.None)).IsTrue();
        await Assert.That(literalBudget.Work).IsEqualTo(25L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ExpandedProjectionObjectSelectionReservesPredicateLookupWork(int delta)
    {
        var predicate = new string('p', 2048);
        var root = new JObject { ["other"] = 1 };
        var requiredWork = 2L + predicate.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.FindExpandedProjectionObject(root, predicate, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded projection scanning.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(1L + predicate.Length);
        }
        else
        {
            var selected = LegacyWotJsonLdProbes.FindExpandedProjectionObject(root, predicate, budget,
                CancellationToken.None);
            await Assert.That(selected is null).IsTrue();
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var beforeLookup = new FederationReadBudget(new(maxWork: predicate.Length));
        var lookupFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.FindExpandedProjectionObject(root, predicate, beforeLookup, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected rejection before predicate lookup.");
        await Assert.That(lookupFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeLookup.Work).IsEqualTo(1L);
    }

    [Test]
    public async Task ExpandedProjectionObjectSelectionRetainsLiteralAndDuplicateBehavior()
    {
        const string predicate = "urn:test:marker";
        var literal = new JObject { ["@value"] = new JObject { [predicate] = new JArray() } };
        var expected = new JObject { [predicate] = new JArray() };
        var expanded = new JArray(literal, expected);
        var requiredWork = 4L + predicate.Length;
        var exact = new FederationReadBudget(new(maxWork: requiredWork));

        var selected = LegacyWotJsonLdProbes.FindExpandedProjectionObject(expanded, predicate, exact,
            CancellationToken.None);
        await Assert.That(ReferenceEquals(selected, expected)).IsTrue();
        await Assert.That(exact.Work).IsEqualTo(requiredWork);

        var cumulative = new FederationReadBudget(new(maxWork: 2L * requiredWork - 1));
        LegacyWotJsonLdProbes.FindExpandedProjectionObject(expanded, predicate, cumulative, CancellationToken.None);
        var cumulativeFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.FindExpandedProjectionObject(expanded, predicate, cumulative, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative projection exhaustion.");
        await Assert.That(cumulativeFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(cumulative.Work).IsEqualTo(2L * requiredWork - 1);

        var duplicates = new JArray(new JObject { [predicate] = new JArray() },
            new JObject { [predicate] = new JArray() });
        var duplicateWork = 4L + 2L * predicate.Length;
        var duplicateBudget = new FederationReadBudget(new(maxWork: duplicateWork));
        var duplicateFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.FindExpandedProjectionObject(duplicates, predicate, duplicateBudget,
                    CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected competing projection identities.");
        await Assert.That(duplicateFailure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(duplicateBudget.Work).IsEqualTo(duplicateWork);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.FindExpandedProjectionObject(expanded, predicate, cancelled,
                    new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task ProjectionProbeComparisonReservesConcatenatedLength(bool matches, int delta)
    {
        var prefix = "urn:test:" + new string('p', 2048);
        const string suffix = ":probe";
        var actual = matches ? prefix + suffix : prefix + ":probx";
        var requiredWork = 1L + prefix.Length + suffix.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.MatchesProjectionProbeConcatenation(prefix, suffix, actual, budget,
                        CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded probe comparison.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(1L);
        }
        else
        {
            await Assert.That(LegacyWotJsonLdProbes.MatchesProjectionProbeConcatenation(prefix, suffix, actual,
                budget, CancellationToken.None)).IsEqualTo(matches);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }
    }

    [Test]
    public async Task ProjectionProbeComparisonPreservesOrdinalAndCumulativeBehavior()
    {
        var cases = new (string Prefix, string Suffix, string? Actual, bool Matches)[]
        {
            ("", "", "", true),
            ("a", "b", "ab", true),
            ("a", "b", "AB", false),
            ("a", "b", "ac", false),
            ("a", "b", "xb", false),
            ("a", "b", "a", false),
            ("a", "b", null, false),
            ("\uD83D", "\uDE00", "\U0001F600", true),
            ("\uD83D", "\uDE00", "\uD83D\uDE01", false)
        };
        foreach (var (prefix, suffix, actual, matches) in cases)
        {
            var budget = new FederationReadBudget();
            await Assert.That(LegacyWotJsonLdProbes.MatchesProjectionProbeConcatenation(prefix, suffix, actual,
                budget, CancellationToken.None)).IsEqualTo(matches);
            var expectedWork = actual is not null && actual.Length == prefix.Length + suffix.Length
                ? 1L + actual.Length : 1L;
            await Assert.That(budget.Work).IsEqualTo(expectedWork);
        }

        const string first = "urn:test:";
        const string last = "suffix";
        const string value = first + last;
        var requiredWork = 1L + value.Length;
        var cumulative = new FederationReadBudget(new(maxWork: 2L * requiredWork - 1));
        await Assert.That(LegacyWotJsonLdProbes.MatchesProjectionProbeConcatenation(first, last, value, cumulative,
            CancellationToken.None)).IsTrue();
        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.MatchesProjectionProbeConcatenation(first, last, value, cumulative,
                    CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative comparison exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(cumulative.Work).IsEqualTo(requiredWork + 1);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.MatchesProjectionProbeConcatenation(first, last, value, cancelled,
                    new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task ProjectionPrefixContextReservesKeyWorkBeforeMutation()
    {
        var prefix = new string('p', 2048);
        var marker = new string('m', 2048);
        var stages = new (long Limit, long Charged)[]
        {
            (prefix.Length, 1),
            ((long)prefix.Length + marker.Length, 1L + prefix.Length),
            (2L * prefix.Length + 2L * marker.Length, 1L + 2L * prefix.Length + marker.Length)
        };

        foreach (var (limit, charged) in stages)
        {
            var context = new JObject { [prefix] = "urn:test:" };
            var budget = new FederationReadBudget(new(maxWork: limit));
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.MarkProjectionPrefixContext(context, prefix, marker, "urn:scope:", budget,
                        CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded context inspection.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(charged);
            await Assert.That(context.Count).IsEqualTo(1);
            await Assert.That(context.Property(marker, StringComparison.Ordinal) is null).IsTrue();
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ProjectionPrefixContextChargesEveryUnmatchedScope(int delta)
    {
        var prefix = new string('p', 2048);
        var contexts = new JArray(new JObject(), new JObject());
        var requiredWork = 5L + 2L * prefix.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.MarkProjectionPrefixContext(contexts, prefix, "__probe", "urn:scope:",
                        budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative context exhaustion.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(requiredWork - 1);
        }
        else
        {
            LegacyWotJsonLdProbes.MarkProjectionPrefixContext(contexts, prefix, "__probe", "urn:scope:", budget,
                CancellationToken.None);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }
        await Assert.That(((JObject)contexts[0]!).Count).IsEqualTo(0);
        await Assert.That(((JObject)contexts[1]!).Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("vendor", true, -1)]
    [Arguments("vendor", true, 0)]
    [Arguments("vendor", true, 1)]
    [Arguments("vendor/part", false, -1)]
    [Arguments("vendor/part", false, 0)]
    [Arguments("vendor/part", false, 1)]
    public async Task ProjectionPrefixContextSharesInclusiveWorkAndPreservesBinding(
        string prefix, bool bound, int delta)
    {
        var marker = new string('m', 2048);
        var context = new JObject { [prefix] = "urn:test:" };
        var requiredWork = 10L + 2L * prefix.Length + 2L * marker.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.MarkProjectionPrefixContext(context, prefix, marker, "urn:scope:", budget,
                        CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded context traversal.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(requiredWork - 1);
        }
        else
        {
            LegacyWotJsonLdProbes.MarkProjectionPrefixContext(context, prefix, marker, "urn:scope:", budget,
                CancellationToken.None);
            await Assert.That(context[marker]!["@id"]!.Value<string>())
                .IsEqualTo(bound ? "urn:scope:bound" : "urn:scope:unbound");
            await Assert.That(context[marker]!["@protected"]!.Value<bool>()).IsFalse();
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectionPrefixContextPreservesExplicitFlagsAndNestedContexts(bool bound)
    {
        const string prefix = "vendor";
        const string marker = "__probe";
        var inner = new JObject
        {
            [prefix] = new JObject { ["@id"] = "urn:test:", ["@prefix"] = bound }
        };
        var context = new JObject { ["nested"] = new JObject { ["@context"] = inner } };
        LegacyWotJsonLdProbes.MarkProjectionPrefixContext(context, prefix, marker, "urn:scope:", new(),
            CancellationToken.None);
        await Assert.That(inner[marker]!["@id"]!.Value<string>())
            .IsEqualTo(bound ? "urn:scope:bound" : "urn:scope:unbound");
        await Assert.That(context.Property(marker, StringComparison.Ordinal) is null).IsTrue();

        var conflicting = new JObject { [prefix] = "urn:test:", [marker] = "occupied" };
        var conflictWork = 1L + prefix.Length + marker.Length;
        var conflictBudget = new FederationReadBudget(new(maxWork: conflictWork));
        var conflict = await Assert.That(() =>
                LegacyWotJsonLdProbes.MarkProjectionPrefixContext(conflicting, prefix, marker, "urn:scope:",
                    conflictBudget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a marker conflict.");
        await Assert.That(conflict.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(conflictBudget.Work).IsEqualTo(conflictWork);
        await Assert.That(conflicting[marker]!.Value<string>()).IsEqualTo("occupied");

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.MarkProjectionPrefixContext(new JObject { [prefix] = "urn:test:" }, prefix,
                    marker, "urn:scope:", cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ExpandedProjectionTypesReserveIriValidationWork(int delta)
    {
        var type = "urn:test:" + new string('x', 2048);
        var requiredWork = 1L + type.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.ReadExpandedProjectionType(new JValue(type), budget, "Invalid type."))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded IRI validation.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(1L);
        }
        else
        {
            await Assert.That(LegacyWotJsonLdProbes.ReadExpandedProjectionType(new JValue(type), budget, "Invalid type."))
                .IsEqualTo(type);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var invalidBudget = new FederationReadBudget();
        var invalid = await Assert.That(() =>
                LegacyWotJsonLdProbes.ReadExpandedProjectionType(new JValue(7), invalidBudget, "Invalid type."))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an invalid type.");
        await Assert.That(invalid.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(invalidBudget.Work).IsEqualTo(1L);
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task ProjectionRootTypesReserveHashAndValidationWork(bool marked, int delta)
    {
        var type = "urn:test:" + new string('x', 2048);
        var projection = WotJsonLdBaseResolver.ProjectionVocabulary + "projection";
        var values = marked ? new JArray(projection, type) : new JArray(type);
        var root = new JObject { ["@type"] = values };
        var requiredWork = marked ? 2L * (2L + projection.Length + type.Length) : 1L + type.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.ProjectionRootTypes(root, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded type processing.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work < requiredWork).IsTrue();
        }
        else
        {
            var types = LegacyWotJsonLdProbes.ProjectionRootTypes(root, budget, CancellationToken.None);
            await Assert.That(types.Contains(type)).IsTrue();
            await Assert.That(types.Contains(projection)).IsEqualTo(marked);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.ProjectionRootTypes(root, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task ProjectionRootTypeValidationRetainsMarkerBoundary()
    {
        var projection = WotJsonLdBaseResolver.ProjectionVocabulary + "projection";
        var ordinary = new JObject { ["@type"] = new JArray(7) };
        var marked = new JObject { ["@type"] = new JArray(7, projection) };

        var types = LegacyWotJsonLdProbes.ProjectionRootTypes(ordinary, new(), CancellationToken.None);
        await Assert.That(types.Count).IsEqualTo(0);
        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.ProjectionRootTypes(marked, new(), CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an invalid marked type.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task AuthoredTypeArrayScanSharesWorkAndCancellation(int delta)
    {
        var root = JObject.Parse("""{"a":[{},{"@type":["one","two"]}]}""");
        const long requiredWork = 4;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.ContainsAuthoredTypeArray(root, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded type-array scanning.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(3L);
        }
        else
        {
            await Assert.That(LegacyWotJsonLdProbes.ContainsAuthoredTypeArray(root, budget, CancellationToken.None))
                .IsTrue();
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.ContainsAuthoredTypeArray(root, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task AuthoredTypeArrayScanSkipsContextsAndSingleValues()
    {
        var context = JObject.Parse("""{"@context":{"@type":["one","two"]},"ordinary":{}}""");
        var contextBudget = new FederationReadBudget(new(maxWork: 2));
        await Assert.That(LegacyWotJsonLdProbes.ContainsAuthoredTypeArray(context, contextBudget, CancellationToken.None))
            .IsFalse();
        await Assert.That(contextBudget.Work).IsEqualTo(2L);

        var single = JObject.Parse("""{"@type":["one"]}""");
        var singleBudget = new FederationReadBudget(new(maxWork: 3));
        await Assert.That(LegacyWotJsonLdProbes.ContainsAuthoredTypeArray(single, singleBudget, CancellationToken.None))
            .IsFalse();
        await Assert.That(singleBudget.Work).IsEqualTo(3L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task TypeArrayProbeReservesHashAndCollisionScanWork(int delta)
    {
        var authored = new string('x', 2048);
        const string prefix = "urn:xregistry:internal:jsonld-type-probe:";
        var probeLength = prefix.Length + 64;
        var requiredWork = 2L + 2L * authored.Length + probeLength;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.CreateTypeArrayProbe(authored, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded probe work.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(1L + authored.Length);
        }
        else
        {
            var probe = LegacyWotJsonLdProbes.CreateTypeArrayProbe(authored, budget, CancellationToken.None);
            await Assert.That(probe.StartsWith(prefix, StringComparison.Ordinal)).IsTrue();
            await Assert.That(probe.Length).IsEqualTo(probeLength);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var beforeHash = new FederationReadBudget(new(maxWork: 64));
        var hashFailure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CreateTypeArrayProbe(authored, beforeHash, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected rejection before hashing.");
        await Assert.That(hashFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(beforeHash.Work).IsEqualTo(0L);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.CreateTypeArrayProbe(authored, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task AuthoredTypeArrayCountingSharesWorkAndSkipsContexts(int delta)
    {
        var root = JObject.Parse("""
            {"@type":["one","two"],"child":{"@type":["three","four"]},
             "@context":{"ignored":{"@type":["five","six"]}}}
            """);
        const long requiredWork = 8;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.CountAuthoredTypeArrays(root, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded type-array counting.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(7L);
        }
        else
        {
            await Assert.That(LegacyWotJsonLdProbes.CountAuthoredTypeArrays(root, budget, CancellationToken.None))
                .IsEqualTo(2);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.CountAuthoredTypeArrays(root, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task MovingFinalTypeValuesReservesTraversalWork(int delta)
    {
        var root = JObject.Parse("""{"@type":["one","two"],"child":{"@type":["three","four"]}}""");
        const string probe = "urn:test:probe";
        const long requiredWork = 12;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));
        var current = 0;
        bool Move() => LegacyWotJsonLdProbes.MoveFinalTypeValues(root, ref current, 1, probe,
            budget, CancellationToken.None);
        var types = (JArray)root["child"]!["@type"]!;

        if (delta < 0)
        {
            var failure = await Assert.That(Move).Throws<FederationException>() ??
                throw new InvalidOperationException("Expected bounded type-array traversal.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(8L);
            await Assert.That(types.Count).IsEqualTo(2);
            await Assert.That(types[0]!.Value<string>()).IsEqualTo("three");
            await Assert.That(types[1]!.Value<string>()).IsEqualTo("four");
        }
        else
        {
            await Assert.That(Move()).IsTrue();
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
            await Assert.That(types.Count).IsEqualTo(3);
            await Assert.That(types[0]!.Value<string>()).IsEqualTo("four");
            await Assert.That(types[1]!.Value<string>()).IsEqualTo("three");
            await Assert.That(types[2]!.Value<string>()).IsEqualTo(probe);
        }

        var cancelled = new FederationReadBudget();
        var cancelledIndex = 0;
        await Assert.That(() => LegacyWotJsonLdProbes.MoveFinalTypeValues(root, ref cancelledIndex, 0, probe,
                cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task NullFinalTypeProbeReservesTraversalAndComparisonWork(int delta)
    {
        const string probe = "urn:test:probe";
        var root = JObject.Parse("""{"nested":{"@type":[null,"urn:test:probe"]}}""");
        var requiredWork = 4L + probe.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.ContainsNullFinalTypeExpansionWithProbe(root, probe, budget,
                        CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded type probing.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(4L);
        }
        else
        {
            await Assert.That(LegacyWotJsonLdProbes.ContainsNullFinalTypeExpansionWithProbe(root, probe, budget,
                CancellationToken.None)).IsTrue();
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var ordinary = JObject.Parse("""{"@type":["urn:test:other","urn:test:probe"]}""");
        await Assert.That(LegacyWotJsonLdProbes.ContainsNullFinalTypeExpansionWithProbe(ordinary, probe, new(),
            CancellationToken.None)).IsFalse();
        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.ContainsNullFinalTypeExpansionWithProbe(root, probe, cancelled,
                    new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, -1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task JsonTokenSerializationAndCloningShareInclusiveWork(bool clone, int delta)
    {
        var name = new string('k', 512);
        var content = new string('v', 2048);
        var root = new JObject { [name] = new JArray(content, 42, true, JValue.CreateNull()) };
        var requiredWork = 7L + name.Length + content.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
            {
                if (clone) { _ = LegacyWotJsonLdProbes.CloneJsonToken(root, budget, CancellationToken.None); }
                else { _ = LegacyWotJsonLdProbes.SerializeJsonToken(root, budget, CancellationToken.None); }
            }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded JSON work.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work).IsEqualTo(requiredWork - 1);
            await Assert.That(root[name]![0]!.Value<string>()).IsEqualTo(content);
        }
        else if (clone)
        {
            var copy = LegacyWotJsonLdProbes.CloneJsonToken(root, budget, CancellationToken.None);
            await Assert.That(copy[name]![0]!.Value<string>()).IsEqualTo(content);
            copy[name]![0] = "changed";
            await Assert.That(root[name]![0]!.Value<string>()).IsEqualTo(content);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }
        else
        {
            var json = LegacyWotJsonLdProbes.SerializeJsonToken(root, budget, CancellationToken.None);
            await Assert.That(json).IsEqualTo("{\"" + name + "\":[\"" + content + "\",42,true,null]}");
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.SerializeJsonToken(root, cancelled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments("integer")]
    [Arguments("bytes")]
    [Arguments("uri")]
    public async Task JsonTokenSerializationChargesVariableScalarLengths(string kind)
    {
        var integer = BigInteger.One << 8192;
        var bytes = new byte[2048];
        var address = "https://example.test/" + new string('x', 2048);
        var uri = new Uri(address);
        var value = kind switch
        {
            "integer" => new JValue(integer),
            "bytes" => new JValue(bytes),
            _ => new JValue(uri)
        };
        var length = kind switch
        {
            "integer" => 3L * integer.GetByteCount(),
            "bytes" => bytes.LongLength,
            _ => uri.OriginalString.Length
        };
        var expectedJson = kind switch
        {
            "integer" => integer.ToString(CultureInfo.InvariantCulture),
            "bytes" => "\"" + Convert.ToBase64String(bytes) + "\"",
            _ => "\"" + address + "\""
        };
        var limited = new FederationReadBudget(new(maxWork: length));
        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.SerializeJsonToken(value, limited, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded scalar work.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(limited.Work).IsEqualTo(1L);

        var exact = new FederationReadBudget(new(maxWork: 1 + length));
        await Assert.That(LegacyWotJsonLdProbes.SerializeJsonToken(value, exact, CancellationToken.None))
            .IsEqualTo(expectedJson);
        await Assert.That(exact.Work).IsEqualTo(1 + length);
    }

    [Test]
    public async Task RepeatedJsonSerializationConsumesCumulativeWork()
    {
        var content = new string('x', 2048);
        var value = new JValue(content);
        var perOperation = 1L + content.Length;
        var limited = new FederationReadBudget(new(maxWork: 2 * perOperation - 1));

        _ = LegacyWotJsonLdProbes.SerializeJsonToken(value, limited, CancellationToken.None);
        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.SerializeJsonToken(value, limited, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(limited.Work).IsEqualTo(perOperation + 1);

        var exact = new FederationReadBudget(new(maxWork: 2 * perOperation));
        var first = LegacyWotJsonLdProbes.SerializeJsonToken(value, exact, CancellationToken.None);
        var second = LegacyWotJsonLdProbes.SerializeJsonToken(value, exact, CancellationToken.None);
        await Assert.That(first).IsEqualTo(second);
        await Assert.That(exact.Work).IsEqualTo(2 * perOperation);
    }

    [Test]
    [Arguments("\u00e9\U0001f600", "\"\u00e9\U0001f600\"", -1)]
    [Arguments("\u00e9\U0001f600", "\"\u00e9\U0001f600\"", 0)]
    [Arguments("\u00e9\U0001f600", "\"\u00e9\U0001f600\"", 1)]
    [Arguments("a\n\"\\", "\"a\\n\\\"\\\\\"", -1)]
    [Arguments("a\n\"\\", "\"a\\n\\\"\\\\\"", 0)]
    [Arguments("a\n\"\\", "\"a\\n\\\"\\\\\"", 1)]
    public async Task SerializedJsonResultUsesExactUtf8Bytes(string content, string json, int delta)
    {
        var value = new JValue(content);
        var bytes = Encoding.UTF8.GetByteCount(json);
        var requiredWork = 1L + content.Length + json.Length;
        var budget = new FederationReadBudget(new(maxResultBytes: bytes + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.CheckSerializedJson(value, budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a result byte limit.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(budget.Work <= requiredWork).IsTrue();
        }
        else
        {
            LegacyWotJsonLdProbes.CheckSerializedJson(value, budget, CancellationToken.None);
            await Assert.That(budget.Work).IsEqualTo(requiredWork);
        }
        await Assert.That(LegacyWotJsonLdProbes.SerializeJsonToken(value, new(), CancellationToken.None))
            .IsEqualTo(json);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task SerializedJsonResultCountsAcrossEncodingBuffers(int delta)
    {
        var content = new string('x', 511) + "\U0001f600" + new string('y', 1024) + "\u00e9";
        var json = "\"" + content + "\"";
        var bytes = Encoding.UTF8.GetByteCount(json);
        var budget = new FederationReadBudget(new(maxResultBytes: bytes + delta));

        if (delta < 0)
        {
            var failure = await Assert.That(() =>
                    LegacyWotJsonLdProbes.CheckSerializedJson(new JValue(content), budget, CancellationToken.None))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a result byte limit.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            LegacyWotJsonLdProbes.CheckSerializedJson(new JValue(content), budget, CancellationToken.None);
            await Assert.That(budget.Work).IsEqualTo(1L + content.Length + json.Length);
        }
    }

    [Test]
    public async Task NestedJsonResultByteFailureSurvivesWriterDisposal()
    {
        var value = new JObject { ["nested"] = new JArray(7) };
        var budget = new FederationReadBudget(new(maxWork: 22, maxResultBytes: 11));

        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CheckSerializedJson(value, budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a result byte limit.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(failure.Message).IsEqualTo("The operation exceeds a configured bound.");
        await Assert.That(budget.Work).IsEqualTo(22L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task JsonResultByteCountingPreservesSurrogatePairsAcrossWrites(int delta)
    {
        var budget = new FederationReadBudget(new(maxResultBytes: 4 + delta));
        using var writer = new LegacyWotJsonLdProbes.JsonByteCountingWriter(budget, CancellationToken.None);
        writer.Write('\ud83d');

        if (delta < 0)
        {
            var failure = await Assert.That(() => writer.Write('\ude00')).Throws<FederationException>() ??
                throw new InvalidOperationException("Expected a result byte limit.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            writer.Write('\ude00');
            writer.Complete();
        }
        await Assert.That(budget.Work).IsEqualTo(2L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task JsonResultByteCountingCompletesAnUnpairedSurrogate(int delta)
    {
        var budget = new FederationReadBudget(new(maxResultBytes: 3 + delta));
        using var writer = new LegacyWotJsonLdProbes.JsonByteCountingWriter(budget, CancellationToken.None);
        writer.Write('\ud800');

        if (delta < 0)
        {
            var failure = await Assert.That(writer.Complete).Throws<FederationException>() ??
                throw new InvalidOperationException("Expected a result byte limit.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            writer.Complete();
        }
        await Assert.That(budget.Work).IsEqualTo(1L);
    }

    [Test]
    public async Task JsonResultByteCountingUsesSharedWorkAndCancellation()
    {
        var budget = new FederationReadBudget(new(maxWork: 1));
        using var writer = new LegacyWotJsonLdProbes.JsonByteCountingWriter(budget, CancellationToken.None);
        writer.Write('a');
        var failure = await Assert.That(() => writer.Write('b')).Throws<FederationException>() ??
            throw new InvalidOperationException("Expected cumulative output work exhaustion.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(1L);

        var cancelled = new FederationReadBudget();
        using var cancelledWriter = new LegacyWotJsonLdProbes.JsonByteCountingWriter(cancelled,
            new CancellationToken(true));
        await Assert.That(() => cancelledWriter.Write('a')).Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task LegacyJsonLdExpansionReservesPayloadThatReplacementCanDiscard()
    {
        var document = new FederationDocument(Encoding.UTF8.GetBytes(
            "{\"data\":\"" + new string('x', 2048) + "\"}"));
        var uri = new Uri("https://example.test/model.json");
        var baseWork = 2L + uri.OriginalString.Length + 2L * uri.AbsoluteUri.Length;
        var budget = new FederationReadBudget(new(maxWork: document.Length + baseWork + 100));

        var failure = await Assert.That(async () =>
                await LegacyWotJsonLdProbes.DiscoverOrdinaryMembersAsync(document,
                    uri, new Dictionary<Uri, FederationDocument>(), null, budget, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded JSON-LD input.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(document.Length + baseWork + 15);
        var candidateBudget = new FederationReadBudget(new(maxWork: document.Length + baseWork + 100));
        var references = WotJsonLdBaseResolver.DiscoverExpandedReferences(document, uri,
            new Dictionary<Uri, FederationDocument>(), candidateBudget, CancellationToken.None);
        await Assert.That(references.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task MissingContextLookupReservesUriWork(int delta)
    {
        var uri = new Uri("https://example.test/" + new string('x', 2048));
        var contexts = new Dictionary<string, FederationDocument>(StringComparer.Ordinal);
        var loaded = new Dictionary<string, JToken>(StringComparer.Ordinal);
        var beforeLookup = 1L + uri.OriginalString.Length;
        var requiredWork = beforeLookup + 3L * uri.AbsoluteUri.Length;
        var budget = new FederationReadBudget(new(maxWork: requiredWork + delta));

        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, budget, null, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a missing captured context.");

        await Assert.That(failure.Code).IsEqualTo(delta < 0
            ? FederationErrorCode.LimitExceeded : FederationErrorCode.UnsupportedOperation);
        await Assert.That(budget.Work).IsEqualTo(delta < 0 ? beforeLookup : requiredWork);
        await Assert.That(loaded.Count).IsEqualTo(0);

        var cancelled = new FederationReadBudget();
        await Assert.That(() =>
                LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, cancelled, null, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task InvalidCapturedContextBaseIsRejectedBeforeReadingOrCachingBytes()
    {
        var uri = new Uri("https://example.test/context");
        var contexts = new Dictionary<string, FederationDocument>(StringComparer.Ordinal)
        {
            [uri.AbsoluteUri] = new("""{"@context":{}}"""u8, documentBase: "./relative")
        };
        var loaded = new Dictionary<string, JToken>(StringComparer.Ordinal);
        var budget = new FederationReadBudget();
        var failure = await Assert.That(() =>
            LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, budget, null, CancellationToken.None))
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(budget.BytesRead).IsEqualTo(0L);
        await Assert.That(budget.ObjectsRead).IsEqualTo(0L);
        await Assert.That(loaded.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(64, false)]
    [Arguments(65, true)]
    public async Task CapturedContextParsingUsesTheSessionJsonDepth(int depth, bool allowed)
    {
        var uri = new Uri("https://example.test/context");
        var json = """{"@context":{},"marker":""" + new string('[', 64) +
            "\"retained\"" + new string(']', 64) + "}";
        var contexts = new Dictionary<string, FederationDocument>(StringComparer.Ordinal)
        {
            [uri.AbsoluteUri] = new(Encoding.UTF8.GetBytes(json))
        };
        var loaded = new Dictionary<string, JToken>(StringComparer.Ordinal);
        var budget = new FederationReadBudget(new(maxJsonDepth: depth));
        if (!allowed)
        {
            var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, budget, null, CancellationToken.None))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(loaded.Count).IsEqualTo(0);
            return;
        }

        var context = LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, budget, null, CancellationToken.None);
        var value = ((JObject)context.Document)["marker"]!;
        for (var index = 0; index < 64; index++) { value = ((JArray)value)[0]; }
        await Assert.That((string?)value).IsEqualTo("retained");
    }

    [Test]
    [Arguments(3, false)]
    [Arguments(4, true)]
    public async Task ExpandedJsonLdDepthCountsContainersButNotPropertiesOrScalars(int depth, bool allowed)
    {
        var token = JArray.Parse("""[{"p":[{"@value":"text"}]}]""");
        var budget = new FederationReadBudget(new(maxJsonDepth: depth));
        if (allowed)
        {
            var clone = LegacyWotJsonLdProbes.CloneJsonToken(token, budget, CancellationToken.None);
            await Assert.That(ReferenceEquals(clone, token)).IsFalse();
            await Assert.That(JToken.DeepEquals(clone, token)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.CloneJsonToken(token, budget, CancellationToken.None)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
    }

    [Test]
    public async Task CapturedContextPreservesDateShapedJsonStringsAcrossCacheReads()
    {
        var uri = new Uri("https://example.test/context");
        var contexts = new Dictionary<string, FederationDocument>(StringComparer.Ordinal)
        {
            [uri.AbsoluteUri] = new("""{"@context":{"@language":null},"marker":"2026-01-02T03:04:05.000+01:00"}"""u8.ToArray())
        };
        var loaded = new Dictionary<string, JToken>(StringComparer.Ordinal);
        var budget = new FederationReadBudget();
        for (var index = 0; index < 2; index++)
        {
            var context = LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, budget, null, CancellationToken.None);
            var marker = ((JObject)context.Document)["marker"]!;
            await Assert.That(marker.Type).IsEqualTo(JTokenType.String);
            await Assert.That((string?)marker).IsEqualTo("2026-01-02T03:04:05.000+01:00");
        }
        await Assert.That(budget.ObjectsRead).IsEqualTo(1L);
    }

    [Test]
    public async Task CachedContextLookupPreservesCloningAndInclusiveWork()
    {
        var uri = new Uri("https://example.test/context");
        var document = new FederationDocument(Encoding.UTF8.GetBytes("""{"@context":{}}"""));
        var cached = JObject.Parse("""{"@context":{}}""");
        var contexts = new Dictionary<string, FederationDocument>(StringComparer.Ordinal)
        {
            [uri.AbsoluteUri] = document
        };
        var loaded = new Dictionary<string, JToken>(StringComparer.Ordinal) { [uri.AbsoluteUri] = cached };
        var measured = new FederationReadBudget();

        var first = LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, measured, null, CancellationToken.None);
        var copy = first.Document as JToken ?? throw new InvalidOperationException("Expected a JSON context.");
        await Assert.That(ReferenceEquals(copy, cached)).IsFalse();
        await Assert.That(JToken.DeepEquals(copy, cached)).IsTrue();
        await Assert.That(measured.BytesRead).IsEqualTo(0L);
        await Assert.That(measured.ObjectsRead).IsEqualTo(0L);

        var exact = new FederationReadBudget(new(maxWork: measured.Work));
        _ = LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, exact, null, CancellationToken.None);
        await Assert.That(exact.Work).IsEqualTo(measured.Work);

        var below = new FederationReadBudget(new(maxWork: measured.Work - 1));
        var failure = await Assert.That(() =>
                LegacyWotJsonLdProbes.LoadContextCore(uri, contexts, loaded, below, null, CancellationToken.None))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected bounded cached context work.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(JToken.DeepEquals(cached, JObject.Parse("""{"@context":{}}"""))).IsTrue();
    }
}
