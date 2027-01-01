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
    public async Task NonregularLeavesAreDeniedBeforeReading()
    {
        var root = FileIntegrationFixture.CreateDirectory("xreg-special-");
        try
        {
            using var fifo = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mkfifo")
            {
                UseShellExecute = false,
                ArgumentList = { Path.Combine(root.FullName, "pipe") }
            }) ?? throw new InvalidOperationException("Could not create a test FIFO.");
            await fifo.WaitForExitAsync();
            await Assert.That(fifo.ExitCode).IsZero();
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Path.Combine(root.FullName, "socket")));
            root.CreateSubdirectory("directory");
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(root.FullName));
            foreach (var name in new[] { "pipe", "socket", "directory" })
            {
                await FileIntegrationFixture.Error(async () =>
                {
                    using var unexpected = await reader.OpenReadAsync(name);
                }, FederationErrorCode.PolicyDenied);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task ReplacingAComponentCannotRedirectAnOpenReadOrAFreshTraversal()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        var outside = FileIntegrationFixture.CreateDirectory();
        var child = root.CreateSubdirectory("child").FullName;
        var linked = false;
        try
        {
            System.IO.File.WriteAllBytes(Path.Combine(child, "file"), [1, 2]);
            System.IO.File.WriteAllBytes(Path.Combine(outside.FullName, "file"), [3, 4]);
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(root.FullName));
            using var opened = await reader.OpenReadAsync("child/file");
            await Assert.That(opened!.ReadByte()).IsEqualTo(1);
            var moved = Path.Combine(root.FullName, "old");
            try { Directory.Move(child, moved); }
            catch (IOException) when (OperatingSystem.IsWindows() && Directory.Exists(child) && !Directory.Exists(moved))
            {
                await Assert.That(opened.ReadByte()).IsEqualTo(2);
                opened.Dispose();
                Directory.Move(child, moved);
            }
            await FileIntegrationFixture.CreateDirectoryLink(child, outside.FullName);
            linked = true;
            if (opened.CanRead) { await Assert.That(opened.ReadByte()).IsEqualTo(2); }
            await FileIntegrationFixture.Error(async () =>
            {
                using var unexpected = await reader.OpenReadAsync("child/file");
            }, FederationErrorCode.PolicyDenied);
        }
        finally
        {
            if (linked) { Directory.Delete(child); }
            root.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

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
            if (Environment.GetEnvironmentVariable("XREGISTRY_TEST_NFC") is { } mount)
            {
                await Assert.That(Directory.GetFiles(mount).Single()).IsEqualTo(Path.Combine(mount, composed));
                await Assert.That(System.IO.File.ReadAllBytes(Path.Combine(mount, decomposed)).Single()).IsEqualTo((byte)42);
                using var normalized = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(mount));
                using var canonical = await normalized.OpenReadAsync(composed);
                await Assert.That(canonical!.ReadByte()).IsEqualTo(42);
                await FileIntegrationFixture.Error(async () =>
                {
                    using var unexpected = await normalized.OpenReadAsync(decomposed);
                }, FederationErrorCode.InvalidPackage);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task OpenedEntryRejectsEquivalentButDifferentlySpelledUnicodeName()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var original = Path.Combine(root.FullName, "caf\u00e9.bin");
            System.IO.File.WriteAllBytes(original, [42]);
            using var handle = System.IO.File.OpenHandle(original);
            void Verify(string name)
            {
                if (OperatingSystem.IsWindows())
                {
                    FileDocumentTreeReader.VerifyWindowsName(handle, Path.Combine(root.FullName, name));
                }
                else { FileDocumentTreeReader.VerifyLinuxName(handle, name); }
            }
            Verify("caf\u00e9.bin");
            await FileIntegrationFixture.Error(() =>
            {
                Verify("cafe\u0301.bin");
                return Task.CompletedTask;
            }, FederationErrorCode.InvalidPackage);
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
