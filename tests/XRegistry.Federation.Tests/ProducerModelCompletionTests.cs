// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class ProducerModelCompletionTests
{
    private const string ConstraintModel = """
        {"groups":{"gs":{"singular":"g","attributes":{"expected":"string"},
          "constraints":{"rs.color":{"enum":["red","blue"],"default":"red","equals":"expected"}},
          "resources":{"rs":{"singular":"r","attributes":{"color":{"type":"string","required":true,"default":"blue"}}}}
        }}}
        """;

    private const string MatchingModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
          "payload":{"type":"object","attributes":{
            "number":{"type":"decimal","matchversions":true},
            "at":{"type":"timestamp","matchversions":true},
            "opaque":{"type":"any"}
          }}
        }}}}}}
        """;

    [Test]
    [Arguments("/gs/g")]
    [Arguments("/gs/g/rs/item/meta")]
    public async Task ProducerRejectsInvalidDeprecationRangesWithoutReadingDocuments(string xid)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities[xid]["deprecated"] = JsonNode.Parse(
            """{"effective":"2030-01-01T00:00:00Z","removal":"2029-12-31T23:59:59Z"}""");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration()]);

        var failure = await Assert.That(async () => await view.ReadAsync(RegistryPath.Parse(xid)))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an invalid deprecation range.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Any(static read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task StaticNestedMatchVersionsUsesExactNumbersAndTimestampInstantsFromOneSelectedResource()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(MatchingModel));
        var first = new ProducerModelDataSource("first", model);
        first.AddGroup("g");
        first.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"payload":{"number":9007199254740993.000,"at":"2026-09-14T00:00:00.123456789+02:00","opaque":{"formatvalidated":true}}}""",
            ["v2"] = """{"payload":{"number":9007199254740993000e-3,"at":"2026-09-13T22:00:00.123456789000Z"}}""",
        });
        var later = new ProducerModelDataSource("later", model);
        later.AddGroup("g");
        later.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"payload":{"number":1,"at":"2020-01-01T00:00:00Z"}}""",
            ["v3"] = """{"payload":{"number":2,"at":"2021-01-01T00:00:00Z"}}""",
        });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [first.Registration(), later.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));

        var payload = result.Metadata.GetProperty("payload");
        await Assert.That(payload.GetProperty("number").GetRawText()).IsEqualTo("9007199254740993.000");
        await Assert.That(payload.GetProperty("at").GetString()).IsEqualTo("2026-09-13T22:00:00.123456789Z");
        await Assert.That(payload.GetProperty("opaque").GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(result.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v1");
        await Assert.That(first.Reads.Any(r => r.Operation == FederationOperation.Collection && r.Target == "/gs/g/rs/item/versions")).IsTrue();
        await Assert.That(later.Reads.Select(r => r.Target)).IsEquivalentTo(["/gs", "/gs/g/rs"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments("""{"payload":{"number":9007199254740992,"at":"2026-09-13T22:00:00.123456789Z"}}""")]
    [Arguments("""{"payload":{"number":9007199254740993,"at":"2026-09-13T22:00:00.123456788Z"}}""")]
    [Arguments("""{"payload":{"at":"2026-09-13T22:00:00.123456789Z"}}""")]
    public async Task MatchedVersionDifferencesNeverUseAnotherOriginOrACachedPartialSuccess(string secondVersion)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(MatchingModel));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"payload":{"number":9007199254740993,"at":"2026-09-13T22:00:00.123456789Z"}}""",
            ["v2"] = secondVersion,
        });
        var later = new ProducerModelDataSource("later", model);
        later.AddGroup("g");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration(), later.Registration()]);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.That(async () =>
            {
                await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
            }).Throws<FederationException>();
            await Assert.That(error!.Diagnostic).IsEqualTo("matchversions_failure");
        }
        await Assert.That(later.Reads.All(r => r.Operation == FederationOperation.Collection)).IsTrue();
        await Assert.That(source.Entities["/gs/g/rs/item/versions/v2"]["payload"]!.ToJsonString())
            .IsEqualTo(JsonNode.Parse(secondVersion)!["payload"]!.ToJsonString());
    }

    [Test]
    [Arguments("blue")]
    [Arguments("green")]
    public async Task GroupConstraintFailuresReturnNoResultAndDoNotMutateOrFallBack(string color)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(ConstraintModel));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g", """{"expected":"red"}""");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = new JsonObject { ["color"] = color }.ToJsonString(),
        });
        var original = source.Entities["/gs/g/rs/item/versions/v1"].ToJsonString();
        var later = new ProducerModelDataSource("later", model);
        later.AddGroup("g", """{"expected":"red"}""");
        later.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = """{"color":"red"}""" });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration(), later.Registration()]);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.That(async () =>
            {
                await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item$details"));
            }).Throws<FederationException>();
            await Assert.That(error!.Diagnostic).IsEqualTo("constraint_failure");
        }
        await Assert.That(source.Entities["/gs/g/rs/item/versions/v1"].ToJsonString()).IsEqualTo(original);
        await Assert.That(later.Reads.Select(r => r.Target)).IsEquivalentTo(["/gs", "/gs/g/rs"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InstanceOnlyConstraintsApplyDefaultsAndRejectInvalidSelectedVersions(bool invalid)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{"color":"string"}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g", """{"constraints":{"rs.color":{"default":"red","enum":["red"]}}}""");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = invalid ? """{"color":"blue"}""" : "{}",
        });
        var before = source.Entities["/gs/g/rs/item/versions/v1"].ToJsonString();
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        if (invalid)
        {
            var error = await Assert.That(async () =>
            {
                await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
            }).Throws<FederationException>();
            await Assert.That(error!.Diagnostic).IsEqualTo("constraint_failure");
        }
        else
        {
            var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
            await Assert.That(result.Metadata.GetProperty("color").GetString()).IsEqualTo("red");
        }
        await Assert.That(source.Entities["/gs/g/rs/item/versions/v1"].ToJsonString()).IsEqualTo(before);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupContextAcceptsOmittedCollectionCountsWithoutReadingSiblingResources(bool producerOwned)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{"color":"string"}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model)
        {
            ProducerOwned = producerOwned,
            Representation = FederationRepresentation.DocumentView,
        };
        source.AddGroup("g", """{"constraints":{"rs.color":{"enum":["red"]}}}""");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"color":"red"}""",
        });
        source.Entities["/gs/g"].Remove("rscount");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));

        await Assert.That(result.Metadata.GetProperty("color").GetString()).IsEqualTo("red");
        await Assert.That(source.Reads.Any(read =>
            read.Operation == FederationOperation.Collection && read.Target == "/gs/g/rs")).IsFalse();
    }

    [Test]
    [Arguments(2, true)]
    [Arguments(1, false)]
    public async Task GroupCountEqualsUsesTheVisibleMergedCollection(int actual, bool accepted)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"rs.observed":{"equals":"rscount"}},
              "resources":{"rs":{"singular":"r","attributes":{"observed":"uinteger"}}}}}}
            """));
        var first = new ProducerModelDataSource("first", model);
        first.AddGroup("g");
        first.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = "{\"observed\":" + actual + "}",
        });
        var later = new ProducerModelDataSource("later", model);
        later.AddGroup("g");
        later.AddResource("g", "other", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"observed":2}""",
        });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [first.Registration(), later.Registration()]);

        if (!accepted)
        {
            var failure = await Assert.That(async () =>
                    await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details")))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a visible Group count mismatch.");
            await Assert.That(failure.Diagnostic).IsEqualTo("constraint_failure");
        }
        else
        {
            var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
            await Assert.That(result.Metadata.GetProperty("observed").GetInt32()).IsEqualTo(2);
        }
        await Assert.That(later.Reads.Any(read =>
            read.Operation == FederationOperation.Collection && read.Target == "/gs/g/rs")).IsTrue();
    }

    [Test]
    public async Task ProducerOwnedGroupCountDoesNotIncludeLaterSources()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"rs.observed":{"equals":"rscount"}},
              "resources":{"rs":{"singular":"r","attributes":{"observed":"uinteger"}}}}}}
            """));
        var first = new ProducerModelDataSource("first", model) { ProducerOwned = true };
        first.AddGroup("g");
        first.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"observed":1}""",
        });
        first.Entities["/gs/g"].Remove("rscount");
        var later = new ProducerModelDataSource("later", model);
        later.AddGroup("g");
        later.AddResource("g", "other", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"observed":1}""",
        });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [first.Registration(), later.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));

        await Assert.That(result.Metadata.GetProperty("observed").GetInt32()).IsEqualTo(1);
        await Assert.That(later.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task DeniedGroupCountRejectsDocumentsBeforeAcquiringBytes()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"rs.observed":{"equals":"rscount"}},
              "resources":{"rs":{"singular":"r","attributes":{"observed":"uinteger"}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"observed":1}""",
        });
        source.Denied.Add("/gs/g/rs");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var failure = await Assert.That(async () => await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected a denied Group collection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task GroupCountConstraintsDoNotReadUnrelatedResourceCollections()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"ss.observed":{"equals":"sscount"}},
              "resources":{
                "rs":{"singular":"r","attributes":{"color":"string"}},
                "ss":{"singular":"s","attributes":{"observed":"uinteger"}}
              }}}}
            """));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"color":"red"}""",
        });
        source.Denied.Add("/gs/g/ss");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));

        await Assert.That(result.Metadata.GetProperty("color").GetString()).IsEqualTo("red");
        await Assert.That(source.Reads.Any(read => read.Target == "/gs/g/ss")).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InlinedResourceTypesUseTheirOwnCountConstraintContexts(bool producerOwned)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{
                "rs.observed":{"equals":"sscount"},
                "ss.observed":{"equals":"rscount"}
              },"resources":{
                "rs":{"singular":"r","attributes":{"observed":"uinteger"}},
                "ss":{"singular":"s","attributes":{"observed":"uinteger"}}
              }}}}
            """));
        var source = new ProducerModelDataSource("selected", model) { ProducerOwned = producerOwned };
        source.AddGroup("g");
        source.AddResource("g", "first", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"observed":1}""",
        });
        source.AddResource("g", "second", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"observed":1}""",
        });
        source.AddResource("g", "other", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"observed":2}""",
        }, resourceType: "ss");
        source.Entities["/gs/g"].Remove("rscount");
        source.Entities["/gs/g"].Remove("sscount");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g"), new ProducerViewOptions { Inline = ["rs", "ss"] });

        await Assert.That(result.Metadata.GetProperty("rs").GetProperty("first").GetProperty("observed").GetInt32()).IsEqualTo(1);
        await Assert.That(result.Metadata.GetProperty("ss").GetProperty("other").GetProperty("observed").GetInt32()).IsEqualTo(2);
        await Assert.That(source.Reads.Any(read =>
            read.Operation == FederationOperation.Collection && read.Target == "/gs/g/rs")).IsTrue();
        await Assert.That(source.Reads.Any(read =>
            read.Operation == FederationOperation.Collection && read.Target == "/gs/g/ss")).IsTrue();
    }

    [Test]
    [Arguments("/", false)]
    [Arguments("/", true)]
    [Arguments("/gs", false)]
    [Arguments("/gs", true)]
    [Arguments("/gs/g", false)]
    [Arguments("/gs/g", true)]
    public async Task ProducerOwnedMetadataCanOmitOptionalCountsWithoutOpeningCollections(string path, bool documentView)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model)
        {
            ProducerOwned = true,
            Representation = FederationRepresentation.DocumentView,
            OmitRegistryCount = true,
        };
        source.AddGroup("g");
        source.Entities["/gs/g"].Remove("rscount");
        source.Denied.Add(path == "/" ? "/gs" : "/gs/g/rs");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse(path), new ProducerViewOptions { DocumentView = documentView });
        var metadata = path == "/gs" ? result.Metadata.GetProperty("g") : result.Metadata;

        await Assert.That(metadata.TryGetProperty(path == "/" ? "gscount" : "rscount", out _)).IsFalse();
        await Assert.That(source.Reads.Any(read =>
            read.Operation == FederationOperation.Collection && source.Denied.Contains(read.Target))).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IncompleteRequiredGroupCollectionRejectsDocumentsBeforeAcquiringBytes(bool producerOwned)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"rs.observed":{"equals":"rscount"}},
              "resources":{"rs":{"singular":"r","attributes":{"observed":"uinteger"}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model) { ProducerOwned = producerOwned, Complete = false };
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"observed":1}""",
        });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var failure = await Assert.That(async () => await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected an incomplete Group collection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task GroupCountConstraintSharesAnInclusiveWorkBudget(int delta)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"rs.observed":{"equals":"rscount"}},
              "resources":{"rs":{"singular":"r","attributes":{"observed":"uinteger"}}}}}}
            """));
        ProducerModelDataSource Source()
        {
            var source = new ProducerModelDataSource("selected", model);
            source.AddGroup("g");
            source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["v1"] = """{"observed":1}""",
            });
            source.Entities["/gs/g"].Remove("rscount");
            return source;
        }

        var baseline = new FederationReadBudget();
        var first = Source();
        await using (var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [first.Registration()], baseline))
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
        }
        var budget = new FederationReadBudget(new(maxWork: baseline.Work + delta));
        var second = Source();
        await using var limited = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [second.Registration()], budget);
        if (delta < 0)
        {
            var failure = await Assert.That(async () =>
                    await limited.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details")))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected the Group constraint work limit.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            return;
        }
        var result = await limited.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
        await Assert.That(result.Metadata.GetProperty("observed").GetInt32()).IsEqualTo(1);
        await Assert.That(budget.Work).IsEqualTo(baseline.Work);
    }

    [Test]
    [Arguments("/gs/g/rs/item/versions/v1$details")]
    [Arguments("/gs/g/rs/item")]
    [Arguments("/gs/g/rs/item/versions/v1")]
    public async Task InstanceOnlyConstraintChecksRespectDeniedGroupMetadata(string path)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{"color":"string"}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g", """{"constraints":{"rs.color":{"enum":["red"]}}}""");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = """{"color":"red"}""" });
        source.Denied.Add("/gs/g");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse(path));
        }).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments(false, "/gs/g/rs/item")]
    [Arguments(false, "/gs/g/rs/item/versions/v1")]
    [Arguments(true, "/gs/g/rs/item")]
    [Arguments(true, "/gs/g/rs/item/versions/v1")]
    public async Task InvalidInstanceConstraintsRejectDocumentsBeforeAcquiringBytes(bool producerOwned, string path)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{"color":"string"}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model) { ProducerOwned = producerOwned };
        source.AddGroup("g", """{"constraints":{"rs.color":{"enum":["red"]}}}""");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"color":"blue"}""",
        });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var error = await Assert.That(async () => await view.ReadAsync(RegistryPath.Parse(path)))
            .Throws<FederationException>();
        await Assert.That(error!.Diagnostic).IsEqualTo("constraint_failure");
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments("/gs/ref/rs/alias$details")]
    [Arguments("/gs/ref/rs/alias")]
    [Arguments("/gs/ref/rs/alias/versions/v1")]
    public async Task AliasTargetsMustSatisfyInstanceOnlyConstraintsInTheReferringGroup(string path)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{"color":"string"}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("target");
        source.AddGroup("ref", """{"constraints":{"rs.color":{"enum":["red"]}}}""");
        source.AddResource("target", "real", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = """{"color":"blue"}""" });
        source.AddAlias("ref", "alias", "/gs/target/rs/real");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse(path));
        }).Throws<FederationException>();
        await Assert.That(error!.Diagnostic).IsEqualTo("constraint_failure");
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments("/gs/g")]
    [Arguments("/gs/g/rs/item/versions")]
    public async Task PrivateMetadataNeededForModelChecksFailsClosed(string denied)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(ConstraintModel));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g", """{"expected":"red"}""");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = """{"color":"red"}""" });
        source.Denied.Add(denied);
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
        }).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(source.Reads.Any(r => r.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    [Arguments("/gs/ref/rs/alias$details")]
    [Arguments("/gs/ref/rs/alias/versions/v1$details")]
    [Arguments("/gs/ref/rs/alias/versions")]
    [Arguments("/gs/ref/rs/alias/versions/v1")]
    public async Task ResolvedAliasesMustSatisfyTheirConsumerVisibleReferringGroup(string path)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(ConstraintModel));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("target", """{"expected":"blue"}""");
        source.AddGroup("ref", """{"expected":"red"}""");
        source.AddResource("target", "real", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = """{"color":"blue"}""" });
        source.AddAlias("ref", "alias", "/gs/target/rs/real");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse(path));
        }).Throws<FederationException>();
        await Assert.That(error!.Diagnostic).IsEqualTo("constraint_failure");
    }

    [Test]
    public async Task IncompleteSelectedVersionSetsNeverDischargeMatchedVersionRules()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(MatchingModel));
        var source = new ProducerModelDataSource("selected", model) { Complete = false };
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = """{"payload":{"number":1}}""" });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
        }).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments("requests")]
    [Arguments("objects")]
    [Arguments("bytes")]
    [Arguments("work")]
    [Arguments("depth")]
    public async Task ModelPreparationCannotTurnAnExhaustedBudgetIntoSuccess(string dimension)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(MatchingModel));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"payload":{"number":1}}""",
            ["v2"] = """{"payload":{"number":1}}""",
        });
        var limits = new FederationReadLimits(
            maxRequests: dimension == "requests" ? 1 : 4096,
            maxObjects: dimension == "objects" ? 1 : 4096,
            maxTotalBytes: dimension == "bytes" ? 1 : 1_000_000,
            maxWork: dimension == "work" ? 1 : 1_000_000,
            maxDepth: dimension == "depth" ? 1 : 64);
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration()], new FederationReadBudget(limits));
        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
        }).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task ProducerOwnedCompleteCaptureChecksVersionsAndItsAuthorizedGroupWithoutRetraversingOtherSources()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(MatchingModel));
        var source = new ProducerModelDataSource("producer", model)
        {
            ProducerOwned = true,
            Representation = FederationRepresentation.DocumentView,
            CaptureVersions = true,
        };
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"payload":{"number":1}}""",
            ["v2"] = """{"payload":{"number":1.0}}""",
        });
        var later = new ProducerModelDataSource("later", model);
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration(), later.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item$details"));

        await Assert.That(result.Metadata.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(source.Reads.Count).IsEqualTo(2);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Entity && read.Target == "/gs/g")).IsEqualTo(1);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Entity && read.Target == "/gs/g/rs/item")).IsEqualTo(1);
        await Assert.That(later.Opens).IsEqualTo(0);
        await Assert.That(result.Dependencies.Any(d => d.Path.EscapedPath == "/gs/g")).IsTrue();
        await Assert.That(result.Dependencies.Any(d => d.Path.EscapedPath == "/gs/g/rs/item/versions/v2")).IsTrue();
    }

    [Test]
    public async Task AliasAdmissionChecksNondefaultVersionsInTheReferringGroup()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(ConstraintModel));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("target");
        source.AddGroup("ref", """{"expected":"red"}""");
        source.AddResource("target", "real", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"color":"red"}""",
            ["v2"] = """{"color":"blue"}""",
        });
        source.AddAlias("ref", "alias", "/gs/target/rs/real");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/ref/rs/alias$details"));
        }).Throws<FederationException>();
        await Assert.That(error!.Diagnostic).IsEqualTo("constraint_failure");
    }

    [Test]
    [Arguments("""{"color":"red"}""")]
    [Arguments("{}")]
    public async Task ResourceConstraintsUseTheConsumerVisibleGroupAndItsDefaultWithoutMutatingSources(string attributes)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(ConstraintModel));
        var first = new ProducerModelDataSource("first", model);
        first.AddGroup("g", """{"expected":"red"}""");
        var second = new ProducerModelDataSource("second", model);
        second.AddGroup("g", """{"expected":"blue"}""");
        second.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = attributes });
        var before = second.Entities["/gs/g/rs/item/versions/v1"].ToJsonString();
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [first.Registration(), second.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));

        await Assert.That(result.Metadata.GetProperty("color").GetString()).IsEqualTo("red");
        await Assert.That(result.Metadata.GetProperty("rid").GetString()).IsEqualTo("item");
        await Assert.That(second.Entities["/gs/g/rs/item/versions/v1"].ToJsonString()).IsEqualTo(before);
        await Assert.That(result.Dependencies.Any(d => d.Source == "first" && d.Path.EscapedPath == "/gs/g")).IsTrue();
        await Assert.That(second.Reads.Any(r => r.Target == "/gs/g")).IsFalse();
        await Assert.That(result.Origins.Select(o => o.Name)).IsEquivalentTo(["first", "second"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments("schemagroups", "schemagroup", "schemas", "schema")]
    [Arguments("assetgroups", "assetgroup", "assets", "asset")]
    public async Task ReadOnlyProducerAdmitsWriteValidationControlsAndPreservesTheDeclaredModel(
        string groups, string group, string resources, string resource)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(new JsonObject
        {
            ["groups"] = new JsonObject
            {
                [groups] = new JsonObject
                {
                    ["singular"] = group,
                    ["resources"] = new JsonObject
                    {
                        [resources] = new JsonObject
                        {
                            ["singular"] = resource,
                            ["validateformat"] = true,
                            ["validatecompatibility"] = true,
                        },
                    },
                },
            },
        }.ToJsonString()));
        var source = new ProducerModelTestSource(model);
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"),
            "view", [source.Registration()]);
        var result = await view.ReadAsync(RegistryPath.Parse("/"), new ProducerViewOptions { Inline = ["modelsource"] });

        await Assert.That(result.Metadata.GetProperty("registryid").GetString()).IsEqualTo("view");
        await Assert.That(result.Metadata.GetProperty(groups + "count").GetInt32()).IsEqualTo(0);
        var declared = result.Metadata.GetProperty("modelsource").GetProperty("groups").GetProperty(groups)
            .GetProperty("resources").GetProperty(resources);
        await Assert.That(declared.GetProperty("validateformat").GetBoolean()).IsTrue();
        await Assert.That(declared.GetProperty("validatecompatibility").GetBoolean()).IsTrue();
        await Assert.That(source.Reads.Count).IsEqualTo(1);
        await Assert.That(source.Reads[0]).IsEqualTo("Entity:/");
        await Assert.That(result.Origins[0].Name).IsEqualTo("origin");
    }

    [Test]
    [Arguments("OpenAPI/3.1", "openapi/3.1")]
    [Arguments("OpenAPI/3.1", "OpenAPI/3.1")]
    public async Task ApiVersionFormatsCaseOnlyDifferencesAreAcceptedInCompleteSet(
        string firstFormat, string secondFormat)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(ApiModel));
        model = GenuineApiModel();
        var source = new ApiProducerModelDataSource("selected", model);
        source.AddGroup();
        source.AddResource(firstFormat, secondFormat);
        var later = new ApiProducerModelDataSource("later", model);
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration(), later.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse(ApiItem + "$details"));

        await Assert.That(result.Metadata.GetProperty("format").GetString()).IsEqualTo(firstFormat);
        await Assert.That(result.Metadata.GetProperty("versionscount").GetInt32()).IsEqualTo(2);
        await Assert.That(result.SelectedXid).IsEqualTo(ApiItem);
        await Assert.That(source.Reads.Any(request =>
            request.Operation == FederationOperation.Collection && request.Target == ApiItem + "/versions")).IsTrue();
        await Assert.That(later.Reads.Single().Target).IsEqualTo("/gs");
    }

    [Test]
    [Arguments("OpenAPI/3.1", "OpenAPI/3.0")]
    [Arguments("OpenAPI/3.1", "AsyncAPI/3.1")]
    public async Task DistinctApiVersionFormatsAreRejectedInCompleteSet(string firstFormat, string secondFormat)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(ApiModel));
        model = GenuineApiModel();
        var source = new ApiProducerModelDataSource("selected", model);
        source.AddGroup();
        source.AddResource(firstFormat, secondFormat);
        var later = new ApiProducerModelDataSource("later", model);
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration(), later.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse(ApiItem + "$details"));
        }).Throws<FederationException>();

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Diagnostic).IsEqualTo("api_format_mismatch");
        await Assert.That(error.Message).IsEqualTo(
            "The selected API Resource's Versions do not use one case-insensitively equal format identifier.");
        await Assert.That(source.Reads.Any(request =>
            request.Operation == FederationOperation.Collection && request.Target == ApiItem + "/versions")).IsTrue();
        await Assert.That(later.Reads.Single().Target).IsEqualTo("/gs");
    }

    [Test]
    public async Task SingleApiVersionFormatIsAcceptedInCompleteSet()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(ApiModel));
        model = GenuineApiModel();
        var source = new ApiProducerModelDataSource("selected", model);
        source.AddGroup();
        source.AddResource("OpenAPI/3.1", singleton: true);
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse(ApiItem + "$details"));

        await Assert.That(result.Metadata.GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(result.Metadata.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(source.Reads.Any(request =>
            request.Operation == FederationOperation.Collection && request.Target == ApiItem + "/versions")).IsTrue();
    }

    private const string ApiItem = "/gs/g/apis/item";
    private const string ApiModel = """
        {"groups":{"gs":{"singular":"group","resources":{"apis":{"singular":"api","attributes":{
          "format":{"type":"string","required":true}
        }}}}}}
        """;

    private static RegistryModel GenuineApiModel() => RegistryModel.Compile(RegistryJson.Parse(
        ApiModel.Replace("\"singular\":\"group\"", "\"singular\":\"apigroup\"", StringComparison.Ordinal)));
}

