// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciAliasConstraintTests
{
    private const string Alias = "/imports/shared/files/alias";
    private const string Target = OciDocumentTests.Sample;
    private const string SecondDocument = "blobs/sha256/e562cc019db9f5cb554d77b7cdd6b0e0640c1fd7a045e36b1b164879a24ac87d";

    [Test]
    [Arguments("type-enum", true)]
    [Arguments("type-enum", false)]
    [Arguments("instance-enum", true)]
    [Arguments("instance-enum", false)]
    [Arguments("type-equals", true)]
    [Arguments("type-equals", false)]
    [Arguments("instance-equals", true)]
    [Arguments("instance-equals", false)]
    public async Task SelectedAliasVersionHonorsReferringGroupConstraintsWithoutReadingSiblings(
        string kind, bool agrees)
    {
        var (tree, firstVersionConfig, _) = ConstrainedTree(kind, agrees);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var request = new FederationReadRequest(FederationOperation.Document, Alias + "/versions/v2");

        if (!agrees)
        {
            var error = await Check.Error(() => snapshot.ReadAsync(request).AsTask(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/site");
            await Assert.That(tree.Reads.Contains(SecondDocument)).IsFalse();
        }
        else
        {
            var result = await snapshot.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(Target + "/versions/v2");
            await Assert.That(Encoding.UTF8.GetString(await Check.Bytes(result.Document!)))
                .IsEqualTo("{\"type\":\"number\"}\n");
        }
        await Assert.That(tree.Reads.Contains(firstVersionConfig)).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ExhaustiveValidationChecksEveryVersionAgainstTheReferringGroup(bool agrees)
    {
        var (tree, _, _) = ConstrainedTree("instance-enum", agrees);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");

        if (!agrees)
        {
            var error = await Check.Error(() => snapshot.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/site");
            return;
        }

        var validation = await snapshot.ValidateAsync();
        await Assert.That(validation.Configs).IsGreaterThan(0);
    }

    [Test]
    [Arguments("alias", true)]
    [Arguments("sample", false)]
    public async Task AliasConstraintUsesProjectedResourceIdentity(string expected, bool agrees)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media == GraphFixture.Config && record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                var source = record["modelresolved"]!;
                source["groups"]!["imports"]!["constraints"] =
                    new JsonObject { ["files.fileid"] = new JsonObject { ["enum"] = new JsonArray(expected) } };
                SetModel(record, source);
            }
            return GraphFixture.Encode(record);
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");

        if (!agrees)
        {
            var error = await Check.Error(() => snapshot.ReadAsync(new(FederationOperation.Document, Alias)).AsTask(),
                FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/fileid");
            await Assert.That(tree.Reads.Contains("blobs/sha256/85803e087e684bdab3e5d6c2dd1af627da83382db625be9a42aea3d4d06539be"))
                .IsFalse();
            return;
        }

        var selected = await snapshot.ReadAsync(new(FederationOperation.Document, Alias));
        await Assert.That(selected.SelectedXid).IsEqualTo(Target + "/versions/v1");
        await Assert.That(Encoding.UTF8.GetString(await Check.Bytes(selected.Document!)))
            .IsEqualTo("{\"type\":\"string\"}\n");
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task AliasConstraintUsesProjectedVersionXid(bool agrees, bool explicitVersion)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media == GraphFixture.Config && record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                var source = record["modelresolved"]!;
                var resource = agrees ? Alias : Target;
                source["groups"]!["imports"]!["constraints"] = new JsonObject
                {
                    ["files.xid"] = new JsonObject
                    {
                        ["enum"] = new JsonArray(resource + "/versions/v1", resource + "/versions/v2")
                    }
                };
                SetModel(record, source);
            }
            return GraphFixture.Encode(record);
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var request = new FederationReadRequest(FederationOperation.Document,
            Alias + (explicitVersion ? "/versions/v2" : ""));

        if (!agrees)
        {
            var error = await Check.Error(() => snapshot.ReadAsync(request).AsTask(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/xid");
            await Assert.That(tree.Reads.Contains(explicitVersion ? SecondDocument :
                "blobs/sha256/85803e087e684bdab3e5d6c2dd1af627da83382db625be9a42aea3d4d06539be")).IsFalse();
            return;
        }

        var selected = await snapshot.ReadAsync(request);
        await Assert.That(selected.SelectedXid).IsEqualTo(Target + (explicitVersion ? "/versions/v2" : "/versions/v1"));
    }

    [Test]
    [Arguments("type")]
    [Arguments("instance")]
    public async Task ReferringGroupDefaultDoesNotChangeTheTargetVersion(string scope)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media != GraphFixture.Config) { return GraphFixture.Encode(record); }
            var xid = record["entity"]!["xid"]!.GetValue<string>();
            if (xid == "/")
            {
                var source = record["modelresolved"]!;
                source["groups"]!["dirs"]!["resources"]!["files"]!["attributes"]!["region"] = "string";
                if (scope == "type")
                {
                    source["groups"]!["imports"]!["constraints"] =
                        JsonNode.Parse("""{"files.region":{"default":"west"}}""");
                }
                SetModel(record, source);
            }
            else if (xid == "/imports/shared" && scope == "instance")
            {
                record["entity"]!["constraints"] =
                    JsonNode.Parse("""{"files.region":{"default":"west"}}""");
            }
            return GraphFixture.Encode(record);
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");

        var selected = await snapshot.ReadAsync(new(FederationOperation.Document, Alias));
        await Assert.That(selected.SelectedXid).IsEqualTo(Target + "/versions/v1");
        var target = await snapshot.ReadAsync(new(FederationOperation.Entity, Target + "/versions/v1"));
        await Assert.That(target.Value.TryGetProperty("region", out _)).IsFalse();
    }

    [Test]
    [Arguments("type")]
    [Arguments("instance")]
    public async Task ReferringDefaultCannotSatisfyAnAliasEqualsConstraint(string scope)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media != GraphFixture.Config) { return GraphFixture.Encode(record); }
            var xid = record["entity"]!["xid"]!.GetValue<string>();
            if (xid == "/")
            {
                var source = record["modelresolved"]!;
                source["groups"]!["dirs"]!["resources"]!["files"]!["attributes"]!["region"] = "string";
                source["groups"]!["imports"]!["attributes"] = JsonNode.Parse("""{"expected":"string"}""");
                if (scope == "type")
                {
                    source["groups"]!["imports"]!["constraints"] =
                        JsonNode.Parse("""{"files.region":{"default":"west","equals":"expected"}}""");
                }
                SetModel(record, source);
            }
            else if (xid == "/imports/shared")
            {
                record["entity"]!["expected"] = "west";
                if (scope == "instance")
                {
                    record["entity"]!["constraints"] =
                        JsonNode.Parse("""{"files.region":{"default":"west","equals":"expected"}}""");
                }
            }
            return GraphFixture.Encode(record);
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");

        var error = await Check.Error(() => snapshot.ReadAsync(new(FederationOperation.Document, Alias)).AsTask(),
            FederationErrorCode.InvalidPackage);
        await CheckConstraint(error, "/region");
        await Assert.That(tree.Reads.Contains("blobs/sha256/85803e087e684bdab3e5d6c2dd1af627da83382db625be9a42aea3d4d06539be"))
            .IsFalse();
    }

    [Test]
    [Arguments("/dirs/main/files/alias")]
    [Arguments("/dirs/main/files/missing")]
    public async Task ConstraintsDoNotFollowSecondHopOrDanglingTargets(string target)
    {
        var (tree, firstVersionConfig, _) = ConstrainedTree("instance-enum", false);
        GraphFixture.Record(tree, Alias + "/meta", record => record["entity"]!["xref"] = target);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");

        await Check.Error(() => snapshot.ReadAsync(new(FederationOperation.Document, Alias)).AsTask(),
            FederationErrorCode.NotFound);
        await Assert.That(tree.Reads.Contains(firstVersionConfig)).IsFalse();
        await Assert.That(tree.Reads.Contains(SecondDocument)).IsFalse();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task AliasConstraintValidationUsesTheSharedInclusiveWorkBudget(int delta)
    {
        var baseline = new FederationReadBudget();
        await using (var snapshot = await OciSnapshot.OpenLayoutAsync(ConstrainedTree("instance-enum", true).Tree,
            "offline", baseline))
        {
            await snapshot.ReadAsync(new(FederationOperation.Document, Alias + "/versions/v2"));
        }

        var budget = new FederationReadBudget(new(maxWork: baseline.Work + delta));
        if (delta < 0)
        {
            await Check.Error(async () =>
            {
                await using var snapshot = await OciSnapshot.OpenLayoutAsync(ConstrainedTree("instance-enum", true).Tree,
                    "offline", budget);
                await snapshot.ReadAsync(new(FederationOperation.Document, Alias + "/versions/v2"));
            }, FederationErrorCode.LimitExceeded);
            return;
        }

        await using var exact = await OciSnapshot.OpenLayoutAsync(ConstrainedTree("instance-enum", true).Tree,
            "offline", budget);
        var selected = await exact.ReadAsync(new(FederationOperation.Document, Alias + "/versions/v2"));
        await Assert.That(selected.SelectedXid).IsEqualTo(Target + "/versions/v2");
        await Assert.That(budget.Work).IsEqualTo(baseline.Work);
    }

    [Test]
    public async Task CancellationWhileReadingAliasVersionStopsBeforeDocumentAcquisition()
    {
        var (tree, _, secondVersionConfig) = ConstrainedTree("instance-enum", true);
        using var cancellation = new CancellationTokenSource();
        tree.BeforeRead = (path, _) =>
        {
            if (path == secondVersionConfig) { cancellation.Cancel(); }
            return ValueTask.CompletedTask;
        };
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");

        await Assert.That(async () => await snapshot.ReadAsync(
            new(FederationOperation.Document, Alias + "/versions/v2"), cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(tree.Reads.Contains(SecondDocument)).IsFalse();
    }

    private static (MemoryLayout Tree, string FirstVersionConfig, string SecondVersionConfig) ConstrainedTree(
        string kind, bool agrees)
    {
        var tree = MemoryLayout.Load();
        string? firstVersionConfig = null;
        string? secondVersionConfig = null;
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media != GraphFixture.Config) { return GraphFixture.Encode(record); }
            var xid = record["entity"]!["xid"]!.GetValue<string>();
            if (xid == "/")
            {
                var source = record["modelresolved"]!;
                source["groups"]!["dirs"]!["resources"]!["files"]!["attributes"]!["site"] = "string";
                var group = source["groups"]!["imports"]!;
                group["attributes"] = JsonNode.Parse("""{"expected":"string"}""");
                if (kind.StartsWith("type-", StringComparison.Ordinal)) { group["constraints"] = Constraint(kind); }
                SetModel(record, source);
            }
            else if (xid == "/imports/shared")
            {
                record["entity"]!["expected"] = "east";
                if (kind.StartsWith("instance-", StringComparison.Ordinal))
                {
                    record["entity"]!["constraints"] = Constraint(kind);
                }
            }
            else if (xid == Target + "/versions/v1")
            {
                record["entity"]!["site"] = "east";
            }
            else if (xid == Target + "/versions/v2")
            {
                record["entity"]!["site"] = agrees ? "east" : "west";
            }

            var bytes = GraphFixture.Encode(record);
            if (xid == Target + "/versions/v1") { firstVersionConfig = "blobs/sha256/" + GraphFixture.Hash(bytes)[7..]; }
            if (xid == Target + "/versions/v2") { secondVersionConfig = "blobs/sha256/" + GraphFixture.Hash(bytes)[7..]; }
            return bytes;
        });
        return (tree,
            firstVersionConfig ?? throw new InvalidOperationException("The fixture has no first Version."),
            secondVersionConfig ?? throw new InvalidOperationException("The fixture has no second Version."));
    }

    private static JsonNode Constraint(string kind) => kind.EndsWith("-enum", StringComparison.Ordinal)
        ? JsonNode.Parse("""{"files.site":{"enum":["east"]}}""")!
        : JsonNode.Parse("""{"files.site":{"equals":"expected"}}""")!;

    private static async Task CheckConstraint(FederationException error, string path)
    {
        await Assert.That(error.Diagnostic).IsEqualTo("constraint_failure");
        var cause = error.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Group constraint diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo(path);
    }

    private static void SetModel(JsonObject record, JsonNode source)
    {
        record["entity"]!["modelsource"] = source.DeepClone();
        record["entity"]!["model"] = JsonNode.Parse(
            RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString())).EffectiveModel.RootElement.GetRawText());
    }
}
