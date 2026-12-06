// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingAliasConstraintTests
{
    private const string Alias = "/mirrors/local/assets/copy";
    private const string Target = "/documents/main/assets/item";

    [Test]
    [Arguments("type-enum", true, false)]
    [Arguments("type-enum", false, false)]
    [Arguments("instance-enum", true, false)]
    [Arguments("instance-enum", false, false)]
    [Arguments("type-equals", true, false)]
    [Arguments("type-equals", false, false)]
    [Arguments("instance-equals", true, false)]
    [Arguments("instance-equals", false, false)]
    [Arguments("type-enum", true, true)]
    [Arguments("type-enum", false, true)]
    [Arguments("instance-enum", true, true)]
    [Arguments("instance-enum", false, true)]
    [Arguments("type-equals", true, true)]
    [Arguments("type-equals", false, true)]
    [Arguments("instance-equals", true, true)]
    [Arguments("instance-equals", false, true)]
    public async Task SelectedAliasEnforcesReferringGroupConstraintsBeforeContent(
        string kind, bool agrees, bool label)
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/")
            {
                var group = record["entity"]!["modelsource"]!["groups"]!["mirrors"]!;
                group["attributes"] = JsonNode.Parse("""{"expected":"string"}""");
                if (kind.StartsWith("type-", StringComparison.Ordinal))
                {
                    group["constraints"] = Constraint(kind);
                }
            }
            else if (xid == "/mirrors/local")
            {
                record["entity"]!["expected"] = "primary";
                if (kind.StartsWith("instance-", StringComparison.Ordinal))
                {
                    record["entity"]!["constraints"] = Constraint(kind);
                }
            }
            else if (xid == Target + "/versions/v1")
            {
                record["entity"]!["purpose"] = agrees ? "primary" : "other";
            }
            else if (xid == Target + "/versions/v2")
            {
                record["entity"]!["purpose"] = "primary";
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var request = label
            ? new FederationReadRequest(FederationOperation.Collection, "/mirrors/local/assets", new("stage", "production"))
            : new FederationReadRequest(FederationOperation.Document, Alias);

        if (!agrees)
        {
            var error = await Check.Error(() => mapping.ReadAsync(request).AsTask(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/purpose");
            await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
            return;
        }

        var result = await mapping.ReadAsync(request);
        if (label)
        {
            await Assert.That(result.SelectedXid).IsEqualTo(Alias);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("meta").GetProperty("xref").GetString())
                .IsEqualTo(Target);
            await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
        }
        else
        {
            await Assert.That(result.SelectedXid).IsEqualTo(Target + "/versions/v1");
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!))
                .IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
        }
    }

    [Test]
    public async Task DirectoryAliasChecksConstraintsOnDeepMetadataWithoutReparsingIt()
    {
        var limits = new FederationReadLimits(maxJsonDepth: 96);
        const string version = Target + "/versions/v1";
        var deep = new string('[', 70) + "1.2300e+4" + new string(']', 70);
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/")
            {
                var groups = record["entity"]!["modelsource"]!["groups"]!;
                groups["mirrors"]!["constraints"] = JsonNode.Parse(
                    """{"assets.assetid":{"enum":["copy"]}}""");
                groups["documents"]!["resources"]!["assets"]!["attributes"]!["opaque"] = "any";
            }
            else if (xid == version)
            {
                record["entity"]!["opaque"] = JsonNode.Parse(deep, documentOptions: new() { MaxDepth = limits.MaxJsonDepth });
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree, new(limits));

        var selected = await mapping.ReadAsync(new(FederationOperation.Document, Alias));
        await Assert.That(selected.SelectedXid).IsEqualTo(version);
        var metadata = await mapping.ReadAsync(new(FederationOperation.Entity, version));
        await Assert.That(metadata.Metadata.GetProperty("entity").GetProperty("opaque").GetRawText()).IsEqualTo(deep);
    }

    [Test]
    [Arguments("copy", true)]
    [Arguments("item", false)]
    public async Task AliasConstraintUsesProjectedResourceIdentity(string expected, bool agrees)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                record["entity"]!["modelsource"]!["groups"]!["mirrors"]!["constraints"] =
                    new JsonObject { ["assets.assetid"] = new JsonObject { ["enum"] = new JsonArray(expected) } };
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        if (!agrees)
        {
            var error = await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document, Alias)).AsTask(),
                FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/assetid");
            await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
            return;
        }

        var selected = await mapping.ReadAsync(new(FederationOperation.Document, Alias));
        await Assert.That(selected.SelectedXid).IsEqualTo(Target + "/versions/v1");
        await Assert.That(await DirectoryMappingTests.ReadHex(selected.Document!))
            .IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task AliasConstraintUsesProjectedVersionXid(bool agrees, bool explicitVersion)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                var resource = agrees ? Alias : Target;
                record["entity"]!["modelsource"]!["groups"]!["mirrors"]!["constraints"] = new JsonObject
                {
                    ["assets.xid"] = new JsonObject
                    {
                        ["enum"] = new JsonArray(resource + "/versions/v1", resource + "/versions/v2")
                    }
                };
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var request = new FederationReadRequest(FederationOperation.Document,
            Alias + (explicitVersion ? "/versions/v2" : ""));

        if (!agrees)
        {
            var error = await Check.Error(() => mapping.ReadAsync(request).AsTask(), FederationErrorCode.InvalidPackage);
            await CheckConstraint(error, "/xid");
            await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
            return;
        }

        var selected = await mapping.ReadAsync(request);
        await Assert.That(selected.SelectedXid).IsEqualTo(Target + (explicitVersion ? "/versions/v2" : "/versions/v1"));
    }

    [Test]
    [Arguments("type")]
    [Arguments("instance")]
    public async Task ReferringGroupDefaultDoesNotChangeTheTargetVersion(string scope)
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/")
            {
                var groups = record["entity"]!["modelsource"]!["groups"]!;
                groups["documents"]!["resources"]!["assets"]!["attributes"]!["region"] = "string";
                if (scope == "type")
                {
                    groups["mirrors"]!["constraints"] =
                        JsonNode.Parse("""{"assets.region":{"default":"west"}}""");
                }
            }
            else if (xid == "/mirrors/local" && scope == "instance")
            {
                record["entity"]!["constraints"] =
                    JsonNode.Parse("""{"assets.region":{"default":"west"}}""");
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var selected = await mapping.ReadAsync(new(FederationOperation.Document, Alias));
        await Assert.That(selected.SelectedXid).IsEqualTo(Target + "/versions/v1");
        var target = await mapping.ReadAsync(new(FederationOperation.Entity, Target + "/versions/v1"));
        await Assert.That(target.Metadata.GetProperty("entity").TryGetProperty("region", out _)).IsFalse();
    }

    [Test]
    [Arguments("type")]
    [Arguments("instance")]
    public async Task ReferringDefaultCannotSatisfyAnAliasEqualsConstraint(string scope)
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/")
            {
                var groups = record["entity"]!["modelsource"]!["groups"]!;
                groups["documents"]!["resources"]!["assets"]!["attributes"]!["region"] = "string";
                groups["mirrors"]!["attributes"] = JsonNode.Parse("""{"expected":"string"}""");
                if (scope == "type")
                {
                    groups["mirrors"]!["constraints"] =
                        JsonNode.Parse("""{"assets.region":{"default":"west","equals":"expected"}}""");
                }
            }
            else if (xid == "/mirrors/local")
            {
                record["entity"]!["expected"] = "west";
                if (scope == "instance")
                {
                    record["entity"]!["constraints"] =
                        JsonNode.Parse("""{"assets.region":{"default":"west","equals":"expected"}}""");
                }
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var error = await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document, Alias)).AsTask(),
            FederationErrorCode.InvalidPackage);
        await CheckConstraint(error, "/region");
        await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task SelectedNondefaultAliasVersionIsCheckedBeforeReadingItsDocument()
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/mirrors/local")
            {
                record["entity"]!["constraints"] =
                    JsonNode.Parse("""{"assets.purpose":{"enum":["primary"]}}""");
            }
            else if (xid == Target + "/versions/v2")
            {
                record["entity"]!["purpose"] = "other";
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var error = await Check.Error(() => mapping.ReadAsync(
            new(FederationOperation.Document, Alias + "/versions/v2")).AsTask(), FederationErrorCode.InvalidPackage);
        await CheckConstraint(error, "/purpose");
        await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("chain")]
    [Arguments("dangling")]
    public async Task ConstraintsDoNotMakeDanglingOrSecondHopAliasesResolvable(string id)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/mirrors/local")
            {
                record["entity"]!["constraints"] =
                    JsonNode.Parse("""{"assets.purpose":{"enum":["primary"]}}""");
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document, "/mirrors/local/assets/" + id))
            .AsTask(), FederationErrorCode.NotFound);
        await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task AliasConstraintValidationUsesTheSharedInclusiveWorkBudget(int delta)
    {
        MemoryTreeReader Source() => Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/mirrors/local")
            {
                record["entity"]!["constraints"] =
                    JsonNode.Parse("""{"assets.purpose":{"enum":["primary"]}}""");
            }
            else if (xid == Target + "/versions/v2")
            {
                record["entity"]!["purpose"] = "primary";
            }
        });
        var baseline = new FederationReadBudget();
        await using (var mapping = await DirectoryMapping.OpenAsync(Source(), baseline))
        {
            await mapping.ReadAsync(new(FederationOperation.Document, Alias));
        }

        var budget = new FederationReadBudget(new(maxWork: baseline.Work + delta));
        if (delta < 0)
        {
            await Check.Error(async () =>
            {
                await using var mapping = await DirectoryMapping.OpenAsync(Source(), budget);
                await mapping.ReadAsync(new(FederationOperation.Document, Alias));
            }, FederationErrorCode.LimitExceeded);
            return;
        }

        await using var exact = await DirectoryMapping.OpenAsync(Source(), budget);
        var selected = await exact.ReadAsync(new(FederationOperation.Document, Alias));
        await Assert.That(selected.SelectedXid).IsEqualTo(Target + "/versions/v1");
        await Assert.That(budget.Work).IsEqualTo(baseline.Work);
    }

    [Test]
    public async Task CancellationWhileReadingAliasVersionStopsBeforeDocumentAcquisition()
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/mirrors/local")
            {
                record["entity"]!["constraints"] =
                    JsonNode.Parse("""{"assets.purpose":{"enum":["primary"]}}""");
            }
        });
        using var cancellation = new CancellationTokenSource();
        tree.Open = path =>
        {
            if (path == "records/na.json") { cancellation.Cancel(); }
            return tree.Files.TryGetValue(path, out var bytes) ? new MemoryStream(bytes, false) : null;
        };
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Assert.That(async () => await mapping.ReadAsync(
            new(FederationOperation.Document, Alias), cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(tree.Reads.Contains("records/na.json")).IsTrue();
        await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
    }

    private static JsonNode Constraint(string kind) => kind.EndsWith("-enum", StringComparison.Ordinal)
        ? JsonNode.Parse("""{"assets.purpose":{"enum":["primary"]}}""")!
        : JsonNode.Parse("""{"assets.purpose":{"equals":"expected"}}""")!;

    private static async Task CheckConstraint(FederationException error, string path)
    {
        await Assert.That(error.Diagnostic).IsEqualTo("constraint_failure");
        var cause = error.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a Group constraint diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo(path);
    }

    private static MemoryTreeReader Changed(Action<JsonObject> change)
    {
        var tree = new MemoryTreeReader();
        foreach (var pair in MappingUriFixture.Rewrite(MemoryTreeReader.Load().Files, change))
        {
            tree.Files.Add(pair.Key, pair.Value);
        }
        return tree;
    }
}