internal sealed class ProducerModelTestSource(RegistryModel model) : IFederationReadSource
{
    internal List<string> Reads { get; } = [];
    public RegistryModel Model { get; } = model;
    public NativeRegistryContext Context { get; } = new("http", "https://origin.test/registry");
    public JsonElement Capabilities => RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement;

    internal FederationSourceRegistration Registration() => new("origin", FederationRepresentation.ApiView,
        (_, _) => ValueTask.FromResult(new FederationSourceLease(this, static () => ValueTask.CompletedTask)));

    public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.Add(request.Operation + ":" + request.Target);
        if (request.Operation != FederationOperation.Entity || request.Target != "/")
        {
            throw new InvalidOperationException("The captured producer root must not retraverse another source plane.");
        }
        var root = new JsonObject
        {
            ["registryid"] = "origin",
            ["specversion"] = "1.0-rc4",
            ["epoch"] = 4,
            ["self"] = "https://origin.test/registry",
            ["xid"] = "/",
            ["createdat"] = "2026-09-14T00:00:00Z",
            ["modifiedat"] = "2026-09-14T00:00:00Z",
        };
        foreach (var name in Model.Groups.Keys)
        {
            root[name + "count"] = 0;
            root[name + "url"] = "https://origin.test/registry/" + name;
        }
        return ValueTask.FromResult(FederationReadResult.FromMetadata("/", Context, RegistryJson.Parse(root.ToJsonString()).RootElement));
    }
}

