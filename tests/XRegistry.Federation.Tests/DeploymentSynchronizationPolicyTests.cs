// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class DeploymentSynchronizationPolicyTests
{
    private const string Target = "/groups/g/resources/r/versions/v1";
    private static readonly DeploymentRequest.InspectTarget s_request = new(RegistryPath.Parse(Target), ["name"]);
    private static readonly DeploymentComparisonState s_desired = State(RegistryJson.Parse("\"Desired\"").RootElement);

    [Test]
    [Arguments("New", false, null, "Create")]
    [Arguments("New", true, null, "Unresolved")]
    [Arguments("New", true, false, "Review")]
    [Arguments("New", true, true, "Create")]
    [Arguments("PreviouslyObserved", false, null, "Review")]
    [Arguments("Uncertain", false, null, "Review")]
    public async Task AbsencePermitsCreateOnlyWithTrustedFirstMappingEvidence(string continuity, bool pending, bool? removed, string expected)
    {
        var observed = Read($$"""
            {"target":"{{Target}}","state":"version_absent","mode":"create","readableFields":["name"],"writableFields":["name"],
             "token":"abc","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
            """);
        var result = DeploymentSynchronizationPolicy.Decide(observed, s_desired,
            new(Enum.Parse<DeploymentMappingContinuity>(continuity), CommitPending: pending, AbortRemoved: removed), EqualName);
        await Assert.That(result.ToString()).IsEqualTo(expected);
    }

    [Test]
    public async Task DriftReplacementRequiresAnExactComparableBaseline()
    {
        var observed = Present("""{"present":true,"value":"old"}""");
        var baseline = State(RegistryJson.Parse("\"Old\"").RootElement);
        var verified = new DeploymentSynchronizationHistory(DeploymentMappingContinuity.PreviouslyObserved, baseline);
        await Assert.That(DeploymentSynchronizationPolicy.Decide(observed, s_desired, verified, EqualName).ToString())
            .IsEqualTo("Replace");
        var differentFields = new DeploymentComparisonState(null,
            new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["other"] = baseline.Fields["name"] });
        await Assert.That(DeploymentSynchronizationPolicy.Decide(observed, s_desired,
            verified with { VerifiedBaseline = differentFields }, EqualName).ToString()).IsEqualTo("Review");
        var edited = Present("""{"present":true,"value":"drifted"}""");
        await Assert.That(DeploymentSynchronizationPolicy.Decide(edited, s_desired, verified, EqualName).ToString())
            .IsEqualTo("Review");
    }

    [Test]
    public async Task ConvergenceRequiresAuthorizationAndDistinguishesNullFromAbsence()
    {
        var history = new DeploymentSynchronizationHistory(DeploymentMappingContinuity.Uncertain);
        var matching = Present("""{"present":true,"value":"desired"}""");
        await Assert.That(DeploymentSynchronizationPolicy.Decide(matching, s_desired, history, EqualName).ToString())
            .IsEqualTo("Converged");
        await Assert.That(DeploymentSynchronizationPolicy.Decide(matching with { WritableFields = [] }, s_desired, history, EqualName).ToString())
            .IsEqualTo("Blocked");
        await Assert.That(DeploymentSynchronizationPolicy.Decide(matching, s_desired,
            history with { CommitPending = true }, EqualName).ToString()).IsEqualTo("Unresolved");
        await Assert.That(DeploymentSynchronizationPolicy.Decide(matching with { ComparisonUnavailable = true }, s_desired, history, EqualName).ToString())
            .IsEqualTo("Review");

        var absent = Present("""{"present":false}""");
        var explicitNull = State(RegistryJson.Parse("null").RootElement);
        await Assert.That(DeploymentSynchronizationPolicy.Decide(absent, explicitNull, history, EqualName).ToString())
            .IsEqualTo("Review");
        await Assert.That(DeploymentSynchronizationPolicy.Decide(absent, State(default), history, EqualName).ToString())
            .IsEqualTo("Converged");
    }

    private static bool EqualName(string name, JsonElement left, JsonElement right) =>
        name == "name" && string.Equals(left.GetString(), right.GetString(), StringComparison.OrdinalIgnoreCase);

    private static DeploymentComparisonState State(JsonElement value) =>
        new(null, new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["name"] = value });

    private static HttpsDeploymentReply.Inspection Present(string entry) => Read($$$"""
        {"target":"{{{Target}}}","state":"version_present","mode":"replace","readableFields":["name"],"writableFields":["name"],
         "fields":{"name":{{{entry}}}},"descriptor":null,"token":"abc","expires":"2026-11-26T14:00:00Z","stateMarker":"m"}
        """);

    private static HttpsDeploymentReply.Inspection Read(string body) =>
        (HttpsDeploymentReply.Inspection)HttpsDeploymentReply.Decode(s_request, 200, "application/json", "no-store",
            Encoding.UTF8.GetBytes(body), new());
}
