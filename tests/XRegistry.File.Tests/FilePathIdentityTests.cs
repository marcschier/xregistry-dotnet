// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using TUnit.Core.Enums;
using XRegistry.Bindings.File;
using XRegistry.Federation;

namespace XRegistry.File.Tests;

public class FilePathIdentityTests
{
    [Test]
    [RunOn(OS.Linux)]
    public async Task LinuxChecksTheOpenedEntrySpellingButAllowsDistinctHardLinks()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            const string composed = "caf\u00e9.bin";
            const string decomposed = "cafe\u0301.bin";
            var original = Path.Combine(root.FullName, composed);
            System.IO.File.WriteAllBytes(original, [42]);
            using var handle = System.IO.File.OpenHandle(original);
            await FileIntegrationFixture.Error(() =>
            {
                FileDocumentTreeReader.VerifyLinuxName(handle, decomposed);
                return Task.CompletedTask;
            }, FederationErrorCode.InvalidPackage);

            using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
            {
                UseShellExecute = false,
                ArgumentList = { original, Path.Combine(root.FullName, decomposed) }
            }) ?? throw new InvalidOperationException("Could not create a hard link.");
            await link.WaitForExitAsync();
            await Assert.That(link.ExitCode).IsZero();
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(root.FullName));
            foreach (var name in new[] { composed, decomposed })
            {
                using var stream = await reader.OpenReadAsync(name);
                await Assert.That(stream!.ReadByte()).IsEqualTo(42);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task RootAndIntermediateDirectoryCaseAliasesCannotRedirectReads()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-case-");
        try
        {
            var child = Directory.CreateDirectory(Path.Combine(root.FullName, "Canonical"));
            System.IO.File.WriteAllBytes(Path.Combine(child.FullName, "value.bin"), [4]);
            using var reader = FileDocumentTreeReader.Open(new Uri(root.FullName + Path.DirectorySeparatorChar));
            if (OperatingSystem.IsWindows())
            {
                await Assert.That(() => FileDocumentTreeReader.Open(
                    new Uri(Path.Combine(root.FullName, "canonical") + Path.DirectorySeparatorChar)))
                    .Throws<FederationException>();
                await Assert.That(async () =>
                {
                    using var stream = await reader.OpenReadAsync("canonical/value.bin");
                }).Throws<FederationException>();
            }
            else
            {
                using var missing = await reader.OpenReadAsync("canonical/value.bin");
                await Assert.That(missing).IsNull();
            }
            using var exact = await reader.OpenReadAsync("Canonical/value.bin");
            await Assert.That(exact!.ReadByte()).IsEqualTo(4);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task InternalCaseAliasesNeverSelectADifferentCanonicalFileSpelling()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-case-");
        try
        {
            System.IO.File.WriteAllBytes(Path.Combine(root.FullName, "MixedCase.bin"), [7, 8, 9]);
            using var reader = FileDocumentTreeReader.Open(new Uri(root.FullName + Path.DirectorySeparatorChar));
            using var correct = await reader.OpenReadAsync("MixedCase.bin");
            await Assert.That(correct!.ReadByte()).IsEqualTo(7);
            if (OperatingSystem.IsWindows())
            {
                var error = await Assert.That(async () =>
                {
                    using var aliased = await reader.OpenReadAsync("mixedcase.bin");
                }).Throws<FederationException>();
                await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            }
            else
            {
                using var absent = await reader.OpenReadAsync("mixedcase.bin");
                await Assert.That(absent).IsNull();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