internal sealed class ApiProducerModelDataSource(string name, RegistryModel model) : IFederationReadSource
{
    private const string ApiItem = "/gs/g/apis/item";
    private readonly Dictionary<string, JsonObject> entities = new(StringComparer.Ordinal);
    public RegistryModel Model { get; } = model;
    public NativeRegistryContext Context { get; } = new("http", "https://" + name + ".test/registry");
    public JsonElement Capabilities => RegistryJson.Parse("{}").RootElement;
    internal List<FederationReadRequest> Reads { get; } = [];
    internal int Opens { get; private set; }

    internal FederationSourceRegistration Registration() => new(name, FederationRepresentation.ApiView, (_, _) =>
    {
        Opens++;
        return ValueTask.FromResult(new FederationSourceLease(this, static () => ValueTask.CompletedTask));
    });

    internal void AddGroup()
    {
        var root = Common("/", "registryid", name);
        root["specversion"] = "1.0-rc4";
        root["gsurl"] = Context.Source + "/gs";
        root["gscount"] = 1;
        entities.Add("/", root);

        var path = "/gs/g";
        var group = Common(path, "groupid", "g");
        if (Model.Groups["gs"].Singular == "apigroup")
        {
            group["apigroupid"] = group["groupid"]!.DeepClone();
            group.Remove("groupid");
        }
        group["apisurl"] = Context.Source + path + "/apis";
        group["apiscount"] = 0;
        entities.Add(path, group);
    }

