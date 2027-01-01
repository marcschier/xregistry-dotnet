// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;

namespace XRegistry.OpcUa.Tests;

public partial class OpcUaRegistryReaderTests
{
    private static readonly NodeId File = new("Model", 1);
    private static readonly NodeId SingleGroupRoot = new("single-group-root", 1);
    private static readonly NodeId GroupNode = new("group-team-a", 1);
    private static readonly NodeId LogicalResourceNode = new("logical-schema-a", 1);
    private static readonly NodeId VersionsNode = new("schema-a-versions", 1);
    private static readonly NodeId DefaultVersionNode = new("schema-a-default-v1", 1);
    private static readonly NodeId VersionTwoNode = new("schema-a-v2", 1);
    private static readonly NodeId ResourceType = new("ResourceType", 1);
    private static readonly NodeId ResourceVersionsType = new("ResourceVersionsType", 1);
    private static readonly NodeId AttributesType = new("AttributesType", 1);
    private static readonly NodeId GroupType = new("GroupType", 1);
    private static readonly NodeId GroupCollectionType = new("GroupCollectionType", 1);
    private static readonly NodeId ResourceCollectionType = new("ResourceCollectionType", 1);
    private static readonly NodeId SchemaCollection = new("schema-folder", 1);
    private static readonly NodeId TeamsView = new("teams-view", 1);
    private static readonly NodeId DivisionsView = new("divisions-view", 1);
    private static readonly NodeId TeamsGroup = new("teams-shared", 1);
    private static readonly NodeId DivisionsGroup = new("divisions-shared", 1);
    private const string TestModel =
        """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema"}}}}}""";
    private const string NamedCollectionsModel =
        """{"groups":{"teams":{"singular":"team"},"divisions":{"singular":"division"}}}""";

    [Test]
    [Arguments(1u)]
    [Arguments(2u)]
    [Arguments(3u)]
    [Arguments(4u)]
    [Arguments(uint.MaxValue)]
    public async Task FileTransfersApplyBufferLimitAlongsideChunkAndCaptureBudgets(uint limit)
    {
        var session = new FakeSession { FileBufferLimit = limit };
        var reader = await ValidatedReader(session, maxBytes: 5, chunkSize: 4);
        var effective = (int)Math.Min(4u, limit);
        byte[] expected = [1, 2, 3, 4, 5];
        session.Chunks.AddRange(expected.Chunk(effective));
        session.Chunks.Add([]);

        var bytes = await reader.ReadFileAsync(File);
        var writer = new OpcUaRegistryWriter(reader);
        await writer.ReplaceFileDocumentAsync(File, expected);

        await Assert.That(Convert.ToHexString(bytes)).IsEqualTo("0102030405");
        await Assert.That(session.FileReadLengths.All(length => length > 0 && length <= effective)).IsTrue();
        await Assert.That(session.FileReadLengths[^1]).IsEqualTo(1);
        await Assert.That(Convert.ToHexString(session.WrittenChunks.SelectMany(chunk => chunk).ToArray()))
            .IsEqualTo("0102030405");
        await Assert.That(string.Join("|", session.WrittenChunks.Select(chunk => chunk.Length)))
            .IsEqualTo(string.Join("|", expected.Chunk(effective).Select(chunk => chunk.Length)));
        await Assert.That(session.BufferLimitFiles)
            .IsEquivalentTo(new[] { File, File }, EqualityComparer<NodeId>.Default);
        await Assert.That(session.Closed).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileTransfersRetainConfiguredChunksWhenNoBufferLimitIsDeclared(bool write)
    {
        var session = new FakeSession();
        var reader = await ValidatedReader(session, maxBytes: 10, chunkSize: 2);
        byte[] expected = [1, 2, 3];
        if (write)
        {
            await new OpcUaRegistryWriter(reader).ReplaceFileDocumentAsync(File, expected);
            await Assert.That(string.Join("|", session.WrittenChunks.Select(chunk => chunk.Length))).IsEqualTo("2|1");
            await Assert.That(Convert.ToHexString(session.WrittenChunks.SelectMany(chunk => chunk).ToArray()))
                .IsEqualTo("010203");
        }
        else
        {
            session.Chunks.AddRange([new byte[] { 1, 2 }, new byte[] { 3 }, Array.Empty<byte>()]);
            var bytes = await reader.ReadFileAsync(File);
            await Assert.That(Convert.ToHexString(bytes)).IsEqualTo("010203");
            await Assert.That(string.Join("|", session.FileReadLengths)).IsEqualTo("2|2|2");
        }
        await Assert.That(session.BufferLimitFiles.Single()).IsEqualTo(File);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, 0u)]
    [Arguments(true, 0u)]
    [Arguments(false, 1u)]
    [Arguments(true, 1u)]
    public async Task EmptyFileTransfersRequireUsableLimitAndRetainOpenCloseLifecycle(bool write, uint limit)
    {
        var session = new FakeSession { FileBufferLimit = limit };
        var reader = await ValidatedReader(session);
        session.FileSizes.Enqueue(0);
        session.FileSizes.Enqueue(0);
        session.Chunks.Add([]);
        Func<Task> transfer = async () =>
        {
            if (write) await new OpcUaRegistryWriter(reader).ReplaceFileDocumentAsync(File, ReadOnlyMemory<byte>.Empty);
            else await Assert.That((await reader.ReadFileAsync(File)).Length).IsEqualTo(0);
        };
        if (limit == 0)
        {
            var error = await Assert.ThrowsAsync<FederationException>(transfer);
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        }
        else
        {
            await transfer();
            if (!write) await Assert.That(session.FileReadLengths.Single()).IsEqualTo(1);
        }
        await Assert.That(session.Opened).IsEqualTo(limit == 0 ? 0 : 1);
        await Assert.That(session.Closed).IsEqualTo(limit == 0 ? 0 : 1);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
        await Assert.That(session.BufferLimitFiles.Single()).IsEqualTo(File);
    }

    [Test]
    [Arguments(false, "zero")]
    [Arguments(true, "zero")]
    [Arguments(false, "error")]
    [Arguments(true, "error")]
    [Arguments(false, "cancel")]
    [Arguments(true, "cancel")]
    public async Task FileTransfersRejectUnusableBufferLimitsBeforeAcquiringHandles(bool write, string failureKind)
    {
        using var cancellation = new CancellationTokenSource();
        var native = new FederationException(FederationErrorCode.PolicyDenied, "Limit read denied.");
        var session = new FakeSession
        {
            FileBufferLimit = failureKind == "zero" ? 0u : 2u,
            BufferLimitFailure = failureKind == "error" ? native : null,
            AfterBufferLimitRead = failureKind == "cancel" ? cancellation.Cancel : null
        };
        var reader = await ValidatedReader(session);
        Func<Task> transfer = async () =>
        {
            if (write)
            {
                await new OpcUaRegistryWriter(reader).ReplaceFileDocumentAsync(File, new byte[] { 1 }, cancellationToken: cancellation.Token);
            }
            else
            {
                _ = await reader.ReadFileAsync(File, cancellation.Token);
            }
        };
        if (failureKind == "cancel")
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(transfer);
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(transfer);
            await Assert.That(error!.Code).IsEqualTo(failureKind == "zero"
                ? FederationErrorCode.UnsupportedOperation : FederationErrorCode.PolicyDenied);
            if (failureKind == "error")
            {
                await Assert.That(ReferenceEquals(error, native)).IsTrue();
            }
        }
        await Assert.That(session.Opened).IsEqualTo(0);
        await Assert.That(session.FileReads).IsEqualTo(0);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(0);
    }

    [Test]
    public async Task CreationHandleClosesBeforeLimitAcquisitionFailureWithoutReopening()
    {
        var session = new FakeSession();
        var reader = await ValidatedReader(session);
        var failure = new FederationException(FederationErrorCode.Unavailable, "Limit read failed.");
        session.BufferLimitFailure = failure;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await new OpcUaRegistryWriter(reader).CompleteCreatedResourceDocumentAsync(new(session, session.SessionIdentity, File, 42),
                new byte[] { 1, 2 }));

        await Assert.That(ReferenceEquals(error, failure)).IsTrue();
        await Assert.That(session.LastClosedHandle).IsEqualTo(42u);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(session.Opened).IsEqualTo(0);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task FileReadConfirmsKnownSizeThroughEofAndCloses(int length)
    {
        var session = new FakeSession();
        session.FileSizes.Enqueue((ulong)length);
        session.FileSizes.Enqueue((ulong)length);
        var expected = Enumerable.Range(1, length).Select(i => (byte)i).ToArray();
        session.Chunks.AddRange(expected.Chunk(2));
        session.Chunks.Add([]);
        var reader = await ValidatedReader(session, maxBytes: 4, chunkSize: 2);

        var bytes = await reader.ReadFileAsync(File);

        await Assert.That(bytes).IsEquivalentTo(expected, EqualityComparer<byte>.Default);
        await Assert.That(session.FileSizeReads).IsEqualTo(2);
        await Assert.That(session.FileSizes.Count).IsEqualTo(0);
        await Assert.That(session.Chunks.Count).IsEqualTo(0);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    [Arguments(5UL)]
    [Arguments(ulong.MaxValue)]
    public async Task FileReadRejectsReportedSizeAboveBudgetBeforeOpen(ulong size)
    {
        var session = new FakeSession();
        session.FileSizes.Enqueue(size);
        var reader = await ValidatedReader(session, maxBytes: 4);

        var error = await Assert.ThrowsAsync<FederationException>(async () => await reader.ReadFileAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(session.FileSizeReads).IsEqualTo(1);
        await Assert.That(session.Opened).IsEqualTo(0);
        await Assert.That(session.FileReads).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(0);
    }

    [Test]
    [Arguments(0UL, 1)]
    [Arguments(1UL, 0)]
    [Arguments(2UL, 1)]
    [Arguments(1UL, 2)]
    public async Task FileReadRejectsEofOrBytesThatContradictKnownSize(ulong size, int length)
    {
        var closeFailure = new IOException("Synthetic Size capture cleanup failure.");
        var session = new FakeSession { CloseFailure = closeFailure };
        session.FileSizes.Enqueue(size);
        if (length > 0)
        {
            session.Chunks.Add(Enumerable.Range(1, length).Select(i => (byte)i).ToArray());
        }
        session.Chunks.Add([]);
        var reader = await ValidatedReader(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () => await reader.ReadFileAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.FileSizeReads).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(ReferenceEquals(error.Data["OpcUa.FileCloseFailure"], closeFailure)).IsTrue();
    }

    [Test]
    [Arguments("unchanged")]
    [Arguments("larger")]
    [Arguments("smaller")]
    [Arguments("lost")]
    [Arguments("unknown")]
    [Arguments("learned")]
    [Arguments("learned-wrong")]
    public async Task FileReadRechecksSizeBeforeClosingAndAcceptsOnlyMatchingObservations(string change)
    {
        var session = new FakeSession { Chunks = { new byte[] { 1, 2 }, Array.Empty<byte>() } };
        session.FileSizes.Enqueue(change is "unknown" or "learned" or "learned-wrong" ? null : 2UL);
        session.FileSizes.Enqueue(change switch
        {
            "larger" or "learned-wrong" => 3UL,
            "smaller" => 1UL,
            "lost" or "unknown" => null,
            _ => 2UL
        });
        var reader = await ValidatedReader(session);
        var observedWhileOpen = false;
        session.AfterSizeRead = () => observedWhileOpen = session.Opened == 1 && session.Closed == 0;
        if (change is "unchanged" or "unknown" or "learned")
        {
            var bytes = await reader.ReadFileAsync(File);
            await Assert.That(bytes).IsEquivalentTo(new byte[] { 1, 2 }, EqualityComparer<byte>.Default);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await reader.ReadFileAsync(File));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        await Assert.That(observedWhileOpen).IsTrue();
        await Assert.That(session.FileSizeReads).IsEqualTo(2);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryPropertiesIncludeActiveConditionalAttributes(bool useDefault)
    {
        const string model = """
            {"attributes":{"mode":{"type":"string","required":true,"default":"on","ifvalues":{
              "on":{"siblingattributes":{"extra":{"type":"string","required":true}}}
            }}},"groups":{"teams":{"singular":"team"}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["root:Mode"] = Value("\"ON\"", BuiltInType.String),
                ["root:Extra"] = Value("\"registry-value\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        var references = new List<OpcUaReference>
        {
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef("Extra", "root")
        };
        if (!useDefault)
        {
            references.Add(VariableRef("Mode", "root"));
        }
        session.BrowsePages[File] = new([new(references)]);

        var registry = await reader.ReadRegistryPropertiesAsync(File);

        await Assert.That(registry.GetProperty("mode").GetString()).IsEqualTo(useDefault ? "on" : "ON");
        await Assert.That(registry.GetProperty("extra").GetString()).IsEqualTo("registry-value");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task FileReadSizeFailureOrCancellationRetainsCleanupAndPreventsByteResults(
        bool afterEof, bool cancelled)
    {
        var session = new FakeSession { Chunks = { Array.Empty<byte>() } };
        var reader = await ValidatedReader(session);
        using var cancellation = new CancellationTokenSource();
        var failure = new FederationException(FederationErrorCode.PolicyDenied, "Size denied.");
        var cleanup = new IOException("Size cleanup failed.");
        session.CloseFailure = cleanup;
        session.AfterSizeRead = () =>
        {
            if (session.FileSizeReads == (afterEof ? 2 : 1))
            {
                if (cancelled)
                {
                    cancellation.Cancel();
                }
                else
                {
                    session.SizeFailure = failure;
                }
            }
        };
        Exception error;
        if (cancelled)
        {
            error = (await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await reader.ReadFileAsync(File, cancellation.Token)))!;
            await Assert.That(((OperationCanceledException)error).CancellationToken).IsEqualTo(cancellation.Token);
        }
        else
        {
            error = (await Assert.ThrowsAsync<FederationException>(
                async () => await reader.ReadFileAsync(File, cancellation.Token)))!;
            await Assert.That(ReferenceEquals(error, failure)).IsTrue();
        }
        await Assert.That(session.Opened).IsEqualTo(afterEof ? 1 : 0);
        await Assert.That(session.Closed).IsEqualTo(afterEof ? 1 : 0);
        await Assert.That(error.Data.Contains("OpcUa.FileCloseFailure")).IsEqualTo(afterEof);
        if (afterEof)
        {
            await Assert.That(ReferenceEquals(error.Data["OpcUa.FileCloseFailure"], cleanup)).IsTrue();
            await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        }
    }

    [Test]
    public async Task FileReadContinuesPastShortReadsUntilAnEmptyChunkThenCloses()
    {
        var session = new FakeSession { Chunks = { new byte[] { 1, 2 }, new byte[] { 3 }, Array.Empty<byte>() } };
        var reader = await ValidatedReader(session);

        var data = await reader.ReadFileAsync(File);

        await Assert.That(data).IsEquivalentTo(new byte[] { 1, 2, 3 }, EqualityComparer<byte>.Default);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.OpenMode).IsEqualTo((byte)1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    public async Task FileReadRequestsOnlyRemainingBudgetAndProbesExactLimitForEof(int size)
    {
        var session = new FakeSession();
        if (size > 0)
        {
            session.Chunks.Add(Enumerable.Range(1, Math.Min(size, 3)).Select(value => (byte)value).ToArray());
        }
        if (size >= 4)
        {
            session.Chunks.Add([4]);
        }
        if (size == 5)
        {
            session.Chunks.Add([5]);
        }
        session.Chunks.Add([]);
        var reader = await ValidatedReader(session, maxBytes: 4, chunkSize: 64);

        if (size <= 4)
        {
            var bytes = await reader.ReadFileAsync(File);
            await Assert.That(bytes).IsEquivalentTo(
                Enumerable.Range(1, size).Select(value => (byte)value).ToArray(), EqualityComparer<byte>.Default);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await reader.ReadFileAsync(File));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(session.Chunks.Count).IsEqualTo(1);
        }
        var expectedLengths = size switch
        {
            0 => new[] { 4 },
            3 => new[] { 4, 1 },
            _ => new[] { 4, 1, 1 }
        };
        await Assert.That(session.FileReadLengths).IsEquivalentTo(expectedLengths, EqualityComparer<int>.Default);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileReadRejectsChunkLargerThanRequestAndRetainsCloseFailure(bool closeFails)
    {
        var closeFailure = new IOException("Synthetic Close failure.");
        var session = new FakeSession
        {
            Chunks = { new byte[] { 1, 2, 3 }, Array.Empty<byte>() },
            CloseFailure = closeFails ? closeFailure : null
        };
        var reader = await ValidatedReader(session, maxBytes: 100, chunkSize: 2);

        var failure = await Assert.ThrowsAsync<FederationException>(async () => await reader.ReadFileAsync(File));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("more bytes than requested");
        await Assert.That(session.FileReadLengths.Single()).IsEqualTo(2);
        await Assert.That(session.Chunks.Count).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(failure.Data.Contains("OpcUa.FileCloseFailure")).IsEqualTo(closeFails);
        if (closeFails)
        {
            await Assert.That(ReferenceEquals(failure.Data["OpcUa.FileCloseFailure"], closeFailure)).IsTrue();
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task FileReadRespectsChunkCapBeforeRemainingBudgetAndEofProbe(int chunkSize)
    {
        var contents = new byte[] { 1, 2, 3, 4, 5 };
        var session = new FakeSession();
        session.Chunks.AddRange(contents.Chunk(chunkSize));
        session.Chunks.Add([]);
        var reader = await ValidatedReader(session, maxBytes: contents.Length, chunkSize: chunkSize);

        var bytes = await reader.ReadFileAsync(File);

        await Assert.That(bytes).IsEquivalentTo(contents, EqualityComparer<byte>.Default);
        var expectedLengths = chunkSize switch
        {
            1 => new[] { 1, 1, 1, 1, 1, 1 },
            2 => new[] { 2, 2, 1, 1 },
            _ => new[] { 3, 2, 1 }
        };
        await Assert.That(session.FileReadLengths).IsEquivalentTo(expectedLengths, EqualityComparer<int>.Default);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.Chunks.Count).IsEqualTo(0);
    }

    [Test]
    public async Task CancelledFileReadDoesNotOpenHandle()
    {
        var session = new FakeSession { Chunks = { Array.Empty<byte>() } };
        var reader = await ValidatedReader(session);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await reader.ReadFileAsync(File, cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.Opened).IsEqualTo(0);
        await Assert.That(session.FileReads).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(0);
    }

    [Test]
    [Arguments("open", false)]
    [Arguments("open", true)]
    [Arguments("chunk", false)]
    [Arguments("chunk", true)]
    [Arguments("eof", false)]
    [Arguments("eof", true)]
    public async Task FileReadCancellationStopsIgnoredTokenAndClosesTransferredHandle(
        string phase, bool closeFails)
    {
        using var cancellation = new CancellationTokenSource();
        var cleanup = new IOException("Synthetic file Close failure.");
        var session = new FakeSession
        {
            Chunks = { phase == "chunk" ? new byte[] { 1 } : Array.Empty<byte>(), Array.Empty<byte>() },
            AfterOpen = phase == "open" ? cancellation.Cancel : null,
            AfterRead = phase == "open" ? null : cancellation.Cancel,
            CloseFailure = closeFails ? cleanup : null
        };
        var reader = await ValidatedReader(session);

        var error = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await reader.ReadFileAsync(File, cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.FileReads).IsEqualTo(phase == "open" ? 0 : 1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.LastClosedHandle).IsEqualTo(7u);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(error.Data.Contains("OpcUa.FileCloseFailure")).IsEqualTo(closeFails);
        if (closeFails)
        {
            await Assert.That(ReferenceEquals(error.Data["OpcUa.FileCloseFailure"], cleanup)).IsTrue();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileReadCancellationDuringSuccessfulClosePreventsReturningBytes(bool empty)
    {
        using var cancellation = new CancellationTokenSource();
        var session = new FakeSession { AfterClose = cancellation.Cancel };
        if (!empty)
        {
            session.Chunks.Add([1, 2]);
        }
        session.Chunks.Add([]);
        var reader = await ValidatedReader(session);

        var error = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await reader.ReadFileAsync(File, cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.FileReads).IsEqualTo(empty ? 1 : 2);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(error.Data.Contains("OpcUa.FileCloseFailure")).IsFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task FileReadCancellationDuringCleanupDoesNotReplaceExistingFailure(
        bool readFails, bool closeFails)
    {
        using var cancellation = new CancellationTokenSource();
        var readFailure = new IOException("Synthetic read failure.");
        var closeFailure = new FederationException(FederationErrorCode.PolicyDenied, "Synthetic Close failure.");
        var session = new FakeSession
        {
            Chunks = { Array.Empty<byte>() },
            ReadFailure = readFails ? readFailure : null,
            CloseFailure = closeFails ? closeFailure : null,
            AfterClose = cancellation.Cancel,
            BeforeClose = cancellation.Cancel
        };
        var reader = await ValidatedReader(session);

        if (readFails)
        {
            var error = await Assert.ThrowsAsync<IOException>(
                async () => await reader.ReadFileAsync(File, cancellation.Token));
            await Assert.That(ReferenceEquals(error, readFailure)).IsTrue();
            await Assert.That(error!.Data.Contains("OpcUa.FileCloseFailure")).IsEqualTo(closeFails);
            if (closeFails)
            {
                await Assert.That(ReferenceEquals(error.Data["OpcUa.FileCloseFailure"], closeFailure)).IsTrue();
            }
        }
        else if (closeFails)
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await reader.ReadFileAsync(File, cancellation.Token));
            await Assert.That(ReferenceEquals(error, closeFailure)).IsTrue();
        }
        else
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await reader.ReadFileAsync(File, cancellation.Token));
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    public async Task ReadFailureIsRetainedWhenCloseAlsoFails()
    {
        var session = new FakeSession { ReadFailure = new InvalidOperationException("read"), CloseFailure = new InvalidOperationException("close") };
        var reader = await ValidatedReader(session);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await reader.ReadFileAsync(File));

        await Assert.That(error!.Message).IsEqualTo("read");
        await Assert.That(error.Data.Contains("OpcUa.FileCloseFailure")).IsTrue();
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task CloseFailureAfterCompleteReadIsReported()
    {
        var session = new FakeSession { Chunks = { Array.Empty<byte>() }, CloseFailure = new InvalidOperationException("close") };
        var reader = await ValidatedReader(session);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadFileAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
    }

    [Test]
    [Arguments(FederationErrorCode.PolicyDenied, false)]
    [Arguments(FederationErrorCode.NotFound, false)]
    [Arguments(FederationErrorCode.Unavailable, false)]
    [Arguments(FederationErrorCode.PolicyDenied, true)]
    [Arguments(FederationErrorCode.NotFound, true)]
    [Arguments(FederationErrorCode.Unavailable, true)]
    public async Task FileReadPreservesClassifiedCloseFailureAndOriginalOperationError(
        FederationErrorCode code, bool readFails)
    {
        var nativeFailure = new ServiceResultException(StatusCodes.BadSessionIdInvalid);
        var closeFailure = new FederationException(code, "Close failed.", "Retained diagnostic.", nativeFailure);
        var readFailure = readFails ? new InvalidOperationException("read") : null;
        var session = new FakeSession
        {
            Chunks = { new byte[] { 1, 2 }, Array.Empty<byte>() },
            ReadFailure = readFailure,
            CloseFailure = closeFailure
        };
        var reader = await ValidatedReader(session);

        if (readFails)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await reader.ReadFileAsync(File));
            await Assert.That(ReferenceEquals(error, readFailure)).IsTrue();
            await Assert.That(ReferenceEquals(error!.Data["OpcUa.FileCloseFailure"], closeFailure)).IsTrue();
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadFileAsync(File));
            await Assert.That(ReferenceEquals(error, closeFailure)).IsTrue();
            await Assert.That(error!.Code).IsEqualTo(code);
            await Assert.That(error.Diagnostic).IsEqualTo("Retained diagnostic.");
            await Assert.That(ReferenceEquals(error.InnerException, nativeFailure)).IsTrue();
        }
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.ClosedFiles.Single()).IsEqualTo(File);
        await Assert.That(session.LastClosedHandle).IsEqualTo(7u);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    public async Task BrowseFailureRetainsContinuationReleaseFailureDiagnostic()
    {
        var session = new FakeSession
        {
            BrowseNextFailure = new FederationException(FederationErrorCode.Unavailable, "browse"),
            ReleaseFailure = new InvalidOperationException("release")
        };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([Ref("a")], [9]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.BrowseAllAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(error.Data.Contains("OpcUa.ContinuationReleaseFailure")).IsTrue();
    }

    [Test]
    public async Task DoesNotReleaseContinuationAlreadyConsumedBySuccessfulBrowseNext()
    {
        var failure = new FederationException(FederationErrorCode.InvalidPackage, "mapping failed");
        failure.Data["OpcUa.ContinuationConsumed"] = true;
        var session = new FakeSession { BrowseNextFailure = failure };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([Ref("component")], [3]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.BrowseAllAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.Released.Count).IsEqualTo(0);
    }

    [Test]
    public async Task OversizedFileFailsWithLimitAndStillCloses()
    {
        var session = new FakeSession { Chunks = { new byte[] { 1, 2, 3 }, new byte[] { 4, 5, 6 } } };
        var reader = await ValidatedReader(session, maxBytes: 4);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadFileAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    [Arguments("first")]
    [Arguments("next")]
    [Arguments("last")]
    [Arguments("failure")]
    public async Task OrdinaryBrowseNeverContinuesOrReleasesInAReplacementSession(string phase)
    {
        var session = new FakeSession { SessionIdentity = new NodeId("original", 1) };
        var reader = await ValidatedReader(session);
        var replacement = new NodeId("replacement", 1);
        session.Pages.Enqueue(new([Ref("first")], [1]));
        var calls = 0;
        if (phase == "first") { session.BeforeBrowse = _ => session.SessionIdentity = replacement; }
        session.NextPage = (point, _) =>
        {
            calls++;
            session.SessionIdentity = replacement;
            if (phase == "failure") { throw new FederationException(FederationErrorCode.Unavailable, "interrupted"); }
            return ValueTask.FromResult(new OpcUaBrowsePage([Ref("next")], phase == "last" || point[0] != 1 ? null : [2]));
        };
        var failure = await Assert.ThrowsAsync<FederationException>(async () => await reader.BrowseAllAsync(File));
        await Assert.That(failure!.Code).IsEqualTo(phase == "failure" ? FederationErrorCode.Unavailable :
            FederationErrorCode.InconsistentSnapshot);
        await Assert.That(calls).IsEqualTo(phase == "first" ? 0 : 1);
        await Assert.That(session.Released).IsEmpty();
        await Assert.That(failure.Data.Contains("OpcUa.ContinuationReleaseFailure")).IsEqualTo(phase != "last");
    }

    [Test]
    [Arguments("existing")]
    [Arguments("absent")]
    [Arguments("refresh")]
    [Arguments("denied")]
    [Arguments("replaced")]
    [Arguments("wrong-type")]
    [Arguments("missing")]
    public async Task NamespaceExportRefreshIsExplicitAndSeparateFromFileReading(string scenario)
    {
        var session = new FakeSession { SessionIdentity = new NodeId("first", 1) };
        var reader = await ValidatedReader(session, chunkSize: 4);
        var metadata = new NodeId("namespace", 1);
        var file = new NodeId("xml", 1);
        var type = scenario == "wrong-type" ? ObjectTypeIds.FileType : ObjectTypeIds.AddressSpaceFileType;
        var relation = scenario == "existing" ? new NodeId("specialized", 1) : ReferenceTypeIds.HasComponent;
        session.Subtypes.Add((relation, ReferenceTypeIds.HasComponent));
        session.BrowsePages[metadata] = new([new([
            new(new NodeId("decoy", 1), new QualifiedName("NamespaceFile", 1), NodeClass.Object,
                ObjectTypeIds.AddressSpaceFileType, ReferenceTypeIds.HasComponent)
        ], [1])]);
        session.Pages.Enqueue(new(scenario == "missing" ? [] :
            [new(file, new QualifiedName("NamespaceFile", 0), NodeClass.Object, type, relation)]));
        session.Chunks.AddRange(["<a"u8.ToArray(), "/>"u8.ToArray(), []]);
        var calls = 0;
        session.ExportNamespace = target =>
        {
            if (target != file || session.Opened != 0) { throw new InvalidOperationException("Wrong file or Call order."); }
            calls++;
            if (scenario == "denied") { throw new FederationException(FederationErrorCode.PolicyDenied, "denied"); }
            if (scenario == "replaced") { session.SessionIdentity = new NodeId("second", 1); }
            if (scenario == "refresh") { session.Chunks[0] = "<b"u8.ToArray(); }
            return scenario != "absent";
        };
        ValueTask<OpcUaNamespaceFile> Read() => reader.ReadNamespaceFileAsync(metadata, refresh: scenario != "existing");
        if (scenario is "denied" or "replaced" or "missing" or "wrong-type")
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await Read());
            await Assert.That(error!.Code).IsEqualTo(scenario switch
            {
                "denied" => FederationErrorCode.PolicyDenied,
                "missing" => FederationErrorCode.NotFound,
                "wrong-type" => FederationErrorCode.InvalidPackage,
                _ => FederationErrorCode.InconsistentSnapshot
            });
            await Assert.That(session.Opened).IsZero();
        }
        else
        {
            var result = await Read();
            await Assert.That(result.Refreshed).IsEqualTo(scenario == "refresh");
            await Assert.That(System.Text.Encoding.UTF8.GetString(result.Bytes.Span)).IsEqualTo(scenario == "refresh" ? "<b/>" : "<a/>");
            await Assert.That(session.OpenedFiles.Single()).IsEqualTo(file);
            await Assert.That(session.OpenMode).IsEqualTo((byte)1);
            await Assert.That(session.FileReads).IsEqualTo(3);
            await Assert.That(session.FileClosedHandles.Single()).IsEqualTo((file, 7u));
        }
        await Assert.That(calls).IsEqualTo(scenario is "existing" or "missing" or "wrong-type" ? 0 : 1);
    }

    [Test]
    public async Task BrowseFollowsEveryContinuationPoint()
    {
        var session = new FakeSession();
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([Ref("a")], [1]));
        session.Pages.Enqueue(new([Ref("b")], [2]));
        session.Pages.Enqueue(new([Ref("c")]));

        var all = await reader.BrowseAllAsync(File);

        await Assert.That(string.Join(",", all.Select(r => r.BrowseName.Name))).IsEqualTo("a,b,c");
    }

    [Test]
    public async Task ExpiredContinuationPointNeverYieldsACompleteCollection()
    {
        var session = new FakeSession { BrowseNextFailure = new FederationException(FederationErrorCode.Unavailable, "expired") };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([Ref("a")], [1]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.BrowseAllAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
    }

    [Test]
    public async Task BudgetOverrunReleasesTheOutstandingContinuationPoint()
    {
        var session = new FakeSession();
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session, maxReferences: 1);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([Ref("a"), Ref("b")], [9]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.BrowseAllAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(session.Released.Single()).IsEquivalentTo(new byte[] { 9 }, EqualityComparer<byte>.Default);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task BrowsePageBudgetCountsInitialAndEmptyPages(int limit)
    {
        var session = new FakeSession();
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session, maxBrowsePages: limit);
        await reader.ReadSpecVersionAsync(File, _ => true);
        for (var index = 0; index < limit; index++)
        {
            session.Pages.Enqueue(new([], [(byte)(index + 1)]));
        }
        session.Pages.Enqueue(new([]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.BrowseAllAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(error.Message).IsEqualTo("The Browse result exceeds the page budget.");
        await Assert.That(session.Released.Single())
            .IsEquivalentTo(new byte[] { (byte)limit }, EqualityComparer<byte>.Default);
        await Assert.That(session.Pages.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task BrowsePageBudgetPermitsCompletionAtExactLimit(int limit)
    {
        var session = new FakeSession();
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session, maxBrowsePages: limit);
        await reader.ReadSpecVersionAsync(File, _ => true);
        for (var index = 0; index < limit - 1; index++)
        {
            session.Pages.Enqueue(new([], [1]));
        }
        session.Pages.Enqueue(new([Ref("final")]));

        var references = await reader.BrowseAllAsync(File);

        await Assert.That(references.Single().BrowseName.Name).IsEqualTo("final");
        await Assert.That(session.Released.Count).IsEqualTo(0);
        await Assert.That(session.Pages.Count).IsEqualTo(0);
    }

    [Test]
    public async Task BrowsePageBudgetRetainsReleaseFailureOnLimitError()
    {
        var failure = new IOException("Synthetic continuation release failure.");
        var session = new FakeSession { ReleaseFailure = failure };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session, maxBrowsePages: 1);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([], [7]));
        session.Pages.Enqueue(new([]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.BrowseAllAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(ReferenceEquals(error.Data["OpcUa.ContinuationReleaseFailure"], failure)).IsTrue();
        await Assert.That(session.Released.Single()).IsEquivalentTo(new byte[] { 7 }, EqualityComparer<byte>.Default);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task BrowsePageBudgetMustBePositive(int limit)
    {
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            _ = new OpcUaRegistryReader(new FakeSession(), maxBrowsePages: limit);
            await Task.CompletedTask;
        });

        await Assert.That(error!.ParamName).IsEqualTo("maxBrowsePages");
    }

    [Test]
    public async Task RootThatIsNotARegistryIsNotFoundNeverSubstituted()
    {
        var target = OpcUaFederationTargetTests.Target("""{"registryroot":"nsu=urn%3Axregistry;s=Registry"}""");
        var namespaces = new NamespaceTable(["http://opcfoundation.org/UA/", "urn:xregistry"]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await new OpcUaRegistryReader(new FakeSession { IsRegistry = false }).VerifyRootAsync(target, namespaces));
        var root = await new OpcUaRegistryReader(new FakeSession()).VerifyRootAsync(target, namespaces);

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(root.NamespaceIndex).IsEqualTo((ushort)1);
    }

    [Test]
    public async Task SpecVersionIsReadAndCheckedBeforeUse()
    {
        static FakeSession Components() { var s = new FakeSession(); s.Pages.Enqueue(new([SpecVersionRef()])); return s; }

        var version = await new OpcUaRegistryReader(Components()).ReadSpecVersionAsync(File, v => v.StartsWith("1.0", StringComparison.Ordinal));
        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await new OpcUaRegistryReader(Components()).ReadSpecVersionAsync(File, _ => false));

        await Assert.That(version).IsEqualTo("1.0-rc4");
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedVersion);
    }

    [Test]
    public async Task RejectedSpecVersionRecheckClearsThePreviouslyAcceptedSessionVersion()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([SpecVersionRef()]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadSpecVersionAsync(File, _ => false));
        var browseError = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.BrowseAllAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedVersion);
        await Assert.That(browseError!.Code).IsEqualTo(FederationErrorCode.UnsupportedVersion);
    }

    [Test]
    public async Task ModelAndCapabilitiesAreParsedFromTheirNamedFileObjects()
    {
        var session = new FakeSession { Chunks = { System.Text.Encoding.UTF8.GetBytes("{\"a\":1}"), Array.Empty<byte>(), System.Text.Encoding.UTF8.GetBytes("nope"), Array.Empty<byte>() } };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        session.Pages.Enqueue(new([FileRef("Model")]));
        session.Pages.Enqueue(new([FileRef("Capabilities")]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);

        using var model = await reader.ReadModelAsync(File);
        var error = await Assert.ThrowsAsync<FederationException>(async () => await reader.ReadCapabilitiesAsync(File));

        await Assert.That(model.RootElement.GetProperty("a").GetInt32()).IsEqualTo(1);
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.Closed).IsEqualTo(2);
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, true)]
    public async Task ModelDefinitionPreservesIncludeBudgetFailures(int depth, bool complete)
    {
        var session = new FakeSession();
        session.Chunks.AddRange([System.Text.Encoding.UTF8.GetBytes("""
            {"attributes":{"first":{"$include":"#/attributes/second"},"second":{"$include":"#/attributes/third"},
              "third":{"type":"string"}}}
            """), Array.Empty<byte>()]);
        session.Pages.Enqueue(new([SpecVersionRef()]));
        session.Pages.Enqueue(new([FileRef("Model")]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        var options = new RegistryModelCompilationOptions { MaxIncludeDepth = depth };
        if (complete)
        {
            var model = await reader.ReadModelDefinitionAsync(File, options);
            await Assert.That(model.Attributes["first"].Type).IsEqualTo(RegistryValueType.String);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadModelDefinitionAsync(File, options));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task ModelDefinitionObservesCancellationDuringCompilationAfterClosingFile()
    {
        var session = new FakeSession();
        session.Chunks.AddRange([
            """{"attributes":{"copy":{"$include":"#/attributes/source"},"source":{"type":"string"}}}"""u8.ToArray(),
            Array.Empty<byte>()]);
        session.Pages.Enqueue(new([SpecVersionRef()]));
        session.Pages.Enqueue(new([FileRef("Model")]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        using var cancellation = new CancellationTokenSource();

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.ReadModelDefinitionAsync(File, new() { ChargeWork = _ => cancellation.Cancel() }, cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    [Arguments(0u)]
    [Arguments(1u)]
    [Arguments(uint.MaxValue)]
    public async Task AtomicEpochReplacementNeverUsesUncheckedFileTransfer(uint epoch)
    {
        var (session, writer) = await WriterForResource();
        var opened = new OpcUaCreationFile(session, session.SessionIdentity, File, 42);
        var initialBrowses = session.BrowsedNodes.Count;
        var initialTransfers = session.FileOperations.Count;
        byte[] bytes = [1, 2];
        foreach (var replace in new Func<ValueTask>[]
        {
            () => writer.ReplaceFileDocumentAsync(File, bytes, expectedEpoch: epoch),
            () => writer.CompleteCreatedResourceDocumentAsync(opened, bytes, expectedEpoch: epoch),
            () => writer.ReplaceResourceDocumentAsync(SchemaCollection, "/teams/team-a", "schemas", "schema-a",
                ResourceType, bytes, expectedEpoch: epoch),
            async () => { _ = await writer.CreateOrReplaceResourceDocumentAsync(GroupNode, SchemaCollection,
                "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType, bytes, expectedEpoch: epoch); }
        })
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await replace());
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        }
        await Assert.That(session.MethodCalls).IsEmpty();
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(initialBrowses);
        await Assert.That(session.FileOperations.Count).IsEqualTo(initialTransfers);
        await writer.CompleteCreatedResourceDocumentAsync(opened, bytes);
        await Assert.That(session.WrittenChunks.Single()).IsEquivalentTo(bytes, EqualityComparer<byte>.Default);
    }

    [Test]
    public async Task FileDocumentWriteReplacesSuppliedFileTypeNode()
    {
        var (session, writer) = await WriterForResource();
        var file = new NodeId("Capabilities", 1);

        await writer.ReplaceFileDocumentAsync(file, new byte[] { 8, 9 });

        await Assert.That(session.LastOpenedFile).IsEqualTo(file);
        await Assert.That(session.OpenMode).IsEqualTo((byte)6);
        await Assert.That(session.WrittenChunks.Single())
            .IsEquivalentTo(new byte[] { 8, 9 }, EqualityComparer<byte>.Default);
        await Assert.That(session.Closed).IsEqualTo(2);
    }

    [Test]
    public async Task ResourceDocumentWriteAcceptsExactByteBudget()
    {
        var (session, writer) = await WriterForResource(maxBytes: 256, chunkSize: 128);

        await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
            ResourceType, new byte[256]);

        await Assert.That(session.WrittenChunks.Count).IsEqualTo(2);
        await Assert.That(session.WrittenChunks.Sum(chunk => chunk.Length)).IsEqualTo(256);
        await Assert.That(session.Closed).IsEqualTo(2);
    }

    [Test]
    public async Task MissingOrDuplicateComponentIsNotGuessed()
    {
        var none = new FakeSession();
        var twice = new FakeSession();
        var missingReader = new OpcUaRegistryReader(none);
        var duplicateReader = new OpcUaRegistryReader(twice);
        none.Pages.Enqueue(new([SpecVersionRef()]));
        twice.Pages.Enqueue(new([SpecVersionRef()]));
        await missingReader.ReadSpecVersionAsync(File, _ => true);
        await duplicateReader.ReadSpecVersionAsync(File, _ => true);
        none.Pages.Enqueue(new([]));
        twice.Pages.Enqueue(new([FileRef("Model"), FileRef("Model")]));

        var absent = await Assert.ThrowsAsync<FederationException>(async () => await missingReader.ReadModelAsync(File));
        var duplicate = await Assert.ThrowsAsync<FederationException>(async () => await duplicateReader.ReadModelAsync(File));

        await Assert.That(absent!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(duplicate!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    public async Task SpecVersionMustBeAStringVariableComponent()
    {
        var session = new FakeSession();
        session.Pages.Enqueue(new([new OpcUaReference(new NodeId("SpecVersion", 1),
            new QualifiedName("SpecVersion", 1), NodeClass.Object)]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await new OpcUaRegistryReader(session).ReadSpecVersionAsync(File, _ => true));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SpecVersionIgnoresSameNamedDataVariable(bool hasProperty, bool reverseBrowseOrder)
    {
        var reads = new List<NodeId>();
        var session = new FakeSession { AfterStringRead = reads.Add };
        var property = new OpcUaReference(new NodeId("property:SpecVersion", 1),
            new QualifiedName("SpecVersion", 1), NodeClass.Variable, VariableTypeIds.PropertyType,
            ReferenceTypeIds.HasProperty);
        var dataVariable = new OpcUaReference(new NodeId("data:SpecVersion", 1),
            new QualifiedName("SpecVersion", 1), NodeClass.Variable, VariableTypeIds.BaseDataVariableType,
            ReferenceTypeIds.HasComponent);
        var references = hasProperty ? new[] { property, dataVariable } : new[] { dataVariable };
        if (reverseBrowseOrder)
        {
            Array.Reverse(references);
        }
        session.Pages.Enqueue(new(references));
        var reader = new OpcUaRegistryReader(session);

        if (hasProperty)
        {
            var version = await reader.ReadSpecVersionAsync(File, value => value == "1.0-rc4");
            await Assert.That(version).IsEqualTo("1.0-rc4");
            await Assert.That(reads).IsEquivalentTo(new[] { property.Target }, EqualityComparer<NodeId>.Default);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await reader.ReadSpecVersionAsync(File, _ => true));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
            await Assert.That(reads.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments("subtype")]
    [Arguments("other-reference")]
    [Arguments("missing-reference")]
    [Arguments("missing-type")]
    [Arguments("wrong-type")]
    [Arguments("component-property")]
    public async Task SpecVersionRequiresAValidPropertyReferenceAndType(string kind)
    {
        var subtype = new NodeId("CustomHasProperty", 1);
        var referenceType = kind switch
        {
            "subtype" => subtype,
            "other-reference" => ReferenceTypeIds.Organizes,
            "missing-reference" => (NodeId?)null,
            "component-property" => ReferenceTypeIds.HasComponent,
            _ => ReferenceTypeIds.HasProperty
        };
        var definition = kind switch
        {
            "missing-type" => (NodeId?)null,
            "wrong-type" => VariableTypeIds.BaseDataVariableType,
            _ => VariableTypeIds.PropertyType
        };
        var session = new FakeSession();
        session.Subtypes.Add((subtype, ReferenceTypeIds.HasProperty));
        session.Pages.Enqueue(new([new OpcUaReference(new NodeId("SpecVersion", 1),
            new QualifiedName("SpecVersion", 1), NodeClass.Variable, definition, referenceType)]));
        var reader = new OpcUaRegistryReader(session);

        if (kind == "subtype")
        {
            await Assert.That(await reader.ReadSpecVersionAsync(File, _ => true)).IsEqualTo("1.0-rc4");
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await reader.ReadSpecVersionAsync(File, _ => true));
            await Assert.That(error!.Code).IsEqualTo(kind == "other-reference"
                ? FederationErrorCode.NotFound : FederationErrorCode.InvalidPackage);
        }
    }

    [Test]
    public async Task GenericVariableComponentReadsContinueToAcceptDataVariables()
    {
        var session = new FakeSession
        {
            StringValues = { ["data:State"] = "running" },
            JsonValues = { ["data:State"] = Value("\"running\"", BuiltInType.String) }
        };
        var reader = await ValidatedReader(session);
        session.Pages.Enqueue(new([DataVariableRef("State", "data")]));
        session.Pages.Enqueue(new([DataVariableRef("State", "data")]));

        var text = await reader.ReadStringComponentAsync(File, "State");
        var json = await reader.ReadJsonValueComponentAsync(File, "State");

        await Assert.That(text).IsEqualTo("running");
        await Assert.That(json.GetString()).IsEqualTo("running");
    }

    [Test]
    public async Task ModelComponentMustBeAFileTypeObject()
    {
        var session = new FakeSession();
        session.Pages.Enqueue(new([SpecVersionRef()]));
        session.Pages.Enqueue(new([new OpcUaReference(new NodeId("Model", 1),
            new QualifiedName("Model", 1), NodeClass.Object, ObjectTypeIds.BaseObjectType)]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);

        var error = await Assert.ThrowsAsync<FederationException>(async () => await reader.ReadModelAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(session.Closed).IsEqualTo(0);
    }

    [Test]
    public async Task JsonValueComponentRequiresVariableAndReturnsItsTypedValue()
    {
        var session = new FakeSession
        {
            JsonValue = Value("42", BuiltInType.UInt32)
        };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([new OpcUaReference(new NodeId("Epoch", 1),
            new QualifiedName("Epoch", 1), NodeClass.Variable)]));

        var value = await reader.ReadJsonValueComponentAsync(File, "Epoch");

        await Assert.That(value.GetUInt32()).IsEqualTo(42u);
    }

    [Test]
    public async Task RegistryPropertyMappingRequiresCoreFieldsAndPreservesTypedValues()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-1\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("7", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["Name"] = Value("\"Production\"", BuiltInType.String)
            }
        };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"),
            VariableRef("Epoch"), VariableRef("CreatedAt"), VariableRef("ModifiedAt"),
            VariableRef("Name")
        ]));

        var metadata = await reader.ReadRegistryPropertiesAsync(File);

        await Assert.That(metadata.GetProperty("registryid").GetString()).IsEqualTo("registry-1");
        await Assert.That(metadata.GetProperty("specversion").GetString()).IsEqualTo("1.0-rc4");
        await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo("/");
        await Assert.That(metadata.GetProperty("epoch").GetUInt32()).IsEqualTo(7u);
        await Assert.That(metadata.GetProperty("name").GetString()).IsEqualTo("Production");
    }

    [Test]
    public async Task RegistryPropertyMappingRejectsAnInvalidEpochValue()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-1\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("-1", BuiltInType.Int32),
                ["CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime)
            }
        };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"),
            VariableRef("Epoch"), VariableRef("CreatedAt"), VariableRef("ModifiedAt")
        ]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadRegistryPropertiesAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task RegistryPropertyMappingRejectsTimestampsWithoutAnRfc3339Zone()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-1\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("7", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-02T03:04:05\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime)
            }
        };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"),
            VariableRef("Epoch"), VariableRef("CreatedAt"), VariableRef("ModifiedAt")
        ]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadRegistryPropertiesAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task GroupPropertiesRequireTheExpectedTypeAndMapCoreMetadata()
    {
        var groupType = new NodeId("GroupType", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["Xid"] = Value("\"/teams/team-a\"", BuiltInType.String),
                ["Epoch"] = Value("3", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["Name"] = Value("\"Team A\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([GroupRef("team-a", groupType)]));
        session.Pages.Enqueue(new([
            VariableRef("GroupId"), VariableRef("Xid"), VariableRef("Epoch"), VariableRef("Name"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt")
        ]));

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", groupType, GroupCollectionType);

        await Assert.That(group.GetProperty("teamid").GetString()).IsEqualTo("team-a");
        await Assert.That(group.TryGetProperty("groupid", out _)).IsFalse();
        await Assert.That(group.GetProperty("xid").GetString()).IsEqualTo("/teams/team-a");
        await Assert.That(group.GetProperty("epoch").GetUInt32()).IsEqualTo(3u);
        await Assert.That(group.GetProperty("name").GetString()).IsEqualTo("Team A");
    }

    [Test]
    public async Task GroupPropertyMappingRejectsXidThatDoesNotMatchTheSelectedGroup()
    {
        var groupType = new NodeId("GroupType", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["Xid"] = Value("\"/teams/team-b\"", BuiltInType.String),
                ["Epoch"] = Value("3", BuiltInType.UInt32),
                ["Name"] = Value("\"Team A\"", BuiltInType.String),
                ["CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([GroupRef("team-a", groupType)]));
        session.Pages.Enqueue(new([
            VariableRef("GroupId"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("Name"), VariableRef("CreatedAt"), VariableRef("ModifiedAt")
        ]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", groupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task GroupCollectionIncludesOnlyInstancesOfTheDeclaredGroupType()
    {
        var groupType = new NodeId("GroupType", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["Xid"] = Value("\"/teams/team-a\"", BuiltInType.String),
                ["Epoch"] = Value("3", BuiltInType.UInt32),
                ["Name"] = Value("\"Team A\"", BuiltInType.String),
                ["CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([
            GroupRef("team-a", groupType), GroupRef("not-a-group", new NodeId("ResourceType", 1))
        ]));
        session.Pages.Enqueue(new([
            VariableRef("GroupId"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("Name"), VariableRef("CreatedAt"), VariableRef("ModifiedAt")
        ]));

        var groups = await reader.ReadGroupCollectionAsync(SingleGroupRoot, "teams", groupType, GroupCollectionType);

        await Assert.That(groups.GetArrayLength()).IsEqualTo(1);
        await Assert.That(groups[0].GetProperty("teamid").GetString()).IsEqualTo("team-a");
    }

    [Test]
    public async Task GroupCollectionMustBeDeclaredByTheRegistryModel()
    {
        var reader = await ModelReader(new FakeSession());

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadGroupCollectionAsync(SingleGroupRoot, "unknown", new NodeId("GroupType", 1), GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    public async Task ReaderResolvesLogicalResourceAndProjectsDefaultVersion()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:VersionId"] = Value("\"v1\"", BuiltInType.String),
                ["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["logical:Epoch"] = Value("41", BuiltInType.UInt32),
                ["logical:Name"] = Value("\"Schema A default\"", BuiltInType.String),
                ["logical:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["logical:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["logical:Format"] = Value("\"application/json\"", BuiltInType.String),
                ["logical:ContentType"] = Value("\"application/schema+json\"", BuiltInType.String),
                ["logical:MetaEpoch"] = Value("17", BuiltInType.UInt32),
                ["default:VersionId"] = Value("\"decoy-version\"", BuiltInType.String),
                ["default:Epoch"] = Value("99", BuiltInType.UInt32),
                ["default:Name"] = Value("\"Must not be browsed\"", BuiltInType.String)
            },
            StringValues =
            {
                ["logical-label:region"] = "logical-default-label",
                ["default-label:region"] = "exact-version-label"
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "logical"),
            VariableRef("VersionId", "logical"), VariableRef("Xid", "logical"),
            VariableRef("Epoch", "logical"), VariableRef("Name", "logical"),
            VariableRef("CreatedAt", "logical"), VariableRef("ModifiedAt", "logical"),
            VariableRef("Format", "logical"), VariableRef("ContentType", "logical")
        ]));

        var resource = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);
        session.Pages.Enqueue(new([
            new OpcUaReference(new NodeId("logical-labels", 1), new QualifiedName("Labels", 1),
                NodeClass.Object, AttributesType)
        ]));
        session.Pages.Enqueue(new([
            new OpcUaReference(new NodeId("logical-label:region", 1), new QualifiedName("region", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ]));
        var labels = await reader.ReadAttributesAsync(LogicalResourceNode, AttributesType);

        await Assert.That(resource.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(resource.TryGetProperty("resourceid", out _)).IsFalse();
        await Assert.That(resource.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(resource.GetProperty("epoch").GetUInt32()).IsEqualTo(41u);
        await Assert.That(resource.GetProperty("name").GetString()).IsEqualTo("Schema A default");
        await Assert.That(resource.GetProperty("format").GetString()).IsEqualTo("application/json");
        await Assert.That(resource.GetProperty("contenttype").GetString()).IsEqualTo("application/schema+json");
        await Assert.That(labels.GetProperty("region").GetString()).IsEqualTo("logical-default-label");
        await Assert.That(NodeIdTrace(session.BrowsedNodes)).IsEqualTo(
            "Model|Model|group-team-a|logical-schema-a|logical-schema-a|logical-labels");
        await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
    }

    [Test]
    [Arguments(false, "absent", false)]
    [Arguments(false, "absent", true)]
    [Arguments(false, "valid", false)]
    [Arguments(false, "valid", true)]
    [Arguments(false, "invalid", false)]
    [Arguments(false, "invalid", true)]
    [Arguments(true, "absent", false)]
    [Arguments(true, "absent", true)]
    [Arguments(true, "valid", false)]
    [Arguments(true, "valid", true)]
    [Arguments(true, "invalid", false)]
    [Arguments(true, "invalid", true)]
    public async Task ResourceAndVersionContentTypeNeverFallsBackToFileMimeType(
        bool exactVersion, string contentTypeState, bool reverseBrowseOrder)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema"}}}}}""";
        var hasContentType = contentTypeState != "absent";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:ContentType"] = contentTypeState == "invalid"
                    ? Value("42", BuiltInType.UInt32)
                    : Value("\"application/schema+json\"", BuiltInType.String),
                ["selected:MimeType"] = Value("\"text/plain\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        var properties = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "selected"),
            VariableRef("VersionId", "selected"),
            new(new NodeId("selected:MimeType", 1), new QualifiedName("MimeType", 0), NodeClass.Variable,
                VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        };
        if (hasContentType)
        {
            properties.Add(VariableRef("ContentType", "selected"));
        }
        if (reverseBrowseOrder)
        {
            properties.Reverse();
        }
        session.BrowsePages[selectedNode] = new([new(properties)]);

        if (contentTypeState == "invalid")
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a",
                    "schemas", "schema-a", ResourceType, exactVersion ? "v2" : null,
                    exactVersion ? ResourceVersionsType : null));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(session.JsonValueReads.Any(node => node.IdentifierAsString == "selected:MimeType"))
                .IsFalse();
            return;
        }

        var resource = await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a",
            "schemas", "schema-a", ResourceType, exactVersion ? "v2" : null,
            exactVersion ? ResourceVersionsType : null);

        await Assert.That(resource.TryGetProperty("contenttype", out var contentType)).IsEqualTo(hasContentType);
        if (hasContentType)
        {
            await Assert.That(contentType.GetString()).IsEqualTo("application/schema+json");
        }
        await Assert.That(resource.TryGetProperty("mimetype", out _)).IsFalse();
        await Assert.That(session.JsonValueReads.Any(node => node.IdentifierAsString == "selected:MimeType"))
            .IsFalse();
    }

    [Test]
    [Arguments(false, false, false, false)]
    [Arguments(false, false, true, false)]
    [Arguments(false, true, false, false)]
    [Arguments(false, true, true, false)]
    [Arguments(true, false, false, false)]
    [Arguments(true, false, true, false)]
    [Arguments(true, true, false, false)]
    [Arguments(true, true, true, false)]
    [Arguments(false, false, false, true)]
    [Arguments(false, false, true, true)]
    [Arguments(false, true, false, true)]
    [Arguments(false, true, true, true)]
    [Arguments(true, false, false, true)]
    [Arguments(true, false, true, true)]
    [Arguments(true, true, false, true)]
    [Arguments(true, true, true, true)]
    public async Task ResourceAndVersionModelAttributesDoNotProjectFileTypeProperties(
        bool exactVersion, bool hasDomainProperties, bool reverseBrowseOrder, bool requiredSize)
    {
        const string modelTemplate =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{"size":"string","writable":"string","userwritable":"string","opencount":"string","mimetype":"string","maxbytestringlength":"string","lastmodifiedtime":"string"}}}}}}""";
        var model = requiredSize
            ? modelTemplate.Replace(
                "\"size\":\"string\"", "\"size\":{\"type\":\"string\",\"required\":true}", StringComparison.Ordinal)
            : modelTemplate;
        string[] names =
        [
            "Size", "Writable", "UserWritable", "OpenCount", "MimeType",
            "MaxByteStringLength", "LastModifiedTime"
        ];
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        var properties = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "selected"),
            VariableRef("VersionId", "selected")
        };
        foreach (var name in names)
        {
            properties.Add(new(new NodeId($"file:{name}", 1), new QualifiedName(name, 0), NodeClass.Variable,
                VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty));
            session.JsonValues[$"file:{name}"] = Value("\"file-transfer\"", BuiltInType.String);
            if (hasDomainProperties)
            {
                properties.Add(VariableRef(name, "domain"));
                session.JsonValues[$"domain:{name}"] = Value("\"domain-value\"", BuiltInType.String);
            }
        }
        if (reverseBrowseOrder)
        {
            properties.Reverse();
        }
        session.BrowsePages[selectedNode] = new([new(properties)]);

        if (requiredSize && !hasDomainProperties)
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a",
                    "schemas", "schema-a", ResourceType, exactVersion ? "v2" : null,
                    exactVersion ? ResourceVersionsType : null));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(error.Message).Contains("does not conform to the xRegistry Model");
            await Assert.That(session.JsonValueReads.Any(node => node.IdentifierAsString.StartsWith("file:",
                StringComparison.Ordinal))).IsFalse();
            return;
        }

        var resource = await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a",
            "schemas", "schema-a", ResourceType, exactVersion ? "v2" : null,
            exactVersion ? ResourceVersionsType : null);

        foreach (var name in names)
        {
            await Assert.That(resource.TryGetProperty(name.ToLowerInvariant(), out var value))
                .IsEqualTo(hasDomainProperties);
            if (hasDomainProperties)
            {
                await Assert.That(value.GetString()).IsEqualTo("domain-value");
            }
            await Assert.That(session.JsonValueReads.Any(node => node.IdentifierAsString == $"file:{name}"))
                .IsFalse();
        }
    }

    [Test]
    [Arguments(BuiltInType.UInt32, "42")]
    [Arguments(BuiltInType.String, "null")]
    public async Task ReaderRejectsResourceUrlThatIsNotAString(BuiltInType type, string json)
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:ResourceUrl"] = Value(json, type)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "logical"), VariableRef("ResourceUrl", "logical")
        ]));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ReaderRejectsResourceUrlWithoutDeclaredInterpretation()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:ResourceUrl"] = Value("\"opc.tcp://provider.example:4840\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("ResourceUrl", "logical")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReaderProjectsMappedDocumentUrlUnderModelSingular(bool exact)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"artifact","hasdocument":true}}}}}""";
        const string url = "https://documents.example/artifact.json";
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        SetResourceUrl(session, exact ? DefaultVersionNode : LogicalResourceNode,
            exact ? "version" : "logical", url);
        var contexts = new List<OpcUaResourceUrlContext>();
        var reader = await ModelReader(session, model, resourceUrlMapping: context =>
        {
            contexts.Add(context);
            return new(OpcUaResourceUrlKind.DomainDocument);
        });

        var projection = await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a",
            "schemas", "schema-a", ResourceType, exact ? "v1" : null, ResourceVersionsType);

        await Assert.That(projection.Metadata.GetProperty("artifacturl").GetString()).IsEqualTo(url);
        await Assert.That(projection.Metadata.TryGetProperty("resourceurl", out _)).IsFalse();
        await Assert.That(projection.ResourceUrl!.Value).IsEqualTo(url);
        await Assert.That(contexts.Count).IsEqualTo(2);
        await Assert.That(contexts[1]).IsEqualTo(contexts[0]);
        await Assert.That(contexts[0].GroupXid).IsEqualTo("/teams/team-a");
        await Assert.That(contexts[0].ResourceCollection).IsEqualTo("schemas");
        await Assert.That(contexts[0].ResourceId).IsEqualTo("schema-a");
        await Assert.That(contexts[0].VersionId).IsEqualTo("v1");
        await Assert.That(contexts[0].IsLogicalResource).IsEqualTo(!exact);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReaderKeepsProviderResourceUrlOutsideCoreMetadata(bool exact)
    {
        const string locator = "opc.tcp://provider.example:4840";
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        SetResourceUrl(session, exact ? DefaultVersionNode : LogicalResourceNode,
            exact ? "version" : "logical", locator);
        var reader = await ModelReader(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.ProviderLocator));

        var projection = await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a",
            "schemas", "schema-a", ResourceType, exact ? "v1" : null, ResourceVersionsType);

        await Assert.That(projection.ResourceUrl!.Value).IsEqualTo(locator);
        await Assert.That(projection.ResourceUrl.Mapping.Kind).IsEqualTo(OpcUaResourceUrlKind.ProviderLocator);
        await Assert.That(projection.Metadata.TryGetProperty("schemaurl", out _)).IsFalse();
        await Assert.That(projection.Metadata.TryGetProperty("resourceurl", out _)).IsFalse();
        await Assert.That(projection.Metadata.TryGetProperty("xref", out _)).IsFalse();
    }

    [Test]
    [Arguments("relative/document.json", FederationErrorCode.UnsupportedOperation)]
    [Arguments("/contracts/document.json", FederationErrorCode.UnsupportedOperation)]
    [Arguments("//documents.example/document.json", FederationErrorCode.UnsupportedOperation)]
    [Arguments("//documents.example:port/document.json", FederationErrorCode.InvalidPackage)]
    [Arguments("//user@documents.example/document.json", FederationErrorCode.PolicyDenied)]
    [Arguments("not a uri", FederationErrorCode.InvalidPackage)]
    [Arguments("https://user:password@documents.example/file", FederationErrorCode.PolicyDenied)]
    public async Task ReaderRejectsDocumentResourceUrlWithoutUsableDeclaredRetrieval(
        string value, FederationErrorCode expected)
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        SetResourceUrl(session, DefaultVersionNode, "version", value);
        var reader = await ModelReader(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument));

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a",
                "schemas", "schema-a", ResourceType, "v1", ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task ReaderRejectsDomainDocumentUrlWithoutSelectedVersion()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:ResourceUrl"] = Value("\"https://documents.example/file\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument));
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("ResourceUrl", "logical")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a",
                "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(OpcUaResourceUrlConflictResolution.UseResourceUrl)]
    [Arguments((OpcUaResourceUrlConflictResolution)42)]
    public async Task ReaderRejectsInvalidProviderResourceUrlSelection(
        OpcUaResourceUrlConflictResolution selection)
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        SetResourceUrl(session, LogicalResourceNode, "logical", "opc.tcp://provider.example:4840");
        var reader = await ModelReader(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.ProviderLocator, selection));

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a",
                "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments("relative/", OpcUaResourceUrlKind.DomainDocument, FederationErrorCode.UnsupportedOperation)]
    [Arguments("https://user@documents.example/", OpcUaResourceUrlKind.DomainDocument, FederationErrorCode.PolicyDenied)]
    [Arguments("https://documents.example/", OpcUaResourceUrlKind.ProviderLocator, FederationErrorCode.UnsupportedOperation)]
    public async Task ReaderRejectsInvalidResourceUrlBase(string baseValue, OpcUaResourceUrlKind kind,
        FederationErrorCode expected)
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example/file");
        var reader = await ModelReader(session, resourceUrlMapping: _ =>
            new(kind, RelativeBase: new Uri(baseValue, UriKind.RelativeOrAbsolute)));

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a",
                "schemas", "schema-a", ResourceType, "v1", ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task ReaderRejectsDocumentUrlCollisionWithModelSpecificProperty()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"artifact","hasdocument":true}}}}}""";
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example/file");
        var properties = session.BrowsePages[DefaultVersionNode].Peek().References;
        session.BrowsePages[DefaultVersionNode] = new([new([
            .. properties, VariableRef("ArtifactUrl", "other")
        ])]);
        var reader = await ModelReader(session, model, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument));

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a",
                "schemas", "schema-a", ResourceType, "v1", ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(error.Message).Contains("artifacturl");
        await Assert.That(session.JsonValueReads.Any(node => node.IdentifierAsString == "other:ArtifactUrl"))
            .IsFalse();
    }

    [Test]
    public async Task ResourceMetaPropertiesMapMetaBrowseNamesAndDefaultVersionSeparately()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["meta:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["meta:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["meta:MetaEpoch"] = Value("17", BuiltInType.UInt32),
                ["meta:MetaCreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["meta:MetaModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["meta:MetaName"] = Value("\"Schema metadata\"", BuiltInType.String),
                ["meta:MetaDescription"] = Value("\"Meta description\"", BuiltInType.String),
                ["meta:MetaDocumentation"] = Value("\"https://example.test/schema\"", BuiltInType.String),
                ["meta:MetaDefaultVersionSticky"] = Value("true", BuiltInType.Boolean),
                ["meta:MetaReadonly"] = Value("false", BuiltInType.Boolean),
                ["meta:MetaCompatibility"] = Value("\"BACKWARD\"", BuiltInType.String),
                ["meta:VersionId"] = Value("\"v2\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "meta"), VariableRef("Xid", "meta"),
            VariableRef("MetaEpoch", "meta"), VariableRef("MetaCreatedAt", "meta"),
            VariableRef("MetaModifiedAt", "meta"), VariableRef("MetaName", "meta"),
            VariableRef("MetaDescription", "meta"), VariableRef("MetaDocumentation", "meta"),
            VariableRef("MetaDefaultVersionSticky", "meta"), VariableRef("MetaReadonly", "meta"),
            VariableRef("MetaCompatibility", "meta"), VariableRef("VersionId", "meta")
        ]));

        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(meta.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(meta.GetProperty("xid").GetString()).IsEqualTo("/teams/team-a/schemas/schema-a/meta");
        await Assert.That(meta.GetProperty("epoch").GetUInt32()).IsEqualTo(17u);
        await Assert.That(meta.GetProperty("createdat").GetString()).IsEqualTo("2026-01-02T03:04:05Z");
        await Assert.That(meta.GetProperty("modifiedat").GetString()).IsEqualTo("2026-01-03T03:04:05Z");
        await Assert.That(meta.GetProperty("name").GetString()).IsEqualTo("Schema metadata");
        await Assert.That(meta.GetProperty("description").GetString()).IsEqualTo("Meta description");
        await Assert.That(meta.GetProperty("documentation").GetString()).IsEqualTo("https://example.test/schema");
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        await Assert.That(meta.GetProperty("readonly").GetBoolean()).IsFalse();
        await Assert.That(meta.GetProperty("compatibility").GetString()).IsEqualTo("BACKWARD");
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        await Assert.That(meta.TryGetProperty("versionid", out _)).IsFalse();
    }

    [Test]
    public async Task ResourceMetaXrefDoesNotBecomeDefaultVersionId()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["meta:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["meta:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["meta:MetaXref"] = Value("\"/teams/team-a/schemas/schema-target\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "meta"), VariableRef("Xid", "meta"), VariableRef("MetaXref", "meta")
        ]));

        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo("/teams/team-a/schemas/schema-target");
        await Assert.That(meta.TryGetProperty("defaultversionid", out _)).IsFalse();
    }

    [Test]
    public async Task ResourceMetaDeprecatedPreservesTypedOptionalFields()
    {
        var meta = await ReadMetaWithDeprecated(Value(
            """{"Effective":"2026-01-02T03:04:05Z","Removal":"2027-01-02T03:04:05+01:00","Alternative":"../replacement","Documentation":"https://example.test/deprecation"}""",
            BuiltInType.ExtensionObject, "DeprecationDataType"));

        var deprecated = meta.GetProperty("deprecated");
        await Assert.That(deprecated.GetProperty("effective").GetString()).IsEqualTo("2026-01-02T03:04:05Z");
        await Assert.That(deprecated.GetProperty("removal").GetString()).IsEqualTo("2027-01-02T03:04:05+01:00");
        await Assert.That(deprecated.GetProperty("alternative").GetString()).IsEqualTo("../replacement");
        await Assert.That(deprecated.GetProperty("documentation").GetString())
            .IsEqualTo("https://example.test/deprecation");
    }

    [Test]
    [Arguments("2030-01-02T00:00:00Z", "2030-01-01T00:00:00Z", false)]
    [Arguments("2030-01-01T02:00:00+02:00", "2030-01-01T00:00:00Z", true)]
    [Arguments("2030-01-01T00:00:00.1234568Z", "2030-01-01T00:00:00.1234567Z", false)]
    [Arguments("2030-01-01T00:00:00.1234567Z", "2030-01-01T00:00:00.1234568Z", true)]
    public async Task ResourceMetaDeprecatedChecksRemovalAgainstTheEffectiveInstant(
        string effective, string removal, bool valid)
    {
        var value = new JsonObject { ["Effective"] = effective, ["Removal"] = removal };
        var typed = Value(value.ToJsonString(), BuiltInType.ExtensionObject, "DeprecationDataType");
        if (valid)
        {
            var meta = await ReadMetaWithDeprecated(typed);
            await Assert.That(meta.GetProperty("deprecated").GetProperty("effective").GetString()).IsEqualTo(effective);
            await Assert.That(meta.GetProperty("deprecated").GetProperty("removal").GetString()).IsEqualTo(removal);
            return;
        }

        var error = await Assert.ThrowsAsync<FederationException>(async () => await ReadMetaWithDeprecated(typed))
            ?? throw new InvalidOperationException("The invalid MetaDeprecated range was accepted.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ResourceMetaDeprecatedRejectsTheWrongStructuredDataType()
    {
        var exception = await Assert.ThrowsAsync<FederationException>(async () =>
            await ReadMetaWithDeprecated(Value(
                """{"Effective":"2026-01-02T03:04:05Z"}""",
                BuiltInType.ExtensionObject, "VendorDeprecationDataType")))
            ?? throw new InvalidOperationException("The wrong MetaDeprecated DataType was accepted.");

        await Assert.That(exception.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("""{"Effective":"2026-01-02T03:04:05"}""")]
    [Arguments("""{"Documentation":"not a uri with spaces"}""")]
    public async Task ResourceMetaDeprecatedRejectsInvalidTypedFields(string deprecated)
    {
        var exception = await Assert.ThrowsAsync<FederationException>(async () =>
            await ReadMetaWithDeprecated(Value(deprecated, BuiltInType.ExtensionObject, "DeprecationDataType")))
            ?? throw new InvalidOperationException("The invalid MetaDeprecated field was accepted.");

        await Assert.That(exception.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task RegistryPropertiesIncludeModelledTypedExtensionAttributes()
    {
        const string model =
            """{"attributes":{"vendorconfig":{"type":"object","attributes":{"origins":{"type":"array","item":{"type":"string"}},"region":"string","tags":{"type":"map","item":{"type":"string"}}}}},"groups":{"teams":{"singular":"team"}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["root:VendorConfig"] = Value(
                    """{"Region":"registry","Origins":["primary","backup"],"Tags":{"eu":"west"}}""",
                    BuiltInType.ExtensionObject, "VendorConfigDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef("VendorConfig", "root")
        ])]);

        var registry = await reader.ReadRegistryPropertiesAsync(File);

        var config = registry.GetProperty("vendorconfig");
        await Assert.That(config.GetProperty("region").GetString()).IsEqualTo("registry");
        await Assert.That(config.GetProperty("origins")[1].GetString()).IsEqualTo("backup");
        await Assert.That(config.GetProperty("tags").GetProperty("eu").GetString()).IsEqualTo("west");
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, false, true)]
    [Arguments(true, true, true)]
    public async Task RegistryPropertyProjectionIgnoresSameNamedDataVariables(
        bool hasIdentifier, bool hasExtension, bool reverseBrowseOrder)
    {
        const string model =
            """{"attributes":{"vendorcode":{"type":"string","required":true}},"groups":{"teams":{"singular":"team"}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["extension:VendorCode"] = Value("\"selected\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        var references = new List<OpcUaReference>
        {
            VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"),
            DataVariableRef("RegistryId", "data"), DataVariableRef("VendorCode", "data")
        };
        if (hasIdentifier) references.Add(VariableRef("RegistryId"));
        if (hasExtension) references.Add(VariableRef("VendorCode", "extension"));
        if (reverseBrowseOrder) references.Reverse();
        session.BrowsePages[File] = new([new(references)]);

        if (hasIdentifier && hasExtension)
        {
            var registry = await reader.ReadRegistryPropertiesAsync(File);
            await Assert.That(registry.GetProperty("registryid").GetString()).IsEqualTo("registry-a");
            await Assert.That(registry.GetProperty("vendorcode").GetString()).IsEqualTo("selected");
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await reader.ReadRegistryPropertiesAsync(File));
            await Assert.That(error!.Code).IsEqualTo(hasIdentifier
                ? FederationErrorCode.InvalidPackage : FederationErrorCode.NotFound);
        }
        await Assert.That(session.JsonValueReads.Any(node => node.IdentifierAsString.StartsWith("data:", StringComparison.Ordinal)))
            .IsFalse();
    }

    [Test]
    [Arguments("group", false, false)]
    [Arguments("group", true, false)]
    [Arguments("group", false, true)]
    [Arguments("group", true, true)]
    [Arguments("resource", false, false)]
    [Arguments("resource", true, false)]
    [Arguments("resource", false, true)]
    [Arguments("resource", true, true)]
    [Arguments("version", false, false)]
    [Arguments("version", true, false)]
    [Arguments("version", false, true)]
    [Arguments("version", true, true)]
    [Arguments("meta", false, false)]
    [Arguments("meta", true, false)]
    [Arguments("meta", false, true)]
    [Arguments("meta", true, true)]
    public async Task EntityPropertyProjectionIgnoresSameNamedDataVariables(
        string role, bool hasExtension, bool reverseBrowseOrder)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team",
            "attributes":{"vendorcode":{"type":"string","required":true}},
            "resources":{"schemas":{"singular":"schema",
            "attributes":{"vendorcode":{"type":"string","required":true}},
            "metaattributes":{"vendorcode":{"type":"string","required":true}}}}}}}
            """;
        var isGroup = role == "group";
        var identifier = isGroup ? "GroupId" : "ResourceId";
        var extension = role == "meta" ? "MetaVendorCode" : "VendorCode";
        var session = new FakeSession
        {
            JsonValues =
            {
                [$"selected:{identifier}"] = Value(isGroup ? "\"team-a\"" : "\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                [$"selected:{extension}"] = Value("\"selected\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        var selected = isGroup ? GroupNode : role == "version" ? VersionTwoNode : LogicalResourceNode;
        if (isGroup)
        {
            session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        }
        else
        {
            session.BrowsePages[GroupNode] = new([new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)])]);
            if (role == "version")
            {
                session.BrowsePages[LogicalResourceNode] = new([new([
                    TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
                ])]);
                session.BrowsePages[VersionsNode] = new([new([
                    TypedObjectRef("v2", VersionTwoNode, ResourceType)
                ])]);
            }
        }
        var references = new List<OpcUaReference>
        {
            VariableRef(identifier, "selected"), DataVariableRef(identifier, "data"),
            DataVariableRef(extension, "data")
        };
        if (!isGroup) references.Add(VariableRef("VersionId", "selected"));
        if (hasExtension) references.Add(VariableRef(extension, "selected"));
        if (reverseBrowseOrder) references.Reverse();
        session.BrowsePages[selected] = new([new(references)]);

        async Task<JsonElement> Read() => role switch
        {
            "group" => await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType),
            "meta" => await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType),
            _ => await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, role == "version" ? "v2" : null, role == "version" ? ResourceVersionsType : null)
        };

        if (hasExtension)
        {
            var entity = await Read();
            await Assert.That(entity.GetProperty(isGroup ? "teamid" : "schemaid").GetString())
                .IsEqualTo(isGroup ? "team-a" : "schema-a");
            await Assert.That(entity.GetProperty("vendorcode").GetString()).IsEqualTo("selected");
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await Read());
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(session.JsonValueReads.Any(node => node.IdentifierAsString.StartsWith("data:", StringComparison.Ordinal)))
            .IsFalse();
    }

    [Test]
    [Arguments("group", false, false)]
    [Arguments("group", false, true)]
    [Arguments("group", true, false)]
    [Arguments("group", true, true)]
    [Arguments("resource", false, false)]
    [Arguments("resource", false, true)]
    [Arguments("resource", true, false)]
    [Arguments("resource", true, true)]
    [Arguments("version-resource", false, false)]
    [Arguments("version-resource", false, true)]
    [Arguments("version-resource", true, false)]
    [Arguments("version-resource", true, true)]
    [Arguments("version-version", false, false)]
    [Arguments("version-version", false, true)]
    [Arguments("version-version", true, false)]
    [Arguments("version-version", true, true)]
    [Arguments("meta", false, false)]
    [Arguments("meta", false, true)]
    [Arguments("meta", true, false)]
    [Arguments("meta", true, true)]
    public async Task EntityIdentifiersComeFromBrowseNamesWithoutReadingSeparateProperties(
        string role, bool hasProperty, bool reverseBrowseOrder)
    {
        var isGroup = role == "group";
        var isVersion = role.StartsWith("version-", StringComparison.Ordinal);
        var identifier = role switch
        {
            "group" => "GroupId",
            "version-version" => "VersionId",
            _ => "ResourceId"
        };
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session);
        var selected = isGroup ? GroupNode : isVersion ? VersionTwoNode : LogicalResourceNode;
        if (isGroup)
        {
            session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        }
        else
        {
            session.BrowsePages[GroupNode] = new([new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)])]);
            if (isVersion)
            {
                session.BrowsePages[LogicalResourceNode] = new([new([
                    TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
                ])]);
                session.BrowsePages[VersionsNode] = new([new([
                    TypedObjectRef("v2", VersionTwoNode, ResourceType)
                ])]);
            }
        }

        var references = new List<OpcUaReference> { DataVariableRef(identifier, "data") };
        foreach (var name in isGroup ? new[] { "GroupId" } :
                 isVersion ? new[] { "ResourceId", "VersionId" } : new[] { "ResourceId" })
        {
            if (name != identifier || hasProperty)
            {
                references.Add(VariableRef(name, "selected"));
            }
        }
        if (reverseBrowseOrder) references.Reverse();
        session.BrowsePages[selected] = new([new(references)]);

        async Task<JsonElement> Read() => role switch
        {
            "group" => await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType),
            "meta" => await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType),
            _ => await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, isVersion ? "v2" : null, isVersion ? ResourceVersionsType : null)
        };

        var entity = await Read();
        await Assert.That(entity.GetProperty(isGroup ? "teamid" : "schemaid").GetString())
            .IsEqualTo(isGroup ? "team-a" : "schema-a");
        if (isVersion) await Assert.That(entity.GetProperty("versionid").GetString()).IsEqualTo("v2");
        if (isGroup)
        {
            await Assert.That(session.JsonValueReads.Single()).IsEqualTo(new NodeId("single:CollectionName", 1));
        }
        else { await Assert.That(session.JsonValueReads).IsEmpty(); }
    }

    [Test]
    [Arguments("registry", false)]
    [Arguments("registry", true)]
    [Arguments("group", false)]
    [Arguments("group", true)]
    [Arguments("resource", false)]
    [Arguments("resource", true)]
    [Arguments("version", false)]
    [Arguments("version", true)]
    [Arguments("meta", false)]
    [Arguments("meta", true)]
    public async Task EntityProjectionChecksReferenceTypesOnlyForSelectedProperties(string role, bool selected)
    {
        var customType = new NodeId("RestrictedReferenceType", 1);
        var denied = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType browse denied.");
        var isRegistry = role == "registry";
        var isGroup = role == "group";
        var isVersion = role == "version";
        var identifier = isRegistry ? "RegistryId" : isGroup ? "GroupId" : "ResourceId";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["selected:SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["selected:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:Xid"] = Value("\"/\"", BuiltInType.String),
                ["selected:Epoch"] = Value("1", BuiltInType.UInt32),
                ["selected:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["selected:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime)
            },
            ReferenceTypeFailures = { [customType] = denied }
        };
        var reader = await ModelReader(session);
        var node = isRegistry ? File : isGroup ? GroupNode : isVersion ? VersionTwoNode : LogicalResourceNode;
        if (isGroup)
        {
            session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        }
        else if (!isRegistry)
        {
            session.BrowsePages[GroupNode] = new([new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)])]);
            if (isVersion)
            {
                session.BrowsePages[LogicalResourceNode] = new([new([
                    TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
                ])]);
                session.BrowsePages[VersionsNode] = new([new([
                    TypedObjectRef("v2", VersionTwoNode, ResourceType)
                ])]);
            }
        }

        var references = new List<OpcUaReference>();
        if (!selected) references.Add(VariableRef(identifier, "selected"));
        if (isRegistry)
        {
            references.AddRange([
                VariableRef("SpecVersion", "selected"), VariableRef("Xid", "selected"),
                VariableRef("Epoch", "selected"), VariableRef("CreatedAt", "selected"),
                VariableRef("ModifiedAt", "selected")
            ]);
        }
        if (isVersion) references.Add(VariableRef("VersionId", "selected"));
        var unknownName = selected ? identifier : "UnrelatedDiagnostic";
        references.Add(new OpcUaReference(new NodeId("custom:" + unknownName, 1),
            new QualifiedName(unknownName, 1), NodeClass.Variable,
            VariableTypeIds.PropertyType, customType));
        session.BrowsePages[node] = new([new(references)]);

        async Task<JsonElement> Read() => role switch
        {
            "registry" => await reader.ReadRegistryPropertiesAsync(File),
            "group" => await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType),
            "meta" => await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType),
            _ => await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, isVersion ? "v2" : null, isVersion ? ResourceVersionsType : null)
        };

        if (selected)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await Read());
            await Assert.That(ReferenceEquals(error, denied)).IsTrue();
            await Assert.That(session.ReferenceTypeChecks).Contains(customType);
        }
        else
        {
            var entity = await Read();
            await Assert.That(entity.GetProperty(isRegistry ? "registryid" : isGroup ? "teamid" : "schemaid")
                .GetString()).IsEqualTo(isRegistry ? "registry-a" : isGroup ? "team-a" : "schema-a");
            await Assert.That(session.ReferenceTypeChecks).DoesNotContain(customType);
            await Assert.That(session.JsonValueReads.Any(value =>
                value.IdentifierAsString.StartsWith("custom:", StringComparison.Ordinal))).IsFalse();
        }
    }

    [Test]
    [Arguments(false, "absent", false)]
    [Arguments(false, "absent", true)]
    [Arguments(false, "property", false)]
    [Arguments(false, "property", true)]
    [Arguments(false, "component", false)]
    [Arguments(false, "component", true)]
    [Arguments(true, "absent", false)]
    [Arguments(true, "absent", true)]
    [Arguments(true, "property", false)]
    [Arguments(true, "property", true)]
    [Arguments(true, "component", false)]
    [Arguments(true, "component", true)]
    public async Task ResourceProjectionChecksExternalReferenceOnlyWhenNeeded(
        bool exactVersion, string urlKind, bool requestExternalReference)
    {
        var restrictedType = new NodeId("RestrictedReferenceType", 1);
        var denied = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType browse denied.");
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:ResourceUrl"] = Value("\"opc.tcp://provider.example:4840\"", BuiltInType.String),
                ["data:ResourceUrl"] = Value("\"not-a-property\"", BuiltInType.String)
            },
            ReferenceTypeFailures = { [restrictedType] = denied }
        };
        var reader = await ModelReader(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.ProviderLocator));
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        var references = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "selected"),
            VariableRef("VersionId", "selected"),
            new(new NodeId("restricted:ExternalReference", 1), new QualifiedName("ExternalReference", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, restrictedType)
        };
        if (urlKind == "property") references.Add(VariableRef("ResourceUrl", "selected"));
        if (urlKind == "component") references.Add(DataVariableRef("ResourceUrl", "data"));
        session.BrowsePages[selectedNode] = new([new(references)]);

        if (requestExternalReference || urlKind == "property")
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
            {
                if (requestExternalReference)
                {
                    await reader.ReadExternalReferenceAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                        ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);
                }
                else
                {
                    await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                        ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);
                }
            });
            await Assert.That(ReferenceEquals(error, denied)).IsTrue();
            await Assert.That(session.ReferenceTypeChecks).Contains(restrictedType);
        }
        else
        {
            var entity = await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);
            await Assert.That(entity.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
            await Assert.That(session.ReferenceTypeChecks).DoesNotContain(restrictedType);
            await Assert.That(session.ExpandedNodeIdReads).IsEmpty();
        }
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("data:ResourceUrl", 1));
        await Assert.That(session.BrowsedNodes.Count(node => node == selectedNode)).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceProjectionRetainsReferenceFailuresForPotentialModelAttributes(bool wildcard)
    {
        var restrictedType = new NodeId("RestrictedReferenceType", 1);
        var denied = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType browse denied.");
        var attributes = wildcard ? """{"*":"string"}""" : """{"vendorcode":"string"}""";
        var model = """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":""" +
            attributes + "}}}}}";
        var session = new FakeSession
        {
            ReferenceTypeFailures = { [restrictedType] = denied },
            JsonValues = { ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String) }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "selected"),
            new(new NodeId("restricted:VendorCode", 1), new QualifiedName("VendorCode", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, restrictedType)
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(ReferenceEquals(error, denied)).IsTrue();
        await Assert.That(session.ReferenceTypeChecks).Contains(restrictedType);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceUrlSelectionUsesExternalReferenceFromCapturedBrowsePages(bool exactVersion)
    {
        var target = new ExpandedNodeId("resource", 0, "urn:xregistry", 1u);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:ResourceUrl"] = Value("\"opc.tcp://provider.example:4840\"", BuiltInType.String)
            },
            ExpandedNodeIds = { ["selected:ExternalReference"] = target }
        };
        var reader = await ModelReader(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.ProviderLocator, OpcUaResourceUrlConflictResolution.UseExternalReference));
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        session.BrowsePages[selectedNode] = new([new([
            VariableRef("ResourceId", "selected"), VariableRef("VersionId", "selected"),
            VariableRef("ResourceUrl", "selected")
        ], [1])]);
        session.Pages.Enqueue(new([VariableRef("ExternalReference", "selected")]));
        session.Pages.Enqueue(new([VariableRef("ExternalReference", "selected")]));

        var projection = await reader.ReadResourceProjectionAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType,
            exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);

        await Assert.That(projection.ResourceUrl!.Value).IsEqualTo("opc.tcp://provider.example:4840");
        await Assert.That(session.ExpandedNodeIdReads.Count(node =>
            node == new NodeId("selected:ExternalReference", 1))).IsEqualTo(2);
        await Assert.That(session.BrowsedNodes.Count(node => node == selectedNode)).IsEqualTo(2);
        await Assert.That(session.Pages).IsEmpty();
        await Assert.That(session.Released).IsEmpty();
    }

    [Test]
    [Arguments("modelled")]
    [Arguments("conditional")]
    [Arguments("fixed-collision")]
    [Arguments("labels-collision")]
    [Arguments("wildcard")]
    public async Task PotentiallySelectedPropertyNamesRetainReferenceTypeFailures(string shape)
    {
        var restrictedType = new NodeId("RestrictedReferenceType", 1);
        var denied = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType browse denied.");
        var model = shape switch
        {
            "modelled" => """{"attributes":{"vendorcode":"string"},"groups":{"teams":{"singular":"team"}}}""",
            "conditional" => """{"attributes":{"mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}}},"groups":{"teams":{"singular":"team"}}}""",
            "wildcard" => """{"attributes":{"*":{"type":"string"}},"groups":{"teams":{"singular":"team"}}}""",
            _ => """{"groups":{"teams":{"singular":"team"}}}"""
        };
        var browseName = shape switch
        {
            "modelled" => "VendorCode",
            "conditional" => "Extra",
            "fixed-collision" => "REGISTRYID",
            "labels-collision" => "LABELS",
            _ => "Extra"
        };
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["selected:Mode"] = Value("\"on\"", BuiltInType.String)
            },
            ReferenceTypeFailures = { [restrictedType] = denied }
        };
        var reader = await ModelReader(session, model);
        var references = new List<OpcUaReference>
        {
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"),
            new(new NodeId("restricted:" + browseName, 1), new QualifiedName(browseName, 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, restrictedType)
        };
        if (shape == "conditional") references.Add(VariableRef("Mode", "selected"));
        if (shape == "labels-collision")
        {
            references.Add(TypedObjectRef("Labels", new NodeId("labels", 1), AttributesType));
        }
        session.BrowsePages[File] = new([new(references)]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadRegistryPropertiesAsync(File));

        await Assert.That(ReferenceEquals(error, denied)).IsTrue();
        await Assert.That(session.ReferenceTypeChecks).Contains(restrictedType);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task LabelContainersReadOnlyPropertyVariables(bool meta, bool hasProperty)
    {
        var session = new FakeSession
        {
            StringValues = { ["label:region"] = "west", ["data:region"] = "incorrect" }
        };
        var reader = await ModelReader(session);
        var labelNode = new NodeId("labels", 1);
        var name = meta ? "MetaLabels" : "Labels";
        session.BrowsePages[GroupNode] = new([new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            TypedObjectRef(name, labelNode, AttributesType), DataVariableRef(name.ToUpperInvariant(), "data")
        ])]);
        var references = new List<OpcUaReference>
        {
            DataVariableRef("region", "data"), DataVariableRef("other", "data")
        };
        if (hasProperty) references.Add(VariableRef("region", "label"));
        session.BrowsePages[labelNode] = new([new(references)]);
        var reads = new List<NodeId>();
        session.AfterStringRead = reads.Add;

        var labels = meta
            ? await reader.ReadResourceMetaAttributesAsync(GroupNode, "/teams/team-a",
                "schemas", "schema-a", ResourceType, AttributesType)
            : await reader.ReadAttributesAsync(LogicalResourceNode, AttributesType);

        if (hasProperty)
        {
            await Assert.That(labels.GetProperty("region").GetString()).IsEqualTo("west");
            await Assert.That(reads)
                .IsEquivalentTo(new[] { new NodeId("label:region", 1) }, EqualityComparer<NodeId>.Default);
        }
        else
        {
            await Assert.That(labels.TryGetProperty("region", out _)).IsFalse();
            await Assert.That(reads.Count).IsEqualTo(0);
        }
        await Assert.That(labels.TryGetProperty("other", out _)).IsFalse();
    }

    [Test]
    public async Task RegistryPropertiesRejectCaseCollidingModelledProperties()
    {
        const string model = """{"attributes":{"vendorcode":"string"},"groups":{"teams":{"singular":"team"}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["root:VendorCode"] = Value("\"first\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"),
            VariableRef("VendorCode", "root"), VariableRef("VENDORCODE", "root")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadRegistryPropertiesAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(true, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    public async Task RegistryPropertiesRejectModelPropertyCollidingWithFixedRegistryId(
        bool hasExtension, bool malformedIdentifier, bool reverseBrowseOrder)
    {
        var model = hasExtension
            ? """{"attributes":{"vendorcode":"string"},"groups":{"teams":{"singular":"team"}}}"""
            : """{"groups":{"teams":{"singular":"team"}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = malformedIdentifier
                    ? Value("17", BuiltInType.UInt32)
                    : Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime)
            }
        };
        var reader = await ModelReader(session, model);
        var properties = new[]
        {
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef("REGISTRYID", "root")
        };
        if (reverseBrowseOrder)
        {
            Array.Reverse(properties);
        }
        session.BrowsePages[File] = new([new(properties)]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadRegistryPropertiesAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(session.JsonValueReads.Contains(new NodeId("RegistryId", 1))).IsFalse();
    }

    [Test]
    [Arguments("Model", "MODEL")]
    [Arguments("Capabilities", "CAPABILITIES")]
    public async Task RegistryPropertiesRejectPropertyCollidingWithFixedDocumentObject(
        string objectName, string propertyName)
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime)
            }
        };
        var reader = await ModelReader(session);
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"),
            FileRef(objectName), VariableRef(propertyName, "root")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadRegistryPropertiesAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    public async Task GroupPropertiesRejectCollisionWithModelSpecificIdentifier()
    {
        var session = new FakeSession
        {
            JsonValues = { ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String) }
        };
        var reader = await ModelReader(session);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("TEAMID", "group")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments(false, "ARTIFACTID")]
    [Arguments(true, "ARTIFACTID")]
    [Arguments(false, "VERSIONID")]
    [Arguments(true, "VERSIONID")]
    [Arguments(false, "EPOCH")]
    [Arguments(true, "EPOCH")]
    public async Task ResourceAndVersionPropertiesRejectCollisionsWithFixedMappings(
        bool exactVersion, string conflictingName)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"artifact"}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:Epoch"] = Value("2", BuiltInType.UInt32)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        session.BrowsePages[selectedNode] = new([new([
            VariableRef("ResourceId", "selected"), VariableRef("VersionId", "selected"),
            VariableRef("Epoch", "selected"), VariableRef(conflictingName, "selected")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments("MetaARTIFACTID")]
    [Arguments("MetaDefaultVersionId")]
    [Arguments("MetaEPOCH")]
    [Arguments("MetaNAME")]
    public async Task ResourceMetaPropertiesRejectCollisionsWithFixedMappings(string conflictingName)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"artifact"}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["logical:MetaEpoch"] = Value("3", BuiltInType.UInt32),
                ["logical:MetaName"] = Value("\"Meta\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
            VariableRef("MetaEpoch", "logical"), VariableRef("MetaName", "logical"),
            VariableRef(conflictingName, "logical")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceAndMetaPropertiesRejectCollisionWithLabelsObject(bool meta)
    {
        var session = new FakeSession
        {
            JsonValues = { ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String) }
        };
        var reader = await ModelReader(session);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var container = meta ? "MetaLabels" : "Labels";
        var conflictingName = meta ? "MetaLABELS" : "LABELS";
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"),
            TypedObjectRef(container, new NodeId("labels", 1), AttributesType),
            VariableRef(conflictingName, "logical")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (meta)
            {
                await reader.ReadResourceMetaPropertiesAsync(
                    GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);
            }
            else
            {
                await reader.ReadResourcePropertiesAsync(
                    GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);
            }
        });

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DirectLabelsReadRejectsCollisionWithLabelsObject(bool meta)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        if (meta)
        {
            session.BrowsePages[GroupNode] = new([new([
                TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
            ])]);
        }
        var container = meta ? "MetaLabels" : "Labels";
        var conflictingName = meta ? "MetaLABELS" : "LABELS";
        session.BrowsePages[LogicalResourceNode] = new([new([
            TypedObjectRef(container, new NodeId("labels", 1), AttributesType),
            VariableRef(conflictingName, "logical")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (meta)
            {
                await reader.ReadResourceMetaAttributesAsync(GroupNode, "/teams/team-a", "schemas",
                    "schema-a", ResourceType, AttributesType);
            }
            else
            {
                await reader.ReadAttributesAsync(LogicalResourceNode, AttributesType);
            }
        });

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(session.BrowsedNodes.Contains(new NodeId("labels", 1))).IsFalse();
    }

    [Test]
    public async Task ResourceAndMetaFixedMappingsRemainSeparate()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:VersionId"] = Value("\"v1\"", BuiltInType.String),
                ["logical:Epoch"] = Value("2", BuiltInType.UInt32),
                ["logical:MetaEpoch"] = Value("3", BuiltInType.UInt32),
                ["logical:Name"] = Value("\"Version\"", BuiltInType.String),
                ["logical:MetaName"] = Value("\"Meta\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
            VariableRef("Epoch", "logical"), VariableRef("MetaEpoch", "logical"),
            VariableRef("Name", "logical"), VariableRef("MetaName", "logical"),
            TypedObjectRef("Labels", new NodeId("labels", 1), AttributesType),
            TypedObjectRef("MetaLabels", new NodeId("meta-labels", 1), AttributesType)
        ])]);

        var resource = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);
        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(resource.GetProperty("epoch").GetUInt32()).IsEqualTo(2u);
        await Assert.That(resource.GetProperty("name").GetString()).IsEqualTo("Version");
        await Assert.That(meta.GetProperty("epoch").GetUInt32()).IsEqualTo(3u);
        await Assert.That(meta.GetProperty("name").GetString()).IsEqualTo("Meta");
    }

    [Test]
    public async Task RegistryPropertiesDoNotUnicodeFoldModelledBrowseNames()
    {
        const string model = """{"attributes":{"key":"string"},"groups":{"teams":{"singular":"team"}}}""";
        const string kelvinKey = "\u212Aey";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                [$"root:{kelvinKey}"] = Value("\"not-key\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef(kelvinKey, "root")
        ])]);

        var registry = await reader.ReadRegistryPropertiesAsync(File);

        await Assert.That(registry.TryGetProperty("key", out _)).IsFalse();
    }

    [Test]
    public async Task GroupPropertiesIncludeModelledTypedExtensionAttributes()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","attributes":{"policy":{"type":"object","attributes":{"enabled":"boolean"}},"region":"string"}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Xid"] = Value("\"/teams/team-a\"", BuiltInType.String),
                ["group:Epoch"] = Value("2", BuiltInType.UInt32),
                ["group:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["group:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["group:Name"] = Value("\"Team A\"", BuiltInType.String),
                ["group:Region"] = Value("\"west\"", BuiltInType.String),
                ["group:Policy"] = Value("""{"Enabled":true}""",
                    BuiltInType.ExtensionObject, "TeamPolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([
            TypedObjectRef("team-a", GroupNode, new NodeId("GroupType", 1))
        ])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Xid", "group"), VariableRef("Epoch", "group"),
            VariableRef("CreatedAt", "group"), VariableRef("ModifiedAt", "group"), VariableRef("Name", "group"),
            VariableRef("Region", "group"), VariableRef("Policy", "group")
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a",
            new NodeId("GroupType", 1), GroupCollectionType);

        await Assert.That(group.GetProperty("region").GetString()).IsEqualTo("west");
        await Assert.That(group.GetProperty("policy").GetProperty("enabled").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task WildcardPropertiesRequireAnExplicitDomainMapping()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:VendorCode"] = Value("\"west\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("VendorCode", "group")
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:VendorCode", 1));
    }

    [Test]
    public async Task WildcardMappingSelectsDomainPropertiesBeforeReferenceClassification()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var deniedType = new NodeId("RestrictedReferenceType", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:VendorCode"] = Value("\"west\"", BuiltInType.String)
            },
            ReferenceTypeFailures =
            {
                [deniedType] = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType denied.")
            }
        };
        var seen = new List<OpcUaPropertyMappingContext>();
        var reader = await ModelReader(session, model, wildcardPropertyMapping: context =>
        {
            seen.Add(context);
            return context.Reference.BrowseName.Name == "VendorCode";
        });
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("VendorCode", "group"),
            new(new NodeId("group:Unrelated", 1), new QualifiedName("Unrelated", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, deniedType)
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("vendorcode").GetString()).IsEqualTo("west");
        await Assert.That(group.TryGetProperty("unrelated", out _)).IsFalse();
        await Assert.That(session.ReferenceTypeChecks).DoesNotContain(deniedType);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:Unrelated", 1));
        await Assert.That(seen.Any(context => context.Reference.BrowseName.Name == "GroupId")).IsFalse();
        var selected = seen.Single(context => context.Reference.BrowseName.Name == "VendorCode");
        await Assert.That(selected.Entity).IsEqualTo(GroupNode);
        await Assert.That(selected.Owner).IsEqualTo(OpcUaAttributeOwnerKind.Group);
        await Assert.That(selected.AttributeName).IsEqualTo("vendorcode");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConditionalWildcardMappingUsesOnlyTheActiveBranch(bool active)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "rank":"uinteger",
              "mode":{"type":"string","ifvalues":{"open":{"siblingattributes":{"*":"string"}}}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Rank"] = Value("42", BuiltInType.UInt32),
                ["group:Mode"] = Value(active ? "\"open\"" : "\"closed\"", BuiltInType.String),
                ["group:Extra"] = Value("\"value\"", BuiltInType.String)
            }
        };
        var mapped = new List<string>();
        var reader = await ModelReader(session, model, wildcardPropertyMapping: context =>
        {
            mapped.Add(context.AttributeName);
            return true;
        });
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Rank", "group"),
            VariableRef("Extra", "group"), VariableRef("Mode", "group")
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("rank").GetUInt32()).IsEqualTo(42u);
        await Assert.That(group.TryGetProperty("extra", out var extra)).IsEqualTo(active);
        if (active)
        {
            await Assert.That(extra.GetString()).IsEqualTo("value");
            await Assert.That(mapped).Contains("extra");
        }
        else
        {
            await Assert.That(mapped).IsEmpty();
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:Extra", 1));
        }
        await Assert.That(mapped).DoesNotContain("rank");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WildcardMappingUsesActiveNamedDefinitionsBeforeTheWildcard(bool namedActive)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "*":"string",
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"boolean"}}}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value(namedActive ? "\"on\"" : "\"off\"", BuiltInType.String),
                ["group:Extra"] = namedActive
                    ? Value("true", BuiltInType.Boolean) : Value("\"fallback\"", BuiltInType.String)
            }
        };
        var mapped = new List<string>();
        var reader = await ModelReader(session, model, wildcardPropertyMapping: context =>
        {
            mapped.Add(context.AttributeName);
            return true;
        });
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Extra", "group"), VariableRef("Mode", "group")
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        if (namedActive)
        {
            await Assert.That(group.GetProperty("extra").GetBoolean()).IsTrue();
            await Assert.That(mapped).DoesNotContain("extra");
        }
        else
        {
            await Assert.That(group.GetProperty("extra").GetString()).IsEqualTo("fallback");
            await Assert.That(mapped).Contains("extra");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WildcardMappingRejectsDuplicateAttributeNames(bool reverse)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var session = new FakeSession
        {
            JsonValues = { ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String) }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        var references = new List<OpcUaReference>
        {
            VariableRef("GroupId", "group"),
            VariableRef("VendorCode", "first"),
            VariableRef("VENDORCODE", "second")
        };
        if (reverse) references.Reverse();
        session.BrowsePages[GroupNode] = new([new(references)]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("first:VendorCode", 1));
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("second:VENDORCODE", 1));
    }

    [Test]
    [Arguments("invalid-name")]
    [Arguments("unicode-name")]
    [Arguments("invalid-value")]
    [Arguments("missing-type")]
    public async Task WildcardMappingRejectsInvalidSelectedProperties(string scenario)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var browseName = scenario switch
        {
            "invalid-name" => "Vendor-Code",
            "unicode-name" => "\u212Aey",
            _ => "VendorCode"
        };
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:VendorCode"] = scenario == "missing-type"
                    ? Value("""{"Mode":"open"}""", BuiltInType.ExtensionObject)
                    : Value("42", BuiltInType.UInt32)
            }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef(browseName, "group")
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        if (scenario is "invalid-name" or "unicode-name")
        {
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:" + browseName, 1));
        }
    }

    [Test]
    public async Task WildcardMappingReadsSameTargetOnlyOnce()
    {
        const string model = """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:VendorCode"] = Value("\"west\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("VendorCode", "group"),
            new(new NodeId("group:VendorCode", 1), new QualifiedName("VENDORCODE", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("vendorcode").GetString()).IsEqualTo("west");
        await Assert.That(session.JsonValueReads.Count(node => node == new NodeId("group:VendorCode", 1)))
            .IsEqualTo(1);
    }

    [Test]
    public async Task WildcardMappingNormalizesTypedExtensionObjectFields()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "*":{"type":"object","attributes":{"enabled":"boolean"}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Policy"] = Value("""{"Enabled":true}""", BuiltInType.ExtensionObject, "PolicyDataType")
            }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Policy", "group")
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("policy").GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(group.TryGetProperty("groupid", out _)).IsFalse();
    }

    [Test]
    [Arguments("""{"Enabled":"yes"}""")]
    [Arguments("""{"Enabled":true,"ENABLED":false}""")]
    public async Task WildcardMappingRejectsInvalidTypedExtensionFields(string value)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "*":{"type":"object","attributes":{"enabled":"boolean"}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Policy"] = Value(value, BuiltInType.ExtensionObject, "PolicyDataType")
            }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Policy", "group")
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("registry")]
    [Arguments("group")]
    [Arguments("resource")]
    [Arguments("meta")]
    [Arguments("version")]
    public async Task WildcardMappingKeepsEntityAndBindingPropertiesSeparate(string owner)
    {
        const string model = """
            {"attributes":{"*":"string"},"groups":{"teams":{"singular":"team",
              "attributes":{"*":"string"},"resources":{"schemas":{"singular":"schema",
                "attributes":{"*":"string"},"metaattributes":{"*":"string"}}}}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["root:VendorCode"] = Value("\"registry-value\"", BuiltInType.String),
                ["root:EventSourceUrl"] = Value("\"event-url\"", BuiltInType.String),
                ["root:CapabilitiesSnapshot"] = Value("\"snapshot\"", BuiltInType.String),
                ["root:CapabilitiesInfo"] = Value("\"info\"", BuiltInType.String),
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:CollectionName"] = Value("\"teams\"", BuiltInType.String),
                ["group:VendorCode"] = Value("\"group-value\"", BuiltInType.String),
                ["group:OriginRegistry"] = Value("\"origin\"", BuiltInType.String),
                ["group:ExternalReference"] = Value("\"external\"", BuiltInType.String),
                ["group:GroupUrl"] = Value("\"group-url\"", BuiltInType.String),
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:Policy"] = Value("\"resource-value\"", BuiltInType.String),
                ["logical:MetaPolicy"] = Value("\"meta-value\"", BuiltInType.String),
                ["logical:OriginRegistry"] = Value("\"origin\"", BuiltInType.String),
                ["logical:ExternalReference"] = Value("\"external\"", BuiltInType.String),
                ["exact:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["exact:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["exact:MetaPolicy"] = Value("\"version-value\"", BuiltInType.String),
                ["exact:OriginRegistry"] = Value("\"origin\"", BuiltInType.String),
                ["exact:ExternalReference"] = Value("\"external\"", BuiltInType.String)
            }
        };
        var contexts = new List<OpcUaPropertyMappingContext>();
        var reader = await ModelReader(session, model, wildcardPropertyMapping: context =>
        {
            contexts.Add(context);
            return true;
        });
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef("VendorCode", "root"),
            VariableRef("EventSourceUrl", "root"), VariableRef("CapabilitiesSnapshot", "root"),
            VariableRef("CapabilitiesInfo", "root"), TypedObjectRef("team-a", GroupNode, GroupType)
        ])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("CollectionName", "group"),
            VariableRef("VendorCode", "group"), VariableRef("OriginRegistry", "group"),
            VariableRef("ExternalReference", "group"), VariableRef("GroupUrl", "group"),
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("Policy", "logical"),
            VariableRef("MetaPolicy", "logical"), VariableRef("OriginRegistry", "logical"),
            VariableRef("ExternalReference", "logical"),
            TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
        ])]);
        session.BrowsePages[VersionsNode] = new([new([
            TypedObjectRef("v2", VersionTwoNode, ResourceType)
        ])]);
        session.BrowsePages[VersionTwoNode] = new([new([
            VariableRef("ResourceId", "exact"), VariableRef("VersionId", "exact"),
            VariableRef("MetaPolicy", "exact"), VariableRef("OriginRegistry", "exact"),
            VariableRef("ExternalReference", "exact")
        ])]);

        var entity = owner switch
        {
            "registry" => await reader.ReadRegistryPropertiesAsync(File),
            "group" => await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType),
            "resource" => await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType),
            "meta" => await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType),
            "version" => await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType),
            _ => throw new InvalidOperationException()
        };

        var (name, value, expectedOwner, expectedNode) = owner switch
        {
            "registry" => ("vendorcode", "registry-value", OpcUaAttributeOwnerKind.Registry, File),
            "group" => ("vendorcode", "group-value", OpcUaAttributeOwnerKind.Group, GroupNode),
            "resource" => ("policy", "resource-value", OpcUaAttributeOwnerKind.Resource, LogicalResourceNode),
            "meta" => ("policy", "meta-value", OpcUaAttributeOwnerKind.ResourceMeta, LogicalResourceNode),
            "version" => ("metapolicy", "version-value", OpcUaAttributeOwnerKind.Version, VersionTwoNode),
            _ => throw new InvalidOperationException()
        };
        await Assert.That(entity.GetProperty(name).GetString()).IsEqualTo(value);
        await Assert.That(contexts.Count).IsEqualTo(1);
        await Assert.That(contexts[0].Owner).IsEqualTo(expectedOwner);
        await Assert.That(contexts[0].Entity).IsEqualTo(expectedNode);
        await Assert.That(contexts[0].AttributeName).IsEqualTo(name);
        foreach (var bindingProperty in new[]
                 {
                     "root:EventSourceUrl", "root:CapabilitiesSnapshot", "root:CapabilitiesInfo",
                     "group:OriginRegistry", "group:ExternalReference", "group:GroupUrl",
                     "logical:OriginRegistry", "logical:ExternalReference",
                     "exact:OriginRegistry", "exact:ExternalReference"
                 })
        {
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId(bindingProperty, 1));
        }
        await Assert.That(entity.TryGetProperty("registryid", out _) == (owner == "registry")).IsTrue();
        await Assert.That(entity.TryGetProperty("groupid", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("resourceid", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("eventsourceurl", out _)).IsFalse();
    }

    [Test]
    public async Task WildcardBindingPropertiesDoNotRequireADomainMapping()
    {
        const string model = """{"attributes":{"*":"string"},"groups":{"teams":{"singular":"team"}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef("EventSourceUrl", "root"),
            VariableRef("CapabilitiesSnapshot", "root"), VariableRef("CapabilitiesInfo", "root")
        ])]);

        var registry = await reader.ReadRegistryPropertiesAsync(File);

        await Assert.That(registry.GetProperty("registryid").GetString()).IsEqualTo("registry-a");
        await Assert.That(registry.TryGetProperty("eventsourceurl", out _)).IsFalse();
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("root:EventSourceUrl", 1));
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("root:CapabilitiesSnapshot", 1));
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("root:CapabilitiesInfo", 1));
    }

    [Test]
    [Arguments("registry")]
    [Arguments("group")]
    [Arguments("resource")]
    [Arguments("version")]
    public async Task NamedModelAttributesDoNotImplicitlyProjectBindingProperties(string owner)
    {
        const string model = """
            {"attributes":{"eventsourceurl":"string","capabilitiessnapshot":"string","capabilitiesinfo":"string"},
             "groups":{"teams":{"singular":"team","attributes":{
               "collectionname":"string","originregistry":"string","externalreference":"string","groupurl":"string"
             },"resources":{"schemas":{"singular":"schema","attributes":{
               "originregistry":"string","externalreference":"string"
             }}}}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["root:EventSourceUrl"] = Value("\"event-url\"", BuiltInType.String),
                ["root:CapabilitiesSnapshot"] = Value("\"snapshot\"", BuiltInType.String),
                ["root:CapabilitiesInfo"] = Value("\"info\"", BuiltInType.String),
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:CollectionName"] = Value("\"teams\"", BuiltInType.String),
                ["group:OriginRegistry"] = Value("\"origin\"", BuiltInType.String),
                ["group:ExternalReference"] = Value("\"external\"", BuiltInType.String),
                ["group:GroupUrl"] = Value("\"group-url\"", BuiltInType.String),
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:OriginRegistry"] = Value("\"origin\"", BuiltInType.String),
                ["logical:ExternalReference"] = Value("\"external\"", BuiltInType.String),
                ["exact:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["exact:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["exact:OriginRegistry"] = Value("\"origin\"", BuiltInType.String),
                ["exact:ExternalReference"] = Value("\"external\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef("EventSourceUrl", "root"),
            VariableRef("CapabilitiesSnapshot", "root"), VariableRef("CapabilitiesInfo", "root"),
            TypedObjectRef("team-a", GroupNode, GroupType)
        ])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("CollectionName", "group"),
            VariableRef("OriginRegistry", "group"), VariableRef("ExternalReference", "group"),
            VariableRef("GroupUrl", "group"), TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("OriginRegistry", "logical"),
            VariableRef("ExternalReference", "logical"),
            TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
        ])]);
        session.BrowsePages[VersionsNode] = new([new([
            TypedObjectRef("v2", VersionTwoNode, ResourceType)
        ])]);
        session.BrowsePages[VersionTwoNode] = new([new([
            VariableRef("ResourceId", "exact"), VariableRef("VersionId", "exact"),
            VariableRef("OriginRegistry", "exact"), VariableRef("ExternalReference", "exact")
        ])]);

        var entity = owner switch
        {
            "registry" => await reader.ReadRegistryPropertiesAsync(File),
            "group" => await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType),
            "resource" => await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType),
            "version" => await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType),
            _ => throw new InvalidOperationException()
        };

        var excluded = owner switch
        {
            "registry" => new[] { "eventsourceurl", "capabilitiessnapshot", "capabilitiesinfo" },
            "group" => new[] { "collectionname", "originregistry", "externalreference", "groupurl" },
            _ => new[] { "originregistry", "externalreference" }
        };
        foreach (var name in excluded)
        {
            await Assert.That(entity.TryGetProperty(name, out _)).IsFalse();
        }
        var prefix = owner switch { "registry" => "root", "group" => "group", "resource" => "logical", _ => "exact" };
        foreach (var name in excluded.Where(name => name != "collectionname"))
        {
            var browseName = name switch
            {
                "eventsourceurl" => "EventSourceUrl",
                "capabilitiessnapshot" => "CapabilitiesSnapshot",
                "capabilitiesinfo" => "CapabilitiesInfo",
                "originregistry" => "OriginRegistry",
                "externalreference" => "ExternalReference",
                "groupurl" => "GroupUrl",
                _ => throw new InvalidOperationException()
            };
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId($"{prefix}:{browseName}", 1));
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task BindingNameDomainMappingSelectsOnlyTheDomainProperty(bool wildcard, bool reverse)
    {
        var attributes = wildcard ? """{"*":"string"}""" : """{"eventsourceurl":"string"}""";
        var model = """{"attributes":""" + attributes + ""","groups":{"teams":{"singular":"team"}}}""";
        var domain = new NodeId("domain:EventSourceUrl", 2);
        var binding = new NodeId("root:EventSourceUrl", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["root:EventSourceUrl"] = Value("\"binding-url\"", BuiltInType.String),
                ["domain:EventSourceUrl"] = Value("\"domain-url\"", BuiltInType.String)
            }
        };
        var bindingContexts = new List<OpcUaPropertyMappingContext>();
        var wildcardContexts = new List<OpcUaPropertyMappingContext>();
        var reader = await ModelReader(session, model, wildcardPropertyMapping: context =>
        {
            wildcardContexts.Add(context);
            return true;
        }, bindingNameDomainMapping: context =>
        {
            bindingContexts.Add(context);
            return context.Reference.Target == domain;
        });
        var reserved = new List<OpcUaReference>
        {
            VariableRef("EventSourceUrl", "root"),
            new(domain, new QualifiedName("EventSourceUrl", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        };
        if (reverse) reserved.Reverse();
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), .. reserved
        ])]);

        var registry = await reader.ReadRegistryPropertiesAsync(File);

        await Assert.That(registry.GetProperty("eventsourceurl").GetString()).IsEqualTo("domain-url");
        await Assert.That(session.JsonValueReads).Contains(domain);
        await Assert.That(session.JsonValueReads).DoesNotContain(binding);
        await Assert.That(bindingContexts.Count).IsEqualTo(2);
        await Assert.That(bindingContexts.All(context =>
            context.Entity == File && context.Owner == OpcUaAttributeOwnerKind.Registry &&
            context.AttributeName == "eventsourceurl")).IsTrue();
        await Assert.That(wildcardContexts.Count).IsEqualTo(wildcard ? 1 : 0);
        if (wildcard)
        {
            await Assert.That(wildcardContexts[0].Reference.Target).IsEqualTo(domain);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BindingNameDomainMappingRejectsTwoSelectedDomainProperties(bool reverse)
    {
        const string model =
            """{"attributes":{"eventsourceurl":"string"},"groups":{"teams":{"singular":"team"}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime)
            }
        };
        var reader = await ModelReader(session, model, bindingNameDomainMapping: _ => true);
        var properties = new List<OpcUaReference>
        {
            new(new NodeId("domain:first", 2), new QualifiedName("EventSourceUrl", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty),
            new(new NodeId("domain:second", 3), new QualifiedName("EventSourceUrl", 3),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        };
        if (reverse) properties.Reverse();
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), .. properties
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadRegistryPropertiesAsync(File));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("domain:first", 2));
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("domain:second", 3));
    }

    [Test]
    public async Task BindingNameDomainMappingKeepsGroupCollectionIdentitySeparate()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","attributes":{"collectionname":"string"}}}}""";
        var binding = new NodeId("group:CollectionName", 1);
        var domain = new NodeId("domain:CollectionName", 2);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:CollectionName"] = Value("\"teams\"", BuiltInType.String),
                ["domain:CollectionName"] = Value("\"west\"", BuiltInType.String)
            }
        };
        var contexts = new List<OpcUaPropertyMappingContext>();
        var reader = await ModelReader(session, model, bindingNameDomainMapping: context =>
        {
            contexts.Add(context);
            return context.Reference.Target == domain;
        });
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("CollectionName", "group"),
            new(domain, new QualifiedName("CollectionName", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("collectionname").GetString()).IsEqualTo("west");
        await Assert.That(session.JsonValueReads).DoesNotContain(binding);
        await Assert.That(session.JsonValueReads.Count(node => node == domain)).IsEqualTo(1);
        await Assert.That(contexts.Count).IsEqualTo(2);
        await Assert.That(contexts.All(context =>
            context.Entity == GroupNode && context.Owner == OpcUaAttributeOwnerKind.Group &&
            context.AttributeName == "collectionname")).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ResourceUrlSelectionKeepsDomainExternalReferenceSeparate(
        bool exactVersion, bool hasBindingReference)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema",
              "attributes":{"externalreference":"string"}
            }}}}}
            """;
        var domain = new NodeId("domain:ExternalReference", 2);
        var binding = new NodeId("selected:ExternalReference", 1);
        var external = new ExpandedNodeId("remote", "urn:remote");
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:ResourceUrl"] = Value("\"opc.tcp://provider.example:4840\"", BuiltInType.String),
                ["domain:ExternalReference"] = Value("\"domain-value\"", BuiltInType.String)
            },
            ExpandedNodeIds = { ["selected:ExternalReference"] = external }
        };
        var reader = await ModelReader(session, model,
            resourceUrlMapping: _ => new(OpcUaResourceUrlKind.ProviderLocator,
                OpcUaResourceUrlConflictResolution.UseExternalReference),
            bindingNameDomainMapping: context => context.Reference.Target == domain);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        var references = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "selected"),
            VariableRef("VersionId", "selected"),
            VariableRef("ResourceUrl", "selected"),
            new(domain, new QualifiedName("ExternalReference", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        };
        if (hasBindingReference) references.Add(VariableRef("ExternalReference", "selected"));
        session.BrowsePages[selectedNode] = new([new(references)]);

        var projection = await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
            ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);
        var observedReference = await reader.ReadExternalReferenceAsync(GroupNode, "/teams/team-a", "schemas",
            "schema-a", ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);

        await Assert.That(projection.Metadata.GetProperty("externalreference").GetString()).IsEqualTo("domain-value");
        await Assert.That(observedReference).IsEqualTo(hasBindingReference ? external : null);
        await Assert.That(session.ExpandedNodeIdReads).DoesNotContain(domain);
        await Assert.That(session.ExpandedNodeIdReads.Count(node => node == binding))
            .IsEqualTo(hasBindingReference ? 3 : 0);
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, false)]
    [Arguments(false, true, true)]
    [Arguments(true, false, false)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    [Arguments(true, true, true)]
    public async Task ResourceUrlBindingAndSameNamedDomainPropertyRemainSeparate(
        bool exactVersion, bool hasBindingUrl, bool wildcard)
    {
        var attributes = wildcard ? """{"*":"string"}""" : """{"resourceurl":"string"}""";
        var model = """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":""" +
            attributes + "}}}}}";
        var domain = new NodeId("domain:ResourceUrl", 2);
        var native = new NodeId("selected:ResourceUrl", 1);
        var mappingCalls = 0;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:ResourceUrl"] = Value("\"opc.tcp://provider.example:4840\"", BuiltInType.String),
                ["domain:ResourceUrl"] = Value("\"domain-value\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model,
            resourceUrlMapping: _ =>
            {
                mappingCalls++;
                return new(OpcUaResourceUrlKind.ProviderLocator);
            },
            wildcardPropertyMapping: context => context.Reference.Target == domain,
            bindingNameDomainMapping: context => context.Reference.Target == domain);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        var references = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "selected"),
            VariableRef("VersionId", "selected"),
            new(domain, new QualifiedName("ResourceUrl", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        };
        if (hasBindingUrl) references.Add(VariableRef("ResourceUrl", "selected"));
        session.BrowsePages[selectedNode] = new([new(references)]);

        var projection = await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
            ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);

        await Assert.That(projection.Metadata.GetProperty("resourceurl").GetString()).IsEqualTo("domain-value");
        await Assert.That(projection.ResourceUrl?.Value)
            .IsEqualTo(hasBindingUrl ? "opc.tcp://provider.example:4840" : null);
        await Assert.That(mappingCalls).IsEqualTo(hasBindingUrl ? 2 : 0);
        await Assert.That(session.JsonValueReads.Count(node => node == native)).IsEqualTo(hasBindingUrl ? 2 : 0);
        await Assert.That(session.JsonValueReads.Count(node => node == domain)).IsEqualTo(hasBindingUrl ? 2 : 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BindingResourceUrlCannotSatisfyRequiredDomainAttribute(bool exactVersion)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema",
              "attributes":{"resourceurl":{"type":"string","required":true}}
            }}}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:ResourceUrl"] = Value("\"opc.tcp://provider.example:4840\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model,
            resourceUrlMapping: _ => new(OpcUaResourceUrlKind.ProviderLocator));
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        session.BrowsePages[selectedNode] = new([new([
            VariableRef("ResourceId", "selected"), VariableRef("VersionId", "selected"),
            VariableRef("ResourceUrl", "selected")
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Diagnostic).IsEqualTo("invalid_attribute at /resourceurl");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SameNamedDomainResourceUrlsRejectDistinctSelectedProperties(bool wildcard, bool reverse)
    {
        var attributes = wildcard ? """{"*":"string"}""" : """{"resourceurl":"string"}""";
        var model = """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":""" +
            attributes + "}}}}}";
        var first = new OpcUaReference(new NodeId("domain-a:ResourceUrl", 2),
            new QualifiedName("ResourceUrl", 2), NodeClass.Variable, VariableTypeIds.PropertyType,
            ReferenceTypeIds.HasProperty);
        var second = new OpcUaReference(new NodeId("domain-b:ResourceUrl", 3),
            new QualifiedName("ResourceUrl", 3), NodeClass.Variable, VariableTypeIds.PropertyType,
            ReferenceTypeIds.HasProperty);
        var session = new FakeSession
        {
            JsonValues = { ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String) }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true,
            bindingNameDomainMapping: _ => true);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "selected"), reverse ? second : first, reverse ? first : second
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(session.JsonValueReads).DoesNotContain(first.Target);
        await Assert.That(session.JsonValueReads).DoesNotContain(second.Target);
    }

    [Test]
    public async Task DomainResourceUrlWildcardRequiresItsOwnSelectionPolicy()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema",
              "attributes":{"*":"string"}
            }}}}}
            """;
        var domain = new NodeId("domain:ResourceUrl", 2);
        var session = new FakeSession
        {
            JsonValues = { ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String) }
        };
        var reader = await ModelReader(session, model,
            bindingNameDomainMapping: context => context.Reference.Target == domain);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "selected"),
            new(domain, new QualifiedName("ResourceUrl", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.JsonValueReads).DoesNotContain(domain);
    }

    [Test]
    [Arguments(false, "schema", "none")]
    [Arguments(false, "schema", "provider")]
    [Arguments(false, "schema", "document")]
    [Arguments(false, "resource", "none")]
    [Arguments(false, "resource", "provider")]
    [Arguments(false, "resource", "document")]
    [Arguments(true, "schema", "none")]
    [Arguments(true, "schema", "provider")]
    [Arguments(true, "schema", "document")]
    [Arguments(true, "resource", "none")]
    [Arguments(true, "resource", "provider")]
    [Arguments(true, "resource", "document")]
    public async Task DomainDocumentUrlPropertiesRequireDistinctSelectedPaths(
        bool exactVersion, string singular, string bindingKind)
    {
        var model = """{"groups":{"teams":{"singular":"team","resources":{"items":{"singular":""" +
            "\"" + singular + "\"}}}}}";
        var propertyName = singular == "schema" ? "SchemaUrl" : "ResourceUrl";
        var domain = new NodeId("domain:" + propertyName, 2);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"item-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:ResourceUrl"] = Value("\"https://example.test/native\"", BuiltInType.String),
                ["domain:" + propertyName] = Value("\"https://example.test/domain\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model,
            resourceUrlMapping: _ => new(bindingKind == "document"
                ? OpcUaResourceUrlKind.DomainDocument
                : OpcUaResourceUrlKind.ProviderLocator),
            bindingNameDomainMapping: context => context.Reference.Target == domain);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("item-a", LogicalResourceNode, ResourceType)
        ])]);
        var selectedNode = exactVersion ? VersionTwoNode : LogicalResourceNode;
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        var references = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "selected"),
            VariableRef("VersionId", "selected"),
            new(domain, new QualifiedName(propertyName, 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        };
        if (bindingKind != "none") references.Add(VariableRef("ResourceUrl", "selected"));
        session.BrowsePages[selectedNode] = new([new(references)]);

        if (bindingKind == "document")
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a", "items", "item-a",
                    ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        }
        else
        {
            var projection = await reader.ReadResourceProjectionAsync(GroupNode, "/teams/team-a", "items", "item-a",
                ResourceType, exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);
            await Assert.That(projection.Metadata.TryGetProperty(singular + "url", out _)).IsFalse();
            await Assert.That(projection.ResourceUrl?.Mapping.Kind)
                .IsEqualTo(bindingKind == "provider" ? OpcUaResourceUrlKind.ProviderLocator : null);
            await Assert.That(session.JsonValueReads).DoesNotContain(domain);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OriginRegistryReadKeepsSameNamedDomainPropertySeparate(bool hasBindingOrigin)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema",
              "attributes":{"originregistry":"string"}
            }}}}}
            """;
        var domain = new NodeId("domain:OriginRegistry", 2);
        var originType = new NodeId("RegistryOriginDataType", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["domain:OriginRegistry"] = Value("\"domain-value\"", BuiltInType.String)
            },
            OriginValue = new("urn:origin", "", ExpandedNodeId.Null)
        };
        var reader = await ModelReader(session, model,
            bindingNameDomainMapping: context => context.Reference.Target == domain);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var references = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "logical"),
            new(domain, new QualifiedName("OriginRegistry", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        };
        if (hasBindingOrigin) references.Add(VariableRef("OriginRegistry", "logical"));
        session.BrowsePages[LogicalResourceNode] = new([new(references)]);

        if (hasBindingOrigin)
        {
            var origin = await reader.ReadOriginRegistryAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, originType);
            await Assert.That(ReferenceEquals(origin, session.OriginValue)).IsTrue();
            await Assert.That(session.OriginReads.Single())
                .IsEqualTo((new NodeId("logical:OriginRegistry", 1), originType));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadOriginRegistryAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, originType));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(session.OriginReads).IsEmpty();
        }
        await Assert.That(session.OriginReads.Any(read => read.Variable == domain)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConditionalBindingNameDomainMappingOnlySelectsActiveAttributes(bool active)
    {
        const string model = """
            {"attributes":{"mode":{"type":"string","ifvalues":{"open":{"siblingattributes":{
              "eventsourceurl":"string"
            }}}}},"groups":{"teams":{"singular":"team"}}}
            """;
        var domain = new NodeId("domain:EventSourceUrl", 2);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["RegistryId"] = Value("\"registry-a\"", BuiltInType.String),
                ["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String),
                ["Xid"] = Value("\"/\"", BuiltInType.String),
                ["Epoch"] = Value("1", BuiltInType.UInt32),
                ["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["root:Mode"] = Value(active ? "\"open\"" : "\"closed\"", BuiltInType.String),
                ["domain:EventSourceUrl"] = Value("\"domain-url\"", BuiltInType.String)
            }
        };
        var contexts = new List<OpcUaPropertyMappingContext>();
        var reader = await ModelReader(session, model, bindingNameDomainMapping: context =>
        {
            contexts.Add(context);
            return true;
        });
        session.BrowsePages[File] = new([new([
            VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"), VariableRef("Epoch"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef("Mode", "root"),
            new(domain, new QualifiedName("EventSourceUrl", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ])]);

        var registry = await reader.ReadRegistryPropertiesAsync(File);

        await Assert.That(registry.TryGetProperty("eventsourceurl", out var value)).IsEqualTo(active);
        await Assert.That(contexts.Count).IsEqualTo(active ? 1 : 0);
        if (active)
        {
            await Assert.That(value.GetString()).IsEqualTo("domain-url");
            await Assert.That(session.JsonValueReads).Contains(domain);
        }
        else
        {
            await Assert.That(session.JsonValueReads).DoesNotContain(domain);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BindingNameDomainMappingClassifiesOnlySelectedReferences(bool selected)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","attributes":{"externalreference":"string"}}}}""";
        var deniedType = new NodeId("RestrictedReferenceType", 1);
        var denied = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType denied.");
        var session = new FakeSession
        {
            JsonValues = { ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String) },
            ReferenceTypeFailures = { [deniedType] = denied }
        };
        var reader = await ModelReader(session, model, bindingNameDomainMapping: _ => selected);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"),
            new(new NodeId("domain:ExternalReference", 2), new QualifiedName("ExternalReference", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, deniedType)
        ])]);

        if (selected)
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(session.ReferenceTypeChecks).Contains(deniedType);
        }
        else
        {
            var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);
            await Assert.That(group.TryGetProperty("externalreference", out _)).IsFalse();
            await Assert.That(session.ReferenceTypeChecks).DoesNotContain(deniedType);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequiredNamedAttributeCannotBeSatisfiedByAnUnselectedBindingProperty(bool mappingProvided)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "externalreference":{"type":"string","required":true}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:ExternalReference"] = Value("\"binding-target\"", BuiltInType.String)
            }
        };
        Func<OpcUaPropertyMappingContext, bool>? mapping = mappingProvided ? _ => false : null;
        var reader = await ModelReader(session, model, bindingNameDomainMapping: mapping);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("ExternalReference", "group")
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:ExternalReference", 1));
    }

    [Test]
    public async Task SelectedBindingNameWildcardStillRequiresWildcardDomainMapping()
    {
        const string model = """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var session = new FakeSession
        {
            JsonValues = { ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String) }
        };
        var reader = await ModelReader(session, model, bindingNameDomainMapping: _ => true);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("ExternalReference", "group")
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:ExternalReference", 1));
    }

    [Test]
    [Arguments("additional")]
    [Arguments("named")]
    [Arguments("wildcard")]
    public async Task BindingNameDomainMappingStopsImmediatelyAfterCancellation(string phase)
    {
        var attributes = phase switch
        {
            "additional" => """{"collectionname":"string"}""",
            "named" => """{"externalreference":"string"}""",
            _ => """{"*":"string"}"""
        };
        var model = """{"groups":{"teams":{"singular":"team","attributes":""" + attributes + "}}}";
        var browseName = phase == "additional" ? "CollectionName" : "ExternalReference";
        var deniedType = new NodeId("RestrictedReferenceType", 1);
        var candidate = new NodeId("domain:" + browseName, 2);
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var session = new FakeSession
        {
            JsonValues = { ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String) },
            ReferenceTypeFailures =
            {
                [deniedType] = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType denied.")
            }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true,
            bindingNameDomainMapping: _ =>
            {
                calls++;
                cancellation.Cancel();
                return true;
            });
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"),
            new(candidate, new QualifiedName(browseName, 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, deniedType)
        ])]);

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType, cancellation.Token));

        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(session.ReferenceTypeChecks).DoesNotContain(deniedType);
        await Assert.That(session.JsonValueReads).DoesNotContain(candidate);
    }

    [Test]
    [Arguments("property")]
    [Arguments("subtype")]
    [Arguments("data-variable")]
    [Arguments("invalid-component")]
    [Arguments("denied")]
    public async Task WildcardMappingClassifiesSelectedReferences(string kind)
    {
        const string model = """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var customType = new NodeId("CustomReference", 1);
        var denied = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType denied.");
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:VendorCode"] = Value("\"west\"", BuiltInType.String)
            }
        };
        session.Subtypes.Add((customType, ReferenceTypeIds.HasProperty));
        if (kind == "denied") session.ReferenceTypeFailures[customType] = denied;
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        var reference = kind switch
        {
            "subtype" or "denied" => new OpcUaReference(new NodeId("group:VendorCode", 1),
                new QualifiedName("VendorCode", 1), NodeClass.Variable, VariableTypeIds.PropertyType, customType),
            "data-variable" => DataVariableRef("VendorCode", "group"),
            "invalid-component" => new OpcUaReference(new NodeId("group:VendorCode", 1),
                new QualifiedName("VendorCode", 1), NodeClass.Variable, VariableTypeIds.PropertyType,
                ReferenceTypeIds.HasComponent),
            _ => VariableRef("VendorCode", "group")
        };
        session.BrowsePages[GroupNode] = new([new([VariableRef("GroupId", "group"), reference])]);

        if (kind is "invalid-component" or "denied")
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));
            await Assert.That(failure!.Code).IsEqualTo(
                kind == "denied" ? FederationErrorCode.PolicyDenied : FederationErrorCode.InvalidPackage);
            if (kind == "denied") await Assert.That(ReferenceEquals(failure, denied)).IsTrue();
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:VendorCode", 1));
            return;
        }

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);
        if (kind == "data-variable")
        {
            await Assert.That(group.TryGetProperty("vendorcode", out _)).IsFalse();
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:VendorCode", 1));
        }
        else
        {
            await Assert.That(group.GetProperty("vendorcode").GetString()).IsEqualTo("west");
        }
    }

    [Test]
    public async Task WildcardMappingRejectsCollisionsWithFixedProperties()
    {
        const string model = """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var session = new FakeSession
        {
            JsonValues = { ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String) }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: _ => true);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("TEAMID", "collision")
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("collision:TEAMID", 1));
    }

    [Test]
    [Arguments("mapping")]
    [Arguments("read")]
    public async Task WildcardMappingStopsAfterCancellation(string phase)
    {
        const string model = """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        using var cancellation = new CancellationTokenSource();
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:First"] = Value("\"one\"", BuiltInType.String),
                ["group:Second"] = Value("\"two\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model, wildcardPropertyMapping: context =>
        {
            if (phase == "mapping" && context.AttributeName == "second") cancellation.Cancel();
            return true;
        });
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("First", "group"), VariableRef("Second", "group")
        ])]);
        session.BeforeJsonRead = node =>
        {
            if (phase == "read" && node == new NodeId("group:First", 1)) cancellation.Cancel();
        };

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType, cancellation.Token));

        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:Second", 1));
        if (phase == "mapping")
        {
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:First", 1));
        }
    }

    [Test]
    public async Task WildcardMappingEnforcesTheBrowseReferenceBudget()
    {
        const string model = """{"groups":{"teams":{"singular":"team","attributes":{"*":"string"}}}}""";
        var session = new FakeSession();
        var calls = 0;
        var reader = await ModelReader(session, model, maxReferences: 3, wildcardPropertyMapping: _ =>
        {
            calls++;
            return true;
        });
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("First", "group"), VariableRef("Second", "group"),
            VariableRef("Third", "group")
        ])]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task GroupPropertiesIncludeActiveNestedConditionalAttributes(
        bool useDefaults, bool reverseBrowseOrder)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","required":true,"default":"on","ifvalues":{
                "on":{"siblingattributes":{
                  "phase":{"type":"string","required":true,"default":"ready","ifvalues":{
                    "ready":{"siblingattributes":{
                      "policy":{"type":"object","attributes":{"enabled":"boolean"}}
                    }}
                  }}
                }}
              }}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"oN\"", BuiltInType.String),
                ["group:Phase"] = Value("\"ReAdY\"", BuiltInType.String),
                ["group:Policy"] = Value("""{"Enabled":true}""", BuiltInType.ExtensionObject, "PolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        var properties = new List<OpcUaReference>
        {
            VariableRef("GroupId", "group"), VariableRef("Policy", "group")
        };
        if (!useDefaults)
        {
            properties.Add(VariableRef("Mode", "group"));
            properties.Add(VariableRef("Phase", "group"));
        }
        if (reverseBrowseOrder)
        {
            properties.Reverse();
        }
        session.BrowsePages[GroupNode] = new([new(properties)]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("mode").GetString()).IsEqualTo(useDefaults ? "on" : "oN");
        await Assert.That(group.GetProperty("phase").GetString()).IsEqualTo(useDefaults ? "ready" : "ReAdY");
        await Assert.That(group.GetProperty("policy").GetProperty("enabled").GetBoolean()).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourcePropertiesIncludeConditionalAttributesSelectedByContentType(bool exactVersion)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{
              "contenttype":{"type":"string","ifvalues":{"application/json":{"siblingattributes":{
                "checksum":{"type":"string","required":true}
              }}}}
            }}}}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:ContentType"] = Value("\"application/json\"", BuiltInType.String),
                ["selected:Checksum"] = Value("\"sha256:abc\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        session.BrowsePages[exactVersion ? VersionTwoNode : LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "selected"), VariableRef("VersionId", "selected"),
            VariableRef("ContentType", "selected"), VariableRef("Checksum", "selected")
        ])]);

        var resource = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType,
            exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);

        await Assert.That(resource.GetProperty("contenttype").GetString()).IsEqualTo("application/json");
        await Assert.That(resource.GetProperty("checksum").GetString()).IsEqualTo("sha256:abc");
    }

    [Test]
    [Arguments("isdefault", true)]
    [Arguments("isdefault", false)]
    [Arguments("formatvalidated", true)]
    [Arguments("formatvalidated", false)]
    public async Task VersionConditionalAttributesUseMappedSystemDiscriminator(string attribute, bool value)
    {
        const string modelTemplate = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{
              "isdefault":{"ifvalues":{
                "true":{"siblingattributes":{"active":{"type":"string","required":true}}},
                "false":{"siblingattributes":{"inactive":{"type":"string","required":true}}}
              }}
            }}}}}}
            """;
        var model = modelTemplate.Replace("isdefault", attribute, StringComparison.Ordinal);
        var browseName = attribute == "isdefault" ? "IsDefault" : "FormatValidated";
        var selectedName = value ? "Active" : "Inactive";
        var inactiveName = value ? "Inactive" : "Active";
        var restrictedType = new NodeId("RestrictedReferenceType", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:" + browseName] = Value(value ? "true" : "false", BuiltInType.Boolean),
                ["selected:" + selectedName] = Value("\"selected\"", BuiltInType.String)
            },
            ReferenceTypeFailures =
            {
                [restrictedType] = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType browse denied.")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
        ])]);
        session.BrowsePages[VersionsNode] = new([new([TypedObjectRef("v2", VersionTwoNode, ResourceType)])]);
        session.BrowsePages[VersionTwoNode] = new([new([
            VariableRef("ResourceId", "selected"), VariableRef("VersionId", "selected"),
            VariableRef(browseName, "selected"), VariableRef(selectedName, "selected"),
            new OpcUaReference(new NodeId("restricted:" + inactiveName, 1),
                new QualifiedName(inactiveName, 1), NodeClass.Variable, VariableTypeIds.PropertyType, restrictedType)
        ])]);

        var version = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType);

        await Assert.That(version.GetProperty(attribute).GetBoolean()).IsEqualTo(value);
        await Assert.That(version.GetProperty(selectedName.ToLowerInvariant()).GetString()).IsEqualTo("selected");
        await Assert.That(version.TryGetProperty(inactiveName.ToLowerInvariant(), out _)).IsFalse();
        await Assert.That(session.JsonValueReads).Contains(new NodeId("selected:" + browseName, 1));
        await Assert.That(session.ReferenceTypeChecks).DoesNotContain(restrictedType);
    }

    [Test]
    public async Task VersionConditionalAttributesDoNotAssumeAnUnknownDefaultSelection()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{
              "isdefault":{"ifvalues":{"false":{"siblingattributes":{"inactive":"string"}}}}
            }}}}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:Inactive"] = Value("\"not-established\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
        ])]);
        session.BrowsePages[VersionsNode] = new([new([TypedObjectRef("v2", VersionTwoNode, ResourceType)])]);
        session.BrowsePages[VersionTwoNode] = new([new([
            VariableRef("ResourceId", "selected"), VariableRef("VersionId", "selected"),
            VariableRef("Inactive", "selected")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Inactive", 1));
    }

    [Test]
    [Arguments(false, "v2", true)]
    [Arguments(true, "v2", true)]
    [Arguments(true, "v1", false)]
    public async Task ResourceConditionalAttributesUseTheObservedDefaultVersion(
        bool exactVersion, string defaultVersionId, bool expectedDefault)
    {
        var (session, reader) = await ConditionalDefaultReader(exactVersion, defaultVersionId);

        var entity = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType,
            exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);

        var selected = expectedDefault ? "active" : "inactive";
        var inactive = expectedDefault ? "inactive" : "active";
        await Assert.That(entity.GetProperty("isdefault").GetBoolean()).IsEqualTo(expectedDefault);
        await Assert.That(entity.GetProperty(selected).GetString()).IsEqualTo("selected");
        await Assert.That(entity.TryGetProperty(inactive, out _)).IsFalse();
        await Assert.That(session.JsonValueReads.Count(node =>
            node == new NodeId("logical:VersionId", 1))).IsGreaterThanOrEqualTo(2);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:IsDefault", 1));
    }

    [Test]
    [Arguments("v2", true, false)]
    [Arguments("v1", false, false)]
    [Arguments("v2", false, true)]
    [Arguments("v1", true, true)]
    public async Task VersionConditionalAttributesCheckMappedDefaultAgainstLogicalResource(
        string defaultVersionId, bool mappedDefault, bool contradicts)
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId, mappedDefault);

        if (contradicts)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadResourcePropertiesAsync(
                    GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Active", 1));
            await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Inactive", 1));
        }
        else
        {
            var version = await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType);
            await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsEqualTo(mappedDefault);
            await Assert.That(version.GetProperty(mappedDefault ? "active" : "inactive").GetString())
                .IsEqualTo("selected");
        }
        await Assert.That(session.JsonValueReads).Contains(new NodeId("selected:IsDefault", 1));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceConditionalAttributesRejectDefaultChangeDuringProjection(bool exactVersion)
    {
        var (session, reader) = await ConditionalDefaultReader(exactVersion, "v2");
        var selectedPrefix = exactVersion ? "selected" : "logical";
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId(selectedPrefix + ":Active", 1))
            {
                session.JsonValues["logical:VersionId"] = Value("\"v1\"", BuiltInType.String);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType,
                exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).Contains(new NodeId(selectedPrefix + ":Active", 1));
    }

    [Test]
    [Arguments(null, "value")]
    [Arguments("v2", "value")]
    [Arguments(null, "removed")]
    [Arguments(null, "replaced")]
    public async Task VersionConditionalAttributesRejectMappedDefaultChanges(
        string? defaultVersionId, string change)
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId, mappedDefault: true);
        session.BeforeJsonRead = node =>
        {
            if (node != new NodeId("selected:Active", 1))
            {
                return;
            }
            if (change == "value")
            {
                session.JsonValues["selected:IsDefault"] = Value("false", BuiltInType.Boolean);
            }
            else
            {
                RemoveReference(session, VersionTwoNode, "IsDefault");
                if (change == "replaced")
                {
                    var remaining = session.BrowsePages[VersionTwoNode].Peek().References;
                    session.BrowsePages[VersionTwoNode] = new([new([
                        .. remaining, VariableRef("IsDefault", "replacement")
                    ])]);
                    session.JsonValues["replacement:IsDefault"] = Value("true", BuiltInType.Boolean);
                }
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).Contains(new NodeId("selected:Active", 1));
    }

    [Test]
    public async Task LogicalResourceRejectsMappedNonDefaultEvenWhenVersionIdIsUnavailable()
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: false, defaultVersionId: null, mappedDefault: false);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("logical:Inactive", 1));
    }

    [Test]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, true)]
    [Arguments(false, false, true)]
    public async Task VersionCollectionConditionalAttributesRequireOneMappedDefault(
        bool firstDefault, bool secondDefault, bool inconsistent)
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId: null, mappedDefault: firstDefault);
        AddConditionalVersion(session, secondDefault);

        if (inconsistent)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadVersionCollectionAsync(
                    GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var versions = await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType);
            var byId = versions.EnumerateArray().ToDictionary(
                item => item.GetProperty("versionid").GetString()!, StringComparer.Ordinal);
            await Assert.That(byId["v2"].GetProperty("isdefault").GetBoolean()).IsEqualTo(firstDefault);
            await Assert.That(byId["v1"].GetProperty("isdefault").GetBoolean()).IsEqualTo(secondDefault);
        }
    }

    [Test]
    public async Task VersionCollectionConditionalAttributesRejectChangedEarlierMappedDefault()
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId: null, mappedDefault: true);
        AddConditionalVersion(session, mappedDefault: false);
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("other:Inactive", 1))
            {
                session.JsonValues["selected:IsDefault"] = Value("false", BuiltInType.Boolean);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).Contains(new NodeId("other:Inactive", 1));
    }

    [Test]
    public async Task VersionCollectionConditionalAttributesRejectMissingLogicalDefault()
    {
        var (session, reader) = await ConditionalDefaultReader(exactVersion: true, "v3");
        AddConditionalVersion(session, mappedDefault: null);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task VersionCollectionSelectsConditionalBranchesFromPartialMappedDefaults(bool firstDefault)
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId: null, mappedDefault: firstDefault);
        AddConditionalVersion(session, mappedDefault: null);

        var versions = await reader.ReadVersionCollectionAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType);

        var byId = versions.EnumerateArray().ToDictionary(
            item => item.GetProperty("versionid").GetString()!, StringComparer.Ordinal);
        await Assert.That(byId["v2"].GetProperty("isdefault").GetBoolean()).IsEqualTo(firstDefault);
        await Assert.That(byId["v1"].GetProperty("isdefault").GetBoolean()).IsEqualTo(!firstDefault);
        await Assert.That(byId["v2"].GetProperty(firstDefault ? "active" : "inactive").GetString())
            .IsEqualTo("selected");
        await Assert.That(byId["v1"].GetProperty(firstDefault ? "inactive" : "active").GetString())
            .IsEqualTo("selected");
        await Assert.That(session.JsonValueReads)
            .DoesNotContain(new NodeId(firstDefault ? "selected:Inactive" : "selected:Active", 1));
        await Assert.That(session.JsonValueReads)
            .DoesNotContain(new NodeId(firstDefault ? "other:Active" : "other:Inactive", 1));
    }

    [Test]
    public async Task VersionCollectionSelectsConditionalBranchForSoleUnmappedVersion()
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId: null, mappedDefault: null);

        var versions = await reader.ReadVersionCollectionAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType);

        var version = versions[0];
        await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(version.GetProperty("active").GetString()).IsEqualTo("selected");
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Inactive", 1));
    }

    [Test]
    public async Task VersionCollectionRejectsUnknownConditionalDefaultBeforeReadingBranches()
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId: null, mappedDefault: null);
        AddConditionalVersion(session, mappedDefault: null);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Active", 1));
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("other:Inactive", 1));
    }

    [Test]
    public async Task VersionCollectionRejectsConditionalDefaultChangedAfterPreflight()
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId: null, mappedDefault: true);
        AddConditionalVersion(session, mappedDefault: null);
        var defaultReads = 0;
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("selected:IsDefault", 1) && ++defaultReads == 2)
            {
                session.JsonValues["selected:IsDefault"] = Value("false", BuiltInType.Boolean);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Active", 1));
    }

    [Test]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, true)]
    [Arguments(false, false, true)]
    public async Task VersionCollectionRequiresOneMappedDefaultWithoutConditionalModel(
        bool firstDefault, bool secondDefault, bool inconsistent)
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        AddSecondVersion(session);
        AddMappedDefault(session, DefaultVersionNode, "version", firstDefault);
        AddMappedDefault(session, new NodeId("version-v2", 1), "version-v2", secondDefault);
        var reader = await ModelReader(session);

        if (inconsistent)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadVersionCollectionAsync(
                    GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var versions = await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType);
            var byId = versions.EnumerateArray().ToDictionary(
                item => item.GetProperty("versionid").GetString()!, StringComparer.Ordinal);
            await Assert.That(byId["v1"].GetProperty("isdefault").GetBoolean()).IsEqualTo(firstDefault);
            await Assert.That(byId["v2"].GetProperty("isdefault").GetBoolean()).IsEqualTo(secondDefault);
        }
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task VersionCollectionCompletesPartiallyMappedDefaultState(
        bool hasLogicalDefault, bool firstDefault)
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        if (!hasLogicalDefault)
        {
            RemoveReference(session, LogicalResourceNode, "VersionId");
        }
        AddSecondVersion(session);
        AddMappedDefault(session, DefaultVersionNode, "version", firstDefault);
        var reader = await ModelReader(session);

        var versions = await reader.ReadVersionCollectionAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType);
        var byId = versions.EnumerateArray().ToDictionary(
            item => item.GetProperty("versionid").GetString()!, StringComparer.Ordinal);
        await Assert.That(byId["v1"].GetProperty("isdefault").GetBoolean()).IsEqualTo(firstDefault);
        await Assert.That(byId["v2"].GetProperty("isdefault").GetBoolean()).IsEqualTo(!firstDefault);
    }

    [Test]
    public async Task VersionCollectionRejectsUndeterminedPartiallyMappedDefaultState()
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        AddSecondVersion(session);
        AddVersion(session, "v3");
        AddMappedDefault(session, DefaultVersionNode, "version", false);
        var reader = await ModelReader(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task VersionCollectionRejectsEarlierMappedDefaultChangesWithoutConditionalModel(
        bool hasLogicalDefault)
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        if (!hasLogicalDefault)
        {
            RemoveReference(session, LogicalResourceNode, "VersionId");
        }
        AddSecondVersion(session);
        AddMappedDefault(session, DefaultVersionNode, "version", true);
        AddMappedDefault(session, new NodeId("version-v2", 1), "version-v2", false);
        var reader = await ModelReader(session);
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("version-v2:Xid", 1))
            {
                session.JsonValues["version:IsDefault"] = Value("false", BuiltInType.Boolean);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).Contains(new NodeId("version-v2:Xid", 1));
    }

    [Test]
    public async Task VersionCollectionRejectsChangedLogicalDefaultWithoutConditionalModel()
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        AddSecondVersion(session);
        AddMappedDefault(session, DefaultVersionNode, "version", true);
        var reader = await ModelReader(session);
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("version-v2:Xid", 1))
            {
                session.JsonValues["logical:VersionId"] = Value("\"v2\"", BuiltInType.String);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).Contains(new NodeId("version-v2:Xid", 1));
    }

    [Test]
    public async Task VersionCollectionRejectsReplacedMappedDefault()
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        AddSecondVersion(session);
        AddMappedDefault(session, DefaultVersionNode, "version", true);
        AddMappedDefault(session, new NodeId("version-v2", 1), "version-v2", false);
        var reader = await ModelReader(session);
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("version-v2:Xid", 1))
            {
                var references = session.BrowsePages[DefaultVersionNode].Peek().References;
                session.BrowsePages[DefaultVersionNode] = new([new([
                    .. references.Where(reference => reference.BrowseName.Name != "IsDefault"),
                    VariableRef("IsDefault", "replacement")
                ])]);
                session.JsonValues["replacement:IsDefault"] = Value("true", BuiltInType.Boolean);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).Contains(new NodeId("version-v2:Xid", 1));
    }

    [Test]
    public async Task VersionCollectionRejectsMappedDefaultIntroducedAfterMemberRead()
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        AddSecondVersion(session);
        AddMappedDefault(session, new NodeId("version-v2", 1), "version-v2", true);
        var reader = await ModelReader(session);
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("version-v2:Xid", 1))
            {
                AddMappedDefault(session, DefaultVersionNode, "version", true);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).Contains(new NodeId("version-v2:Xid", 1));
    }

    [Test]
    public async Task VersionCollectionConditionalAttributesRejectDefaultChangesBetweenVersions()
    {
        var (session, reader) = await ConditionalDefaultReader(exactVersion: true, "v2");
        var versionOne = new NodeId("other-version", 1);
        session.BrowsePages[VersionsNode] = new([new([
            TypedObjectRef("v2", VersionTwoNode, ResourceType),
            TypedObjectRef("v1", versionOne, ResourceType)
        ])]);
        session.BrowsePages[versionOne] = new([new([
            VariableRef("ResourceId", "other"), VariableRef("VersionId", "other"),
            VariableRef("Active", "other"), VariableRef("Inactive", "other")
        ])]);
        session.JsonValues["other:ResourceId"] = Value("\"schema-a\"", BuiltInType.String);
        session.JsonValues["other:VersionId"] = Value("\"v1\"", BuiltInType.String);
        session.JsonValues["other:Active"] = Value("\"selected\"", BuiltInType.String);
        session.JsonValues["other:Inactive"] = Value("\"selected\"", BuiltInType.String);
        var readFirstBranch = false;
        var recheckedFirst = false;
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("selected:Active", 1))
            {
                readFirstBranch = true;
            }
            else if (node == new NodeId("logical:VersionId", 1) && readFirstBranch)
            {
                if (recheckedFirst)
                {
                    session.JsonValues["logical:VersionId"] = Value("\"v1\"", BuiltInType.String);
                }
                recheckedFirst = true;
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.JsonValueReads).Contains(new NodeId("selected:Active", 1));
        await Assert.That(session.JsonValueReads).Contains(new NodeId("other:Active", 1));
    }

    [Test]
    [Arguments("xid")]
    [Arguments("version")]
    public async Task VersionConditionalAttributesRequireValidLogicalDefaultIdentity(string invalid)
    {
        var (session, reader) = await ConditionalDefaultReader(exactVersion: true, "v2");
        switch (invalid)
        {
            case "xid":
                session.JsonValues["logical:Xid"] = Value("\"/other\"", BuiltInType.String);
                break;
            default:
                session.JsonValues["logical:VersionId"] = Value("42", BuiltInType.UInt32);
                break;
        }

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Active", 1));
    }

    [Test]
    public async Task VersionConditionalAttributesRejectInvalidMappedDefaultBeforeSelectingABranch()
    {
        var (session, reader) = await ConditionalDefaultReader(
            exactVersion: true, defaultVersionId: null, mappedDefault: true);
        session.JsonValues["selected:IsDefault"] = Value("\"true\"", BuiltInType.String);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Active", 1));
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("selected:Inactive", 1));
    }

    [Test]
    public async Task FederationVersionPreservesMappedDefaultWhenMetaHasNoDefaultIdentifier()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{
              "isdefault":{"ifvalues":{"true":{"siblingattributes":{"active":{"type":"string","required":true}}}}}
            }}}}}}
            """;
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        session.BrowsePages[DefaultVersionNode] = new([new([
            .. session.BrowsePages[DefaultVersionNode].Peek().References,
            VariableRef("IsDefault", "version"), VariableRef("Active", "version")
        ])]);
        session.JsonValues["version:IsDefault"] = Value("true", BuiltInType.Boolean);
        session.JsonValues["version:Active"] = Value("\"selected\"", BuiltInType.String);
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(entity.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(entity.GetProperty("active").GetString()).IsEqualTo("selected");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FederationVersionReadsMappedDefaultWithoutConditionalModel(bool mappedDefault)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        var references = session.BrowsePages[DefaultVersionNode].Peek().References;
        session.BrowsePages[DefaultVersionNode] = new([new([
            .. references, VariableRef("IsDefault", "version")
        ])]);
        session.JsonValues["version:IsDefault"] = Value(mappedDefault ? "true" : "false", BuiltInType.Boolean);
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("isdefault").GetBoolean())
            .IsEqualTo(mappedDefault);
    }

    [Test]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, true)]
    [Arguments(false, false, true)]
    public async Task FederationVersionCollectionRequiresOneMappedDefault(
        bool firstDefault, bool secondDefault, bool inconsistent)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        AddSecondVersion(session);
        foreach (var (node, prefix, value) in new[]
                 {
                     (DefaultVersionNode, "version", firstDefault),
                     (new NodeId("version-v2", 1), "version-v2", secondDefault)
                 })
        {
            AddMappedDefault(session, node, prefix, value);
        }
        var source = await OpenSource(session);
        var request = new FederationReadRequest(
            FederationOperation.Collection, "/teams/team-a/schemas/schema-a/versions");

        if (inconsistent)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadAsync(request));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var result = await source.ReadAsync(request);
            var versions = result.Metadata.GetProperty("entities");
            await Assert.That(versions.GetProperty("v1").GetProperty("isdefault").GetBoolean())
                .IsEqualTo(firstDefault);
            await Assert.That(versions.GetProperty("v2").GetProperty("isdefault").GetBoolean())
                .IsEqualTo(secondDefault);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FederationVersionCollectionCompletesPartiallyMappedDefaultState(bool firstDefault)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        AddSecondVersion(session);
        AddMappedDefault(session, DefaultVersionNode, "version", firstDefault);
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Collection,
            "/teams/team-a/schemas/schema-a/versions"));

        var versions = result.Metadata.GetProperty("entities");
        await Assert.That(versions.GetProperty("v1").GetProperty("isdefault").GetBoolean())
            .IsEqualTo(firstDefault);
        await Assert.That(versions.GetProperty("v2").GetProperty("isdefault").GetBoolean())
            .IsEqualTo(!firstDefault);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FederationVersionCollectionSelectsConditionalBranchesFromPartialMappedDefaults(
        bool firstDefault)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{
              "isdefault":{"ifvalues":{
                "true":{"siblingattributes":{"active":{"type":"string","required":true}}},
                "false":{"siblingattributes":{"inactive":{"type":"string","required":true}}}
              }}
            }}}}}}
            """;
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        AddSecondVersion(session);
        AddMappedDefault(session, DefaultVersionNode, "version", firstDefault);
        foreach (var (node, prefix) in new[]
                 {
                     (DefaultVersionNode, "version"),
                     (new NodeId("version-v2", 1), "version-v2")
                 })
        {
            var references = session.BrowsePages[node].Peek().References;
            session.BrowsePages[node] = new([new([
                .. references, VariableRef("Active", prefix), VariableRef("Inactive", prefix)
            ])]);
            session.JsonValues[prefix + ":Active"] = Value("\"selected\"", BuiltInType.String);
            session.JsonValues[prefix + ":Inactive"] = Value("\"selected\"", BuiltInType.String);
        }
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Collection,
            "/teams/team-a/schemas/schema-a/versions"));

        var versions = result.Metadata.GetProperty("entities");
        await Assert.That(versions.GetProperty("v1").GetProperty("isdefault").GetBoolean()).IsEqualTo(firstDefault);
        await Assert.That(versions.GetProperty("v2").GetProperty("isdefault").GetBoolean()).IsEqualTo(!firstDefault);
        await Assert.That(versions.GetProperty("v1").GetProperty(firstDefault ? "active" : "inactive").GetString())
            .IsEqualTo("selected");
        await Assert.That(versions.GetProperty("v2").GetProperty(firstDefault ? "inactive" : "active").GetString())
            .IsEqualTo("selected");
    }

    [Test]
    public async Task FederationVersionCollectionRejectsDefaultChangeDuringDocumentViewConstruction()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        AddSecondVersion(session);
        AddMappedDefault(session, DefaultVersionNode, "version", true);
        var source = await OpenSource(session);
        var versionReads = 0;
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("version-v2:Xid", 1) && ++versionReads == 2)
            {
                session.JsonValues["version:IsDefault"] = Value("false", BuiltInType.Boolean);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Collection,
                "/teams/team-a/schemas/schema-a/versions")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(versionReads).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task FederationVersionRejectsUnknownDefaultInsteadOfAssumingFalse()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        RemoveReference(session, LogicalResourceNode, "VersionId");
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/schema-a/versions/v1")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    private static async ValueTask<(FakeSession Session, OpcUaRegistryReader Reader)> ConditionalDefaultReader(
        bool exactVersion, string? defaultVersionId, bool? mappedDefault = null)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{
              "isdefault":{"ifvalues":{
                "true":{"siblingattributes":{"active":{"type":"string","required":true}}},
                "false":{"siblingattributes":{"inactive":{"type":"string","required":true}}}
              }}
            }}}}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["logical:Active"] = Value("\"selected\"", BuiltInType.String),
                ["logical:Inactive"] = Value("\"selected\"", BuiltInType.String),
                ["selected:Active"] = Value("\"selected\"", BuiltInType.String),
                ["selected:Inactive"] = Value("\"selected\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var logical = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "logical"), VariableRef("Xid", "logical"),
            TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
        };
        if (defaultVersionId is not null)
        {
            logical.Add(VariableRef("VersionId", "logical"));
            session.JsonValues["logical:VersionId"] = Value(
                $"\"{defaultVersionId}\"", BuiltInType.String);
        }
        var selected = exactVersion
            ? new List<OpcUaReference>
            {
                VariableRef("ResourceId", "selected"), VariableRef("VersionId", "selected"),
                VariableRef("Active", "selected"), VariableRef("Inactive", "selected")
            }
            : logical;
        if (!exactVersion)
        {
            selected.Add(VariableRef("Active", "logical"));
            selected.Add(VariableRef("Inactive", "logical"));
        }
        if (mappedDefault is { } mapped)
        {
            var prefix = exactVersion ? "selected" : "logical";
            selected.Add(VariableRef("IsDefault", prefix));
            session.JsonValues[prefix + ":IsDefault"] = Value(mapped ? "true" : "false", BuiltInType.Boolean);
        }
        session.BrowsePages[LogicalResourceNode] = new([new(logical)]);
        if (exactVersion)
        {
            session.BrowsePages[VersionsNode] = new([new([TypedObjectRef("v2", VersionTwoNode, ResourceType)])]);
            session.BrowsePages[VersionTwoNode] = new([new(selected)]);
        }
        return (session, reader);
    }

    private static void AddConditionalVersion(FakeSession session, bool? mappedDefault)
    {
        var versionOne = new NodeId("other-version", 1);
        session.BrowsePages[VersionsNode] = new([new([
            TypedObjectRef("v2", VersionTwoNode, ResourceType),
            TypedObjectRef("v1", versionOne, ResourceType)
        ])]);
        var properties = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "other"), VariableRef("VersionId", "other"),
            VariableRef("Active", "other"), VariableRef("Inactive", "other")
        };
        if (mappedDefault is { } value)
        {
            properties.Add(VariableRef("IsDefault", "other"));
            session.JsonValues["other:IsDefault"] = Value(value ? "true" : "false", BuiltInType.Boolean);
        }
        session.BrowsePages[versionOne] = new([new(properties)]);
        session.JsonValues["other:ResourceId"] = Value("\"schema-a\"", BuiltInType.String);
        session.JsonValues["other:VersionId"] = Value("\"v1\"", BuiltInType.String);
        session.JsonValues["other:Active"] = Value("\"selected\"", BuiltInType.String);
        session.JsonValues["other:Inactive"] = Value("\"selected\"", BuiltInType.String);
    }

    private static void AddMappedDefault(FakeSession session, NodeId node, string prefix, bool value)
    {
        var references = session.BrowsePages[node].Peek().References;
        session.BrowsePages[node] = new([new([.. references, VariableRef("IsDefault", prefix)])]);
        session.JsonValues[prefix + ":IsDefault"] = Value(value ? "true" : "false", BuiltInType.Boolean);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ResourceConditionalAttributesExcludeInheritedFileProperties(
        bool exactVersion, bool hasDomainProperty)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{
                "size":{"type":"string","required":true}
              }}}}
            }}}}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["selected:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["selected:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["selected:Mode"] = Value("\"on\"", BuiltInType.String),
                ["file:Size"] = Value("\"not-domain-size\"", BuiltInType.String),
                ["domain:Size"] = Value("\"domain-size\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        if (exactVersion)
        {
            session.BrowsePages[LogicalResourceNode] = new([new([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])]);
            session.BrowsePages[VersionsNode] = new([new([
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ])]);
        }
        var properties = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "selected"), VariableRef("VersionId", "selected"),
            VariableRef("Mode", "selected"),
            new(new NodeId("file:Size", 1), new QualifiedName("Size", 0), NodeClass.Variable,
                VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        };
        if (hasDomainProperty)
        {
            properties.Add(VariableRef("Size", "domain"));
        }
        session.BrowsePages[exactVersion ? VersionTwoNode : LogicalResourceNode] = new([new(properties)]);

        async ValueTask<JsonElement> Read() => await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType,
            exactVersion ? "v2" : null, exactVersion ? ResourceVersionsType : null);
        if (hasDomainProperty)
        {
            var resource = await Read();
            await Assert.That(resource.GetProperty("size").GetString()).IsEqualTo("domain-size");
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await Read());
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("file:Size", 1));
    }

    [Test]
    public async Task ResourceMetaConditionalAttributesUseTheMetaDiscriminatorAndPrefix()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","metaattributes":{
              "defaultversionid":{"type":"string","ifvalues":{"v2":{"siblingattributes":{
                "checksum":{"type":"string","required":true}
              }}}}
            }}}}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["logical:MetaChecksum"] = Value("\"meta-checksum\"", BuiltInType.String),
                ["logical:Checksum"] = Value("\"version-checksum\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
            VariableRef("MetaChecksum", "logical"), VariableRef("Checksum", "logical")
        ])]);

        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        await Assert.That(meta.GetProperty("checksum").GetString()).IsEqualTo("meta-checksum");
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("logical:Checksum", 1));
    }

    [Test]
    public async Task GroupPropertiesRejectMissingRequiredActiveConditionalAttribute()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{
                "extra":{"type":"string","required":true}
              }}}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"on\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Mode", "group")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).Contains("does not conform to the xRegistry Model");
    }

    [Test]
    public async Task GroupPropertiesRejectConflictingActiveConditionalDefinitions()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}},
              "phase":{"type":"string","ifvalues":{"ready":{"siblingattributes":{"extra":"integer"}}}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"on\"", BuiltInType.String),
                ["group:Phase"] = Value("\"ready\"", BuiltInType.String),
                ["group:Extra"] = Value("\"ambiguous\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Mode", "group"),
            VariableRef("Phase", "group"), VariableRef("Extra", "group")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:Extra", 1));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupPropertiesRejectActiveConditionalAttributeCollisions(bool reverseBrowseOrder)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"on\"", BuiltInType.String),
                ["group:Extra"] = Value("\"first\"", BuiltInType.String),
                ["group:EXTRA"] = Value("\"second\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        var properties = new List<OpcUaReference>
        {
            VariableRef("GroupId", "group"), VariableRef("Mode", "group"),
            VariableRef("Extra", "group"), VariableRef("EXTRA", "group")
        };
        if (reverseBrowseOrder)
        {
            properties.Reverse();
        }
        session.BrowsePages[GroupNode] = new([new(properties)]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:Extra", 1));
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:EXTRA", 1));
    }

    [Test]
    public async Task GroupPropertiesDoNotCheckInactiveConditionalAttributes()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}}
            }}}}
            """;
        var restrictedType = new NodeId("RestrictedReferenceType", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"off\"", BuiltInType.String)
            },
            ReferenceTypeFailures =
            {
                [restrictedType] = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType browse denied.")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Mode", "group"),
            new(new NodeId("restricted:Extra", 1), new QualifiedName("Extra", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, restrictedType)
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("mode").GetString()).IsEqualTo("off");
        await Assert.That(group.TryGetProperty("extra", out _)).IsFalse();
        await Assert.That(session.ReferenceTypeChecks).DoesNotContain(restrictedType);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("restricted:Extra", 1));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupConditionalAttributesIgnoreSameNamedDataVariables(bool dataFirst)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"on\"", BuiltInType.String),
                ["group:Extra"] = Value("\"property\"", BuiltInType.String),
                ["data:Extra"] = Value("\"data-variable\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        var properties = new List<OpcUaReference>
        {
            VariableRef("GroupId", "group"), VariableRef("Mode", "group"),
            VariableRef("Extra", "group"), DataVariableRef("Extra", "data")
        };
        if (dataFirst)
        {
            properties.Reverse();
        }
        session.BrowsePages[GroupNode] = new([new(properties)]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("extra").GetString()).IsEqualTo("property");
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("data:Extra", 1));
    }

    [Test]
    public async Task GroupConditionalAttributesReuseReferenceTypeClassification()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{
                "extra":"string","other":"string"
              }}}}
            }}}}
            """;
        var propertySubtype = new NodeId("PropertySubtype", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"on\"", BuiltInType.String),
                ["group:Extra"] = Value("\"first\"", BuiltInType.String),
                ["group:Other"] = Value("\"second\"", BuiltInType.String)
            },
            Subtypes = { (propertySubtype, ReferenceTypeIds.HasProperty) }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Mode", "group"),
            new(new NodeId("group:Extra", 1), new QualifiedName("Extra", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, propertySubtype),
            new(new NodeId("group:Other", 1), new QualifiedName("Other", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, propertySubtype)
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("extra").GetString()).IsEqualTo("first");
        await Assert.That(group.GetProperty("other").GetString()).IsEqualTo("second");
        await Assert.That(session.ReferenceTypeChecks.Count(type => type == propertySubtype)).IsEqualTo(1);
    }

    [Test]
    public async Task GroupConditionalAttributesAllowTwoReferencesToTheSameProperty()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}}
            }}}}
            """;
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"on\"", BuiltInType.String),
                ["group:Extra"] = Value("\"same-node\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Mode", "group"), VariableRef("Extra", "group"),
            new(new NodeId("group:Extra", 1), new QualifiedName("EXTRA", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        await Assert.That(group.GetProperty("extra").GetString()).IsEqualTo("same-node");
        await Assert.That(session.JsonValueReads.Count(node => node == new NodeId("group:Extra", 1))).IsEqualTo(1);
    }

    [Test]
    public async Task GroupConditionalAttributesStopReadingAfterCancellation()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}}
            }}}}
            """;
        using var cancellation = new CancellationTokenSource();
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"on\"", BuiltInType.String),
                ["group:Extra"] = Value("\"must-not-be-read\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Mode", "group"), VariableRef("Extra", "group")
        ])]);
        session.BeforeJsonRead = node =>
        {
            if (node == new NodeId("group:Mode", 1))
            {
                cancellation.Cancel();
            }
        };

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType, cancellation.Token));

        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:Extra", 1));
    }

    [Test]
    public async Task GroupConditionalAttributesEnforceJsonDepthLimits()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "mode":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"any"}}}}
            }}}}
            """;
        var nested = "{\"Items\":" + new string('[', 65) + "0" + new string(']', 65) + "}";
        using var parsed = JsonDocument.Parse(nested, new JsonDocumentOptions { MaxDepth = 256 });
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Mode"] = Value("\"on\"", BuiltInType.String),
                ["group:Extra"] = new(parsed.RootElement.Clone(), BuiltInType.ExtensionObject, "DeepDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Mode", "group"), VariableRef("Extra", "group")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(error.Diagnostic).Contains("depth_limit");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupPropertiesNormalizeConditionalStructuredFields(bool useDefault)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
              "policy":{"type":"object","attributes":{
                "mode":{"type":"string","required":true,"default":"on","ifvalues":{"on":{"siblingattributes":{
                  "limits":{"type":"object","attributes":{"size":"integer"}},
                  "payload":{"type":"map","item":{"type":"any"}},
                  "opaque":"any"
                }}}}
              }}
            }}}}
            """;
        var value = useDefault
            ? """{"Limits":{"Size":3},"Payload":{"m.ixed":{"CamelKey":4}},"Opaque":{"CamelKey":5}}"""
            : """{"Mode":"ON","Limits":{"Size":3},"Payload":{"m.ixed":{"CamelKey":4}},"Opaque":{"CamelKey":5}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["group:GroupId"] = Value("\"team-a\"", BuiltInType.String),
                ["group:Policy"] = Value(value, BuiltInType.ExtensionObject, "PolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        session.BrowsePages[GroupNode] = new([new([
            VariableRef("GroupId", "group"), VariableRef("Policy", "group")
        ])]);

        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);

        var policy = group.GetProperty("policy");
        await Assert.That(policy.GetProperty("mode").GetString()).IsEqualTo(useDefault ? "on" : "ON");
        await Assert.That(policy.GetProperty("limits").GetProperty("size").GetInt32()).IsEqualTo(3);
        await Assert.That(policy.GetProperty("payload").GetProperty("m.ixed").GetProperty("CamelKey").GetInt32())
            .IsEqualTo(4);
        await Assert.That(policy.GetProperty("opaque").GetProperty("CamelKey").GetInt32()).IsEqualTo(5);
    }

    [Test]
    public async Task ResourcePropertiesIncludeModelledTypedExtensionAttributes()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{"origin":"string","policy":{"type":"object","attributes":{"enabled":"boolean"}}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["logical:Epoch"] = Value("4", BuiltInType.UInt32),
                ["logical:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["logical:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["logical:Name"] = Value("\"Schema A\"", BuiltInType.String),
                ["logical:Origin"] = Value("\"catalog\"", BuiltInType.String),
                ["logical:Policy"] = Value("""{"Enabled":true}""",
                    BuiltInType.ExtensionObject, "SchemaPolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("Xid", "logical"),
            VariableRef("Epoch", "logical"), VariableRef("CreatedAt", "logical"),
            VariableRef("ModifiedAt", "logical"), VariableRef("Name", "logical"),
            VariableRef("Origin", "logical"), VariableRef("Policy", "logical")
        ])]);

        var resource = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(resource.GetProperty("origin").GetString()).IsEqualTo("catalog");
        await Assert.That(resource.GetProperty("policy").GetProperty("enabled").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task ResourcePropertiesRejectMissingRequiredModelledExtensionAttributes()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{"origin":{"type":"string","required":true}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["logical:Epoch"] = Value("4", BuiltInType.UInt32),
                ["logical:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["logical:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["logical:Name"] = Value("\"Schema A\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("Xid", "logical"),
            VariableRef("Epoch", "logical"), VariableRef("CreatedAt", "logical"),
            VariableRef("ModifiedAt", "logical"), VariableRef("Name", "logical")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).Contains("does not conform to the xRegistry Model");
    }

    [Test]
    public async Task ResourcePropertiesApplyDefaultModelledExtensionAttributes()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{"origin":{"type":"string","required":true,"default":"catalog"}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["logical:Epoch"] = Value("4", BuiltInType.UInt32),
                ["logical:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["logical:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime),
                ["logical:Name"] = Value("\"Schema A\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("Xid", "logical"),
            VariableRef("Epoch", "logical"), VariableRef("CreatedAt", "logical"),
            VariableRef("ModifiedAt", "logical"), VariableRef("Name", "logical")
        ])]);

        var resource = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(resource.GetProperty("origin").GetString()).IsEqualTo("catalog");
    }

    [Test]
    public async Task ResourceMetaPropertiesPreserveModelledExtensionObjects()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","metaattributes":{"policy":{"type":"object","attributes":{"enabled":"boolean","mode":{"type":"string","enum":["strict","relaxed"]}}}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["meta:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["meta:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["meta:MetaPolicy"] = Value(
                    """{"Enabled":true,"Mode":"strict"}""",
                    BuiltInType.ExtensionObject, "VendorPolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "meta"), VariableRef("Xid", "meta"), VariableRef("MetaPolicy", "meta")
        ])]);

        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        var policy = meta.GetProperty("policy");
        await Assert.That(policy.GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(policy.GetProperty("mode").GetString()).IsEqualTo("strict");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceAndMetaPropertiesKeepSameNamedExtensionsSeparate(bool includeMetaProperty)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{"policy":"string"},"metaattributes":{"policy":"string"}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:Policy"] = Value("\"version-policy\"", BuiltInType.String),
                ["logical:MetaPolicy"] = Value("\"meta-policy\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        var properties = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "logical"), VariableRef("Policy", "logical")
        };
        if (includeMetaProperty)
        {
            properties.Add(VariableRef("MetaPolicy", "logical"));
        }
        session.BrowsePages[LogicalResourceNode] = new([new(properties)]);

        var resource = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);
        var readsBeforeMeta = session.JsonValueReads.Count;
        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(resource.GetProperty("policy").GetString()).IsEqualTo("version-policy");
        if (includeMetaProperty)
        {
            await Assert.That(meta.GetProperty("policy").GetString()).IsEqualTo("meta-policy");
        }
        else
        {
            await Assert.That(meta.TryGetProperty("policy", out _)).IsFalse();
        }
        await Assert.That(session.JsonValueReads.Skip(readsBeforeMeta)
            .Contains(new NodeId("logical:Policy", 1))).IsFalse();
    }

    [Test]
    public async Task ResourceMetaRequiredExtensionCannotBeSatisfiedByVersionProperty()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","metaattributes":{"policy":{"type":"string","required":true}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:Policy"] = Value("\"version-policy\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("Policy", "logical")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.JsonValueReads.Contains(new NodeId("logical:Policy", 1))).IsFalse();
    }

    [Test]
    public async Task LogicalResourceDoesNotMapMetaPropertyAsVersionExtension()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{"metapolicy":"string"},"metaattributes":{"policy":"string"}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:MetaPolicy"] = Value("\"meta-policy\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("MetaPolicy", "logical")
        ])]);

        var resource = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);
        var readsBeforeMeta = session.JsonValueReads.Count;
        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(resource.TryGetProperty("metapolicy", out _)).IsFalse();
        await Assert.That(session.JsonValueReads.Take(readsBeforeMeta)
            .Contains(new NodeId("logical:MetaPolicy", 1))).IsFalse();
        await Assert.That(meta.GetProperty("policy").GetString()).IsEqualTo("meta-policy");
    }

    [Test]
    public async Task ExactVersionCanMapExtensionWhoseNameStartsWithMeta()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{"metapolicy":"string"}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["v2:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["v2:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["v2:MetaPolicy"] = Value("\"version-policy\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
        ])]);
        session.BrowsePages[VersionsNode] = new([new([
            TypedObjectRef("v2", VersionTwoNode, ResourceType)
        ])]);
        session.BrowsePages[VersionTwoNode] = new([new([
            VariableRef("ResourceId", "v2"), VariableRef("VersionId", "v2"),
            VariableRef("MetaPolicy", "v2")
        ])]);

        var version = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType);

        await Assert.That(version.GetProperty("metapolicy").GetString()).IsEqualTo("version-policy");
    }

    [Test]
    [Arguments("MetaMetaPolicy", true)]
    [Arguments("metaPolicy", false)]
    [Arguments("METAPolicy", false)]
    public async Task ResourceMetaRequiresTheExactCaseSensitivePrefix(string browseName, bool mapped)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","metaattributes":{"metapolicy":"string"}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                [$"logical:{browseName}"] = Value("\"value\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef(browseName, "logical")
        ])]);

        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        await Assert.That(meta.TryGetProperty("metapolicy", out var value)).IsEqualTo(mapped);
        if (mapped)
        {
            await Assert.That(value.GetString()).IsEqualTo("value");
        }
        await Assert.That(session.JsonValueReads.Contains(new NodeId($"logical:{browseName}", 1)))
            .IsEqualTo(mapped);
    }

    [Test]
    public async Task ResourceMetaRejectsCollidingPrefixedProperties()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","metaattributes":{"policy":"string"}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:MetaPolicy"] = Value("\"first\"", BuiltInType.String),
                ["logical:MetaPOLICY"] = Value("\"second\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"),
            VariableRef("MetaPolicy", "logical"), VariableRef("MetaPOLICY", "logical")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    public async Task ResourceMetaStructuredFieldsKeepTheirMetaPrefix()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","metaattributes":{"policy":{"type":"object","attributes":{"metaflag":"boolean"}}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:MetaPolicy"] = Value(
                    """{"MetaFlag":true}""", BuiltInType.ExtensionObject, "VendorPolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("MetaPolicy", "logical")
        ])]);

        var meta = await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        var policy = meta.GetProperty("policy");
        await Assert.That(policy.GetProperty("metaflag").GetBoolean()).IsTrue();
        await Assert.That(policy.TryGetProperty("flag", out _)).IsFalse();
    }

    [Test]
    public async Task ResourceMetaPropertiesRejectModelledExtensionObjectsThatViolateTheirModel()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","metaattributes":{"policy":{"type":"object","attributes":{"enabled":"boolean","mode":{"type":"string","enum":["strict","relaxed"]}}}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["meta:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["meta:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["meta:MetaPolicy"] = Value(
                    """{"Enabled":true,"Mode":"unsupported"}""",
                    BuiltInType.ExtensionObject, "VendorPolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "meta"), VariableRef("Xid", "meta"), VariableRef("MetaPolicy", "meta")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).Contains("does not conform to the xRegistry Model");
    }

    [Test]
    public async Task ResourceMetaPropertiesRejectCaseCollidingExtensionObjectFields()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","metaattributes":{"policy":{"type":"object","attributes":{"enabled":"boolean"}}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["meta:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["meta:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["meta:MetaPolicy"] = Value(
                    """{"Enabled":true,"enabled":false}""",
                    BuiltInType.ExtensionObject, "VendorPolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "meta"), VariableRef("Xid", "meta"), VariableRef("MetaPolicy", "meta")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).Contains("duplicate model field 'enabled'");
    }

    [Test]
    public async Task ResourceMetaRejectsEpochWithWrongBuiltInType()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["meta:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["meta:MetaEpoch"] = Value("17", BuiltInType.Int32)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
        session.Pages.Enqueue(new([VariableRef("ResourceId", "meta"), VariableRef("MetaEpoch", "meta")]));

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceMetaPropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ResourceMetaAttributesReadMetaLabelsNotDelegatedVersionLabels()
    {
        var metaLabelsNode = new NodeId("meta-labels", 1);
        var session = new FakeSession { StringValues = { ["meta-label:region"] = "metadata-only" } };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
        session.Pages.Enqueue(new([
            new OpcUaReference(metaLabelsNode, new QualifiedName("MetaLabels", 1),
                NodeClass.Object, AttributesType)
        ]));
        session.Pages.Enqueue(new([VariableRef("region", "meta-label")]));

        var labels = await reader.ReadResourceMetaAttributesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, AttributesType);

        await Assert.That(labels.GetProperty("region").GetString()).IsEqualTo("metadata-only");
        await Assert.That(NodeIdTrace(session.BrowsedNodes)).IsEqualTo(
            "Model|Model|group-team-a|logical-schema-a|meta-labels");
    }

    [Test]
    [Arguments("urn:source:One", "urn:source:One", null)]
    [Arguments("urn:source:One", "urn:source:one", FederationErrorCode.IntegrityError)]
    [Arguments(null, "urn:source:One", FederationErrorCode.IntegrityError)]
    [Arguments("relative", "urn:source:One", FederationErrorCode.InvalidPackage)]
    public async Task FederationIdentityComesFromTheSelectedRoot(string? actual, string expected,
        FederationErrorCode? failure)
    {
        var session = SourceSession("""
            {"attributes":{"registryuri":{"type":"uriabsolute"}},"groups":{}}
            """);
        if (actual is not null)
        {
            var pages = session.BrowsePages[File].ToArray();
            pages[1] = new([.. pages[1].References, VariableRef("RegistryUri")]);
            session.BrowsePages[File] = new(pages);
            session.JsonValues["RegistryUri"] = StringValue(actual);
        }
        async Task<FederationReadResult> Read()
        {
            var source = await OpenSource(session);
            return await source.ReadAsync(new(FederationOperation.Model, "/", expectedRegistryUri: expected));
        }

        if (failure is { } code)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await Read());
            await Assert.That(error!.Code).IsEqualTo(code);
        }
        else
        {
            var result = await Read();
            await Assert.That(result.Context.RegistryUri).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task FederationSourceCompilesModelAndReturnsCapturedModelAndCapabilities()
    {
        var session = SourceSession();
        var source = await OpenSource(session);

        var model = await source.ReadAsync(new(FederationOperation.Model, "/"));
        var capabilities = await source.ReadAsync(new(FederationOperation.Capabilities, "/"));

        await Assert.That(source.SpecVersion).IsEqualTo("1.0-rc4");
        await Assert.That(source.Model.Groups.ContainsKey("teams")).IsTrue();
        await Assert.That(model.Metadata.GetProperty("model").GetProperty("groups")
            .GetProperty("teams").GetProperty("resources").GetProperty("schemas")
            .GetProperty("singular").GetString()).IsEqualTo("schema");
        await Assert.That(capabilities.Metadata.GetProperty("flags")[0].GetString()).IsEqualTo("filter");
        await Assert.That(model.Context).IsEqualTo(source.Context);
        await Assert.That(capabilities.Context).IsEqualTo(source.Context);
    }

    [Test]
    [Arguments("declared")]
    [Arguments("undeclared")]
    [Arguments("nonhierarchical")]
    [Arguments("shortcut")]
    public async Task CollectionOwnershipRequiresTheDeclaredHierarchyBeforeReadingEntries(string scenario)
    {
        var session = new FakeSession();
        var relation = new NodeId("OwnsCollection", 1);
        if (scenario != "nonhierarchical") { session.Subtypes.Add((relation, ReferenceTypeIds.HierarchicalReferences)); }
        var reader = await ModelReader(session, collectionReference: (owner, collection) =>
            scenario != "undeclared" && owner == File && collection == "teams" ? relation : null);
        var shortcut = TypedObjectRef("shared", TeamsGroup, GroupType);
        var folder = TypedObjectRef("view", TeamsView, GroupCollectionType) with { ReferenceType = relation };
        session.BrowsePages[File] = new([new(scenario == "shortcut" ? [shortcut] : [shortcut, folder])]);
        session.BrowsePages[TeamsView] = new([new([VariableRef("CollectionName", "view"), shortcut])]);
        session.JsonValues["view:CollectionName"] = StringValue("teams");
        ConfigureNamedGroup(session, TeamsGroup, "teams");
        ValueTask<NodeId> Resolve() => reader.ResolveGroupNodeAsync(File, "teams", "shared", GroupType, GroupCollectionType);
        if (scenario == "declared")
        {
            await Assert.That(await Resolve()).IsEqualTo(TeamsGroup);
            await Assert.That(session.BrowsedNodes).Contains(TeamsView);
            await Assert.That(session.JsonValueReads).Contains(new NodeId("view:CollectionName", 1));
            return;
        }
        var failure = await Assert.ThrowsAsync<FederationException>(async () => await Resolve());
        await Assert.That(failure!.Code).IsEqualTo(scenario == "nonhierarchical"
            ? FederationErrorCode.InvalidPackage : FederationErrorCode.NotFound);
        await Assert.That(session.BrowsedNodes).DoesNotContain(TeamsGroup);
        await Assert.That(session.BrowsedNodes).DoesNotContain(TeamsView);
    }

    [Test]
    public async Task ResourceCollectionSelectionUsesTheModelKeyQualifiedEntryAndOrganizes()
    {
        var session = new FakeSession { NamespaceArray = ["http://opcfoundation.org/UA/", "urn:xregistry", "urn:domain"] };
        var reader = await ModelReader(session);
        var subtype = new NodeId("DomainResourceCollectionType", 2);
        session.Subtypes.Add((subtype, ResourceCollectionType));
        var otherFolder = new NodeId("other-folder", 1);
        var direct = new NodeId("direct-shortcut", 1);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", direct, ResourceType),
            TypedObjectRef("schemas", otherFolder, ResourceCollectionType),
            new(SchemaCollection, new QualifiedName("custom", 2), NodeClass.Object, subtype, ReferenceTypeIds.Organizes)
        ])]);
        session.BrowsePages[otherFolder] = new([new([VariableRef("CollectionName", "other")])]);
        session.JsonValues["other:CollectionName"] = Value("\"Schemas\"", BuiltInType.String);
        session.BrowsePages[SchemaCollection] = new([new([
            VariableRef("CollectionName", "folder"),
            new(new NodeId("wrong-namespace", 1), new QualifiedName("schema-a", 2), NodeClass.Object,
                ResourceType, ReferenceTypeIds.Organizes),
            new(new NodeId("wrong-reference", 1), new QualifiedName("schema-a", 1), NodeClass.Object,
                ResourceType, ReferenceTypeIds.HasComponent),
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.JsonValues["folder:CollectionName"] = Value("\"schemas\"", BuiltInType.String);
        session.BrowsePages[LogicalResourceNode] = new([new([VariableRef("Xid", "logical")])]);
        session.JsonValues["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String);

        var folder = await reader.ResolveResourceCollectionNodeAsync(GroupNode, "/teams/team-a", "schemas",
            ResourceCollectionType);
        await Assert.That(folder).IsEqualTo(SchemaCollection);
        var resource = await reader.ResolveResourceNodeAsync(folder, "/teams/team-a", "schemas", "schema-a", ResourceType);
        await Assert.That(resource).IsEqualTo(LogicalResourceNode);
        session.BrowsePages[GroupNode] = new([new([TypedObjectRef("schema-a", direct, ResourceType)])]);
        var missing = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ResolveResourceCollectionNodeAsync(GroupNode, "/teams/team-a", "schemas", ResourceCollectionType));
        await Assert.That(missing!.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    [Arguments("group")]
    [Arguments("resource")]
    [Arguments("versions")]
    [Arguments("version")]
    public async Task AbstractActualTypesCannotSupplyRegistryEntries(string role)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        var subtype = new NodeId("DomainType", 1);
        var parent = role switch
        {
            "group" => GroupType,
            "versions" => ResourceVersionsType,
            _ => ResourceType
        };
        session.Subtypes.Add((subtype, parent));
        session.AbstractType = subtype;
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, subtype)])]);
        session.BrowsePages[SchemaCollection] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, role == "resource" ? subtype : ResourceType)])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            TypedObjectRef("Versions", VersionsNode, role == "versions" ? subtype : ResourceVersionsType)])]);
        session.BrowsePages[VersionsNode] = new([new([TypedObjectRef("v2", VersionTwoNode, subtype)])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (role == "group")
            {
                await reader.ResolveGroupNodeAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);
            }
            else
            {
                await reader.ResolveResourceNodeAsync(SchemaCollection, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, "v2", ResourceVersionsType);
            }
        });
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.CheckedTypes.Last()).IsEqualTo(subtype);
        await Assert.That(session.BrowsedNodes).DoesNotContain(VersionTwoNode);
    }

    [Test]
    public async Task ExactVersionMustShareTheLogicalResourceConcreteType()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        var subtype = new NodeId("OtherResourceSubtype", 1);
        session.Subtypes.Add((subtype, ResourceType));
        session.BrowsePages[SchemaCollection] = new([ResourceReferencePage()]);
        session.BrowsePages[LogicalResourceNode] = new([new([TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)])]);
        session.BrowsePages[VersionsNode] = new([new([TypedObjectRef("v2", VersionTwoNode, subtype)])]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ResolveResourceNodeAsync(SchemaCollection, "/teams/team-a", "schemas", "schema-a",
                ResourceType, "v2", ResourceVersionsType));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.BrowsedNodes).DoesNotContain(VersionTwoNode);
    }

    [Test]
    public async Task NamedGroupCollectionsSelectByCollectionNameAndKeepEqualIdsDistinct()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, NamedCollectionsModel);
        ConfigureNamedCollections(session);

        var teams = await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType);
        var divisions = await reader.ReadGroupCollectionAsync(File, "divisions", GroupType, GroupCollectionType);
        var team = await reader.ReadGroupPropertiesAsync(File, "teams", "shared", GroupType, GroupCollectionType);
        var division = await reader.ReadGroupPropertiesAsync(
            File, "divisions", "shared", GroupType, GroupCollectionType);
        var teamNode = await reader.ResolveGroupNodeAsync(File, "teams", "shared", GroupType, GroupCollectionType);
        var divisionNode = await reader.ResolveGroupNodeAsync(
            File, "divisions", "shared", GroupType, GroupCollectionType);

        await Assert.That(teams.GetArrayLength()).IsEqualTo(1);
        await Assert.That(divisions.GetArrayLength()).IsEqualTo(1);
        await Assert.That(teams[0].GetProperty("xid").GetString()).IsEqualTo("/teams/shared");
        await Assert.That(divisions[0].GetProperty("xid").GetString()).IsEqualTo("/divisions/shared");
        await Assert.That(team.GetProperty("xid").GetString()).IsEqualTo("/teams/shared");
        await Assert.That(division.GetProperty("xid").GetString()).IsEqualTo("/divisions/shared");
        await Assert.That(teamNode).IsEqualTo(TeamsGroup);
        await Assert.That(divisionNode).IsEqualTo(DivisionsGroup);
        await Assert.That(session.BrowsedNodes.Contains(new NodeId("wrong-view", 1))).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(new NodeId("direct-decoy", 1))).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupCollectionNameCannotBeSuppliedByADataVariable(bool hasProperty)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, NamedCollectionsModel);
        ConfigureNamedCollections(session);
        var references = session.BrowsePages[TeamsView].Peek().References
            .Where(reference => hasProperty || reference.BrowseName.Name != "CollectionName").ToList();
        references.Insert(0, DataVariableRef("CollectionName", "data"));
        session.BrowsePages[TeamsView] = new([new(references)]);
        session.JsonValues["data:CollectionName"] = Value("\"teams\"", BuiltInType.String);

        if (hasProperty)
        {
            var groups = await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType);
            await Assert.That(groups.GetArrayLength()).IsEqualTo(1);
            await Assert.That(groups[0].GetProperty("teamid").GetString()).IsEqualTo("shared");
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(session.JsonValueReads.Contains(new NodeId("data:CollectionName", 1))).IsFalse();
    }

    [Test]
    public async Task NamedGroupCollectionsDoNotAssignMeaningToBrowseOrder()
    {
        async ValueTask<string[]> ReadIds(bool reverse)
        {
            var session = new FakeSession();
            var reader = await ModelReader(session, NamedCollectionsModel);
            ConfigureNamedCollections(session);
            var otherGroup = new NodeId("teams-other", 1);
            ConfigureNamedGroup(session, otherGroup, "teams", "other", "teams-other");
            var viewReferences = session.BrowsePages[TeamsView].Peek().References
                .Append(TypedObjectRef("other", otherGroup, GroupType)).ToArray();
            var rootReferences = session.BrowsePages[File].Peek().References.ToArray();
            if (reverse)
            {
                Array.Reverse(viewReferences);
                Array.Reverse(rootReferences);
            }
            session.BrowsePages[TeamsView] = new([new(viewReferences)]);
            session.BrowsePages[File] = new([new(rootReferences)]);

            var groups = await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType);
            return groups.EnumerateArray().Select(group => group.GetProperty("xid").GetString()!)
                .Order(StringComparer.Ordinal).ToArray();
        }

        var first = await ReadIds(false);
        var reversed = await ReadIds(true);

        await Assert.That(string.Join("|", first)).IsEqualTo("/teams/other|/teams/shared");
        await Assert.That(reversed).IsEquivalentTo(first, StringComparer.Ordinal);
    }

    [Test]
    [Arguments("view-missing")]
    [Arguments("view-wrong-type")]
    [Arguments("view-empty")]
    [Arguments("view-duplicate-property")]
    [Arguments("duplicate-view")]
    [Arguments("missing-view")]
    [Arguments("duplicate-group")]
    public async Task NamedGroupCollectionsRejectInvalidOrAmbiguousMetadata(string problem)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, NamedCollectionsModel);
        ConfigureNamedCollections(session);
        var expected = FederationErrorCode.InvalidPackage;
        switch (problem)
        {
            case "view-missing":
                RemoveReference(session, TeamsView, "CollectionName");
                break;
            case "view-wrong-type":
                session.JsonValues["view-teams:CollectionName"] = Value("42", BuiltInType.UInt32);
                break;
            case "view-empty":
                session.JsonValues["view-teams:CollectionName"] = Value("\"\"", BuiltInType.String);
                break;
            case "view-duplicate-property":
                var viewProperties = session.BrowsePages[TeamsView].Peek().References;
                session.BrowsePages[TeamsView] = new([
                    new([.. viewProperties, VariableRef("CollectionName", "duplicate-view")])
                ]);
                expected = FederationErrorCode.Ambiguous;
                break;
            case "duplicate-view":
                session.JsonValues["view-divisions:CollectionName"] = Value("\"teams\"", BuiltInType.String);
                expected = FederationErrorCode.Ambiguous;
                break;
            case "missing-view":
                session.JsonValues["view-teams:CollectionName"] = Value("\"other\"", BuiltInType.String);
                expected = FederationErrorCode.NotFound;
                break;
            case "duplicate-group":
                var existing = session.BrowsePages[TeamsView].Peek().References;
                session.BrowsePages[TeamsView] = new([
                    new([.. existing, TypedObjectRef("shared", new NodeId("duplicate-group", 1), GroupType)])
                ]);
                expected = FederationErrorCode.Ambiguous;
                break;
        }

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(expected);
    }

    [Test]
    [Arguments("pages", 2, false)]
    [Arguments("pages", 3, true)]
    [Arguments("references", 9, false)]
    [Arguments("references", 10, true)]
    public async Task NamedGroupCollectionDiscoverySharesBrowseBudgets(
        string budget, int limit, bool accepted)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, NamedCollectionsModel,
            maxReferences: budget == "references" ? limit : 100,
            maxBrowsePages: budget == "pages" ? limit : 100);
        ConfigureNamedCollections(session);

        if (accepted)
        {
            var groups = await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType);
            await Assert.That(groups.GetArrayLength()).IsEqualTo(1);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
    }

    [Test]
    public async Task NamedGroupCollectionDiscoveryReleasesContinuationWhenSharedPageBudgetExpires()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, NamedCollectionsModel, maxBrowsePages: 2);
        ConfigureNamedCollections(session);
        var references = session.BrowsePages[TeamsView].Peek().References;
        byte[] continuation = [1, 2, 3];
        session.BrowsePages[TeamsView] = new([new(references, continuation)]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(session.Released.Count).IsEqualTo(1);
        await Assert.That(session.Released[0]).IsEquivalentTo(continuation, EqualityComparer<byte>.Default);
    }

    [Test]
    public async Task NamedGroupCollectionDiscoveryReleasesContinuationWhenSharedReferenceBudgetExpires()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, NamedCollectionsModel, maxReferences: 4);
        ConfigureNamedCollections(session);
        var references = session.BrowsePages[TeamsView].Peek().References;
        byte[] continuation = [4, 5, 6];
        session.BrowsePages[TeamsView] = new([new(references, continuation)]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(session.Released.Count).IsEqualTo(1);
        await Assert.That(session.Released[0]).IsEquivalentTo(continuation, EqualityComparer<byte>.Default);
    }

    [Test]
    public async Task NamedGroupCollectionDiscoveryCompletesPagedViewsWithinSharedBudgets()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, NamedCollectionsModel, maxReferences: 10, maxBrowsePages: 4);
        ConfigureNamedCollections(session);
        var references = session.BrowsePages[TeamsView].Peek().References;
        session.BrowsePages[TeamsView] = new([new([references[1], references[2]], [7])]);
        session.Pages.Enqueue(new([references[0], references[3]]));

        var groups = await reader.ReadGroupCollectionAsync(File, "teams", GroupType, GroupCollectionType);

        await Assert.That(groups.GetArrayLength()).IsEqualTo(1);
        await Assert.That(groups[0].GetProperty("xid").GetString()).IsEqualTo("/teams/shared");
        await Assert.That(session.Released.Count).IsEqualTo(0);
    }

    [Test]
    public async Task NamedGroupCollectionReaderRejectsNullTypeBeforeBrowsing()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        var browsesBefore = session.BrowsedNodes.Count;

        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await reader.ReadGroupCollectionAsync(File, "teams", GroupType, NodeId.Null));

        await Assert.That(error!.ParamName).IsEqualTo("groupCollectionType");
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(browsesBefore);
    }

    [Test]
    public async Task CollectionIdentityDoesNotReadAnEntryLevelCollectionName()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        var groupProperties = GroupPropertiesPage().References;
        session.BrowsePages[GroupNode] = new([
            new([.. groupProperties, VariableRef("CollectionName", "group")])
        ]);
        session.JsonValues["group:CollectionName"] = Value("\"other\"", BuiltInType.String);
        var group = await reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);
        await Assert.That(group.GetProperty("xid").GetString()).IsEqualTo("/teams/team-a");
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:CollectionName", 1));
    }

    [Test]
    [Arguments("direct-group", false)]
    [Arguments("direct-group", true)]
    [Arguments("named-group", false)]
    [Arguments("named-group", true)]
    [Arguments("logical-resource", false)]
    [Arguments("logical-resource", true)]
    [Arguments("exact-version", false)]
    [Arguments("exact-version", true)]
    public async Task EntityNameMayBeAbsentButRejectsAnInvalidValue(string role, bool invalid)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, role == "named-group" ? NamedCollectionsModel : TestModel);
        NodeId entityNode;
        string valuePrefix;
        string expectedXid;
        Func<ValueTask<JsonElement>> read;
        if (role == "named-group")
        {
            ConfigureNamedCollections(session);
            entityNode = TeamsGroup;
            valuePrefix = "teams";
            expectedXid = "/teams/shared";
            read = () => reader.ReadGroupPropertiesAsync(File, "teams", "shared", GroupType, GroupCollectionType);
        }
        else
        {
            ConfigureResourceAddressSpace(session);
            if (role == "direct-group")
            {
                session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
                entityNode = GroupNode;
                valuePrefix = "group";
                expectedXid = "/teams/team-a";
                read = () => reader.ReadGroupPropertiesAsync(SingleGroupRoot, "teams", "team-a", GroupType, GroupCollectionType);
            }
            else
            {
                session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
                var exactVersion = role == "exact-version";
                entityNode = exactVersion ? DefaultVersionNode : LogicalResourceNode;
                valuePrefix = exactVersion ? "version" : "logical";
                expectedXid = "/teams/team-a/schemas/schema-a" + (exactVersion ? "/versions/v1" : "");
                read = () => reader.ReadResourcePropertiesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, exactVersion ? "v1" : null, exactVersion ? ResourceVersionsType : null);
            }
        }

        if (invalid)
        {
            session.JsonValues[valuePrefix + ":Name"] = Value("42", BuiltInType.UInt32);
            var error = await Assert.ThrowsAsync<FederationException>(async () => await read());
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        else
        {
            RemoveReference(session, entityNode, "Name");
            var entity = await read();
            await Assert.That(entity.TryGetProperty("name", out _)).IsFalse();
            await Assert.That(entity.GetProperty("xid").GetString()).IsEqualTo(expectedXid);
        }
    }

    [Test]
    public async Task FederationSourceReadsNamedCollectionsAndEqualGroupIds()
    {
        var session = SourceSession(NamedCollectionsModel);
        var types = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal)
            {
                ["teams"] = GroupType,
                ["divisions"] = GroupType
            },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>(),
            AttributesType, GroupCollectionType, ResourceCollectionType);
        var source = await OpenSource(session, types);
        ConfigureNamedCollections(session);

        var teams = await source.ReadAsync(new(FederationOperation.Collection, "/teams"));
        var divisions = await source.ReadAsync(new(FederationOperation.Collection, "/divisions"));
        var team = await source.ReadAsync(new(FederationOperation.Entity, "/teams/shared"));
        var division = await source.ReadAsync(new(FederationOperation.Entity, "/divisions/shared"));

        await Assert.That(teams.Metadata.GetProperty("entities").GetProperty("shared").GetProperty("xid").GetString())
            .IsEqualTo("/teams/shared");
        await Assert.That(divisions.Metadata.GetProperty("entities").GetProperty("shared")
            .GetProperty("xid").GetString()).IsEqualTo("/divisions/shared");
        await Assert.That(team.Metadata.GetProperty("entity").GetProperty("xid").GetString())
            .IsEqualTo("/teams/shared");
        await Assert.That(division.Metadata.GetProperty("entity").GetProperty("xid").GetString())
            .IsEqualTo("/divisions/shared");
    }

    [Test]
    public async Task FederationSourceResolvesResourcesThroughNamedGroupCollection()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        var types = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal) { ["teams"] = GroupType },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
            {
                [("teams", "schemas")] = new(ResourceType, ResourceVersionsType)
            },
            AttributesType, GroupCollectionType, ResourceCollectionType);
        var source = await OpenSource(session, types);
        ConfigureSingleNamedCollection(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References,
            VariableRef("CollectionName", "group")
        ])]);

        var result = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a"));

        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/schema-a");
        await Assert.That(session.BrowsedNodes.Contains(TeamsView)).IsTrue();
    }

    [Test]
    public async Task FederationSourceDoesNotInventOptionalEntityNames()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        var source = await OpenSource(session);
        var groupProperties = GroupPropertiesPage().References
            .Where(reference => reference.BrowseName.Name != "Name");
        session.BrowsePages[GroupNode] = new([new([
            .. groupProperties, .. ResourceReferencePage().References
        ])]);
        RemoveReference(session, LogicalResourceNode, "Name");
        RemoveReference(session, DefaultVersionNode, "Name");

        var group = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a"));
        var resource = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a"));

        await Assert.That(group.Metadata.GetProperty("entity").TryGetProperty("name", out _)).IsFalse();
        var entity = resource.Metadata.GetProperty("entity");
        await Assert.That(entity.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(entity.GetProperty("versions").GetProperty("v1").TryGetProperty("name", out _)).IsFalse();
    }

    [Test]
    public async Task FederationSourceAppliesWildcardDomainMapping()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{"*":"string"},
              "resources":{"schemas":{"singular":"schema"}}}}}
            """;
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.JsonValues["group:VendorCode"] = Value("\"west\"", BuiltInType.String);
        session.JsonValues["group:Unrelated"] = Value("\"not-mapped\"", BuiltInType.String);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References,
            VariableRef("VendorCode", "group"), VariableRef("Unrelated", "group")
        ])]);
        var source = await OpenSource(session, wildcardPropertyMapping: context =>
            context.Reference.BrowseName.Name == "VendorCode");

        var result = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a"));

        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(entity.GetProperty("vendorcode").GetString()).IsEqualTo("west");
        await Assert.That(entity.TryGetProperty("unrelated", out _)).IsFalse();
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:Unrelated", 1));
    }

    [Test]
    public async Task FederationSourceAppliesBindingNameDomainMapping()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{"externalreference":"string"},
              "resources":{"schemas":{"singular":"schema"}}}}}
            """;
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        var domain = new NodeId("domain:ExternalReference", 2);
        session.JsonValues["domain:ExternalReference"] = Value("\"domain-value\"", BuiltInType.String);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References,
            VariableRef("ExternalReference", "group"),
            new(domain, new QualifiedName("ExternalReference", 2),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ])]);
        var source = await OpenSource(session, bindingNameDomainMapping: context =>
            context.Reference.Target == domain);

        var result = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a"));

        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("externalreference").GetString())
            .IsEqualTo("domain-value");
        await Assert.That(session.JsonValueReads).Contains(domain);
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("group:ExternalReference", 1));
    }

    [Test]
    public async Task FederationSourceUsesModelSingularIdsForCollectionsAndEntities()
    {
        const string model =
            """{"groups":{"teams":{"singular":"squad","resources":{"schemas":{"singular":"artifact"}}}}}""";
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        var source = await OpenSource(session);

        var groups = await source.ReadAsync(new(FederationOperation.Collection, "/teams"));
        var group = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a"));
        var resources = await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas"));
        var resource = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a"));
        var meta = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a/meta"));
        var version = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        var groupMember = groups.Metadata.GetProperty("entities").GetProperty("team-a");
        var groupEntity = group.Metadata.GetProperty("entity");
        await Assert.That(groupMember.GetProperty("squadid").GetString()).IsEqualTo("team-a");
        await Assert.That(groupEntity.GetProperty("squadid").GetString()).IsEqualTo("team-a");
        await Assert.That(groupEntity.TryGetProperty("groupid", out _)).IsFalse();

        var resourceMember = resources.Metadata.GetProperty("entities").GetProperty("schema-a");
        var resourceEntity = resource.Metadata.GetProperty("entity");
        var metaEntity = meta.Metadata.GetProperty("entity");
        var versionEntity = version.Metadata.GetProperty("entity");
        foreach (var entity in new[] { resourceMember, resourceEntity, metaEntity, versionEntity,
                     resourceEntity.GetProperty("meta"), resourceEntity.GetProperty("versions").GetProperty("v1") })
        {
            await Assert.That(entity.GetProperty("artifactid").GetString()).IsEqualTo("schema-a");
            await Assert.That(entity.TryGetProperty("resourceid", out _)).IsFalse();
            await Assert.That(entity.TryGetProperty("schemaid", out _)).IsFalse();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationDocumentViewKeepsAliasesUnexpanded(bool targetExists)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, targetExists);
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-alias"));
        var entity = result.Metadata.GetProperty("entity");
        var meta = entity.GetProperty("meta");
        await Assert.That(entity.GetProperty("schemaid").GetString()).IsEqualTo("schema-alias");
        await Assert.That(entity.GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/schema-alias");
        await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo("/teams/team-a/schemas/schema-a");
        await Assert.That(meta.GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/schema-alias/meta");
        await Assert.That(entity.TryGetProperty("versionid", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(meta.TryGetProperty("defaultversionid", out _)).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(LogicalResourceNode)).IsFalse();
    }

    [Test]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/schema-alias/versions/v1")]
    [Arguments(FederationOperation.Collection, "/teams/team-a/schemas/schema-alias/versions")]
    public async Task FederationAliasVersionDocumentViewsRetainCannotDocXref(
        FederationOperation operation, string path)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, true);
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(operation, path)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(error.Diagnostic).IsEqualTo("cannot_doc_xref");
        await Assert.That(session.BrowsedNodes.Contains(LogicalResourceNode)).IsFalse();
    }

    [Test]
    public async Task FederationResourceDocumentViewOmitsDefaultVersionAttributes()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        SetResourceUrl(session, LogicalResourceNode, "logical", "https://documents.example/artifact.json");
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example/artifact.json");
        var source = await OpenSource(session,
            resourceUrlMapping: _ => new(OpcUaResourceUrlKind.DomainDocument));

        var result = await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a"));
        var resource = result.Metadata.GetProperty("entity");
        var version = resource.GetProperty("versions").GetProperty("v1");
        await Assert.That(resource.TryGetProperty("versionid", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("isdefault", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("schemaurl", out _)).IsFalse();
        await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(version.GetProperty("schemaurl").GetString())
            .IsEqualTo("https://documents.example/artifact.json");
    }

    [Test]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/schema-alias")]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/schema-alias/meta")]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/schema-alias/versions/v1")]
    [Arguments(FederationOperation.Collection, "/teams/team-a/schemas/schema-alias/versions")]
    [Arguments(FederationOperation.Document, "/teams/team-a/schemas/schema-alias")]
    public async Task FederationAliasRejectsDistinctModelsSharingAnOpcUaType(
        FederationOperation operation, string path)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema"},"artifacts":{"singular":"artifact"}}}}}""";
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, true);
        session.JsonValues["alias:MetaXref"] = Value("\"/teams/team-a/artifacts/schema-a\"", BuiltInType.String);
        var types = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal) { ["teams"] = GroupType },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
            {
                [("teams", "schemas")] = new(ResourceType, ResourceVersionsType),
                [("teams", "artifacts")] = new(ResourceType, ResourceVersionsType)
            },
            AttributesType, GroupCollectionType, ResourceCollectionType);
        var source = await OpenSource(session, types);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(operation, path)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Diagnostic).IsEqualTo("malformed_xref");
        await Assert.That(session.BrowsedNodes.Contains(LogicalResourceNode)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationAliasDocumentSelectsTheOneHopTargetVersion(bool exact)
    {
        const string url = "https://documents.example/artifact.json";
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, true);
        SetResourceUrl(session, DefaultVersionNode, "version", url);
        var source = await OpenSource(session,
            resourceUrlMapping: _ => new(OpcUaResourceUrlKind.DomainDocument));

        var document = await source.ReadAsync(new(FederationOperation.Document,
            "/teams/team-a/schemas/schema-alias" + (exact ? "/versions/v1" : "")));

        await Assert.That(document.SelectedXid)
            .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(document.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(url);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationAliasDocumentDetectsRetargeting(bool targetExists)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, targetExists);
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example/artifact.json");
        var reads = 0;
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "alias:MetaXref" && ++reads == 2)
            {
                session.JsonValues["alias:MetaXref"] =
                    Value("\"/teams/team-a/schemas/schema-other\"", BuiltInType.String);
            }
        };
        var source = await OpenSource(session,
            resourceUrlMapping: _ => new(OpcUaResourceUrlKind.DomainDocument));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Document,
                "/teams/team-a/schemas/schema-alias")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationAliasDocumentReturnsNotFoundForMissingOrSecondHopTarget(bool secondHop)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, secondHop);
        if (secondHop)
        {
            ConfigureTargetAlias(session);
        }
        var source = await OpenSource(session);

        var entity = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-alias"));
        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Document,
                "/teams/team-a/schemas/schema-alias")));

        await Assert.That(entity.Metadata.GetProperty("entity").GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo("/teams/team-a/schemas/schema-a");
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    [Arguments("present")]
    [Arguments("missing")]
    [Arguments("second-hop")]
    public async Task FederationAliasSelectorUsesOneHopDefaultVersionLabels(string targetState)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, false);
        session.JsonValues["alias:MetaXref"] =
            Value("\"/teams/team-b/schemas/schema-a\"", BuiltInType.String);
        session.JsonValues["logical:Xid"] = Value("\"/teams/team-b/schemas/schema-a\"", BuiltInType.String);
        session.JsonValues["version:Xid"] =
            Value("\"/teams/team-b/schemas/schema-a/versions/v1\"", BuiltInType.String);
        session.BrowsePages[new NodeId("version-labels", 1)] =
            new([new([VariableRef("region", "version-label")])]);
        session.StringValues["version-label:region"] = "east";
        if (targetState == "second-hop")
        {
            ConfigureTargetAlias(session, "/teams/team-b/schemas/schema-other");
        }
        var source = await OpenSource(session);
        ConfigureSecondGroup(session, targetState != "missing");
        var request = new FederationReadRequest(FederationOperation.Collection, "/teams/team-a/schemas",
            new FederationLabelSelector("region", "EAST"));

        if (targetState != "present")
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadAsync(request));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
            return;
        }

        var result = await source.ReadAsync(request);
        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(result.SelectedXid).IsEqualTo("/teams/team-a/schemas/schema-alias");
        await Assert.That(entity.GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo("/teams/team-b/schemas/schema-a");
        await Assert.That(entity.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("versions", out _)).IsFalse();
    }

    [Test]
    [Arguments("MetaEpoch")]
    [Arguments("DefaultVersion")]
    [Arguments("Labels")]
    [Arguments("TargetDisappears")]
    [Arguments("Retarget")]
    public async Task FederationAliasSelectorRejectsTargetChangesDuringSelection(string change)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, false);
        session.JsonValues["alias:MetaXref"] =
            Value("\"/teams/team-b/schemas/schema-a\"", BuiltInType.String);
        session.JsonValues["logical:Xid"] = Value("\"/teams/team-b/schemas/schema-a\"", BuiltInType.String);
        session.JsonValues["version:Xid"] =
            Value("\"/teams/team-b/schemas/schema-a/versions/v1\"", BuiltInType.String);
        session.BrowsePages[new NodeId("version-labels", 1)] =
            new([new([VariableRef("region", "version-label")])]);
        session.StringValues["version-label:region"] = "east";
        var source = await OpenSource(session);
        ConfigureSecondGroup(session, true);
        var aliasReads = 0;
        var changed = false;
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString != "alias:MetaXref" || ++aliasReads != 2)
            {
                return;
            }
            changed = true;
            switch (change)
            {
                case "MetaEpoch":
                    session.JsonValues["logical:MetaEpoch"] = Value("4", BuiltInType.UInt32);
                    break;
                case "DefaultVersion":
                    session.JsonValues["logical:VersionId"] = Value("\"v2\"", BuiltInType.String);
                    break;
                case "Labels":
                    session.StringValues["version-label:region"] = "west";
                    break;
                case "TargetDisappears":
                    RemoveReference(session, new NodeId("group-team-b", 1), "schema-a");
                    break;
                default:
                    session.JsonValues["alias:MetaXref"] =
                        Value("\"/teams/team-b/schemas/schema-other\"", BuiltInType.String);
                    break;
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas",
                new FederationLabelSelector("region", "east"))));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task FederationSelectorRejectsChangedCollectionDuringAliasResolution()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, false);
        session.JsonValues["alias:MetaXref"] =
            Value("\"/teams/team-b/schemas/schema-a\"", BuiltInType.String);
        session.JsonValues["logical:Xid"] = Value("\"/teams/team-b/schemas/schema-a\"", BuiltInType.String);
        session.JsonValues["version:Xid"] =
            Value("\"/teams/team-b/schemas/schema-a/versions/v1\"", BuiltInType.String);
        session.BrowsePages[new NodeId("version-labels", 1)] =
            new([new([VariableRef("region", "version-label")])]);
        session.StringValues["version-label:region"] = "east";
        var source = await OpenSource(session);
        ConfigureSecondGroup(session, true);
        var aliasReads = 0;
        var changed = false;
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "alias:MetaXref" && ++aliasReads == 2)
            {
                changed = true;
                RemoveReference(session, GroupNode, "schema-alias");
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas",
                new FederationLabelSelector("region", "east"))));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task FederationSelectorRejectsChangedNonAliasLabelsDuringSelection()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[new NodeId("version-labels", 1)] =
            new([new([VariableRef("region", "version-label")])]);
        session.StringValues["version-label:region"] = "east";
        var changed = false;
        session.AfterStringRead = node =>
        {
            if (!changed && node.IdentifierAsString == "version-label:region")
            {
                changed = true;
                session.StringValues["version-label:region"] = "west";
            }
        };
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas",
                new FederationLabelSelector("region", "east"))));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments("group")]
    [Arguments("version")]
    public async Task FederationSelectorRejectsChangedGroupAndVersionLabels(string kind)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        NodeId labels;
        string prefix;
        string target;
        if (kind == "group")
        {
            labels = new NodeId("group-labels", 1);
            prefix = "group-label";
            target = "/teams";
            var references = session.BrowsePages[GroupNode].Peek().References;
            session.BrowsePages[GroupNode] = new([new([
                .. references, TypedObjectRef("Labels", labels, AttributesType)
            ])]);
        }
        else
        {
            labels = new NodeId("version-labels", 1);
            prefix = "version-label";
            target = "/teams/team-a/schemas/schema-a/versions";
        }
        session.BrowsePages[labels] = new([new([VariableRef("region", prefix)])]);
        session.StringValues[prefix + ":region"] = "east";
        var changed = false;
        session.AfterStringRead = node =>
        {
            if (!changed && node.IdentifierAsString == prefix + ":region")
            {
                changed = true;
                session.StringValues[prefix + ":region"] = "west";
            }
        };
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Collection, target,
                new FederationLabelSelector("region", "east"))));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task FederationAliasSelectorReportsCompetingSourceAndTargetMatches()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, true);
        session.BrowsePages[new NodeId("version-labels", 1)] =
            new([new([VariableRef("region", "version-label")])]);
        session.StringValues["version-label:region"] = "east";
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas",
                new FederationLabelSelector("region", "EAST"))));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments("AncestorId")]
    [Arguments("ANCESTORID")]
    public async Task ResourcePropertiesPreserveNativeAncestorId(string browseName)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        AddResourceAncestorId(session, DefaultVersionNode, "version", browseName);
        var source = await OpenSource(session);

        var version = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(version.Metadata.GetProperty("entity").GetProperty("ancestorid").GetString())
            .IsEqualTo("v1");
    }

    [Test]
    [Arguments("42", BuiltInType.UInt32)]
    [Arguments("\"bad/id\"", BuiltInType.String)]
    public async Task ResourcePropertiesRejectInvalidNativeAncestorId(string json, BuiltInType type)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        AddResourceAncestorId(session, DefaultVersionNode, "version", "AncestorId");
        session.JsonValues["version:AncestorId"] = Value(json, type);
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a/versions/v1")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ResourcePropertiesRejectCompetingNativeAncestorIds()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        AddResourceAncestorId(session, DefaultVersionNode, "version", "AncestorId");
        AddResourceAncestorId(session, DefaultVersionNode, "version", "ANCESTORID");
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a/versions/v1")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProducerViewProjectsAnOpcUaAliasUnderItsOwnIdentity(bool exact)
    {
        const string url = "https://documents.example/artifact.json";
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, true);
        RemoveReference(session, LogicalResourceNode, "MetaName");
        AddResourceAncestorId(session, LogicalResourceNode, "logical", "AncestorId");
        AddResourceAncestorId(session, DefaultVersionNode, "version", "AncestorId");
        SetResourceUrl(session, LogicalResourceNode, "logical", url);
        SetResourceUrl(session, DefaultVersionNode, "version", url);
        var source = await OpenSource(session,
            resourceUrlMapping: _ => new(OpcUaResourceUrlKind.DomainDocument));
        var registration = new FederationSourceRegistration("opcua", FederationRepresentation.DocumentView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(source, () => ValueTask.CompletedTask)));
        await using var view = new ProducerRegistryView(source.Model, new Uri("https://view.example/registry"),
            "view", [registration]);
        var path = "/teams/team-a/schemas/schema-alias" + (exact ? "/versions/v1" : "");

        var metadata = await view.ReadAsync(RegistryPath.Parse(path + "$details"),
            new ProducerViewOptions { Inline = exact ? [] : ["meta"] });
        var document = await view.ReadAsync(RegistryPath.Parse(path));
        var docView = await view.ReadAsync(RegistryPath.Parse("/teams/team-a/schemas/schema-alias$doc"));

        await Assert.That(metadata.Metadata.GetProperty("schemaid").GetString()).IsEqualTo("schema-alias");
        await Assert.That(metadata.Metadata.GetProperty("xid").GetString()).IsEqualTo(path);
        await Assert.That(metadata.Metadata.GetProperty("schemaurl").GetString()).IsEqualTo(url);
        await Assert.That(document.SelectedXid).IsEqualTo("/teams/team-a/schemas/schema-alias/versions/v1");
        await Assert.That(document.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(url);
        await Assert.That(docView.Metadata.GetProperty("schemaid").GetString()).IsEqualTo("schema-alias");
        await Assert.That(docView.Metadata.TryGetProperty("schemaurl", out _)).IsFalse();
        await Assert.That(docView.Metadata.GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo("/teams/team-a/schemas/schema-a");
    }

    [Test]
    [Arguments("/contracts/schema.json", true)]
    [Arguments("//documents.example/contracts/schema.json", true)]
    [Arguments("//[v1.a:~]/schema.json", true)]
    [Arguments("https://[v1.a:~]/schema.json", false)]
    [Arguments("https://documents.example:65536/schema.json", false)]
    public async Task MappedDomainDocumentUrlsRemainOpaqueUntilAuthorizedAcquisition(
        string value, bool relative)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"artifact","hasdocument":true}}}}}""";
        const string documentBase = "https://documents.example/contracts/";
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        SetResourceUrl(session, DefaultVersionNode, "version", value);
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument, RelativeBase: relative ? new Uri(documentBase) : null));

        var result = await source.ReadAsync(new(FederationOperation.Document,
            "/teams/team-a/schemas/schema-a/versions/v1"));
        var metadata = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(value);
        var hasBase = result.ExternalDocument.TryGetProperty("base", out var retainedBase);
        await Assert.That(hasBase).IsEqualTo(relative);
        if (hasBase) { await Assert.That(retainedBase.GetString()).IsEqualTo(documentBase); }
        await Assert.That(metadata.Metadata.GetProperty("entity").GetProperty("artifacturl").GetString())
            .IsEqualTo(value);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    [Arguments(OpcUaResourceUrlKind.DomainDocument)]
    [Arguments(OpcUaResourceUrlKind.ProviderLocator)]
    public async Task FederationCollectionsRetainOnlyMappedDomainDocumentUrls(OpcUaResourceUrlKind kind)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"artifact","hasdocument":true}}}}}""";
        var value = kind == OpcUaResourceUrlKind.DomainDocument
            ? "https://documents.example/artifact.json" : "opc.tcp://provider.example:4840";
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        SetResourceUrl(session, LogicalResourceNode, "logical", value);
        SetResourceUrl(session, DefaultVersionNode, "version", value);
        var source = await OpenSource(session, resourceUrlMapping: _ => new(kind));

        var resources = await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas"));
        var versions = await source.ReadAsync(new(FederationOperation.Collection,
            "/teams/team-a/schemas/schema-a/versions"));

        var resource = resources.Metadata.GetProperty("entities").GetProperty("schema-a");
        var version = versions.Metadata.GetProperty("entities").GetProperty("v1");
        await Assert.That(resource.TryGetProperty("artifacturl", out _)).IsFalse();
        foreach (var entity in new[] { version, resource.GetProperty("versions").GetProperty("v1") })
        {
            await Assert.That(entity.TryGetProperty("resourceurl", out _)).IsFalse();
            if (kind == OpcUaResourceUrlKind.DomainDocument)
            {
                await Assert.That(entity.GetProperty("artifacturl").GetString()).IsEqualTo(value);
            }
            else
            {
                await Assert.That(entity.TryGetProperty("artifacturl", out _)).IsFalse();
            }
        }
    }

    [Test]
    public async Task FederationResourceEntityIncludesMetaVersionsAndDocumentLocalPointers()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a"));
        var entity = result.Metadata.GetProperty("entity");
        var meta = entity.GetProperty("meta");
        var version = entity.GetProperty("versions").GetProperty("v1");

        await Assert.That(result.Metadata.GetProperty("kind").GetString()).IsEqualTo("resource");
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo("#/entity");
        await Assert.That(entity.TryGetProperty("versionid", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("isdefault", out _)).IsFalse();
        await Assert.That(entity.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(meta.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(version.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(meta.GetProperty("xid").GetString()).IsEqualTo(
            "/teams/team-a/schemas/schema-a/meta");
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("v1");
        await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo("#/entity/meta");
        await Assert.That(meta.GetProperty("defaultversionurl").GetString())
            .IsEqualTo("#/entity/versions/v1");
        await Assert.That(version.GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(version.GetProperty("self").GetString()).IsEqualTo("#/entity/versions/v1");
    }

    [Test]
    public async Task FederationResourceRejectsDefaultVersionChangeDuringProjection()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        var reads = 0;
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "logical:VersionId" && ++reads == 2)
            {
                session.JsonValues["logical:VersionId"] = Value("\"v2\"", BuiltInType.String);
            }
        };
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/schema-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments("MetaEpoch")]
    [Arguments("MetaReadonly")]
    [Arguments("MetaCompatibility")]
    [Arguments("MetaLabels")]
    public async Task FederationResourceRejectsMetaChangesDuringVersionProjection(string property)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        var changed = false;
        session.BeforeJsonRead = node =>
        {
            if (!changed && node.IdentifierAsString == "version:Epoch")
            {
                changed = true;
                switch (property)
                {
                    case "MetaEpoch":
                        session.JsonValues["logical:MetaEpoch"] = Value("4", BuiltInType.UInt32);
                        break;
                    case "MetaReadonly":
                        session.JsonValues["logical:MetaReadonly"] = Value("true", BuiltInType.Boolean);
                        break;
                    case "MetaCompatibility":
                        session.JsonValues["logical:MetaCompatibility"] = Value("\"forward\"", BuiltInType.String);
                        break;
                    default:
                        session.StringValues["logical-meta-label:region"] = "changed";
                        break;
                }
            }
        };
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a")));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task FederationVersionRejectsDefaultChangeDuringProjection()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        var changed = false;
        session.BeforeJsonRead = node =>
        {
            if (!changed && node.IdentifierAsString == "version:Epoch")
            {
                changed = true;
                session.JsonValues["logical:VersionId"] = Value("\"v2\"", BuiltInType.String);
            }
        };
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/schema-a/versions/v1")));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/schema-a", false)]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/schema-a", true)]
    [Arguments(FederationOperation.Collection, "/teams/team-a/schemas/schema-a/versions", false)]
    [Arguments(FederationOperation.Collection, "/teams/team-a/schemas/schema-a/versions", true)]
    public async Task FederationProjectionRejectsVersionMembershipChanges(
        FederationOperation operation, string target, bool add)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[new NodeId("version-labels", 1)] =
            new([new([VariableRef("region", "version-label")])]);
        session.StringValues["version-label:region"] = "east";
        var changed = false;
        session.AfterStringRead = node =>
        {
            if (!changed && node.IdentifierAsString == "version-label:region")
            {
                changed = true;
                if (add)
                {
                    AddSecondVersion(session);
                }
                else
                {
                    RemoveReference(session, VersionsNode, "v1");
                }
            }
        };
        var source = await OpenSource(session);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(operation, target)));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments("group", false)]
    [Arguments("group", true)]
    [Arguments("resource", false)]
    [Arguments("resource", true)]
    public async Task FederationCollectionRejectsGroupAndResourceMembershipChanges(string kind, bool add)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        var reads = 0;
        var changed = false;
        session.AfterStringRead = node =>
        {
            if (node.IdentifierAsString != "logical-meta-label:region" || ++reads != 2)
            {
                return;
            }
            changed = true;
            if (kind == "group")
            {
                if (add) { ConfigureSecondGroup(session, false); }
                else { RemoveReference(session, File, "team-a"); }
            }
            else
            {
                if (add) { ConfigureAlias(session, true); }
                else { RemoveReference(session, GroupNode, "schema-a"); }
            }
        };
        var source = await OpenSource(session);
        var target = kind == "group" ? "/teams" : "/teams/team-a/schemas";

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Collection, target)));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationCollectionReportsInconsistencyWhenAnIndexedMemberDisappears(bool resource)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        var changed = false;
        var property = resource ? "logical:Xid" : "group:Xid";
        session.BeforeJsonRead = node =>
        {
            if (!changed && node.IdentifierAsString == property)
            {
                changed = true;
                RemoveReference(session, resource ? GroupNode : File, resource ? "schema-a" : "team-a");
            }
        };
        var path = resource ? "/teams/team-a/schemas" : "/teams";
        var selector = new FederationLabelSelector("region", "north");

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Collection, path, selector)));

        await Assert.That(changed).IsTrue();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That((failure.InnerException as FederationException)?.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    public async Task FederationCollectionAcceptsReorderedBrowseMembers()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, true);
        session.BeforeBrowse = node =>
        {
            if (node == GroupNode)
            {
                var references = session.BrowsePages[node].Peek().References.Reverse().ToArray();
                session.BrowsePages[node] = new([new(references)]);
            }
        };
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas"));
        var entities = result.Metadata.GetProperty("entities");

        await Assert.That(result.Metadata.GetProperty("complete").GetBoolean()).IsTrue();
        await Assert.That(entities.TryGetProperty("schema-a", out _)).IsTrue();
        await Assert.That(entities.TryGetProperty("schema-alias", out _)).IsTrue();
    }

    [Test]
    public async Task FederationCollectionIsCompleteAndUsesCollectionLocalPointers()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Collection,
            "/teams/team-a/schemas"));
        var entity = result.Metadata.GetProperty("entities").GetProperty("schema-a");

        await Assert.That(result.Metadata.GetProperty("kind").GetString()).IsEqualTo("collection");
        await Assert.That(result.Metadata.GetProperty("complete").GetBoolean()).IsTrue();
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo("#/entities/schema-a");
        await Assert.That(entity.TryGetProperty("labels", out _)).IsFalse();
        await Assert.That(entity.GetProperty("meta").GetProperty("self").GetString())
            .IsEqualTo("#/entities/schema-a/meta");
        await Assert.That(entity.GetProperty("versions").GetProperty("v1").GetProperty("self").GetString())
            .IsEqualTo("#/entities/schema-a/versions/v1");
    }

    [Test]
    [Arguments("region", "Stra\u00dfe", "STRASSE", true)]
    [Arguments("region", "\u00e9", "e\u0301", false)]
    [Arguments("region", "\u0130", "i", false)]
    [Arguments("region", "*", "*", true)]
    [Arguments("region", "east", "*", false)]
    [Arguments("region", "", "", true)]
    [Arguments("region", null, "", false)]
    [Arguments("region2", "east", "east", false)]
    public async Task FederationSelectorReadsLiteralLabelsOnTheLastBrowsePage(
        string key, string? actual, string expected, bool matches)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[new NodeId("version-labels", 1)] = new([new([VariableRef("other", "first")], [9])]);
        session.StringValues["first:other"] = "unrelated";
        if (actual is not null) { session.StringValues["last:region"] = actual; }
        var continuations = 0;
        session.NextPage = (point, _) =>
        {
            if (point.Length != 1 || point[0] != 9) { throw new InvalidOperationException("Unexpected continuation."); }
            continuations++;
            return ValueTask.FromResult(new OpcUaBrowsePage(actual is null ? [] : [VariableRef("region", "last")]));
        };
        var source = await OpenSource(session);
        var request = new FederationReadRequest(FederationOperation.Collection, "/teams/team-a/schemas",
            new FederationLabelSelector(key, expected));
        if (matches)
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo("/teams/team-a/schemas/schema-a");
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadAsync(request));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.NotFound);
        }
        await Assert.That(continuations).IsGreaterThan(0);
        await Assert.That(session.Released).IsEmpty();
    }

    [Test]
    public async Task ExpiredLabelPageInvalidatesAnApparentMatchWithoutRestarting()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        var labels = new NodeId("version-labels", 1);
        session.BrowsePages[labels] = new([new([VariableRef("region", "version-label")], [9])]);
        session.StringValues["version-label:region"] = "east";
        using var native = new ExpiredBrowseSession();
        var adapter = new OpcUaSessionAdapter(native, new NodeId("RegistryType", 1));
        session.NextPage = (point, token) => adapter.BrowseNextAsync(point, false, token);
        var source = await OpenSource(session);
        var failure = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadAsync(
            new(FederationOperation.Collection, "/teams/team-a/schemas", new FederationLabelSelector("region", "east"))));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadContinuationPointInvalid);
        await Assert.That(native.Calls).IsEqualTo(1);
        await Assert.That(session.BrowsedNodes.Count(node => node == labels)).IsEqualTo(1);
        await Assert.That(session.Released.Single()).IsEquivalentTo(new byte[] { 9 }, EqualityComparer<byte>.Default);
    }

    private sealed class ExpiredBrowseSession() : TestSessionClient(new NodeId("Session", 0))
    {
        internal int Calls { get; private set; }

        public override ValueTask<BrowseNextResponse> BrowseNextAsync(RequestHeader? requestHeader,
            bool releaseContinuationPoints, ArrayOf<ByteString> continuationPoints, CancellationToken ct = default)
        {
            Calls++;
            return new(new BrowseNextResponse
            {
                ResponseHeader = new(),
                Results = [new BrowseResult { StatusCode = StatusCodes.BadContinuationPointInvalid }]
            });
        }
    }

    [Test]
    public async Task FederationCollectionSelectorMatchesLiteralLabelsAndRebasesPointers()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[new NodeId("version-labels", 1)] =
            new([new([VariableRef("region", "version-label")])]);
        session.StringValues["version-label:region"] = "version-region";
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas",
            new FederationLabelSelector("region", "VERSION-REGION")));
        var entity = result.Metadata.GetProperty("entity");

        await Assert.That(result.SelectedXid).IsEqualTo("/teams/team-a/schemas/schema-a");
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo("#/entity");
        await Assert.That(entity.GetProperty("metaurl").GetString()).IsEqualTo("#/entity/meta");
        await Assert.That(entity.GetProperty("versions").GetProperty("v1").GetProperty("self").GetString())
            .IsEqualTo("#/entity/versions/v1");
    }

    [Test]
    public async Task FederationMetaEntityAndExactVersionUseEntityLocalPointers()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        var source = await OpenSource(session);

        var meta = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a/meta"));
        var versionSession = SourceSession();
        ConfigureResourceAddressSpace(versionSession);
        var versionSource = await OpenSource(versionSession);
        var version = await versionSource.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(meta.Metadata.GetProperty("kind").GetString()).IsEqualTo("meta");
        await Assert.That(meta.Metadata.GetProperty("entity").GetProperty("self").GetString())
            .IsEqualTo("#/entity");
        await Assert.That(meta.Metadata.GetProperty("entity").GetProperty("defaultversionid").GetString())
            .IsEqualTo("v1");
        var versionEntity = version.Metadata.GetProperty("entity");
        await Assert.That(version.Metadata.GetProperty("kind").GetString()).IsEqualTo("version");
        await Assert.That(versionEntity.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(versionEntity.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(versionEntity.GetProperty("self").GetString()).IsEqualTo("#/entity");
    }

    [Test]
    [Arguments("stable")]
    [Arguments("epoch")]
    [Arguments("labels")]
    [Arguments("missing")]
    public async Task FederationRegistryDocumentRetainsAndRechecksRootMetadata(string change)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        var labels = new NodeId("registry-labels", 1);
        var rootReferences = session.BrowsePages[File].Skip(1).SelectMany(page => page.References).ToArray();
        session.BrowsePages[File] = new([new([.. rootReferences, TypedObjectRef("Labels", labels, AttributesType)])]);
        session.BrowsePages[labels] = new([new([VariableRef("region", "registry-label")])]);
        session.StringValues["registry-label:region"] = "north";
        var source = await OpenSource(session);
        var traversed = false;
        session.BeforeJsonRead = variable =>
        {
            if (variable.IdentifierAsString != "group:Xid" || traversed)
            {
                return;
            }
            traversed = true;
            switch (change)
            {
                case "epoch": session.JsonValues["Epoch"] = Value("2", BuiltInType.UInt32); break;
                case "labels": session.StringValues["registry-label:region"] = "south"; break;
                case "missing": RemoveReference(session, File, "Epoch"); break;
            }
        };

        var request = new FederationReadRequest(FederationOperation.Entity, "/");
        if (change == "stable")
        {
            var result = await source.ReadAsync(request);
            var registry = result.Metadata.GetProperty("entity");
            await Assert.That(registry.GetProperty("labels").GetProperty("region").GetString()).IsEqualTo("north");
            var group = registry.GetProperty("teams").GetProperty("team-a");
            await Assert.That(group.GetProperty("self").GetString()).IsEqualTo("#/entity/teams/team-a");
            await Assert.That(result.Context.IsImmutable).IsFalse();
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadAsync(request));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        await Assert.That(traversed).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationRegistryReadAndExportRejectAChangedRegistryId(bool export)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        session.JsonValues["RegistryId"] = Value("\"different-registry\"", BuiltInType.String);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (export)
            {
                await source.ReadExportAsync(0);
            }
            else
            {
                await source.ReadAsync(new(FederationOperation.Entity, "/"));
            }
        });

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.Message).Contains("Registry identity changed");
        await Assert.That(session.BrowsedNodes.Contains(GroupNode)).IsFalse();
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationGroupDocumentRejectsMetadataChangesDuringResourceTraversal(bool registryView)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        var changed = false;
        session.BeforeJsonRead = variable =>
        {
            if (variable.IdentifierAsString == "logical:Xid")
            {
                session.JsonValues["group:Name"] = Value("\"Renamed\"", BuiltInType.String);
                changed = true;
            }
        };
        var request = new FederationReadRequest(FederationOperation.Entity, registryView ? "/" : "/teams/team-a");

        var error = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadAsync(request));

        await Assert.That(changed).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task FederationDocumentDistinguishesAbsentAndEmptyLabels(bool meta, bool hasLabels)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        if (!hasLabels)
        {
            RemoveReference(session, meta ? LogicalResourceNode : DefaultVersionNode, meta ? "MetaLabels" : "Labels");
        }
        else if (meta)
        {
            session.BrowsePages[new NodeId("logical-meta-labels", 1)] = new([new([])]);
        }
        var source = await OpenSource(session);

        var target = "/teams/team-a/schemas/schema-a" + (meta ? "/meta" : "/versions/v1");
        var result = await source.ReadAsync(new(FederationOperation.Entity, target));
        var entity = result.Metadata.GetProperty("entity");

        await Assert.That(entity.TryGetProperty("labels", out var labels)).IsEqualTo(hasLabels);
        if (hasLabels)
        {
            await Assert.That(labels.GetRawText()).IsEqualTo("{}");
        }
    }

    [Test]
    [Arguments("exact")]
    [Arguments("empty")]
    [Arguments("limit")]
    [Arguments("changed")]
    [Arguments("bytes-changed")]
    [Arguments("bytes-grew")]
    [Arguments("version-removed")]
    public async Task FederationOfflineExportUsesExactVersionBytesAndRejectsIncompleteViews(string scenario)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, targetExists: true);
        AddSecondVersion(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        byte[] first = [0x00, 0xff];
        byte[] second = scenario == "empty" ? [] : [0x21];
        session.Chunks.AddRange(second.Length == 0 ? [first, [], []] : [first, [], second, []]);
        if (scenario != "limit")
        {
            byte[] repeatedFirst = scenario switch
            {
                "bytes-changed" => [0xff, 0x00],
                "bytes-grew" => [0x00, 0xff, 0x01],
                _ => first
            };
            session.Chunks.AddRange(second.Length == 0 ? [repeatedFirst, [], []] : [repeatedFirst, [], second, []]);
        }
        var source = await OpenSource(session);
        if (scenario == "changed")
        {
            session.AfterClose = () => session.JsonValues["Epoch"] = Value("2", BuiltInType.UInt32);
        }
        else if (scenario == "version-removed")
        {
            session.AfterClose = () => RemoveReference(session, VersionsNode, "v2");
        }

        var budget = first.Length + second.Length - (scenario == "limit" ? 1 : 0);
        if (scenario is "limit" or "changed" or "bytes-changed" or "bytes-grew" or "version-removed")
        {
            var failure = await Assert.ThrowsAsync<FederationException>(
                async () => await source.ReadExportAsync(budget));
            await Assert.That(failure!.Code).IsEqualTo(scenario == "limit"
                ? FederationErrorCode.LimitExceeded : FederationErrorCode.InconsistentSnapshot);
            if (scenario == "bytes-changed")
            {
                await Assert.That(failure.Message).IsEqualTo("A Version Document changed during OPC UA export.");
            }
            if (scenario == "version-removed")
            {
                await Assert.That((failure.InnerException as FederationException)?.Code)
                    .IsEqualTo(FederationErrorCode.NotFound);
            }
            if (scenario == "bytes-grew")
            {
                await Assert.That((failure.InnerException as FederationException)?.Code)
                    .IsEqualTo(FederationErrorCode.LimitExceeded);
            }
        }
        else
        {
            var result = await source.ReadExportAsync(budget);
            var resources = result.Metadata.GetProperty("entity").GetProperty("teams").GetProperty("team-a")
                .GetProperty("schemas");
            var resource = resources.GetProperty("schema-a");
            var versions = resource.GetProperty("versions");
            await Assert.That(versions.GetProperty("v1").GetProperty("schemabase64").GetString())
                .IsEqualTo(Convert.ToBase64String(first));
            await Assert.That(versions.GetProperty("v2").GetProperty("schemabase64").GetString())
                .IsEqualTo(Convert.ToBase64String(second));
            await Assert.That(resource.GetProperty("meta").GetProperty("defaultversionurl").GetString())
                .IsEqualTo("#/entity/teams/team-a/schemas/schema-a/versions/v1");
            var alias = resources.GetProperty("schema-alias");
            await Assert.That(alias.TryGetProperty("versions", out _)).IsFalse();
            await Assert.That(alias.GetProperty("meta").GetProperty("xref").GetString())
                .IsEqualTo("/teams/team-a/schemas/schema-a");
            await Assert.That(result.Context.IsImmutable).IsFalse();
        }
        const string firstPass = "Model|Capabilities|schema-a-default-v1|version-v2";
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo(scenario switch
        {
            "limit" => firstPass,
            "bytes-changed" or "bytes-grew" => firstPass + "|schema-a-default-v1",
            "version-removed" => "Model|Capabilities|schema-a-default-v1",
            _ => firstPass + "|schema-a-default-v1|version-v2"
        });
        if (scenario is "empty" or "limit")
        {
            await Assert.That(session.FileReadLengths[^1]).IsEqualTo(1);
        }
    }

    [Test]
    public async Task FederationOfflineExportRejectsKnownSizeBeyondRemainingBudgetBeforeOpeningFile()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        AddSecondVersion(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        session.Chunks.AddRange([[1, 2], [], [3], []]);
        session.FileSizes.Enqueue(2);
        session.FileSizes.Enqueue(2);
        session.FileSizes.Enqueue(1);
        session.FileSizes.Enqueue(1);

        var failure = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadExportAsync(2));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(session.Opened).IsEqualTo(3);
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|schema-a-default-v1");
    }

    [Test]
    public async Task FederationOfflineExportReportsJsonLimitWhenBase64ExceedsIt()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        var bytes = new byte[3 * 1024 * 1024];
        var chunks = bytes.Chunk(64 * 1024).ToArray();
        session.Chunks.AddRange([.. chunks, [], .. chunks, []]);

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadExportAsync(bytes.Length));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(failure.Diagnostic).IsEqualTo("byte_limit");
        await Assert.That(NodeIdTrace(session.ClosedFiles))
            .IsEqualTo("Model|Capabilities|schema-a-default-v1|schema-a-default-v1");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationExportDoesNotUseAReplacementSession(bool duringFileTransfer)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        session.SessionIdentity = new NodeId("original", 1);
        var source = await OpenSource(session);
        var originalBrowseCount = session.BrowsedNodes.Count;
        if (duringFileTransfer)
        {
            session.Chunks.AddRange([[0xff], [], [0xff], []]);
            session.AfterClose = () =>
            {
                originalBrowseCount = session.BrowsedNodes.Count;
                session.SessionIdentity = new NodeId("replacement", 1);
            };
        }
        else
        {
            session.SessionIdentity = new NodeId("replacement", 1);
        }

        var failure = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadExportAsync(1));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.Message).Contains("Session changed");
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo(duringFileTransfer
            ? "Model|Capabilities|schema-a-default-v1" : "Model|Capabilities");
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(originalBrowseCount);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationExportRejectsOrderedIdentityTableChangesWithoutSessionReplacement(bool namespaceTable)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        session.SessionIdentity = new NodeId("same-session", 1);
        session.NamespaceArray = [.. session.NamespaceArray, "urn:first", "urn:second"];
        session.ServerArray = [.. session.ServerArray, "urn:first", "urn:second"];
        var source = await OpenSource(session);
        session.Chunks.AddRange([[0xff], [], [0xff], []]);
        session.AfterClose = () =>
        {
            if (namespaceTable)
            {
                session.NamespaceArray = [.. session.NamespaceArray.Take(2), "urn:second", "urn:first"];
            }
            else
            {
                session.ServerArray = [session.ServerArray[0], "urn:second", "urn:first"];
            }
        };

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadExportAsync(1));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.Message).Contains("identity tables changed");
        await Assert.That(NodeIdTrace(session.ClosedFiles))
            .IsEqualTo("Model|Capabilities|schema-a-default-v1|schema-a-default-v1");
    }

    [Test]
    public async Task FederationOfflineExportDoesNotTreatAnExternalLocatorAsDocumentBytes()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example/schema");
        var source = await OpenSource(session, resourceUrlMapping: _ => new(OpcUaResourceUrlKind.DomainDocument));

        var failure = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadExportAsync(32));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(failure.Message).IsEqualTo("An offline OPC UA export cannot supply an external Document.");
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    [Arguments("https://documents.example/schema?encoded=%2f", "https://documents.example/schema?encoded=%2f", false)]
    [Arguments("../schema", "https://documents.example/schema", true)]
    [Arguments("//store.example/schema?encoded=%2f", "https://store.example/schema?encoded=%2f", false)]
    [Arguments("?view=schema", "https://documents.example/base/?view=schema", true)]
    public async Task FederationLinkedExportKeepsLocatorsAndLocalBytes(string locator, string expected, bool inline)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        AddSecondVersion(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        SetResourceUrl(session, DefaultVersionNode, "version", locator);
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument, RelativeBase: new Uri("https://documents.example/base/")));
        session.Chunks.AddRange([[0xff], [], [0xff], []]);

        var result = inline
            ? await source.ReadInlineLinkedExportAsync(1, ["teams.schemas.meta", "teams.schemas.versions.schema"])
            : await source.ReadLinkedExportAsync(1);
        var versions = result.Metadata.GetProperty("entity").GetProperty("teams").GetProperty("team-a")
            .GetProperty("schemas").GetProperty("schema-a").GetProperty("versions");
        var linked = versions.GetProperty("v1");
        var local = versions.GetProperty("v2");
        await Assert.That(linked.GetProperty("schemaurl").GetString()).IsEqualTo(expected);
        await Assert.That(linked.TryGetProperty("schemabase64", out _)).IsFalse();
        await Assert.That(local.GetProperty("schemabase64").GetString()).IsEqualTo("/w==");
        await Assert.That(local.TryGetProperty("schemaurl", out _)).IsFalse();
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|version-v2|version-v2");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task FederationExportIncludesOnlyRequestedRegistryDocuments(bool model, bool capabilities)
    {
        const string modelJson = """{"groups":{}}""";
        const string capabilitiesJson = """{"flags":["filter"]}""";
        var session = SourceSession(modelJson);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        var expectedFiles = new List<string> { "Model", "Capabilities" };
        for (var pass = 0; pass < 2; pass++)
        {
            if (model)
            {
                session.Chunks.AddRange([System.Text.Encoding.UTF8.GetBytes(modelJson), []]);
                expectedFiles.Add("Model");
            }
            if (capabilities)
            {
                session.Chunks.AddRange([System.Text.Encoding.UTF8.GetBytes(capabilitiesJson), []]);
                expectedFiles.Add("Capabilities");
            }
        }

        var result = await source.ReadExportAsync(0, includeModel: model, includeCapabilities: capabilities);
        var registry = result.Metadata.GetProperty("entity");

        await Assert.That(registry.TryGetProperty("model", out var returnedModel)).IsEqualTo(model);
        await Assert.That(registry.TryGetProperty("capabilities", out var returnedCapabilities)).IsEqualTo(capabilities);
        if (model)
        {
            await Assert.That(returnedModel.GetRawText()).IsEqualTo(modelJson);
        }
        if (capabilities)
        {
            await Assert.That(returnedCapabilities.GetRawText()).IsEqualTo(capabilitiesJson);
        }
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo(string.Join('|', expectedFiles));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FederationExportRejectsRegistryDocumentDriftBetweenObservations(bool model)
    {
        const string modelJson = """{"groups":{}}""";
        var session = SourceSession(modelJson);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        var before = model ? modelJson : """{"flags":["filter"]}""";
        var after = model ? """{"groups":{},"description":"changed"}""" : """{"flags":["inline"]}""";
        session.Chunks.AddRange([System.Text.Encoding.UTF8.GetBytes(before), [],
            System.Text.Encoding.UTF8.GetBytes(after), []]);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadLinkedExportAsync(0, includeModel: model, includeCapabilities: !model));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo(model
            ? "Model|Capabilities|Model|Model" : "Model|Capabilities|Capabilities|Capabilities");
    }

    [Test]
    [Arguments("model", "Model", """{"groups":{}}""")]
    [Arguments("capabilities", "Capabilities", """{"flags":["filter"]}""")]
    [Arguments("modelsource", "AuthoredModel", "{}")]
    public async Task FederationExportRejectsDisappearingRequestedRegistryDocument(string path, string browseName,
        string json)
    {
        var session = SourceSession("""{"groups":{}}""");
        session.BrowsePages[File] = new([new([
            .. session.BrowsePages[File].Skip(1).SelectMany(page => page.References),
            VariableRef("AuthoredModel")
        ])]);
        var source = await OpenSource(session, modelSourceProperty: "AuthoredModel");
        if (path == "modelsource")
        {
            session.StringValues["AuthoredModel"] = json;
            session.AfterStringRead = node =>
            {
                if (node.IdentifierAsString == browseName)
                {
                    RemoveReference(session, File, browseName);
                }
            };
        }
        else
        {
            session.Chunks.AddRange([System.Text.Encoding.UTF8.GetBytes(json), []]);
            session.AfterClose = () => RemoveReference(session, File, browseName);
        }

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadInlineExportAsync(0, [path]));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That((failure.InnerException as FederationException)?.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(failure.Message).Contains("disappeared");
    }

    [Test]
    [Arguments("mapped", null)]
    [Arguments("unmapped", FederationErrorCode.UnsupportedOperation)]
    [Arguments("duplicate", FederationErrorCode.InvalidPackage)]
    [Arguments("changed-session", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("denied", FederationErrorCode.PolicyDenied)]
    public async Task WriterReplacesOnlyTheExplicitModelSourceProperty(string scenario, FederationErrorCode? error)
    {
        var denied = new FederationException(FederationErrorCode.PolicyDenied, "The domain Property is not writable.");
        var session = new FakeSession
        {
            SessionIdentity = new NodeId("original", 1),
            WriteValueFailure = scenario == "denied" ? denied : null
        };
        session.BrowsePages[File] = new([new([
            SpecVersionRef(), FileRef("Model"), VariableRef("AuthoredModel"), DataVariableRef("AuthoredModel", "decoy")
        ])]);
        var reader = new OpcUaRegistryReader(session,
            modelSourceProperty: scenario == "unmapped" ? null : "AuthoredModel");
        _ = await reader.ReadSpecVersionAsync(File, _ => true);
        var browses = session.BrowsedNodes.Count;
        if (scenario == "changed-session")
        {
            session.BeforeBrowse = _ => session.SessionIdentity = new NodeId("replacement", 1);
        }
        var writer = new OpcUaRegistryWriter(reader);
        var replacement = scenario == "duplicate" ? """{"a":1,"a":2}""" : """{ "description": "authored" }""";

        if (error is { } code)
        {
            var failure = await Assert.ThrowsAsync<FederationException>(
                async () => await writer.ReplaceModelSourceAsync(File, replacement));
            await Assert.That(failure!.Code).IsEqualTo(code);
            await Assert.That(session.WrittenValues).IsEmpty();
            if (scenario is "unmapped" or "duplicate")
            {
                await Assert.That(session.BrowsedNodes.Count).IsEqualTo(browses);
            }
            if (scenario == "denied")
            {
                await Assert.That(ReferenceEquals(failure, denied)).IsTrue();
            }
        }
        else
        {
            await writer.ReplaceModelSourceAsync(File, replacement);
            var write = session.WrittenValues.Single();
            await Assert.That(write.Variable).IsEqualTo(new NodeId("AuthoredModel", 1));
            await Assert.That(write.Value.AsBoxedObject()).IsEqualTo(replacement);
        }
        await Assert.That(session.Opened).IsEqualTo(0);
    }

    [Test]
    public async Task MissingCanonicalSnapshotIgnoresConvenienceAndForeignNamesAndUsesRawPresence()
    {
        var session = SourceSession();
        session.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:domain", "http://opcfoundation.org/UA/xRegistry/"];
        session.BrowsePages[File] = new([new([SpecVersionRef(), FileRef("Capabilities"),
            VariableRef("CapabilitiesSnapshot"),
            VariableRef("CapabilitiesInfo") with { BrowseName = new QualifiedName("CapabilitiesInfo", 2) }])]);
        session.Chunks.Clear();
        session.Chunks.AddRange(["""{"pagination":false,"federation":null}"""u8.ToArray(), [],
            """{"pagination":false,"federation":null}"""u8.ToArray(), []]);
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        var type = new NodeId("CapabilitiesSnapshotDataType", 2);
        var raw = await reader.ReadCapabilityAsync(File, "pagination", type, _ => throw new InvalidOperationException());
        await Assert.That(raw.FromSnapshot).IsFalse();
        await Assert.That(raw.Value!.Value.GetBoolean()).IsFalse();
        var extension = await reader.ReadCapabilityAsync(File, "federation", type, _ => throw new InvalidOperationException());
        await Assert.That(extension.Value!.Value.ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(session.JsonValueReads.Count).IsZero();
        await Assert.That(session.ClosedFiles.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, """{"flags":["inline"]}""", null)]
    [Arguments(false, "[]", FederationErrorCode.InvalidPackage)]
    [Arguments(false, null, FederationErrorCode.NotFound)]
    [Arguments(true, """{"flags":["filter"],"offered":{"flags":["inline"]}}""", null)]
    [Arguments(true, """{"flags":["filter"]}""", FederationErrorCode.NotFound)]
    [Arguments(true, """{"offered":null}""", FederationErrorCode.InvalidPackage)]
    [Arguments(true, """{"offered":{},"offered":{"flags":["inline"]}}""", FederationErrorCode.InvalidPackage)]
    public async Task ReaderUsesOnlyTheDeclaredOfferedCapabilitiesMapping(bool fromFile, string? json,
        FederationErrorCode? expectedError)
    {
        var session = SourceSession();
        var references = session.BrowsePages[File].Skip(1).SelectMany(page => page.References).ToList();
        if (!fromFile && json is not null)
        {
            references.Add(VariableRef("DomainOffered"));
            session.StringValues["DomainOffered"] = json;
        }
        session.BrowsePages[File] = new([new(references)]);
        session.Chunks.Clear();
        if (fromFile)
        {
            session.Chunks.AddRange([System.Text.Encoding.UTF8.GetBytes(json!), []]);
        }
        var reader = new OpcUaRegistryReader(session);
        _ = await reader.ReadSpecVersionAsync(File, _ => true);
        var name = fromFile ? "offered" : "DomainOffered";

        if (expectedError is { } code)
        {
            var failure = await Assert.ThrowsAsync<FederationException>(
                async () => await reader.ReadCapabilitiesOfferedAsync(File, name, fromCapabilitiesFile: fromFile));
            await Assert.That(failure!.Code).IsEqualTo(code);
        }
        else
        {
            var offered = await reader.ReadCapabilitiesOfferedAsync(File, name, fromCapabilitiesFile: fromFile);
            await Assert.That(offered.GetRawText()).IsEqualTo("""{"flags":["inline"]}""");
        }
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo(fromFile ? "Capabilities" : "");
    }

    [Test]
    [Arguments("{}", "{}")]
    [Arguments("""{"description":"authored source"}""", """{"description":"authored source"}""")]
    [Arguments("[]", null)]
    [Arguments("""{"a":1,"a":2}""", null)]
    public async Task FederationInlineExportReadsOnlyTheMappedModelSource(string text, string? expected)
    {
        var session = SourceSession();
        session.BrowsePages[File] = new([new([
            .. session.BrowsePages[File].Skip(1).SelectMany(page => page.References),
            VariableRef("AuthoredModel")
        ])]);
        session.StringValues["AuthoredModel"] = text;
        var source = await OpenSource(session, modelSourceProperty: "AuthoredModel");
        if (expected is null)
        {
            var failure = await Assert.ThrowsAsync<FederationException>(
                async () => await source.ReadInlineExportAsync(0, ["modelsource"]));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        else
        {
            var result = await source.ReadInlineExportAsync(0, ["modelsource"]);
            var registry = result.Metadata.GetProperty("entity");
            await Assert.That(registry.GetProperty("modelsource").GetRawText()).IsEqualTo(expected);
            await Assert.That(registry.TryGetProperty("model", out _)).IsFalse();
        }
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationInlineExportRejectsUnmappedOrChangedModelSource(bool mapped)
    {
        var session = SourceSession();
        session.BrowsePages[File] = new([new([
            .. session.BrowsePages[File].Skip(1).SelectMany(page => page.References),
            VariableRef("AuthoredModel")
        ])]);
        session.StringValues["AuthoredModel"] = "{}";
        var source = await OpenSource(session, modelSourceProperty: mapped ? "AuthoredModel" : null);
        var reads = 0;
        session.AfterStringRead = node =>
        {
            if (node.IdentifierAsString == "AuthoredModel")
            {
                reads++;
                session.StringValues["AuthoredModel"] = """{"description":"changed"}""";
            }
        };

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadInlineExportAsync(0, ["modelsource"]));

        await Assert.That(failure!.Code).IsEqualTo(mapped
            ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.UnsupportedOperation);
        await Assert.That(reads).IsEqualTo(mapped ? 2 : 0);
    }

    [Test]
    [Arguments(null)]
    [Arguments("teams")]
    [Arguments("teams.*")]
    [Arguments("*")]
    public async Task FederationInlineExportTraversesOnlySelectedRegistryCollections(string? path)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        var subtree = path is "teams.*" or "*";
        if (subtree)
        {
            session.Chunks.AddRange([[0xff], [], [0xff], []]);
        }

        var result = await source.ReadInlineExportAsync(subtree ? 1 : 0, path is null ? [] : [path]);
        var registry = result.Metadata.GetProperty("entity");

        await Assert.That(registry.TryGetProperty("teams", out var teams)).IsEqualTo(path is not null);
        await Assert.That(registry.TryGetProperty("teamsurl", out _)).IsEqualTo(path is not null);
        await Assert.That(registry.TryGetProperty("model", out _)).IsFalse();
        await Assert.That(registry.TryGetProperty("capabilities", out _)).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(GroupNode)).IsEqualTo(path is not null);
        await Assert.That(session.BrowsedNodes.Contains(LogicalResourceNode)).IsEqualTo(subtree);
        if (path is not null)
        {
            var group = teams.GetProperty("team-a");
            await Assert.That(group.GetProperty("self").GetString()).IsEqualTo("#/entity/teams/team-a");
            await Assert.That(group.TryGetProperty("schemasurl", out _)).IsEqualTo(subtree);
            await Assert.That(group.TryGetProperty("schemas", out var resources)).IsEqualTo(subtree);
            if (subtree)
            {
                var version = resources.GetProperty("schema-a").GetProperty("versions").GetProperty("v1");
                await Assert.That(version.GetProperty("schemabase64").GetString()).IsEqualTo("/w==");
            }
        }
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo(subtree
            ? "Model|Capabilities|schema-a-default-v1|schema-a-default-v1" : "Model|Capabilities");
    }

    [Test]
    public async Task PagedExportPreservesStructuredAdvertisementsEmptyCollectionsAndLabelPresence()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{
                "catalog":{"type":"object","attributes":{
                    "federationprofiles":{"type":"array","item":{"type":"object","attributes":{
                        "binding":"string","endpoint":"string","options":{"type":"map","item":{"type":"any"}}
                    }}}
                }}
            },"resources":{"schemas":{"singular":"schema"},"artifacts":{"singular":"artifact"}}}}}
            """;
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        session.BrowsePages[GroupNode] = new([new([
            .. session.BrowsePages[GroupNode].Peek().References, VariableRef("Catalog", "group")
        ])]);
        session.JsonValues["group:Catalog"] = Value("""
            {"Federationprofiles":[{"Binding":"http","Endpoint":"https://registry.example/root",
                "Options":{"active":true,"priority":3}}]}
            """, BuiltInType.ExtensionObject, "CatalogDataType");
        AddSecondVersion(session);
        var entries = session.BrowsePages[VersionsNode].Peek().References;
        session.BrowsePages[VersionsNode] = new([new([entries[0]], [1])]);
        session.NextPage = (point, _) => point switch
        {
            [1] => new(new OpcUaBrowsePage([], [2])),
            [2] => new(new OpcUaBrowsePage([entries[1]])),
            _ => throw new InvalidOperationException("Unexpected Version continuation.")
        };
        var source = await OpenSource(session, new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId> { ["teams"] = GroupType },
            new Dictionary<(string, string), OpcUaResourceTypeBinding>
            {
                [("teams", "schemas")] = new(ResourceType, ResourceVersionsType),
                [("teams", "artifacts")] = new(new NodeId("ArtifactType", 1), ResourceVersionsType)
            }, AttributesType, GroupCollectionType, ResourceCollectionType));

        var result = await source.ReadInlineExportAsync(0,
            ["teams.schemas.meta", "teams.schemas.versions", "teams.artifacts"]);
        var group = result.Metadata.GetProperty("entity").GetProperty("teams").GetProperty("team-a");
        var advertisement = group.GetProperty("catalog").GetProperty("federationprofiles")[0];
        await Assert.That(advertisement.GetProperty("binding").GetString()).IsEqualTo("http");
        await Assert.That(advertisement.GetProperty("endpoint").GetString()).IsEqualTo("https://registry.example/root");
        await Assert.That(advertisement.GetProperty("options").GetProperty("active").GetBoolean()).IsTrue();
        await Assert.That(advertisement.GetProperty("options").GetProperty("priority").GetInt32()).IsEqualTo(3);
        await Assert.That(group.GetProperty("artifacts").GetRawText()).IsEqualTo("{}");
        var resource = group.GetProperty("schemas").GetProperty("schema-a");
        var versions = resource.GetProperty("versions");
        await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(2);
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(versions.GetProperty("v1").GetProperty("labels").GetRawText()).IsEqualTo("{}");
        await Assert.That(versions.GetProperty("v2").TryGetProperty("labels", out _)).IsFalse();
    }

    [Test]
    [Arguments("schemas", true)]
    [Arguments("artifacts", false)]
    public async Task FederationInlineExportIncludesOnlyTheSelectedResourceSubtree(string collection, bool populated)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{
                "schemas":{"singular":"schema"},"artifacts":{"singular":"artifact"}
            }}}}
            """;
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var types = new OpcUaRegistryTypeMap(new Dictionary<string, NodeId> { ["teams"] = GroupType },
            new Dictionary<(string, string), OpcUaResourceTypeBinding>
            {
                [("teams", "schemas")] = new(ResourceType, ResourceVersionsType),
                [("teams", "artifacts")] = new(new NodeId("ArtifactType", 1), ResourceVersionsType)
            }, AttributesType, GroupCollectionType, ResourceCollectionType);
        var source = await OpenSource(session, types);
        if (populated)
        {
            session.Chunks.AddRange([[0xff], [], [0xff], []]);
        }

        var result = await source.ReadInlineExportAsync(populated ? 1 : 0, [$"teams.{collection}.*"]);
        var group = result.Metadata.GetProperty("entity").GetProperty("teams").GetProperty("team-a");
        var omitted = populated ? "artifacts" : "schemas";

        await Assert.That(group.TryGetProperty(omitted, out _)).IsFalse();
        await Assert.That(group.TryGetProperty(omitted + "url", out _)).IsFalse();
        await Assert.That(group.GetProperty(collection + "url").GetString()).IsEqualTo("#/entity/teams/team-a/" + collection);
        var resources = group.GetProperty(collection);
        if (populated)
        {
            var version = resources.GetProperty("schema-a").GetProperty("versions").GetProperty("v1");
            await Assert.That(version.GetProperty("schemabase64").GetString()).IsEqualTo("/w==");
        }
        else
        {
            await Assert.That(resources.GetRawText()).IsEqualTo("{}");
            await Assert.That(session.BrowsedNodes.Contains(LogicalResourceNode)).IsFalse();
        }
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo(populated
            ? "Model|Capabilities|schema-a-default-v1|schema-a-default-v1" : "Model|Capabilities");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationInlineExportSelectsVersionMetadataSeparatelyFromDocumentBytes(bool includeDocument)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);
        const string versions = "teams.schemas.versions";
        if (includeDocument)
        {
            session.Chunks.AddRange([[0xff], [], [0xff], []]);
        }

        var result = await source.ReadInlineExportAsync(includeDocument ? 1 : 0,
            ["teams.schemas.meta", includeDocument ? versions + ".schema" : versions]);
        var resource = result.Metadata.GetProperty("entity").GetProperty("teams").GetProperty("team-a")
            .GetProperty("schemas").GetProperty("schema-a");
        var version = resource.GetProperty("versions").GetProperty("v1");

        await Assert.That(resource.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo(version.GetProperty("self").GetString());
        await Assert.That(version.TryGetProperty("schemabase64", out var document)).IsEqualTo(includeDocument);
        if (includeDocument)
        {
            await Assert.That(document.GetString()).IsEqualTo("/w==");
        }
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo(includeDocument
            ? "Model|Capabilities|schema-a-default-v1|schema-a-default-v1" : "Model|Capabilities");
    }

    [Test]
    [Arguments("teams.schemas")]
    [Arguments("teams.schemas.meta")]
    [Arguments("teams.schemas.versions")]
    public async Task FederationInlineExportRejectsMissingRequiredNavigationTargets(string path)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadInlineExportAsync(0, [path]));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(failure.Message).Contains("required navigation");
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    [Arguments("teams.schemas")]
    [Arguments("teams.schemas.meta")]
    [Arguments("teams.schemas.versions")]
    public async Task FederationInlineExportKeepsAliasesWhenVersionsAreNotMaterialized(string path)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, targetExists: false);
        session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
            .SelectMany(page => page.References).ToArray())]);
        var source = await OpenSource(session);

        var result = await source.ReadInlineExportAsync(0, [path]);
        var resources = result.Metadata.GetProperty("entity").GetProperty("teams").GetProperty("team-a")
            .GetProperty("schemas");
        var alias = resources.GetProperty("schema-alias");
        var meta = alias.GetProperty("meta");

        await Assert.That(alias.GetProperty("schemaid").GetString()).IsEqualTo("schema-alias");
        await Assert.That(alias.GetProperty("metaurl").GetString()).IsEqualTo(meta.GetProperty("self").GetString());
        await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo("/teams/team-a/schemas/schema-a");
        await Assert.That(meta.TryGetProperty("defaultversionurl", out _)).IsFalse();
        await Assert.That(alias.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(LogicalResourceNode)).IsFalse();
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationInlineExportRejectsEntityIdsBeforeTraversal()
    {
        var session = SourceSession();
        var source = await OpenSource(session);
        var browsedBeforeExport = session.BrowsedNodes.Count;

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadInlineExportAsync(0, ["teams.team-a"]));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(failure.Diagnostic).IsEqualTo("bad_inline");
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(browsedBeforeExport);
    }

    [Test]
    [Arguments(FederationOperation.Model, "/")]
    [Arguments(FederationOperation.Capabilities, "/")]
    [Arguments(FederationOperation.Collection, "/teams")]
    [Arguments(FederationOperation.Document, "/teams/team-a/schemas/schema-a")]
    public async Task FederationReadRejectsReplacementSessionBeforeUsingCachedOrLiveState(
        FederationOperation operation, string xid)
    {
        var session = SourceSession();
        session.SessionIdentity = new NodeId("original", 1);
        var source = await OpenSource(session);
        var originalBrowseCount = session.BrowsedNodes.Count;
        var originalOpened = session.Opened;
        session.SessionIdentity = new NodeId("replacement", 1);

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(operation, xid)));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(originalBrowseCount);
        await Assert.That(session.Opened).IsEqualTo(originalOpened);
    }

    [Test]
    public async Task FederationGroupReadDetectsReplacementEvenWhenMetadataMatches()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureResourceCollectionWalk(session);
        session.SessionIdentity = new NodeId("original", 1);
        var source = await OpenSource(session);
        var browseCountAtChange = 0;
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "group:Name")
            {
                browseCountAtChange = session.BrowsedNodes.Count;
                session.SessionIdentity = new NodeId("replacement", 1);
            }
        };

        var failure = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a")));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(browseCountAtChange).IsGreaterThan(0);
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(browseCountAtChange);
    }

    [Test]
    public async Task FederationSourceRejectsApiViewWithoutRetrievableCoreApiUrls()
    {
        var source = await OpenSource(SourceSession());

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity, "/",
                representation: FederationRepresentation.ApiView)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments("epoch:1")]
    [Arguments("snapshot:1")]
    public async Task FederationSourceRejectsUnprovenImmutableLiveContext(string revision)
    {
        var session = SourceSession();
        var context = new NativeRegistryContext("opcua", "opc.tcp://localhost:4840", revision,
            isImmutable: true, rootSha256: new string('a', 64));

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenSource(session, context: context));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.Opened).IsEqualTo(0);
    }

    [Test]
    public async Task FederationSourceRetainsMutableRevisionAsObservation()
    {
        var session = SourceSession();
        var context = new NativeRegistryContext("opcua", "opc.tcp://localhost:4840", "epoch:1",
            rootSha256: new string('a', 64));

        var source = await OpenSource(session, context: context);

        await Assert.That(source.Context).IsEqualTo(context with { RootIdentityChecked = true });
        await Assert.That(source.Context.IsImmutable).IsFalse();
    }

    [Test]
    public async Task FederationSourceRejectsMissingObjectTypeMappingInsteadOfGuessing()
    {
        var session = SourceSession();

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenSource(session, new(
                new Dictionary<string, NodeId>(StringComparer.Ordinal),
                new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>(),
                AttributesType, GroupCollectionType, ResourceCollectionType)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.BrowsedNodes.Contains(GroupNode)).IsFalse();
    }

    [Test]
    [Arguments("missing")]
    [Arguments("wrong-type")]
    [Arguments("malformed-json")]
    [Arguments("invalid-model")]
    public async Task FederationBootstrapReportsMissingOrUnusableModelAsUnsupported(string state)
    {
        var session = SourceSession(state switch
        {
            "malformed-json" => "{",
            "invalid-model" => """{"groups":{"teams":{"singular":42}}}""",
            _ => TestModel
        });
        if (state is "missing" or "wrong-type")
        {
            session.BrowsePages[File] = new([
                new([SpecVersionRef()]),
                new([VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"),
                    VariableRef("Epoch"), VariableRef("CreatedAt"), VariableRef("ModifiedAt")]),
                state == "missing" ? new([]) : new([TypedObjectRef("Model", new NodeId("WrongModel", 1),
                    new NodeId("NotFileType", 1))])
            ]);
        }

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenSource(session));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(error.InnerException is FederationException).IsTrue();
        await Assert.That(session.OpenedFiles.Any(node => node.IdentifierAsString == "Capabilities")).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(GroupNode)).IsFalse();
        if (state is "malformed-json" or "invalid-model")
        {
            await Assert.That(session.Closed).IsEqualTo(1);
        }
    }

    [Test]
    public async Task FederationBootstrapRetainsMissingModelReadAndCleanupDiagnostics()
    {
        var failure = new FederationException(FederationErrorCode.NotFound,
            "The selected Model disappeared.", "Original native diagnostic.");
        var cleanup = new IOException("Synthetic close failure.");
        var session = SourceSession(readFailure: failure);
        session.CloseFailure = cleanup;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenSource(session));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(error.Diagnostic).IsEqualTo("Original native diagnostic.");
        await Assert.That(ReferenceEquals(error.InnerException, failure)).IsTrue();
        await Assert.That(ReferenceEquals(failure.Data["OpcUa.FileCloseFailure"], cleanup)).IsTrue();
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model");
    }

    [Test]
    [Arguments(FederationErrorCode.Unavailable)]
    [Arguments(FederationErrorCode.PolicyDenied)]
    [Arguments(FederationErrorCode.IntegrityError)]
    [Arguments(FederationErrorCode.LimitExceeded)]
    [Arguments(FederationErrorCode.InconsistentSnapshot)]
    [Arguments(FederationErrorCode.InvalidPackage)]
    [Arguments(FederationErrorCode.Ambiguous)]
    public async Task FederationBootstrapDoesNotReclassifyModelReadFailure(FederationErrorCode code)
    {
        var failure = new FederationException(code, "Synthetic native failure.", "Retained diagnostic.");
        var session = SourceSession(readFailure: failure);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenSource(session));

        await Assert.That(ReferenceEquals(error, failure)).IsTrue();
        await Assert.That(error!.Diagnostic).IsEqualTo("Retained diagnostic.");
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model");
    }

    [Test]
    public async Task FederationBootstrapDoesNotReclassifyModelReadCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var failure = new OperationCanceledException(cancellation.Token);
        var session = SourceSession(readFailure: failure);

        var error = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await OpenSource(session));

        await Assert.That(ReferenceEquals(error, failure)).IsTrue();
        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task FederationBootstrapRejectsNonRegistryRootBeforeOpeningDocuments()
    {
        var session = SourceSession(isRegistry: false);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenSource(session));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(session.OpenedFiles.Count).IsEqualTo(0);
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("group")]
    [Arguments("resource")]
    [Arguments("group-case")]
    [Arguments("resource-case")]
    [Arguments("document-contract")]
    public async Task FederationBootstrapValidatesEveryModelCollectionBeforeReturningSource(string mismatch)
    {
        const string model = """
            {"groups":{
                "teams":{"singular":"team","resources":{"schemas":{"singular":"schema"}}},
                "departments":{"singular":"department","resources":{"pages":{"singular":"page"}}}
            }}
            """;
        var session = SourceSession(model);
        var groups = new Dictionary<string, NodeId>(StringComparer.Ordinal)
        {
            ["teams"] = new("GroupType", 1),
            ["departments"] = new("DepartmentType", 1)
        };
        var resources = new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
        {
            [("teams", "schemas")] = new(ResourceType, ResourceVersionsType),
            [("departments", "pages")] = new(new NodeId("PageType", 1), new NodeId("PageVersionsType", 1))
        };
        switch (mismatch)
        {
            case "group":
                groups.Remove("departments");
                break;
            case "resource":
                resources.Remove(("departments", "pages"));
                break;
            case "group-case":
                groups["Departments"] = groups["departments"];
                groups.Remove("departments");
                break;
            case "resource-case":
                resources[("departments", "Pages")] = resources[("departments", "pages")];
                resources.Remove(("departments", "pages"));
                break;
            case "document-contract":
                resources[("departments", "pages")] =
                    OpcUaResourceTypeBinding.ForMetadataOnly(new NodeId("PageType", 1));
                break;
        }

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenSource(session, new(groups, resources, AttributesType, GroupCollectionType, ResourceCollectionType)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.BrowsedNodes.Contains(GroupNode)).IsFalse();
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationBootstrapAcceptsCompleteAndEmptyModelMappings(bool emptyModel)
    {
        var groups = new Dictionary<string, NodeId>(StringComparer.Ordinal);
        var resources = new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>();
        if (!emptyModel)
        {
            groups["teams"] = new("GroupType", 1);
            resources[("teams", "schemas")] = new(ResourceType, ResourceVersionsType);
        }
        var session = SourceSession(emptyModel ? """{"groups":{}}""" : TestModel);

        var source = await OpenSource(session, new(groups, resources, AttributesType, GroupCollectionType, ResourceCollectionType));

        await Assert.That(source.Model.Groups.Count).IsEqualTo(emptyModel ? 0 : 1);
        await Assert.That(session.BrowsedNodes.Contains(GroupNode)).IsFalse();
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationDocumentReadUsesDefaultVersionsExternalReference()
    {
        var (session, source) = await OpenExternalReferenceSource();

        var result = await source.ReadAsync(new(FederationOperation.Document,
            "/teams/team-a/schemas/schema-a"));

        await Assert.That(result.SelectedXid)
            .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetProperty("binding").GetString()).IsEqualTo("opcua");
        var externalNodeId = result.ExternalDocument.GetProperty("expandednodeid");
        await Assert.That(externalNodeId.ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(externalNodeId.GetProperty("serverapplicationuri").GetString())
            .IsEqualTo("urn:remote:application");
        await Assert.That(externalNodeId.GetProperty("namespaceuri").GetString())
            .IsEqualTo("urn:remote:namespace");
        await Assert.That(externalNodeId.GetProperty("identifiertype").GetString()).IsEqualTo("Numeric");
        await Assert.That(externalNodeId.GetProperty("identifier").GetUInt32()).IsEqualTo(42u);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    public async Task FederationDocumentReadUsesExactVersionsExternalReference()
    {
        var (_, source) = await OpenExternalReferenceSource();

        var result = await source.ReadAsync(new(FederationOperation.Document,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(result.SelectedXid)
            .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(result.ExternalDocument.GetProperty("expandednodeid")
            .GetProperty("serverapplicationuri").GetString()).IsEqualTo("urn:remote:application");
        await Assert.That(result.ExternalDocument.GetProperty("expandednodeid")
            .GetProperty("identifier").GetUInt32()).IsEqualTo(42u);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationDocumentReadProjectsMappedResourceUrlAsExternalDescriptor(bool exact)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"artifact","hasdocument":true}}}}}""";
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        session.BrowsePages[DefaultVersionNode] = new([new([
            .. session.BrowsePages[DefaultVersionNode].Peek().References, VariableRef("ResourceUrl", "version")
        ])]);
        session.JsonValues["version:ResourceUrl"] =
            Value("\"https://example.test/artifact-v1\"", BuiltInType.String);
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument));

        var result = await source.ReadAsync(new(FederationOperation.Document,
            exact ? "/teams/team-a/schemas/schema-a/versions/v1" : "/teams/team-a/schemas/schema-a"));
        var metadata = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(result.SelectedXid).IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetProperty("kind").GetString()).IsEqualTo("external");
        await Assert.That(result.ExternalDocument.GetProperty("uri").GetString())
            .IsEqualTo("https://example.test/artifact-v1");
        await Assert.That(result.ExternalDocument.TryGetProperty("resourceurl", out _)).IsFalse();
        await Assert.That(metadata.Metadata.GetProperty("entity").GetProperty("artifacturl").GetString())
            .IsEqualTo("https://example.test/artifact-v1");
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    [Arguments(OpcUaResourceUrlKind.DomainDocument)]
    [Arguments(OpcUaResourceUrlKind.ProviderLocator)]
    public async Task FederationDocumentRejectsResourceUrlAndExternalReferenceWithoutSelection(
        OpcUaResourceUrlKind kind)
    {
        var (session, source) = await OpenExternalReferenceSource(_ => new(kind));
        SetResourceUrl(session, DefaultVersionNode, "version",
            kind == OpcUaResourceUrlKind.DomainDocument
                ? "https://documents.example/schema.json"
                : "opc.tcp://provider.example:4840");

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Document,
                "/teams/team-a/schemas/schema-a/versions/v1")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    [Arguments(OpcUaResourceUrlKind.DomainDocument, OpcUaResourceUrlConflictResolution.UseResourceUrl, true)]
    [Arguments(OpcUaResourceUrlKind.DomainDocument, OpcUaResourceUrlConflictResolution.UseExternalReference, false)]
    [Arguments(OpcUaResourceUrlKind.ProviderLocator, OpcUaResourceUrlConflictResolution.UseExternalReference, false)]
    public async Task FederationDocumentUsesDeclaredResourceUrlSelection(
        OpcUaResourceUrlKind kind, OpcUaResourceUrlConflictResolution selection, bool expectUrl)
    {
        var (session, source) = await OpenExternalReferenceSource(_ => new(kind, selection));
        var value = expectUrl || kind == OpcUaResourceUrlKind.DomainDocument
            ? "https://documents.example/schema.json"
            : "opc.tcp://provider.example:4840";
        SetResourceUrl(session, DefaultVersionNode, "version", value);

        var result = await source.ReadAsync(new(FederationOperation.Document,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(result.SelectedXid).IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(result.ExternalDocument.GetProperty("kind").GetString()).IsEqualTo("external");
        if (expectUrl)
        {
            await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(value);
            await Assert.That(result.ExternalDocument.TryGetProperty("expandednodeid", out _)).IsFalse();
        }
        else
        {
            await Assert.That(result.ExternalDocument.GetProperty("expandednodeid").GetProperty("identifier")
                .GetUInt32()).IsEqualTo(42u);
            await Assert.That(result.ExternalDocument.TryGetProperty("uri", out _)).IsFalse();
        }
        await Assert.That(result.ExternalDocument.TryGetProperty("resourceurl", out _)).IsFalse();
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    [Arguments(OpcUaResourceUrlConflictResolution.Reject)]
    [Arguments(OpcUaResourceUrlConflictResolution.UseResourceUrl)]
    [Arguments(OpcUaResourceUrlConflictResolution.UseExternalReference)]
    public async Task FederationMetadataUsesDeclaredDocumentSource(
        OpcUaResourceUrlConflictResolution selection)
    {
        const string url = "https://documents.example/schema.json";
        var (session, source) = await OpenExternalReferenceSource(_ =>
            new(OpcUaResourceUrlKind.DomainDocument, selection));
        SetResourceUrl(session, LogicalResourceNode, "logical", url);
        SetResourceUrl(session, DefaultVersionNode, "version", url);

        foreach (var request in new[]
        {
            new FederationReadRequest(FederationOperation.Entity, "/teams/team-a/schemas/schema-a"),
            new FederationReadRequest(FederationOperation.Entity, "/teams/team-a/schemas/schema-a/versions/v1"),
            new FederationReadRequest(FederationOperation.Collection, "/teams/team-a/schemas/schema-a/versions"),
            new FederationReadRequest(FederationOperation.Collection, "/teams/team-a/schemas")
        })
        {
            if (selection == OpcUaResourceUrlConflictResolution.Reject)
            {
                var error = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadAsync(request));
                await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
                continue;
            }

            var result = await source.ReadAsync(request);
            var version = request.Target switch
            {
                "/teams/team-a/schemas/schema-a" =>
                    result.Metadata.GetProperty("entity").GetProperty("versions").GetProperty("v1"),
                "/teams/team-a/schemas/schema-a/versions/v1" => result.Metadata.GetProperty("entity"),
                "/teams/team-a/schemas/schema-a/versions" => result.Metadata.GetProperty("entities").GetProperty("v1"),
                _ => result.Metadata.GetProperty("entities").GetProperty("schema-a")
                    .GetProperty("versions").GetProperty("v1")
            };
            if (selection == OpcUaResourceUrlConflictResolution.UseResourceUrl)
            {
                await Assert.That(version.GetProperty("schemaurl").GetString()).IsEqualTo(url);
            }
            else
            {
                await Assert.That(version.TryGetProperty("schemaurl", out _)).IsFalse();
            }
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ProducerInlineDoesNotUseAnUnselectedResourceUrl(bool alias, bool exact)
    {
        const string url = "https://documents.example/schema.json";
        var (session, source) = await OpenExternalReferenceSource(_ =>
            new(OpcUaResourceUrlKind.DomainDocument, OpcUaResourceUrlConflictResolution.UseExternalReference));
        RemoveReference(session, LogicalResourceNode, "MetaName");
        AddResourceAncestorId(session, LogicalResourceNode, "logical", "AncestorId");
        AddResourceAncestorId(session, DefaultVersionNode, "version", "AncestorId");
        SetResourceUrl(session, LogicalResourceNode, "logical", url);
        SetResourceUrl(session, DefaultVersionNode, "version", url);
        if (alias) { ConfigureAlias(session, true); }
        var registration = new FederationSourceRegistration("opcua", FederationRepresentation.DocumentView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(source, () => ValueTask.CompletedTask)));
        await using var view = new ProducerRegistryView(source.Model, new Uri("https://view.example/registry"),
            "view", [registration]);
        var path = "/teams/team-a/schemas/" + (alias ? "schema-alias" : "schema-a") +
            (exact ? "/versions/v1" : "");

        var metadata = await view.ReadAsync(RegistryPath.Parse(path + "$details"));
        var document = await view.ReadAsync(RegistryPath.Parse(path));
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await view.ReadAsync(RegistryPath.Parse(path + "$details"), new ProducerViewOptions { Inline = ["schema"] }));

        await Assert.That(metadata.Metadata.TryGetProperty("schemaurl", out _)).IsFalse();
        await Assert.That(document.ExternalDocument.GetProperty("binding").GetString()).IsEqualTo("opcua");
        await Assert.That(document.ExternalDocument.GetProperty("expandednodeid").GetProperty("identifier").GetUInt32())
            .IsEqualTo(42u);
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments("url")]
    [Arguments("reference")]
    [Arguments("reference-added")]
    [Arguments("reference-removed")]
    public async Task FederationMetadataRejectsChangingDocumentSelection(string changed)
    {
        var (session, source) = await OpenExternalReferenceSource(_ =>
            new(OpcUaResourceUrlKind.DomainDocument, OpcUaResourceUrlConflictResolution.UseExternalReference));
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example/first.json");
        var withReference = session.BrowsePages[DefaultVersionNode].Peek().References.ToArray();
        var withoutReference = withReference.Where(reference => reference.BrowseName.Name != "ExternalReference")
            .ToArray();
        if (changed is "reference-added" or "reference-removed")
        {
            session.BrowsePages[DefaultVersionNode] = changed == "reference-added"
                ? new([new(withoutReference), new(withReference)])
                : new([new(withReference), new(withoutReference)]);
        }
        var reads = 0;
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "version:ResourceUrl" && ++reads == 2)
            {
                if (changed == "url")
                {
                    session.JsonValues["version:ResourceUrl"] =
                        Value("\"https://documents.example/second.json\"", BuiltInType.String);
                }
                else if (changed == "reference")
                {
                    session.ExpandedNodeIds["version:ExternalReference"] =
                        new ExpandedNodeId(new NodeId(84u, 2), null, 2u);
                }
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Entity, "/teams/team-a/schemas/schema-a/versions/v1")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task FederationDocumentRejectsResourceUrlThatChangesDuringSelection()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example/first.json");
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument));
        var reads = 0;
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "version:ResourceUrl" && ++reads == 2)
            {
                session.JsonValues["version:ResourceUrl"] =
                    Value("\"https://documents.example/second.json\"", BuiltInType.String);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Document,
                "/teams/team-a/schemas/schema-a/versions/v1")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task FederationDocumentRejectsExternalReferenceThatChangesDuringSelection(int changedRead)
    {
        var (session, source) = await OpenExternalReferenceSource();
        var reads = 0;
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "version:Epoch" && ++reads == changedRead)
            {
                session.ExpandedNodeIds["version:ExternalReference"] =
                    new ExpandedNodeId(new NodeId(84u, 2), null, 2u);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Document,
                "/teams/team-a/schemas/schema-a/versions/v1")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.ExpandedNodeIdReads.Count).IsEqualTo(changedRead);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    public async Task FederationExternalDocumentRejectsDefaultVersionChange()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example/file");
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument));
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "version:ResourceUrl")
            {
                session.JsonValues["logical:VersionId"] = Value("\"v2\"", BuiltInType.String);
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Document, "/teams/team-a/schemas/schema-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    public async Task ReaderRejectsProviderLocatorChangeWhileReadingLocalDocument()
    {
        var session = new FakeSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        SetResourceUrl(session, DefaultVersionNode, "version", "opc.tcp://first.example:4840");
        var reader = await ModelReader(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.ProviderLocator));
        session.Chunks.AddRange([new byte[] { 1 }, Array.Empty<byte>()]);
        session.AfterRead = () => session.JsonValues["version:ResourceUrl"] =
            Value("\"opc.tcp://second.example:4840\"", BuiltInType.String);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a",
                "schemas", "schema-a", ResourceType, "v1", ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.ClosedFiles.Contains(DefaultVersionNode)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnreadableFileDoesNotConvertProviderLocationIntoDocumentRedirect(bool provider)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([GroupPropertiesPage(), ResourceReferencePage()]);
        if (provider)
        {
            SetResourceUrl(session, DefaultVersionNode, "version", "opc.tcp://provider.example:4840");
        }
        var source = await OpenSource(session, resourceUrlMapping: _ => new(OpcUaResourceUrlKind.ProviderLocator));
        var native = new ServiceResultException(StatusCodes.BadNotReadable);
        session.AfterOpen = () => throw new FederationException(FederationErrorCode.Unavailable, "Open failed.",
            innerException: native);
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Document, "/teams/team-a/schemas/schema-a/versions/v1")));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(failure.InnerException).IsSameReferenceAs(native);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities|schema-a-default-v1");
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationDocumentDoesNotTreatProviderResourceUrlAsExternalDocument()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([GroupPropertiesPage(), ResourceReferencePage()]);
        SetResourceUrl(session, DefaultVersionNode, "version", "opc.tcp://provider.example:4840");
        var expected = new byte[] { 1, 2, 3 };
        session.Chunks.AddRange([expected, Array.Empty<byte>()]);
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.ProviderLocator));

        var result = await source.ReadAsync(new(FederationOperation.Document,
            "/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(result.ExternalDocument.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.Document!.Length).IsEqualTo(expected.Length);
        using var stream = result.Document.OpenRead();
        var actual = new byte[expected.Length];
        await stream.ReadExactlyAsync(actual);
        await Assert.That(actual).IsEquivalentTo(expected, EqualityComparer<byte>.Default);
        await Assert.That(session.LastOpenedFile).IsEqualTo(DefaultVersionNode);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MappedResourceUrlCanBeAcquiredThroughAuthorizedApiResolver(bool relative)
    {
        const string model =
            """{"groups":{"teams":{"singular":"apigroup","resources":{"schemas":{"singular":"api","hasdocument":true}}}}}""";
        const string expectedUri = "https://documents.example/contracts/schema.json";
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        SetResourceUrl(session, DefaultVersionNode, "version",
            relative ? "schema.json" : expectedUri);
        session.JsonValues["version:Format"] = Value("\"openapi/3.1\"", BuiltInType.String);
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument, RelativeBase:
                relative ? new Uri("https://documents.example/contracts/") : null));
        var calls = new List<Uri>();
        byte[] expected = [1, 2, 3];

        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source,
            "/teams/team-a/schemas/schema-a/versions/v1", resolveExternal: (uri, cancellationToken) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<FederationDocument?>(
                    new(expected, "application/json", documentOrigin: uri.AbsoluteUri));
            });

        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0].AbsoluteUri).IsEqualTo(expectedUri);
        await Assert.That(acquired.VersionXid).IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(acquired.Document.Origin).IsEqualTo(expectedUri);
        using var stream = acquired.Document.OpenRead();
        var actual = new byte[expected.Length];
        await stream.ReadExactlyAsync(actual);
        await Assert.That(actual).IsEquivalentTo(expected, EqualityComparer<byte>.Default);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    [Arguments("/schema.json", "https://documents.example/schema.json")]
    [Arguments("//mirror.example/schema.json", "https://mirror.example/schema.json")]
    public async Task MappedApiDocumentReferencesUseTheDeclaredBaseForAuthorizedAcquisition(
        string reference, string expectedUri)
    {
        const string model =
            """{"groups":{"teams":{"singular":"apigroup","resources":{"schemas":{"singular":"api","hasdocument":true}}}}}""";
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        SetResourceUrl(session, DefaultVersionNode, "version", reference);
        session.JsonValues["version:Format"] = Value("\"openapi/3.1\"", BuiltInType.String);
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument,
                RelativeBase: new Uri("https://documents.example/contracts/")));
        var calls = new List<Uri>();

        var result = await ApiRegistryDocumentAcquirer.AcquireAsync(source,
            "/teams/team-a/schemas/schema-a/versions/v1", resolveExternal: (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<FederationDocument?>(
                    new([1, 2, 3], "application/json", documentOrigin: uri.AbsoluteUri));
            });

        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0].AbsoluteUri).IsEqualTo(expectedUri);
        await Assert.That(result.VersionXid).IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    public async Task UnrepresentableMappedApiDocumentUrlIsNotDispatched()
    {
        const string model =
            """{"groups":{"teams":{"singular":"apigroup","resources":{"schemas":{"singular":"api","hasdocument":true}}}}}""";
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        SetResourceUrl(session, DefaultVersionNode, "version", "https://documents.example:65536/schema.json");
        session.JsonValues["version:Format"] = Value("\"openapi/3.1\"", BuiltInType.String);
        var source = await OpenSource(session, resourceUrlMapping: _ =>
            new(OpcUaResourceUrlKind.DomainDocument));
        var calls = 0;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source,
                "/teams/team-a/schemas/schema-a/versions/v1", resolveExternal: (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<FederationDocument?>(null);
                }));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(session.Opened).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationDocumentReadReturnsExactLocalVersionBytes(bool exact)
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","hasdocument":true}}}}}""";
        byte[] expected = [0x00, 0x7f, 0x80, 0xff];
        var session = SourceSession(model);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([GroupPropertiesPage(), ResourceReferencePage()]);
        session.Chunks.AddRange([expected, Array.Empty<byte>()]);
        var source = await OpenSource(session);

        var result = await source.ReadAsync(new(FederationOperation.Document,
            exact ? "/teams/team-a/schemas/schema-a/versions/v1" : "/teams/team-a/schemas/schema-a"));

        await Assert.That(result.SelectedXid)
            .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(result.Document!.Length).IsEqualTo(expected.Length);
        await Assert.That(result.Document.ContentType).IsEqualTo("application/json");
        using var stream = result.Document.OpenRead();
        var actual = new byte[expected.Length];
        await stream.ReadExactlyAsync(actual);
        await Assert.That(actual).IsEquivalentTo(expected, EqualityComparer<byte>.Default);
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|schema-a-default-v1");
        await Assert.That(session.JsonValueReads.Count(node => node.IdentifierAsString == "version:Epoch"))
            .IsEqualTo(4);
    }

    [Test]
    [Arguments(false, "Epoch")]
    [Arguments(true, "Epoch")]
    [Arguments(false, "Name")]
    [Arguments(true, "Name")]
    [Arguments(false, "ContentType")]
    [Arguments(true, "ContentType")]
    [Arguments(false, "Format")]
    [Arguments(true, "Format")]
    [Arguments(false, "ModifiedAt")]
    [Arguments(true, "ModifiedAt")]
    public async Task FederationDocumentReadRejectsSelectedVersionChangesBeforeReturningBytes(
        bool exact, string property)
    {
        foreach (var phase in new[] { "chunk", "eof", "close" })
        {
            var session = SourceSession();
            ConfigureResourceAddressSpace(session);
            session.BrowsePages[GroupNode] = new([GroupPropertiesPage(), ResourceReferencePage()]);
            session.Chunks.AddRange([new byte[] { 1, 2 }, Array.Empty<byte>()]);
            var source = await OpenSource(session);
            var changed = property switch
            {
                "Epoch" => Value("5", BuiltInType.UInt32),
                "Name" => Value("\"updated name\"", BuiltInType.String),
                "ContentType" => Value("\"application/octet-stream\"", BuiltInType.String),
                "Format" => Value("\"binary\"", BuiltInType.String),
                _ => Value("\"2026-01-02T00:00:00Z\"", BuiltInType.DateTime)
            };
            var reads = 0;
            session.AfterRead = () =>
            {
                reads++;
                if (phase == "chunk" && reads == 1 || phase == "eof" && reads == 2)
                {
                    session.JsonValues["version:" + property] = changed;
                }
            };
            session.AfterClose = () =>
            {
                if (phase == "close")
                {
                    session.JsonValues["version:" + property] = changed;
                }
            };

            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await source.ReadAsync(new(FederationOperation.Document, exact
                    ? "/teams/team-a/schemas/schema-a/versions/v1" : "/teams/team-a/schemas/schema-a")));

            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(failure.Message).IsEqualTo("The selected Version changed while reading its document.");
            await Assert.That(reads).IsEqualTo(2);
            await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|schema-a-default-v1");
            await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        }
    }

    [Test]
    [Arguments(false, "MetaEpoch")]
    [Arguments(true, "MetaEpoch")]
    [Arguments(false, "VersionId")]
    [Arguments(true, "VersionId")]
    public async Task FederationDocumentReadRechecksDefaultMetaOnlyForDefaultSelection(bool exact, string property)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([GroupPropertiesPage(), ResourceReferencePage()]);
        session.Chunks.AddRange([new byte[] { 1, 2 }, Array.Empty<byte>()]);
        var source = await OpenSource(session);
        session.AfterClose = () => session.JsonValues["logical:" + property] = property == "MetaEpoch"
            ? Value("4", BuiltInType.UInt32) : Value("\"v2\"", BuiltInType.String);

        if (exact)
        {
            var result = await source.ReadAsync(new(FederationOperation.Document,
                "/teams/team-a/schemas/schema-a/versions/v1"));
            await Assert.That(result.SelectedXid).IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
            await Assert.That(result.Document!.Length).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await source.ReadAsync(new(FederationOperation.Document, "/teams/team-a/schemas/schema-a")));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(failure.Message).IsEqualTo(
                "Resource Meta changed while selecting and reading the default Version document.");
        }
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|schema-a-default-v1");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task FederationDocumentReadPreservesVersionRecheckFailureOrCancellation(bool exact, bool cancelled)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([GroupPropertiesPage(), ResourceReferencePage()]);
        session.Chunks.AddRange([new byte[] { 1, 2 }, Array.Empty<byte>()]);
        var source = await OpenSource(session);
        using var cancellation = new CancellationTokenSource();
        var native = new ServiceResultException(StatusCodes.BadNoCommunication);
        var failure = new FederationException(FederationErrorCode.Unavailable, "Version recheck failed.",
            innerException: native);
        var attempted = false;
        session.AfterClose = () => session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == "version:Epoch")
            {
                attempted = true;
                if (cancelled)
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(cancellation.Token);
                }
                throw failure;
            }
        };
        var request = new FederationReadRequest(FederationOperation.Document, exact
            ? "/teams/team-a/schemas/schema-a/versions/v1" : "/teams/team-a/schemas/schema-a");
        if (cancelled)
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await source.ReadAsync(request, cancellation.Token));
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await source.ReadAsync(request, cancellation.Token));
            await Assert.That(ReferenceEquals(error, failure)).IsTrue();
            await Assert.That(ReferenceEquals(error!.InnerException, native)).IsTrue();
        }
        await Assert.That(attempted).IsTrue();
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|schema-a-default-v1");
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    [Arguments(false, "close")]
    [Arguments(true, "close")]
    [Arguments(false, "version")]
    [Arguments(true, "version")]
    [Arguments(false, "meta")]
    public async Task FederationDocumentReadDoesNotReturnBytesAfterCancellationDuringCaptureRechecks(
        bool exact, string phase)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([GroupPropertiesPage(), ResourceReferencePage()]);
        session.Chunks.AddRange([new byte[] { 1, 2 }, Array.Empty<byte>()]);
        var source = await OpenSource(session);
        using var cancellation = new CancellationTokenSource();
        session.AfterClose = () =>
        {
            if (phase == "close")
            {
                cancellation.Cancel();
            }
            else
            {
                session.BeforeJsonRead = node =>
                {
                    if (node.IdentifierAsString == (phase == "version" ? "version:ContentType" : "logical:MetaEpoch"))
                    {
                        cancellation.Cancel();
                    }
                };
            }
        };

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await source.ReadAsync(new(FederationOperation.Document, exact
                ? "/teams/team-a/schemas/schema-a/versions/v1" : "/teams/team-a/schemas/schema-a"),
                cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|schema-a-default-v1");
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        if (phase == "close")
        {
            await Assert.That(session.JsonValueReads.Count(node => node.IdentifierAsString == "version:Epoch"))
                .IsEqualTo(3);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task FederationDocumentReadDoesNotMaskFileReadOrCloseFailureWithVersionRecheck(
        bool exact, bool closeFailure)
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([GroupPropertiesPage(), ResourceReferencePage()]);
        session.Chunks.AddRange([new byte[] { 1, 2 }, Array.Empty<byte>()]);
        var source = await OpenSource(session);
        var original = new FederationException(FederationErrorCode.Unavailable, "File operation failed.");
        if (closeFailure)
        {
            session.CloseFailure = original;
        }
        else
        {
            session.ReadFailure = original;
        }

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Document, exact
                ? "/teams/team-a/schemas/schema-a/versions/v1" : "/teams/team-a/schemas/schema-a")));

        await Assert.That(ReferenceEquals(error, original)).IsTrue();
        await Assert.That(session.JsonValueReads.Count(node => node.IdentifierAsString == "version:Epoch"))
            .IsEqualTo(3);
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|schema-a-default-v1");
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SourceDirectedPinnedFederationRejectsRetargetingBeforeProviderSelection(bool changed)
    {
        var (session, source) = await OpenExternalReferenceSource();
        AddSourceOrigin(session, new("urn:approved-origin", "", ExpandedNodeId.Null));
        var identity = session.ExternalNodeIdMappings[session.ExpandedNodeIds["logical:ExternalReference"]];
        var origin = OpcUaRegistryOrigin.Stable("urn:approved-origin");
        var pin = new OpcUaFederationSourcePin(origin, "/remote/g1/artifacts/r1",
            OpcUaExternalTargetRole.LogicalResource, changed
                ? new(identity.ServerApplicationUri, identity.NamespaceUri, IdType.Numeric, 99u) : identity);
        var calls = 0;
        var unavailable = new FederationException(FederationErrorCode.Unavailable, "Provider is unavailable.");

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ResolvePinnedExternalResourceAsync("/teams/team-a/schemas/schema-a",
                new NodeId("RegistryOriginDataType", 1), OpcUaFederationSourcePin.Parse(pin.Serialize()), origin,
                (_, _, _) =>
                {
                    calls++;
                    return ValueTask.FromException<IOpcUaTrustedProviderLease>(unavailable);
                }, _ => true));

        await Assert.That(error!.Code).IsEqualTo(changed ? FederationErrorCode.PolicyDenied :
            FederationErrorCode.Unavailable);
        await Assert.That(calls).IsEqualTo(changed ? 0 : 1);
        await Assert.That(session.ExpandedNodeIdReads.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SourceDirectedFederationReadsLogicalOriginAndSelectedReferenceBeforeProvider(
        bool exactVersion, bool stableOrigin)
    {
        var (session, source) = await OpenExternalReferenceSource();
        var expected = session.ExternalNodeIdMappings[session.ExpandedNodeIds[
            exactVersion ? "version:ExternalReference" : "logical:ExternalReference"]];
        var root = new ExpandedNodeId(new NodeId("RemoteRegistry", 2), null, 2u);
        var trustedOrigin = stableOrigin ? OpcUaRegistryOrigin.Stable("urn:approved-origin") :
            OpcUaRegistryOrigin.Application(new(expected.ServerApplicationUri, "urn:origin:root",
                IdType.String, "RemoteRegistry"));
        AddSourceOrigin(session, stableOrigin
            ? new("urn:approved-origin", "", ExpandedNodeId.Null)
            : new("", expected.ServerApplicationUri, root));
        session.ExternalNodeIdMappings[root] = trustedOrigin.RegistryRoot ??
            new(expected.ServerApplicationUri, "urn:origin:root", IdType.String, "RemoteRegistry");
        var failure = new FederationException(FederationErrorCode.Unavailable, "Provider intentionally unavailable.");
        OpcUaRegistryOrigin? receivedOrigin = null;
        OpcUaExternalNodeId? receivedTarget = null;
        var calls = 0;
        var xid = "/teams/team-a/schemas/schema-a" + (exactVersion ? "/versions/v1" : "");

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ResolveExternalResourceAsync(xid, new NodeId("RegistryOriginDataType", 1),
                trustedOrigin, (origin, target, _) =>
                {
                    calls++;
                    receivedOrigin = origin;
                    receivedTarget = target;
                    return ValueTask.FromException<IOpcUaTrustedProviderLease>(failure);
                }, _ => true, exactVersion ? OpcUaExternalTargetRole.ExactVersion :
                    OpcUaExternalTargetRole.LogicalResource));

        await Assert.That(ReferenceEquals(error, failure)).IsTrue();
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(ReferenceEquals(receivedOrigin, trustedOrigin)).IsTrue();
        await Assert.That(ReferenceEquals(receivedTarget, expected)).IsTrue();
        await Assert.That(session.OriginReads.Single().Variable).IsEqualTo(new NodeId("logical:OriginRegistry", 1));
        await Assert.That(session.ExpandedNodeIdReads.Single()).IsEqualTo(
            new NodeId(exactVersion ? "version:ExternalReference" : "logical:ExternalReference", 1));
        if (!exactVersion)
        {
            await Assert.That(session.BrowsedNodes.Contains(VersionsNode)).IsFalse();
            await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SourceDirectedFederationRejectsSessionReplacementBeforeProviderSelection(bool duringMapping)
    {
        var (session, source) = await OpenExternalReferenceSource(sessionIdentity: new NodeId("original", 1));
        AddSourceOrigin(session, new("urn:approved-origin", "", ExpandedNodeId.Null));
        var replacement = new NodeId("replacement", 1);
        if (duringMapping)
        {
            session.BeforeMapExternalNodeId = () => session.SessionIdentity = replacement;
        }
        else
        {
            session.SessionIdentity = replacement;
        }
        var calls = 0;

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ResolveExternalResourceAsync("/teams/team-a/schemas/schema-a",
                new NodeId("RegistryOriginDataType", 1), OpcUaRegistryOrigin.Stable("urn:approved-origin"),
                (_, _, _) =>
                {
                    calls++;
                    throw new InvalidOperationException("The replacement Session selected a provider.");
                }, _ => true, OpcUaExternalTargetRole.LogicalResource));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(session.ExpandedNodeIdReads.Count).IsEqualTo(duringMapping ? 1 : 0);
    }

    [Test]
    public async Task SourceDirectedFederationDisposesTargetWhenSourceSessionChangesDuringAcquisition()
    {
        var fixture = CreateResolverFixture();
        var (session, source) = await OpenExternalReferenceSource(sessionIdentity: new NodeId("original", 1));
        AddSourceOrigin(session, new("urn:approved-origin", "", ExpandedNodeId.Null));
        session.ExternalNodeIdMappings[session.ExpandedNodeIds["logical:ExternalReference"]] = fixture.Identity;

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ResolveExternalResourceAsync("/teams/team-a/schemas/schema-a",
                new NodeId("RegistryOriginDataType", 1), OpcUaRegistryOrigin.Stable("urn:approved-origin"),
                (_, _, _) =>
                {
                    session.SessionIdentity = new NodeId("replacement", 1);
                    return ValueTask.FromResult<IOpcUaTrustedProviderLease>(fixture.Lease);
                }, _ => true, OpcUaExternalTargetRole.LogicalResource));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("absent")]
    [Arguments("mixed")]
    [Arguments("unapproved")]
    public async Task SourceDirectedFederationRejectsOriginBeforeReferenceReadOrProviderSelection(string state)
    {
        var (session, source) = await OpenExternalReferenceSource();
        if (state != "absent")
        {
            AddSourceOrigin(session, new("urn:source-origin", state == "mixed" ? "urn:server" : "",
                ExpandedNodeId.Null));
        }
        var calls = 0;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ResolveExternalResourceAsync("/teams/team-a/schemas/schema-a",
                new NodeId("RegistryOriginDataType", 1), OpcUaRegistryOrigin.Stable("urn:approved-origin"),
                (_, _, _) =>
                {
                    calls++;
                    throw new InvalidOperationException("The rejected source origin acquired a provider.");
                }, _ => true, OpcUaExternalTargetRole.LogicalResource));

        await Assert.That(error!.Code).IsEqualTo(state == "unapproved" ? FederationErrorCode.PolicyDenied :
            FederationErrorCode.InvalidPackage);
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(session.ExpandedNodeIdReads.Count).IsEqualTo(0);
        await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SourceDirectedFederationDoesNotSubstituteAnotherRoleWhenSelectedReferenceIsAbsent(
        bool exactVersion)
    {
        var (session, source) = await OpenExternalReferenceSource();
        AddSourceOrigin(session, new("urn:approved-origin", "", ExpandedNodeId.Null));
        var selected = exactVersion ? DefaultVersionNode : LogicalResourceNode;
        session.BrowsePages[selected] = new([new(session.BrowsePages[selected].Peek().References
            .Where(reference => reference.BrowseName.Name != "ExternalReference").ToArray())]);
        var calls = 0;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ResolveExternalResourceAsync(
                "/teams/team-a/schemas/schema-a" + (exactVersion ? "/versions/v1" : ""),
                new NodeId("RegistryOriginDataType", 1), OpcUaRegistryOrigin.Stable("urn:approved-origin"),
                (_, _, _) =>
                {
                    calls++;
                    throw new InvalidOperationException("The absent reference selected a provider.");
                }, _ => true, exactVersion ? OpcUaExternalTargetRole.ExactVersion :
                    OpcUaExternalTargetRole.LogicalResource));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(session.ExpandedNodeIdReads.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(0);
        if (!exactVersion)
        {
            await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
        }
    }

    [Test]
    [Arguments("cancelled")]
    [Arguments("role")]
    [Arguments("source-role")]
    public async Task SourceDirectedFederationRejectsCancelledOrInvalidRequestsBeforeSourceReads(string state)
    {
        var (session, source) = await OpenExternalReferenceSource();
        var before = session.BrowsedNodes.Count;
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        if (state == "cancelled")
        {
            cancellation.Cancel();
        }
        ValueTask<OpcUaResolvedExternalResource> Resolve() => source.ResolveExternalResourceAsync(
            "/teams/team-a/schemas/schema-a", new NodeId("RegistryOriginDataType", 1),
            OpcUaRegistryOrigin.Stable("urn:approved"), (_, _, _) =>
            {
                calls++;
                throw new InvalidOperationException("The rejected source request acquired a provider.");
            }, _ => true, state == "role" ? (OpcUaExternalTargetRole)99 :
                state == "source-role" ? OpcUaExternalTargetRole.ExactVersion : OpcUaExternalTargetRole.LogicalResource,
            cancellation.Token);

        if (state == "cancelled")
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(async () => await Resolve());
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else if (state == "role")
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await Resolve());
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () => await Resolve());
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(before);
        await Assert.That(session.OriginReads.Count).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(0);
    }

    private static void AddSourceOrigin(FakeSession session, OpcUaRegistryOriginValue value)
    {
        session.OriginValue = value;
        session.BrowsePages[LogicalResourceNode] = new([new([
            .. session.BrowsePages[LogicalResourceNode].Peek().References,
            VariableRef("OriginRegistry", "logical")
        ])]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OriginRegistryIsReadFromLogicalResourceWithoutSelectingItsDefaultVersion(bool stable)
    {
        var (session, reader) = await OriginReader();
        var root = stable ? ExpandedNodeId.Null : new ExpandedNodeId(new NodeId("RemoteRegistry", 2), null, 2u);
        session.OriginValue = new(stable ? "urn:Origin:Exact%2f" : "", stable ? "" : "urn:remote", root);
        var originType = new NodeId("RegistryOriginDataType", 1);

        var origin = await reader.ReadOriginRegistryAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
            ResourceType, originType);

        await Assert.That(ReferenceEquals(origin, session.OriginValue)).IsTrue();
        await Assert.That(session.OriginReads.Count).IsEqualTo(1);
        await Assert.That(session.OriginReads[0]).IsEqualTo((new NodeId("logical:OriginRegistry", 1), originType));
        await Assert.That(session.BrowsedNodes.Contains(VersionsNode)).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
        await Assert.That(session.OpenedFiles.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("absent")]
    [Arguments("object")]
    [Arguments("duplicate")]
    public async Task OriginRegistryRequiresOneLogicalResourceVariable(string state)
    {
        var (session, reader) = await OriginReader(state);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadOriginRegistryAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, new NodeId("RegistryOriginDataType", 1)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.OriginReads.Count).IsEqualTo(0);
        await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OriginRegistryIgnoresSameNamedDataVariable(bool hasProperty)
    {
        var (session, reader) = await OriginReader(hasProperty ? "valid" : "absent");
        session.OriginValue = new("urn:origin", "", ExpandedNodeId.Null);
        var references = session.BrowsePages[LogicalResourceNode].Peek().References;
        session.BrowsePages[LogicalResourceNode] = new([new([
            DataVariableRef("OriginRegistry", "data"), .. references
        ])]);
        var originType = new NodeId("RegistryOriginDataType", 1);

        if (hasProperty)
        {
            var origin = await reader.ReadOriginRegistryAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, originType);
            await Assert.That(ReferenceEquals(origin, session.OriginValue)).IsTrue();
            await Assert.That(session.OriginReads.Single().Variable)
                .IsEqualTo(new NodeId("logical:OriginRegistry", 1));
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadOriginRegistryAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, originType));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(session.OriginReads.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(false, false, true)]
    [Arguments(true, true, false)]
    [Arguments(true, false, true)]
    [Arguments(true, true, true)]
    public async Task OriginRegistryRejectsMixedAndIncompleteAuthoritativeForms(
        bool hasOrigin, bool hasServer, bool hasRoot)
    {
        var (session, reader) = await OriginReader();
        session.OriginValue = new(hasOrigin ? "urn:origin" : "", hasServer ? "urn:server" : "",
            hasRoot ? new ExpandedNodeId("Registry", "urn:registry") : ExpandedNodeId.Null);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadOriginRegistryAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, new NodeId("RegistryOriginDataType", 1)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.OriginReads.Count).IsEqualTo(1);
    }

    private static async ValueTask<(FakeSession Session, OpcUaRegistryReader Reader)> OriginReader(string state = "valid")
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        var properties = session.BrowsePages[LogicalResourceNode].Peek().References.ToList();
        if (state != "absent")
        {
            properties.Add(state == "object"
                ? new(new NodeId("logical:OriginRegistry", 1), new QualifiedName("OriginRegistry", 1), NodeClass.Object)
                : VariableRef("OriginRegistry", "logical"));
        }
        if (state == "duplicate")
        {
            properties.Add(VariableRef("OriginRegistry", "logical"));
        }
        session.BrowsePages[LogicalResourceNode] = new([new(properties)]);
        return (session, reader);
    }

    [Test]
    public async Task ExternalReferenceIsMappedToUriIdentitySeparateFromResourceUrl()
    {
        var resourceType = new NodeId("ResourceType", 1);
        var reference = new ExpandedNodeId("resource", 0, "urn:xregistry", 1u);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["Name"] = Value("\"Schema A\"", BuiltInType.String),
                ["CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime)
            },
            ExpandedNodeIds = { ["ExternalReference"] = reference },
            ExternalNodeIdMappings =
            {
                [reference] = new("urn:remote:application", "urn:xregistry", IdType.String, "resource")
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, resourceType)]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId"), VariableRef("Xid"), VariableRef("Name"),
            VariableRef("CreatedAt"), VariableRef("ModifiedAt"), VariableRef("ExternalReference")
        ]));

        var actual = await reader.ReadExternalNodeIdAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", resourceType);

        var identity = actual!;
        await Assert.That(identity.ServerApplicationUri).IsEqualTo("urn:remote:application");
        await Assert.That(identity.NamespaceUri).IsEqualTo("urn:xregistry");
        await Assert.That(identity.IdentifierType).IsEqualTo(IdType.String);
        await Assert.That(identity.Identifier).IsEqualTo("resource");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExternalReferenceIgnoresSameNamedDataVariable(bool hasProperty)
    {
        var reference = new ExpandedNodeId("resource", 0, "urn:xregistry", 1u);
        var session = new FakeSession { ExpandedNodeIds = { ["logical:ExternalReference"] = reference } };
        var reader = await ModelReader(session);
        ConfigureResourceAddressSpace(session, hasExternalReference: hasProperty);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        var references = session.BrowsePages[LogicalResourceNode].Peek().References;
        session.BrowsePages[LogicalResourceNode] = new([new([
            DataVariableRef("ExternalReference", "data"), .. references
        ])]);

        var result = await reader.ReadExternalReferenceAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);

        if (hasProperty)
        {
            await Assert.That(result).IsEqualTo((ExpandedNodeId?)reference);
            await Assert.That(session.ExpandedNodeIdReads.Single())
                .IsEqualTo(new NodeId("logical:ExternalReference", 1));
        }
        else
        {
            await Assert.That(result).IsNull();
            await Assert.That(session.ExpandedNodeIdReads.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ReaderExplicitVersionRequiresExactTypedMatchingChild()
    {
        var exactSession = new FakeSession
        {
            JsonValues =
            {
                ["v2:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["v2:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["v2:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v2\"", BuiltInType.String),
                ["v2:Epoch"] = Value("52", BuiltInType.UInt32),
                ["v2:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["v2:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["v2:Name"] = Value("\"Schema A v2\"", BuiltInType.String)
            }
        };
        var exactReader = await ModelReader(exactSession);
        exactSession.Pages.Enqueue(new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType),
            TypedObjectRef("v2", new NodeId("group-decoy-v2", 1), ResourceType)
        ]));
        exactSession.Pages.Enqueue(new([TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)]));
        exactSession.Pages.Enqueue(new([
            TypedObjectRef("wrong-type", new NodeId("wrong-version", 1), new NodeId("OtherType", 1)),
            TypedObjectRef("v2", VersionTwoNode, ResourceType)
        ]));
        exactSession.Pages.Enqueue(new([
            VariableRef("ResourceId", "v2"), VariableRef("VersionId", "v2"),
            VariableRef("Xid", "v2"), VariableRef("Epoch", "v2"),
            VariableRef("Name", "v2"), VariableRef("CreatedAt", "v2"),
            VariableRef("ModifiedAt", "v2")
        ]));

        var resource = await exactReader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType);

        await Assert.That(resource.GetProperty("versionid").GetString()).IsEqualTo("v2");
        await Assert.That(resource.GetProperty("epoch").GetUInt32()).IsEqualTo(52u);
        await Assert.That(NodeIdTrace(exactSession.BrowsedNodes)).IsEqualTo(
            "Model|Model|group-team-a|logical-schema-a|schema-a-versions|schema-a-v2");
    }

    [Test]
    public async Task ExplicitVersionPropertiesIncludeModelledTypedExtensionAttributes()
    {
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","attributes":{"policy":{"type":"object","attributes":{"enabled":"boolean","mode":{"type":"string","enum":["strict","relaxed"]}}}}}}}}}""";
        var session = new FakeSession
        {
            JsonValues =
            {
                ["v2:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["v2:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["v2:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v2\"", BuiltInType.String),
                ["v2:Epoch"] = Value("52", BuiltInType.UInt32),
                ["v2:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["v2:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["v2:Name"] = Value("\"Schema A v2\"", BuiltInType.String),
                ["v2:Policy"] = Value(
                    """{"Enabled":true,"Mode":"strict"}""",
                    BuiltInType.ExtensionObject, "VendorPolicyDataType")
            }
        };
        var reader = await ModelReader(session, model);
        session.Pages.Enqueue(new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType),
            TypedObjectRef("v2", new NodeId("group-decoy-v2", 1), ResourceType)
        ]));
        session.Pages.Enqueue(new([TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)]));
        session.Pages.Enqueue(new([TypedObjectRef("v2", VersionTwoNode, ResourceType)]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "v2"), VariableRef("VersionId", "v2"),
            VariableRef("Xid", "v2"), VariableRef("Epoch", "v2"),
            VariableRef("CreatedAt", "v2"), VariableRef("ModifiedAt", "v2"),
            VariableRef("Name", "v2"),
            VariableRef("Policy", "v2")
        ]));
        session.Pages.Enqueue(new([VariableRef("Policy", "v2")]));

        var resource = await reader.ReadResourcePropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2",
            ResourceVersionsType);

        await Assert.That(resource.GetProperty("policy").GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(resource.GetProperty("policy").GetProperty("mode").GetString()).IsEqualTo("strict");
    }

    [Test]
    [Arguments("mismatched-id")]
    [Arguments("wrong-type")]
    [Arguments("missing")]
    public async Task ReaderExplicitVersionRejectsInvalidChildWithoutUsingGroupSibling(string scenario)
    {
        var hasMatchingTypeChild = scenario == "mismatched-id";
        var expectedCode = hasMatchingTypeChild
            ? FederationErrorCode.InvalidPackage : FederationErrorCode.NotFound;
        var page = scenario switch
        {
            "mismatched-id" => new OpcUaBrowsePage([TypedObjectRef("v2", VersionTwoNode, ResourceType)]),
            "wrong-type" => new OpcUaBrowsePage([
                TypedObjectRef("v2", new NodeId("wrong-version", 1), new NodeId("OtherType", 1))]),
            _ => new OpcUaBrowsePage([])
        };
        {
            var session = new FakeSession
            {
                JsonValues =
                {
                    ["v2:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                    ["v2:VersionId"] = Value("\"v1\"", BuiltInType.String),
                    ["v2:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v1\"", BuiltInType.String),
                    ["v2:Epoch"] = Value("51", BuiltInType.UInt32),
                    ["v2:Name"] = Value("\"Schema A mismatched version\"", BuiltInType.String),
                    ["v2:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                    ["v2:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime)
                }
            };
            var reader = await ModelReader(session);
            session.Pages.Enqueue(new([
                TypedObjectRef("schema-a", LogicalResourceNode, ResourceType),
                TypedObjectRef("v2", new NodeId("group-decoy-v2", 1), ResourceType)
            ]));
            session.Pages.Enqueue(new([TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)]));
            session.Pages.Enqueue(page);
            if (hasMatchingTypeChild)
            {
                session.Pages.Enqueue(new([
                    VariableRef("ResourceId", "v2"), VariableRef("VersionId", "v2"),
                    VariableRef("Xid", "v2"), VariableRef("Epoch", "v2"),
                    VariableRef("Name", "v2"), VariableRef("CreatedAt", "v2"),
                    VariableRef("ModifiedAt", "v2")
                ]));
            }

            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadResourcePropertiesAsync(
                    GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2",
                    ResourceVersionsType));

            await Assert.That(error!.Code).IsEqualTo(expectedCode);
            await Assert.That(NodeIdTrace(session.BrowsedNodes)).IsEqualTo(
                hasMatchingTypeChild
                    ? "Model|Model|group-team-a|logical-schema-a|schema-a-versions|schema-a-v2"
                    : "Model|Model|group-team-a|logical-schema-a|schema-a-versions");
            await Assert.That(session.Opened).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ReaderResourceCollectionEnumeratesLogicalResourcesOnly()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["logical-a:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical-a:VersionId"] = Value("\"v1\"", BuiltInType.String),
                ["logical-a:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["logical-a:Epoch"] = Value("4", BuiltInType.UInt32),
                ["logical-a:Name"] = Value("\"Schema A default\"", BuiltInType.String),
                ["logical-a:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["logical-a:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["logical-b:ResourceId"] = Value("\"schema-b\"", BuiltInType.String),
                ["logical-b:VersionId"] = Value("\"v3\"", BuiltInType.String),
                ["logical-b:Xid"] = Value("\"/teams/team-a/schemas/schema-b\"", BuiltInType.String),
                ["logical-b:Epoch"] = Value("8", BuiltInType.UInt32),
                ["logical-b:Name"] = Value("\"Schema B default\"", BuiltInType.String),
                ["logical-b:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["logical-b:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType),
            TypedObjectRef("schema-b", new NodeId("logical-schema-b", 1), ResourceType)
        ]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "logical-a"), VariableRef("VersionId", "logical-a"),
            VariableRef("Xid", "logical-a"), VariableRef("Epoch", "logical-a"),
            VariableRef("Name", "logical-a"), VariableRef("CreatedAt", "logical-a"),
            VariableRef("ModifiedAt", "logical-a")
        ]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "logical-b"), VariableRef("VersionId", "logical-b"),
            VariableRef("Xid", "logical-b"), VariableRef("Epoch", "logical-b"),
            VariableRef("Name", "logical-b"), VariableRef("CreatedAt", "logical-b"),
            VariableRef("ModifiedAt", "logical-b")
        ]));

        var resources = await reader.ReadResourceCollectionAsync(
            GroupNode, "/teams/team-a", "schemas", ResourceType);
        var resourcesById = resources.EnumerateArray().ToDictionary(
            item => item.GetProperty("schemaid").GetString()!, StringComparer.Ordinal);

        await Assert.That(resources.GetArrayLength()).IsEqualTo(2);
        await Assert.That(resourcesById["schema-a"].GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(resourcesById["schema-a"].GetProperty("epoch").GetUInt32()).IsEqualTo(4u);
        await Assert.That(resourcesById["schema-b"].GetProperty("versionid").GetString()).IsEqualTo("v3");
        await Assert.That(resourcesById["schema-b"].GetProperty("epoch").GetUInt32()).IsEqualTo(8u);
        await Assert.That(session.BrowsedNodes.Count(node => node == LogicalResourceNode)).IsEqualTo(1);
        await Assert.That(session.BrowsedNodes.Contains(VersionsNode)).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(VersionTwoNode)).IsFalse();
    }

    [Test]
    public async Task ResourceCollectionMustBeDeclaredByItsGroupModel()
    {
        var reader = await ModelReader(new FakeSession());

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadResourceCollectionAsync(
                File, "/teams/team-a", "unknown", new NodeId("ResourceType", 1)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    public async Task ReaderVersionCollectionEnumeratesOnlySelectedResourceVersions()
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["default:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["default:VersionId"] = Value("\"v1\"", BuiltInType.String),
                ["default:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v1\"", BuiltInType.String),
                ["default:Epoch"] = Value("4", BuiltInType.UInt32),
                ["default:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["default:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["default:Name"] = Value("\"Schema A\"", BuiltInType.String),
                ["v2:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["v2:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["v2:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v2\"", BuiltInType.String),
                ["v2:Epoch"] = Value("5", BuiltInType.UInt32),
                ["v2:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["v2:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["v2:Name"] = Value("\"Schema A\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType),
            TypedObjectRef("schema-b", new NodeId("logical-schema-b", 1), ResourceType),
            TypedObjectRef("v2", new NodeId("group-decoy-v2", 1), ResourceType)
        ]));
        session.Pages.Enqueue(new([TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)]));
        session.Pages.Enqueue(new([
            TypedObjectRef("v1", DefaultVersionNode, ResourceType),
            TypedObjectRef("v2", VersionTwoNode, ResourceType),
        ]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "default"), VariableRef("VersionId", "default"),
            VariableRef("Xid", "default"), VariableRef("Epoch", "default"),
            VariableRef("Name", "default"), VariableRef("CreatedAt", "default"),
            VariableRef("ModifiedAt", "default")
        ]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "v2"), VariableRef("VersionId", "v2"),
            VariableRef("Xid", "v2"), VariableRef("Epoch", "v2"),
            VariableRef("Name", "v2"), VariableRef("CreatedAt", "v2"),
            VariableRef("ModifiedAt", "v2")
        ]));

        var versions = await reader.ReadVersionCollectionAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType);
        var versionsById = versions.EnumerateArray().ToDictionary(
            item => item.GetProperty("versionid").GetString()!, StringComparer.Ordinal);

        await Assert.That(versions.GetArrayLength()).IsEqualTo(2);
        await Assert.That(versionsById["v1"].GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(versionsById["v1"].GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(versionsById["v2"].GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v2");
        await Assert.That(session.BrowsedNodes.Contains(VersionsNode)).IsTrue();
        await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsTrue();
        await Assert.That(session.BrowsedNodes.Contains(VersionTwoNode)).IsTrue();
        await Assert.That(session.BrowsedNodes.Contains(new NodeId("logical-schema-b", 1))).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(new NodeId("schema-b-v9", 1))).IsFalse();
    }

    [Test]
    public async Task AttributeContainerReadsTypedPropertiesByTheirBrowseNames()
    {
        var attributesType = new NodeId("AttributesType", 1);
        var session = new FakeSession
        {
            StringValues =
            {
                ["team"] = "alpha",
                ["x-vendor-flag"] = "enabled"
            }
        };
        session.Pages.Enqueue(new([SpecVersionRef()]));
        var reader = new OpcUaRegistryReader(session);
        await reader.ReadSpecVersionAsync(File, _ => true);
        session.Pages.Enqueue(new([new OpcUaReference(new NodeId("Labels", 1),
            new QualifiedName("Labels", 1), NodeClass.Object, attributesType)]));
        session.Pages.Enqueue(new([VariableRef("team"), VariableRef("x-vendor-flag")]));

        var attributes = await reader.ReadAttributesAsync(File, attributesType);

        await Assert.That(attributes.GetProperty("team").GetString()).IsEqualTo("alpha");
        await Assert.That(attributes.GetProperty("x-vendor-flag").GetString()).IsEqualTo("enabled");
    }

    [Test]
    public async Task ReaderDefaultAndExplicitDocumentOperationsTargetSelectedVersion()
    {
        var session = new FakeSession
        {
            Chunks =
            {
                new byte[] { 1, 2 }, Array.Empty<byte>(),
                new byte[] { 8, 9 }, Array.Empty<byte>()
            },
            JsonValues =
            {
                ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["logical:VersionId"] = Value("\"v1\"", BuiltInType.String),
                ["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["logical:Epoch"] = Value("4", BuiltInType.UInt32),
                ["logical:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["logical:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["logical:Name"] = Value("\"Schema A delegated default\"", BuiltInType.String),
                ["default:VersionId"] = Value("\"wrong-default\"", BuiltInType.String),
                ["default:Epoch"] = Value("99", BuiltInType.UInt32),
                ["v2:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["v2:VersionId"] = Value("\"v2\"", BuiltInType.String),
                ["v2:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v2\"", BuiltInType.String),
                ["v2:Epoch"] = Value("9", BuiltInType.UInt32),
                ["v2:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                ["v2:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                ["v2:Name"] = Value("\"Schema A v2\"", BuiltInType.String)
            }
        };
        var reader = await ModelReader(session);
        session.BrowsePages[GroupNode] = new([new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
            VariableRef("Xid", "logical"), VariableRef("Epoch", "logical"),
            VariableRef("Name", "logical"), VariableRef("CreatedAt", "logical"),
            VariableRef("ModifiedAt", "logical"),
            TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
        ])]);
        session.BrowsePages[VersionsNode] = new([new([
            TypedObjectRef("v1", DefaultVersionNode, ResourceType),
            TypedObjectRef("v2", VersionTwoNode, ResourceType)
        ])]);
        session.BrowsePages[VersionTwoNode] = new([new([
            VariableRef("ResourceId", "v2"), VariableRef("VersionId", "v2"),
            VariableRef("Xid", "v2"), VariableRef("Epoch", "v2"),
            VariableRef("Name", "v2"), VariableRef("CreatedAt", "v2"),
            VariableRef("ModifiedAt", "v2")
        ])]);

        var defaultBytes = await reader.ReadResourceDocumentAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);
        await Assert.That(defaultBytes).IsEquivalentTo(new byte[] { 1, 2 }, EqualityComparer<byte>.Default);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|logical-schema-a");
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|logical-schema-a");
        var explicitBytes = await reader.ReadResourceDocumentAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2", ResourceVersionsType);

        await Assert.That(defaultBytes).IsEquivalentTo(new byte[] { 1, 2 }, EqualityComparer<byte>.Default);
        await Assert.That(explicitBytes).IsEquivalentTo(new byte[] { 8, 9 }, EqualityComparer<byte>.Default);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|logical-schema-a|schema-a-v2");
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|logical-schema-a|schema-a-v2");
        await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
        await Assert.That(session.BrowsedNodes.Contains(VersionsNode)).IsTrue();
        await Assert.That(session.BrowsedNodes.Contains(VersionTwoNode)).IsTrue();
    }

    [Test]
    [Arguments(false, "Epoch")]
    [Arguments(true, "Epoch")]
    [Arguments(false, "Name")]
    [Arguments(true, "Name")]
    [Arguments(false, "ContentType")]
    [Arguments(true, "ContentType")]
    [Arguments(false, "Format")]
    [Arguments(true, "Format")]
    [Arguments(false, "ModifiedAt")]
    [Arguments(true, "ModifiedAt")]
    public async Task DirectDocumentReadRejectsChangedSelectedPropertiesAfterCleanup(bool exact, string property)
    {
        foreach (var phase in new[] { "chunk", "eof", "close" })
        {
            var (session, reader) = await DirectDocumentReader();
            session.Chunks.AddRange([new byte[] { 0x80, 0xff }, Array.Empty<byte>()]);
            var changed = property switch
            {
                "Epoch" => Value("5", BuiltInType.UInt32),
                "ModifiedAt" => Value("\"2026-02-01T00:00:00Z\"", BuiltInType.DateTime),
                _ => Value("\"changed\"", BuiltInType.String)
            };
            var reads = 0;
            Action change = () => session.JsonValues[(exact ? "version:" : "logical:") + property] = changed;
            session.AfterRead = () =>
            {
                reads++;
                if (phase == "chunk" && reads == 1 || phase == "eof" && reads == 2) change();
            };
            session.AfterClose = () => { if (phase == "close") change(); };

            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, exact ? "v1" : null, ResourceVersionsType));

            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(reads).IsEqualTo(2);
            await Assert.That(session.ClosedFiles[^1]).IsEqualTo(exact ? DefaultVersionNode : LogicalResourceNode);
            await Assert.That(session.Closed).IsEqualTo(2);
            await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        }
    }

    [Test]
    [Arguments(false, "MetaEpoch")]
    [Arguments(true, "MetaEpoch")]
    [Arguments(false, "VersionId")]
    [Arguments(true, "VersionId")]
    [Arguments(false, "MetaName")]
    [Arguments(true, "MetaName")]
    public async Task DirectDocumentReadRechecksDefaultMetaWithoutCouplingExactVersions(bool exact, string property)
    {
        var (session, reader) = await DirectDocumentReader();
        session.Chunks.AddRange([new byte[] { 0x80, 0xff }, Array.Empty<byte>()]);
        session.AfterClose = () => session.JsonValues["logical:" + property] = property == "MetaEpoch"
            ? Value("4", BuiltInType.UInt32) : Value("\"v2\"", BuiltInType.String);
        if (exact)
        {
            var bytes = await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, "v1", ResourceVersionsType);
            await Assert.That(Convert.ToHexString(bytes)).IsEqualTo("80FF");
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, resourceVersionsType: ResourceVersionsType));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        await Assert.That(session.JsonValueReads.Count(node => node.IdentifierAsString == "logical:MetaEpoch"))
            .IsEqualTo(exact ? 0 : property == "VersionId" ? 1 : 2);
        await Assert.That(session.Closed).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, true)]
    public async Task DirectDocumentReadPreservesRecheckErrorAndCancellation(bool meta, bool cancelled, bool exact)
    {
        var (session, reader) = await DirectDocumentReader();
        session.Chunks.AddRange([new byte[] { 1 }, Array.Empty<byte>()]);
        using var cancellation = new CancellationTokenSource();
        var original = new FederationException(FederationErrorCode.PolicyDenied, "Recheck denied.");
        session.AfterClose = () => session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString != (meta ? "logical:MetaEpoch" : exact ? "version:Epoch" : "logical:Epoch")) return;
            if (cancelled) cancellation.Cancel();
            else throw original;
        };
        if (cancelled)
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, exact ? "v1" : null, ResourceVersionsType, cancellation.Token));
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, exact ? "v1" : null, ResourceVersionsType, cancellation.Token));
            await Assert.That(ReferenceEquals(error, original)).IsTrue();
        }
        await Assert.That(session.Closed).IsEqualTo(2);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DirectDocumentReadDoesNotRecheckAfterFileOrCloseFailure(bool closing, bool exact)
    {
        var (session, reader) = await DirectDocumentReader();
        session.Chunks.AddRange([new byte[] { 1 }, Array.Empty<byte>()]);
        var original = new FederationException(FederationErrorCode.Unavailable, "File access failed.");
        if (closing) session.CloseFailure = original;
        else session.ReadFailure = original;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, exact ? "v1" : null, ResourceVersionsType));

        await Assert.That(ReferenceEquals(error, original)).IsTrue();
        await Assert.That(session.JsonValueReads.Count(node =>
                node.IdentifierAsString == (exact ? "version:Epoch" : "logical:Epoch")))
            .IsEqualTo(1);
        await Assert.That(session.JsonValueReads.Count(node => node.IdentifierAsString == "logical:MetaEpoch"))
            .IsEqualTo(exact ? 0 : 1);
        await Assert.That(session.Closed).IsEqualTo(2);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DirectDocumentReadObservesCancellationDuringInitialMetadataBeforeOpen(bool meta)
    {
        var (session, reader) = await DirectDocumentReader();
        using var cancellation = new CancellationTokenSource();
        session.BeforeJsonRead = node =>
        {
            if (node.IdentifierAsString == (meta ? "logical:MetaEpoch" : "logical:Epoch")) cancellation.Cancel();
        };

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, cancellationToken: cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.LastOpenedFile).IsEqualTo(File);
    }

    private static async ValueTask<(FakeSession Session, OpcUaRegistryReader Reader)> DirectDocumentReader()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([ResourceReferencePage()]);
        return (session, reader);
    }

    [Test]
    [Arguments(true, null, 0)]
    [Arguments(true, null, 99)]
    [Arguments(true, null, 100)]
    [Arguments(true, "", 3)]
    [Arguments(true, "v2", 3)]
    [Arguments(false, null, 0)]
    [Arguments(false, null, 99)]
    [Arguments(false, null, 100)]
    [Arguments(false, "", 3)]
    [Arguments(false, "v2", 3)]
    public async Task CreateOrReplaceDocumentValidatesExactVersionAndWritesCompleteReplacement(
        bool created, string? versionId, int length)
    {
        var (session, writer) = await WriterForResource(maxBytes: 100, chunkSize: 64);
        session.Pages.Clear();
        session.MethodOutputs["GetOrCreateResource"] =
            [new Variant(VersionTwoNode), new Variant("v2"), new Variant(0u), new Variant(created)];
        session.AfterMethod = () => QueueDocumentSelection(session, explicitVersion: true);
        var browseStart = session.BrowsedNodes.Count;
        var operationStart = session.FileOperations.Count;
        var contents = Enumerable.Range(0, length).Select(value => (byte)value).ToArray();

        var result = await writer.CreateOrReplaceResourceDocumentAsync(GroupNode, SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ResourceType, ResourceVersionsType, contents, versionId);

        await Assert.That(result.ResourceNode).IsEqualTo(VersionTwoNode);
        await Assert.That(result.VersionId).IsEqualTo("v2");
        await Assert.That(result.Created).IsEqualTo(created);
        await Assert.That(result.FileHandle).IsEqualTo(0u);
        var call = session.MethodCalls.Single();
        await Assert.That(call.Target).IsEqualTo(GroupNode);
        await Assert.That(call.Method).IsEqualTo("GetOrCreateResource");
        await Assert.That(call.Arguments[0].TryGetValue(out string? resource) && resource == "schema-a").IsTrue();
        await Assert.That(call.Arguments[1].TryGetValue(out string? version) &&
            version == (versionId ?? string.Empty)).IsTrue();
        await Assert.That(call.Arguments[2].TryGetValue(out bool requestOpen) && !requestOpen).IsTrue();
        await Assert.That(NodeIdTrace(session.BrowsedNodes.Skip(browseStart)))
            .IsEqualTo("schema-folder|logical-schema-a|schema-a-versions|schema-a-v2");
        await Assert.That(session.Opened).IsEqualTo(2);
        await Assert.That(session.LastOpenedFile).IsEqualTo(VersionTwoNode);
        await Assert.That(session.OpenMode).IsEqualTo((byte)6);
        await Assert.That(session.WrittenChunks.SelectMany(chunk => chunk).ToArray())
            .IsEquivalentTo(contents, EqualityComparer<byte>.Default);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo((length + 63) / 64);
        await Assert.That(session.WrittenFiles.All(file => file == VersionTwoNode)).IsTrue();
        await Assert.That(session.Closed).IsEqualTo(2);
        await Assert.That(session.ClosedFiles.Last()).IsEqualTo(VersionTwoNode);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(string.Join("|", session.FileOperations.Skip(operationStart)))
            .IsEqualTo("Open:6|Position:7|" + string.Concat(Enumerable.Repeat("Write:7|", (length + 63) / 64)) +
                "Close:7");
    }

    [Test]
    [Arguments("node", FederationErrorCode.InvalidPackage)]
    [Arguments("resource-name", FederationErrorCode.NotFound)]
    [Arguments("version-name", FederationErrorCode.NotFound)]
    [Arguments("xid", FederationErrorCode.InvalidPackage)]
    [Arguments("missing-resource", FederationErrorCode.NotFound)]
    [Arguments("missing-versions", FederationErrorCode.NotFound)]
    [Arguments("missing-version", FederationErrorCode.NotFound)]
    [Arguments("wrong-type", FederationErrorCode.NotFound)]
    [Arguments("duplicate-version", FederationErrorCode.Ambiguous)]
    public async Task CreateOrReplaceDocumentRejectsUnverifiedTargetsBeforeOpen(
        string malformed, FederationErrorCode code)
    {
        var (session, writer) = await WriterForResource();
        session.Pages.Clear();
        session.MethodOutputs["GetOrCreateResource"] =
        [
            new Variant(malformed == "node" ? DefaultVersionNode : VersionTwoNode),
            new Variant("v2"), new Variant(0u), new Variant(false)
        ];
        session.AfterMethod = () =>
        {
            QueueDocumentSelection(session, explicitVersion: true);
            if (malformed is "missing-resource" or "resource-name")
            {
                session.BrowsePages[SchemaCollection] = new([new(malformed == "missing-resource"
                    ? [] : [TypedObjectRef("other", LogicalResourceNode, ResourceType)])]);
            }
            if (malformed == "missing-versions")
            {
                session.BrowsePages[LogicalResourceNode] = new([new([])]);
            }
            if (malformed is "missing-version" or "wrong-type" or "duplicate-version" or "version-name")
            {
                var candidates = new List<OpcUaReference>();
                if (malformed != "missing-version")
                {
                    candidates.Add(TypedObjectRef(malformed == "version-name" ? "other" : "v2", VersionTwoNode,
                        malformed == "wrong-type" ? ObjectTypeIds.BaseObjectType : ResourceType));
                }
                if (malformed == "duplicate-version")
                {
                    candidates.Add(TypedObjectRef("v2", DefaultVersionNode, ResourceType));
                }
                session.BrowsePages[VersionsNode] = new([new(candidates)]);
            }
        };
        if (malformed == "xid")
        {
            session.JsonValues["v2:Xid"] = Value("\"different\"", BuiltInType.String);
        }

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.CreateOrReplaceResourceDocumentAsync(GroupNode, SchemaCollection, "/teams/team-a", "schemas", "schema-a",
                ResourceType, ResourceVersionsType, new byte[] { 1 }, "v2"));

        await Assert.That(error!.Code).IsEqualTo(code);
        await Assert.That(session.MethodCalls.Single().Method).IsEqualTo("GetOrCreateResource");
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("limit")]
    [Arguments("metadata")]
    [Arguments("collection")]
    [Arguments("group")]
    [Arguments("resource-type")]
    [Arguments("versions-type")]
    [Arguments("resource-id")]
    [Arguments("folder")]
    public async Task CreateOrReplaceDocumentRejectsBeforeCreation(string invalid)
    {
        var (session, writer) = await WriterForResource(
            invalid == "metadata"
                ? """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","hasdocument":false}}}}}"""
                : TestModel,
            maxBytes: 256);
        var browsed = session.BrowsedNodes.Count;
        using var cancellation = new CancellationTokenSource();
        if (invalid == "cancel")
        {
            cancellation.Cancel();
        }

        async Task Invoke() => _ = await writer.CreateOrReplaceResourceDocumentAsync(
            invalid == "group" ? NodeId.Null : GroupNode, invalid == "folder" ? NodeId.Null : SchemaCollection, "/teams/team-a",
            invalid == "collection" ? "unknown" : "schemas", invalid == "resource-id" ? "" : "schema-a",
            invalid == "resource-type" ? NodeId.Null : ResourceType,
            invalid == "versions-type" ? NodeId.Null : ResourceVersionsType,
            new byte[invalid == "limit" ? 257 : 1], cancellationToken: cancellation.Token);

        if (invalid == "cancel")
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(Invoke);
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else if (invalid is "group" or "folder" or "resource-type" or "versions-type" or "resource-id")
        {
            _ = await Assert.ThrowsAsync<ArgumentException>(Invoke);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(Invoke);
            await Assert.That(error!.Code).IsEqualTo(invalid == "metadata" ? FederationErrorCode.UnsupportedOperation :
                invalid == "limit" ? FederationErrorCode.LimitExceeded : FederationErrorCode.NotFound);
        }
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(browsed);
        await Assert.That(session.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreateOrReplaceDocumentRequiresAcceptedSpecVersionAndCompiledModel(bool specAccepted)
    {
        var session = new FakeSession();
        var reader = specAccepted ? await ValidatedReader(session) : new OpcUaRegistryReader(session);
        var writer = new OpcUaRegistryWriter(reader);
        var browsed = session.BrowsedNodes.Count;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.CreateOrReplaceResourceDocumentAsync(GroupNode, SchemaCollection, "/teams/team-a", "schemas", "schema-a",
                ResourceType, ResourceVersionsType, new byte[] { 1 }));

        await Assert.That(error!.Code).IsEqualTo(specAccepted
            ? FederationErrorCode.UnsupportedOperation : FederationErrorCode.UnsupportedVersion);
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(browsed);
        await Assert.That(session.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(session.Opened).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(0);
    }

    [Test]
    [Arguments("method")]
    [Arguments("position")]
    [Arguments("write")]
    [Arguments("close")]
    public async Task CreateOrReplaceDocumentRetainsNativeFailureWithoutRetry(string stage)
    {
        var failure = new FederationException(FederationErrorCode.PolicyDenied, "Denied.",
            "Retained diagnostic.", new ServiceResultException(StatusCodes.BadUserAccessDenied));
        var cleanup = new InvalidOperationException("close");
        var (session, writer) = await WriterForResource(session: new FakeSession
        {
            MethodFailure = stage == "method" ? failure : null,
            PositionFailure = stage == "position" ? failure : null,
            WriteFailure = stage == "write" ? failure : null,
            CloseFailure = stage == "close" ? failure : stage is "position" or "write" ? cleanup : null
        });
        session.Pages.Clear();
        session.MethodOutputs["GetOrCreateResource"] =
            [new Variant(VersionTwoNode), new Variant("v2"), new Variant(0u), new Variant(true)];
        session.AfterMethod = () => QueueDocumentSelection(session, explicitVersion: true);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.CreateOrReplaceResourceDocumentAsync(GroupNode, SchemaCollection, "/teams/team-a", "schemas", "schema-a",
                ResourceType, ResourceVersionsType, new byte[] { 1 }));

        await Assert.That(ReferenceEquals(error, failure)).IsTrue();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(error.Diagnostic).IsEqualTo("Retained diagnostic.");
        await Assert.That(session.MethodCalls.Single().Method).IsEqualTo("GetOrCreateResource");
        await Assert.That(session.Opened).IsEqualTo(stage == "method" ? 1 : 2);
        await Assert.That(session.Closed).IsEqualTo(stage == "close" ? 2 : 1);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(stage == "close" ? 1 : 0);
        if (stage is "position" or "write")
        {
            await Assert.That(error.Data.Contains("OpcUa.FileCloseFailure")).IsFalse();
        }
    }

    [Test]
    public async Task CreateOrReplaceDocumentObservesCancellationAfterCreationBeforeBrowse()
    {
        var (session, writer) = await WriterForResource();
        using var cancellation = new CancellationTokenSource();
        session.MethodOutputs["GetOrCreateResource"] =
            [new Variant(VersionTwoNode), new Variant("v2"), new Variant(0u), new Variant(true)];
        session.AfterMethod = cancellation.Cancel;
        var browsed = session.BrowsedNodes.Count;

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await writer.CreateOrReplaceResourceDocumentAsync(GroupNode, SchemaCollection, "/teams/team-a", "schemas", "schema-a",
                ResourceType, ResourceVersionsType, new byte[] { 1 }, cancellationToken: cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.MethodCalls.Count).IsEqualTo(1);
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(browsed);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentWritePreCancellationAvoidsResolutionAndOpen(bool resource)
    {
        var (session, writer) = await WriterForResource();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var browsed = session.BrowsedNodes.Count;
        var opened = session.Opened;
        var closed = session.Closed;

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            if (resource)
            {
                await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, new byte[] { 1 }, cancellationToken: cancellation.Token);
            }
            else
            {
                await writer.ReplaceFileDocumentAsync(File, new byte[] { 1 }, cancellationToken: cancellation.Token);
            }
        });

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.BrowsedNodes.Count).IsEqualTo(browsed);
        await Assert.That(session.Opened).IsEqualTo(opened);
        await Assert.That(session.Closed).IsEqualTo(closed);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("file", "open", false)]
    [Arguments("file", "position", false)]
    [Arguments("file", "first", false)]
    [Arguments("file", "final", false)]
    [Arguments("file", "empty", false)]
    [Arguments("resource", "open", false)]
    [Arguments("resource", "position", false)]
    [Arguments("resource", "first", false)]
    [Arguments("resource", "final", false)]
    [Arguments("resource", "empty", false)]
    [Arguments("created", "entry", false)]
    [Arguments("created", "closed", false)]
    [Arguments("created", "open", false)]
    [Arguments("created", "position", false)]
    [Arguments("created", "first", false)]
    [Arguments("created", "final", false)]
    [Arguments("created", "empty", false)]
    [Arguments("file", "open", true)]
    [Arguments("file", "first", true)]
    [Arguments("file", "final", true)]
    [Arguments("created", "entry", true)]
    public async Task DocumentWriteCancellationClosesOnlyTheUnmodifiedCreationHandle(
        string operation, string phase, bool closeFails)
    {
        var (session, writer) = await WriterForResource(chunkSize: 2);
        using var cancellation = new CancellationTokenSource();
        var closeFailure = closeFails ? new InvalidOperationException("close") : null;
        session.CloseFailure = closeFailure;
        session.AfterOpen = phase == "open" ? cancellation.Cancel : null;
        session.AfterPosition = phase is "position" or "empty" ? cancellation.Cancel : null;
        session.AfterClose = phase == "closed" ? cancellation.Cancel : null;
        session.AfterWrite = () =>
        {
            if (phase == "first" || phase == "final" && session.WrittenChunks.Count == 2)
            {
                cancellation.Cancel();
            }
        };
        if (phase == "entry")
        {
            cancellation.Cancel();
        }
        ReadOnlyMemory<byte> bytes = phase == "empty" ? ReadOnlyMemory<byte>.Empty : new byte[] { 1, 2, 3 };
        var closed = session.Closed;
        var positioned = session.PositionedFiles.Count;
        var opened = session.Opened;
        var file = operation == "resource" ? LogicalResourceNode : File;

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            if (operation == "resource")
            {
                await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                    ResourceType, bytes, cancellationToken: cancellation.Token);
            }
            else if (operation == "created")
            {
                await writer.CompleteCreatedResourceDocumentAsync(new(session, session.SessionIdentity, file, 42), bytes, cancellationToken: cancellation.Token);
            }
            else
            {
                await writer.ReplaceFileDocumentAsync(file, bytes, cancellationToken: cancellation.Token);
            }
        });

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.Opened).IsEqualTo(opened + (phase is "entry" or "closed" ? 0 : 1));
        await Assert.That(session.PositionedFiles.Count)
            .IsEqualTo(positioned + (phase is "entry" or "closed" or "open" ? 0 : 1));
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(phase == "first" ? 1 : phase == "final" ? 2 : 0);
        if (session.WrittenChunks.Count > 0)
        {
            await Assert.That(session.WrittenChunks[0])
                .IsEquivalentTo(new byte[] { 1, 2 }, EqualityComparer<byte>.Default);
        }
        if (phase == "final")
        {
            await Assert.That(session.WrittenChunks[1])
                .IsEquivalentTo(new byte[] { 3 }, EqualityComparer<byte>.Default);
        }
        await Assert.That(session.Closed).IsEqualTo(closed + (operation == "created" ? 1 : 0));
        if (operation == "created")
        {
            await Assert.That(session.ClosedFiles.Last()).IsEqualTo(file);
            await Assert.That(session.LastClosedHandle).IsEqualTo(42u);
            await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
            await Assert.That(ReferenceEquals(error.Data["OpcUa.FileCloseFailure"], closeFailure)).IsTrue();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreatedDocumentOriginalCloseFailurePreventsReplacementOpen(bool denied)
    {
        var (session, writer) = await WriterForResource();
        Exception closeFailure = denied
            ? new FederationException(FederationErrorCode.PolicyDenied, "denied")
            : new InvalidOperationException("close");
        session.CloseFailure = closeFailure;
        var opened = session.Opened;
        var closed = session.Closed;
        var positioned = session.PositionedFiles.Count;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.CompleteCreatedResourceDocumentAsync(new(session, session.SessionIdentity, File, 42), new byte[] { 1 }));

        await Assert.That(error!.Code)
            .IsEqualTo(denied ? FederationErrorCode.PolicyDenied : FederationErrorCode.Unavailable);
        await Assert.That(ReferenceEquals(denied ? error : error.InnerException, closeFailure)).IsTrue();
        await Assert.That(session.Opened).IsEqualTo(opened);
        await Assert.That(session.PositionedFiles.Count).IsEqualTo(positioned);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(closed + 1);
        await Assert.That(session.LastClosedHandle).IsEqualTo(42u);
    }

    [Test]
    [Arguments(0)]
    [Arguments(99)]
    [Arguments(100)]
    public async Task CreatedDocumentReplacementReopensWithTruncationAtAllowedByteBudgets(int length)
    {
        var (session, writer) = await WriterForResource(maxBytes: 100, chunkSize: 64);
        var file = new NodeId("Created", 1);
        var contents = Enumerable.Range(0, length).Select(value => (byte)value).ToArray();

        await writer.CompleteCreatedResourceDocumentAsync(new(session, session.SessionIdentity, file, 42), contents);

        await Assert.That(session.LastOpenedFile).IsEqualTo(file);
        await Assert.That(session.OpenMode).IsEqualTo((byte)6);
        await Assert.That(session.WrittenChunks.SelectMany(chunk => chunk).ToArray())
            .IsEquivalentTo(contents, EqualityComparer<byte>.Default);
        await Assert.That(session.Position).IsEqualTo(0UL);
        await Assert.That(session.FileClosedHandles[^2]).IsEqualTo((file, 42u));
        await Assert.That(session.FileClosedHandles[^1]).IsEqualTo((file, 7u));
        await Assert.That(session.Closed).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreatedDocumentLimitRejectionStillClosesTransferredHandle(bool closeFails)
    {
        var (session, writer) = await WriterForResource(maxBytes: 100);
        var closeFailure = closeFails ? new InvalidOperationException("close") : null;
        session.CloseFailure = closeFailure;
        var opened = session.Opened;
        var closed = session.Closed;
        var positioned = session.PositionedFiles.Count;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.CompleteCreatedResourceDocumentAsync(new(session, session.SessionIdentity, File, 42), new byte[101]));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(session.Opened).IsEqualTo(opened);
        await Assert.That(session.PositionedFiles.Count).IsEqualTo(positioned);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(closed + 1);
        await Assert.That(session.ClosedFiles.Last()).IsEqualTo(File);
        await Assert.That(session.LastClosedHandle).IsEqualTo(42u);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(ReferenceEquals(error.Data["OpcUa.FileCloseFailure"], closeFailure)).IsTrue();
    }

    [Test]
    public async Task ResourceDocumentWriteCancellationAbandonsTheTruncatedFile()
    {
        var (session, writer) = await WriterForResource(session: new FakeSession
        {
            WriteFailure = new OperationCanceledException()
        });

        _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, new byte[] { 1 }));

        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    [Arguments("create")]
    [Arguments("resolve")]
    [Arguments("handoff")]
    [Arguments("close")]
    [Arguments("commit")]
    public async Task CreationFileCannotMigrateBetweenSessions(string phase)
    {
        var session = new FakeSession { SessionIdentity = new NodeId("original", 1) };
        var writer = new OpcUaRegistryWriter(await ValidatedReader(session));
        session.MethodOutputs["CreateResource"] = [new Variant(File), new Variant("v1"), new Variant(0u)];
        session.MethodOutputs["GetOrCreateResource"] = [new Variant(File), new Variant("v1"), new Variant(0u), new Variant(false)];
        void Replace() => session.SessionIdentity = new NodeId("replacement", 1);
        if (phase is "create" or "resolve") { session.AfterMethod = Replace; }
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            var opened = phase == "create"
                ? (await writer.CreateResourceAsync(GroupNode, "resource", "v1", true)).OpenedFile
                : (await writer.GetOrCreateResourceAsync(GroupNode, "resource", "v1", true)).OpenedFile;
            if (phase == "handoff") { Replace(); }
            session.AfterClose = () =>
            {
                if (phase == "close" || phase == "commit" && session.Closed == 2) { Replace(); }
            };
            await writer.CompleteCreatedResourceDocumentAsync(opened!, new byte[] { 1 });
        });
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.Closed).IsEqualTo(phase == "commit" ? 2 : phase == "close" ? 1 : 0);
        await Assert.That(session.Opened).IsEqualTo(phase == "commit" ? 1 : 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreationFileCanOnlyBeConsumedOnceEvenWhenCloseFails(bool closeFails)
    {
        var session = new FakeSession { SessionIdentity = new NodeId("same-id", 1) };
        var writer = new OpcUaRegistryWriter(await ValidatedReader(session));
        session.MethodOutputs["CreateResource"] = [new Variant(File), new Variant("v1"), new Variant(42u)];
        var created = await writer.CreateResourceAsync(GroupNode, "resource", "v1", true);
        var other = new FakeSession { SessionIdentity = session.SessionIdentity };
        var foreign = new OpcUaRegistryWriter(await ValidatedReader(other));
        var wrongOwner = await Assert.ThrowsAsync<FederationException>(async () =>
            await foreign.CompleteCreatedResourceDocumentAsync(created.OpenedFile!, new byte[] { 1 }));
        await Assert.That(wrongOwner!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(other.FileOperations).IsEmpty();
        ValueTask Complete() => writer.CompleteCreatedResourceDocumentAsync(created.OpenedFile!, new byte[] { 2 });
        if (closeFails)
        {
            session.CloseFailure = new IOException("lost receipt");
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await Complete());
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        }
        else { await Complete(); }
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Complete());
        await Assert.That(session.FileClosedHandles[0]).IsEqualTo((File, 42u));
        await Assert.That(session.Closed).IsEqualTo(closeFails ? 1 : 2);
        await Assert.That(session.Opened).IsEqualTo(closeFails ? 0 : 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplacementSessionNeverReceivesAnEarlierFileHandle(bool writing)
    {
        var session = new FakeSession { SessionIdentity = new NodeId("first", 1) };
        var reader = await ValidatedReader(session, chunkSize: 1);
        var published = new byte[] { 9 };
        session.BeforeClose = () => published = session.WrittenChunks.SelectMany(static b => b).ToArray();
        session.AfterRead = session.AfterWrite = () => session.SessionIdentity = new NodeId("second", 1);
        session.Chunks.Add([1]);
        session.Chunks.Add([]);
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (writing) { await new OpcUaRegistryWriter(reader).ReplaceFileDocumentAsync(File, new byte[] { 1, 2 }); }
            else { _ = await reader.ReadFileAsync(File); }
        });
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(session.FileReads + session.WrittenChunks.Count).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(0);
        await Assert.That(published.Single()).IsEqualTo((byte)9);
    }

    [Test]
    [Arguments(null)]
    [Arguments("v1")]
    public async Task CatalogMetadataOnlyDoesNotProbeZeroLengthFile(string? version)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, """
            {"groups":{"categories":{"singular":"category","resources":{
              "registries":{"singular":"registry","hasdocument":false,"maxversions":1}}}}}
            """);
        session.FileSizes.Enqueue(0UL);
        var sizeReads = session.FileSizeReads;
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceDocumentAsync(GroupNode, "/categories/public", "registries", "example",
                ResourceType, version, ResourceVersionsType));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.FileSizeReads).IsEqualTo(sizeReads);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model");
    }

    [Test]
    [Arguments(null)]
    [Arguments("v2")]
    public async Task ReaderDocumentOperationsRequireHasDocumentSupport(string? versionId)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session, """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","hasdocument":false}}}}}""");

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, versionId));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.LastOpenedFile).IsEqualTo(File);
        await Assert.That(NodeIdTrace(session.BrowsedNodes)).IsEqualTo("Model|Model");

        var (writerSession, writer) = await WriterForResource(
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","hasdocument":false}}}}}""");
        var writeError = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.ReplaceResourceDocumentAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, new byte[] { 1 }, versionId));

        await Assert.That(writeError!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(writerSession.Opened).IsEqualTo(1);
        await Assert.That(writerSession.LastOpenedFile).IsEqualTo(File);
        await Assert.That(NodeIdTrace(writerSession.BrowsedNodes)).IsEqualTo("Model|Model");
    }

    [Test]
    public async Task ResourceDocumentWriteErasesThenWritesBoundedChunksAndCloses()
    {
        var (session, writer) = await WriterForResource(chunkSize: 2);

        await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
            ResourceType, new byte[] { 1, 2, 3 });

        await Assert.That(session.OpenMode).IsEqualTo((byte)6);
        await Assert.That(session.Position).IsEqualTo(0UL);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(2);
        await Assert.That(session.WrittenChunks[0]).IsEquivalentTo(new byte[] { 1, 2 }, EqualityComparer<byte>.Default);
        await Assert.That(session.WrittenChunks[1]).IsEquivalentTo(new byte[] { 3 }, EqualityComparer<byte>.Default);
        await Assert.That(session.Closed).IsEqualTo(2);
    }

    [Test]
    public async Task ResourceDocumentWriteClosesEmptyReplacementWithoutWritingChunks()
    {
        var (session, writer) = await WriterForResource();

        await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
            ResourceType, ReadOnlyMemory<byte>.Empty);

        await Assert.That(session.OpenMode).IsEqualTo((byte)6);
        await Assert.That(session.Position).IsEqualTo(0UL);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(2);
    }

    [Test]
    public async Task ResourceDocumentWriteRejectsResourceWithoutDocumentBeforeBrowsing()
    {
        var (session, writer) = await WriterForResource(
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","hasdocument":false}}}}}""");

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, new byte[] { 1 }));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.Pages.Count).IsEqualTo(2);
        await Assert.That(NodeIdTrace(session.BrowsedNodes)).IsEqualTo("Model|Model");
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task ResourceDocumentWriteRejectsOversizeBeforeResolvingOrOpeningFile()
    {
        var (session, writer) = await WriterForResource(maxBytes: 100);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, new byte[101]));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(session.Pages.Count).IsEqualTo(2);
        await Assert.That(NodeIdTrace(session.BrowsedNodes)).IsEqualTo("Model|Model");
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task ResourceDocumentWriteFailureDoesNotTriggerACommittingClose()
    {
        var writeFailure = new InvalidOperationException("write");
        var (session, writer) = await WriterForResource(session: new FakeSession
        {
            WriteFailure = writeFailure,
            CloseFailure = new InvalidOperationException("close")
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, new byte[] { 1 }));

        await Assert.That(error!.Message).IsEqualTo("write");
        await Assert.That(error.Data.Contains("OpcUa.FileCloseFailure")).IsFalse();
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task ResourceDocumentWritePositionFailureDoesNotCommitTruncation()
    {
        var (session, writer) = await WriterForResource(session: new FakeSession
        {
            PositionFailure = new InvalidOperationException("position")
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, new byte[] { 1 }));

        await Assert.That(error!.Message).IsEqualTo("position");
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task ResourceDocumentWriteCloseFailureAfterSuccessIsReported()
    {
        var (session, writer) = await WriterForResource(session: new FakeSession
        {
            CloseFailure = new InvalidOperationException("close")
        });

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.ReplaceResourceDocumentAsync(GroupNode, "/teams/team-a", "schemas", "schema-a",
                ResourceType, new byte[] { 1 }));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(session.Closed).IsEqualTo(2);
    }

    [Test]
    public async Task WriterCompletedCreatedDocumentClosesOriginalHandleAndReopensWithTruncation()
    {
        var (session, writer) = await WriterForResource();
        var start = session.FileOperations.Count;

        await writer.CompleteCreatedResourceDocumentAsync(new(session, session.SessionIdentity, new NodeId("schema-a", 1), 42),
            new byte[] { 4, 5 });

        await Assert.That(session.Opened).IsEqualTo(2);
        await Assert.That(session.OpenMode).IsEqualTo((byte)6);
        await Assert.That(session.Position).IsEqualTo(0UL);
        await Assert.That(session.WrittenChunks.Single())
            .IsEquivalentTo(new byte[] { 4, 5 }, EqualityComparer<byte>.Default);
        await Assert.That(session.LastPositionFile).IsEqualTo(new NodeId("schema-a", 1));
        await Assert.That(session.LastPositionHandle).IsEqualTo(7u);
        await Assert.That(session.LastWrittenFile).IsEqualTo(new NodeId("schema-a", 1));
        await Assert.That(session.LastWrittenHandle).IsEqualTo(7u);
        await Assert.That(session.ClosedFiles.Last()).IsEqualTo(new NodeId("schema-a", 1));
        await Assert.That(session.FileClosedHandles[^2]).IsEqualTo((new NodeId("schema-a", 1), 42u));
        await Assert.That(session.LastClosedHandle).IsEqualTo(7u);
        await Assert.That(session.Closed).IsEqualTo(3);
        await Assert.That(string.Join("|", session.FileOperations.Skip(start)))
            .IsEqualTo("Close:42|Open:6|Position:7|Write:7|Close:7");
    }

    [Test]
    [Arguments("missing")]
    [Arguments("null")]
    [Arguments("empty-issues")]
    [Arguments("wrong-issue")]
    [Arguments("uncertain")]
    [Arguments("session")]
    public async Task UnusableStructuredMutationDoesNotEstablishRollbackOrRetry(string scenario)
    {
        var (session, writer) = await WriterForResource();
        const string method = "ApplyMappedChanges";
        session.MethodOutputs[method] = scenario switch
        {
            "missing" => [],
            "null" => [default],
            _ => [new Variant("fixture")]
        };
        if (scenario == "session")
        {
            session.SessionIdentity = new NodeId("original", 1);
            session.AfterMethod = () => session.SessionIdentity = new NodeId("other", 1);
        }
        var decoded = 0;
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.CallStructuredMutationAsync(GroupNode, method, [], _ =>
            {
                decoded++;
                StatusCode status = scenario == "uncertain" ? StatusCodes.Uncertain : StatusCodes.BadInvalidState;
                return (status, scenario switch
                {
                    "empty-issues" => Array.Empty<StatusCode>(),
                    "wrong-issue" => new StatusCode[] { StatusCodes.BadInvalidArgument, status },
                    _ => new[] { status }
                });
            }));
        await Assert.That(failure!.Code).IsEqualTo(scenario == "session"
            ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Data.Contains("OpcUa.ResultStatusCode")).IsFalse();
        await Assert.That(session.MethodCalls.Count).IsEqualTo(1);
        await Assert.That(decoded).IsEqualTo(scenario is "session" or "null" or "missing" ? 0 : 1);
    }

    [Test]
    public async Task PropertyWriteUsesTheDeclaredBuiltInType()
    {
        var (session, writer) = await WriterForResource();

        await writer.WritePropertyAsync(new NodeId("Epoch", 1), Value("17", BuiltInType.UInt32));

        await Assert.That(session.WrittenValues.Count).IsEqualTo(1);
        await Assert.That(session.WrittenValues[0].Variable).IsEqualTo(new NodeId("Epoch", 1));
        await Assert.That(session.WrittenValues[0].Value.TryGetValue(out uint value) && value == 17).IsTrue();
    }

    [Test]
    public async Task PropertyWriteMapsEverySupportedScalarBuiltInType()
    {
        var (session, writer) = await WriterForResource();
        var timestamp = new DateTime(2026, 1, 3, 3, 4, 5, DateTimeKind.Utc);
        var cases = new (BuiltInType Type, string Json, object Expected)[]
        {
            (BuiltInType.String, "\"text\"", "text"),
            (BuiltInType.Boolean, "true", true),
            (BuiltInType.SByte, "-3", (sbyte)-3),
            (BuiltInType.Byte, "3", (byte)3),
            (BuiltInType.Int16, "-4", (short)-4),
            (BuiltInType.UInt16, "4", (ushort)4),
            (BuiltInType.Int32, "-5", -5),
            (BuiltInType.UInt32, "5", 5u),
            (BuiltInType.Int64, "-6", -6L),
            (BuiltInType.UInt64, "6", 6UL),
            (BuiltInType.Float, "1.25", 1.25f),
            (BuiltInType.Double, "1.25", 1.25d),
            (BuiltInType.DateTime, "\"2026-01-03T03:04:05Z\"", timestamp)
        };

        foreach (var (type, json, expected) in cases)
        {
            await writer.WritePropertyAsync(new NodeId("Value", 1), Value(json, type));
            await Assert.That(session.WrittenValues[^1].Value.AsBoxedObject()).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task PropertyWriteRejectsScalarThatDoesNotMatchItsBuiltInType()
    {
        var (session, writer) = await WriterForResource();

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.WritePropertyAsync(new NodeId("Epoch", 1), Value("\"17\"", BuiltInType.UInt32)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.WrittenValues.Count).IsEqualTo(0);
    }

    [Test]
    public async Task PropertyWriteRejectsScalarOutsideItsBuiltInRange()
    {
        var (session, writer) = await WriterForResource();

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.WritePropertyAsync(new NodeId("ByteValue", 1), Value("256", BuiltInType.Byte)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.WrittenValues.Count).IsEqualTo(0);
    }

    [Test]
    public async Task PropertyWriteRejectsUnsupportedBuiltInType()
    {
        var (session, writer) = await WriterForResource();

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.WritePropertyAsync(new NodeId("ByteString", 1), Value("\"data\"", BuiltInType.ByteString)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.WrittenValues.Count).IsEqualTo(0);
    }

    [Test]
    public async Task WriterCreateAndGetOrCreatePreserveOutputsAndValidateTypes()
    {
        var (session, writer) = await WriterForResource();
        session.MethodOutputs["CreateGroup"] = [new Variant(new NodeId("team-a", 1))];
        session.MethodOutputs["GetOrCreateGroup"] =
            [new Variant(new NodeId("team-b", 1)), new Variant(true)];
        session.MethodOutputs["CreateResource"] =
            [new Variant(new NodeId("schema-a", 1)), new Variant("v1"), new Variant(42u)];
        session.MethodOutputs["GetOrCreateResource"] =
            [new Variant(new NodeId("schema-b", 1)), new Variant("v2"), new Variant(43u), new Variant(false)];

        var createdGroup = await writer.CreateGroupAsync(File, "team-a");
        var resolvedGroup = await writer.GetOrCreateGroupAsync(File, "team-b");
        var createdResource = await writer.CreateResourceAsync(new NodeId("team-a", 1), "schema-a", "v1", true);
        var resolvedResource = await writer.GetOrCreateResourceAsync(
            new NodeId("team-a", 1), "schema-b", "v2", true);

        await Assert.That(createdGroup).IsEqualTo(new NodeId("team-a", 1));
        await Assert.That(resolvedGroup.GroupNode).IsEqualTo(new NodeId("team-b", 1));
        await Assert.That(resolvedGroup.Created).IsTrue();
        await Assert.That(createdResource.ResourceNode).IsEqualTo(new NodeId("schema-a", 1));
        await Assert.That(createdResource.VersionId).IsEqualTo("v1");
        await Assert.That(createdResource.FileHandle).IsEqualTo(42u);
        await Assert.That(resolvedResource.ResourceNode).IsEqualTo(new NodeId("schema-b", 1));
        await Assert.That(resolvedResource.VersionId).IsEqualTo("v2");
        await Assert.That(resolvedResource.FileHandle).IsEqualTo(43u);
        await Assert.That(resolvedResource.Created).IsFalse();
        await Assert.That(session.MethodCalls.Count).IsEqualTo(4);
        await Assert.That(session.MethodCalls[0].Target).IsEqualTo(File);
        await Assert.That(session.MethodCalls[1].Target).IsEqualTo(File);
        await Assert.That(session.MethodCalls[2].Target).IsEqualTo(new NodeId("team-a", 1));
        await Assert.That(session.MethodCalls[3].Target).IsEqualTo(new NodeId("team-a", 1));
        await Assert.That(session.MethodCalls[0].Method).IsEqualTo("CreateGroup");
        await Assert.That(session.MethodCalls[1].Method).IsEqualTo("GetOrCreateGroup");
        await Assert.That(session.MethodCalls[2].Method).IsEqualTo("CreateResource");
        await Assert.That(session.MethodCalls[3].Method).IsEqualTo("GetOrCreateResource");
        await Assert.That(session.MethodCalls[2].Arguments.Count).IsEqualTo(3);
        await Assert.That(session.MethodCalls[2].Arguments[0].TryGetValue(out string? createResourceId) &&
            createResourceId == "schema-a").IsTrue();
        await Assert.That(session.MethodCalls[2].Arguments[1].TryGetValue(out string? createVersionId) &&
            createVersionId == "v1").IsTrue();
        await Assert.That(session.MethodCalls[2].Arguments[2].TryGetValue(out bool requestOpen) && requestOpen).IsTrue();
        await Assert.That(session.MethodCalls[3].Arguments[0].TryGetValue(out string? resolveResourceId) &&
            resolveResourceId == "schema-b").IsTrue();
        await Assert.That(session.MethodCalls[3].Arguments[1].TryGetValue(out string? resolveVersionId) &&
            resolveVersionId == "v2").IsTrue();
        await Assert.That(session.MethodCalls[3].Arguments[2].TryGetValue(out bool resolveOpen) &&
            resolveOpen).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ResourceCreationObservesCancellationBeforeCallingSession(bool getOrCreate, bool requestOpen)
    {
        var (session, writer) = await WriterForResource();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            if (getOrCreate)
                _ = await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", "v1", requestOpen, cancellation.Token);
            else
                _ = await writer.CreateResourceAsync(GroupNode, "schema-a", "v1", requestOpen, cancellation.Token);
        });

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, 0u, false)]
    [Arguments(true, 0u, false)]
    [Arguments(false, 42u, false)]
    [Arguments(true, 42u, false)]
    [Arguments(false, uint.MaxValue, false)]
    [Arguments(true, uint.MaxValue, false)]
    [Arguments(false, 42u, true)]
    [Arguments(true, 42u, true)]
    public async Task ResourceCreationClosesReturnedHandleAfterCancellationWithoutLosingCleanupFailure(
        bool getOrCreate, uint handle, bool closeFails)
    {
        var (session, writer) = await WriterForResource();
        using var cancellation = new CancellationTokenSource();
        var method = getOrCreate ? "GetOrCreateResource" : "CreateResource";
        session.MethodOutputs[method] = getOrCreate
            ? [new Variant(VersionTwoNode), new Variant("v1"), new Variant(handle), new Variant(false)]
            : [new Variant(VersionTwoNode), new Variant("v1"), new Variant(handle)];
        session.AfterMethod = cancellation.Cancel;
        var cleanup = new FederationException(FederationErrorCode.Unavailable, "Close failed.");
        if (closeFails) session.CloseFailure = cleanup;

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            if (getOrCreate)
                _ = await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", "v1", true, cancellation.Token);
            else
                _ = await writer.CreateResourceAsync(GroupNode, "schema-a", "v1", true, cancellation.Token);
        });

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.MethodCalls.Single().Method).IsEqualTo(method);
        await Assert.That(session.Closed).IsEqualTo(2);
        await Assert.That(session.ClosedFiles[^1]).IsEqualTo(VersionTwoNode);
        await Assert.That(session.LastClosedHandle).IsEqualTo(handle);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(ReferenceEquals(error.Data["OpcUa.FileCloseFailure"], closeFails ? cleanup : null)).IsTrue();
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.PositionedFiles.Count).IsEqualTo(0);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceCreationCancellationWithoutRequestedHandleDoesNotClosePlaceholder(bool getOrCreate)
    {
        var (session, writer) = await WriterForResource();
        using var cancellation = new CancellationTokenSource();
        var method = getOrCreate ? "GetOrCreateResource" : "CreateResource";
        session.MethodOutputs[method] = getOrCreate
            ? [new Variant(VersionTwoNode), new Variant("v1"), new Variant(0u), new Variant(true)]
            : [new Variant(VersionTwoNode), new Variant("v1"), new Variant(0u)];
        session.AfterMethod = cancellation.Cancel;

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            if (getOrCreate)
                _ = await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", "v1", false, cancellation.Token);
            else
                _ = await writer.CreateResourceAsync(GroupNode, "schema-a", "v1", false, cancellation.Token);
        });

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(session.MethodCalls.Single().Method).IsEqualTo(method);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.ClosedFiles.Single()).IsEqualTo(File);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceCreationRetainsMalformedOutputErrorOverLaterCancellation(bool getOrCreate)
    {
        var (session, writer) = await WriterForResource();
        using var cancellation = new CancellationTokenSource();
        var method = getOrCreate ? "GetOrCreateResource" : "CreateResource";
        session.MethodOutputs[method] = getOrCreate
            ? [new Variant(VersionTwoNode), new Variant("wrong"), new Variant(42u), new Variant(true)]
            : [new Variant(VersionTwoNode), new Variant("wrong"), new Variant(42u)];
        session.AfterMethod = cancellation.Cancel;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (getOrCreate)
                _ = await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", "v1", true, cancellation.Token);
            else
                _ = await writer.CreateResourceAsync(GroupNode, "schema-a", "v1", true, cancellation.Token);
        });

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.Closed).IsEqualTo(2);
        await Assert.That(session.LastClosedHandle).IsEqualTo(42u);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, null, "")]
    [Arguments(true, null, "")]
    [Arguments(false, "", "")]
    [Arguments(true, "", "")]
    [Arguments(false, "v1", "v2")]
    [Arguments(true, "v1", "v2")]
    [Arguments(false, "v1", "V1")]
    [Arguments(true, "v1", "V1")]
    public async Task ResourceCreationRejectsEmptyOrContradictoryAssignedVersion(
        bool getOrCreate, string? requestedVersion, string assignedVersion)
    {
        var (session, writer) = await WriterForResource();
        var method = getOrCreate ? "GetOrCreateResource" : "CreateResource";
        session.MethodOutputs[method] = getOrCreate
            ? [new Variant(VersionTwoNode), new Variant(assignedVersion), new Variant(0u), new Variant(false)]
            : [new Variant(VersionTwoNode), new Variant(assignedVersion), new Variant(0u)];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (getOrCreate)
            {
                _ = await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", requestedVersion);
            }
            else
            {
                _ = await writer.CreateResourceAsync(GroupNode, "schema-a", requestedVersion);
            }
        });

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.MethodCalls.Single().Method).IsEqualTo(method);
        await Assert.That(session.MethodCalls.Single().Target).IsEqualTo(GroupNode);
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.Closed).IsEqualTo(1);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, "version", false)]
    [Arguments(true, "version", false)]
    [Arguments(false, "version", true)]
    [Arguments(true, "version", true)]
    [Arguments(false, "count", false)]
    [Arguments(true, "count", false)]
    [Arguments(false, "count", true)]
    [Arguments(true, "count", true)]
    [Arguments(false, "type", false)]
    [Arguments(true, "type", false)]
    [Arguments(true, "created", false)]
    [Arguments(true, "created", true)]
    [Arguments(true, "missing", false)]
    [Arguments(true, "missing", true)]
    public async Task ResourceCreationClosesRequestedHandleWhenOutputsAreRejected(
        bool getOrCreate, string malformed, bool closeFails)
    {
        var (session, writer) = await WriterForResource();
        var closeFailure = closeFails ? new InvalidOperationException("close") : null;
        session.CloseFailure = closeFailure;
        var method = getOrCreate ? "GetOrCreateResource" : "CreateResource";
        var outputs = new List<Variant>
        {
            new(VersionTwoNode),
            malformed == "type" ? new Variant(42u) : new Variant(malformed == "version" ? "v2" : "v1"),
            new(42u)
        };
        if (getOrCreate && malformed != "missing")
        {
            outputs.Add(malformed == "created" ? new Variant("not-a-bool") : new Variant(true));
        }
        if (malformed == "count")
        {
            outputs.Add(new Variant("unexpected"));
        }
        session.MethodOutputs[method] = outputs;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (getOrCreate)
            {
                _ = await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", "v1", true);
            }
            else
            {
                _ = await writer.CreateResourceAsync(GroupNode, "schema-a", "v1", true);
            }
        });

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.Closed).IsEqualTo(2);
        await Assert.That(session.LastClosedHandle).IsEqualTo(42u);
        await Assert.That(session.ClosedFiles.Last()).IsEqualTo(VersionTwoNode);
        await Assert.That(session.CloseToken.CanBeCanceled).IsFalse();
        await Assert.That(ReferenceEquals(error.Data["OpcUa.FileCloseFailure"], closeFailure)).IsTrue();
        await Assert.That(session.Opened).IsEqualTo(1);
        await Assert.That(session.PositionedFiles.Count).IsEqualTo(0);
        await Assert.That(session.WrittenChunks.Count).IsEqualTo(0);
        await Assert.That(session.MethodCalls.Single().Method).IsEqualTo(method);
    }

    [Test]
    [Arguments(false, null, "server-assigned")]
    [Arguments(true, null, "server-assigned")]
    [Arguments(false, "", "server-assigned")]
    [Arguments(true, "", "server-assigned")]
    [Arguments(false, "v1", "v1")]
    [Arguments(true, "v1", "v1")]
    public async Task ResourceCreationPreservesAssignedOrExplicitVersionIdentity(
        bool getOrCreate, string? requestedVersion, string assignedVersion)
    {
        var (session, writer) = await WriterForResource();
        var method = getOrCreate ? "GetOrCreateResource" : "CreateResource";
        session.MethodOutputs[method] = getOrCreate
            ? [new Variant(VersionTwoNode), new Variant(assignedVersion), new Variant(0u), new Variant(true)]
            : [new Variant(VersionTwoNode), new Variant(assignedVersion), new Variant(0u)];

        if (getOrCreate)
        {
            var result = await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", requestedVersion);
            await Assert.That(result.ResourceNode).IsEqualTo(VersionTwoNode);
            await Assert.That(result.VersionId).IsEqualTo(assignedVersion);
            await Assert.That(result.FileHandle).IsEqualTo(0u);
            await Assert.That(result.Created).IsTrue();
        }
        else
        {
            var result = await writer.CreateResourceAsync(GroupNode, "schema-a", requestedVersion);
            await Assert.That(result.ResourceNode).IsEqualTo(VersionTwoNode);
            await Assert.That(result.VersionId).IsEqualTo(assignedVersion);
            await Assert.That(result.FileHandle).IsEqualTo(0u);
        }
        var call = session.MethodCalls.Single();
        await Assert.That(call.Method).IsEqualTo(method);
        await Assert.That(call.Target).IsEqualTo(GroupNode);
        await Assert.That(call.Arguments[1].TryGetValue(out string? inputVersion) &&
            inputVersion == (requestedVersion ?? string.Empty)).IsTrue();
        await Assert.That(call.Arguments[2].TryGetValue(out bool requestOpen) && !requestOpen).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnrequestedNonzeroCreationHandleIsRejectedWithoutClosingIt(bool getOrCreate)
    {
        var (session, writer) = await WriterForResource();
        var method = getOrCreate ? "GetOrCreateResource" : "CreateResource";
        session.MethodOutputs[method] = getOrCreate
            ? [new Variant(VersionTwoNode), new Variant("v1"), new Variant(42u), new Variant(false)]
            : [new Variant(VersionTwoNode), new Variant("v1"), new Variant(42u)];
        var before = session.Closed;
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (getOrCreate) { await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", "v1"); }
            else { await writer.CreateResourceAsync(GroupNode, "schema-a", "v1"); }
        });
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.Closed).IsEqualTo(before);
        await Assert.That(session.WrittenChunks.Count).IsZero();
    }

    [Test]
    public async Task GroupCreationRejectsMalformedMethodOutput()
    {
        var (session, writer) = await WriterForResource();
        session.MethodOutputs["CreateGroup"] = [new Variant(42u)];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.CreateGroupAsync(File, "team-a"));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.MethodCalls.Single().Method).IsEqualTo("CreateGroup");
    }

    [Test]
    public async Task WriterMetaAttributesTargetLogicalResource()
    {
        var (session, writer) = await WriterForResource();
        var entity = LogicalResourceNode;
        var logicalMetaLabels = new NodeId("logical-meta-labels", 1);
        var logicalLabels = new NodeId("logical-labels", 1);
        var exactVersionLabels = new NodeId("default-version-labels", 1);

        await writer.DeleteAsync(entity);
        await writer.DeleteAsync(entity, 5);
        await writer.AddAttributeAsync(logicalLabels, "team", "alpha", 6);
        await writer.RemoveAttributeAsync(exactVersionLabels, "team", 7);
        await writer.AddMetaAttributeAsync(logicalMetaLabels, "region", "west", 8);
        await writer.RemoveMetaAttributeAsync(logicalMetaLabels, "region", 9);

        await Assert.That(session.MethodCalls.Count).IsEqualTo(6);
        await Assert.That(session.MethodCalls[0].Method).IsEqualTo("Delete");
        await Assert.That(session.MethodCalls[0].Target).IsEqualTo(LogicalResourceNode);
        await Assert.That(session.MethodCalls[0].Arguments.Count).IsEqualTo(1);
        await Assert.That(session.MethodCalls[0].Arguments[0].TryGetValue(out uint omittedEpoch) &&
            omittedEpoch == 0u).IsTrue();
        await Assert.That(session.MethodCalls[1].Method).IsEqualTo("Delete");
        await Assert.That(session.MethodCalls[1].Target).IsEqualTo(LogicalResourceNode);
        await Assert.That(session.MethodCalls[1].Arguments[0].TryGetValue(out uint deleteEpoch) &&
            deleteEpoch == 5).IsTrue();
        await Assert.That(session.MethodCalls[2].Method).IsEqualTo("AddAttribute");
        await Assert.That(session.MethodCalls[2].Target).IsEqualTo(logicalLabels);
        await Assert.That(session.MethodCalls[2].Arguments[0].TryGetValue(out string? addKey) &&
            addKey == "team").IsTrue();
        await Assert.That(session.MethodCalls[2].Arguments[1].TryGetValue(out string? addValue) &&
            addValue == "alpha").IsTrue();
        await Assert.That(session.MethodCalls[2].Arguments[2].TryGetValue(out uint addEpoch) &&
            addEpoch == 6).IsTrue();
        await Assert.That(session.MethodCalls[3].Method).IsEqualTo("RemoveAttribute");
        await Assert.That(session.MethodCalls[3].Target).IsEqualTo(exactVersionLabels);
        await Assert.That(session.MethodCalls[3].Arguments[0].TryGetValue(out string? removeKey) &&
            removeKey == "team").IsTrue();
        await Assert.That(session.MethodCalls[3].Arguments[1].TryGetValue(out uint removeEpoch) &&
            removeEpoch == 7).IsTrue();
        await Assert.That(session.MethodCalls[4].Method).IsEqualTo("AddAttribute");
        await Assert.That(session.MethodCalls[4].Arguments[0].TryGetValue(out string? addMetaKey) &&
            addMetaKey == "region").IsTrue();
        await Assert.That(session.MethodCalls[4].Arguments[1].TryGetValue(out string? addMetaValue) &&
            addMetaValue == "west").IsTrue();
        await Assert.That(session.MethodCalls[4].Arguments[2].TryGetValue(out uint addMetaEpoch) &&
            addMetaEpoch == 8).IsTrue();
        await Assert.That(session.MethodCalls[5].Method).IsEqualTo("RemoveAttribute");
        await Assert.That(session.MethodCalls[5].Arguments[0].TryGetValue(out string? removeMetaKey) &&
            removeMetaKey == "region").IsTrue();
        await Assert.That(session.MethodCalls[5].Arguments[1].TryGetValue(out uint removeMetaEpoch) &&
            removeMetaEpoch == 9).IsTrue();
        await Assert.That(session.MethodCalls[4].Target).IsEqualTo(logicalMetaLabels);
        await Assert.That(session.MethodCalls[5].Target).IsEqualTo(logicalMetaLabels);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProjectedLabelsUseQualifiedNameLimitsAndPreserveAnEmptyValue(bool meta)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        var writer = new OpcUaRegistryWriter(reader);
        var container = new NodeId("labels", 1);
        session.BrowsePages[GroupNode] = new([new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)])]);
        session.BrowsePages[LogicalResourceNode] = new([new([
            TypedObjectRef(meta ? "MetaLabels" : "Labels", container, AttributesType)
        ])]);
        ValueTask Add(string key) => meta ? writer.AddMetaAttributeAsync(container, key, "", 12)
            : writer.AddAttributeAsync(container, key, "", 7);
        ValueTask Remove(string key) => meta ? writer.RemoveMetaAttributeAsync(container, key, 12)
            : writer.RemoveAttributeAsync(container, key, 7);
        ValueTask<JsonElement> Read() => meta
            ? reader.ReadResourceMetaAttributesAsync(GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, AttributesType)
            : reader.ReadAttributesAsync(LogicalResourceNode, AttributesType);
        var maximum = new string('x', 511) + "\U0001F600";
        await Add(maximum);
        await Remove(maximum);
        await Assert.That(session.MethodCalls.Count).IsEqualTo(2);
        foreach (var call in session.MethodCalls)
        {
            await Assert.That(call.Target).IsEqualTo(container);
            await Assert.That(call.Arguments[0].AsBoxedObject()).IsEqualTo(maximum);
            await Assert.That(call.Arguments[^1].AsBoxedObject()).IsEqualTo(meta ? 12u : 7u);
        }
        await Assert.That(session.MethodCalls[0].Arguments[1].AsBoxedObject()).IsEqualTo("");
        session.BrowsePages[container] = new([new([VariableRef(maximum, "label")])]);
        session.StringValues["label:" + maximum] = "";
        await Assert.That((await Read()).GetProperty(maximum).GetString()).IsEqualTo("");
        session.BrowsePages[container] = new([new([VariableRef(maximum, "label") with
            { BrowseName = new QualifiedName(maximum, 2) }])]);
        var foreign = await Assert.ThrowsAsync<FederationException>(async () => await Read());
        await Assert.That(foreign!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        foreach (var invalid in new[] { "", maximum + "x", "x\0", "\u001f", "\u007f", "\u0080", "\u009f", "\uD800" })
        {
            _ = await Assert.ThrowsAsync<ArgumentException>(async () => await Add(invalid));
            _ = await Assert.ThrowsAsync<ArgumentException>(async () => await Remove(invalid));
            session.BrowsePages[container] = new([new([VariableRef(invalid, "label")])]);
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await Read());
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(session.MethodCalls.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(null)]
    [Arguments(1u)]
    [Arguments(52u)]
    [Arguments(uint.MaxValue)]
    public async Task WriterAlwaysSuppliesRequiredUInt32EpochOnDeleteAndLabelCalls(uint? expectedEpoch)
    {
        var (session, writer) = await WriterForResource();
        var epoch = expectedEpoch ?? 0u;
        var labels = new NodeId("Labels", 1);
        var metaLabels = new NodeId("MetaLabels", 1);

        await writer.DeleteAsync(LogicalResourceNode, expectedEpoch);
        await writer.AddAttributeAsync(labels, "key", "value", epoch);
        await writer.RemoveAttributeAsync(labels, "key", epoch);
        await writer.AddMetaAttributeAsync(metaLabels, "key", "value", epoch);
        await writer.RemoveMetaAttributeAsync(metaLabels, "key", epoch);

        var expected = new[]
        {
            (LogicalResourceNode, "Delete", 1),
            (labels, "AddAttribute", 3),
            (labels, "RemoveAttribute", 2),
            (metaLabels, "AddAttribute", 3),
            (metaLabels, "RemoveAttribute", 2)
        };
        await Assert.That(session.MethodCalls.Count).IsEqualTo(expected.Length);
        for (var index = 0; index < expected.Length; index++)
        {
            var call = session.MethodCalls[index];
            await Assert.That(call.Target).IsEqualTo(expected[index].Item1);
            await Assert.That(call.Method).IsEqualTo(expected[index].Item2);
            await Assert.That(call.Arguments.Count).IsEqualTo(expected[index].Item3);
            await Assert.That(call.Arguments[^1].TryGetValue(out uint actual) && actual == epoch).IsTrue();
        }
    }

    [Test]
    [Arguments("/teams")]
    [Arguments("/teams/team-a/schemas")]
    [Arguments("/teams/team-a/schemas/schema-a/versions")]
    [Arguments("/teams/team-a/schemas/schema-a/meta")]
    [Arguments("/teams/team-a/schemas/schema-a$doc")]
    [Arguments("/teams/team-a")]
    [Arguments("/teams/team-a/schemas/schema-a")]
    [Arguments("/teams/team-a/schemas/schema-a/versions/v2")]
    [Arguments("/teams/team-a/schemas/schema-a/versions/v2", true)]
    public async Task CoreDeleteDispatchesOnlyOneResolvedEntityAndNeverEmulatesACollection(string target,
        bool replaceSession = false)
    {
        var session = new FakeSession();
        var writer = new OpcUaRegistryWriter(await ModelReader(session));
        var types = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal) { ["teams"] = GroupType },
            new Dictionary<(string, string), OpcUaResourceTypeBinding>
            {
                [("teams", "schemas")] = new(ResourceType, ResourceVersionsType)
            }, AttributesType, GroupCollectionType, ResourceCollectionType);
        session.CollectionTypes = types;
        session.BrowsePages[File] = new([new([TypedObjectRef("team-a", GroupNode, GroupType)])]);
        ConfigureResourceAddressSpace(session);
        AddSecondVersion(session);
        var before = session.BrowsedNodes.Count;
        var path = RegistryPath.Parse(target);
        var expected = target switch
        {
            "/teams/team-a" => GroupNode,
            "/teams/team-a/schemas/schema-a" => LogicalResourceNode,
            "/teams/team-a/schemas/schema-a/versions/v2" => new NodeId("version-v2", 1),
            _ => NodeId.Null
        };
        if (expected.IsNull)
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await writer.DeleteByPathAsync(File, types, path, 7));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
            await Assert.That(session.BrowsedNodes.Count).IsEqualTo(before);
            await Assert.That(session.MethodCalls).IsEmpty();
            return;
        }
        if (replaceSession)
        {
            session.SessionIdentity = new NodeId("initial", 1);
            session.BeforeBrowse = node =>
            {
                if (node == expected) { session.SessionIdentity = new NodeId("replacement", 1); }
            };
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await writer.DeleteByPathAsync(File, types, path, 7));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(session.MethodCalls).IsEmpty();
            return;
        }
        await writer.DeleteByPathAsync(File, types, path, 7);
        var call = session.MethodCalls.Single();
        await Assert.That(call.Target).IsEqualTo(expected);
        await Assert.That(call.Method).IsEqualTo("Delete");
        await Assert.That(call.Arguments.Single()).IsEqualTo(new Variant(7u));
    }

    [Test]
    public async Task ExactZeroDeleteIsNotSentAsAnUnguardedNativeCall()
    {
        var (session, writer) = await WriterForResource();
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.DeleteAsync(LogicalResourceNode, expectedEpoch: 0u));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.MethodCalls).IsEmpty();
    }

    [Test]
    [Arguments(11u)]
    public async Task WriterDeleteRetainsNativeEpochFailureWithoutRetry(uint expectedEpoch)
    {
        var native = new ServiceResultException(StatusCodes.BadInvalidState);
        var failure = new FederationException(FederationErrorCode.Unavailable,
            "Native Delete rejected.", "BadInvalidState", native);
        var session = new FakeSession { MethodFailure = failure };
        var reader = await ValidatedReader(session);
        var writer = new OpcUaRegistryWriter(reader);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.DeleteAsync(LogicalResourceNode, expectedEpoch));

        await Assert.That(ReferenceEquals(error, failure)).IsTrue();
        await Assert.That(ReferenceEquals(error!.InnerException, native)).IsTrue();
        var call = session.MethodCalls.Single();
        await Assert.That(call.Target).IsEqualTo(LogicalResourceNode);
        await Assert.That(call.Method).IsEqualTo("Delete");
        await Assert.That(call.Arguments.Count).IsEqualTo(1);
        await Assert.That(call.Arguments[0].TryGetValue(out uint epoch) && epoch == expectedEpoch).IsTrue();
    }

    private static string NodeIdTrace(IEnumerable<NodeId> nodes) =>
        string.Join("|", nodes.Select(node => node.IdentifierAsString));

    private static OpcUaReference Ref(string name) => new(new NodeId(name, 1), new QualifiedName(name, 1));
    private static OpcUaReference SpecVersionRef() =>
        new(new NodeId("SpecVersion", 1), new QualifiedName("SpecVersion", 1), NodeClass.Variable,
            VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty);
    private static OpcUaReference GroupRef(string name, NodeId groupType) =>
        new(new NodeId(name, 1), new QualifiedName(name, 1), NodeClass.Object, groupType, ReferenceTypeIds.Organizes);
    private static OpcUaReference TypedObjectRef(string name, NodeId objectType) =>
        TypedObjectRef(name, new NodeId(name, 1), objectType);
    private static OpcUaReference TypedObjectRef(string name, NodeId node, NodeId objectType) =>
        new(node, new QualifiedName(name, 1), NodeClass.Object, objectType,
            name is "Versions" or "Labels" or "MetaLabels" ? ReferenceTypeIds.HasComponent : ReferenceTypeIds.Organizes);
    private static OpcUaReference VariableRef(string name) =>
        new(new NodeId(name, 1), new QualifiedName(name, 1), NodeClass.Variable,
            VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty);
    private static OpcUaReference VariableRef(string name, string nodePrefix) =>
        new(new NodeId(nodePrefix + ":" + name, 1), new QualifiedName(name, 1), NodeClass.Variable,
            VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty);
    private static OpcUaReference DataVariableRef(string name, string nodePrefix) =>
        new(new NodeId(nodePrefix + ":" + name, 1), new QualifiedName(name, 1), NodeClass.Variable,
            VariableTypeIds.BaseDataVariableType, ReferenceTypeIds.HasComponent);
    private static void QueueDocumentSelection(FakeSession session, bool explicitVersion)
    {
        session.Pages.Enqueue(new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType),
            TypedObjectRef("v2", new NodeId("group-decoy-v2", 1), ResourceType)
        ]));
        if (explicitVersion)
        {
            session.Pages.Enqueue(new([
                VariableRef("ResourceId", "logical"),
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ]));
            session.Pages.Enqueue(new([
                TypedObjectRef("v1", DefaultVersionNode, ResourceType),
                TypedObjectRef("v2", VersionTwoNode, ResourceType)
            ]));
            session.Pages.Enqueue(new([
                VariableRef("ResourceId", "v2"), VariableRef("VersionId", "v2"),
                VariableRef("Xid", "v2"), VariableRef("Epoch", "v2"),
                VariableRef("Name", "v2"), VariableRef("CreatedAt", "v2"),
                VariableRef("ModifiedAt", "v2")
            ]));
        }
        else
        {
            session.Pages.Enqueue(new([
                VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
                VariableRef("Xid", "logical"), VariableRef("Epoch", "logical"),
                VariableRef("Name", "logical"), VariableRef("CreatedAt", "logical"),
                VariableRef("ModifiedAt", "logical")
            ]));
        }
    }
    private static OpcUaReference FileRef(string name) =>
        new(new NodeId(name, 1), new QualifiedName(name, 1), NodeClass.Object, ObjectTypeIds.FileType);
    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }
    private static OpcUaJsonValue Value(string json, BuiltInType builtInType, string? dataTypeName = null) =>
        new(Json(json), builtInType, dataTypeName);
    private static OpcUaJsonValue StringValue(string? value) =>
        Value(JsonValue.Create(value)?.ToJsonString() ?? "null", BuiltInType.String);

    private static async ValueTask<JsonElement> ReadMetaWithDeprecated(OpcUaJsonValue value)
    {
        var session = new FakeSession
        {
            JsonValues =
            {
                ["meta:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                ["meta:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                ["meta:MetaDeprecated"] = value
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "meta"), VariableRef("Xid", "meta"), VariableRef("MetaDeprecated", "meta")
        ]));
        return await reader.ReadResourceMetaPropertiesAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType);
    }

    private static async ValueTask<OpcUaRegistryReader> ValidatedReader(FakeSession session,
        int maxBytes = 64 * 1024 * 1024, int chunkSize = 64 * 1024)
    {
        var reader = new OpcUaRegistryReader(session, maxBytes, chunkSize);
        session.Pages.Enqueue(new([SpecVersionRef()]));
        await reader.ReadSpecVersionAsync(File, _ => true);
        return reader;
    }

    private static async ValueTask<OpcUaRegistryReader> ModelReader(FakeSession session, string model = TestModel,
        int maxBytes = 64 * 1024 * 1024, int chunkSize = 64 * 1024,
        int maxReferences = 1_000_000, int maxBrowsePages = 10_000,
        Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping = null,
        Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping = null,
        Func<OpcUaPropertyMappingContext, bool>? bindingNameDomainMapping = null,
        Func<NodeId, string, NodeId?>? collectionReference = null)
    {
        var reader = new OpcUaRegistryReader(session, maxBytes, chunkSize, maxReferences, maxBrowsePages,
            resourceUrlMapping, wildcardPropertyMapping, bindingNameDomainMapping, collectionReference: collectionReference);
        session.Pages.Enqueue(new([SpecVersionRef()]));
        session.Pages.Enqueue(new([FileRef("Model")]));
        var modelChunks = System.Text.Encoding.UTF8.GetBytes(model).Chunk(Math.Min(maxBytes, chunkSize)).ToList();
        modelChunks.Add([]);
        session.Chunks.InsertRange(0, modelChunks);
        await reader.ReadSpecVersionAsync(File, _ => true);
        _ = await reader.ReadModelDefinitionAsync(File);
        return reader;
    }

    private static FakeSession SourceSession(string model = TestModel, bool isRegistry = true,
        Exception? readFailure = null)
    {
        var session = new FakeSession { IsRegistry = isRegistry, ReadFailure = readFailure };
        session.Chunks.AddRange([
            System.Text.Encoding.UTF8.GetBytes(model), Array.Empty<byte>(),
            System.Text.Encoding.UTF8.GetBytes("""{"flags":["filter"]}"""), Array.Empty<byte>()
        ]);
        session.JsonValues["RegistryId"] = Value("\"registry-a\"", BuiltInType.String);
        session.JsonValues["SpecVersion"] = Value("\"1.0-rc4\"", BuiltInType.String);
        session.JsonValues["Xid"] = Value("\"/\"", BuiltInType.String);
        session.JsonValues["Epoch"] = Value("1", BuiltInType.UInt32);
        session.JsonValues["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.BrowsePages[File] = new([
            new([SpecVersionRef()]),
            new([VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"),
                VariableRef("Epoch"), VariableRef("CreatedAt"), VariableRef("ModifiedAt")]),
            new([FileRef("Model")]),
            new([FileRef("Capabilities")]),
            new([TypedObjectRef("team-a", GroupNode, new NodeId("GroupType", 1))])
        ]);
        return session;
    }

    private static void ConfigureAlias(FakeSession session, bool targetExists)
    {
        var aliasNode = new NodeId("schema-alias", 1);
        var references = GroupPropertiesPage().References.ToList();
        references.Add(TypedObjectRef("schema-alias", aliasNode, ResourceType));
        if (targetExists)
        {
            references.Add(TypedObjectRef("schema-a", LogicalResourceNode, ResourceType));
        }
        session.BrowsePages[GroupNode] = new([new(references)]);
        session.BrowsePages[aliasNode] = new([new([
            VariableRef("ResourceId", "alias"), VariableRef("Xid", "alias"), VariableRef("MetaXref", "alias")
        ])]);
        session.JsonValues["alias:ResourceId"] = Value("\"schema-alias\"", BuiltInType.String);
        session.JsonValues["alias:Xid"] = Value("\"/teams/team-a/schemas/schema-alias\"", BuiltInType.String);
        session.JsonValues["alias:MetaXref"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String);
    }

    private static void ConfigureTargetAlias(FakeSession session,
        string target = "/teams/team-a/schemas/schema-other")
    {
        RemoveReference(session, LogicalResourceNode, "VersionId");
        var references = session.BrowsePages[LogicalResourceNode].Peek().References;
        session.BrowsePages[LogicalResourceNode] = new([new([
            .. references, VariableRef("MetaXref", "logical")
        ])]);
        session.JsonValues["logical:MetaXref"] = StringValue(target);
    }

    private static void ConfigureSecondGroup(FakeSession session, bool targetExists)
    {
        var secondGroup = new NodeId("group-team-b", 1);
        session.BrowsePages[File] = new([new([
            TypedObjectRef("team-a", GroupNode, GroupType),
            TypedObjectRef("team-b", secondGroup, GroupType)
        ])]);
        ConfigureNamedGroup(session, secondGroup, "teams", "team-b", "group-b");
        if (targetExists)
        {
            var references = session.BrowsePages[secondGroup].Peek().References;
            session.BrowsePages[secondGroup] = new([new([
                .. references, TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
            ])]);
        }
    }

    private static void ConfigureResourceAddressSpace(FakeSession session, bool hasExternalReference = false)
    {
        ConfigureResourceCollectionWalk(session);
        session.JsonValues["group:GroupId"] = Value("\"team-a\"", BuiltInType.String);
        session.JsonValues["group:Xid"] = Value("\"/teams/team-a\"", BuiltInType.String);
        session.JsonValues["group:Epoch"] = Value("2", BuiltInType.UInt32);
        session.JsonValues["group:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["group:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["group:Name"] = Value("\"Team A\"", BuiltInType.String);
        session.BrowsePages[LogicalResourceNode] = new([
            new([
                VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
                VariableRef("Xid", "logical"), VariableRef("Epoch", "logical"),
                VariableRef("CreatedAt", "logical"), VariableRef("ModifiedAt", "logical"),
                VariableRef("Name", "logical"), VariableRef("Format", "logical"),
                VariableRef("ContentType", "logical"), VariableRef("MetaEpoch", "logical"),
                VariableRef("MetaCreatedAt", "logical"), VariableRef("MetaModifiedAt", "logical"),
                VariableRef("MetaName", "logical"), VariableRef("MetaDefaultVersionSticky", "logical"),
                VariableRef("MetaReadonly", "logical"), VariableRef("MetaCompatibility", "logical"),
                TypedObjectRef("Labels", new NodeId("logical-labels", 1), AttributesType),
                TypedObjectRef("MetaLabels", new NodeId("logical-meta-labels", 1), AttributesType),
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
            ])
        ]);
        if (hasExternalReference)
        {
            session.BrowsePages[LogicalResourceNode] = new([
                new([
                    VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
                    VariableRef("Xid", "logical"), VariableRef("Epoch", "logical"),
                    VariableRef("CreatedAt", "logical"), VariableRef("ModifiedAt", "logical"),
                    VariableRef("Name", "logical"), VariableRef("Format", "logical"),
                    VariableRef("ContentType", "logical"), VariableRef("MetaEpoch", "logical"),
                    VariableRef("ExternalReference", "logical"),
                    VariableRef("MetaCreatedAt", "logical"), VariableRef("MetaModifiedAt", "logical"),
                    VariableRef("MetaName", "logical"), VariableRef("MetaDefaultVersionSticky", "logical"),
                    VariableRef("MetaReadonly", "logical"), VariableRef("MetaCompatibility", "logical"),
                    TypedObjectRef("Labels", new NodeId("logical-labels", 1), AttributesType),
                    TypedObjectRef("MetaLabels", new NodeId("logical-meta-labels", 1), AttributesType),
                    TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)
                ])
            ]);
        }
        session.JsonValues["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String);
        session.JsonValues["logical:VersionId"] = Value("\"v1\"", BuiltInType.String);
        session.JsonValues["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String);
        session.JsonValues["logical:Epoch"] = Value("4", BuiltInType.UInt32);
        session.JsonValues["logical:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["logical:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["logical:Name"] = Value("\"Schema A\"", BuiltInType.String);
        session.JsonValues["logical:Format"] = Value("\"json\"", BuiltInType.String);
        session.JsonValues["logical:ContentType"] = Value("\"application/json\"", BuiltInType.String);
        session.JsonValues["logical:MetaEpoch"] = Value("3", BuiltInType.UInt32);
        session.JsonValues["logical:MetaCreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["logical:MetaModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["logical:MetaName"] = Value("\"Schema A metadata\"", BuiltInType.String);
        session.JsonValues["logical:MetaDefaultVersionSticky"] = Value("false", BuiltInType.Boolean);
        session.JsonValues["logical:MetaReadonly"] = Value("false", BuiltInType.Boolean);
        session.JsonValues["logical:MetaCompatibility"] = Value("\"backward\"", BuiltInType.String);
        session.BrowsePages[new NodeId("logical-labels", 1)] =
            new([new([VariableRef("region", "logical-label")])]);
        session.BrowsePages[new NodeId("logical-meta-labels", 1)] =
            new([new([VariableRef("region", "logical-meta-label")])]);
        session.StringValues["logical-label:region"] = "resource-region";
        session.StringValues["logical-meta-label:region"] = "meta-region";
        session.BrowsePages[VersionsNode] =
            new([new([TypedObjectRef("v1", DefaultVersionNode, ResourceType)])]);
        session.BrowsePages[DefaultVersionNode] = new([
            new([
                VariableRef("ResourceId", "version"), VariableRef("VersionId", "version"),
                VariableRef("Xid", "version"), VariableRef("Epoch", "version"),
                VariableRef("CreatedAt", "version"), VariableRef("ModifiedAt", "version"),
                VariableRef("Name", "version"), VariableRef("Format", "version"),
                VariableRef("ContentType", "version"),
                TypedObjectRef("Labels", new NodeId("version-labels", 1), AttributesType)
            ])
        ]);
        session.JsonValues["version:ResourceId"] = Value("\"schema-a\"", BuiltInType.String);
        session.JsonValues["version:VersionId"] = Value("\"v1\"", BuiltInType.String);
        session.JsonValues["version:Xid"] = Value(
            "\"/teams/team-a/schemas/schema-a/versions/v1\"", BuiltInType.String);
        session.JsonValues["version:Epoch"] = Value("4", BuiltInType.UInt32);
        session.JsonValues["version:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["version:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["version:Name"] = Value("\"Schema A v1\"", BuiltInType.String);
        session.JsonValues["version:Format"] = Value("\"json\"", BuiltInType.String);
        session.JsonValues["version:ContentType"] = Value("\"application/json\"", BuiltInType.String);
        session.BrowsePages[new NodeId("version-labels", 1)] = new([new([])]);
    }

    private static void SetResourceUrl(FakeSession session, NodeId node, string prefix, string value)
    {
        var existing = session.BrowsePages[node].Peek().References;
        session.BrowsePages[node] = new([new([.. existing, VariableRef("ResourceUrl", prefix)])]);
        session.JsonValues[prefix + ":ResourceUrl"] = StringValue(value);
    }

    private static void AddResourceAncestorId(FakeSession session, NodeId node, string prefix, string browseName)
    {
        var existing = session.BrowsePages[node].Peek().References;
        session.BrowsePages[node] = new([new([.. existing, VariableRef(browseName, prefix)])]);
        session.JsonValues[prefix + ":" + browseName] = Value("\"v1\"", BuiltInType.String);
    }

    private static void ConfigureResourceCollectionWalk(FakeSession session) =>
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);

    private static void AddSecondVersion(FakeSession session) => AddVersion(session, "v2");

    private static void AddVersion(FakeSession session, string versionId)
    {
        var prefix = "version-" + versionId;
        var version = new NodeId(prefix, 1);
        var versions = session.BrowsePages[VersionsNode].Peek().References;
        session.BrowsePages[VersionsNode] = new([new([
            .. versions, TypedObjectRef(versionId, version, ResourceType)
        ])]);
        session.BrowsePages[version] = new([new([
            VariableRef("ResourceId", prefix), VariableRef("VersionId", prefix),
            VariableRef("Xid", prefix), VariableRef("Epoch", prefix),
            VariableRef("CreatedAt", prefix), VariableRef("ModifiedAt", prefix)
        ])]);
        session.JsonValues[prefix + ":ResourceId"] = Value("\"schema-a\"", BuiltInType.String);
        session.JsonValues[prefix + ":VersionId"] = Value($"\"{versionId}\"", BuiltInType.String);
        session.JsonValues[prefix + ":Xid"] =
            Value($"\"/teams/team-a/schemas/schema-a/versions/{versionId}\"", BuiltInType.String);
        session.JsonValues[prefix + ":Epoch"] = Value("1", BuiltInType.UInt32);
        session.JsonValues[prefix + ":CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues[prefix + ":ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
    }

    private static OpcUaBrowsePage GroupPropertiesPage() => new([
        VariableRef("GroupId", "group"), VariableRef("Xid", "group"),
        VariableRef("Epoch", "group"), VariableRef("CreatedAt", "group"),
        VariableRef("ModifiedAt", "group"), VariableRef("Name", "group")
    ]);

    private static void ConfigureNamedCollections(FakeSession session)
    {
        var collectionSubtype = new NodeId("DomainGroupCollectionType", 1);
        var groupSubtype = new NodeId("DomainGroupType", 1);
        session.Subtypes.Add((collectionSubtype, GroupCollectionType));
        session.Subtypes.Add((groupSubtype, GroupType));
        session.BrowsePages[File] = new([new([
            TypedObjectRef("shared", new NodeId("direct-decoy", 1), GroupType),
            TypedObjectRef("teams", new NodeId("wrong-view", 1), new NodeId("WrongType", 1)),
            TypedObjectRef("divisions", TeamsView, collectionSubtype),
            TypedObjectRef("teams", DivisionsView, GroupCollectionType)
        ])]);
        session.BrowsePages[TeamsView] = new([new([
            VariableRef("CollectionName", "view-teams"),
            TypedObjectRef("wrong-group", new NodeId("wrong-group", 1), new NodeId("WrongType", 1)),
            new OpcUaReference(new NodeId("variable-group", 1), new QualifiedName("variable-group", 1),
                NodeClass.Variable, groupSubtype, ReferenceTypeIds.HasComponent),
            TypedObjectRef("shared", TeamsGroup, groupSubtype)
        ])]);
        session.BrowsePages[DivisionsView] = new([new([
            VariableRef("CollectionName", "view-divisions"),
            TypedObjectRef("shared", DivisionsGroup, GroupType)
        ])]);
        session.JsonValues["view-teams:CollectionName"] = Value("\"teams\"", BuiltInType.String);
        session.JsonValues["view-divisions:CollectionName"] = Value("\"divisions\"", BuiltInType.String);
        ConfigureNamedGroup(session, TeamsGroup, "teams");
        ConfigureNamedGroup(session, DivisionsGroup, "divisions");
    }

    private static void ConfigureNamedGroup(FakeSession session, NodeId group, string collection,
        string groupId = "shared", string? valuePrefix = null)
    {
        valuePrefix ??= collection;
        session.BrowsePages[group] = new([new([
            VariableRef("Xid", valuePrefix), VariableRef("Epoch", valuePrefix),
            VariableRef("CreatedAt", valuePrefix), VariableRef("ModifiedAt", valuePrefix),
            VariableRef("Name", valuePrefix)
        ])]);
        session.JsonValues[valuePrefix + ":Xid"] = StringValue("/" + collection + "/" + groupId);
        session.JsonValues[valuePrefix + ":Epoch"] = Value("1", BuiltInType.UInt32);
        session.JsonValues[valuePrefix + ":CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues[valuePrefix + ":ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues[valuePrefix + ":Name"] = StringValue(collection + " " + groupId);
    }

    private static void RemoveReference(FakeSession session, NodeId node, string browseName)
    {
        var references = session.BrowsePages[node].Peek().References
            .Where(reference => reference.BrowseName.Name != browseName).ToArray();
        session.BrowsePages[node] = new([new(references)]);
    }

    private static void ConfigureSingleNamedCollection(FakeSession session, bool preserveInitialRootReads = false)
    {
        var collectionPage = new OpcUaBrowsePage([TypedObjectRef("view", TeamsView, GroupCollectionType)]);
        var initialPages = preserveInitialRootReads
            ? session.BrowsePages[File].Take(session.BrowsePages[File].Count - 1).ToArray()
            : [];
        session.BrowsePages[File] = new([.. initialPages, collectionPage]);
        session.BrowsePages[TeamsView] = new([new([
            VariableRef("CollectionName", "view-teams"), TypedObjectRef("team-a", GroupNode, GroupType)
        ])]);
        session.JsonValues["view-teams:CollectionName"] = Value("\"teams\"", BuiltInType.String);
        session.JsonValues["group:CollectionName"] = Value("\"teams\"", BuiltInType.String);
        session.BrowsePages[GroupNode] = new(session.BrowsePages[GroupNode].Select(page =>
            new OpcUaBrowsePage([.. page.References, VariableRef("CollectionName", "group")],
                page.ContinuationPoint)));
    }

    private static OpcUaBrowsePage ResourceReferencePage() => new([
        TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
    ]);

    private static async ValueTask<OpcUaRegistryReadSource> OpenSource(FakeSession session,
        OpcUaRegistryTypeMap? types = null,
        Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping = null,
        NativeRegistryContext? context = null,
        Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping = null,
        Func<OpcUaPropertyMappingContext, bool>? bindingNameDomainMapping = null,
        string? modelSourceProperty = null)
    {
        var reader = new OpcUaRegistryReader(session, resourceUrlMapping: resourceUrlMapping,
            wildcardPropertyMapping: wildcardPropertyMapping, bindingNameDomainMapping: bindingNameDomainMapping,
            modelSourceProperty: modelSourceProperty);
        await reader.ReadSpecVersionAsync(File, _ => true);
        context ??= new NativeRegistryContext("opcua", "opc.tcp://localhost:4840");
        types ??= new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal)
            {
                ["teams"] = new("GroupType", 1)
            },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
            {
                [("teams", "schemas")] = new(ResourceType, ResourceVersionsType)
            },
            AttributesType, GroupCollectionType, ResourceCollectionType);
        session.CollectionTypes = types;
        return await OpcUaRegistryReadSource.OpenAsync(reader, File, context, types);
    }

    private static async ValueTask<(FakeSession Session, OpcUaRegistryReadSource Source)> OpenExternalReferenceSource(
        Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping = null,
        NodeId? sessionIdentity = null)
    {
        var session = SourceSession();
        session.SessionIdentity = sessionIdentity;
        ConfigureResourceAddressSpace(session, hasExternalReference: true);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References, .. ResourceReferencePage().References
        ])]);
        var logicalReference = new ExpandedNodeId(new NodeId(7u, 2), null, 2u);
        var versionReference = new ExpandedNodeId(new NodeId(42u, 2), null, 2u);
        session.ExpandedNodeIds["logical:ExternalReference"] = logicalReference;
        session.ExpandedNodeIds["version:ExternalReference"] = versionReference;
        session.ExternalNodeIdMappings[logicalReference] = new(
            "urn:logical:application", "urn:logical:namespace", IdType.Numeric, 7u);
        session.ExternalNodeIdMappings[versionReference] = new(
            "urn:remote:application", "urn:remote:namespace", IdType.Numeric, 42u);
        var versionProperties = new List<OpcUaReference>
        {
            VariableRef("ResourceId", "version"), VariableRef("VersionId", "version"),
            VariableRef("Xid", "version"), VariableRef("Epoch", "version"),
            VariableRef("CreatedAt", "version"), VariableRef("ModifiedAt", "version"),
            VariableRef("Name", "version"), VariableRef("Format", "version"),
            VariableRef("ContentType", "version"), VariableRef("ExternalReference", "version"),
            TypedObjectRef("Labels", new NodeId("version-labels", 1), AttributesType)
        };
        session.BrowsePages[DefaultVersionNode] = new([new(versionProperties)]);
        return (session, await OpenSource(session, resourceUrlMapping: resourceUrlMapping));
    }

    private static async ValueTask<(FakeSession Session, OpcUaRegistryWriter Writer)> WriterForResource(
        string model = TestModel, int maxBytes = 64 * 1024 * 1024, int chunkSize = 64 * 1024,
        FakeSession? session = null)
    {
        session ??= new FakeSession();
        session.JsonValues["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String);
        session.JsonValues["logical:VersionId"] = Value("\"v1\"", BuiltInType.String);
        session.JsonValues["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String);
        session.JsonValues["logical:Epoch"] = Value("4", BuiltInType.UInt32);
        session.JsonValues["logical:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime);
        session.JsonValues["logical:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime);
        session.JsonValues["logical:Name"] = Value("\"Schema A delegated default\"", BuiltInType.String);
        session.JsonValues["default:ResourceId"] = Value("\"schema-a\"", BuiltInType.String);
        session.JsonValues["default:VersionId"] = Value("\"decoy-default\"", BuiltInType.String);
        session.JsonValues["default:Xid"] = Value("\"/decoy/default-version\"", BuiltInType.String);
        session.JsonValues["default:Epoch"] = Value("99", BuiltInType.UInt32);
        session.JsonValues["default:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime);
        session.JsonValues["default:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime);
        session.JsonValues["default:Name"] = Value("\"Do not use exact default node\"", BuiltInType.String);
        session.JsonValues["v2:ResourceId"] = Value("\"schema-a\"", BuiltInType.String);
        session.JsonValues["v2:VersionId"] = Value("\"v2\"", BuiltInType.String);
        session.JsonValues["v2:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v2\"", BuiltInType.String);
        session.JsonValues["v2:Epoch"] = Value("5", BuiltInType.UInt32);
        session.JsonValues["v2:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime);
        session.JsonValues["v2:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime);
        session.JsonValues["v2:Name"] = Value("\"Schema A v2\"", BuiltInType.String);
        var closeFailure = session.CloseFailure;
        session.CloseFailure = null;
        var reader = await ModelReader(session, model, maxBytes, chunkSize);
        session.CloseFailure = closeFailure;
        session.Pages.Enqueue(new([
            TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)
        ]));
        session.Pages.Enqueue(new([
            VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
            VariableRef("Xid", "logical"), VariableRef("Epoch", "logical"),
            VariableRef("Name", "logical"), VariableRef("CreatedAt", "logical"),
            VariableRef("ModifiedAt", "logical")
        ]));
        return (session, new OpcUaRegistryWriter(reader));
    }

    private sealed class FakeSession : IOpcUaRegistrySession
    {
        public NodeId? SessionIdentity { get; set; }
        public List<byte[]> Chunks { get; } = [];
        public Queue<OpcUaBrowsePage> Pages { get; } = new();
        public Dictionary<NodeId, Queue<OpcUaBrowsePage>> BrowsePages { get; } = [];
        public List<NodeId> BrowsedNodes { get; } = [];
        public List<byte[]> Released { get; } = [];
        public Dictionary<string, OpcUaJsonValue> JsonValues { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> StringValues { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ExpandedNodeId> ExpandedNodeIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<ExpandedNodeId, OpcUaExternalNodeId> ExternalNodeIdMappings { get; } = [];
        public IReadOnlyList<string> ServerArray { get; set; } = ["urn:xregistry"];
        public IReadOnlyList<string> NamespaceArray { get; set; } =
            ["http://opcfoundation.org/UA/", "urn:xregistry"];
        public Dictionary<string, IReadOnlyList<Variant>> MethodOutputs { get; } = new(StringComparer.Ordinal);
        public Exception? ReadFailure { get; set; }
        public Exception? WriteFailure { get; init; }
        public Exception? WriteValueFailure { get; init; }
        public Exception? MethodFailure { get; init; }
        public Exception? PositionFailure { get; init; }
        public Exception? CloseFailure { get; set; }
        public Exception? BrowseNextFailure { get; init; }
        public Func<byte[], CancellationToken, ValueTask<OpcUaBrowsePage>>? NextPage { get; set; }
        public Func<NodeId, bool>? ExportNamespace { get; set; }
        public ValueTask<bool> TryExportNamespaceAsync(NodeId file, CancellationToken cancellationToken) =>
            new(ExportNamespace?.Invoke(file) ?? throw new InvalidOperationException("Unexpected ExportNamespace."));
        public Exception? ReleaseFailure { get; init; }
        public bool IsRegistry { get; init; } = true;
        public HashSet<(NodeId Actual, NodeId Declared)> Subtypes { get; } = [];
        public Dictionary<NodeId, Exception> ReferenceTypeFailures { get; } = [];
        public List<NodeId> ReferenceTypeChecks { get; } = [];
        public bool AdvanceMetadataRevisionOnOpen { get; set; }
        public byte[]? MetadataRevisionAfterOpen { get; set; }
        public Action? AfterOpen { get; set; }
        public Action? AfterRead { get; set; }
        public OpcUaRegistryTypeMap? CollectionTypes { get; set; }
        private readonly HashSet<NodeId> collectionOwners = [GroupNode];
        public Action<NodeId>? BeforeBrowse { get; set; }
        public Action<NodeId>? BeforeJsonRead { get; set; }
        public Action<NodeId>? AfterStringRead { get; set; }
        public List<NodeId> JsonValueReads { get; } = [];
        public Action? AfterPosition { get; set; }
        public Action? AfterWrite { get; set; }
        public Action? AfterClose { get; set; }
        public Action? BeforeClose { get; set; }
        public Action? AfterMethod { get; set; }
        public CancellationToken CloseToken { get; private set; }
        public int Closed { get; private set; }
        public int Opened { get; private set; }
        public int FileReads { get; private set; }
        public byte OpenMode { get; private set; }
        public NodeId LastOpenedFile { get; private set; }
        public List<NodeId> OpenedFiles { get; } = [];
        public List<NodeId> ClosedFiles { get; } = [];
        public List<(string Property, NodeId File)> PropertyReadsWhileFileOpen { get; } = [];
        public List<(NodeId File, uint Handle)> FileReadHandles { get; } = [];
        public List<int> FileReadLengths { get; } = [];
        public Queue<ulong?> FileSizes { get; } = [];
        public uint? FileBufferLimit { get; set; }
        public Exception? BufferLimitFailure { get; set; }
        public Action? AfterBufferLimitRead { get; set; }
        public List<NodeId> BufferLimitFiles { get; } = [];
        public ValueTask<uint?> ReadFileMaxByteStringLengthAsync(NodeId file, CancellationToken cancellationToken)
        {
            BufferLimitFiles.Add(file);
            AfterBufferLimitRead?.Invoke();
            return BufferLimitFailure is null ? new(FileBufferLimit) : throw BufferLimitFailure;
        }
        public int FileSizeReads { get; private set; }
        public Action? AfterSizeRead { get; set; }
        public Exception? SizeFailure { get; set; }
        public ValueTask<ulong?> ReadFileSizeAsync(NodeId file, CancellationToken cancellationToken)
        {
            FileSizeReads++;
            AfterSizeRead?.Invoke();
            if (SizeFailure is not null)
            {
                throw SizeFailure;
            }
            return new(FileSizes.Count == 0 ? null : FileSizes.Dequeue());
        }
        public List<(NodeId File, uint Handle)> FileClosedHandles { get; } = [];
        public uint LastClosedHandle { get; private set; }
        private Dictionary<string, OpcUaJsonValue>? metadataPropertySnapshot;
        private Queue<byte[]>? metadataChunkSnapshot;
        private bool metadataRevisionAdvanced;
        public NodeId LastPositionFile { get; private set; }
        public uint LastPositionHandle { get; private set; }
        public NodeId LastWrittenFile { get; private set; }
        public uint LastWrittenHandle { get; private set; }
        public ulong Position { get; private set; }
        public List<NodeId> PositionedFiles { get; } = [];
        public List<string> FileOperations { get; } = [];
        public List<byte[]> WrittenChunks { get; } = [];
        public List<NodeId> WrittenFiles { get; } = [];
        public List<(NodeId Variable, Variant Value)> WrittenValues { get; } = [];
        public List<(NodeId Target, string Method, IReadOnlyList<Variant> Arguments)> MethodCalls { get; } = [];

        public ValueTask<IReadOnlyList<string>> ReadServerArrayAsync(CancellationToken cancellationToken) =>
            new(ServerArray);

        public ValueTask<NamespaceTable> ReadNamespaceArrayAsync(CancellationToken cancellationToken) =>
            new(new NamespaceTable(NamespaceArray));

        public ValueTask<bool> IsRegistryNodeAsync(NodeId node, CancellationToken cancellationToken) => new(IsRegistry);

        public NodeId? AbstractType { get; set; }
        public List<NodeId> CheckedTypes { get; } = [];
        public ValueTask<bool> IsConcreteObjectTypeAsync(NodeId type, CancellationToken cancellationToken)
        {
            CheckedTypes.Add(type);
            return new(AbstractType is not { } invalid || type != invalid);
        }

        public ValueTask<bool> IsTypeOrSubtypeAsync(NodeId actualType, NodeId declaredType,
            CancellationToken cancellationToken) => new(actualType == declaredType ||
                Subtypes.Contains((actualType, declaredType)));

        public ValueTask<bool> IsReferenceTypeOrSubtypeAsync(NodeId actualType, NodeId declaredType,
            CancellationToken cancellationToken)
        {
            ReferenceTypeChecks.Add(actualType);
            return ReferenceTypeFailures.TryGetValue(actualType, out var failure)
                ? throw failure
                : new(actualType == declaredType || Subtypes.Contains((actualType, declaredType)));
        }

        public ValueTask<OpcUaBrowsePage> BrowseAsync(NodeId node, CancellationToken cancellationToken)
        {
            BeforeBrowse?.Invoke(node);
            BrowsedNodes.Add(node);
            if (node == SingleGroupRoot)
            {
                var entries = BrowsePages.TryGetValue(File, out var configured) && configured.Count > 0
                    ? configured.Count == 1 ? configured.Peek() : configured.Dequeue()
                    : Pages.Dequeue();
                JsonValues["single:CollectionName"] = StringValue("teams");
                BrowsePages[TeamsView] = new([new([VariableRef("CollectionName", "single"), .. entries.References],
                    entries.ContinuationPoint)]);
                return new(new OpcUaBrowsePage([TypedObjectRef("folder", TeamsView, GroupCollectionType)]));
            }
            if (BrowsePages.TryGetValue(node, out var pages) && pages.Count > 0)
            {
                var page = pages.Count == 1 ? pages.Peek() : pages.Dequeue();
                if (CollectionTypes is { } types && (node == File || collectionOwners.Contains(node)))
                {
                    page = ArrangeCollectionFolders(node, page, types);
                }
                return new(page);
            }
            return new(Pages.Dequeue());
        }

        private OpcUaBrowsePage ArrangeCollectionFolders(NodeId owner, OpcUaBrowsePage page, OpcUaRegistryTypeMap types)
        {
            var folderType = owner == File ? types.GroupCollectionType : types.ResourceCollectionType;
            if (page.References.Any(reference => reference.TypeDefinition == folderType))
            {
                return page;
            }

            var collections = owner == File
                ? types.GroupTypes.Select(pair => (Name: pair.Key, Type: pair.Value))
                : types.ResourceTypes.Select(pair => (Name: pair.Key.ResourceCollection, Type: pair.Value.ResourceType));
            var references = page.References.ToList();
            foreach (var (name, type) in collections)
            {
                var entries = page.References.Where(reference => reference.NodeClass == NodeClass.Object &&
                    reference.TypeDefinition == type).ToArray();
                if (owner == File)
                {
                    collectionOwners.UnionWith(entries.Select(static entry => entry.Target));
                }
                var prefix = $"collection:{owner.IdentifierAsString}:{name}";
                var folder = new NodeId(prefix, 1);
                JsonValues[prefix + ":CollectionName"] = StringValue(name);
                BrowsePages[folder] = new([new([VariableRef("CollectionName", prefix), .. entries])]);
                references.RemoveAll(entries.Contains);
                references.Add(TypedObjectRef(prefix, folder, folderType));
            }
            return new(references, page.ContinuationPoint);
        }

        public ValueTask<OpcUaBrowsePage> BrowseNextAsync(byte[] continuationPoint, bool release, CancellationToken cancellationToken)
        {
            if (release)
            {
                Released.Add(continuationPoint);
                return ReleaseFailure is null ? new(new OpcUaBrowsePage([])) : throw ReleaseFailure;
            }
            if (NextPage is not null) { return NextPage(continuationPoint, cancellationToken); }
            return BrowseNextFailure is null ? new(Pages.Dequeue()) : throw BrowseNextFailure;
        }

        public ValueTask<uint> OpenAsync(NodeId file, byte mode, CancellationToken cancellationToken)
        {
            FileOperations.Add($"Open:{mode}");
            if (AdvanceMetadataRevisionOnOpen && !metadataRevisionAdvanced &&
                file.IdentifierAsString == "Metadata")
            {
                metadataPropertySnapshot = JsonValues.Where(pair => pair.Key.StartsWith("metadata:", StringComparison.Ordinal))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                metadataChunkSnapshot = new(Chunks.Select(chunk => chunk.ToArray()));
                JsonValues["metadata:Name"] = Value("\"Advanced metadata revision\"", BuiltInType.String);
                Chunks.Clear();
                Chunks.Add(MetadataRevisionAfterOpen ??
                    System.Text.Encoding.UTF8.GetBytes("""{"name":"Advanced metadata revision"}"""));
                Chunks.Add([]);
                metadataRevisionAdvanced = true;
            }
            Opened++;
            LastOpenedFile = file;
            OpenedFiles.Add(file);
            OpenMode = mode;
            AfterOpen?.Invoke();
            return new(7u);
        }

        public ValueTask<byte[]> ReadAsync(NodeId file, uint handle, int length, CancellationToken cancellationToken)
        {
            FileReads++;
            FileReadHandles.Add((file, handle));
            FileReadLengths.Add(length);
            if (ReadFailure is not null)
            {
                throw ReadFailure;
            }
            var chunk = file.IdentifierAsString == "Metadata" && metadataChunkSnapshot is not null
                ? metadataChunkSnapshot.Dequeue()
                : Chunks[0];
            if (file.IdentifierAsString != "Metadata" || metadataChunkSnapshot is null)
            {
                Chunks.RemoveAt(0);
            }
            AfterRead?.Invoke();
            return new(chunk);
        }

        public ValueTask SetPositionAsync(NodeId file, uint handle, ulong position,
            CancellationToken cancellationToken)
        {
            FileOperations.Add($"Position:{handle}");
            if (PositionFailure is not null)
            {
                throw PositionFailure;
            }
            LastPositionFile = file;
            LastPositionHandle = handle;
            Position = position;
            PositionedFiles.Add(file);
            AfterPosition?.Invoke();
            return default;
        }

        public ValueTask WriteAsync(NodeId file, uint handle, byte[] data, CancellationToken cancellationToken)
        {
            FileOperations.Add($"Write:{handle}");
            if (WriteFailure is not null)
            {
                throw WriteFailure;
            }
            LastWrittenFile = file;
            LastWrittenHandle = handle;
            WrittenFiles.Add(file);
            WrittenChunks.Add(data);
            AfterWrite?.Invoke();
            return default;
        }

        public ValueTask WriteValueAsync(NodeId variable, Variant value, CancellationToken cancellationToken)
        {
            if (WriteValueFailure is not null)
            {
                throw WriteValueFailure;
            }
            WrittenValues.Add((variable, value));
            return default;
        }

        public ValueTask<IReadOnlyList<Variant>> CallMethodAsync(NodeId target, string methodBrowseName,
            IReadOnlyList<Variant> inputArguments, CancellationToken cancellationToken)
        {
            MethodCalls.Add((target, methodBrowseName, inputArguments.ToArray()));
            if (MethodFailure is not null)
            {
                throw MethodFailure;
            }
            AfterMethod?.Invoke();
            return new(MethodOutputs.TryGetValue(methodBrowseName, out var outputs) ? outputs : []);
        }

        public string SpecVersion { get; init; } = "1.0-rc4";
        public OpcUaJsonValue JsonValue { get; init; } = Value("42", BuiltInType.UInt32);

        public ValueTask<string> ReadStringAsync(NodeId variable, CancellationToken cancellationToken)
        {
            var value = StringValues.TryGetValue(variable.IdentifierAsString, out var found) ? found : SpecVersion;
            AfterStringRead?.Invoke(variable);
            return new(value);
        }
        public ValueTask<OpcUaJsonValue> ReadJsonValueAsync(NodeId variable, CancellationToken cancellationToken)
        {
            JsonValueReads.Add(variable);
            BeforeJsonRead?.Invoke(variable);
            if (Opened > Closed)
            {
                PropertyReadsWhileFileOpen.Add((variable.IdentifierAsString, LastOpenedFile));
            }
            if (Opened > Closed && LastOpenedFile.IdentifierAsString == "Metadata" &&
                metadataPropertySnapshot is not null &&
                metadataPropertySnapshot.TryGetValue(variable.IdentifierAsString, out var pinnedValue))
            {
                return new(pinnedValue);
            }
            return new(JsonValues.TryGetValue(variable.IdentifierAsString, out var value) ? value : JsonValue);
        }
        public OpcUaRegistryOriginValue? OriginValue { get; set; }
        public List<(NodeId Variable, NodeId DataType)> OriginReads { get; } = [];
        public ValueTask<OpcUaRegistryOriginValue> ReadRegistryOriginAsync(NodeId variable, NodeId expectedDataType,
            CancellationToken cancellationToken)
        {
            OriginReads.Add((variable, expectedDataType));
            return new(OriginValue ?? throw new InvalidOperationException("No origin fixture supplied."));
        }

        public List<NodeId> ExpandedNodeIdReads { get; } = [];
        public ValueTask<ExpandedNodeId> ReadExpandedNodeIdAsync(NodeId variable, CancellationToken cancellationToken)
        {
            ExpandedNodeIdReads.Add(variable);
            return new(ExpandedNodeIds[variable.IdentifierAsString]);
        }

        public Action? BeforeMapExternalNodeId { get; set; }
        public ValueTask<OpcUaExternalNodeId> MapExternalNodeIdAsync(ExpandedNodeId nodeId,
            CancellationToken cancellationToken)
        {
            BeforeMapExternalNodeId?.Invoke();
            return new(ExternalNodeIdMappings[nodeId]);
        }

        public ValueTask CloseAsync(NodeId file, uint handle, CancellationToken cancellationToken)
        {
            FileOperations.Add($"Close:{handle}");
            CloseToken = cancellationToken;
            Closed++;
            ClosedFiles.Add(file);
            FileClosedHandles.Add((file, handle));
            LastClosedHandle = handle;
            BeforeClose?.Invoke();
            if (file.IdentifierAsString == "Metadata")
            {
                metadataPropertySnapshot = null;
                metadataChunkSnapshot = null;
            }
            if (CloseFailure is not null)
            {
                throw CloseFailure;
            }
            AfterClose?.Invoke();
            return default;
        }

    }

    [Test]
    public async Task RegistryContentsCannotBeBrowsedBeforeSpecVersionIsAccepted()
    {
        var reader = new OpcUaRegistryReader(new FakeSession());

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.BrowseAllAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedVersion);
    }

    [Test]
    public async Task FileContentsCannotBeReadBeforeSpecVersionIsAccepted()
    {
        var session = new FakeSession();
        var reader = new OpcUaRegistryReader(session);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ReadFileAsync(File));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedVersion);
        await Assert.That(session.OpenMode).IsEqualTo((byte)0);
    }

    [Test]
    [Arguments("missing")]
    [Arguments("wrong-type")]
    [Arguments("duplicate")]
    public async Task ReaderExplicitVersionRejectsInvalidVersionsContainer(string scenario)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
        session.Pages.Enqueue(scenario switch
        {
            "wrong-type" => new OpcUaBrowsePage([
                TypedObjectRef("Versions", VersionsNode, new NodeId("OtherType", 1))]),
            "duplicate" => new OpcUaBrowsePage([
                TypedObjectRef("Versions", VersionsNode, ResourceVersionsType),
                TypedObjectRef("Versions", new NodeId("duplicate-versions", 1), ResourceVersionsType)]),
            _ => new OpcUaBrowsePage([])
        });

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourcePropertiesAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, "v2",
                ResourceVersionsType));

        await Assert.That(error!.Code).IsEqualTo(
            scenario == "duplicate" ? FederationErrorCode.Ambiguous : FederationErrorCode.NotFound);
        await Assert.That(NodeIdTrace(session.BrowsedNodes)).IsEqualTo(
            "Model|Model|group-team-a|logical-schema-a");
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model");
    }

    [Test]
    public async Task WriterDocumentReplacementTargetsDefaultOrExactVersion()
    {
        var (session, writer) = await WriterForResource();

        await writer.ReplaceResourceDocumentAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, new byte[] { 3, 4 });
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|logical-schema-a");
        await Assert.That(session.WrittenChunks.Single())
            .IsEquivalentTo(new byte[] { 3, 4 }, EqualityComparer<byte>.Default);
        await Assert.That(NodeIdTrace(session.WrittenFiles)).IsEqualTo("logical-schema-a");
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|logical-schema-a");
        QueueDocumentSelection(session, explicitVersion: true);
        await writer.ReplaceResourceDocumentAsync(
            GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType,
            new byte[] { 7, 8 }, "v2", ResourceVersionsType);

        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|logical-schema-a|schema-a-v2");
        await Assert.That(NodeIdTrace(session.WrittenFiles)).IsEqualTo("logical-schema-a|schema-a-v2");
        await Assert.That(session.WrittenChunks[0]).IsEquivalentTo(new byte[] { 3, 4 }, EqualityComparer<byte>.Default);
        await Assert.That(session.WrittenChunks[1]).IsEquivalentTo(new byte[] { 7, 8 }, EqualityComparer<byte>.Default);
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|logical-schema-a|schema-a-v2");
    }

    [Test]
    public async Task ReaderSeparatesLogicalMetaAttributesFromVersionAttributes()
    {
        var logicalMetaLabels = new NodeId("logical-meta-labels", 1);
        var logicalLabels = new NodeId("logical-labels", 1);
        var exactVersionLabels = new NodeId("default-version-labels", 1);
        var session = new FakeSession
        {
            JsonValues =
            {
                ["meta-epoch:MetaEpoch"] = Value("17", BuiltInType.UInt32),
                ["logical-epoch:Epoch"] = Value("41", BuiltInType.UInt32),
                ["exact-epoch:Epoch"] = Value("99", BuiltInType.UInt32)
            },
            StringValues =
            {
                ["meta-label:region"] = "logical-meta-only",
                ["logical-label:region"] = "logical-delegated-label",
                ["exact-version-label:region"] = "exact-version-label"
            }
        };
        var reader = await ModelReader(session);
        session.Pages.Enqueue(new([VariableRef("MetaEpoch", "meta-epoch")]));
        var metaEpoch = await reader.ReadJsonValueComponentAsync(LogicalResourceNode, "MetaEpoch");
        session.Pages.Enqueue(new([VariableRef("Epoch", "logical-epoch")]));
        var logicalEpoch = await reader.ReadJsonValueComponentAsync(LogicalResourceNode, "Epoch");
        session.Pages.Enqueue(new([VariableRef("Epoch", "exact-epoch")]));
        var exactEpoch = await reader.ReadJsonValueComponentAsync(DefaultVersionNode, "Epoch");
        session.Pages.Enqueue(new([
            new OpcUaReference(logicalMetaLabels, new QualifiedName("MetaLabels", 1),
                NodeClass.Object, AttributesType),
            new OpcUaReference(logicalLabels, new QualifiedName("Labels", 1),
                NodeClass.Object, AttributesType)
        ]));
        session.Pages.Enqueue(new([
            new OpcUaReference(new NodeId("logical-label:region", 1), new QualifiedName("region", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ]));
        var labels = await reader.ReadAttributesAsync(LogicalResourceNode, AttributesType);
        session.Pages.Enqueue(new([
            new OpcUaReference(exactVersionLabels, new QualifiedName("Labels", 1),
                NodeClass.Object, AttributesType)
        ]));
        session.Pages.Enqueue(new([
            new OpcUaReference(new NodeId("exact-version-label:region", 1), new QualifiedName("region", 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, ReferenceTypeIds.HasProperty)
        ]));
        var exactLabels = await reader.ReadAttributesAsync(DefaultVersionNode, AttributesType);
        // The current convenience API selects Labels only. Resolve MetaLabels through
        // the public browse/read APIs rather than pretending it is a separate Meta entity.
        session.Pages.Enqueue(new([
            new OpcUaReference(logicalLabels, new QualifiedName("Labels", 1),
                NodeClass.Object, AttributesType),
            new OpcUaReference(logicalMetaLabels, new QualifiedName("MetaLabels", 1),
                NodeClass.Object, AttributesType)
        ]));
        var logicalChildren = await reader.BrowseAllAsync(LogicalResourceNode);
        var metaLabels = logicalChildren.Single(child => child.BrowseName.Name == "MetaLabels");
        session.Pages.Enqueue(new([
            new OpcUaReference(new NodeId("meta-label:region", 1), new QualifiedName("region", 1),
                NodeClass.Variable)
        ]));
        var metaRegion = await reader.ReadStringComponentAsync(metaLabels.Target, "region");

        await Assert.That(metaEpoch.GetUInt32()).IsEqualTo(17u);
        await Assert.That(logicalEpoch.GetUInt32()).IsEqualTo(41u);
        await Assert.That(exactEpoch.GetUInt32()).IsEqualTo(99u);
        await Assert.That(labels.GetProperty("region").GetString()).IsEqualTo("logical-delegated-label");
        await Assert.That(exactLabels.GetProperty("region").GetString()).IsEqualTo("exact-version-label");
        await Assert.That(metaLabels.Target).IsEqualTo(logicalMetaLabels);
        await Assert.That(metaRegion).IsEqualTo("logical-meta-only");
        await Assert.That(NodeIdTrace(session.BrowsedNodes)).IsEqualTo(
            "Model|Model|logical-schema-a|logical-schema-a|schema-a-default-v1|" +
            "logical-schema-a|logical-labels|schema-a-default-v1|default-version-labels|" +
            "logical-schema-a|logical-meta-labels");
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model");
    }

    [Test]
    public async Task ReaderResourceCollectionHandlesEmptyAndSingletonLogicalResources()
    {
        foreach (var count in new[] { 0, 1 })
        {
            var session = new FakeSession
            {
                JsonValues =
                {
                    ["logical:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                    ["logical:VersionId"] = Value("\"v1\"", BuiltInType.String),
                    ["logical:Xid"] = Value("\"/teams/team-a/schemas/schema-a\"", BuiltInType.String),
                    ["logical:Epoch"] = Value("4", BuiltInType.UInt32),
                    ["logical:Name"] = Value("\"Schema A delegated default\"", BuiltInType.String),
                    ["logical:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                    ["logical:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                    ["default:Epoch"] = Value("99", BuiltInType.UInt32)
                }
            };
            var reader = await ModelReader(session);
            session.Pages.Enqueue(new(count == 0
                ? Array.Empty<OpcUaReference>()
                : [TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)]));
            if (count == 1)
            {
                session.Pages.Enqueue(new([
                    VariableRef("ResourceId", "logical"), VariableRef("VersionId", "logical"),
                    VariableRef("Xid", "logical"), VariableRef("Epoch", "logical"),
                    VariableRef("Name", "logical"), VariableRef("CreatedAt", "logical"),
                    VariableRef("ModifiedAt", "logical")
                ]));
            }

            var resources = await reader.ReadResourceCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", ResourceType);

            await Assert.That(resources.GetArrayLength()).IsEqualTo(count);
            if (count == 1)
            {
                await Assert.That(resources[0].GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
                await Assert.That(resources[0].GetProperty("versionid").GetString()).IsEqualTo("v1");
                await Assert.That(resources[0].GetProperty("epoch").GetUInt32()).IsEqualTo(4u);
                await Assert.That(session.BrowsedNodes.Count(node => node == LogicalResourceNode)).IsEqualTo(1);
                await Assert.That(session.BrowsedNodes.Contains(DefaultVersionNode)).IsFalse();
            }
        }
    }

    [Test]
    public async Task ReaderVersionCollectionPreservesEmptySingletonAndMembersRegardlessOfBrowseOrder()
    {
        foreach (var count in new[] { 0, 1, 2 })
        {
            var session = new FakeSession
            {
                JsonValues =
                {
                    ["v1:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                    ["v1:VersionId"] = Value("\"v1\"", BuiltInType.String),
                    ["v1:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v1\"", BuiltInType.String),
                    ["v1:Epoch"] = Value("4", BuiltInType.UInt32),
                    ["v1:Name"] = Value("\"Schema A v1\"", BuiltInType.String),
                    ["v1:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                    ["v1:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime),
                    ["v2:ResourceId"] = Value("\"schema-a\"", BuiltInType.String),
                    ["v2:VersionId"] = Value("\"v2\"", BuiltInType.String),
                    ["v2:Xid"] = Value("\"/teams/team-a/schemas/schema-a/versions/v2\"", BuiltInType.String),
                    ["v2:Epoch"] = Value("5", BuiltInType.UInt32),
                    ["v2:Name"] = Value("\"Schema A v2\"", BuiltInType.String),
                    ["v2:CreatedAt"] = Value("\"2026-01-02T03:04:05Z\"", BuiltInType.DateTime),
                    ["v2:ModifiedAt"] = Value("\"2026-01-03T03:04:05Z\"", BuiltInType.DateTime)
                }
            };
            var reader = await ModelReader(session);
            session.Pages.Enqueue(new([
                TypedObjectRef("schema-a", LogicalResourceNode, ResourceType),
                TypedObjectRef("schema-b", new NodeId("logical-schema-b", 1), ResourceType)
            ]));
            session.Pages.Enqueue(new([TypedObjectRef("Versions", VersionsNode, ResourceVersionsType)]));
            var versions = new List<OpcUaReference>();
            string[] versionIds = count == 2 ? ["v2", "v1"] : count == 1 ? ["v1"] : [];
            foreach (var versionId in versionIds)
            {
                versions.Add(TypedObjectRef(versionId,
                    versionId == "v1" ? DefaultVersionNode : VersionTwoNode, ResourceType));
            }
            session.Pages.Enqueue(new(versions));
            foreach (var versionId in versionIds)
            {
                session.Pages.Enqueue(new([
                    VariableRef("ResourceId", versionId), VariableRef("VersionId", versionId),
                    VariableRef("Xid", versionId), VariableRef("Epoch", versionId),
                    VariableRef("Name", versionId), VariableRef("CreatedAt", versionId),
                    VariableRef("ModifiedAt", versionId)
                ]));
            }

            var actual = await reader.ReadVersionCollectionAsync(
                GroupNode, "/teams/team-a", "schemas", "schema-a", ResourceType, ResourceVersionsType);
            var byVersionId = actual.EnumerateArray().ToDictionary(
                item => item.GetProperty("versionid").GetString()!, StringComparer.Ordinal);

            await Assert.That(actual.GetArrayLength()).IsEqualTo(count);
            if (count >= 1)
            {
                await Assert.That(byVersionId["v1"].GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
                await Assert.That(byVersionId["v1"].GetProperty("xid").GetString())
                    .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
                await Assert.That(byVersionId["v1"].GetProperty("epoch").GetUInt32()).IsEqualTo(4u);
            }
            if (count == 2)
            {
                await Assert.That(byVersionId["v2"].GetProperty("xid").GetString())
                    .IsEqualTo("/teams/team-a/schemas/schema-a/versions/v2");
                await Assert.That(byVersionId["v2"].GetProperty("epoch").GetUInt32()).IsEqualTo(5u);
            }
            await Assert.That(session.BrowsedNodes.Contains(VersionsNode)).IsTrue();
            await Assert.That(session.BrowsedNodes.Contains(new NodeId("logical-schema-b", 1))).IsFalse();
        }
    }

    [Test]
    public async Task WriterCreateAndGetOrCreateRejectMalformedOutputs()
    {
        var cases = new[]
        {
            (Method: "CreateResource", Outputs: (IReadOnlyList<Variant>)[new Variant(new NodeId("wrong", 1))]),
            (Method: "GetOrCreateResource", Outputs: (IReadOnlyList<Variant>)[
                new Variant(new NodeId("schema-a", 1)), new Variant("v1"), new Variant(7u)]),
            (Method: "GetOrCreateGroup", Outputs: (IReadOnlyList<Variant>)[
                new Variant(new NodeId("team-a", 1)), new Variant("not-a-bool")])
        };

        foreach (var (method, outputs) in cases)
        {
            var (session, writer) = await WriterForResource();
            session.MethodOutputs[method] = outputs;
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
            {
                switch (method)
                {
                    case "CreateResource":
                        _ = await writer.CreateResourceAsync(GroupNode, "schema-a", "v1");
                        break;
                    case "GetOrCreateResource":
                        _ = await writer.GetOrCreateResourceAsync(GroupNode, "schema-a", "v1");
                        break;
                    default:
                        _ = await writer.GetOrCreateGroupAsync(File, "team-a");
                        break;
                }
            });

            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(session.MethodCalls.Single().Method).IsEqualTo(method);
            await Assert.That(session.MethodCalls.Single().Target).IsEqualTo(
                method == "GetOrCreateGroup" ? File : GroupNode);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FederationMetadataCollectionPreservesValuesAndOptionalPresence(
        bool includeOptionalMembers)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers);

        var result = await source.ReadAsync(new(FederationOperation.Collection,
            "/teams/team-a/schemas"));

        var entities = result.Metadata.GetProperty("entities");
        await Assert.That(result.Metadata.GetProperty("kind").GetString()).IsEqualTo("collection");
        await Assert.That(result.Metadata.GetProperty("complete").GetBoolean()).IsTrue();
        await Assert.That(entities.EnumerateObject().Select(property => property.Name))
            .IsEquivalentTo(["metadata-a"], StringComparer.Ordinal);
        await AssertMetadataOnlyProjection(entities.GetProperty("metadata-a"), includeOptionalMembers);
        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities|Metadata");
        await Assert.That(session.Chunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FederationMetadataEntityPreservesValuesAndOptionalPresence(
        bool includeOptionalMembers)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers);

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/metadata-a"));

        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(result.SelectedXid).IsEqualTo("/teams/team-a/schemas/metadata-a");
        await Assert.That(result.Metadata.GetProperty("kind").GetString()).IsEqualTo("resource");
        await AssertMetadataOnlyProjection(entity, includeOptionalMembers);
        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities|Metadata");
        await Assert.That(session.Chunks.Count).IsEqualTo(0);
        await Assert.That(session.PropertyReadsWhileFileOpen)
            .Contains(("metadata:ResourceId", new NodeId("Metadata", 1)));
        await Assert.That(session.PropertyReadsWhileFileOpen)
            .Contains(("metadata:VersionId", new NodeId("Metadata", 1)));
        await Assert.That(session.FileReadHandles)
            .Contains((new NodeId("Metadata", 1), 7u));
        await Assert.That(session.FileClosedHandles)
            .Contains((new NodeId("Metadata", 1), 7u));
    }

    [Test]
    public async Task MetadataOnlyWildcardAttributesComeFromTheMetadataFile()
    {
        var contexts = new List<OpcUaPropertyMappingContext>();
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false, includeWildcard: true,
            wildcardPropertyMapping: context =>
            {
                contexts.Add(context);
                return true;
            });
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes(
            """{"vendorcode":"from-file","meta":{"vendorflag":true}}""");
        var resource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[resource] = new([new([
            .. session.BrowsePages[resource].Peek().References,
            VariableRef("VendorCode", "metadata")
        ])]);
        session.JsonValues["metadata:VendorCode"] = Value("\"from-property\"", BuiltInType.String);

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/metadata-a"));

        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(entity.GetProperty("vendorcode").GetString()).IsEqualTo("from-file");
        await Assert.That(entity.GetProperty("meta").GetProperty("vendorflag").GetBoolean()).IsTrue();
        await Assert.That(contexts).IsEmpty();
        await Assert.That(session.JsonValueReads).DoesNotContain(new NodeId("metadata:VendorCode", 1));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task MetadataOnlyProjectionRequiresPropertyIdentifiers(bool collection, bool hasProperty)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var node = new NodeId("metadata-resource-a", 1);
        var references = session.BrowsePages[node].Peek().References
            .Where(reference => hasProperty || reference.BrowseName.Name != "ResourceId").ToList();
        references.Insert(0, DataVariableRef("ResourceId", "data"));
        references.Add(DataVariableRef("Name", "data"));
        session.BrowsePages[node] = new([new(references)]);
        var operation = collection ? FederationOperation.Collection : FederationOperation.Entity;
        var path = collection ? "/teams/team-a/schemas" : "/teams/team-a/schemas/metadata-a";

        if (hasProperty)
        {
            var result = await source.ReadAsync(new(operation, path));
            var entity = collection
                ? result.Metadata.GetProperty("entities").GetProperty("metadata-a")
                : result.Metadata.GetProperty("entity");
            await Assert.That(entity.GetProperty("schemaid").GetString()).IsEqualTo("metadata-a");
            await Assert.That(entity.GetProperty("name").GetString()).IsEqualTo("Metadata resource");
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await source.ReadAsync(new(operation, path)));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(session.JsonValueReads.Any(nodeId => nodeId.IdentifierAsString.StartsWith("data:", StringComparison.Ordinal)))
            .IsFalse();
    }

    [Test]
    [Arguments(FederationOperation.Collection, "/teams/team-a/schemas", "Label", false)]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/metadata-a", "Label", false)]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/metadata-a/versions/metadata-v1", "Label", false)]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/metadata-a", "ContentType", false)]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/metadata-a", "NAME", true)]
    [Arguments(FederationOperation.Collection, "/teams/team-a/schemas", "SCHEMAID", true)]
    public async Task MetadataOnlyProjectionChecksOnlyPropertiesSelectedAlongsideTheFile(
        FederationOperation operation, string path, string browseName, bool selected)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var resource = new NodeId("metadata-resource-a", 1);
        var restrictedType = new NodeId("RestrictedReferenceType", 1);
        var restrictedProperty = new NodeId("restricted:" + browseName, 1);
        var denied = new FederationException(FederationErrorCode.PolicyDenied, "ReferenceType browse denied.");
        session.ReferenceTypeFailures[restrictedType] = denied;
        session.BrowsePages[resource] = new([new([
            .. session.BrowsePages[resource].Peek().References,
            new OpcUaReference(restrictedProperty, new QualifiedName(browseName, 1),
                NodeClass.Variable, VariableTypeIds.PropertyType, restrictedType)
        ])]);

        if (selected)
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await source.ReadAsync(new(operation, path)));

            await Assert.That(ReferenceEquals(error, denied)).IsTrue();
            await Assert.That(session.ReferenceTypeChecks).Contains(restrictedType);
        }
        else
        {
            var result = await source.ReadAsync(new(operation, path));
            var entity = operation == FederationOperation.Collection
                ? result.Metadata.GetProperty("entities").GetProperty("metadata-a")
                : result.Metadata.GetProperty("entity");

            await Assert.That(entity.GetProperty("label").GetString()).IsEqualTo("metadata label");
            await Assert.That(session.ReferenceTypeChecks).DoesNotContain(restrictedType);
            await Assert.That(session.JsonValueReads).DoesNotContain(restrictedProperty);
            await Assert.That(session.FileClosedHandles).Contains((new NodeId("Metadata", 1), 7u));
        }
    }

    [Test]
    public async Task FederationMetadataReadUsesPropertiesAndFileFromPinnedRevision()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.AdvanceMetadataRevisionOnOpen = true;

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/metadata-a"));

        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(entity.GetProperty("name").GetString()).IsEqualTo("Metadata resource");
        await Assert.That(entity.GetProperty("label").GetString()).IsEqualTo("metadata label");
        await Assert.That(session.JsonValues["metadata:Name"].Value.GetString())
            .IsEqualTo("Advanced metadata revision");
    }

    [Test]
    public async Task FederationMetadataVersionIsSelectedByObservedVersionId()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var observedVersionId = session.JsonValues["metadata:VersionId"].Value.GetString()!;

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            $"/teams/team-a/schemas/metadata-a/versions/{Uri.EscapeDataString(observedVersionId)}"));

        var version = result.Metadata.GetProperty("entity");
        await Assert.That(result.SelectedXid)
            .IsEqualTo("/teams/team-a/schemas/metadata-a/versions/metadata-v1");
        await Assert.That(version.GetProperty("schemaid").GetString()).IsEqualTo("metadata-a");
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo(observedVersionId);
        await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(version.GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/metadata-a/versions/metadata-v1");
        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.ValueKind).IsEqualTo(JsonValueKind.Undefined);
    }

    [Test]
    public async Task FederationMetadataVersionDoesNotResolveUnobservedVersionId()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var readsBefore = session.FileReads;
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a/versions/not-observed")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(session.FileReads).IsEqualTo(readsBefore + 2);
        await Assert.That(session.Opened).IsEqualTo(openedBefore + 1);
        await Assert.That(session.Closed).IsEqualTo(closedBefore + 1);
    }

    [Test]
    public async Task FederationMetadataReadRejectsMissingResourceIdProperty()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var metadataResource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[metadataResource] = new([new(session.BrowsePages[metadataResource].Peek().References
            .Where(reference => reference.BrowseName.Name != "ResourceId").ToArray())]);
        var readsBefore = session.FileReads;
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.FileReads).IsEqualTo(readsBefore);
        await Assert.That(session.Opened).IsEqualTo(openedBefore + 1);
        await Assert.That(session.Closed).IsEqualTo(closedBefore + 1);
    }

    [Test]
    [Arguments("\"/teams/team-a/schemas/other\"", BuiltInType.String)]
    [Arguments("42", BuiltInType.UInt32)]
    public async Task FederationMetadataReadRejectsInvalidXidProperty(string json, BuiltInType builtInType)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.JsonValues["metadata:Xid"] = Value(json, builtInType);
        var readsBefore = session.FileReads;
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.FileReads).IsEqualTo(readsBefore);
        await Assert.That(session.Opened).IsEqualTo(openedBefore + 1);
        await Assert.That(session.Closed).IsEqualTo(closedBefore + 1);
    }

    [Test]
    [Arguments("\"different\"", BuiltInType.String)]
    [Arguments("42", BuiltInType.UInt32)]
    public async Task FederationMetadataCollectionRejectsInvalidResourceIdProperty(
        string json, BuiltInType builtInType)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.JsonValues["metadata:ResourceId"] = Value(json, builtInType);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Collection,
                "/teams/team-a/schemas")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationMetadataCollectionRejectsMissingResourceIdProperty()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var metadataResource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[metadataResource] = new([new(session.BrowsePages[metadataResource].Peek().References
            .Where(reference => reference.BrowseName.Name != "ResourceId").ToArray())]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Collection,
                "/teams/team-a/schemas")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationMetadataCollectionRejectsDuplicateResourceIds()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var groupReferences = session.BrowsePages[GroupNode].Peek().References;
        session.BrowsePages[GroupNode] = new([new([
            .. groupReferences,
            TypedObjectRef("metadata-a", new NodeId("metadata-resource-duplicate", 1),
                new NodeId("MetadataResourceType", 1))
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Collection,
                "/teams/team-a/schemas")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationMetadataCollectionRejectsEmptyResourceId()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var groupReferences = session.BrowsePages[GroupNode].Peek().References;
        var resource = groupReferences.Single(reference => reference.BrowseName.Name == "metadata-a");
        session.BrowsePages[GroupNode] = new([new([
            .. groupReferences.Where(reference => reference.BrowseName.Name != "metadata-a"),
            resource with { BrowseName = new QualifiedName("", 1) }
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Collection,
                "/teams/team-a/schemas")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationMetadataVersionDoesNotResolveWhenVersionIdIsAbsent()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var metadataResource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[metadataResource] = new([new(session.BrowsePages[metadataResource].Peek().References
            .Where(reference => reference.BrowseName.Name != "VersionId").ToArray())]);
        var readsBefore = session.FileReads;
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a/versions/not-observed")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.FileReads).IsEqualTo(readsBefore + 2);
        await Assert.That(session.Opened).IsEqualTo(openedBefore + 1);
        await Assert.That(session.Closed).IsEqualTo(closedBefore + 1);
    }

    [Test]
    public async Task FederationMetadataVersionRequiresAnObservedVersionIdEvenWhenJsonContainsOne()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var metadataResource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[metadataResource] = new([new(session.BrowsePages[metadataResource].Peek().References
            .Where(reference => reference.BrowseName.Name != "VersionId").ToArray())]);
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes("""{"versionid":"metadata-v1"}""");

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a/versions/metadata-v1")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments("\"\"", BuiltInType.String)]
    [Arguments("42", BuiltInType.UInt32)]
    public async Task FederationMetadataReadRejectsMalformedObservedVersionId(string json, BuiltInType builtInType)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.JsonValues["metadata:VersionId"] = Value(json, builtInType);
        var readsBefore = session.FileReads;
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.FileReads).IsEqualTo(readsBefore);
        await Assert.That(session.Opened).IsEqualTo(openedBefore + 1);
        await Assert.That(session.Closed).IsEqualTo(closedBefore + 1);
    }

    [Test]
    [Arguments("\"different\"", BuiltInType.String)]
    [Arguments("42", BuiltInType.UInt32)]
    public async Task FederationMetadataReadRejectsInvalidResourceIdProperty(string json, BuiltInType builtInType)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.JsonValues["metadata:ResourceId"] = Value(json, builtInType);
        var readsBefore = session.FileReads;
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(session.FileReads).IsEqualTo(readsBefore);
        await Assert.That(session.Opened).IsEqualTo(openedBefore + 1);
        await Assert.That(session.Closed).IsEqualTo(closedBefore + 1);
    }

    [Test]
    public async Task FederationMetadataProjectionDoesNotInventAnUnobservedVersionId()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var metadataResource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[metadataResource] = new([new(session.BrowsePages[metadataResource].Peek().References
            .Where(reference => reference.BrowseName.Name != "VersionId").ToArray())]);

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/metadata-a"));

        await Assert.That(result.Metadata.GetProperty("entity").TryGetProperty("versionid", out _)).IsFalse();
        await Assert.That(result.Metadata.GetProperty("entity").TryGetProperty("isdefault", out _)).IsFalse();
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities|Metadata");
    }

    [Test]
    public async Task FederationMetadataMappingRequiresMaxVersionsOne()
    {
        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenMetadataOnlySource(includeOptionalMembers: false, maxVersions: 2));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task FederationMetadataMappingRequiresHasDocumentFalse()
    {
        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await OpenMetadataOnlySource(includeOptionalMembers: false, hasDocument: true));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task FederationMetadataHasNoMaterializedVersionsCollection()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Collection,
                "/teams/team-a/schemas/metadata-a/versions")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities|Metadata");
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|Metadata");
    }

    [Test]
    public async Task FederationMetadataResourceRejectsNonFileMetadataComponent()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var metadataResource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[metadataResource] = new([new([
            .. session.BrowsePages[metadataResource].Peek().References
                .Where(reference => reference.BrowseName.Name != "Metadata"),
            new(new NodeId("Metadata", 1), new QualifiedName("Metadata", 1), NodeClass.Object,
                new NodeId("FolderType", 1))
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationMetadataResourceRequiresMetadataFileComponent()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var metadataResource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[metadataResource] = new([new(session.BrowsePages[metadataResource].Peek().References
            .Where(reference => reference.BrowseName.Name != "Metadata").ToArray())]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task FederationMetadataReadRejectsNonObjectJson()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes("[]");

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await AssertMetadataFileWasRead(session, openedBefore, closedBefore);
    }

    [Test]
    public async Task FederationMetadataReadRejectsIdentityContradictingMetadataJson()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes("""{"schemaid":"different"}""");

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await AssertMetadataFileWasRead(session, openedBefore, closedBefore);
    }

    [Test]
    public async Task FederationMetadataOnlyUsesTheModelSingularIdForAllViews()
    {
        var (session, source) = await OpenMetadataOnlySource(
            includeOptionalMembers: false, resourceSingular: "artifact");
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References,
            TypedObjectRef("metadata-a", new NodeId("metadata-resource-a", 1), new NodeId("MetadataResourceType", 1))
        ])]);

        var collection = await source.ReadAsync(new(FederationOperation.Collection, "/teams/team-a/schemas"));
        var collectionEntity = collection.Metadata.GetProperty("entities").GetProperty("metadata-a");
        await Assert.That(collectionEntity.GetProperty("artifactid").GetString()).IsEqualTo("metadata-a");
        await Assert.That(collectionEntity.GetProperty("meta").GetProperty("artifactid").GetString())
            .IsEqualTo("metadata-a");
        await Assert.That(collectionEntity.GetProperty("meta").GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/metadata-a/meta");
        await Assert.That(collectionEntity.TryGetProperty("resourceid", out _)).IsFalse();

        session.Chunks.Add(System.Text.Encoding.UTF8.GetBytes("""{"meta":{"epoch":0}}"""));
        session.Chunks.Add([]);
        var version = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/metadata-a/versions/metadata-v1"));
        await Assert.That(version.Metadata.GetProperty("entity").GetProperty("artifactid").GetString())
            .IsEqualTo("metadata-a");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationExportUsesMetadataFilesWithoutInventingDomainDocuments(bool hasMeta)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false, exportReady: true);
        if (!hasMeta)
        {
            session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes("""{"label":"metadata label"}""");
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadExportAsync(0));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
            await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|Metadata");
            return;
        }
        session.Chunks.AddRange(session.Chunks.ToArray());

        var result = await source.ReadExportAsync(0);
        var resource = result.Metadata.GetProperty("entity").GetProperty("teams").GetProperty("team-a")
            .GetProperty("schemas").GetProperty("metadata-a");

        await Assert.That(resource.GetProperty("schemaid").GetString()).IsEqualTo("metadata-a");
        await Assert.That(resource.GetProperty("label").GetString()).IsEqualTo("metadata label");
        await Assert.That(resource.GetProperty("metaurl").GetString())
            .IsEqualTo(resource.GetProperty("meta").GetProperty("self").GetString());
        await Assert.That(resource.TryGetProperty("schema", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("schemabase64", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("schemaurl", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(NodeIdTrace(session.ClosedFiles)).IsEqualTo("Model|Capabilities|Metadata|Metadata");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationMetadataOnlyAliasViewsStayUnexpanded(bool meta)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes(
            """{"label":"delegated","meta":{"xref":"/teams/team-a/schemas/other","readonly":false}}""");

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/metadata-a" + (meta ? "/meta" : "")));
        var entity = result.Metadata.GetProperty("entity");
        var aliasMeta = meta ? entity : entity.GetProperty("meta");

        await Assert.That(entity.GetProperty("schemaid").GetString()).IsEqualTo("metadata-a");
        await Assert.That(entity.GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/metadata-a" + (meta ? "/meta" : ""));
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo("#/entity");
        await Assert.That(aliasMeta.GetProperty("xref").GetString()).IsEqualTo("/teams/team-a/schemas/other");
        await Assert.That(aliasMeta.TryGetProperty("readonly", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("label", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("versionid", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationMetadataOnlyAliasRejectsVersionDocumentViews(bool collection)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes(
            """{"meta":{"xref":"/teams/team-a/schemas/other"}}""");

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await source.ReadAsync(new(collection ? FederationOperation.Collection : FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a/versions" + (collection ? "" : "/metadata-v1"))));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(error.Diagnostic).IsEqualTo("cannot_doc_xref");
    }

    [Test]
    [Arguments("42")]
    [Arguments("null")]
    [Arguments("\"https://example.test/other\"")]
    public async Task FederationMetadataOnlyAliasRejectsMalformedXref(string xref)
    {
        foreach (var request in new[]
        {
            new FederationReadRequest(FederationOperation.Entity, "/teams/team-a/schemas/metadata-a"),
            new FederationReadRequest(FederationOperation.Entity, "/teams/team-a/schemas/metadata-a/meta"),
            new FederationReadRequest(FederationOperation.Entity, "/teams/team-a/schemas/metadata-a/versions/metadata-v1"),
            new FederationReadRequest(FederationOperation.Collection, "/teams/team-a/schemas/metadata-a/versions")
        })
        {
            var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
            session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes("{\"meta\":{\"xref\":" + xref + "}}");

            var error = await Assert.ThrowsAsync<FederationException>(async () => await source.ReadAsync(request));

            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(error.Diagnostic).IsEqualTo("malformed_xref");
        }
    }

    [Test]
    public async Task FederationMetadataOnlyRejectsMetaIdentifierContradictingResource()
    {
        var (session, source) = await OpenMetadataOnlySource(
            includeOptionalMembers: false, resourceSingular: "artifact");
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes(
            """{"meta":{"artifactid":"different"}}""");

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("""{"versionid":"different"}""")]
    [Arguments("""{"isdefault":false}""")]
    public async Task FederationMetadataOnlyRejectsVersionFieldsContradictingObservedVersion(string json)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes(json);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task FederationMetadataOnlyAcceptsMatchingResourceAndMetaIdentities()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes(
            """{"schemaid":"metadata-a","meta":{"schemaid":"metadata-a","xid":"/teams/team-a/schemas/metadata-a/meta"}}""");

        var result = await source.ReadAsync(new(FederationOperation.Entity,
            "/teams/team-a/schemas/metadata-a"));

        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(entity.GetProperty("schemaid").GetString()).IsEqualTo("metadata-a");
        await Assert.That(entity.GetProperty("versionid").GetString()).IsEqualTo("metadata-v1");
        await Assert.That(entity.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(entity.GetProperty("meta").GetProperty("schemaid").GetString()).IsEqualTo("metadata-a");
        await Assert.That(entity.GetProperty("meta").GetProperty("xid").GetString())
            .IsEqualTo("/teams/team-a/schemas/metadata-a/meta");
    }

    [Test]
    public async Task FederationMetadataOnlyRejectsMetaXidContradictingResource()
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes(
            """{"meta":{"xid":"/teams/team-a/schemas/other/meta"}}""");

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Entity,
                "/teams/team-a/schemas/metadata-a")));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(FederationOperation.Entity, "/teams/team-a/schemas/metadata-a")]
    [Arguments(FederationOperation.Collection, "/teams/team-a/schemas")]
    public async Task FederationMetadataOnlyRejectsCollisionWithResourceIdentifier(
        FederationOperation operation, string target)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var resource = new NodeId("metadata-resource-a", 1);
        session.BrowsePages[resource] = new([new([
            .. session.BrowsePages[resource].Peek().References,
            VariableRef("SCHEMAID", "metadata")
        ])]);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(operation, target)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    private static async ValueTask<(FakeSession Session, OpcUaRegistryReadSource Source)>
        OpenMetadataOnlySource(bool includeOptionalMembers, int maxVersions = 1, bool hasDocument = false,
            string resourceSingular = "schema", bool includeWildcard = false,
            Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping = null, bool exportReady = false)
    {
        const string modelTemplate =
            """
            {"groups":{"teams":{"singular":"team","resources":{"schemas":{
              "singular":"schema","hasdocument":false,"maxversions":1,
              "attributes":{
                "label":{"type":"string"},
                "enabled":{"type":"boolean"},
                "rank":{"type":"integer"},
                "nullable":{"type":"any"},
                "empty":{"type":"array","item":{"type":"any"}},
                "ordered":{"type":"array","item":{"type":"any"}},
                "optionaltext":{"type":"string"},
                "optionalnull":{"type":"any"}
              }
            }}}}}
            """;
        var model = modelTemplate.Replace("\"maxversions\":1",
                $"\"maxversions\":{maxVersions}", StringComparison.Ordinal)
            .Replace("\"hasdocument\":false", $"\"hasdocument\":{hasDocument.ToString().ToLowerInvariant()}",
                StringComparison.Ordinal)
            .Replace("\"singular\":\"schema\"", $"\"singular\":\"{resourceSingular}\"", StringComparison.Ordinal);
        if (includeWildcard)
        {
            model = model.Replace("\"attributes\":{", "\"attributes\":{\"*\":\"string\",", StringComparison.Ordinal);
        }
        const string metadataWithOptional =
            """{"label":"metadata label","enabled":false,"rank":0,"nullable":null,"empty":[],"ordered":["second","first"],"optionaltext":"present","optionalnull":null,"meta":{"epoch":0,"readonly":false,"name":"Metadata resource meta"}}""";
        const string metadataWithoutOptional =
            """{"label":"metadata label","enabled":false,"rank":0,"nullable":null,"empty":[],"ordered":["second","first"],"meta":{"epoch":0,"readonly":false,"name":"Metadata resource meta"}}""";

        var session = SourceSession(model);
        if (exportReady)
        {
            session.BrowsePages[File] = new([new(session.BrowsePages[File].Skip(1)
                .SelectMany(page => page.References).ToArray())]);
        }
        var metadataResourceType = new NodeId("MetadataResourceType", 1);
        var metadataResourceNode = new NodeId("metadata-resource-a", 1);

        session.JsonValues["group:GroupId"] = Value("\"team-a\"", BuiltInType.String);
        session.JsonValues["group:Xid"] = Value("\"/teams/team-a\"", BuiltInType.String);
        session.JsonValues["group:Epoch"] = Value("2", BuiltInType.UInt32);
        session.JsonValues["group:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["group:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["group:Name"] = Value("\"Team A\"", BuiltInType.String);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References,
            TypedObjectRef("metadata-a", metadataResourceNode, metadataResourceType)
        ])]);
        session.BrowsePages[metadataResourceNode] = new([new([
            VariableRef("ResourceId", "metadata"), VariableRef("VersionId", "metadata"),
            VariableRef("Xid", "metadata"), VariableRef("Epoch", "metadata"),
            VariableRef("CreatedAt", "metadata"), VariableRef("ModifiedAt", "metadata"),
            VariableRef("Name", "metadata"),
            FileRef("Metadata")
        ])]);
        session.JsonValues["metadata:ResourceId"] = Value("\"metadata-a\"", BuiltInType.String);
        session.JsonValues["metadata:VersionId"] = Value("\"metadata-v1\"", BuiltInType.String);
        session.JsonValues["metadata:Xid"] =
            Value("\"/teams/team-a/schemas/metadata-a\"", BuiltInType.String);
        session.JsonValues["metadata:Epoch"] = Value("0", BuiltInType.UInt32);
        session.JsonValues["metadata:CreatedAt"] =
            Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["metadata:ModifiedAt"] =
            Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["metadata:Name"] = Value("\"Metadata resource\"", BuiltInType.String);
        var source = await OpenSource(session, new(
            new Dictionary<string, NodeId>(StringComparer.Ordinal)
            {
                ["teams"] = new("GroupType", 1)
            },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
            {
                [("teams", "schemas")] = OpcUaResourceTypeBinding.ForMetadataOnly(metadataResourceType)
            },
            AttributesType, GroupCollectionType, ResourceCollectionType), wildcardPropertyMapping: wildcardPropertyMapping);
        session.Chunks.Add(System.Text.Encoding.UTF8.GetBytes(includeOptionalMembers
            ? metadataWithOptional : metadataWithoutOptional));
        session.Chunks.Add(Array.Empty<byte>());
        return (session, source);
    }

    private static async Task AssertMetadataOnlyProjection(JsonElement entity, bool includeOptionalMembers)
    {
        await Assert.That(entity.GetProperty("schemaid").GetString()).IsEqualTo("metadata-a");
        await Assert.That(entity.GetProperty("versionid").GetString()).IsEqualTo("metadata-v1");
        await Assert.That(entity.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(entity.GetProperty("name").GetString()).IsEqualTo("Metadata resource");
        await Assert.That(entity.GetProperty("epoch").GetUInt32()).IsEqualTo(0u);
        await Assert.That(entity.GetProperty("label").GetString()).IsEqualTo("metadata label");
        await Assert.That(entity.GetProperty("enabled").ValueKind).IsEqualTo(JsonValueKind.False);
        await Assert.That(entity.GetProperty("rank").GetInt32()).IsEqualTo(0);
        await Assert.That(entity.GetProperty("nullable").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(entity.GetProperty("empty").ValueKind).IsEqualTo(JsonValueKind.Array);
        await Assert.That(entity.GetProperty("empty").GetArrayLength()).IsEqualTo(0);
        var ordered = entity.GetProperty("ordered");
        await Assert.That(ordered.GetArrayLength()).IsEqualTo(2);
        await Assert.That(ordered[0].GetString()).IsEqualTo("second");
        await Assert.That(ordered[1].GetString()).IsEqualTo("first");
        await Assert.That(entity.TryGetProperty("optionaltext", out var optionalText))
            .IsEqualTo(includeOptionalMembers);
        await Assert.That(entity.TryGetProperty("optionalnull", out var optionalNull))
            .IsEqualTo(includeOptionalMembers);
        if (includeOptionalMembers)
        {
            await Assert.That(optionalText.GetString()).IsEqualTo("present");
            await Assert.That(optionalNull.ValueKind).IsEqualTo(JsonValueKind.Null);
        }

        await Assert.That(entity.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(entity.TryGetProperty("versionsurl", out _)).IsFalse();
        var meta = entity.GetProperty("meta");
        await Assert.That(meta.TryGetProperty("defaultversionurl", out _)).IsFalse();
        await Assert.That(meta.GetProperty("epoch").GetUInt32()).IsEqualTo(0u);
        await Assert.That(meta.GetProperty("readonly").GetBoolean()).IsFalse();
        await Assert.That(meta.GetProperty("name").GetString()).IsEqualTo("Metadata resource meta");
    }

    [Test]
    [Arguments(FederationOperation.Collection, false)]
    [Arguments(FederationOperation.Collection, true)]
    [Arguments(FederationOperation.Entity, false)]
    [Arguments(FederationOperation.Entity, true)]
    public async Task FederationMetadataReadRejectsMalformedUtf8(
        FederationOperation operation, bool incompleteMultibyteSequence)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
        // Replace only the queued metadata payload, after initialization has consumed Model/Capabilities.
        // Keep the invalid bytes raw: decoding them here could silently insert replacement characters.
        byte[] malformed = incompleteMultibyteSequence ? [0xE2] : [0xC3, 0x28];
        session.Chunks[0] = [
            .. System.Text.Encoding.UTF8.GetBytes("{\"label\":\""), .. malformed,
            .. System.Text.Encoding.UTF8.GetBytes("\"}")
        ];
        var target = operation == FederationOperation.Collection
            ? "/teams/team-a/schemas" : "/teams/team-a/schemas/metadata-a";

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(operation, target)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await AssertMetadataFileWasRead(session, openedBefore, closedBefore);
    }

    [Test]
    [Arguments(FederationOperation.Collection, false)]
    [Arguments(FederationOperation.Collection, true)]
    [Arguments(FederationOperation.Entity, false)]
    [Arguments(FederationOperation.Entity, true)]
    public async Task FederationMetadataReadRejectsDuplicateJsonNames(
        FederationOperation operation, bool escapedEquivalentName)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var openedBefore = session.Opened;
        var closedBefore = session.Closed;
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
        // Raw JSON preserves both conflicting members and the escape in the equivalent property name.
        session.Chunks[0] = System.Text.Encoding.UTF8.GetBytes(escapedEquivalentName
            ? """{"label":"first","\u006cabel":"second"}"""
            : """{"label":"first","label":"second"}""");
        var target = operation == FederationOperation.Collection
            ? "/teams/team-a/schemas" : "/teams/team-a/schemas/metadata-a";

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(operation, target)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await AssertMetadataFileWasRead(session, openedBefore, closedBefore);
    }

    private static async Task AssertMetadataFileWasRead(
        FakeSession session, int openedBefore, int closedBefore)
    {
        await Assert.That(session.OpenedFiles.Skip(openedBefore).ToArray())
            .IsEquivalentTo(new NodeId[] { new("Metadata", 1) }, EqualityComparer<NodeId>.Default);
        await Assert.That(session.Opened).IsEqualTo(openedBefore + 1);
        await Assert.That(session.OpenMode).IsEqualTo((byte)1);
        await Assert.That(session.ClosedFiles.Skip(closedBefore).ToArray())
            .IsEquivalentTo(new NodeId[] { new("Metadata", 1) }, EqualityComparer<NodeId>.Default);
        await Assert.That(session.Closed).IsEqualTo(closedBefore + 1);
        await Assert.That(session.Chunks.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FederationMetadataDocumentReadRejectsBeforeFileTransfer(bool exactVersion)
    {
        var (session, source) = await OpenMetadataOnlySource(includeOptionalMembers: false);
        var metadataFile = new NodeId("Metadata", 1);
        var observedVersionId = session.JsonValues["metadata:VersionId"].Value.GetString()!;
        await Assert.That(observedVersionId).IsEqualTo("metadata-v1");
        var target = exactVersion
            ? $"/teams/team-a/schemas/metadata-a/versions/{Uri.EscapeDataString(observedVersionId)}"
            : "/teams/team-a/schemas/metadata-a";
        var domainDocumentFile = new NodeId("metadata-resource-a", 1);
        var openedFilesBefore = session.OpenedFiles.ToArray();
        var openedBefore = session.Opened;

        // Keep nonempty bytes queued so an accidental FileType read is observable,
        // rather than making an empty queue the reason the operation fails.
        byte[] sentinelBytes = [0x53, 0x45, 0x4e, 0x54, 0x49, 0x4e, 0x45, 0x4c];
        session.Chunks.Clear();
        session.Chunks.AddRange([sentinelBytes, Array.Empty<byte>()]);
        var chunksBefore = session.Chunks.Select(chunk => chunk.ToArray()).ToArray();

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await source.ReadAsync(new(FederationOperation.Document,
                target)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(session.Opened).IsEqualTo(openedBefore);
        await Assert.That(session.OpenedFiles.ToArray())
            .IsEquivalentTo(openedFilesBefore, EqualityComparer<NodeId>.Default);
        var openedAfter = session.OpenedFiles.Skip(openedFilesBefore.Length).ToArray();
        await Assert.That(openedAfter).IsEmpty();
        await Assert.That(openedAfter.Contains(metadataFile)).IsFalse();
        await Assert.That(openedAfter.Contains(domainDocumentFile)).IsFalse();

        await Assert.That(session.Chunks.Count).IsEqualTo(chunksBefore.Length);
        for (var index = 0; index < chunksBefore.Length; index++)
        {
            await Assert.That(session.Chunks[index])
                .IsEquivalentTo(chunksBefore[index], EqualityComparer<byte>.Default);
        }
    }

    [Test]
    public async Task VerifyRegistryRootAsyncReturnsTheExactRegistryNodeId()
    {
        var root = new NodeId("Registry", 1);
        var reader = new OpcUaRegistryReader(new FakeSession());

        var verified = await reader.VerifyRegistryRootAsync(root);

        await Assert.That(verified).IsEqualTo(root);
        await Assert.That(verified.NamespaceIndex).IsEqualTo((ushort)1);
        await Assert.That(verified.IdentifierAsString).IsEqualTo("Registry");
    }

    [Test]
    public async Task VerifyRegistryRootAsyncRejectsNullOrNonRegistryRoot()
    {
        var nullRootError = await Assert.ThrowsAsync<FederationException>(
            async () => await new OpcUaRegistryReader(new FakeSession()).VerifyRegistryRootAsync(NodeId.Null));
        var wrongRoot = new NodeId("NotARegistry", 1);
        var wrongTypeError = await Assert.ThrowsAsync<FederationException>(
            async () => await new OpcUaRegistryReader(new FakeSession { IsRegistry = false })
                .VerifyRegistryRootAsync(wrongRoot));

        await Assert.That(nullRootError!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(wrongTypeError!.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    public async Task VerifyRootAsyncResolvesAdvertisedRootUsingSessionNamespaceArray()
    {
        var target = OpcUaFederationTargetTests.Target(
            """{"registryroot":"nsu=urn%3Axregistry;s=Registry"}""");
        var reader = new OpcUaRegistryReader(new FakeSession());

        var root = await reader.VerifyRootAsync(target);

        await Assert.That(root.IdentifierAsString).IsEqualTo("Registry");
        await Assert.That(root.NamespaceIndex).IsEqualTo((ushort)1);
    }

    [Test]
    [Arguments("empty-server")]
    [Arguments("missing-namespace-entry")]
    [Arguments("different-uris")]
    public async Task VerifyRootAsyncRejectsInvalidServerAndNamespaceArrayIdentity(string mismatch)
    {
        var target = OpcUaFederationTargetTests.Target(
            """{"registryroot":"nsu=urn%3Axregistry;s=Registry"}""");
        var session = mismatch switch
        {
            "empty-server" => new FakeSession { ServerArray = [] },
            "missing-namespace-entry" => new FakeSession
            {
                NamespaceArray = ["http://opcfoundation.org/UA/"]
            },
            "different-uris" => new FakeSession { ServerArray = ["urn:server:foreign"] },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var reader = new OpcUaRegistryReader(session);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.VerifyRootAsync(target));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    [Test]
    public async Task ResolveResourceNodeAsyncUsesMappedResourceTypeAndReturnsExactNodeId()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([
            new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)])
        ]);
        var browsedBefore = session.BrowsedNodes.Count;

        var resolved = await reader.ResolveResourceNodeAsync(GroupNode, "/teams/team-a", "schemas",
            "schema-a", ResourceType, resourceVersionsType: ResourceVersionsType);

        await Assert.That(resolved).IsEqualTo(LogicalResourceNode);
        await Assert.That(session.BrowsedNodes.Skip(browsedBefore).First()).IsEqualTo(GroupNode);
        await Assert.That(session.BrowsedNodes[^1]).IsEqualTo(LogicalResourceNode);
    }

    [Test]
    public async Task ResolveResourceNodeAsyncUsesMappedVersionTypeAndReturnsExactVersionNodeId()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[GroupNode] = new([
            new([TypedObjectRef("schema-a", LogicalResourceNode, ResourceType)])
        ]);
        var browsedBefore = session.BrowsedNodes.Count;

        var resolved = await reader.ResolveResourceNodeAsync(GroupNode, "/teams/team-a", "schemas",
            "schema-a", ResourceType, "v1", ResourceVersionsType);

        await Assert.That(resolved).IsEqualTo(DefaultVersionNode);
        await Assert.That(session.BrowsedNodes.Skip(browsedBefore)).IsEquivalentTo(
            new[] { GroupNode, LogicalResourceNode, VersionsNode, DefaultVersionNode },
            EqualityComparer<NodeId>.Default);
        await Assert.That(session.JsonValues["version:VersionId"].Value.GetString()).IsEqualTo("v1");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResolveResourceNodeAsyncRejectsWrongChildKindOrTypeMapping(bool wrongType)
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        var child = wrongType
            ? TypedObjectRef("schema-a", LogicalResourceNode, new NodeId("OtherResourceType", 1))
            : VariableRef("schema-a");
        session.BrowsePages[GroupNode] = new([new([child])]);
        var browsedBefore = session.BrowsedNodes.Count;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ResolveResourceNodeAsync(GroupNode, "/teams/team-a", "schemas",
                "schema-a", ResourceType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(session.BrowsedNodes.Skip(browsedBefore))
            .IsEquivalentTo(new[] { GroupNode }, EqualityComparer<NodeId>.Default);
    }

    [Test]
    public async Task ResolveMetadataResourceNodeAsyncResolvesMetadataOnlyResourceByExactNodeId()
    {
        const string metadataModel =
            """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","hasdocument":false,"maxversions":1}}}}}""";
        var metadataType = new NodeId("MetadataResourceType", 1);
        var metadataNode = new NodeId("metadata-resource-a", 1);
        var session = new FakeSession();
        session.Chunks.AddRange([
            System.Text.Encoding.UTF8.GetBytes("{}"), Array.Empty<byte>()
        ]);
        var reader = await ModelReader(session, metadataModel);
        session.BrowsePages[GroupNode] = new([
            new([TypedObjectRef("metadata-a", metadataNode, metadataType)])
        ]);
        session.BrowsePages[metadataNode] = new([
            new([
                VariableRef("ResourceId", "metadata"), VariableRef("Xid", "metadata"),
                VariableRef("Name", "metadata"), FileRef("Metadata")
            ])
        ]);
        session.JsonValues["metadata:ResourceId"] = Value("\"metadata-a\"", BuiltInType.String);
        session.JsonValues["metadata:Xid"] =
            Value("\"/teams/team-a/schemas/metadata-a\"", BuiltInType.String);
        session.JsonValues["metadata:Name"] = Value("\"Metadata resource\"", BuiltInType.String);
        var openedBefore = session.OpenedFiles.Count;
        var closedBefore = session.Closed;

        var resolved = await reader.ResolveMetadataResourceNodeAsync(GroupNode, "/teams/team-a",
            "schemas", "metadata-a", metadataType);

        await Assert.That(resolved).IsEqualTo(metadataNode);
        await Assert.That(session.OpenedFiles.Skip(openedBefore))
            .IsEquivalentTo(new[] { new NodeId("Metadata", 1) }, EqualityComparer<NodeId>.Default);
        await Assert.That(session.Closed).IsEqualTo(closedBefore + 1);
    }

    [Test]
    public async Task OpcUaRegistryTypeMapResolvesExactTargetGroupResourceAndVersionTypes()
    {
        var groupType = new NodeId("TargetGroupType", 1);
        var resourceType = new NodeId("TargetResourceType", 1);
        var versionsType = new NodeId("TargetResourceVersionsType", 1);
        var attributesType = new NodeId("TargetAttributesType", 1);
        var binding = new OpcUaResourceTypeBinding(resourceType, versionsType);
        var map = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal) { ["teams"] = groupType },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
            {
                [("teams", "schemas")] = binding
            },
            attributesType, GroupCollectionType, ResourceCollectionType);

        await Assert.That(map.GroupTypes["teams"]).IsEqualTo(groupType);
        await Assert.That(map.GroupTypes.ContainsKey("Teams")).IsFalse();
        await Assert.That(map.ResourceTypes.ContainsKey(("teams", "schemas"))).IsTrue();
        var resolvedBinding = map.ResourceTypes[("teams", "schemas")];
        await Assert.That(resolvedBinding.ResourceType).IsEqualTo(resourceType);
        await Assert.That(resolvedBinding.ResourceVersionsType).IsEqualTo(versionsType);
        await Assert.That(resolvedBinding.IsMetadataOnly).IsFalse();
        await Assert.That(map.ResourceTypes.ContainsKey(("Teams", "schemas"))).IsFalse();
        await Assert.That(map.AttributesType).IsEqualTo(attributesType);
        await Assert.That(map.GroupCollectionType).IsEqualTo(GroupCollectionType);
        await Assert.That(map.ResourceCollectionType).IsEqualTo(ResourceCollectionType);
    }

    [Test]
    public async Task OpcUaRegistryTypeMapRejectsNullCollectionTypeNodeId()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
        {
            _ = new OpcUaRegistryTypeMap(
                new Dictionary<string, NodeId>(StringComparer.Ordinal),
                new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>(),
                AttributesType, NodeId.Null, ResourceCollectionType);
        });

        await Assert.That(exception!.ParamName).IsEqualTo("groupCollectionType");
    }

    [Test]
    public async Task OpcUaResourceTypeBindingForMetadataOnlyHasNoVersionsType()
    {
        var metadataType = new NodeId("TargetMetadataResourceType", 1);

        var binding = OpcUaResourceTypeBinding.ForMetadataOnly(metadataType);

        await Assert.That(binding.ResourceType).IsEqualTo(metadataType);
        await Assert.That(binding.IsMetadataOnly).IsTrue();
        await Assert.That(binding.ResourceVersionsType.IsNull).IsTrue();
    }

    [Test]
    public async Task OpcUaRegistryTypeMapAllowsAnEmptyMappingWithoutGuessingTypes()
    {
        var attributesType = new NodeId("TargetAttributesType", 1);
        var map = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal),
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>(),
            attributesType, GroupCollectionType, ResourceCollectionType);

        await Assert.That(map.GroupTypes.Count).IsEqualTo(0);
        await Assert.That(map.ResourceTypes.Count).IsEqualTo(0);
        await Assert.That(map.GroupTypes.TryGetValue("teams", out _)).IsFalse();
        await Assert.That(map.ResourceTypes.TryGetValue(("teams", "schemas"), out _)).IsFalse();
        await Assert.That(map.AttributesType).IsEqualTo(attributesType);
    }

    [Test]
    public async Task ResolveGroupNodeAsyncResolvesExactGroupUsingMappedGroupType()
    {
        var groupType = new NodeId("TargetGroupType", 1);
        var session = new FakeSession();
        var reader = await ModelReader(session);
        ConfigureResourceAddressSpace(session);
        session.BrowsePages[File] = new([
            new([TypedObjectRef("team-a", GroupNode, groupType)])
        ]);
        var browsedBefore = session.BrowsedNodes.Count;

        var resolved = await reader.ResolveGroupNodeAsync(SingleGroupRoot, "teams", "team-a", groupType, GroupCollectionType);

        await Assert.That(resolved).IsEqualTo(GroupNode);
        await Assert.That(session.BrowsedNodes.Skip(browsedBefore))
            .IsEquivalentTo(new[] { SingleGroupRoot, TeamsView, GroupNode }, EqualityComparer<NodeId>.Default);
        await Assert.That(session.JsonValues["group:GroupId"].Value.GetString()).IsEqualTo("team-a");
        await Assert.That(session.JsonValues["group:Xid"].Value.GetString()).IsEqualTo("/teams/team-a");
    }

    [Test]
    public async Task ResolveGroupNodeAsyncRejectsWrongMappedGroupType()
    {
        var session = new FakeSession();
        var reader = await ModelReader(session);
        session.BrowsePages[File] = new([
            new([TypedObjectRef("team-a", GroupNode, new NodeId("OtherGroupType", 1))])
        ]);
        var browsedBefore = session.BrowsedNodes.Count;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await reader.ResolveGroupNodeAsync(SingleGroupRoot, "teams", "team-a",
                new NodeId("TargetGroupType", 1), GroupCollectionType));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(session.BrowsedNodes.Skip(browsedBefore))
            .IsEquivalentTo(new[] { SingleGroupRoot, TeamsView }, EqualityComparer<NodeId>.Default);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncPassesExactIdentityAndRetainsLeaseUntilResultDisposal()
    {
        var fixture = CreateResolverFixture();
        OpcUaExternalNodeId? receivedIdentity = null;
        OpcUaTrustedProviderResolver resolver = (identity, _) =>
        {
            receivedIdentity = identity;
            return ValueTask.FromResult<IOpcUaTrustedProviderLease>(fixture.Lease);
        };

        var result = await OpcUaRegistryReadSource.ResolveExternalTargetAsync(
            fixture.Identity, resolver, version => version == "1.0-rc4",
            OpcUaExternalTargetRole.LogicalResource);

        await Assert.That(receivedIdentity).IsNotNull();
        await Assert.That(receivedIdentity!.ServerApplicationUri).IsEqualTo(TargetServerApplicationUri);
        await Assert.That(receivedIdentity.NamespaceUri).IsEqualTo(TargetNamespaceUri);
        await Assert.That(receivedIdentity.IdentifierType).IsEqualTo(IdType.String);
        await Assert.That(receivedIdentity.Identifier).IsEqualTo(LogicalResourceNode.IdentifierAsString);
        await Assert.That(result.ReadSource.Context).IsEqualTo(fixture.Lease.Context with { RootIdentityChecked = true });
        await Assert.That(result.SpecVersion).IsEqualTo("1.0-rc4");
        await Assert.That(result.Xid).IsEqualTo("/teams/team-a/schemas/schema-a");
        await Assert.That(result.Node).IsEqualTo(LogicalResourceNode);
        await Assert.That(result.Role).IsEqualTo(OpcUaExternalTargetRole.LogicalResource);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(0);

        await result.DisposeAsync();
        await result.DisposeAsync();

        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsServerNamespaceArrayMismatchAndDisposesLease()
    {
        var fixture = CreateResolverFixture(sessionNamespaceArrayUri: "urn:namespace:foreign");

        var error = await ResolveFailureAsync(fixture);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncResolvesVersionIdentityToExactTargetNodeId()
    {
        var fixture = CreateResolverFixture(
            "/teams/team-a/schemas/schema-a/versions/v1");

        var result = await OpcUaRegistryReadSource.ResolveExternalTargetAsync(
            fixture.Identity, ReturnLease(fixture.Lease), _ => true, OpcUaExternalTargetRole.ExactVersion);

        await Assert.That(result.Node).IsEqualTo(DefaultVersionNode);
        await Assert.That(result.Xid).IsEqualTo("/teams/team-a/schemas/schema-a/versions/v1");
        await Assert.That(result.Role).IsEqualTo(OpcUaExternalTargetRole.ExactVersion);
        await Assert.That(result.ReadSource.SpecVersion).IsEqualTo("1.0-rc4");
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(0);
        await result.DisposeAsync();
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncUsesTheTargetNamedGroupCollection()
    {
        var fixture = CreateResolverFixture(useCollectionViews: true);

        var result = await OpcUaRegistryReadSource.ResolveExternalTargetAsync(
            fixture.Identity, ReturnLease(fixture.Lease), _ => true, OpcUaExternalTargetRole.LogicalResource);

        await Assert.That(result.Node).IsEqualTo(LogicalResourceNode);
        await Assert.That(result.Xid).IsEqualTo("/teams/team-a/schemas/schema-a");
        await Assert.That(fixture.Session.BrowsedNodes.Contains(TeamsView)).IsTrue();
        await result.DisposeAsync();
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(OpcUaExternalTargetRole.LogicalResource)]
    [Arguments(OpcUaExternalTargetRole.ExactVersion)]
    public async Task ResolveExternalTargetAsyncRejectsTargetThatContradictsDeclaredRole(
        OpcUaExternalTargetRole role)
    {
        var fixture = CreateResolverFixture(role == OpcUaExternalTargetRole.LogicalResource
            ? "/teams/team-a/schemas/schema-a/versions/v1"
            : "/teams/team-a/schemas/schema-a");

        var error = await ResolveFailureAsync(fixture, role: role);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).IsEqualTo(
            "The external target XID does not match the declared reference role.");
        await Assert.That(fixture.Session.BrowsedNodes.Contains(GroupNode)).IsFalse();
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsUnknownRoleBeforeAcquiringProvider()
    {
        var fixture = CreateResolverFixture();
        var calls = 0;
        OpcUaTrustedProviderResolver resolver = (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<IOpcUaTrustedProviderLease>(fixture.Lease);
        };

        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await using var result = await OpcUaRegistryReadSource.ResolveExternalTargetAsync(
                fixture.Identity, resolver, _ => true, (OpcUaExternalTargetRole)42);
        });

        await Assert.That(error!.ParamName).IsEqualTo("role");
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(0);
        await Assert.That(fixture.Session.BrowsedNodes).IsEmpty();
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsInvalidSpecVersionAndDisposesLease()
    {
        var fixture = CreateResolverFixture(sessionSpecVersion: "malformed-version");

        var error = await ResolveFailureAsync(fixture, version => version == "1.0-rc4");

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.UnsupportedVersion);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsLeaseSpecVersionMismatchAndDisposesLease()
    {
        var fixture = CreateResolverFixture(leaseSpecVersion: "1.0");

        var error = await ResolveFailureAsync(fixture, version => version == "1.0-rc4");

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsSpecVersionChangeBeforeReadingModel()
    {
        var fixture = CreateResolverFixture(registryPropertySpecVersion: "1.0-rc5");

        var error = await ResolveFailureAsync(fixture, version => version == "1.0-rc4");

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
        await Assert.That(fixture.Session.OpenedFiles).IsEmpty();
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsNullRegistryRootAndDisposesLease()
    {
        var fixture = CreateResolverFixture(registryRoot: NodeId.Null);

        var error = await ResolveFailureAsync(fixture);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsWrongRegistryRootAndDisposesLease()
    {
        var fixture = CreateResolverFixture(isRegistry: false);

        var error = await ResolveFailureAsync(fixture);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsServerUriAvailableOnlyInAnotherContext()
    {
        var fixture = CreateResolverFixture(leaseServerApplicationUri: "urn:server:foreign");

        var error = await ResolveFailureAsync(fixture);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsServerArrayMismatchAndDisposesLease()
    {
        var fixture = CreateResolverFixture(sessionServerArrayUri: "urn:server:foreign");

        var error = await ResolveFailureAsync(fixture);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsNamespaceUriAvailableOnlyInAnotherContext()
    {
        var fixture = CreateResolverFixture(identityNamespaceUri: "urn:namespace:foreign");

        var error = await ResolveFailureAsync(fixture);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("application")]
    [Arguments("namespace")]
    public async Task ResolveExternalTargetAsyncRejectsIdentityMismatchBeforeReadingRegistryDocuments(
        string mismatch)
    {
        var fixture = mismatch == "application"
            ? CreateResolverFixture(leaseServerApplicationUri: "urn:server:foreign",
                sessionServerArrayUri: "urn:server:foreign")
            : CreateResolverFixture(identityNamespaceUri: "urn:namespace:foreign");

        var error = await ResolveFailureAsync(fixture);

        await Assert.That(error.Code).IsEqualTo(mismatch == "application"
            ? FederationErrorCode.PolicyDenied
            : FederationErrorCode.NotFound);
        await Assert.That(fixture.Session.OpenedFiles).IsEmpty();
        await Assert.That(fixture.Session.BrowsedNodes).IsEmpty();
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("wrong-node")]
    [Arguments("wrong-kind")]
    [Arguments("wrong-type")]
    public async Task ResolveExternalTargetAsyncRejectsWrongNodeKindOrTypeMapping(string mismatch)
    {
        var fixture = mismatch switch
        {
            "wrong-node" => CreateResolverFixture(
                externalNode: new NodeId("unrelated-target-node", 1)),
            "wrong-kind" => CreateResolverFixture(
                "/teams/team-a/schemas/schema-a/versions/v1",
                externalNode: LogicalResourceNode),
            "wrong-type" => CreateResolverFixture(useWrongResourceType: true),
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var error = await ResolveFailureAsync(fixture, role: mismatch == "wrong-kind"
            ? OpcUaExternalTargetRole.ExactVersion
            : OpcUaExternalTargetRole.LogicalResource);

        await Assert.That(error.Code).IsEqualTo(
            mismatch == "wrong-type" ? FederationErrorCode.NotFound : FederationErrorCode.InvalidPackage);
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ExternalReferencesRequireDocumentResourcesWithFileTypeAncestry(bool metadataOnly)
    {
        var fixture = CreateResolverFixture(metadataOnly: metadataOnly);
        fixture.Session.Subtypes.Remove((ResourceType, ObjectTypeIds.FileType));
        var error = await ResolveFailureAsync(fixture);
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsMissingRequiredMappingBeforeTargetReadAndDisposesLease()
    {
        var fixture = CreateResolverFixture(omitResourceMapping: true);

        var error = await ResolveFailureAsync(fixture);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(fixture.Session.BrowsedNodes.Contains(LogicalResourceNode)).IsFalse();
        await Assert.That(fixture.Session.BrowsedNodes.Contains(GroupNode)).IsFalse();
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncRejectsMetadataOnlyXidWithVersionsAndDisposesLease()
    {
        var fixture = CreateResolverFixture(
            "/teams/team-a/schemas/metadata-a/versions/v1", metadataOnly: true);

        var error = await ResolveFailureAsync(fixture, role: OpcUaExternalTargetRole.ExactVersion);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).IsEqualTo("A metadata-only Resource cannot contain a Version.");
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task ResolveExternalTargetAsyncDisposesLeaseWhenTargetReadThrows()
    {
        var failure = new IOException("Synthetic target file read failure.");
        var fixture = CreateResolverFixture(readFailure: failure);

        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await OpcUaRegistryReadSource.ResolveExternalTargetAsync(
                fixture.Identity, ReturnLease(fixture.Lease), _ => true, OpcUaExternalTargetRole.LogicalResource));

        await Assert.That(ReferenceEquals(error, failure)).IsTrue();
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
    }

    private const string TargetServerApplicationUri = "urn:trusted:target-server";
    private const string TargetNamespaceUri = TargetServerApplicationUri;
    private const string MetadataModel =
        """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","hasdocument":false,"maxversions":1}}}}}""";
    private static readonly NodeId MetadataResourceNode = new("metadata-resource-a", 1);
    private static readonly NodeId MetadataResourceType = new("TargetMetadataResourceType", 1);

    private sealed record ResolverFixture(
        FakeSession Session,
        TrackingResolverLease Lease,
        OpcUaExternalNodeId Identity);

    private sealed class TrackingResolverLease(
        OpcUaRegistryReader reader,
        NodeId registryRoot,
        string specVersion,
        NativeRegistryContext context,
        OpcUaRegistryTypeMap types,
        string serverApplicationUri) : IOpcUaTrustedProviderLease
    {
        public string ServerApplicationUri { get; } = serverApplicationUri;
        public OpcUaRegistryReader Reader { get; } = reader;
        public NodeId RegistryRoot { get; } = registryRoot;
        public string SpecVersion { get; } = specVersion;
        public NativeRegistryContext Context { get; } = context;
        public OpcUaRegistryTypeMap Types { get; } = types;
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return default;
        }
    }

    private static ResolverFixture CreateResolverFixture(
        string? targetXid = null,
        NodeId? externalNode = null,
        bool isRegistry = true,
        NodeId? registryRoot = null,
        string sessionSpecVersion = "1.0-rc4",
        string leaseSpecVersion = "1.0-rc4",
        string? leaseServerApplicationUri = null,
        string? sessionServerArrayUri = null,
        string? sessionNamespaceArrayUri = null,
        string identityNamespaceUri = TargetNamespaceUri,
        string registryPropertySpecVersion = "1.0-rc4",
        bool metadataOnly = false,
        bool useWrongResourceType = false,
        bool omitResourceMapping = false,
        Exception? readFailure = null,
        bool useCollectionViews = false)
    {
        targetXid ??= metadataOnly
            ? "/teams/team-a/schemas/metadata-a"
            : "/teams/team-a/schemas/schema-a";
        var targetNode = metadataOnly
            ? MetadataResourceNode
            : targetXid.Contains("/versions/", StringComparison.Ordinal)
                ? DefaultVersionNode
                : LogicalResourceNode;
        var resolvedExternalNode = externalNode ?? targetNode;
        var model = metadataOnly ? MetadataModel : TestModel;
        var sessionServerApplicationUri = sessionServerArrayUri ?? TargetServerApplicationUri;
        var session = new FakeSession
        {
            IsRegistry = isRegistry,
            ReadFailure = readFailure,
            SpecVersion = sessionSpecVersion,
            ServerArray = [sessionServerApplicationUri],
            NamespaceArray =
            [
                "http://opcfoundation.org/UA/",
                sessionNamespaceArrayUri ?? sessionServerApplicationUri
            ]
        };
        session.Chunks.AddRange([
            System.Text.Encoding.UTF8.GetBytes(model), Array.Empty<byte>(),
            System.Text.Encoding.UTF8.GetBytes("""{"flags":["filter"]}"""), Array.Empty<byte>()
        ]);
        session.JsonValues["RegistryId"] = Value("\"registry-target\"", BuiltInType.String);
        session.JsonValues["SpecVersion"] = StringValue(registryPropertySpecVersion);
        session.JsonValues["Xid"] = Value("\"/\"", BuiltInType.String);
        session.JsonValues["Epoch"] = Value("1", BuiltInType.UInt32);
        session.JsonValues["CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.BrowsePages[File] = new([
            new([SpecVersionRef()]),
            new([
                VariableRef("RegistryId"), VariableRef("SpecVersion"), VariableRef("Xid"),
                VariableRef("Epoch"), VariableRef("CreatedAt"), VariableRef("ModifiedAt")
            ]),
            new([FileRef("Model")]),
            new([FileRef("Capabilities")]),
            new([TypedObjectRef("team-a", GroupNode, new NodeId("GroupType", 1))])
        ]);

        var resourceType = useWrongResourceType
            ? new NodeId("WrongTargetResourceType", 1)
            : ResourceType;
        session.Subtypes.Add((ResourceType, ObjectTypeIds.FileType));
        var typeBinding = metadataOnly
            ? OpcUaResourceTypeBinding.ForMetadataOnly(MetadataResourceType)
            : new OpcUaResourceTypeBinding(resourceType, ResourceVersionsType);
        var resourceMappings = new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>();
        if (!omitResourceMapping)
        {
            resourceMappings[("teams", "schemas")] = typeBinding;
        }
        var types = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal)
            {
                ["teams"] = new("GroupType", 1)
            },
            resourceMappings,
            AttributesType, GroupCollectionType, ResourceCollectionType);
        session.CollectionTypes = types;
        var registryReader = new OpcUaRegistryReader(session);

        if (metadataOnly)
        {
            session.Chunks.AddRange([
                System.Text.Encoding.UTF8.GetBytes("{}"), Array.Empty<byte>()
            ]);
            session.BrowsePages[GroupNode] = new([
                GroupPropertiesPage(),
                new([TypedObjectRef("metadata-a", MetadataResourceNode, MetadataResourceType)])
            ]);
            session.JsonValues["group:GroupId"] = Value("\"team-a\"", BuiltInType.String);
            session.JsonValues["group:Xid"] = Value("\"/teams/team-a\"", BuiltInType.String);
            session.JsonValues["group:Epoch"] = Value("2", BuiltInType.UInt32);
            session.JsonValues["group:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
            session.JsonValues["group:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
            session.JsonValues["group:Name"] = Value("\"Team A\"", BuiltInType.String);
            session.BrowsePages[MetadataResourceNode] = new([
                new([
                    VariableRef("ResourceId", "metadata"), VariableRef("Xid", "metadata"),
                    VariableRef("Name", "metadata"), FileRef("Metadata")
                ])
            ]);
            session.JsonValues["metadata:ResourceId"] = Value("\"metadata-a\"", BuiltInType.String);
            session.JsonValues["metadata:Xid"] =
                Value("\"/teams/team-a/schemas/metadata-a\"", BuiltInType.String);
            session.JsonValues["metadata:Name"] = Value("\"Metadata A\"", BuiltInType.String);
            session.StringValues["metadata:Xid"] = targetXid;
        }
        else
        {
            ConfigureResourceAddressSpace(session);
            session.StringValues["logical:Xid"] = "/teams/team-a/schemas/schema-a";
            session.StringValues["version:Xid"] =
                "/teams/team-a/schemas/schema-a/versions/v1";
        }
        if (useCollectionViews)
        {
            ConfigureSingleNamedCollection(session, preserveInitialRootReads: true);
        }

        if (resolvedExternalNode == LogicalResourceNode)
        {
            session.StringValues["logical:Xid"] = targetXid;
        }
        else if (resolvedExternalNode == DefaultVersionNode)
        {
            session.StringValues["version:Xid"] = targetXid;
        }
        else if (resolvedExternalNode != MetadataResourceNode)
        {
            session.BrowsePages[resolvedExternalNode] = new([
                new([VariableRef("Xid", "external")])
            ]);
            session.StringValues["external:Xid"] = targetXid;
        }

        var identity = new OpcUaExternalNodeId(TargetServerApplicationUri, identityNamespaceUri,
            IdType.String, resolvedExternalNode.IdentifierAsString);
        var context = new NativeRegistryContext("opcua", "urn:trusted:target-context");
        var lease = new TrackingResolverLease(registryReader, registryRoot ?? File, leaseSpecVersion,
            context, types, leaseServerApplicationUri ?? TargetServerApplicationUri);
        return new(session, lease, identity);
    }

    private static OpcUaTrustedProviderResolver ReturnLease(TrackingResolverLease lease) =>
        (_, _) => ValueTask.FromResult<IOpcUaTrustedProviderLease>(lease);

    private static async Task<FederationException> ResolveFailureAsync(
        ResolverFixture fixture, Func<string, bool>? isSupportedSpecVersion = null,
        OpcUaExternalTargetRole role = OpcUaExternalTargetRole.LogicalResource)
    {
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryReadSource.ResolveExternalTargetAsync(
                fixture.Identity, ReturnLease(fixture.Lease), isSupportedSpecVersion ?? (_ => true), role));
        await Assert.That(fixture.Lease.DisposeCount).IsEqualTo(1);
        return error!;
    }
}
