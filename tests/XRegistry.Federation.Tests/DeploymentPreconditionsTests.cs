// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class DeploymentPreconditionsTests
{
    private static readonly DeploymentPreconditionScope s_scope = new("registry-a", "https-deploy/1:entry-a",
        "caller-a", "generation-a", RegistryPath.Parse("/gs/g/rs/r/versions/v"), DeploymentMode.Create);
    private static readonly byte[] s_absent = SHA256.HashData("absent:collection-incarnation:1"u8);
    private static readonly byte[] s_recreated = SHA256.HashData("absent:collection-incarnation:2"u8);

    [Test]
    public async Task ReissuedTokenKeepsTheStateMarkerButDetectsAChangedGuardAndExpiresAtTheDeadline()
    {
        var clock = new TestClock();
        var tokens = new DeploymentPreconditions(clock);
        var first = tokens.Issue(s_scope, s_absent, TimeSpan.FromMinutes(1));
        clock.Advance(TimeSpan.FromSeconds(15));
        var renewed = tokens.Issue(s_scope, s_absent, TimeSpan.FromMinutes(1));
        var changed = tokens.Issue(s_scope, s_recreated, TimeSpan.FromMinutes(1));

        await Assert.That(renewed.Token).IsNotEqualTo(first.Token);
        await Assert.That(renewed.StateMarker).IsEqualTo(first.StateMarker);
        await Assert.That(changed.StateMarker).IsNotEqualTo(first.StateMarker);
        await Assert.That(tokens.Check(s_scope, s_absent, first.Token)).IsEqualTo(DeploymentPreconditionStatus.Current);
        await Assert.That(tokens.Check(s_scope, s_recreated, first.Token)).IsEqualTo(DeploymentPreconditionStatus.Stale);

        clock.Advance(TimeSpan.FromSeconds(45));
        await Assert.That(clock.GetUtcNow()).IsEqualTo(first.Expires);
        await Assert.That(tokens.Check(s_scope, s_absent, first.Token)).IsEqualTo(DeploymentPreconditionStatus.Stale);
        await Assert.That(tokens.Check(s_scope, s_absent, renewed.Token)).IsEqualTo(DeploymentPreconditionStatus.Current);
    }

    [Test]
    public async Task TokensDoNotCrossAnyScopeAndTamperingIsNotAStaleToken()
    {
        var clock = new TestClock();
        var tokens = new DeploymentPreconditions(clock);
        var issued = tokens.Issue(s_scope, s_absent, TimeSpan.FromMinutes(1));
        foreach (var other in new[]
        {
            s_scope with { Registry = "registry-b" },
            s_scope with { Binding = "https-deploy/1:entry-b" },
            s_scope with { Principal = "caller-b" },
            s_scope with { GrantGeneration = "generation-b" },
            s_scope with { Target = RegistryPath.Parse("/gs/g/rs/r/versions/V") },
            s_scope with { Mode = DeploymentMode.Replace }
        })
        {
            await Assert.That(tokens.Check(other, s_absent, issued.Token)).IsEqualTo(DeploymentPreconditionStatus.Invalid);
            await Assert.That(tokens.Issue(other, s_absent, TimeSpan.FromMinutes(1)).StateMarker)
                .IsNotEqualTo(issued.StateMarker);
        }
        foreach (var index in new[] { 0, 20, issued.Token.Length - 1 })
        {
            var replacement = issued.Token[index] == '0' ? '1' : '0';
            var altered = issued.Token[..index] + replacement + issued.Token[(index + 1)..];
            await Assert.That(tokens.Check(s_scope, s_absent, altered)).IsEqualTo(DeploymentPreconditionStatus.Invalid);
        }

        var restored = new DeploymentPreconditions(clock);
        await Assert.That(restored.Check(s_scope, s_absent, issued.Token)).IsEqualTo(DeploymentPreconditionStatus.Invalid);
        await Assert.That(restored.Issue(s_scope, s_absent, TimeSpan.FromMinutes(1)).StateMarker).IsNotEqualTo(issued.StateMarker);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        internal void Advance(TimeSpan amount) => _now += amount;
    }
}