    internal void AddResource(string firstFormat, string? secondFormat = null, bool singleton = false)
    {
        var owner = ApiItem;
        var resource = new JsonObject
        {
            ["apiid"] = "item",
            ["xid"] = owner,
            ["self"] = Context.Source + owner + "$details",
            ["metaurl"] = Context.Source + owner + "/meta",
            ["versionsurl"] = Context.Source + owner + "/versions",
            ["versionscount"] = singleton ? 1 : 2,
        };
        entities.Add(owner, resource);
        var meta = Common(owner + "/meta", "apiid", "item");
        meta["readonly"] = false;
        meta["defaultversionsticky"] = false;
        meta["defaultversionid"] = "v1";
        meta["defaultversionurl"] = Context.Source + owner + "/versions/v1$details";
        entities.Add(owner + "/meta", meta);
        AddVersion("v1", firstFormat, isDefault: true);
        if (!singleton) { AddVersion("v2", secondFormat!, isDefault: false); }
        entities["/gs/g"]["apiscount"] = 1;
    }

    public ValueTask<FederationReadResult> ReadAsync(
        FederationReadRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.Add(request);
        if (request.Operation == FederationOperation.Collection)
        {
            var children = new JsonObject();
            var depth = request.Target.Count(character => character == '/') + 1;
            foreach (var pair in entities.Where(pair => pair.Key.StartsWith(request.Target + "/", StringComparison.Ordinal) &&
                pair.Key.Count(character => character == '/') == depth))
            {
                children[pair.Key[(pair.Key.LastIndexOf('/') + 1)..]] = pair.Value.DeepClone();
            }
            return ValueTask.FromResult(Metadata(request.Target, new JsonObject
            {
                ["complete"] = true,
                ["entities"] = children,
                ["xid"] = request.Target,
            }));
        }

        if (!entities.TryGetValue(request.Target, out var stored))
        {
            throw new FederationException(FederationErrorCode.NotFound, "No exact API fixture entity exists.");
        }
        var entity = stored.DeepClone().AsObject();
        if (request.Target == "/")
        {
            entity["registryid"] = name;
            entity["specversion"] = "1.0-rc4";
            entity["gsurl"] = Context.Source + "/gs";
            entity["gscount"] = 1;
        }
        else if (request.Target == ApiItem)
        {
            var selected = entities[ApiItem + "/versions/v1"];
            foreach (var property in selected)
            {
                if (property.Key is not ("self" or "xid")) { entity[property.Key] = property.Value?.DeepClone(); }
            }
        }
        return ValueTask.FromResult(Metadata(request.Target, new JsonObject { ["entity"] = entity }));
    }

    private void AddVersion(string id, string format, bool isDefault)
    {
        var path = ApiItem + "/versions/" + id;
        var version = Common(path, "apiid", "item");
        version["versionid"] = id;
        version["ancestorid"] = "v1";
        version["isdefault"] = isDefault;
        version["format"] = format;
        entities.Add(path, version);
    }

    private JsonObject Common(string path, string idName, string id) => new()
    {
        ["xid"] = path,
        [idName] = id,
        ["self"] = Context.Source + path,
        ["epoch"] = 1,
        ["createdat"] = "2026-09-14T00:00:00Z",
        ["modifiedat"] = "2026-09-14T00:00:00Z",
    };

    private FederationReadResult Metadata(string target, JsonObject value) =>
        FederationReadResult.FromMetadata(target, Context, RegistryJson.Parse(value.ToJsonString()).RootElement);
}
