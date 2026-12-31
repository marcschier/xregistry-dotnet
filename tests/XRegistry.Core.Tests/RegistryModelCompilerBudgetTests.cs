// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Core.Tests;

public class RegistryModelCompilerBudgetTests
{
    private static readonly int[] s_flatCounts = [256, 512, 1024];

    [Test]
    public async Task CompilationChargesCapturedValidationAndExpansionToTheSameCallback()
    {
        var source = RegistryJson.Parse("{}");
        long directWork = 0;
        var direct = RegistryModel.Compile(source, new() { ChargeWork = count => directWork += count });
        long capturedWork = 0;
        var captured = RegistryModel.CompileCaptured(source, source,
            new() { ChargeWork = count => capturedWork += count });

        await Assert.That(direct.Groups.Count).IsEqualTo(0);
        await Assert.That(captured.Groups.Count).IsEqualTo(0);
        await Assert.That(directWork).IsGreaterThan(0L);
        await Assert.That(capturedWork).IsGreaterThan(directWork);

        long charged = 0;
        void Charge(long count)
        {
            if (count > capturedWork - charged) { throw new InvalidOperationException("work limit"); }
            charged += count;
        }

        RegistryModel.CompileCaptured(source, source, new() { ChargeWork = Charge });
        await Assert.That(charged).IsEqualTo(capturedWork);
        charged = 1;
        var error = await Assert.That(() => RegistryModel.CompileCaptured(source, source, new() { ChargeWork = Charge }))
            .Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected the caller's work limit.");
        await Assert.That(error.Message).IsEqualTo("work limit");
        await Assert.That(charged).IsEqualTo(capturedWork);
    }

