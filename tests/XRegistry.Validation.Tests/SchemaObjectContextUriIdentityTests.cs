// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class SchemaObjectContextUriIdentityTests
{
    [Test]
    [Arguments("https://127.1/root.json#stored", "https://127.0.0.1/root.json", false)]
    [Arguments("https://127.1/root.json#stored", "https://127.1/root.json", true)]
    [Arguments("https://example.test/root.json#stored", "https://example.test/root.json", true)]
    [Arguments("http://[fe80::1%25eth0]/root.json#stored", "http://[fe80::1%25eth0]/root.json", true)]
    public async Task SuppliedRootIdentityDoesNotConflateNumericNamesWithIpv4(
        string origin, string requested, bool isRoot)
    {
        var calls = new List<string>();
        var context = new SchemaObjectContext(new DocumentValidationOptions
        {
            DocumentUri = new Uri(origin),
            ResolveReference = (reference, _) =>
            {
                calls.Add(reference);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>("external"u8.ToArray());
            }
        }, CancellationToken.None);
        context.OwnRoot("root"u8.ToArray(), "root.json");

        var resolved = await context.Validation.ResolveAsync(requested, "$/selector");

        await Assert.That(Encoding.UTF8.GetString(resolved.Span)).IsEqualTo(isRoot ? "root" : "external");
        await Assert.That(calls.SequenceEqual(isRoot ? Array.Empty<string>() : [requested])).IsTrue();
    }
}
