// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.InteropServices;
using XRegistry.Federation;

namespace XRegistry.Bindings.File;

/// <summary>Installs a complete prepared document tree under a new name without replacing a previous snapshot.</summary>
public static class FileDocumentTreePublisher
{
    /// <summary>Publishes to one new child directory of an existing, explicitly authorized private parent.</summary>
    /// <remarks>The host must exclude untrusted writers from the parent and staging area. The rename provides
    /// atomic visibility, not crash durability. Readers must use only published names, never staging directories.</remarks>
    public static async ValueTask<Uri> PublishAsync(PreparedDirectoryMapping package, Uri authorizedParent,
        string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(authorizedParent);
        DocumentTreePath.Validate(name);
        if (name.Contains('/') || name.StartsWith(".xregistry-stage-", StringComparison.OrdinalIgnoreCase))
        {
            throw FileRegistryLocation.Denied("Specify one non-staging directory name for the snapshot.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var root = FileRegistryRoot.Open(authorizedParent, null, long.MaxValue);
        var parent = root.Reader;
        var destination = Path.Combine(parent.NativeRoot, name);
        var endpoint = new Uri(destination + Path.DirectorySeparatorChar);
        if (!string.Equals(FileRegistryLocation.Parse(endpoint), destination, StringComparison.Ordinal))
        {
            throw FileRegistryLocation.Denied("The publication name cannot be represented by an exact File locator.");
        }
        var temporary = ".xregistry-stage-" + Guid.NewGuid().ToString("N");
        // Keep Linux path operations anchored to the selected parent even if its pathname is renamed.
        var anchor = OperatingSystem.IsLinux() ? $"/proc/self/fd/{parent.RootHandle.DangerousGetHandle()}" : parent.NativeRoot;
        var stage = Path.Combine(anchor, temporary);
        var created = false;
        try
        {
            if (OperatingSystem.IsWindows() ? FilePublicationNative.CreateDirectory(stage, 0) == 0 :
                FilePublicationNative.MkdirAt(parent.RootHandle, temporary, 0x1c0) != 0)
            {
                throw FileDocumentTreeReader.NativeError("Cannot create the private document tree.", Marshal.GetLastPInvokeError());
            }
            created = true;
            foreach (var path in package.Paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DocumentTreePath.Validate(path);
                var target = Path.Combine(stage, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = await package.OpenReadAsync(path, cancellationToken).ConfigureAwait(false)
                    ?? throw new FederationException(FederationErrorCode.InvalidPackage, "A prepared file is missing.");
                var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.Asynchronous);
                await using var lifetime = output.ConfigureAwait(false);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }

            // Reopen every path through the reader to reject filesystem aliases before the directory is visible.
            using (var reader = parent.OpenInternalDirectory(temporary))
            {
                foreach (var path in package.Paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var file = await reader.OpenReadAsync(path, cancellationToken).ConfigureAwait(false)
                        ?? throw new FederationException(FederationErrorCode.InvalidPackage, "A staged file is missing.");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows()) { Directory.Move(stage, destination); }
            else if (FilePublicationNative.RenameAt2(parent.RootHandle, temporary, parent.RootHandle, name, 1) != 0)
            {
                throw FileDocumentTreeReader.NativeError("Cannot install the new document tree.", Marshal.GetLastPInvokeError());
            }
            return endpoint;
        }
        catch (Exception failure)
        {
            if (created)
            {
                try { Directory.Delete(stage, recursive: true); }
                catch (Exception cleanup) { failure.Data["FileDocumentTreePublisher.CleanupFailure"] = cleanup; }
            }
            if (failure is UnauthorizedAccessException or IOException)
            {
                throw new FederationException(failure is UnauthorizedAccessException ? FederationErrorCode.PolicyDenied :
                    FederationErrorCode.Unavailable, "The document tree could not be installed.", innerException: failure);
            }
            throw;
        }
    }
}
