// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

internal sealed record HttpsDeploymentAttempt(string Destination, string GrantIdentity, RegistryPath Target,
    string Stage, DeploymentMode Mode);

/// <summary>Retains the attempt and first confirmed abort across process restarts in a caller-controlled local directory.</summary>
internal sealed partial class HttpsDeploymentJournal
{
    private readonly string _directory;

    internal HttpsDeploymentJournal(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    internal ValueTask RecordAttemptAsync(HttpsDeploymentAttempt attempt, CancellationToken token) =>
        WriteOnceAsync(PathFor(attempt) + ".attempt",
            Encoding.ASCII.GetBytes((attempt.Mode == DeploymentMode.Create ? "C" : "R") + attempt.Stage), token);

    internal async ValueTask RecordAbortAsync(HttpsDeploymentAttempt attempt, bool removed, CancellationToken token)
    {
        if (!await ExistsAsync(attempt, token).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The deployment journal does not contain the attempted commit.");
        }
        await WriteOnceAsync(PathFor(attempt) + ".abort", removed ? "1"u8.ToArray() : "0"u8.ToArray(), token)
            .ConfigureAwait(false);
    }

    internal ValueTask RecordConfirmedCommitAsync(HttpsDeploymentAttempt attempt, CancellationToken token) =>
        WriteOnceAsync(PathFor(attempt) + ".committed", "1"u8.ToArray(), token);

    internal async ValueTask<bool> HasConfirmedCommitAsync(HttpsDeploymentAttempt attempt, CancellationToken token)
    {
        var path = PathFor(attempt) + ".committed";
        try
        {
            if (await ReadAbortMarkerAsync(path, token).ConfigureAwait(false)) { return true; }
            throw new InvalidDataException("A confirmed commit marker is malformed.");
        }
        catch (FileNotFoundException) { return false; }
    }

    internal async ValueTask RecordRecoveryInspectionAsync(HttpsDeploymentAttempt attempt, bool targetAbsent,
        CancellationToken token)
    {
        var path = PathFor(attempt);
        // A later presence observation must not be erased by an earlier or subsequent absence.
        if (!targetAbsent && !await ReadFlagAsync(path + ".target-present", token).ConfigureAwait(false))
        {
            await WriteOnceAsync(path + ".target-present", "1"u8.ToArray(), token).ConfigureAwait(false);
        }
        if (!await ReadFlagAsync(path + ".inspected", token).ConfigureAwait(false))
        {
            await WriteOnceAsync(path + ".inspected", "1"u8.ToArray(), token).ConfigureAwait(false);
        }
    }

    internal ValueTask<bool> HasRecoveryInspectionAsync(HttpsDeploymentAttempt attempt, CancellationToken token) =>
        ReadFlagAsync(PathFor(attempt) + ".inspected", token);

    internal ValueTask<bool> ObservedPresentDuringRecoveryAsync(HttpsDeploymentAttempt attempt, CancellationToken token) =>
        ReadFlagAsync(PathFor(attempt) + ".target-present", token);

    private static async ValueTask<bool> ReadFlagAsync(string path, CancellationToken token)
    {
        try
        {
            if (await ReadAbortMarkerAsync(path, token).ConfigureAwait(false)) { return true; }
            throw new InvalidDataException("A deployment journal flag is malformed.");
        }
        catch (FileNotFoundException) { return false; }
    }

    internal async ValueTask<bool> ExistsAsync(HttpsDeploymentAttempt attempt, CancellationToken token)
    {
        var path = PathFor(attempt) + ".attempt";
        HttpsDeploymentAttempt found;
        try { found = await ReadAttemptAsync(path, attempt.Destination, attempt.GrantIdentity, attempt.Target, token).ConfigureAwait(false); }
        catch (FileNotFoundException) { return false; }
        return found == attempt;
    }

    internal async ValueTask<IReadOnlyList<HttpsDeploymentAttempt>> FindAttemptsAsync(string destination,
        string grantIdentity, RegistryPath target, int maxAttempts, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        token.ThrowIfCancellationRequested();
        var pattern = ScopeKey(destination, grantIdentity, target) + "-*.attempt";
        var attempts = new List<HttpsDeploymentAttempt>();
        foreach (var path in Directory.EnumerateFiles(_directory, pattern))
        {
            token.ThrowIfCancellationRequested();
            if (attempts.Count == maxAttempts)
            {
                throw new InvalidOperationException("The deployment journal contains more attempts for this target than the recovery limit.");
            }
            attempts.Add(await ReadAttemptAsync(path, destination, grantIdentity, target, token).ConfigureAwait(false));
        }
        return attempts.AsReadOnly();
    }

    internal FileStream AcquireRecovery(HttpsDeploymentAttempt attempt) =>
        AcquireScope(attempt.Destination, attempt.GrantIdentity, attempt.Target);

    internal FileStream AcquireScope(string destination, string grantIdentity, RegistryPath target) =>
        new(Path.Combine(_directory, ScopeKey(destination, grantIdentity, target) + ".lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal async ValueTask<bool> HasStageAttemptAsync(HttpsDeploymentAttempt attempt, CancellationToken token) =>
        await ExistsAsync(attempt, token).ConfigureAwait(false) ||
        await ExistsAsync(attempt with
        {
            Mode = attempt.Mode == DeploymentMode.Create
            ? DeploymentMode.Replace : DeploymentMode.Create
        }, token).ConfigureAwait(false);

    internal async ValueTask<bool?> ReadAbortAsync(HttpsDeploymentAttempt attempt, CancellationToken token)
    {
        var path = PathFor(attempt) + ".abort";
        try { return await ReadAbortMarkerAsync(path, token).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
    }

    private string PathFor(HttpsDeploymentAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var stage = DeploymentRequest.Opaque(attempt.Stage, 128, "/stage");
        var mode = attempt.Mode switch
        {
            DeploymentMode.Create => "C",
            DeploymentMode.Replace => "R",
            _ => throw new ArgumentOutOfRangeException(nameof(attempt))
        };
        var scope = ScopeKey(attempt.Destination, attempt.GrantIdentity, attempt.Target);
        return Path.Combine(_directory, scope + "-" + Hash(mode + stage));
    }

    private static string ScopeKey(string destination, string grantIdentity, RegistryPath target)
    {
        var key = RegistryJson.Create(writer =>
        {
            writer.WriteStartArray();
            writer.WriteStringValue(destination);
            writer.WriteStringValue(grantIdentity);
            writer.WriteStringValue(target.ToXid());
            writer.WriteEndArray();
        });
        return Hash(key.RootElement.GetRawText());
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async ValueTask<HttpsDeploymentAttempt> ReadAttemptAsync(string path, string destination,
        string grantIdentity, RegistryPath target, CancellationToken token)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true);
        await using var lifetime = stream.ConfigureAwait(false);
        var bytes = new byte[130];
        var count = await stream.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, false, token).ConfigureAwait(false);
        if (count is < 2 or > 129 || bytes[0] is not ((byte)'C' or (byte)'R'))
        {
            throw new InvalidDataException("A deployment attempt record is malformed.");
        }
        var stage = DeploymentRequest.Opaque(Encoding.ASCII.GetString(bytes, 1, count - 1), 128, "/stage");
        var attempt = new HttpsDeploymentAttempt(destination, grantIdentity, target, stage,
            bytes[0] == (byte)'C' ? DeploymentMode.Create : DeploymentMode.Replace);
        if (!string.Equals(Path.GetFileName(path), Path.GetFileName(PathFor(attempt) + ".attempt"), StringComparison.Ordinal))
        {
            throw new InvalidDataException("The deployment attempt does not match its journal key.");
        }
        return attempt;
    }

    private static async ValueTask<bool> ReadAbortMarkerAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true);
        await using var lifetime = stream.ConfigureAwait(false);
        var data = new byte[2];
        var count = await stream.ReadAtLeastAsync(data.AsMemory(), data.Length, false, token)
            .ConfigureAwait(false);
        return count == 1 && data[0] == (byte)'1' ? true :
            count == 1 && data[0] == (byte)'0' ? false :
            throw new InvalidDataException("A deployment journal marker is malformed.");
    }

    private static ValueTask WriteOnceAsync(string path, byte[] marker, CancellationToken token) =>
        WriteAtomicAsync(path, marker, overwrite: false, token);

    private static async ValueTask WriteAtomicAsync(string path, byte[] marker, bool overwrite, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(marker, token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