    [Test]
    public async Task ResourceImportReferenceWorkIsChargedBeforeParsingThePath()
    {
        var reference = "/" + string.Join("/", Enumerable.Repeat("rs", 1024));
        var source = RegistryJson.Parse($$$$"""{"groups":{"gs":{"singular":"g","ximportresources":["{{{{reference}}}}"]}}}""");

        var failure = await Assert.That(() => RegistryModel.Compile(source, new()
        {
            ChargeWork = count =>
            {
                if (count > 1024) { throw new InvalidOperationException("work limit"); }
            }
        })).Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected the caller's work limit.");
        await Assert.That(failure.Message).IsEqualTo("work limit");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IncludeReferenceWorkIsReservedBeforeResolution(bool captured)
    {
        const string reference = "https://example.test/child.json";
        const string child = """{"attributes":{"answer":"integer"}}""";
        var source = RegistryJson.Parse($$"""{"$include":"{{reference}}"}""");
        var resolved = RegistryJson.Parse(child);
        var referenceWork = 1L + 3L * reference.Length;
        var beforeReference = -1L;
        long baseline = 0;
        RegistryModelImportTests.Documents Resolver() => new(new(StringComparer.Ordinal) { [reference] = child });
        RegistryModel Compile(Action<long> charge, RegistryModelImportTests.Documents resolver) =>
            captured
                ? RegistryModel.CompileCaptured(source, resolved, new() { ChargeWork = charge })
                : RegistryModel.Compile(source, new() { ChargeWork = charge, Resolver = resolver });

        var baselineResolver = Resolver();
        var baselineModel = Compile(count =>
        {
            if (beforeReference < 0 && count == referenceWork) { beforeReference = baseline; }
            baseline += count;
        }, baselineResolver);
        await Assert.That(baselineModel.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(beforeReference).IsGreaterThanOrEqualTo(0L);
        await Assert.That(baselineResolver.Calls).IsEqualTo(captured ? 0 : 1);

        long charged = 0;
        var maximum = beforeReference + referenceWork - 1;
        void LimitedCharge(long count)
        {
            if (count > maximum - charged) { throw new InvalidOperationException("work limit"); }
            charged += count;
        }

        var limitedResolver = Resolver();
        await Assert.That(() => Compile(LimitedCharge, limitedResolver)).Throws<InvalidOperationException>();
        await Assert.That(charged).IsEqualTo(beforeReference);
        await Assert.That(limitedResolver.Calls).IsEqualTo(0);

        charged = 0;
        maximum = beforeReference + referenceWork;
        var exactReferenceResolver = Resolver();
        await Assert.That(() => Compile(LimitedCharge, exactReferenceResolver)).Throws<InvalidOperationException>();
        await Assert.That(charged).IsEqualTo(maximum);
        await Assert.That(exactReferenceResolver.Calls).IsEqualTo(captured ? 0 : 1);

        charged = 0;
        maximum = baseline;
        var exactResolver = Resolver();
        var exactModel = Compile(LimitedCharge, exactResolver);
        await Assert.That(exactModel.Attributes["answer"].Type).IsEqualTo(RegistryValueType.Integer);
        await Assert.That(charged).IsEqualTo(baseline);
        await Assert.That(exactResolver.Calls).IsEqualTo(captured ? 0 : 1);
    }

    [Test]
    public async Task CompilationChargesConstraintComparisonsActuallyMade()
    {
        static long Work(bool strict)
        {
            var source = RegistryJson.Parse("""
                {"groups":{"gs":{"singular":"g","constraints":{"rs.value":{"enum":["b"]}},
                  "resources":{"rs":{"singular":"r","attributes":{"value":{
                    "type":"string","enum":["a","b"],"strict":STRICT}}}}}}}
                """.Replace("STRICT", strict ? "true" : "false", StringComparison.Ordinal));
            long work = 0;
            var model = RegistryModel.Compile(source, new() { ChargeWork = count => work += count });
            if (model.Groups["gs"].Constraints["rs.value"].EnumValues[0].GetString() != "b")
            {
                throw new InvalidOperationException("Constraint compilation produced the wrong enumeration.");
            }
            return work;
        }

        var permissive = Work(false);
        var strict = Work(true);
        // Two membership comparisons and one reverse comparison proving the subset is proper.
        await Assert.That(strict - permissive).IsEqualTo(21L);
    }

    [Test]
    [Arguments("registry")]
    [Arguments("nested")]
    [Arguments("group")]
    [Arguments("resource")]
    public async Task ConditionalEnumerationsChargeIndexedValuesAndBranchLookups(string scope)
    {
        static RegistryJson Source(string scope, string branch, bool strict)
        {
            var attributes = """
                {"selector":{"type":"string","enum":["red","tan","sky"],"strict":STRICT,
                  "ifvalues":{"BRANCH":{"siblingattributes":{"selected":"string"}}}}}
                """.Replace("BRANCH", branch, StringComparison.Ordinal)
                .Replace("STRICT", strict ? "true" : "false", StringComparison.Ordinal);
            return RegistryJson.Parse(scope switch
            {
                "registry" => "{\"attributes\":" + attributes + "}",
                "nested" => "{\"attributes\":{\"container\":{\"type\":\"object\",\"attributes\":" + attributes + "}}}",
                "group" => "{\"groups\":{\"gs\":{\"singular\":\"g\",\"attributes\":" + attributes + "}}}",
                "resource" => "{\"groups\":{\"gs\":{\"singular\":\"g\",\"resources\":{\"rs\":{\"singular\":\"r\",\"attributes\":" + attributes + "}}}}}",
                _ => throw new ArgumentOutOfRangeException(nameof(scope))
            });
        }

        static RegistryAttributeDefinition Selector(RegistryModel model, string scope) => scope switch
        {
            "registry" => model.Attributes["selector"],
            "nested" => model.Attributes["container"].Attributes["selector"],
            "group" => model.Groups["gs"].Attributes["selector"],
            "resource" => model.Groups["gs"].Resources["rs"].Attributes["selector"],
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };

        foreach (var branch in new[] { "red", "sky" })
        {
            long strictWork = 0;
            long advisoryWork = 0;
            var strict = RegistryModel.Compile(Source(scope, branch, true),
                new() { ChargeWork = count => strictWork += count });
            var advisory = RegistryModel.Compile(Source(scope, branch, false),
                new() { ChargeWork = count => advisoryWork += count });
            await Assert.That(Selector(strict, scope).IfValues.ContainsKey(branch)).IsTrue();
            await Assert.That(Selector(advisory, scope).IfValues.ContainsKey(branch)).IsTrue();
            await Assert.That(strictWork - advisoryWork).IsEqualTo(22L);
        }
    }

    [Test]
    public async Task ConditionalEnumerationWorkGrowsWithValuesAndBranchesRatherThanTheirProduct()
    {
        const int count = 64;
        var values = new JsonArray();
        var branches = new JsonObject();
        for (var index = 0; index < count; index++)
        {
            var name = "v" + index.ToString("D3", CultureInfo.InvariantCulture);
            values.Add((JsonNode?)JsonValue.Create(name));
            branches[name] = new JsonObject { ["siblingattributes"] = new JsonObject { ["selected"] = "string" } };
        }
        var source = new JsonObject
        {
            ["attributes"] = new JsonObject
            {
                ["selector"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = values,
                    ["ifvalues"] = branches,
                    ["strict"] = true
                }
            }
        }.ToJsonString();
        long strictWork = 0;
        long advisoryWork = 0;

        var model = RegistryModel.Compile(RegistryJson.Parse(source), new() { ChargeWork = charge => strictWork += charge });
        var advisory = RegistryModel.Compile(RegistryJson.Parse(
            source.Replace("\"strict\":true", "\"strict\":false", StringComparison.Ordinal)),
            new() { ChargeWork = charge => advisoryWork += charge });

        await Assert.That(model.Attributes["selector"].IfValues.Count).IsEqualTo(count);
        await Assert.That(advisory.Attributes["selector"].IfValues.Count).IsEqualTo(count);
        await Assert.That(strictWork - advisoryWork).IsEqualTo(count * 12L);
    }

    [Test]
    public async Task DefaultEnumerationCompilationChargesEveryComparisonActuallyMade()
    {
        static long Work(string value)
        {
            var source = RegistryJson.Parse("""
                {"attributes":{"value":{"type":"string","required":true,"enum":["red","tan","sky"],"default":"VALUE"}}}
                """.Replace("VALUE", value, StringComparison.Ordinal));
            long work = 0;
            var model = RegistryModel.Compile(source, new() { ChargeWork = count => work += count });
            if (model.Attributes["value"].DefaultValue.GetString() != value)
            {
                throw new InvalidOperationException("The selected default changed.");
            }
            return work;
        }

        await Assert.That(Work("sky")).IsEqualTo(Work("red") + 22L);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ConditionalCompilationUsesAnInclusiveSharedWorkBudget(int delta)
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"selector":{"type":"string","enum":["red","tan","sky"],
              "ifvalues":{"sky":{"siblingattributes":{"selected":"string"}}}}}}
            """);
        long baseline = 0;
        RegistryModel.CompileCaptured(source, source, new() { ChargeWork = count => baseline += count });
        var maximum = baseline + delta;
        long charged = 0;
        void Charge(long count)
        {
            if (count > maximum - charged) { throw new InvalidOperationException("work limit"); }
            charged += count;
        }

        if (delta < 0)
        {
            var error = await Assert.That(() => RegistryModel.CompileCaptured(source, source, new() { ChargeWork = Charge }))
                .Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected the caller's work limit.");
            await Assert.That(error.Message).IsEqualTo("work limit");
        }
        else
        {
            var model = RegistryModel.CompileCaptured(source, source, new() { ChargeWork = Charge });
            await Assert.That(model.Attributes["selector"].IfValues.ContainsKey("sky")).IsTrue();
            await Assert.That(charged).IsEqualTo(baseline);
        }
    }

    [Test]
    [Arguments("string", """["red","tan"]""", "ReD", true)]
    [Arguments("string", """["red","tan"]""", "blue", false)]
    [Arguments("integer", "[1,2]", "2", true)]
    [Arguments("integer", "[1,2]", "3", false)]
    public async Task IndexedConditionalEnumerationPreservesKeyMatchingAndDiagnostics(
        string type, string enumeration, string branch, bool accepted)
    {
        var source = RegistryJson.Parse(
            "{\"attributes\":{\"selector\":{\"type\":\"" + type + "\",\"enum\":" + enumeration +
            ",\"ifvalues\":{\"" + branch + "\":{\"siblingattributes\":{\"selected\":\"string\"}}}}}}");
        if (!accepted)
        {
            var diagnostic = TestErrors.Capture(() => RegistryModel.Compile(source));
            await Assert.That(diagnostic.Code).IsEqualTo("model_error");
            await Assert.That(diagnostic.Path).IsEqualTo("/attributes/selector/ifvalues/" + branch);
            return;
        }

        var model = RegistryModel.Compile(source);
        await Assert.That(model.Attributes["selector"].IfValues.ContainsKey(branch)).IsTrue();
        await Assert.That(model.Attributes["selector"].IfValues[branch].ContainsKey("selected")).IsTrue();
    }

    [Test]
    public async Task NarrowedSystemEnumerationChargesBaselineComparisonsAndRejectsWidening()
    {
        static RegistryJson Source(string value) => RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r",
              "metaattributes":{"compatibility":{"enum":["VALUE"]}}}}}}}
            """.Replace("VALUE", value, StringComparison.Ordinal));
        var charges = new List<long>();
        var model = RegistryModel.Compile(Source("forward"), new() { ChargeWork = charges.Add });

