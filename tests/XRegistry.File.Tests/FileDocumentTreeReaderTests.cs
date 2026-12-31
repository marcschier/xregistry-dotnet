// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using TUnit.Assertions;
using TUnit.Core;
using TUnit.Core.Enums;
using XRegistry.Bindings.File;
using XRegistry.Federation;
using XRegistry.Federation.Tests;

namespace XRegistry.File.Tests;

public class FileDocumentTreeReaderTests
{
    [Test]
    [RunOn(OS.Windows)]
    public async Task LockedOciIndexIsUnavailableAndCanBeOpenedAfterRelease()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, FileRegistryLayout.OciLayout);
            var endpoint = FileIntegrationFixture.Uri(root.FullName);
            using (System.IO.File.Open(Path.Combine(root.FullName, "index.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(endpoint,
                    FileRegistryLayout.OciLayout, "offline", endpoint).AsTask(), FederationErrorCode.Unavailable);
            }
            await using var source = await FileRegistrySource.OpenAsync(endpoint, FileRegistryLayout.OciLayout, "offline", endpoint);
            await Assert.That(source.Context.FileOrigin!.Layout).IsEqualTo("oci-layout");
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task ActualFilesystemMappingReturnsPinnedBinaryBytesAndNoImmutableClaim()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping");
        using var reader = FileDocumentTreeReader.Open(new Uri(path + Path.DirectorySeparatorChar));
        await using var mapping = await DirectoryMapping.OpenAsync(reader);
        var result = await mapping.ReadAsync(new(FederationOperation.Document,
            "/documents/main/assets/CON/versions/a:b@c."));
        using var stream = result.Document!.OpenRead();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);

        await Assert.That(Convert.ToHexString(buffer.ToArray())).IsEqualTo("0001FF7F0A");
        await Assert.That(result.Context.Binding).IsEqualTo("file");
        await Assert.That(result.Context.IsImmutable).IsFalse();
        await Assert.That(result.Context.RootSha256).IsEqualTo("7e4c37ca61b2b875ee055a8fc67e5c90c48b344689823a12dc1fb0a6e33232bf");
    }

    [Test]
    public async Task PreparedPublicationReopensAsAnIndependentFileRegistry()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping");
        PreparedDirectoryMapping prepared;
        using (var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(source)))
        {
            prepared = await DirectoryMapping.PreparePublicationAsync(reader);
        }

        var destination = FileIntegrationFixture.CreateDirectory("xregistry-prepared-tree-");
        try
        {
            var parent = FileIntegrationFixture.Uri(destination.FullName);
            var endpoint = await FileDocumentTreePublisher.PublishAsync(prepared, parent, "snapshot");
            var installed = Path.Combine(destination.FullName, "snapshot");
            await Assert.That(endpoint).IsEqualTo(FileIntegrationFixture.Uri(installed));
            var paths = Directory.EnumerateFiles(installed, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(installed, path).Replace('\\', '/')).ToArray();
            await Assert.That(paths).IsEquivalentTo(prepared.Paths, StringComparer.Ordinal);
            foreach (var path in paths)
            {
                var target = Path.Combine(installed, path);
                await Assert.That(new FileInfo(target).LinkTarget).IsNull();
                using var input = await prepared.OpenReadAsync(path);
                using var expected = new MemoryStream();
                await input!.CopyToAsync(expected);
                await Assert.That((await System.IO.File.ReadAllBytesAsync(target)).SequenceEqual(expected.ToArray())).IsTrue();
            }
            await using var published = await FileRegistrySource.OpenAsync(
                endpoint.AbsoluteUri, "document-tree", authorizedRoot: parent);
            var result = await published.ReadAsync(new(FederationOperation.Document,
                "/documents/main/assets/CON/versions/a:b@c."));
            await Assert.That(result.Context.RootSha256).IsEqualTo(prepared.Validation.RootSha256);
            using var stream = result.Document!.OpenRead();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            await Assert.That(Convert.ToHexString(buffer.ToArray())).IsEqualTo("0001FF7F0A");
        }
        finally { destination.Delete(recursive: true); }
    }

    [Test]
    public async Task PublishedMixedTreeMatchesBothDraftSchemasAndRejectsInvalidInlineObjects()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-mixed-");
        try
        {
            var original = MappingUriFixture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping"));
            foreach (var scenario in new[] { "valid", "index", "record", "semantic" })
            {
                var files = MappingUriFixture.Inline(original, path => path is "indexes/n3.json" or "records/nb.json", node =>
                {
                    if (scenario == "index" && node["xid"]?.GetValue<string>() == "/documents") { node.Remove("count"); }
                    if (node["entity"]?["xid"]?.GetValue<string>() != "/documents/main/assets/item/versions/v2") { return; }
                    if (scenario == "record") { node["entity"]!.AsObject().Remove("ancestorid"); }
                    if (scenario == "semantic") { node["entity"]!["ancestorid"] = "missing"; }
                });
                var source = root.CreateSubdirectory(scenario);
                foreach (var (path, bytes) in files)
                {
                    var target = Path.Combine(source.FullName, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await System.IO.File.WriteAllBytesAsync(target, bytes);
                }
                using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(source.FullName));
                var inspected = source.FullName;
                if (scenario == "valid")
                {
                    var prepared = await DirectoryMapping.PreparePublicationAsync(reader);
                    var published = await FileDocumentTreePublisher.PublishAsync(prepared, FileIntegrationFixture.Uri(root.FullName), "published");
                    inspected = published.LocalPath;
                    await Assert.That(prepared.Paths.Contains("indexes/n3.json")).IsFalse();
                    await Assert.That(prepared.Paths.Contains("records/nb.json")).IsFalse();
                }
                else
                {
                    await FileIntegrationFixture.Error(() => DirectoryMapping.PreparePublicationAsync(reader).AsTask(),
                        FederationErrorCode.InvalidPackage);
                }
                var start = new ProcessStartInfo("python") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add("-B");
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ValidateDocumentTree.py"));
                start.ArgumentList.Add(inspected);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("The schema validator did not start.");
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try { await process.WaitForExitAsync(timeout.Token); }
                finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); } }
                await Assert.That(process.ExitCode).IsEqualTo(0).Because(await stderr);
                await Assert.That((await stdout).Trim()).IsEqualTo(scenario switch
                {
                    "index" => """["registry.json"]""",
                    "record" => """["indexes/n6.json"]""",
                    _ => "[]"
                });
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task CompetingDocumentTreePublicationsLeaveOneCompleteSnapshot()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-tree-race-");
        try
        {
            var parent = FileIntegrationFixture.Uri(root.FullName);
            var source = root.CreateSubdirectory("source");
            FileIntegrationFixture.CopyFixture(source.FullName, FileRegistryLayout.DocumentTree);
            var input = FileIntegrationFixture.Uri(source.FullName);
            using var reader = FileDocumentTreeReader.Open(input);
            var offline = await DirectoryMapping.PreparePublicationAsync(reader);
            var entry = Path.Combine(source.FullName, "registry.json");
            var json = System.Text.Json.Nodes.JsonNode.Parse(await System.IO.File.ReadAllBytesAsync(entry))!;
            json["snapshot"]!["completeness"] = "linked";
            await System.IO.File.WriteAllTextAsync(entry, json.ToJsonString());
            await System.IO.File.WriteAllTextAsync(Path.Combine(source.FullName, "unreferenced"), "skip");
            var linked = await DirectoryMapping.PreparePublicationAsync(reader);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<PreparedDirectoryMapping?> Publish(PreparedDirectoryMapping package)
            {
                await gate.Task;
                try
                {
                    await FileDocumentTreePublisher.PublishAsync(package, parent, "selected");
                    return package;
                }
                catch (FederationException error) when (error.Code == FederationErrorCode.Unavailable) { return null; }
            }
            var first = Publish(offline);
            var second = Publish(linked);
            gate.SetResult();
            var winner = (await Task.WhenAll(first, second)).Single(package => package is not null)!;
            var destination = Path.Combine(root.FullName, "selected");
            using var installed = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(destination));
            await using var mapping = await DirectoryMapping.OpenAsync(installed);
            await Assert.That(await mapping.ValidateAsync()).IsEqualTo(winner.Validation);
            await Assert.That(await installed.OpenReadAsync("unreferenced")).IsNull();
            await Assert.That(root.GetDirectories().Select(dir => dir.Name)).IsEquivalentTo(["source", "selected"], StringComparer.Ordinal);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task DocumentTreePublicationNeverReplacesAnExistingSnapshotOrLeavesAStage()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-publish-");
        try
        {
            var parent = FileIntegrationFixture.Uri(root.FullName);
            var existing = root.CreateSubdirectory("snapshot");
            var marker = Path.Combine(existing.FullName, "registry.json");
            await System.IO.File.WriteAllTextAsync(marker, "previous");
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(
                Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping")));
            var prepared = await DirectoryMapping.PreparePublicationAsync(reader);
            await FileIntegrationFixture.Error(() => FileDocumentTreePublisher.PublishAsync(prepared, parent, "snapshot").AsTask(),
                FederationErrorCode.Unavailable);
            await Assert.That(await System.IO.File.ReadAllTextAsync(marker)).IsEqualTo("previous");
            await Assert.That(existing.GetFileSystemInfos().Single().Name).IsEqualTo("registry.json");
            foreach (var name in new[] { "../other", "nested/child", "CON", "name:stream", ".xregistry-stage-reserved" })
            {
                await FileIntegrationFixture.Error(() => FileDocumentTreePublisher.PublishAsync(prepared, parent, name).AsTask(),
                    FederationErrorCode.PolicyDenied);
            }
            _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await FileDocumentTreePublisher.PublishAsync(prepared, parent, "cancelled", new CancellationToken(true)));
            await Assert.That(root.GetFileSystemInfos().Single().Name).IsEqualTo("snapshot");
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments("../outside")]
    [Arguments("a/../outside")]
    [Arguments("a/%2e%2e/outside")]
    [Arguments("a/%2foutside")]
    [Arguments("a\\outside")]
    [Arguments("CON")]
    [Arguments("a:b")]
    [Arguments("/absolute")]
    public async Task UnsafeHrefsAreRejectedBeforeFileAccess(string href)
    {
        using var reader = FileDocumentTreeReader.Open(new Uri(AppContext.BaseDirectory));
        await Assert.That(async () => await reader.OpenReadAsync(href)).Throws<FederationException>();
    }

    [Test]
    public async Task UnrepresentableNativeComponentIsALimitNotAMissingFile()
    {
        using var reader = FileDocumentTreeReader.Open(new Uri(AppContext.BaseDirectory));
        var failure = await Assert.That(async () => await reader.OpenReadAsync(new string('a', 1024)))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task MissingFileEmptyFileAndDisposedReaderAreDistinct()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-reader-");
        try
        {
            System.IO.File.WriteAllBytes(Path.Combine(root.FullName, "empty.bin"), []);
            using var reader = FileDocumentTreeReader.Open(new Uri(root.FullName + Path.DirectorySeparatorChar));
            await Assert.That(await reader.OpenReadAsync("missing.bin")).IsNull();
            using var empty = await reader.OpenReadAsync("empty.bin");
            await Assert.That(empty!.Length).IsEqualTo(0L);
            await Assert.That(empty.ReadByte()).IsEqualTo(-1);
            reader.Dispose();
            await Assert.That(async () => await reader.OpenReadAsync("empty.bin")).Throws<ObjectDisposedException>();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments("file://remote.example/share/registry")]
    [Arguments("https://example.com/registry")]
    [Arguments("file:///tmp/registry?other=value")]
    [Arguments("file:///tmp/registry#fragment")]
    public async Task OnlyLocalAuthorityFileRootsAreAccepted(string uri)
    {
        await Assert.That(() => FileDocumentTreeReader.Open(new Uri(uri))).Throws<FederationException>();
    }

    [Test]
    public async Task OpenedFileSizeBudgetAcceptsBoundaryAndRejectsNextByte()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-budget-");
        try
        {
            System.IO.File.WriteAllBytes(Path.Combine(root.FullName, "exact.bin"), [1, 2, 3]);
            System.IO.File.WriteAllBytes(Path.Combine(root.FullName, "over.bin"), [1, 2, 3, 4]);
            using var reader = FileDocumentTreeReader.Open(new Uri(root.FullName + Path.DirectorySeparatorChar), 3);
            using var exact = await reader.OpenReadAsync("exact.bin");
            await Assert.That(exact!.Length).IsEqualTo(3L);
            await Assert.That(async () => await reader.OpenReadAsync("over.bin")).Throws<FederationException>();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task DirectoryLinksAreRejectedAtTheRootAndAtEveryTraversalComponent()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-links-");
        var outside = FileIntegrationFixture.CreateDirectory("xregistry-file-outside-");
        var link = Path.Combine(root.FullName, "alias");
        try
        {
            System.IO.File.WriteAllText(Path.Combine(outside.FullName, "private.txt"), "must-not-be-returned");
            if (OperatingSystem.IsWindows())
            {
                var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, RedirectStandardError = true };
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add(
                    "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path '" +
                    link.Replace("'", "''", StringComparison.Ordinal) + "' -Target '" +
                    outside.FullName.Replace("'", "''", StringComparison.Ordinal) + "' | Out-Null");
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not create the test junction.");
                await process.WaitForExitAsync();
                await Assert.That(process.ExitCode).IsEqualTo(0);
            }
            else
            {
                Directory.CreateSymbolicLink(link, outside.FullName);
            }

            using var reader = FileDocumentTreeReader.Open(new Uri(root.FullName + Path.DirectorySeparatorChar));
            var exception = await Assert.That(async () => await reader.OpenReadAsync("alias/private.txt"))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected link rejection.");
            await Assert.That(exception.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(() => FileDocumentTreeReader.Open(new Uri(link + Path.DirectorySeparatorChar)))
                .Throws<FederationException>();
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }

            root.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ActiveReadPreventsOrDetectsFileMutation()
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-mutation-");
        try
        {
            var file = Path.Combine(root.FullName, "value.bin");
            System.IO.File.WriteAllBytes(file, [1, 2, 3]);
            using var reader = FileDocumentTreeReader.Open(new Uri(root.FullName + Path.DirectorySeparatorChar));
            using var stream = await reader.OpenReadAsync("value.bin");
            if (OperatingSystem.IsWindows())
            {
                await Assert.That(() => System.IO.File.WriteAllBytes(file, [9, 9, 9])).Throws<IOException>();
                await Assert.That(stream!.ReadByte()).IsEqualTo(1);
            }
            else
            {
                System.IO.File.WriteAllBytes(file, [9, 9, 9, 9]);
                await Assert.That(() => stream!.Dispose()).Throws<FederationException>();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments("array")]
    [Arguments("span")]
    [Arguments("async-array")]
    [Arguments("async-memory")]
    public async Task ObservedPrematureEndIsInconsistentSnapshot(string overload)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-short-read-");
        try
        {
            var file = Path.Combine(root.FullName, "value.bin");
            byte[] original = [1, 2, 3];
            System.IO.File.WriteAllBytes(file, original);
            using var handle = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            var modified = System.IO.File.GetLastWriteTimeUtc(handle.SafeFileHandle);
            using var stream = new FileDocumentTreeReader.StableReadStream(handle, handle.Length, modified);
            try
            {
                System.IO.File.WriteAllBytes(file, [1]);
                await Assert.That(await ReadWithOverloadAsync(stream, new byte[3], overload)).IsEqualTo(1);
                var exception = await Assert.That(async () =>
                    await ReadWithOverloadAsync(stream, new byte[3], overload)).Throws<FederationException>()
                    ?? throw new InvalidOperationException("Expected an inconsistent snapshot.");
                await Assert.That(exception.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            }
            finally
            {
                System.IO.File.WriteAllBytes(file, original);
                System.IO.File.SetLastWriteTimeUtc(file, modified);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments("array")]
    [Arguments("span")]
    [Arguments("async-array")]
    [Arguments("async-memory")]
    public async Task InterruptedLogicalReadIsInconsistentSnapshot(string overload)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-interrupted-read-");
        try
        {
            var file = Path.Combine(root.FullName, "value.bin");
            System.IO.File.WriteAllBytes(file, [1, 2, 3]);
            using var input = new InterruptedFileStream(file);
            using var stream = new FileDocumentTreeReader.StableReadStream(input, input.Length,
                System.IO.File.GetLastWriteTimeUtc(input.SafeFileHandle));
            await Assert.That(await ReadWithOverloadAsync(stream, new byte[3], overload)).IsEqualTo(1);
            var failure = await Assert.That(async () =>
                await ReadWithOverloadAsync(stream, new byte[3], overload)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(ReferenceEquals(failure.InnerException, input.Failure)).IsTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class InterruptedFileStream(string path) : FileStream(path, FileMode.Open, FileAccess.Read)
    {
        internal IOException Failure { get; } = new("The file read was interrupted.");

        public override int Read(Span<byte> buffer) =>
            Position == 0 ? base.Read(buffer[..1]) : throw Failure;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == 0 ? base.ReadAsync(buffer[..1], cancellationToken) : ValueTask.FromException<int>(Failure);
    }

    [Test]
    [Arguments("array")]
    [Arguments("span")]
    [Arguments("async-array")]
    [Arguments("async-memory")]
    public async Task CapturedLengthAndEmptyReadReturnNormalEndOfFile(string overload)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-end-of-file-");
        try
        {
            System.IO.File.WriteAllBytes(Path.Combine(root.FullName, "value.bin"), [1, 2, 3]);
            using var reader = FileDocumentTreeReader.Open(new Uri(root.FullName + Path.DirectorySeparatorChar));
            using var stream = await reader.OpenReadAsync("value.bin")
                ?? throw new InvalidOperationException("Expected an opened file.");
            await Assert.That(await ReadWithOverloadAsync(stream, [], overload)).IsEqualTo(0);
            await Assert.That(await ReadWithOverloadAsync(stream, new byte[3], overload)).IsEqualTo(3);
            await Assert.That(await ReadWithOverloadAsync(stream, new byte[1], overload)).IsEqualTo(0);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static Task<int> ReadWithOverloadAsync(Stream stream, byte[] buffer, string overload) => overload switch
    {
        "array" => Task.FromResult(stream.Read(buffer, 0, buffer.Length)),
        "span" => Task.FromResult(stream.Read(buffer.AsSpan())),
        "async-array" => stream.ReadAsync(buffer, 0, buffer.Length),
        "async-memory" => stream.ReadAsync(buffer.AsMemory()).AsTask(),
        _ => throw new ArgumentOutOfRangeException(nameof(overload))
    };

    [Test]
    [Arguments("../")]
    [Arguments("%2e%2e/")]
    [Arguments("./")]
    public async Task OriginalRootDotAliasesAreRejectedBeforeUriNormalizationCanHideThem(string suffix)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-root-");
        try
        {
            var uri = new Uri(new Uri(root.FullName + Path.DirectorySeparatorChar).AbsoluteUri + suffix);
            await Assert.That(() => FileDocumentTreeReader.Open(uri)).Throws<FederationException>();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
