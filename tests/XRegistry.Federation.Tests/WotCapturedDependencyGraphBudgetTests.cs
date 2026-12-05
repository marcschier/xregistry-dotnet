// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class WotCapturedDependencyGraphBudgetTests
{
    [Test]
    [Arguments(0, 0, 0, 0, 0, 0L)]
    [Arguments(7, 11, 13, 17, 19, 67L)]
    [Arguments(int.MaxValue - 5, 1, 1, 1, 1, 2_147_483_646L)]
    [Arguments(int.MaxValue - 4, 1, 1, 1, 1, 2_147_483_647L)]
    [Arguments(int.MaxValue - 3, 1, 1, 1, 1, 2_147_483_648L)]
    [Arguments(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, 10_737_418_235L)]
    public async Task EdgeByteCountsStayAccurateAcrossInt32AndResultLimitBoundaries(
        int pointerBytes, int operatorBytes, int hrefBytes, int sourceBytes, int targetBytes, long expected)
    {
        var actual = WotRegistryResolver.CountCapturedDependencyEdgeBytes(
            pointerBytes, operatorBytes, hrefBytes, sourceBytes, targetBytes);
        await Assert.That(actual).IsEqualTo(expected);

        var budget = new FederationReadBudget(new(maxResultBytes: int.MaxValue));
        if (expected <= int.MaxValue)
        {
            budget.CheckResultBytes(actual);
        }
        else
        {
            var failure = await Assert.That(() => budget.CheckResultBytes(actual))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected result size rejection.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
    }
}
