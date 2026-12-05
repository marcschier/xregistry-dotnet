// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace XRegistry.Federation.Tests;

public sealed class HttpsDeploymentCrashTests
{
    private const string ChildDirectory = "XREGISTRY_DEPLOYMENT_CRASH_TEST_DIRECTORY";
    private const string ChildPoint = "XREGISTRY_DEPLOYMENT_CRASH_TEST_POINT";
    private const int SqliteIoErrTruncate = 1546;
    private static readonly RegistryPath s_group = RegistryPath.Parse("/gs/g");
    private static readonly RegistryPath s_target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
    private static readonly byte[] s_document = [0xff, 0x00, 0x0a];
    private static readonly DeploymentDescriptor s_descriptor = new((ulong)s_document.Length,
        "sha256:" + Convert.ToHexString(SHA256.HashData(s_document)).ToLowerInvariant(), "application/octet-stream");
    private static readonly RegistryJson s_metadata = RegistryJson.Parse("""{"name":"published"}""");

    [Test]
    public async Task AbruptExitDoesNotSplitDurableUploadAndPublication()
    {
        if (Environment.GetEnvironmentVariable(ChildDirectory) is { } childDirectory &&
            Environment.GetEnvironmentVariable(ChildPoint) is { } point)
        {
            await RunChildAsync(childDirectory, point);
            return;
        }

        foreach (var crash in new[] { "append", "before-commit", "after-commit" })
        {
            var directory = Directory.CreateTempSubdirectory("xregistry-deployment-crash-");
            try
            {
                var storePath = Directory.CreateDirectory(Path.Combine(directory.FullName, "store")).FullName;
                Directory.CreateDirectory(Path.Combine(directory.FullName, "spool"));
                HttpsDeploymentReply.Stage stage;
                int baselineEvents;
                using (var files = LocalFileStore.Initialize(storePath))
                using (var persistence = new LocalRegistryPersistence(files))
                {
                    var engine = OpenEngine(persistence);
                    await engine.ExecuteAsync(new(RegistryAction.Replace, s_group) { Metadata = RegistryJson.Parse("{}") }, new(Caller()));
                    using var receiver = OpenReceiver(engine, directory.FullName);
                    _ = await receiver.ProvisionGrantAsync(new("alice", s_group, "rs", ["r"], ["name"]));
                    stage = (HttpsDeploymentReply.Stage)await Send(receiver,
                        new DeploymentRequest.Begin(s_target, DeploymentMode.Create, s_descriptor));
                    if (crash != "append")
                    {
                        _ = await Send(receiver, new DeploymentRequest.Append(stage.Id, 0, s_document));
                        stage = stage with { NextOffset = s_descriptor.Size };
                    }
                    using var snapshot = await persistence.ReadSnapshotAsync();
                    baselineEvents = snapshot.GetChildren("$events").Count();
                }

                await CrashChildAsync(directory.FullName, crash);

                using var reopened = await ReopenAfterExitAsync(storePath);
                using var retained = new LocalRegistryPersistence(reopened);
                using var resumed = OpenReceiver(OpenEngine(retained), directory.FullName);
                using (var snapshot = await retained.ReadSnapshotAsync())
                {
                    var committed = crash == "after-commit";
                    await Assert.That(snapshot.Find(s_target.ToXid()) is not null).IsEqualTo(committed);
                    await Assert.That(snapshot.GetChildren("$events").Count()).IsEqualTo(baselineEvents + (committed ? 1 : 0));
                    if (committed)
                    {
                        await using var exact = snapshot.OpenDocument(s_target.ToXid());
                        var actual = new byte[s_document.Length];
                        await exact.ReadExactlyAsync(actual);
                        await Assert.That(Convert.ToHexString(actual)).IsEqualTo(Convert.ToHexString(s_document));
                        var missing = (HttpsDeploymentReply.Error)await Send(resumed, new DeploymentRequest.InspectStage(s_target, stage.Id));
                        await Assert.That(missing.Code).IsEqualTo("stage_unavailable");
                    }
                    else
                    {
                        var observed = (HttpsDeploymentReply.Stage)await Send(resumed, new DeploymentRequest.InspectStage(s_target, stage.Id));
                        await Assert.That(observed).IsEqualTo(stage);
                    }
                }
                var spool = Path.Combine(directory.FullName, "spool", stage.Id + ".part");
                await Assert.That(File.Exists(spool)).IsTrue();
                if (crash == "after-commit")
                {
                    await Assert.That(await resumed.CollectExpiredStagesAsync()).IsEqualTo(0);
                }
                else
                {
                    if (crash == "append")
                    {
                        await Assert.That(new FileInfo(spool).Length).IsEqualTo((long)s_document.Length);
                        _ = await Send(resumed, new DeploymentRequest.Append(stage.Id, 0, s_document));
                        stage = stage with { NextOffset = s_descriptor.Size };
                    }
                    var inspection = (HttpsDeploymentReply.Inspection)await Send(resumed,
                        new DeploymentRequest.InspectTarget(s_target, []));
                    var published = (HttpsDeploymentReply.Committed)await Send(resumed,
                        new DeploymentRequest.Commit(stage.Id, inspection.Token!, s_metadata.RootElement), stage);
                    await Assert.That(published.Descriptor).IsEqualTo(s_descriptor);
                }
                await Assert.That(File.Exists(spool)).IsFalse();
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }

    private static async Task<LocalFileStore> ReopenAfterExitAsync(string path)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try { return LocalFileStore.Open(path); }
            catch (StorageException exception) when (OperatingSystem.IsWindows() && IsExitCleanupPending(exception) &&
                Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
            {
                // Windows can signal process exit before releasing file handles and WAL mappings.
                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }
        }
    }

    private static bool IsExitCleanupPending(StorageException exception) =>
        exception is
        {
            Failure: StorageFailure.WriterUnavailable,
            InnerException: IOException { HResult: unchecked((int)0x80070020) }
        } ||
        exception is
        {
            Failure: StorageFailure.InvalidStore,
            InnerException: SqliteException { SqliteExtendedErrorCode: SqliteIoErrTruncate }
        };

    private static async Task CrashChildAsync(string directory, string point)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The test process path is unavailable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyName = typeof(HttpsDeploymentCrashTests).Assembly.GetName().Name;
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll"));
        }
        start.ArgumentList.Add("--treenode-filter");
        start.ArgumentList.Add("/*/*/HttpsDeploymentCrashTests/AbruptExitDoesNotSplitDurableUploadAndPublication");
        start.ArgumentList.Add("--no-ansi");
        start.Environment[ChildDirectory] = directory;
        start.Environment[ChildPoint] = point;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The deployment crash probe did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            var ready = new FileInfo(Path.Combine(directory, "ready"));
            while (!ready.Exists || ready.Length == 0)
            {
                if (child.HasExited)
                {
                    throw new InvalidOperationException("The deployment crash probe exited before the fault boundary.\n" +
                        await output + await errors);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
                ready.Refresh();
            }
            child.Kill();
            await child.WaitForExitAsync(timeout.Token);
            await Assert.That(child.ExitCode).IsNotEqualTo(0);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private static async Task RunChildAsync(string directory, string point)
    {
        using var store = LocalFileStore.Open(Path.Combine(directory, "store"));
        using var persistence = new LocalRegistryPersistence(store);
        var probe = new CrashPersistence(persistence, directory, point);
        using var receiver = OpenReceiver(OpenEngine(probe), directory);
        var stage = (HttpsDeploymentReply.Stage)await Send(receiver, new DeploymentRequest.InspectStage(s_target, null));
        if (point == "append")
        {
            probe.Armed = true;
            _ = await Send(receiver, new DeploymentRequest.Append(stage.Id, 0, s_document));
        }
        else
        {
            var observed = (HttpsDeploymentReply.Inspection)await Send(receiver, new DeploymentRequest.InspectTarget(s_target, []));
            probe.Armed = true;
            _ = await Send(receiver, new DeploymentRequest.Commit(stage.Id, observed.Token!, s_metadata.RootElement), stage);
        }
        throw new InvalidOperationException("The deployment operation did not stop at the fault boundary.");
    }

    private static RegistryEngine OpenEngine(IRegistryPersistence persistence) => new(new()
    {
        RegistryId = "registry",
        PublicRoot = new("https://registry.example.test"),
        Model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""))
    }, persistence, new AllowPolicy());

    private static HttpsDeploymentReceiver OpenReceiver(RegistryEngine engine, string directory) => new(engine, new()
    {
        Registry = "registry",
        Binding = "https-deploy/1:crash-test",
        StagingDirectory = Path.Combine(directory, "spool")
    });

    private static ClaimsPrincipal Caller() => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "test"));

    private static async ValueTask<HttpsDeploymentReply> Send(HttpsDeploymentReceiver receiver, DeploymentRequest request,
        HttpsDeploymentReply.Stage? stage = null)
    {
        var reply = await receiver.ExecuteAsync(request, Caller(), "alice", CancellationToken.None);
        return HttpsDeploymentReply.Decode(request, reply.Status, HttpsDeploymentResponse.ContentType,
            HttpsDeploymentResponse.CacheControl, reply.Body, new(), stage);
    }

    private sealed class CrashPersistence(IRegistryPersistence inner, string directory, string point) : IRegistryPersistence
    {
        internal bool Armed { get; set; }
        public bool IsReadOnly => inner.IsReadOnly;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default)
        {
            var commit = await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            if (!Armed) { return commit; }
            return new CrashCommit(commit, directory, point);
        }
    }

    private sealed class CrashCommit(IRegistryCommit inner, string directory, string point) : IRegistryCommit
    {
        public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
        {
            if (point == "after-commit") { _ = await inner.CommitAsync(cancellationToken); }
            using (var marker = new FileStream(Path.Combine(directory, "ready"), FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.ReadWrite))
            {
                marker.WriteByte(1);
                marker.Flush(flushToDisk: true);
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }

        public void Dispose() => inner.Dispose();
    }

    private sealed class AllowPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }
}
