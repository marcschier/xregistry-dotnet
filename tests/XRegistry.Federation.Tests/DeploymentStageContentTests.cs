// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class DeploymentStageContentTests
{
    [Test]
    public async Task ResumedAppendUsesOnlyTheDurablyAcceptedPrefix()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-stage-");
        try
        {
            var path = Path.Combine(directory.FullName, "stage");
            var descriptor = Describe("abcdef"u8);
            await using (var file = Open(path, FileMode.CreateNew))
            {
                var accepted = await DeploymentStageContent.AppendAsync(file, descriptor, 0, 0, "abc"u8.ToArray(),
                    3, CancellationToken.None);
                await Assert.That(accepted.NextOffset).IsEqualTo(3UL);
                await Assert.That(accepted.Appended).IsTrue();
                await file.WriteAsync("xy"u8.ToArray());
                file.Flush(flushToDisk: true);
            }
            await using var reopened = Open(path, FileMode.Open);
            var mismatch = await DeploymentStageContent.AppendAsync(reopened, descriptor, 3, 5, "z"u8.ToArray(),
                3, CancellationToken.None);
            await Assert.That(mismatch.NextOffset).IsEqualTo(3UL);
            await Assert.That(mismatch.Appended).IsFalse();
            var limited = await Assert.That(async () => await DeploymentStageContent.AppendAsync(reopened, descriptor,
                3, 3, "defg"u8.ToArray(), 3, CancellationToken.None)).Throws<RegistryException>();
            await Assert.That(limited!.Diagnostic.Code).IsEqualTo("limit_exceeded");
            await Assert.That(reopened.Length).IsEqualTo(5L);

            var complete = await DeploymentStageContent.AppendAsync(reopened, descriptor, 3, 3, "def"u8.ToArray(),
                3, CancellationToken.None);
            await Assert.That(complete.NextOffset).IsEqualTo(6UL);
            await DeploymentStageContent.VerifyAsync(reopened, descriptor, complete.NextOffset, CancellationToken.None);
            var output = new byte[6];
            await reopened.ReadExactlyAsync(output, CancellationToken.None);
            await Assert.That(Convert.ToHexString(output)).IsEqualTo(Convert.ToHexString("abcdef"u8));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(131073)]
    public async Task VerificationHandlesEmptyAndMultiBufferDocumentsAndRejectsChangedContent(int size)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-verify-");
        try
        {
            var bytes = new byte[size];
            if (size > 0) { bytes[^1] = 0xff; }
            var descriptor = Describe(bytes);
            await using var file = Open(Path.Combine(directory.FullName, "stage"), FileMode.CreateNew);
            if (size > 0)
            {
                await DeploymentStageContent.AppendAsync(file, descriptor, 0, 0, bytes, size, CancellationToken.None);
                var incomplete = await Assert.That(async () => await DeploymentStageContent.VerifyAsync(file, descriptor,
                    (ulong)(size - 1), CancellationToken.None)).Throws<RegistryException>();
                await Assert.That(incomplete!.Diagnostic.Code).IsEqualTo("integrity_error");
            }

            await DeploymentStageContent.VerifyAsync(file, descriptor, (ulong)size, CancellationToken.None);
            await Assert.That(file.Position).IsEqualTo(0L);
            if (size > 0)
            {
                file.WriteByte(1);
                file.Flush(flushToDisk: true);
                var corrupt = await Assert.That(async () => await DeploymentStageContent.VerifyAsync(file, descriptor,
                    (ulong)size, CancellationToken.None)).Throws<RegistryException>();
                await Assert.That(corrupt!.Diagnostic.Code).IsEqualTo("integrity_error");
                file.SetLength(size - 1);
                var truncated = await Assert.That(async () => await DeploymentStageContent.VerifyAsync(file, descriptor,
                    (ulong)size, CancellationToken.None)).Throws<RegistryException>();
                await Assert.That(truncated!.Diagnostic.Code).IsEqualTo("integrity_error");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static FileStream Open(string path, FileMode mode) =>
        new(path, mode, FileAccess.ReadWrite, FileShare.None, 4096, useAsync: true);

    private static DeploymentDescriptor Describe(ReadOnlySpan<byte> bytes) =>
        new((ulong)bytes.Length, "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), null);
}
