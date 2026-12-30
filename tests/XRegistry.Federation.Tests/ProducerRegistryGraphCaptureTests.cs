// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class ProducerRegistryGraphCaptureTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapturesACompleteDocumentViewWithoutReadingDomainDocuments(bool producerOwned)
    {
        var source = Source("first", producerOwned);
        source.AddGroup("g");
        source.AddResource("g", "item", Versions("v1", "v2"), "v2");
        source.AddAlias("g", "alias", "/gs/g/rs/item");
        ProducerRegistryResult captured;
        await using (var view = View(source, budget: new FederationReadBudget(new(maxSources: 1))))
        {
            captured = await view.CaptureRegistryGraphAsync();
        }

        var root = captured.Metadata;
        var group = root.GetProperty("gs").GetProperty("g");
        var item = group.GetProperty("rs").GetProperty("item");
        var alias = group.GetProperty("rs").GetProperty("alias");
        await Assert.That(captured.SelectedXid).IsEqualTo("/");
        await Assert.That(root.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(root.GetProperty("model").ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(root.GetProperty("modelsource").ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(root.GetProperty("capabilities").GetProperty("available")
            .GetProperty("entities").GetProperty("mutable").GetBoolean()).IsFalse();
        await Assert.That(group.GetProperty("rscount").GetInt32()).IsEqualTo(2);
        await Assert.That(item.GetProperty("meta").GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        await Assert.That(item.GetProperty("versions").EnumerateObject().Select(version => version.Name))
            .IsEquivalentTo(["v1", "v2"], StringComparer.Ordinal);
        await Assert.That(item.GetProperty("versions").GetProperty("v2").GetProperty("self").GetString())
            .IsEqualTo("#/gs/g/rs/item/versions/v2");
        await Assert.That(item.GetProperty("versions").GetProperty("v2").TryGetProperty("r", out _)).IsFalse();
        await Assert.That(item.GetProperty("versions").GetProperty("v2").TryGetProperty("rbase64", out _)).IsFalse();
        await Assert.That(alias.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo("/gs/g/rs/item");
        await Assert.That(alias.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        await Assert.That(source.Closes).IsEqualTo(1);
        await Assert.That(captured.Origins.Single().Context).IsEqualTo(source.Context);

        var retained = Retain(captured, source.Model);
        var metadata = await retained.ReadAsync(new(FederationOperation.Entity, "/gs/g/rs/item/meta"));
        await Assert.That(metadata.Metadata.GetProperty("entity").GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        var missing = await Assert.That(async () =>
        {
            await retained.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/item/versions/v2"));
        }).Throws<FederationException>();
        await Assert.That(missing!.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    public async Task CapturesVisibleMembersFromMultipleSourcesWithResourceUnitShadowing()
    {
        var first = Source("first");
        first.AddGroup("g");
        first.AddResource("g", "shared", Versions("v1"));
        first.AddResource("g", "alpha", Versions("v1"));
        var second = Source("second");
        second.AddGroup("g");
        second.AddResource("g", "shared", Versions("v2"), "v2");
        second.AddResource("g", "beta", Versions("v1"));
        second.AddGroup("h");
        second.AddResource("h", "other", Versions("v1"));
        await using var view = View(first, second);

        var captured = await view.CaptureRegistryGraphAsync();

        var root = captured.Metadata;
        var groups = root.GetProperty("gs");
        var resources = groups.GetProperty("g").GetProperty("rs");
        await Assert.That(root.GetProperty("gscount").GetInt32()).IsEqualTo(2);
        await Assert.That(groups.GetProperty("g").GetProperty("rscount").GetInt32()).IsEqualTo(3);
        await Assert.That(resources.EnumerateObject().Select(resource => resource.Name))
            .IsEquivalentTo(["alpha", "beta", "shared"], StringComparer.Ordinal);
        await Assert.That(resources.GetProperty("shared").GetProperty("versions").EnumerateObject()
            .Select(version => version.Name)).IsEquivalentTo(["v1"], StringComparer.Ordinal);
        await Assert.That(groups.GetProperty("h").GetProperty("rs").TryGetProperty("other", out _)).IsTrue();
        await Assert.That(captured.Origins.Select(origin => origin.Name))
            .IsEquivalentTo(["first", "second"], StringComparer.Ordinal);
        await Assert.That(captured.MemberOrigins["/gs/g"].Name).IsEqualTo("first");
        await Assert.That(captured.MemberOrigins["/gs/g/rs/shared"].Name).IsEqualTo("first");
        await Assert.That(captured.MemberOrigins["/gs/g/rs/beta/versions/v1"].Name).IsEqualTo("second");
        await Assert.That(captured.MemberOrigins["/gs/h"].Name).IsEqualTo("second");
        await Assert.That(first.Reads.Concat(second.Reads)
            .Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CollectionMembersAreRetainedReadDependenciesForEitherOwnership(bool producerOwned)
    {
        var source = Source("first", producerOwned);
        source.AddGroup("a");
        source.AddGroup("b");
        await using var view = View(source);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs"));

        await Assert.That(result.Metadata.EnumerateObject().Select(group => group.Name))
            .IsEquivalentTo(["a", "b"], StringComparer.Ordinal);
        await Assert.That(result.Dependencies.Any(dependency => dependency.Source == "first" &&
            dependency.Path.EscapedPath == "/gs/a")).IsTrue();
        await Assert.That(result.Dependencies.Any(dependency => dependency.Source == "first" &&
            dependency.Path.EscapedPath == "/gs/b")).IsTrue();
        if (producerOwned)
        {
            await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Entity &&
                read.Target == "/gs/b")).IsFalse();
        }
    }

    [Test]
    public async Task CapturedDocumentViewCanBeRecapturedWithoutItsDomainDocuments()
    {
        var source = Source("first");
        source.AddGroup("g");
        source.AddResource("g", "item", Versions("v1"));
        source.AddAlias("g", "alias", "/gs/g/rs/item");
        ProducerRegistryResult first;
        await using (var view = View(source))
        {
            first = await view.CaptureRegistryGraphAsync();
        }
        var retained = Retain(first, source.Model);
        var registration = new FederationSourceRegistration("captured", FederationRepresentation.DocumentView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(retained, static () => ValueTask.CompletedTask)));
        await using var recapturedView = new ProducerRegistryView(source.Model,
            new("https://view.test/registry"), "view", [registration]);

        var second = await recapturedView.CaptureRegistryGraphAsync();

        var resources = second.Metadata.GetProperty("gs").GetProperty("g").GetProperty("rs");
        await Assert.That(resources.GetProperty("item").GetProperty("versions").TryGetProperty("v1", out _)).IsTrue();
        await Assert.That(resources.GetProperty("alias").GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo("/gs/g/rs/item");
        await Assert.That(second.Origins.Single().Context).IsEqualTo(retained.Context);
    }

    [Test]
    public async Task EmptyCollectionsAndMetadataOnlyVersionsRemainPartOfTheGraph()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""));
        var source = new ProducerModelDataSource("first", model);
        source.AddGroup("empty");
        source.AddGroup("g");
        source.AddResource("g", "item", Versions("v1"));
        source.Entities["/gs/g/rs/item/versions/v1"].Remove("contenttype");
        await using var view = View(source);

        var captured = await view.CaptureRegistryGraphAsync();

        var groups = captured.Metadata.GetProperty("gs");
        await Assert.That(groups.GetProperty("empty").GetProperty("rs").EnumerateObject()).IsEmpty();
        await Assert.That(groups.GetProperty("g").GetProperty("rs").GetProperty("item")
            .GetProperty("versions").TryGetProperty("v1", out _)).IsTrue();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task ProducerOwnedCountMismatchRejectsTheGraph()
    {
        var source = Source("first", producerOwned: true);
        source.AddGroup("g");
        source.AddResource("g", "item", Versions("v1"));
        source.Entities["/gs/g"]["rscount"] = 2;
        await using var view = View(source);

        var failure = await Assert.That(async () => await view.CaptureRegistryGraphAsync())
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task IncompleteCollectionFailsBeforeReturningAGraphOrConsultingLaterSources()
    {
        var first = Source("first");
        first.AddGroup("g");
        first.Complete = false;
        var second = Source("second");
        second.AddGroup("g");
        await using var view = View(first, second);

        var failure = await Assert.That(async () => await view.CaptureRegistryGraphAsync())
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(second.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("g", "ITEM", "/gs/g/rs/item/versions/v1")]
    [Arguments("G", "other", "/gs/g/rs/missing$details")]
    [Arguments("G", "other", "/gs/g/rs")]
    public async Task ExactProducerReadsCheckCompetingSiblingsBeforeContent(string group, string id, string path)
    {
        var first = Source("first");
        first.AddGroup("g");
        first.AddResource("g", "item", Versions("v1"));
        var second = Source("second");
        second.AddGroup(group);
        second.AddResource(group, id, Versions("v1"));
        await using var view = View(first, second);
        await Check.Error(() => view.ReadAsync(RegistryPath.Parse(path)).AsTask(), FederationErrorCode.Ambiguous);
        await Assert.That(first.Reads.Concat(second.Reads).Any(r => r.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task CaseCollidingVisibleIdsRejectInsteadOfProducingAnAmbiguousGraph()
    {
        var first = Source("first");
        first.AddGroup("g");
        first.AddResource("g", "item", Versions("v1"));
        var second = Source("second");
        second.AddGroup("g");
        second.AddResource("g", "ITEM", Versions("v1"));
        await using var view = View(first, second);

        var failure = await Assert.That(async () => await view.CaptureRegistryGraphAsync())
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    public async Task GraphCaptureRejectsSourceContextChangesWithoutTryingAnotherSource()
    {
        var first = Source("first");
        first.AddGroup("g");
        var drifting = new DriftingSource(first);
        var second = Source("second");
        second.AddGroup("g");
        await using var view = new ProducerRegistryView(first.Model, new("https://view.test/registry"), "view",
            [drifting.Registration(), second.Registration()]);

        var failure = await Assert.That(async () => await view.CaptureRegistryGraphAsync())
            .Throws<FederationException>();

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(second.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task GraphCaptureUsesTheViewBudgetAndHonorsCancellation()
    {
        var limited = Source("limited");
        limited.AddGroup("g");
        limited.AddResource("g", "item", Versions("v1"));
        await using (var view = View(limited, budget: new FederationReadBudget(new(maxRequests: 1))))
        {
            var failure = await Assert.That(async () => await view.CaptureRegistryGraphAsync())
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }

        var cancelled = Source("cancelled");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await using var cancelledView = View(cancelled);
        await Assert.That(async () => await cancelledView.CaptureRegistryGraphAsync(cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Opens).IsEqualTo(0);
    }

    private static ProducerModelDataSource Source(string name, bool producerOwned = false) =>
        new(name, RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}""")))
        { ProducerOwned = producerOwned };

    private static Dictionary<string, string> Versions(params string[] ids) =>
        ids.ToDictionary(id => id, _ => "{}", StringComparer.Ordinal);

    private static ProducerRegistryView View(ProducerModelDataSource first, ProducerModelDataSource? second = null,
        FederationReadBudget? budget = null) =>
        new(first.Model, new("https://view.test/registry"), "view",
            second is null ? [first.Registration()] : [first.Registration(), second.Registration()], budget);

    private static CapturedRegistryReadSource Retain(ProducerRegistryResult result, RegistryModel model) =>
        new(Encoding.UTF8.GetBytes(result.Metadata.GetRawText()), model,
            new("test", "urn:test:producer-graph", "revision", true),
            new Dictionary<string, FederationDocument>(StringComparer.Ordinal));

    private sealed class DriftingSource(ProducerModelDataSource source) : IFederationReadSource
    {
        private bool _changed;
        public NativeRegistryContext Context => _changed ? new("http", "https://changed.test/registry") : source.Context;
        public RegistryModel Model => source.Model;
        public JsonElement Capabilities => source.Capabilities;

        internal FederationSourceRegistration Registration() => new("first", FederationRepresentation.ApiView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(this, static () => ValueTask.CompletedTask)));

        public async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request,
            CancellationToken cancellationToken = default)
        {
            var result = await source.ReadAsync(request, cancellationToken);
            if (request.Operation == FederationOperation.Collection && request.Target == "/gs") { _changed = true; }
            return result;
        }
    }
}
