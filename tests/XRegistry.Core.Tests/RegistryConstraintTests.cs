// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Core.Tests;

public class RegistryConstraintTests
{
    [Test]
    [Arguments("""["red","blue"]""")]
    [Arguments("""["blue","red","red"]""")]
    public async Task StrictResourceEnumRequiresAProperSubsetEvenWithRepeatedValues(string values)
    {
        const string model = """
            {"groups":{"gs":{"singular":"g","constraints":{"rs.color":{"enum":VALUES}},
              "resources":{"rs":{"singular":"r","attributes":{"color":{
                "type":"string","enum":["red","blue"],"strict":true}}}}}}}
            """;
        var input = model.Replace("VALUES", values, StringComparison.Ordinal);
        var error = TestErrors.Capture(() => RegistryModel.Compile(RegistryJson.Parse(input)));
        await Assert.That(error.Code).IsEqualTo("model_error");
        await Assert.That(error.Path).IsEqualTo("/groups/gs/constraints/rs.color/enum");
        var advisory = RegistryModel.Compile(RegistryJson.Parse(input.Replace("true", "false", StringComparison.Ordinal)));
        await Assert.That(advisory.Groups["gs"].Constraints["rs.color"].EnumValues[0].GetString())
            .IsEqualTo(RegistryJson.Parse(values).RootElement[0].GetString());
    }

    [Test]
    [Arguments("""{"groups":{"gs":{"singular":"g","constraints":{"rs.values":{}},"resources":{"rs":{"singular":"r","attributes":{"values":{"type":"array","item":{"type":"string"}}}}}}}}""", "/groups/gs/constraints/rs.values")]
    [Arguments("""{"groups":{"gs":{"singular":"g","constraints":{"rs.values.key":{}},"resources":{"rs":{"singular":"r","attributes":{"values":{"type":"map","item":{"type":"string"}}}}}}}}""", "/groups/gs/constraints/rs.values.key")]
    [Arguments("""{"groups":{"gs":{"singular":"g","constraints":{"rs.extra":{}},"resources":{"rs":{"singular":"r","attributes":{"*":"string"}}}}}}""", "/groups/gs/constraints/rs.extra")]
    [Arguments("""{"groups":{"gs":{"singular":"g","constraints":{"rs.dynamic":{}},"resources":{"rs":{"singular":"r","attributes":{"mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"dynamic":"string"}}}}}}}}}}""", "/groups/gs/constraints/rs.dynamic")]
    [Arguments("""{"groups":{"gs":{"singular":"g","constraints":{"r.value":{}},"resources":{"rs":{"singular":"r","attributes":{"value":"string"}}}}}}""", "/groups/gs/constraints/r.value")]
    public async Task ConstraintsRejectArrayMapWildcardAndConditionalAttributes(string json, string expectedPath)
    {
        var error = TestErrors.Capture(() => RegistryModel.Compile(RegistryJson.Parse(json)));
        await Assert.That(error.Code).IsEqualTo("model_error");
        await Assert.That(error.Path).IsEqualTo(expectedPath);
    }

