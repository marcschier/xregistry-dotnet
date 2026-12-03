// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Core.Tests;

public class RegistryMetadataTests
{
    [Test]
    public async Task MatchingJsonElementsDistinguishMissingTimestampsFromPresentValues()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
            """));
        var resource = model.Groups["gs"].Resources["rs"];
        using var present = JsonDocument.Parse("\"2026-04-30T00:00:00Z\"");
        using var explicitNull = JsonDocument.Parse("null");

        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["observed"],
            RegistryValueType.Timestamp, default(JsonElement), default(JsonElement))).IsTrue();
        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["observed"],
            RegistryValueType.Timestamp, explicitNull.RootElement, default(JsonElement))).IsTrue();
        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["observed"],
            RegistryValueType.Timestamp, default(JsonElement), explicitNull.RootElement)).IsTrue();
        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["observed"],
            RegistryValueType.Timestamp, explicitNull.RootElement, explicitNull.RootElement)).IsTrue();
        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["observed"],
            RegistryValueType.Timestamp, default(JsonElement), present.RootElement)).IsFalse();
        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["observed"],
            RegistryValueType.Timestamp, present.RootElement, default(JsonElement))).IsFalse();
        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["observed"],
            RegistryValueType.Timestamp, explicitNull.RootElement, present.RootElement)).IsFalse();
        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["observed"],
            RegistryValueType.Timestamp, present.RootElement, explicitNull.RootElement)).IsFalse();
    }

    [Test]
    [Arguments("integer", "184467440737095516160000", "184467440737095516160000")]
    [Arguments("uinteger", "0", "0")]
    [Arguments("decimal", "1.2345678901234567890123456789", "1.2345678901234567890123456789")]
    [Arguments("boolean", "true", "true")]
    [Arguments("string", "\"\"", "\"\"")]
    [Arguments("timestamp", "\"2026-09-11T14:00:00.123456789+02:00\"", "\"2026-09-11T12:00:00.123456789Z\"")]
    public async Task ScalarValuesPreserveTypePrecisionAndNormalizeTimestamps(string type, string value, string expected)
    {
        var definitions = Shape("{\"value\":{\"type\":\"" + type + "\"}}");
        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse("{\"value\":" + value + "}"), definitions);
        await Assert.That(result.Metadata.RootElement.GetProperty("value").GetRawText()).IsEqualTo(expected);
        await Assert.That(result.Obligations.Count).IsEqualTo(0);
    }

    [Test]
    public async Task EmptyStringIsPresentAndDistinctFromAnAbsentAttribute()
    {
        var definitions = Shape("""{"value":"string"}""");
        var absent = RegistryMetadataValidator.Validate(RegistryJson.Parse("{}"), definitions);
        var present = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"value":""}"""), definitions);
        var hasValue = present.Metadata.RootElement.TryGetProperty("value", out var value);

        await Assert.That(absent.Metadata.RootElement.TryGetProperty("value", out _)).IsFalse();
        await Assert.That(hasValue).IsTrue();
        await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.String);
        await Assert.That(value.GetString()).IsEqualTo("");
    }

    [Test]
    [Arguments("\"text\"")]
    [Arguments("false")]
    [Arguments("-1")]
    [Arguments("1.25")]
    [Arguments("[1,2]")]
    [Arguments("{\"key\":\"value\"}")]
    public async Task AnyAttributesPreserveConcreteRuntimeJsonKinds(string value)
    {
        var definitions = Shape("""{"value":"any"}""");
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("{\"value\":" + value + "}"), definitions);

        await Assert.That(result.Metadata.RootElement.GetProperty("value").GetRawText()).IsEqualTo(value);
    }

    [Test]
    public async Task AnyScopedContentRequiresOnlyValidJsonSyntax()
    {
        var definitions = Shape("""{"value":"any","values":{"type":"map","item":{"type":"any"}}}""");
        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse(
            """{"value":{"Bad-key":null,"deep":{"Upper.Key":[true,null]}},"values":{"entry":{"Bad-key":null}}}"""),
            definitions);
        var metadata = result.Metadata.RootElement;

        await Assert.That(metadata.GetProperty("value").GetProperty("Bad-key").ValueKind)
            .IsEqualTo(JsonValueKind.Null);
        await Assert.That(metadata.GetProperty("value").GetProperty("deep").GetProperty("Upper.Key")[0].GetBoolean())
            .IsTrue();
        await Assert.That(metadata.GetProperty("value").GetProperty("deep").GetProperty("Upper.Key")[1].ValueKind)
            .IsEqualTo(JsonValueKind.Null);
        await Assert.That(metadata.GetProperty("values").GetProperty("entry").GetProperty("Bad-key").ValueKind)
            .IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task AnyScopedContentHonorsTheConfiguredJsonDepth()
    {
        const int depth = 71;
        var limits = new RegistryJsonLimits { MaxDepth = depth };
        var value = new string('[', depth - 1) + "1.2300e+4" + new string(']', depth - 1);
        var metadata = RegistryJson.Parse("{\"value\":" + value + "}", limits);
        var definitions = Shape("""{"value":"any"}""");

        var result = RegistryMetadataValidator.Validate(metadata, definitions, new() { Limits = limits });
        await Assert.That(result.Metadata.RootElement.GetProperty("value").GetRawText()).IsEqualTo(value);
        var error = TestErrors.Capture(() => RegistryMetadataValidator.Validate(metadata, definitions,
            new() { Limits = limits with { MaxDepth = depth - 1 } }));
        await Assert.That(error.Code).IsEqualTo("depth_limit");
    }

    [Test]
    public async Task AnyPayloadLengthContributesToCumulativeValidationWork()
    {
        var definitions = Shape("""{"value":"any"}""");
        long Work(string value)
        {
            long work = 0;
            var metadata = RegistryJson.Parse("{\"value\":{\"payload\":\"" + value + "\"}}");
            var result = RegistryMetadataValidator.Validate(metadata, definitions, new() { ChargeWork = count => work += count });
            if (result.Metadata.RootElement.GetProperty("value").GetProperty("payload").GetString() != value)
            {
                throw new InvalidOperationException("The validated value changed.");
            }
            return work;
        }

        var shortValue = Work("a");
        var longValue = Work(new string('a', 1024));

        await Assert.That(longValue - shortValue).IsEqualTo(1023L);
    }

    [Test]
    [Arguments("large")]
    [Arguments("\u00e9\U0001f600")]
    public async Task ValidationChargesTheCompleteInputBeforeInspectingMembers(string payload)
    {
        var definitions = Shape("""{"value":"any"}""");
        var json = $$$"""{"unknown":{"payload":"{{{payload}}}"}}""";
        var metadata = RegistryJson.Parse(" " + json + "\n");
        long firstCharge = 0;
        var error = await Assert.That(() => RegistryMetadataValidator.Validate(metadata, definitions, new()
        {
            ChargeWork = count =>
            {
                firstCharge = count;
                throw new InvalidOperationException("work limit");
            }
        })).Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected the caller's work limit.");

        await Assert.That(error.Message).IsEqualTo("work limit");
        await Assert.That(firstCharge).IsEqualTo((long)System.Text.Encoding.UTF8.GetByteCount(json));
        await Assert.That(metadata.RootElement.GetRawText()).IsEqualTo(json);
    }

    [Test]
    public async Task RetainedPatchContextLengthContributesToCumulativeValidationWork()
    {
        var definitions = Shape("""{"value":"string"}""");
        long Work(string value)
        {
            long work = 0;
            var retained = RegistryJson.Parse("{\"value\":\"" + value + "\"}");
            var result = RegistryMetadataValidator.Validate(RegistryJson.Parse("{}"), definitions, new()
            {
                Mode = RegistryMetadataMode.ClientInput,
                RetainedMetadata = retained.RootElement,
                ChargeWork = count => work += count
            });
            if (result.Metadata.RootElement.GetRawText() != "{}")
            {
                throw new InvalidOperationException("The retained context changed the submitted metadata.");
            }
            return work;
        }

        var shortValue = Work("a");
        var longValue = Work(new string('a', 1024));

        await Assert.That(longValue - shortValue).IsEqualTo(1023L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InputAndRetainedContextChargesObserveCancellation(bool cancelOnRetainedContext)
    {
        var definitions = Shape("""{"value":"string"}""");
        var input = RegistryJson.Parse("{}");
        var retained = RegistryJson.Parse("""{"value":"retained"}""");
        using var cancellation = new CancellationTokenSource();
        var charges = 0;
        var options = new RegistryMetadataValidationOptions
        {
            Mode = RegistryMetadataMode.ClientInput,
            RetainedMetadata = retained.RootElement,
            ChargeWork = _ =>
            {
                if (++charges == (cancelOnRetainedContext ? 2 : 1)) { cancellation.Cancel(); }
            }
        };

        await Assert.That(() => RegistryMetadataValidator.Validate(input, definitions, options, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(charges).IsEqualTo(cancelOnRetainedContext ? 2 : 1);
        await Assert.That(input.RootElement.GetRawText()).IsEqualTo("{}");
        await Assert.That(retained.RootElement.GetRawText()).IsEqualTo("""{"value":"retained"}""");
    }

    [Test]
    [Arguments("integer", "1.1")]
    [Arguments("uinteger", "-1")]
    [Arguments("boolean", "\"true\"")]
    [Arguments("string", "1")]
    [Arguments("timestamp", "\"2024-04-31T12:00:00Z\"")]
    [Arguments("timestamp", "\"not-a-date\"")]
    [Arguments("uriabsolute", "\"relative/path\"")]
    public async Task InvalidScalarsReturnExactFieldDiagnostics(string type, string value)
    {
        var definitions = Shape("{\"value\":{\"type\":\"" + type + "\"}}");
        var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("{\"value\":" + value + "}"), definitions));
        await Assert.That(diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(diagnostic.Path).IsEqualTo("/value");
    }

    [Test]
    public async Task ScalarEnumerationChargesEveryComparisonActuallyMade()
    {
        var definitions = Shape("""{"value":{"type":"string","enum":["red","tan","sky"]}}""");
        (long Work, string? Value) Measure(string value)
        {
            long work = 0;
            var result = RegistryMetadataValidator.Validate(
                RegistryJson.Parse("{\"value\":\"" + value + "\"}"), definitions,
                new() { ChargeWork = count => work += count });
            return (work, result.Metadata.RootElement.GetProperty("value").GetString());
        }

        var first = Measure("red");
        var last = Measure("sky");

        await Assert.That(first.Value).IsEqualTo("red");
        await Assert.That(last.Value).IsEqualTo("sky");
        await Assert.That(last.Work).IsEqualTo(first.Work + 22L);
    }

    [Test]
    public async Task ScalarValidationChargesTheValueLengthBeforeTypeChecking()
    {
        var definitions = Shape("""{"value":"string"}""");
        long Work(string value)
        {
            long work = 0;
            var inputCharge = true;
            var result = RegistryMetadataValidator.Validate(
                RegistryJson.Parse("{\"value\":\"" + value + "\"}"), definitions,
                new()
                {
                    ChargeWork = count =>
                    {
                        if (inputCharge) { inputCharge = false; }
                        else { work += count; }
                    }
                });
            if (result.Metadata.RootElement.GetProperty("value").GetString() != value)
            {
                throw new InvalidOperationException("The validated value changed.");
            }
            return work;
        }

        var shortValue = Work("a");
        var longValue = Work(new string('a', 1000));

        await Assert.That(longValue - shortValue).IsEqualTo(999L);
    }

    [Test]
    public async Task ExhaustedScalarWorkStopsBeforeReportingAnInvalidType()
    {
        var definitions = Shape("""{"value":"integer"}""");
        var metadata = RegistryJson.Parse("""{"value":"not-an-integer"}""");
        var inputCharge = true;
        var error = await Assert.That(() => RegistryMetadataValidator.Validate(metadata, definitions,
            new()
            {
                ChargeWork = count =>
                {
                    if (inputCharge) { inputCharge = false; return; }
                    if (count > 1) { throw new InvalidOperationException("work limit"); }
                }
            })).Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected the caller's work limit.");

        await Assert.That(error.Message).IsEqualTo("work limit");
        await Assert.That(metadata.RootElement.GetRawText()).IsEqualTo("""{"value":"not-an-integer"}""");
    }

    [Test]
    [Arguments(5, false)]
    [Arguments(6, true)]
    public async Task ScalarEnumerationComparisonsUseTheLocalWorkLimit(int maximumNodes, bool accepted)
    {
        var definitions = Shape("""{"value":{"type":"string","enum":["red","tan","sky"]}}""");
        var metadata = RegistryJson.Parse("""{"value":"sky"}""");
        var options = new RegistryMetadataValidationOptions { Limits = new() { MaxNodes = maximumNodes } };

        if (!accepted)
        {
            var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(metadata, definitions, options));
            await Assert.That(diagnostic.Code).IsEqualTo("node_limit");
            return;
        }

        var result = RegistryMetadataValidator.Validate(metadata, definitions, options);
        await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo("sky");
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ScalarEnumerationUsesAnInclusiveCallerWorkBudget(int delta)
    {
        var definitions = Shape("""{"value":{"type":"string","enum":["red","tan","sky"]}}""");
        var metadata = RegistryJson.Parse("""{"value":"sky"}""");
        long baseline = 0;
        _ = RegistryMetadataValidator.Validate(metadata, definitions, new() { ChargeWork = count => baseline += count });
        var maximum = baseline + delta;
        long charged = 0;
        void Charge(long count)
        {
            if (count > maximum - charged) { throw new InvalidOperationException("work limit"); }
            charged += count;
        }

        if (delta < 0)
        {
            var error = await Assert.That(() =>
                    RegistryMetadataValidator.Validate(metadata, definitions, new() { ChargeWork = Charge }))
                .Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected the caller's work limit.");
            await Assert.That(error.Message).IsEqualTo("work limit");
        }
        else
        {
            var result = RegistryMetadataValidator.Validate(metadata, definitions, new() { ChargeWork = Charge });
            await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo("sky");
            await Assert.That(charged).IsEqualTo(baseline);
        }
        await Assert.That(metadata.RootElement.GetRawText()).IsEqualTo("""{"value":"sky"}""");
    }

    [Test]
    public async Task ScalarEnumerationStopsWhenItsComparisonCallbackCancels()
    {
        var definitions = Shape("""{"value":{"type":"string","enum":["red","tan","sky"]}}""");
        var metadata = RegistryJson.Parse("""{"value":"red"}""");
        using var cancellation = new CancellationTokenSource();
        var detailedCharges = 0;
        var inputCharge = true;
        var options = new RegistryMetadataValidationOptions
        {
            ChargeWork = count =>
            {
                if (inputCharge) { inputCharge = false; return; }
                if (count > 1)
                {
                    if (++detailedCharges == 2) { cancellation.Cancel(); }
                }
            }
        };

        await Assert.That(() => RegistryMetadataValidator.Validate(metadata, definitions, options, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(detailedCharges).IsEqualTo(2);
        await Assert.That(metadata.RootElement.GetRawText()).IsEqualTo("""{"value":"red"}""");
    }

    [Test]
    public async Task ScalarValidationStopsWhenItsValueChargeCancels()
    {
        var definitions = Shape("""{"value":"integer"}""");
        var metadata = RegistryJson.Parse("""{"value":"not-an-integer"}""");
        using var cancellation = new CancellationTokenSource();
        var inputCharge = true;
        var options = new RegistryMetadataValidationOptions
        {
            ChargeWork = count =>
            {
                if (inputCharge) { inputCharge = false; return; }
                if (count > 1) { cancellation.Cancel(); }
            }
        };

        await Assert.That(() => RegistryMetadataValidator.Validate(metadata, definitions, options, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(metadata.RootElement.GetRawText()).IsEqualTo("""{"value":"not-an-integer"}""");
    }

    [Test]
    public async Task TimestampEnumerationRetainsNormalizedInstantEqualityUnderWorkAccounting()
    {
        var definitions = Shape("""
            {"value":{"type":"timestamp","enum":["2026-09-11T00:00:00Z","2026-09-11T14:00:00.123456789+02:00"]}}
            """);
        var detailedCharges = 0;
        var options = new RegistryMetadataValidationOptions
        {
            ChargeWork = count => { if (count > 1) { detailedCharges++; } }
        };
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"value":"2026-09-11T12:00:00.123456789Z"}"""), definitions, options);
        await Assert.That(detailedCharges).IsEqualTo(4);
        detailedCharges = 0;
        var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"value":"2026-09-11T12:00:00.123456788Z"}"""), definitions, options));

        await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString())
            .IsEqualTo("2026-09-11T12:00:00.123456789Z");
        await Assert.That(diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(diagnostic.Path).IsEqualTo("/value");
        await Assert.That(detailedCharges).IsEqualTo(4);
    }

    [Test]
    public async Task SystemCompatibilityEnumerationStillComparesWithoutCaseSensitivity()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}"""));
        var definitions = new Dictionary<string, RegistryAttributeDefinition>(StringComparer.Ordinal)
        {
            ["compatibility"] = model.Groups["gs"].Resources["rs"].MetaAttributes["compatibility"]
        };
        var detailedCharges = 0;
        var options = new RegistryMetadataValidationOptions
        {
            ChargeWork = count => { if (count > 1) { detailedCharges++; } }
        };
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"compatibility":"FORWARD"}"""), definitions, options);
        await Assert.That(result.Metadata.RootElement.GetProperty("compatibility").GetString()).IsEqualTo("FORWARD");
        await Assert.That(detailedCharges).IsEqualTo(5);

        var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"compatibility":"unknown"}"""), definitions, options));
        await Assert.That(diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(diagnostic.Path).IsEqualTo("/compatibility");
        await Assert.That(detailedCharges).IsEqualTo(13);
    }

    [Test]
    public async Task AdvisoryEnumerationsDoNotChargeComparisons()
    {
        var definitions = Shape("""{"value":{"type":"string","enum":["red","tan","sky"],"strict":false}}""");
        var unenumerated = Shape("""{"value":"string"}""");
        long advisoryWork = 0;
        long plainWork = 0;
        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"value":"other"}"""), definitions,
            new() { ChargeWork = count => advisoryWork += count });
        var plain = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"value":"other"}"""), unenumerated,
            new() { ChargeWork = count => plainWork += count });

        await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo("other");
        await Assert.That(plain.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo("other");
        await Assert.That(advisoryWork).IsEqualTo(plainWork);
    }

    [Test]
    public async Task CollectionItemsChargeEnumerationComparisonsIndependently()
    {
        var definitions = Shape("""
            {"value":{"type":"array","item":{"type":"string","enum":["red","tan","sky"]}}}
            """);
        var detailedCharges = 0;
        var options = new RegistryMetadataValidationOptions
        {
            ChargeWork = count => { if (count > 1) { detailedCharges++; } }
        };
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"value":["red","sky"]}"""), definitions, options);
        await Assert.That(result.Metadata.RootElement.GetProperty("value").GetRawText()).IsEqualTo("""["red","sky"]""");
        await Assert.That(detailedCharges).IsEqualTo(7);

        var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"value":["red","RED"]}"""), definitions, options));
        await Assert.That(diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(diagnostic.Path).IsEqualTo("/value/1");
        await Assert.That(detailedCharges).IsEqualTo(14);
    }

    [Test]
    public async Task DefaultsApplyWithinPresentObjectsButNeverCreateAnOptionalParent()
    {
        var definitions = Shape("""
            {"nested":{"type":"object","attributes":{"count":{"type":"integer","required":true,"default":42}}}}
            """);
        var absent = RegistryMetadataValidator.Validate(RegistryJson.Parse("{}"), definitions);
        var present = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"nested":{}}"""), definitions);
        var explicitNull = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"nested":{"count":null}}"""), definitions);

        await Assert.That(absent.Metadata.RootElement.TryGetProperty("nested", out _)).IsFalse();
        await Assert.That(present.Metadata.RootElement.GetProperty("nested").GetProperty("count").GetInt32()).IsEqualTo(42);
        await Assert.That(explicitNull.Metadata.RootElement.GetProperty("nested").GetProperty("count").GetInt32()).IsEqualTo(42);
    }

    [Test]
    public async Task NullValuesAreOmittedFromCompleteMetadataButPreservedAsClientDeletions()
    {
        var definitions = Shape("""{"value":"string"}""");
        var complete = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"value":null}"""), definitions);
        var absentRequest = RegistryMetadataValidator.Validate(RegistryJson.Parse("{}"), definitions,
            new() { Mode = RegistryMetadataMode.ClientInput });
        var deleteRequest = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"value":null}"""), definitions,
            new() { Mode = RegistryMetadataMode.ClientInput });

        await Assert.That(complete.Metadata.RootElement.TryGetProperty("value", out _)).IsFalse();
        await Assert.That(absentRequest.Metadata.RootElement.TryGetProperty("value", out _)).IsFalse();
        await Assert.That(deleteRequest.Metadata.RootElement.GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task SubmittedReadonlyValuesAreIgnoredWithoutResettingDefaultsOrNullDeletions()
    {
        var definitions = Shape("""
            {"readonlyvalue":{"type":"boolean","readonly":true},
             "count":{"type":"integer","required":true,"default":42}}
            """);
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"readonlyvalue":{"not":"a boolean"},"count":null}"""), definitions,
            new() { Mode = RegistryMetadataMode.ClientInput });
        var omitted = RegistryMetadataValidator.Validate(RegistryJson.Parse("{}"), definitions,
            new() { Mode = RegistryMetadataMode.ClientInput });

        await Assert.That(result.Metadata.RootElement.TryGetProperty("readonlyvalue", out _)).IsFalse();
        await Assert.That(result.Metadata.RootElement.GetProperty("count").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(omitted.Metadata.RootElement.TryGetProperty("count", out _)).IsFalse();
    }

    [Test]
    [Arguments("""{"items":[1,null]}""", "invalid_attribute", "/items/1")]
    [Arguments("""{"items":[1,"2"]}""", "invalid_attribute", "/items/1")]
    [Arguments("""{"labels":{"Bad":"value"}}""", "invalid_attribute", "/labels/Bad")]
    [Arguments("""{"labels":{"valid":null}}""", "invalid_attribute", "/labels/valid")]
    [Arguments("""{"labels":{"valid":42}}""", "invalid_attribute", "/labels/valid")]
    [Arguments("""{"nested":{"unknown":1}}""", "unknown_attribute", "/nested/unknown")]
    [Arguments("""{"unknown":1}""", "unknown_attribute", "/unknown")]
    public async Task CollectionAndNestedErrorsRetainPrecisePointers(string metadata, string expectedCode, string expectedPath)
    {
        var definitions = Shape("""
            {"items":{"type":"array","item":{"type":"integer"}},
             "labels":{"type":"map","item":{"type":"string"}},
             "nested":{"type":"object","attributes":{"known":"integer"}}}
            """);
        var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(RegistryJson.Parse(metadata), definitions));
        await Assert.That(diagnostic.Code).IsEqualTo(expectedCode);
        await Assert.That(diagnostic.Path).IsEqualTo(expectedPath);
    }

    [Test]
    public async Task MapKeysFollowCoreCharacterAndLengthRules()
    {
        var definitions = Shape("""{"labels":{"type":"map","item":{"type":"string"}}}""");
        var boundaryKey = new string('a', 63);
        var empty = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"labels":{}}"""), definitions);
        var accepted = RegistryMetadataValidator.Validate(RegistryJson.Parse(
            "{\"labels\":{\"a\":\"single\",\"0-leading\":\"digit\",\"a-b\":\"hyphen\",\"a:b_0.c\":\"value\",\"empty\":\"\",\"" +
            boundaryKey + "\":\"boundary\"}}"), definitions);

        await Assert.That(empty.Metadata.RootElement.GetProperty("labels").EnumerateObject().Count()).IsEqualTo(0);
        await Assert.That(accepted.Metadata.RootElement.GetProperty("labels").GetProperty("a").GetString()).IsEqualTo("single");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("labels").GetProperty("0-leading").GetString()).IsEqualTo("digit");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("labels").GetProperty("a-b").GetString()).IsEqualTo("hyphen");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("labels").GetProperty("a:b_0.c").GetString())
            .IsEqualTo("value");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("labels").GetProperty(boundaryKey).GetString())
            .IsEqualTo("boundary");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("labels").GetProperty("empty").GetString())
            .IsEqualTo("");

        foreach (var key in new[] { "", "_leading", "-leading", "Upper", "bad?key", new string('a', 64) })
        {
            var input = RegistryJson.Parse("{\"labels\":{\"" + key + "\":\"value\"}}");
            var error = TestErrors.Capture(() => RegistryMetadataValidator.Validate(input, definitions));
            await Assert.That(error.Code).IsEqualTo("invalid_attribute");
        }
    }

    [Test]
    public async Task GroupConstraintKeysUseAttributePathGrammarRatherThanOrdinaryMapKeyGrammar()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}"""));
        var definitions = model.Groups["gs"].Attributes;
        const string quoted = "rs.config['tier:level']";
        var longPath = "rs." + new string('a', 60) + "." + new string('b', 60);
        var input = new JsonObject
        {
            ["constraints"] = new JsonObject
            {
                [quoted] = new JsonObject { ["default"] = "east" },
                [longPath] = new JsonObject { ["enum"] = new JsonArray("red") },
            },
        };
        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse(input.ToJsonString()), definitions,
            new() { Mode = RegistryMetadataMode.ClientInput });
        var constraints = result.Metadata.RootElement.GetProperty("constraints");

        await Assert.That(constraints.GetProperty(quoted).GetProperty("default").GetString()).IsEqualTo("east");
        await Assert.That(constraints.GetProperty(longPath).GetProperty("enum")[0].GetString()).IsEqualTo("red");

        foreach (var key in new[] { "rs[0]", "rs..name", "rs['Upper']", "rs['missing" })
        {
            var invalid = new JsonObject { ["constraints"] = new JsonObject { [key] = new JsonObject() } };
            var error = TestErrors.Capture(() => RegistryMetadataValidator.Validate(
                RegistryJson.Parse(invalid.ToJsonString()), definitions, new() { Mode = RegistryMetadataMode.ClientInput }));
            await Assert.That(error.Code).IsEqualTo("invalid_attribute");
        }
    }

    [Test]
    public async Task DuplicateMapKeysAreRejectedDuringJsonParsing()
    {
        var error = TestErrors.Capture(() => RegistryJson.Parse("""{"labels":{"key":"one","key":"two"}}"""));
        await Assert.That(error.Code).IsEqualTo("duplicate_member");
        await Assert.That(error.Path).IsEqualTo("/labels/key");
    }

    [Test]
    public async Task ConditionalSiblingDefinitionsActivateFromCaseInsensitiveValuesAndDefaults()
    {
        var definitions = Shape("""
            {"kind":{"type":"string","required":true,"default":"enabled","ifvalues":{
              "ENABLED":{"siblingattributes":{"extra":{"type":"integer","required":true}}}}}}
            """);
        var valid = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"extra":17}"""), definitions);
        await Assert.That(valid.Metadata.RootElement.GetProperty("kind").GetString()).IsEqualTo("enabled");
        await Assert.That(valid.Metadata.RootElement.GetProperty("extra").GetInt32()).IsEqualTo(17);
        await Assert.That(TestErrors.Capture(() => RegistryMetadataValidator.Validate(RegistryJson.Parse("{}"), definitions)).Path)
            .IsEqualTo("/extra");
        await Assert.That(TestErrors.Capture(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"kind":"disabled","extra":17}"""), definitions)).Code).IsEqualTo("unknown_attribute");
    }

    [Test]
    public async Task ImmutableVersionIdentityUsesRetainedValueForConditionalInput()
    {
        var resource = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file","attributes":{
              "versionid":{"type":"string","ifvalues":{
                "1":{"siblingattributes":{"reading":{"type":"integer"}}},
                "2":{"siblingattributes":{"reading":{"type":"string"}}}
              }}
            }}}}}}
            """)).Groups["teams"].Resources["files"];
        var input = RegistryJson.Parse("""{"versionid":"2","reading":42}""");
        var retained = RegistryJson.Parse("""{"versionid":"1"}""");

        var result = RegistryMetadataValidator.Validate(input, resource.Attributes, new()
        {
            Mode = RegistryMetadataMode.ClientInput,
            RetainedMetadata = retained.RootElement
        });

        await Assert.That(result.Metadata.RootElement.GetProperty("reading").GetInt32()).IsEqualTo(42);
        await Assert.That(result.Metadata.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(retained.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
    }

    [Test]
    public async Task WildcardsDoNotPermitInvalidNamesOrBypassDeclaredTypes()
    {
        var definitions = Shape("""{"known":"integer","*":{"type":"string"}}""");
        var acceptedNames = new[] { "a", "_", "a9_b", new string('a', 63) };
        var input = new JsonObject { ["known"] = 3 };
        foreach (var name in acceptedNames)
        {
            input[name] = "value";
        }

        var valid = RegistryMetadataValidator.Validate(RegistryJson.Parse(input.ToJsonString()), definitions);
        foreach (var name in acceptedNames)
        {
            await Assert.That(valid.Metadata.RootElement.GetProperty(name).GetString()).IsEqualTo("value");
        }

        foreach (var name in new[] { "", "1leading", "Upper", "upperA", "a-b", "a:b", "a.b", "é", new string('a', 64) })
        {
            var invalid = new JsonObject { [name] = "value" };
            await Assert.That(TestErrors.Capture(() => RegistryMetadataValidator.Validate(
                RegistryJson.Parse(invalid.ToJsonString()), definitions)).Code).IsEqualTo("unknown_attribute");
        }

        await Assert.That(TestErrors.Capture(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"other":3}"""), definitions)).Code).IsEqualTo("invalid_attribute");
    }

    [Test]
    public async Task XidTargetsUseModelTypesButAllowDanglingEntityIds()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"attributes":{"body":{"type":"object","attributes":{"ref":{"type":"xid","target":"/groups/docs[/versions]"}}}},
             "groups":{"groups":{"singular":"group","resources":{"docs":{"singular":"doc"}}}}}
            """));
        var definitions = model.Attributes["body"].Attributes;
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"ref":"/groups/not-created/docs/missing/versions/v1"}"""), definitions, new() { Model = model });
        await Assert.That(result.Obligations.Count).IsEqualTo(0);
        await Assert.That(TestErrors.Capture(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"ref":"/other/id/docs/missing"}"""), definitions, new() { Model = model })).Code)
            .IsEqualTo("invalid_attribute");
        var unresolved = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"ref":"/groups/id/docs/missing"}"""), definitions);
        await Assert.That(unresolved.Obligations[0].Kind).IsEqualTo("target");
    }

    [Test]
    public async Task RequiredMissingValuesAndExhaustedLimitsAreNotSuccessfulValidation()
    {
        var definitions = Shape("""{"value":{"type":"integer","required":true}}""");
        await Assert.That(TestErrors.Capture(() => RegistryMetadataValidator.Validate(RegistryJson.Parse("{}"), definitions)).Path)
            .IsEqualTo("/value");
        await Assert.That(TestErrors.Capture(() => RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"value":1}"""),
            definitions, new() { Limits = new RegistryJsonLimits { MaxNodes = 1 } })).Code).IsEqualTo("node_limit");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.That(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"value":1}"""), definitions, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    private static IReadOnlyDictionary<string, RegistryAttributeDefinition> Shape(string attributes) =>
        RegistryModel.Compile(RegistryJson.Parse("{\"attributes\":{\"body\":{\"type\":\"object\",\"attributes\":" +
            attributes + "}}}")).Attributes["body"].Attributes;
}
