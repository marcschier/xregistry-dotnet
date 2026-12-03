// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Core.Tests;

public class RegistryDeprecationRangeTests
{
    [Test]
    [Arguments("group", "2030-01-02T00:00:00Z", "2030-01-01T00:00:00Z", false)]
    [Arguments("meta", "2030-01-02T00:00:00Z", "2030-01-01T00:00:00Z", false)]
    [Arguments("group", "2030-01-01T02:00:00+02:00", "2030-01-01T00:00:00Z", true)]
    [Arguments("meta", "2030-01-01T02:00:00+02:00", "2029-12-31T23:59:59Z", false)]
    [Arguments("group", "2030-01-01T00:00:00.123456788Z", "2030-01-01T00:00:00.123456789Z", true)]
    [Arguments("meta", "2030-01-01T00:00:00.123456789Z", "2030-01-01T00:00:00.123456788Z", false)]
    [Arguments("meta", "2030-01-01T00:00:00.123456789000Z", "2030-01-01T00:00:00.123456789Z", true)]
    public async Task SystemDeprecationRangeUsesNormalizedInstantsWithoutLosingPrecision(
        string plane, string effective, string removal, bool valid)
    {
        var metadata = RegistryJson.Parse(
            "{\"deprecated\":{\"effective\":\"" + effective + "\",\"removal\":\"" + removal + "\"}}");
        var definitions = SystemDeprecation(plane);
        if (valid)
        {
            var result = RegistryMetadataValidator.Validate(metadata, definitions);
            await Assert.That(result.Metadata.RootElement.GetProperty("deprecated").ValueKind).IsEqualTo(JsonValueKind.Object);
            return;
        }

        var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(metadata, definitions));
        await Assert.That(diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(diagnostic.Path).IsEqualTo("/deprecated/removal");
    }

    [Test]
    [Arguments("""{}""")]
    [Arguments("""{"effective":null,"removal":"2030-01-01T00:00:00Z"}""")]
    [Arguments("""{"effective":"2030-01-01T00:00:00Z","removal":null}""")]
    [Arguments("""{"effective":"2030-01-01T00:00:00Z"}""")]
    [Arguments("""{"removal":"2030-01-01T00:00:00Z"}""")]
    public async Task MissingDeprecationTimesAreNotCompared(string value)
    {
        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse("{\"deprecated\":" + value + "}"),
            SystemDeprecation("meta"), new() { Mode = RegistryMetadataMode.ClientInput });
        await Assert.That(result.Metadata.RootElement.GetProperty("deprecated").ValueKind).IsEqualTo(JsonValueKind.Object);
    }

    [Test]
    public async Task ExtensionNamedDeprecatedDoesNotAcquireSystemRangeSemantics()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"attributes":{"deprecated":{"type":"object","attributes":{"effective":"timestamp","removal":"timestamp"}}}}
            """));
        var definition = model.Attributes["deprecated"];
        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse("""
            {"deprecated":{"effective":"2030-01-02T00:00:00Z","removal":"2030-01-01T00:00:00Z"}}
            """), new Dictionary<string, RegistryAttributeDefinition> { ["deprecated"] = definition });

        await Assert.That(definition.IsSystemDefined).IsFalse();
        await Assert.That(result.Metadata.RootElement.GetProperty("deprecated").GetProperty("removal").GetString())
            .IsEqualTo("2030-01-01T00:00:00Z");
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task DeprecationComparisonSharesAnInclusiveWorkBudget(int delta)
    {
        var effective = "2030-01-01T00:00:00.1" + new string('0', 512) + "Z";
        var removal = "2030-01-01T00:00:00.2" + new string('0', 512) + "Z";
        var metadata = RegistryJson.Parse(
            "{\"deprecated\":{\"effective\":\"" + effective + "\",\"removal\":\"" + removal + "\"}}");
        var definitions = SystemDeprecation("group");
        var charges = new List<long>();
        _ = RegistryMetadataValidator.Validate(metadata, definitions, new() { ChargeWork = charges.Add });
        var measured = charges.Sum();
        await Assert.That(charges[^1]).IsEqualTo((long)effective.Length + removal.Length + 1);
        long work = 0;
        var options = new RegistryMetadataValidationOptions
        {
            ChargeWork = count =>
            {
                work += count;
                if (work > measured + delta)
                {
                    throw new RegistryException(new("work_limit", "", "Work budget exhausted."));
                }
            }
        };
        if (delta < 0)
        {
            var failure = TestErrors.Capture(() => RegistryMetadataValidator.Validate(metadata, definitions, options));
            await Assert.That(failure.Code).IsEqualTo("work_limit");
            return;
        }

        _ = RegistryMetadataValidator.Validate(metadata, definitions, options);
        await Assert.That(work).IsEqualTo(measured);
        using var cancellation = new CancellationTokenSource();
        work = 0;
        await Assert.That(() => RegistryMetadataValidator.Validate(metadata, definitions, new()
        {
            ChargeWork = count =>
            {
                work += count;
                if (work == measured) { cancellation.Cancel(); }
            }
        }, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(work).IsEqualTo(measured);
    }

    private static Dictionary<string, RegistryAttributeDefinition> SystemDeprecation(string plane)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
            """));
        var group = model.Groups["gs"];
        var definition = plane == "group" ? group.Attributes["deprecated"] : group.Resources["rs"].MetaAttributes["deprecated"];
        return new Dictionary<string, RegistryAttributeDefinition> { ["deprecated"] = definition };
    }
}