    [Test]
    public async Task ConstraintPathsResolveQuotedExtendedObjectAttributes()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"rs.payload['extra-name']":{}},
              "resources":{"rs":{"singular":"r","attributes":{"payload":{"type":"object","namecharset":"extended",
                "attributes":{"extra-name":"string"}}}}}}}}
            """));
        var constraint = model.Groups["gs"].Constraints["rs.payload['extra-name']"];
        await Assert.That(constraint.AttributePath.Count).IsEqualTo(2);
        await Assert.That(constraint.AttributePath[0]).IsEqualTo("payload");
        await Assert.That(constraint.AttributePath[1]).IsEqualTo("extra-name");
    }

    [Test]
    [Arguments("""{"rs.value":{},"rs['value']":{}}""", "/groups/gs/constraints/rs['value']")]
    [Arguments("""{"rs[\"value\"]":{},"['rs'].value":{}}""", "/groups/gs/constraints/['rs'].value")]
    [Arguments("""{"rs.payload['extra-name']":{},"['rs'].payload[\"extra-name\"]":{}}""",
        "/groups/gs/constraints/['rs'].payload[\"extra-name\"]")]
    public async Task ConstraintKeysThatResolveToTheSameAttributeAreRejected(string constraints, string expectedPath)
    {
        var error = TestErrors.Capture(() => RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":CONSTRAINTS,"resources":{"rs":{"singular":"r","attributes":{
              "value":"string","payload":{"type":"object","namecharset":"extended","attributes":{"extra-name":"string"}}
            }}}}}}
            """.Replace("CONSTRAINTS", constraints, StringComparison.Ordinal))));

        await Assert.That(error.Code).IsEqualTo("model_error");
        await Assert.That(error.Path).IsEqualTo(expectedPath);
        await Assert.That(error.Message).IsEqualTo("Another constraint already references this attribute.");
    }

    [Test]
    public async Task ConstraintIdentityIncludesTheResourceType()
    {
        var group = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"rs.value":{"default":"r"},"ts['value']":{"default":"t"}},
              "resources":{"rs":{"singular":"r","attributes":{"value":"string"}},
                "ts":{"singular":"t","attributes":{"value":"string"}}}}}}
            """)).Groups["gs"];

        await Assert.That(group.Constraints.Count).IsEqualTo(2);
        await Assert.That(group.Constraints["rs.value"].ResourceType).IsEqualTo("rs");
        await Assert.That(group.Constraints["ts['value']"].ResourceType).IsEqualTo("ts");
        await Assert.That(group.Constraints["ts['value']"].DefaultValue.GetString()).IsEqualTo("t");
    }

    [Test]
    [Arguments("""{"groups":{"gs":{"singular":"g","attributes":{"*":"string"},"constraints":{"rs.value":{"equals":"extra"}},"resources":{"rs":{"singular":"r","attributes":{"value":"string"}}}}}}""")]
    [Arguments("""{"groups":{"gs":{"singular":"g","attributes":{"mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"dynamic":"string"}}}}},"constraints":{"rs.value":{"equals":"dynamic"}},"resources":{"rs":{"singular":"r","attributes":{"value":"string"}}}}}}""")]
    [Arguments("""{"groups":{"gs":{"singular":"g","attributes":{"items":{"type":"array","item":{"type":"string"}}},"constraints":{"rs.value":{"equals":"items[0]"}},"resources":{"rs":{"singular":"r","attributes":{"value":"string"}}}}}}""")]
    public async Task ConstraintEqualsRejectsWildcardConditionalAndArrayGroupPaths(string json)
    {
        var error = TestErrors.Capture(() => RegistryModel.Compile(RegistryJson.Parse(json)));
        await Assert.That(error.Code).IsEqualTo("model_error");
        await Assert.That(error.Path).IsEqualTo("/groups/gs/constraints/rs.value/equals");
    }

    [Test]
    public async Task ConstraintEqualsResolvesNestedStaticGroupAttributes()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","attributes":{"metadata":{"type":"object","attributes":{"owner":"string"}}},"constraints":{"rs.value":{"equals":"metadata.owner"}},"resources":{"rs":{"singular":"r","attributes":{"value":"string"}}}}}}"""));
        var constraint = model.Groups["gs"].Constraints["rs.value"];
        await Assert.That(constraint.EqualsPath.Count).IsEqualTo(2);
        await Assert.That(constraint.EqualsPath[0]).IsEqualTo("metadata");
        await Assert.That(constraint.EqualsPath[1]).IsEqualTo("owner");
    }

    [Test]
    public async Task EnforcesConstraintSubsetsAndDefaults()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"schemagroups":{"singular":"schemagroup",
              "attributes":{"format":"string"},
              "constraints":{"schemas.format":{"default":"jsonschema/draft-07","enum":["jsonschema/draft-07"],"equals":"format"}},
              "resources":{"schemas":{"singular":"schema","attributes":{
                "format":{"type":"string","enum":["avro/1.9","jsonschema/draft-07"],"required":true,"default":"avro/1.9"}
              }}}
            }}}
            """));
        var constraint = model.Groups["schemagroups"].Constraints["schemas.format"];
        await Assert.That(constraint.DefaultValue.GetString()).IsEqualTo("jsonschema/draft-07");
        await Assert.That(constraint.EnumValues.Count).IsEqualTo(1);
        await Assert.That(constraint.EnumValues[0].GetString()).IsEqualTo("jsonschema/draft-07");
        await Assert.That(constraint.EqualsAttribute).IsEqualTo("format");
        await Assert.That(constraint.AttributePath[0]).IsEqualTo("format");
        await Assert.That(model.Groups["schemagroups"].Resources["schemas"].Attributes["format"].DefaultValue.GetString())
            .IsEqualTo("avro/1.9");
    }

    [Test]
    [Arguments("""{"enum":["outside"]}""")]
    [Arguments("""{"enum":[1]}""")]
    [Arguments("""{"default":"outside"}""")]
    [Arguments("""{"enum":["b"]}""")]
    [Arguments("""{"equals":"number"}""")]
    [Arguments("""{"equals":"missing"}""")]
    [Arguments("""{"enum":"a"}""")]
    [Arguments("""{"unknown":true}""")]
    [Arguments("""["a"]""")]
    public async Task ConstraintsCannotWidenTypesOrLoseEffectiveDefaults(string constraint)
    {
        var source = RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","attributes":{"number":"integer"},
              "constraints":{"rs.value":
            """ + constraint + """
            },"resources":{"rs":{"singular":"r","attributes":{"value":{
              "type":"string","enum":["a","b"],"required":true,"default":"a"}}}}}}}
            """);
        await Assert.That(TestErrors.Capture(() => RegistryModel.Compile(source)).Code).IsEqualTo("model_error");
    }

    [Test]
    public async Task ConstraintDefaultDoesNotChangeSharedResourceDefinition()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","constraints":{"rs.value":{"default":"a","equals":""}},
              "resources":{"rs":{"singular":"r","attributes":{"value":"string"}}}}}}
            """));
        var group = model.Groups["gs"];
        await Assert.That(group.Resources["rs"].Attributes["value"].Required).IsFalse();
        await Assert.That(group.Constraints["rs.value"].DefaultValue.GetString()).IsEqualTo("a");
        await Assert.That(group.Constraints["rs.value"].EqualsAttribute).IsNull();
    }

    [Test]
    public async Task GroupInstanceConstraintsNarrowTypeRulesWithoutChangingSharedDefinitions()
    {
        var group = InstanceConstraintGroup();
        var resource = group.Resources["rs"];
        var instance = RegistryJson.Parse("""
            {"rs.color":{"default":"blue","enum":["blue"],"equals":"expected"},
             "rs.payload['extra-name']":{"default":"new","equals":"expected"}}
            """);

        var effective = RegistryMetadataValidator.ApplyGroupInstanceConstraints(group, instance.RootElement);

        await Assert.That(ReferenceEquals(effective.Resources["rs"], resource)).IsTrue();
        await Assert.That(effective.Constraints["rs.color"].DefaultValue.GetString()).IsEqualTo("blue");
        await Assert.That(effective.Constraints["rs.color"].EnumValues.Count).IsEqualTo(1);
        await Assert.That(effective.Constraints["rs.color"].EnumValues[0].GetString()).IsEqualTo("blue");
        await Assert.That(effective.Constraints["rs.color"].EqualsAttribute).IsEqualTo("expected");
        await Assert.That(effective.Constraints["rs.payload['extra-name']"].AttributePath[1]).IsEqualTo("extra-name");
        await Assert.That(effective.Constraints["rs.payload['extra-name']"].DefaultValue.GetString()).IsEqualTo("new");
        await Assert.That(group.Constraints["rs.color"].DefaultValue.GetString()).IsEqualTo("red");
        await Assert.That(group.Constraints.Count).IsEqualTo(1);
    }

    [Test]
    public async Task InstanceConstraintsPreserveImportedResourceIdentity()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{
              "origin":{"singular":"origin","resources":{"rs":{"singular":"r","attributes":{"color":"string"}}}},
              "mirror":{"singular":"mirror","ximportresources":["/origin/rs"]}
            }}
            """));
        var resource = model.Groups["origin"].Resources["rs"];
        var constraints = RegistryJson.Parse("""{"rs.color":{"enum":["red"]}}""");
        var effective = RegistryMetadataValidator.ApplyGroupInstanceConstraints(model.Groups["mirror"], constraints.RootElement);

        await Assert.That(ReferenceEquals(effective.Resources["rs"], resource)).IsTrue();
        RegistryMetadataValidator.ValidateGroupConstraints(
            RegistryJson.Parse("""{"color":"red"}"""), effective, resource, RegistryJson.Parse("{}").RootElement);
        var error = TestErrors.Capture(() => RegistryMetadataValidator.ValidateGroupConstraints(
            RegistryJson.Parse("""{"color":"blue"}"""), effective, resource, RegistryJson.Parse("{}").RootElement));
        await Assert.That(error.Code).IsEqualTo("constraint_failure");
    }

    [Test]
    [Arguments("""{"rs.color":{"default":null,"enum":null,"equals":null}}""")]
    [Arguments("""{"rs.color":{"enum":[],"equals":""}}""")]
    [Arguments("""{"rs.color":{}}""")]
    public async Task AbsentOrEmptyInstanceAspectsPreserveGroupTypeConstraints(string input)
    {
        var group = InstanceConstraintGroup();
        var effective = RegistryMetadataValidator.ApplyGroupInstanceConstraints(group, RegistryJson.Parse(input).RootElement);
        var constraint = effective.Constraints["rs.color"];

        await Assert.That(constraint.DefaultValue.GetString()).IsEqualTo("red");
        await Assert.That(constraint.EnumValues.Count).IsEqualTo(2);
        await Assert.That(constraint.EnumValues[0].GetString()).IsEqualTo("red");
        await Assert.That(constraint.EnumValues[1].GetString()).IsEqualTo("blue");
        await Assert.That(constraint.EqualsAttribute).IsEqualTo("expected");
    }

    [Test]
    [Arguments("""{"rs.color":{"enum":["green"]}}""")]
    [Arguments("""{"rs.color":{"default":"green"}}""")]
    [Arguments("""{"rs.color":{"enum":["blue"]}}""")]
    [Arguments("""{"rs.color":{"equals":"other"}}""")]
    [Arguments("""{"rs.color":{"enum":"blue"}}""")]
    [Arguments("""{"rs.color":{"unknown":null}}""")]
    [Arguments("""{"rs.missing":{}}""")]
    [Arguments("""{"missing.color":{}}""")]
    [Arguments("""{"rs.color":null}""")]
    [Arguments("""{"rs['color']":{"enum":["green"]}}""")]
    [Arguments("""{"['rs']['color']":{"default":"green"}}""")]
    [Arguments("""{"rs[\"color\"]":{"equals":"other"}}""")]
    public async Task InvalidInstanceConstraintsCannotWidenOrReplaceTheGroupType(string input)
    {
        var error = TestErrors.Capture(() => RegistryMetadataValidator.ApplyGroupInstanceConstraints(
            InstanceConstraintGroup(), RegistryJson.Parse(input).RootElement));
        await Assert.That(error.Code).IsEqualTo("model_error");
    }

    [Test]
    [Arguments("""{"rs.color":{},"rs['color']":{}}""", "/constraints/rs['color']")]
    [Arguments("""{"['rs'].payload[\"extra-name\"]":{},"rs.payload['extra-name']":{}}""",
        "/constraints/rs.payload['extra-name']")]
    public async Task InstanceConstraintKeysThatResolveToTheSameAttributeAreRejected(string input, string expectedPath)
    {
        var error = TestErrors.Capture(() => RegistryMetadataValidator.ApplyGroupInstanceConstraints(
            InstanceConstraintGroup(), RegistryJson.Parse(input).RootElement));

        await Assert.That(error.Code).IsEqualTo("model_error");
        await Assert.That(error.Path).IsEqualTo(expectedPath);
        await Assert.That(error.Message).IsEqualTo("Another constraint already references this attribute.");
    }

    [Test]
    public async Task InstanceConstraintsReplaceTheGroupTypeConstraintForAnySpelling()
    {
        var group = InstanceConstraintGroup();
        var resource = group.Resources["rs"];
        var effective = RegistryMetadataValidator.ApplyGroupInstanceConstraints(group,
            RegistryJson.Parse("""{"['rs']['color']":{"enum":["red"]}}""").RootElement);
        var constraint = effective.Constraints["['rs']['color']"];

        await Assert.That(effective.Constraints.Count).IsEqualTo(1);
        await Assert.That(effective.Constraints.ContainsKey("rs.color")).IsFalse();
        await Assert.That(constraint.DefaultValue.GetString()).IsEqualTo("red");
        await Assert.That(constraint.EnumValues.Count).IsEqualTo(1);
        await Assert.That(constraint.EnumValues[0].GetString()).IsEqualTo("red");
        await Assert.That(constraint.EqualsAttribute).IsEqualTo("expected");
        var error = TestErrors.Capture(() => RegistryMetadataValidator.ValidateGroupConstraints(
            RegistryJson.Parse("""{"color":"blue"}"""), effective, resource,
            RegistryJson.Parse("""{"expected":"blue"}""").RootElement));
        await Assert.That(error.Code).IsEqualTo("constraint_failure");
    }

    [Test]
    [Arguments("files.kind")]
    [Arguments("files['kind']")]
    public async Task RetainedClientInputUsesTheGroupConstraintDefaultForAnySpelling(string constraint)
    {
        var group = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","constraints":{"KEY":{"default":"counter"}},
              "resources":{"files":{"singular":"file","attributes":{
                "kind":{"type":"string","required":true,"default":"text","ifvalues":{
                  "text":{"siblingattributes":{"reading":{"type":"string"}}},
                  "counter":{"siblingattributes":{"reading":{"type":"integer"}}}
                }}
              }}}}}}
            """.Replace("KEY", constraint, StringComparison.Ordinal))).Groups["teams"];
        var resource = group.Resources["files"];
        var definitions = new Dictionary<string, RegistryAttributeDefinition>(StringComparer.Ordinal)
        {
            ["kind"] = resource.Attributes["kind"]
        };

        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"reading":42}"""), definitions,
            new()
            {
                Mode = RegistryMetadataMode.ClientInput,
                Group = group,
                Resource = resource,
                RetainedMetadata = RegistryJson.Parse("{}").RootElement
            });

        await Assert.That(result.Metadata.RootElement.GetProperty("reading").GetInt32()).IsEqualTo(42);
    }

    [Test]
    public async Task InstanceConstraintWorkBudgetIsInclusiveAndCancellationIsObserved()
    {
        var group = InstanceConstraintGroup();
        var instance = RegistryJson.Parse("""{"rs.color":{"default":"blue","enum":["blue"]}}""");
        long work = 0;
        var effective = RegistryMetadataValidator.ApplyGroupInstanceConstraints(group, instance.RootElement,
            chargeWork: count => work += count);
        await Assert.That(effective.Constraints["rs.color"].DefaultValue.GetString()).IsEqualTo("blue");
        await Assert.That(work > 1).IsTrue();
        var exact = new RegistryJsonLimits { MaxNodes = checked((int)work) };
        var atLimit = RegistryMetadataValidator.ApplyGroupInstanceConstraints(group, instance.RootElement, exact);
        await Assert.That(atLimit.Constraints["rs.color"].EnumValues.Count).IsEqualTo(1);
        var below = exact with { MaxNodes = exact.MaxNodes - 1 };
        await Assert.That(TestErrors.Capture(() => RegistryMetadataValidator.ApplyGroupInstanceConstraints(
            group, instance.RootElement, below)).Code).IsEqualTo("node_limit");

        using var cancellation = new CancellationTokenSource();
        await Assert.That(() => RegistryMetadataValidator.ApplyGroupInstanceConstraints(group, instance.RootElement,
            chargeWork: _ => cancellation.Cancel(), cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task InstanceConstraintWorkCountsOnlyEnumComparisonsActuallyMade()
    {
        static RegistryGroupDefinition Group(bool strict) => RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r",
              "attributes":{"color":{"type":"string","strict":STRICT,"enum":["first","other","third"]}}
            }}}}}
            """.Replace("STRICT", strict ? "true" : "false", StringComparison.Ordinal))).Groups["gs"];
        static long Work(RegistryGroupDefinition group, string value)
        {
            long work = 0;
            var input = RegistryJson.Parse("{\"rs.color\":{\"default\":\"" + value + "\"}}");
            RegistryMetadataValidator.ApplyGroupInstanceConstraints(group, input.RootElement, chargeWork: count => work += count);
            return work;
        }

        var first = Work(Group(strict: true), "first");
        var third = Work(Group(strict: true), "third");
        var advisory = Work(Group(strict: false), "first");

        await Assert.That(third).IsEqualTo(first + 30);
        await Assert.That(advisory).IsEqualTo(first - 15);
    }

    private static RegistryGroupDefinition InstanceConstraintGroup() => RegistryModel.Compile(RegistryJson.Parse("""
        {"groups":{"gs":{"singular":"g","attributes":{"expected":"string","other":"string"},
          "constraints":{"rs.color":{"default":"red","enum":["red","blue"],"equals":"expected"}},
          "resources":{"rs":{"singular":"r","attributes":{
            "color":{"type":"string","enum":["red","blue","green"],"required":true,"default":"red"},
            "payload":{"type":"object","namecharset":"extended","attributes":{"extra-name":"string"}}
          }}}
        }}}
        """)).Groups["gs"];
}
