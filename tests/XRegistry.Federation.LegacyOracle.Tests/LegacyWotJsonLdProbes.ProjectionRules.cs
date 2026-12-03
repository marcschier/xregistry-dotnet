// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Newtonsoft.Json.Linq;
using XRegistry.Models;
using XRegistry.Federation;
using static XRegistry.Federation.WotJsonLdBaseResolver;

namespace XRegistry.Federation.Tests;

internal static partial class LegacyWotJsonLdProbes
{

    internal static string ReadExpandedProjectionType(JToken value, FederationReadBudget budget, string invalidMessage)
    {
        budget.ChargeWork();
        if (value is not JValue { Type: JTokenType.String, Value: string iri })
        {
            throw FederationJson.Invalid(invalidMessage);
        }
        budget.ChargeWork(iri.Length);
        _ = FederationJson.AbsoluteUri(iri);
        return iri;
    }
}
