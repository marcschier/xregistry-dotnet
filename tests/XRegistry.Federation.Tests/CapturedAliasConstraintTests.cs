// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class CapturedAliasConstraintTests
{
    [Test]
    [Arguments("type-enum", true)]
    [Arguments("type-enum", false)]
    [Arguments("instance-enum", true)]
    [Arguments("instance-enum", false)]
    [Arguments("type-equals", true)]
    [Arguments("type-equals", false)]
    [Arguments("instance-equals", true)]
    [Arguments("instance-equals", false)]
    public async Task CapturedAliasChecksEveryTargetVersionAgainstTheReferringGroup(string kind, bool agrees)
    {
        var fixture = new Fixture();
        fixture.ReferringGroup["expected"] = "red";
        var constraint = kind.EndsWith("-enum", StringComparison.Ordinal)
            ? JsonNode.Parse("""{"things.stable":{"enum":["red"]}}""")
            : JsonNode.Parse("""{"things.stable":{"equals":"expected"}}""");
        if (kind.StartsWith("type-", StringComparison.Ordinal))
        {
            fixture.ReferringDefinition["constraints"] = constraint;
        }
        else
        {
            fixture.ReferringGroup["constraints"] = constraint;
        }
        fixture.Versions["2.0.0"]!["stable"] = agrees ? "red" : "blue";

        if (!agrees)
        {
            var error = await Check.Error(() => fixture.Open(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/stable");
            return;
        }

        var bytes = fixture.Bytes();
        var source = fixture.Open(bytes);
        var selected = await source.ReadAsync(new(FederationOperation.Document, Fixture.Alias));
        await Assert.That(selected.SelectedXid).IsEqualTo(Fixture.Target + "/versions/1.0.0");
        await Assert.That(await DirectoryMappingTests.ReadHex(selected.Document!))
            .IsEqualTo(Convert.ToHexString(Fixture.First));
        await Assert.That(source.GetExactRegistryBytes().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("alias", true)]
    [Arguments("a", false)]
    public async Task CapturedAliasConstraintUsesProjectedResourceIdentity(string expected, bool agrees)
    {
        var fixture = new Fixture();
        fixture.ReferringDefinition["constraints"] = new JsonObject
        {
            ["things.thingmodelid"] = new JsonObject { ["enum"] = new JsonArray(expected) }
        };

        if (!agrees)
        {
            var error = await Check.Error(() => fixture.Open(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/thingmodelid");
            return;
        }

        var source = fixture.Open();
        var result = await source.ReadAsync(new(FederationOperation.Document, Fixture.Alias));
        await Assert.That(result.SelectedXid).IsEqualTo(Fixture.Target + "/versions/1.0.0");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CapturedAliasConstraintUsesProjectedVersionXids(bool agrees)
    {
        var fixture = new Fixture();
        var resource = agrees ? Fixture.Alias : Fixture.Target;
        fixture.ReferringDefinition["constraints"] = new JsonObject
        {
            ["things.xid"] = new JsonObject
            {
                ["enum"] = new JsonArray(resource + "/versions/1.0.0", resource + "/versions/2.0.0")
            }
        };

        if (!agrees)
        {
            var error = await Check.Error(() => fixture.Open(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/xid");
            return;
        }

        var bytes = fixture.Bytes();
        var source = fixture.Open(bytes);
        var result = await source.ReadAsync(new(FederationOperation.Document, Fixture.Alias));
        await Assert.That(result.SelectedXid).IsEqualTo(Fixture.Target + "/versions/1.0.0");
        await Assert.That(source.GetExactRegistryBytes().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("type")]
    [Arguments("instance")]
    public async Task CapturedAliasDoesNotApplyReferringDefaultsToTargetVersions(string scope)
    {
        var fixture = new Fixture();
        var constraints = JsonNode.Parse("""{"things.region":{"default":"west"}}""");
        if (scope == "type") { fixture.ReferringDefinition["constraints"] = constraints; }
        else { fixture.ReferringGroup["constraints"] = constraints; }

        var source = fixture.Open();
        var selected = await source.ReadAsync(new(FederationOperation.Document, Fixture.Alias));
        var version = await source.ReadAsync(new(FederationOperation.Entity, Fixture.Target + "/versions/1.0.0"));

        await Assert.That(selected.SelectedXid).IsEqualTo(Fixture.Target + "/versions/1.0.0");
        await Assert.That(version.Metadata.GetProperty("entity").TryGetProperty("region", out _)).IsFalse();
    }

    [Test]
    [Arguments("type")]
    [Arguments("instance")]
    public async Task CapturedAliasDoesNotUseReferringDefaultsToSatisfyEquals(string scope)
    {
        var fixture = new Fixture();
        fixture.ReferringGroup["expected"] = "west";
        var constraints = JsonNode.Parse("""{"things.region":{"default":"west","equals":"expected"}}""");
        if (scope == "type") { fixture.ReferringDefinition["constraints"] = constraints; }
        else { fixture.ReferringGroup["constraints"] = constraints; }

        var error = await Check.Error(() => fixture.Open(), FederationErrorCode.InvalidPackage);
        await CheckConstraint(error, "/region");
    }

    [Test]
    [Arguments("formatvalidated", "boolean", "true")]
    [Arguments("compatibilityvalidated", "boolean", "false")]
    [Arguments("formatvalidatedreason", "string", "\"reason\"")]
    [Arguments("compatibilityvalidatedreason", "string", "\"reason\"")]
    public async Task CapturedAliasDoesNotInferUnavailableValidationFields(
        string field, string type, string expected)
    {
        var fixture = new Fixture();
        fixture.ReferringDefinition["attributes"] = JsonNode.Parse("{\"expected\":\"" + type + "\"}");
        fixture.ReferringDefinition["constraints"] =
            JsonNode.Parse("{\"things." + field + "\":{\"equals\":\"expected\"}}");
        fixture.ReferringGroup["expected"] = JsonNode.Parse(expected);

        var bytes = fixture.Bytes();
        var source = fixture.Open(bytes);
        var selected = await source.ReadAsync(new(FederationOperation.Document, Fixture.Alias));

        await Assert.That(selected.SelectedXid).IsEqualTo(Fixture.Target + "/versions/1.0.0");
        await Assert.That(source.GetExactRegistryBytes().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments(false, 1, true)]
    [Arguments(true, 1, true)]
    [Arguments(false, 2, false)]
    [Arguments(true, 2, false)]
    public async Task CapturedAliasEqualsUsesReferringGroupMembershipWhenCountIsOmitted(
        bool omitted, int observed, bool agrees)
    {
        var fixture = new Fixture();
        fixture.ResourceDefinition["attributes"]!["observed"] = "uinteger";
        fixture.ReferringGroup["constraints"] = JsonNode.Parse("""{"things.observed":{"equals":"thingscount"}}""");
        if (omitted) { fixture.ReferringGroup.AsObject().Remove("thingscount"); }
        fixture.Versions["1.0.0"]!["observed"] = observed;
        fixture.Versions["2.0.0"]!["observed"] = observed;

        if (!agrees)
        {
            var error = await Check.Error(() => fixture.Open(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/observed");
            return;
        }

        var bytes = fixture.Bytes();
        var source = fixture.Open(bytes);
        var selected = await source.ReadAsync(new(FederationOperation.Document, Fixture.Alias));
        await Assert.That(selected.SelectedXid).IsEqualTo(Fixture.Target + "/versions/1.0.0");
        await Assert.That(source.GetExactRegistryBytes().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("dangling")]
    [Arguments("second-hop")]
    public async Task CapturedConstraintsDoNotResolveDanglingOrSecondHopAliases(string kind)
    {
        var fixture = new Fixture();
        fixture.ReferringGroup["constraints"] = JsonNode.Parse("""{"things.stable":{"enum":["red"]}}""");
        var target = Fixture.Target + "-missing";
        if (kind == "second-hop")
        {
            target = "/sets/team/things/chain";
            fixture.OwnerGroup["things"]!["chain"] = Fixture.AliasEntity(target, "chain", Fixture.Target);
            fixture.OwnerGroup["thingscount"] = 2;
        }
        fixture.ReferringGroup["things"]!["alias"]!["meta"]!["xref"] = target;

        var source = fixture.Open();
        var metadata = await source.ReadAsync(new(FederationOperation.Entity, Fixture.Alias));
        await Assert.That(metadata.Metadata.GetProperty("entity").GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo(target);
        await Check.Error(() => source.ReadAsync(new(FederationOperation.Document, Fixture.Alias)).AsTask(),
            FederationErrorCode.NotFound);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task CapturedAliasConstraintsShareAnInclusiveWorkBudget(int delta)
    {
        var fixture = new Fixture();
        fixture.ReferringGroup["constraints"] = JsonNode.Parse("""{"things.stable":{"enum":["red"]}}""");
        var baseline = new FederationReadBudget();
        _ = fixture.Open(budget: baseline);
        var budget = new FederationReadBudget(new(maxWork: baseline.Work + delta));

        if (delta < 0)
        {
            await Check.Error(() => fixture.Open(budget: budget), FederationErrorCode.LimitExceeded);
            return;
        }

        _ = fixture.Open(budget: budget);
        await Assert.That(budget.Work).IsEqualTo(baseline.Work);
    }

    private static async Task CheckConstraint(FederationException error, string path)
    {
        await Assert.That(error.Diagnostic).IsEqualTo("constraint_failure");
        var cause = error.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Group constraint diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo(path);
    }

    private sealed class Fixture
    {
        internal const string Target = "/sets/team/things/a";
        internal const string Alias = "/copies/archive/things/alias";
        private const string Timestamp = "2025-01-02T03:04:05Z";
        internal static readonly byte[] First = "{\"value\":1}\n"u8.ToArray();
        private static readonly byte[] Second = "{\"value\":2}\n"u8.ToArray();
        private readonly JsonObject _modelSource = JsonNode.Parse("""
            {
              "groups": {
                "sets": {
                  "singular": "set",
                  "resources": {
                    "things": {
                      "singular": "thingmodel",
                      "versionmode": "semver",
                      "singleversionroot": true,
                      "attributes": {
                        "stable": { "type": "string", "enum": ["red", "blue", "green"] },
                        "region": "string"
                      }
                    }
                  }
                },
                "copies": {
                  "singular": "copy",
                  "attributes": { "expected": "string" },
                  "ximportresources": ["/sets/things"]
                }
              }
            }
            """)!.AsObject();
        private readonly JsonObject _root;
        private readonly Dictionary<string, FederationDocument> _documents = new(StringComparer.Ordinal)
        {
            [Target + "/versions/1.0.0"] = new(First, "application/json"),
            [Target + "/versions/2.0.0"] = new(Second, "application/json")
        };

        internal Fixture()
        {
            _root = new JsonObject
            {
                ["registryid"] = "captured",
                ["specversion"] = "1.0-rc4",
                ["xid"] = "/",
                ["self"] = "#",
                ["epoch"] = 1,
                ["createdat"] = Timestamp,
                ["modifiedat"] = Timestamp,
                ["capabilities"] = JsonNode.Parse("""
                    {"available":{"entities":{"mutable":false},"model":{"mutable":false},"capabilities":{"mutable":false}},
                    "federation":{"resolution":"producer"}}
                    """),
                ["setscount"] = 1,
                ["setsurl"] = "#/sets",
                ["sets"] = new JsonObject
                {
                    ["team"] = new JsonObject
                    {
                        ["setid"] = "team",
                        ["xid"] = "/sets/team",
                        ["self"] = "#/sets/team",
                        ["epoch"] = 1,
                        ["createdat"] = Timestamp,
                        ["modifiedat"] = Timestamp,
                        ["thingscount"] = 1,
                        ["thingsurl"] = "#/sets/team/things",
                        ["things"] = new JsonObject
                        {
                            ["a"] = new JsonObject
                            {
                                ["thingmodelid"] = "a",
                                ["xid"] = Target,
                                ["self"] = "#" + Target,
                                ["metaurl"] = "#" + Target + "/meta",
                                ["meta"] = new JsonObject
                                {
                                    ["thingmodelid"] = "a",
                                    ["xid"] = Target + "/meta",
                                    ["self"] = "#" + Target + "/meta",
                                    ["epoch"] = 1,
                                    ["createdat"] = Timestamp,
                                    ["modifiedat"] = Timestamp,
                                    ["readonly"] = false,
                                    ["defaultversionid"] = "1.0.0",
                                    ["defaultversionsticky"] = true,
                                    ["defaultversionurl"] = "#" + Target + "/versions/1.0.0"
                                },
                                ["versionscount"] = 2,
                                ["versionsurl"] = "#" + Target + "/versions",
                                ["versions"] = new JsonObject
                                {
                                    ["1.0.0"] = Version("1.0.0"),
                                    ["2.0.0"] = Version("2.0.0")
                                }
                            }
                        }
                    }
                },
                ["copiescount"] = 1,
                ["copiesurl"] = "#/copies",
                ["copies"] = new JsonObject
                {
                    ["archive"] = new JsonObject
                    {
                        ["copyid"] = "archive",
                        ["xid"] = "/copies/archive",
                        ["self"] = "#/copies/archive",
                        ["epoch"] = 1,
                        ["createdat"] = Timestamp,
                        ["modifiedat"] = Timestamp,
                        ["thingscount"] = 1,
                        ["thingsurl"] = "#/copies/archive/things",
                        ["things"] = new JsonObject { ["alias"] = AliasEntity(Alias, "alias", Target) }
                    }
                }
            };
        }

        internal JsonNode ReferringDefinition => _modelSource["groups"]!["copies"]!;
        internal JsonNode ResourceDefinition => _modelSource["groups"]!["sets"]!["resources"]!["things"]!;
        internal JsonNode ReferringGroup => _root["copies"]!["archive"]!;
        internal JsonNode OwnerGroup => _root["sets"]!["team"]!;
        internal JsonNode Versions => OwnerGroup["things"]!["a"]!["versions"]!;

        internal byte[] Bytes()
        {
            _root["modelsource"] = _modelSource.DeepClone();
            return Encoding.UTF8.GetBytes(_root.ToJsonString());
        }

        internal CapturedRegistryReadSource Open(byte[]? bytes = null, FederationReadBudget? budget = null)
        {
            var model = RegistryModel.Compile(RegistryJson.Parse(_modelSource.ToJsonString()));
            return new(bytes ?? Bytes(), model, new("capture", "urn:test:snapshot", "snapshot-1", true),
                _documents, budget);
        }

        internal static JsonObject AliasEntity(string xid, string id, string target) => new()
        {
            ["thingmodelid"] = id,
            ["xid"] = xid,
            ["self"] = "#" + xid,
            ["metaurl"] = "#" + xid + "/meta",
            ["meta"] = new JsonObject
            {
                ["thingmodelid"] = id,
                ["xid"] = xid + "/meta",
                ["self"] = "#" + xid + "/meta",
                ["xref"] = target
            }
        };

        private static JsonObject Version(string id) => new()
        {
            ["thingmodelid"] = "a",
            ["versionid"] = id,
            ["xid"] = Target + "/versions/" + id,
            ["self"] = "#" + Target + "/versions/" + id,
            ["isdefault"] = id == "1.0.0",
            ["ancestorid"] = "1.0.0",
            ["stable"] = "red",
            ["epoch"] = 1,
            ["createdat"] = Timestamp,
            ["modifiedat"] = Timestamp
        };
    }
}
