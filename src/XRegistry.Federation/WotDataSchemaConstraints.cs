// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

internal static class WotDataSchemaConstraints
{
    private static readonly RegistryNumber s_unsignedIntMax = RegistryNumber.Parse("4294967295");

    internal static bool IsUnsignedInt(RegistryNumber value, FederationReadBudget budget) =>
        value.IsInteger && value.Significand.Sign >= 0 &&
        value.CompareNumeric(s_unsignedIntMax, budget.ChargeWork) <= 0;
}