        await Assert.That(model.Groups["gs"].Resources["rs"].MetaAttributes["compatibility"]
            .EnumValues[0].GetString()).IsEqualTo("forward");
        var expectedComparisons = new long[] { 10, 20, 31, 19 };
        await Assert.That(Enumerable.Range(0, charges.Count - expectedComparisons.Length + 1)
            .Any(index => charges.Skip(index).Take(expectedComparisons.Length).SequenceEqual(expectedComparisons))).IsTrue();

        var diagnostic = TestErrors.Capture(() => RegistryModel.Compile(Source("unknown")));
        await Assert.That(diagnostic.Code).IsEqualTo("model_error");
        await Assert.That(diagnostic.Path).IsEqualTo("/groups/gs/resources/rs/metaattributes/compatibility/enum");
    }

    [Test]
    public async Task CapturedCompilationStopsDuringConditionalEnumerationIndexing()
    {
        var source = RegistryJson.Parse("""
            {"attributes":{"selector":{"type":"string","enum":["red","tan","sky"],
              "ifvalues":{"sky":{"siblingattributes":{"selected":"string"}}}}}}
            """);
        using var cancellation = new CancellationTokenSource();
        var indexingCalls = 0;

        await Assert.That(() => RegistryModel.CompileCaptured(source, source,
            new()
            {
                ChargeWork = count =>
                {
                    if (count > 1)
                    {
                        if (++indexingCalls == 4) { cancellation.Cancel(); }
                    }
                }
            }, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(indexingCalls).IsEqualTo(4);
        await Assert.That(source.RootElement.GetProperty("attributes").GetProperty("selector")
            .GetProperty("ifvalues").TryGetProperty("sky", out _)).IsTrue();
    }

    [Test]
    public async Task CapturedCompilationStopsBeforeExpansionWhenCancellationArrivesAfterValidation()
    {
        var source = RegistryJson.Parse("{}");
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var options = new RegistryModelCompilationOptions
        {
            ChargeWork = _ =>
            {
                if (++calls == 5) { cancellation.Cancel(); }
            }
        };

        await Assert.That(() => RegistryModel.CompileCaptured(source, source, options, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(calls).IsEqualTo(5);
    }

    [Test]
    public async Task CapturedCompilationStopsDuringExpansionWhenCallbackCancels()
    {
        var source = RegistryJson.Parse("""{"attributes":{"first":"string","second":"integer"}}""");
        var directCalls = 0;
        RegistryModel.Compile(source, new() { ChargeWork = _ => directCalls++ });
        var capturedCalls = 0;
        RegistryModel.CompileCaptured(source, source, new() { ChargeWork = _ => capturedCalls++ });
        var firstExpansionCall = capturedCalls - directCalls + 1;
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var options = new RegistryModelCompilationOptions
        {
            ChargeWork = _ =>
            {
                if (++calls == firstExpansionCall) { cancellation.Cancel(); }
            }
        };

        await Assert.That(() => RegistryModel.CompileCaptured(source, source, options, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(calls).IsEqualTo(firstExpansionCall);
    }

    [Test]
    public async Task FlatAttributeCompilationHasLinearAllocationGrowth()
    {
        var profiles = s_flatCounts.Select(MeasureFlat).ToArray();
        Export("flat", profiles);

        await Assert.That(profiles[0].AllocatedBytes).IsGreaterThan(0);
        await Assert.That(profiles[1].AllocatedBytes).IsLessThanOrEqualTo(profiles[0].AllocatedBytes * 3);
        await Assert.That(profiles[2].AllocatedBytes).IsLessThanOrEqualTo(profiles[0].AllocatedBytes * 6);
    }

    [Test]
    public async Task IncludeOutputQuotaStopsAmplifiedBufferAllocation()
    {
        var source = IncludedAttributes(16);
        var document = RegistryJson.Parse(new JsonObject
        {
            ["type"] = "string",
            ["description"] = new string('x', 4096)
        }.ToJsonString());
        var options = new RegistryModelCompilationOptions { Resolver = new DocumentResolver(document) };
        var low = MeasureFailure(source, options, 1024);
        var higher = MeasureFailure(source, options, 32 * 1024);
        Export("includes", [low, higher]);

        await Assert.That(low.Code).IsEqualTo("byte_limit");
        await Assert.That(higher.Code).IsEqualTo("byte_limit");
        await Assert.That(low.AllocatedBytes + 16 * 1024).IsLessThan(higher.AllocatedBytes);
    }

    [Test]
    public async Task EffectiveOutputQuotaStopsImportedBufferAllocation()
    {
        var source = ImportedResources(16);
        var low = MeasureFailure(source, new(), 1024);
        var higher = MeasureFailure(source, new(), 64 * 1024);
        Export("imports", [low, higher]);

        await Assert.That(low.Code).IsEqualTo("byte_limit");
        await Assert.That(higher.Code).IsEqualTo("byte_limit");
        await Assert.That(low.AllocatedBytes + 16 * 1024).IsLessThan(higher.AllocatedBytes);
    }

    [Test]
    public async Task EffectiveModelChargesRepeatedImportedDescriptionsBeforeWritingThem()
    {
        static (long Work, RegistryJson Output) Compile(int descriptionLength)
        {
            long work = 0;
            var model = RegistryModel.Compile(ImportedResources(4, descriptionLength),
                new() { ChargeWork = count => work += count });
            return (work, model.EffectiveModel);
        }

        var shortDescription = Compile(64);
        var longDescription = Compile(4096);

        await Assert.That(longDescription.Work - shortDescription.Work).IsGreaterThanOrEqualTo(4L * (4096 - 64));
        var unmetered = RegistryModel.Compile(ImportedResources(4, 4096)).EffectiveModel;
        await Assert.That(longDescription.Output.RootElement.GetRawText()).IsEqualTo(unmetered.RootElement.GetRawText());
        foreach (var group in longDescription.Output.RootElement.GetProperty("groups").EnumerateObject())
        {
            await Assert.That(group.Value.GetProperty("resources").GetProperty("rs")
                .GetProperty("description").GetString()).IsEqualTo(new string('x', 4096));
        }
    }

    [Test]
    public async Task CapturedCompilationStopsDuringEffectiveModelWriting()
    {
        var source = ImportedResources(4, 1024);
        using var cancellation = new CancellationTokenSource();
        var largeWrites = 0;

        await Assert.That(() => RegistryModel.CompileCaptured(source, source,
            new()
            {
                ChargeWork = count =>
                {
                    if (count > 1000)
                    {
                        largeWrites++;
                        cancellation.Cancel();
                    }
                }
            }, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(largeWrites).IsEqualTo(1);
        await Assert.That(source.RootElement.GetProperty("groups").GetProperty("g0")
            .GetProperty("resources").GetProperty("rs").GetProperty("description").GetString()!.Length).IsEqualTo(1024);
    }

    [Test]
    public async Task EffectiveModelStopsBeforeAnOutputExceedsTheCallerWorkBudget()
    {
        var source = ImportedResources(4, 1024);
        var largeWrites = 0;
        var error = await Assert.That(() => RegistryModel.Compile(source,
            new()
            {
                ChargeWork = count =>
                {
                    if (count > 1000)
                    {
                        largeWrites++;
                        throw new InvalidOperationException("work limit");
                    }
                }
            })).Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected the caller's work limit.");

        await Assert.That(error.Message).IsEqualTo("work limit");
        await Assert.That(largeWrites).IsEqualTo(1);
    }

    [Test]
    public async Task IncludeOutputQuotaDoesNotAllocateTheRejectedExpansion()
    {
        var document = RegistryJson.Parse(new JsonObject
        {
            ["type"] = "string",
            ["description"] = new string('x', 4096)
        }.ToJsonString());
        var options = new RegistryModelCompilationOptions { Resolver = new DocumentResolver(document) };
        var smaller = MeasureFailure(IncludedAttributes(16), options, 1024) with { Parameter = 16 };
        var larger = MeasureFailure(IncludedAttributes(32), options, 1024) with { Parameter = 32 };
        Export("rejected-includes", [smaller, larger]);

        await Assert.That(smaller.Code).IsEqualTo("byte_limit");
        await Assert.That(larger.Code).IsEqualTo("byte_limit");
        await Assert.That(larger.AllocatedBytes - smaller.AllocatedBytes).IsLessThan(48 * 1024);
    }

    [Test]
    public async Task EffectiveOutputQuotaDoesNotAllocateRepeatedDescriptions()
    {
        var smaller = MeasureFailure(ImportedResources(16, 1024), new(), 1024) with { Parameter = 1024 };
        var larger = MeasureFailure(ImportedResources(16, 4096), new(), 1024) with { Parameter = 4096 };
        Export("rejected-imports", [smaller, larger]);

        await Assert.That(smaller.Code).IsEqualTo("byte_limit");
        await Assert.That(larger.Code).IsEqualTo("byte_limit");
        await Assert.That(larger.AllocatedBytes - smaller.AllocatedBytes).IsLessThan(48 * 1024);
    }

    [Test]
    // The allocation comparison includes shared JSON-parser pools.
    [NotInParallel]
    public async Task AcceptedOutputStorageDoesNotReservePastItsByteLimit()
    {
        var document = RegistryJson.Parse(new JsonObject
        {
            ["type"] = "string",
            ["description"] = new string('x', 4096)
        }.ToJsonString());
        var source = IncludedAttributes(16);
        var options = new RegistryModelCompilationOptions { Resolver = new DocumentResolver(document) };
        var expected = RegistryModel.Compile(source, options).EffectiveModel.RootElement.GetRawText();
        var exactBytes = Encoding.UTF8.GetByteCount(expected);
        var tight = MeasureOutput(source, options with { JsonLimits = options.JsonLimits with { MaxBytes = exactBytes } });
        var generous = MeasureOutput(source, options with { JsonLimits = options.JsonLimits with { MaxBytes = exactBytes * 4 } });

        await Assert.That(tight.Output.RootElement.GetRawText()).IsEqualTo(expected);
        await Assert.That(generous.Output.RootElement.GetRawText()).IsEqualTo(expected);
        await Assert.That(tight.AllocatedBytes + 4096).IsLessThan(generous.AllocatedBytes);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpandedOutputByteLimitIsInclusive(bool escapeHeavy)
    {
        var schema = "https://models.example.test/" +
            (escapeHeavy ? "a<\"\\\u2603\U0001f600" : "") + new string('x', 4096);
        var document = RegistryJson.Parse(new JsonObject
        {
            ["$schema"] = schema,
            ["attributes"] = new JsonObject()
        }.ToJsonString());
        var exactBytes = Encoding.UTF8.GetByteCount(document.RootElement.GetRawText());
        var source = RegistryJson.Parse("""{"$include":"https://models.example.test/root"}""");
        var options = new RegistryModelCompilationOptions
        {
            Resolver = new DocumentResolver(document),
            JsonLimits = new() { MaxBytes = exactBytes }
        };
        var model = RegistryModel.Compile(source, options);

        await Assert.That(model.Groups.Count).IsEqualTo(0);
        await Assert.That(model.Source.RootElement.GetProperty("$include").GetString()).IsEqualTo("https://models.example.test/root");
        var error = TestErrors.Capture(() => RegistryModel.Compile(source,
            options with { JsonLimits = options.JsonLimits with { MaxBytes = exactBytes - 1 } }));
        await Assert.That(error.Code).IsEqualTo("byte_limit");
        await Assert.That(error.Path).IsEqualTo("");

        var extraByte = RegistryJson.Parse(new JsonObject
        {
            ["$schema"] = schema + "x",
            ["attributes"] = new JsonObject()
        }.ToJsonString());
        var overflow = TestErrors.Capture(() => RegistryModel.Compile(source,
            options with { Resolver = new DocumentResolver(extraByte) }));
        await Assert.That(Encoding.UTF8.GetByteCount(extraByte.RootElement.GetRawText())).IsEqualTo(exactBytes + 1);
        await Assert.That(overflow.Code).IsEqualTo("byte_limit");
        await Assert.That(overflow.Path).IsEqualTo("");
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(4096)]
    public async Task EffectiveOutputByteLimitIsInclusive(int padding)
    {
        var description = "a<\"\\\u2603\U0001f600" + new string('z', padding);
        var source = RegistryJson.Parse(new JsonObject
        {
            ["description"] = description,
            ["attributes"] = new JsonObject
            {
                ["count"] = new JsonObject { ["type"] = "integer", ["required"] = true, ["default"] = 7 }
            }
        }.ToJsonString());
        var expected = RegistryModel.Compile(source).EffectiveModel.RootElement.GetRawText();
        var exactBytes = Encoding.UTF8.GetByteCount(expected);
        var options = new RegistryModelCompilationOptions { JsonLimits = new() { MaxBytes = exactBytes } };

        await Assert.That(RegistryModel.Compile(source, options).EffectiveModel.RootElement.GetRawText()).IsEqualTo(expected);
        var error = TestErrors.Capture(() => RegistryModel.Compile(source,
            options with { JsonLimits = options.JsonLimits with { MaxBytes = exactBytes - 1 } }));
        await Assert.That(error.Code).IsEqualTo("byte_limit");
        await Assert.That(error.Path).IsEqualTo("");

        var extraByte = JsonNode.Parse(source.RootElement.GetRawText())!.AsObject();
        extraByte["description"] = description + "x";
        var overflowSource = RegistryJson.Parse(extraByte.ToJsonString());
        var overflowBytes = Encoding.UTF8.GetByteCount(RegistryModel.Compile(overflowSource).EffectiveModel.RootElement.GetRawText());
        var overflow = TestErrors.Capture(() => RegistryModel.Compile(overflowSource, options));
        await Assert.That(overflowBytes).IsEqualTo(exactBytes + 1);
        await Assert.That(overflow.Code).IsEqualTo("byte_limit");
        await Assert.That(overflow.Path).IsEqualTo("");
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task ExhaustedOutputBudgetsNeverReturnAPartialModel(int maxBytes)
    {
        RegistryModel? result = null;
        var error = TestErrors.Capture(() => result = RegistryModel.Compile(RegistryJson.Parse("{}"),
            new() { JsonLimits = new() { MaxBytes = maxBytes } }));

        await Assert.That(result).IsNull();
        await Assert.That(error.Code).IsEqualTo("byte_limit");
        await Assert.That(error.Path).IsEqualTo("");
    }

    [Test]
    public async Task BoundedOutputKeepsExactOwningJsonAcrossLaterCalls()
    {
        RegistryJson included;
        using (var document = JsonDocument.Parse("""
            {"description":"escaped <text> \u2603 \ud83d\ude00 \"quoted\" \\",
             "attributes":{"count":{"type":"integer","required":true,
                "default":900719925474099312345678901234567890,
                "enum":[900719925474099312345678901234567890]}}}
            """))
        {
            included = RegistryJson.FromElement(document.RootElement);
        }

        var bytes = Encoding.UTF8.GetBytes("""{"$include":"https://models.example.test/root"}""");
        var model = RegistryModel.Compile(RegistryJson.Parse(bytes), new() { Resolver = new DocumentResolver(included) });
        var effective = model.EffectiveModel;
        var expected = effective.RootElement.GetRawText();
        Array.Fill(bytes, (byte)' ');
        var rejected = TestErrors.Capture(() => RegistryModel.Compile(ImportedResources(4),
            new() { JsonLimits = new() { MaxBytes = 1024 } }));
        var later = RegistryModel.Compile(ImportedResources(4));

        await Assert.That(rejected.Code).IsEqualTo("byte_limit");
        await Assert.That(later.Groups.Count).IsEqualTo(4);
        await Assert.That(model.Source.RootElement.GetProperty("$include").GetString()).IsEqualTo("https://models.example.test/root");
        await Assert.That(ReferenceEquals(effective, model.EffectiveModel)).IsTrue();
        await Assert.That(effective.RootElement.GetRawText()).IsEqualTo(expected);
        await Assert.That(effective.RootElement.GetProperty("description").GetString())
            .IsEqualTo("escaped <text> \u2603 \U0001f600 \"quoted\" \\");
        await Assert.That(effective.RootElement.GetProperty("attributes").GetProperty("count")
            .GetProperty("default").GetRawText()).IsEqualTo("900719925474099312345678901234567890");
        await Assert.That(effective.RootElement.GetProperty("attributes").GetProperty("count")
            .GetProperty("enum")[0].GetRawText()).IsEqualTo("900719925474099312345678901234567890");
    }

    [Test]
    public async Task IndependentCompilationBudgetsDoNotLeakAcrossCalls()
    {
        var description = new string('x', 4096);
        var document = RegistryJson.Parse(new JsonObject { ["description"] = description }.ToJsonString());
        var source = RegistryJson.Parse("""{"$include":"https://models.example.test/root"}""");
        var options = new RegistryModelCompilationOptions { Resolver = new DocumentResolver(document) };
        var exactBytes = Encoding.UTF8.GetByteCount(RegistryModel.Compile(source, options).EffectiveModel.RootElement.GetRawText());
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(() =>
        {
            var limited = options with { JsonLimits = options.JsonLimits with { MaxBytes = exactBytes - index % 2 } };
            if (index % 2 == 0)
            {
                var model = RegistryModel.Compile(source, limited);
                return (Code: "", Path: "", Description: model.Annotations.Description);
            }

            var error = TestErrors.Capture(() => RegistryModel.Compile(source, limited));
            return (error.Code, error.Path, Description: (string?)null);
        })));

        for (var index = 0; index < results.Length; index++)
        {
            await Assert.That(results[index].Code).IsEqualTo(index % 2 == 0 ? "" : "byte_limit");
            await Assert.That(results[index].Path).IsEqualTo("");
            await Assert.That(results[index].Description).IsEqualTo(index % 2 == 0 ? description : null);
        }
    }

    [Test]
    public async Task ReentrantCompilationKeepsOuterByteBudget()
    {
        var document = RegistryJson.Parse(new JsonObject { ["description"] = new string('x', 4096) }.ToJsonString());
        var source = RegistryJson.Parse("""{"$include":"https://models.example.test/root"}""");
        var resolver = new ReentrantResolver(document);
        var error = TestErrors.Capture(() => RegistryModel.Compile(source,
            new() { Resolver = resolver, JsonLimits = new() { MaxBytes = 1024 } }));
        var model = RegistryModel.Compile(source, new() { Resolver = resolver });

        await Assert.That(error.Code).IsEqualTo("byte_limit");
        await Assert.That(error.Path).IsEqualTo("");
        await Assert.That(model.Annotations.Description).IsEqualTo(new string('x', 4096));
        await Assert.That(resolver.Calls).IsEqualTo(2);
        await Assert.That(resolver.InnerModel!.Annotations.Description).IsEqualTo("inner");
    }

    private static Profile MeasureFlat(int count)
    {
        var attributes = new JsonObject();
        for (var index = 0; index < count; index++)
        {
            attributes["a" + index.ToString("D4", CultureInfo.InvariantCulture)] = new JsonObject { ["type"] = "string" };
        }

        var source = RegistryJson.Parse(new JsonObject { ["attributes"] = attributes }.ToJsonString());
        _ = RegistryModel.Compile(source);
        var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        var model = RegistryModel.Compile(source);
        var ticks = Stopwatch.GetTimestamp() - started;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - bytesBefore;
        if (model.Attributes["a" + (count - 1).ToString("D4", CultureInfo.InvariantCulture)].Type != RegistryValueType.String)
        {
            throw new InvalidOperationException("The measured compilation did not produce the expected last attribute.");
        }

        GC.KeepAlive(model);
        return new(count, allocated, ticks, "compiled");
    }

    private static Profile MeasureFailure(RegistryJson source, RegistryModelCompilationOptions options, int limit)
    {
        var limited = options with { JsonLimits = options.JsonLimits with { MaxBytes = limit } };
        _ = TestErrors.Capture(() => RegistryModel.Compile(source, limited));
        var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        var error = TestErrors.Capture(() => RegistryModel.Compile(source, limited));
        var ticks = Stopwatch.GetTimestamp() - started;
        return new(limit, GC.GetAllocatedBytesForCurrentThread() - bytesBefore, ticks, error.Code);
    }

    private static (long AllocatedBytes, RegistryJson Output) MeasureOutput(
        RegistryJson source, RegistryModelCompilationOptions options)
    {
        _ = RegistryModel.Compile(source, options);
        var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        var model = RegistryModel.Compile(source, options);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - bytesBefore;
        return (allocated, model.EffectiveModel);
    }

    private static RegistryJson IncludedAttributes(int count)
    {
        var attributes = new JsonObject();
        for (var index = 0; index < count; index++)
        {
            attributes["a" + index.ToString(CultureInfo.InvariantCulture)] =
                new JsonObject { ["$include"] = "https://models.example.test/definition" };
        }

        return RegistryJson.Parse(new JsonObject { ["attributes"] = attributes }.ToJsonString());
    }

    private static RegistryJson ImportedResources(int count, int descriptionLength = 4096)
    {
        var groups = new JsonObject();
        for (var index = 0; index < count; index++)
        {
            var group = new JsonObject { ["singular"] = "item" + index.ToString(CultureInfo.InvariantCulture) };
            if (index == 0)
            {
                group["resources"] = new JsonObject
                {
                    ["rs"] = new JsonObject
                    {
                        ["singular"] = "r",
                        ["hasdocument"] = false,
                        ["description"] = new string('x', descriptionLength)
                    }
                };
            }
            else
            {
                group["ximportresources"] = new JsonArray("/g0/rs");
            }

            groups["g" + index.ToString(CultureInfo.InvariantCulture)] = group;
        }

        return RegistryJson.Parse(new JsonObject { ["groups"] = groups }.ToJsonString());
    }

    private static void Export(string scenario, IReadOnlyList<Profile> profiles)
    {
        var lines = new List<string> { "parameter,allocated_bytes,elapsed_ticks,stopwatch_frequency,result" };
        foreach (var profile in profiles)
        {
            var row = FormattableString.Invariant(
                $"{profile.Parameter},{profile.AllocatedBytes},{profile.ElapsedTicks},{Stopwatch.Frequency},{profile.Code}");
            lines.Add(row);
            Console.WriteLine("MODEL-COMPILER-PROFILE," + scenario + "," + row);
        }

        var directory = Environment.GetEnvironmentVariable("XREGISTRY_COMPILER_PROFILE_DIRECTORY");
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            File.WriteAllLines(Path.Combine(directory, scenario + ".csv"), lines, Encoding.UTF8);
        }
    }

    private sealed record Profile(int Parameter, long AllocatedBytes, long ElapsedTicks, string Code);

    private sealed class DocumentResolver(RegistryJson document) : IRegistryModelResolver
    {
        public RegistryJson Resolve(Uri documentUri) => document;
    }

    private sealed class ReentrantResolver(RegistryJson document) : IRegistryModelResolver
    {
        internal int Calls { get; private set; }
        internal RegistryModel? InnerModel { get; private set; }

        public RegistryJson Resolve(Uri documentUri)
        {
            Calls++;
            InnerModel = RegistryModel.Compile(RegistryJson.Parse("""{"description":"inner"}"""));
            return document;
        }
    }
}
