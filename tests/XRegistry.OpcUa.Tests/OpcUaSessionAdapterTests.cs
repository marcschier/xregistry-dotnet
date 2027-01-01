// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;

namespace XRegistry.OpcUa.Tests;

public class OpcUaSessionAdapterTests
{
    [Test]
    [Arguments(false, 0u)]
    [Arguments(true, 0u)]
    [Arguments(false, 1u)]
    [Arguments(true, 1u)]
    [Arguments(false, uint.MaxValue)]
    [Arguments(true, uint.MaxValue)]
    public async Task FileBufferLimitUsesFileOverrideOrActualServerProperty(bool serverLimit, uint limit)
    {
        var (adapter, proxy) = await BufferLimitAdapter(serverLimit);
        proxy.ReadValue = new Variant(limit);
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };

        var result = await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None);

        await Assert.That(result).IsEqualTo((uint?)limit);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(serverLimit ? 2 : 1);
        await Assert.That(proxy.BrowseRequests[0].NodeId).IsEqualTo(new NodeId("File", 1));
        if (serverLimit)
        {
            await Assert.That(proxy.BrowseRequests[1].NodeId).IsEqualTo(ObjectIds.Server_ServerCapabilities);
        }
        await Assert.That(proxy.ReadRequests[^1].NodeId)
            .IsEqualTo(new NodeId(serverLimit ? "Server.Limit" : "File.Limit", 1));
        await Assert.That(proxy.ReadRequests[^1].AttributeId).IsEqualTo(Attributes.Value);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(proxy.EndpointReads).IsEqualTo(0);
    }

    [Test]
    public async Task FileBufferLimitAbsentOnFileAndServerReturnsNoDeclaredLimitWithoutReadingValue()
    {
        var (adapter, proxy) = await BufferLimitAdapter(serverLimit: true);
        proxy.BrowseResultFactory = _ => new BrowseResult();
        var before = proxy.ReadCount;

        var result = await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None);

        await Assert.That(result).IsNull();
        await Assert.That(proxy.ReadCount).IsEqualTo(before);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, "not-supported")]
    [Arguments(true, "not-supported")]
    [Arguments(false, "denied")]
    [Arguments(true, "denied")]
    [Arguments(false, "uncertain")]
    [Arguments(true, "uncertain")]
    public async Task FileBufferLimitErrorsDoNotBecomeMissingOrUseAnotherLimit(bool serverLimit, string status)
    {
        var (adapter, proxy) = await BufferLimitAdapter(serverLimit);
        proxy.ReadValue = new Variant(3u);
        proxy.ReadStatus = status switch
        {
            "not-supported" => StatusCodes.BadNotSupported,
            "denied" => StatusCodes.BadUserAccessDenied,
            _ => StatusCodes.Uncertain
        };
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(status switch
        {
            "not-supported" => FederationErrorCode.UnsupportedOperation,
            "denied" => FederationErrorCode.PolicyDenied,
            _ => FederationErrorCode.Unavailable
        });
        await Assert.That(error.InnerException is ServiceResultException).IsTrue();
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(serverLimit ? 2 : 1);
    }

    [Test]
    [Arguments(false, "ulong")]
    [Arguments(true, "ulong")]
    [Arguments(false, "signed")]
    [Arguments(true, "signed")]
    [Arguments(false, "array")]
    [Arguments(true, "array")]
    [Arguments(false, "null")]
    [Arguments(true, "null")]
    public async Task FileBufferLimitRejectsNonUInt32ScalarValues(bool serverLimit, string kind)
    {
        var (adapter, proxy) = await BufferLimitAdapter(serverLimit);
        proxy.ReadValue = kind switch
        {
            "ulong" => new Variant(3UL),
            "signed" => new Variant(3),
            "array" => Variant.From(new uint[] { 3 }),
            _ => Variant.Null
        };
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(serverLimit ? 2 : 1);
    }

    [Test]
    [Arguments(false, "duplicate")]
    [Arguments(true, "duplicate")]
    [Arguments(false, "remote")]
    [Arguments(true, "remote")]
    [Arguments(false, "class")]
    [Arguments(true, "class")]
    public async Task FileBufferLimitRejectsMalformedDeclarationBeforeValueOrFallback(bool serverLimit, string kind)
    {
        var (adapter, proxy) = await BufferLimitAdapter(serverLimit);
        var before = proxy.ReadCount;
        var property = BufferLimitReference("Limit");
        if (kind == "remote") property.NodeId = new ExpandedNodeId(new NodeId("Limit", 1), null, 2u);
        if (kind == "class") property.NodeClass = NodeClass.Method;
        proxy.BrowseResultFactory = request => serverLimit && request.NodeId != ObjectIds.Server_ServerCapabilities
            ? new BrowseResult()
            : new BrowseResult { References = kind == "duplicate" ? [property, property] : [property] };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(kind == "duplicate"
            ? FederationErrorCode.Ambiguous : FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.ReadCount).IsEqualTo(before);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(serverLimit ? 2 : 1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task FileBufferLimitRejectsCancellationOrSessionChangeAfterRead(bool serverLimit, bool cancelled)
    {
        var (adapter, proxy) = await BufferLimitAdapter(serverLimit);
        proxy.ReadValue = new Variant(3u);
        using var cancellation = new CancellationTokenSource();
        proxy.AfterRead = () =>
        {
            if (cancelled) cancellation.Cancel();
            else proxy.SessionId = new NodeId("Replacement", 0);
        };
        if (cancelled)
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), cancellation.Token));
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), cancellation.Token));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        }
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
    }

    private static ReferenceDescription BufferLimitReference(string id) => new()
    {
        NodeId = new ExpandedNodeId(new NodeId(id, 1)),
        BrowseName = new QualifiedName(BrowseNames.MaxByteStringLength),
        NodeClass = NodeClass.Variable
    };

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileBufferLimitRetainsServiceErrorsAndAcceptsGoodSubcodes(bool serviceError)
    {
        var (adapter, proxy) = await BufferLimitAdapter(serverLimit: false);
        proxy.ReadValue = new Variant(3u);
        proxy.ReadStatus = StatusCodes.GoodClamped;
        if (serviceError)
        {
            proxy.Header.ServiceResult = StatusCodes.BadNotSupported;
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
            await Assert.That(error.InnerException is ServiceResultException).IsTrue();
        }
        else
        {
            var limit = await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None);
            await Assert.That(limit).IsEqualTo((uint?)3);
        }
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, false)]
    [Arguments(2, true)]
    public async Task FileBufferLimitCompletesDiscoveryBeforeChoosingOrFallingBack(int maxPages, bool duplicate)
    {
        var (adapter, proxy) = CreateAdapter(maxPages);
        _ = await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.ReadValue = new Variant(3u);
        byte[] continuation = [1];
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            ContinuationPoint = new ByteString(continuation),
            References = duplicate ? [BufferLimitReference("Earlier.Limit")] : []
        };
        proxy.NextBrowseReferences = [BufferLimitReference("File.Limit")];
        proxy.NextBrowseContinuation = [];
        var before = proxy.ReadCount;
        if (maxPages == 1 || duplicate)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None));
            await Assert.That(error!.Code).IsEqualTo(duplicate
                ? FederationErrorCode.Ambiguous : FederationErrorCode.LimitExceeded);
            await Assert.That(proxy.ReadCount).IsEqualTo(before);
            await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(maxPages == 1 ? 1 : 0);
        }
        else
        {
            var limit = await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None);
            await Assert.That(limit).IsEqualTo((uint?)3);
            await Assert.That(proxy.ReadRequests[^1].NodeId).IsEqualTo(new NodeId("File.Limit", 1));
        }
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(1);
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(maxPages == 1 ? 0 : 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileBufferLimitIgnoresOtherNamespacesAndCaseInsteadOfOverridingServer(bool wrongCase)
    {
        var (adapter, proxy) = await BufferLimitAdapter(serverLimit: true);
        var unrelated = BufferLimitReference("Unrelated");
        unrelated.BrowseName = wrongCase ? new QualifiedName("maxbytestringlength")
            : new QualifiedName(BrowseNames.MaxByteStringLength, 1);
        proxy.BrowseResultFactory = request => new BrowseResult
        {
            References = [request.NodeId == ObjectIds.Server_ServerCapabilities
                ? BufferLimitReference("Server.Limit") : unrelated]
        };
        proxy.ReadValue = new Variant(2u);

        var limit = await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), CancellationToken.None);

        await Assert.That(limit).IsEqualTo((uint?)2);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(2);
        await Assert.That(proxy.ReadRequests[^1].NodeId).IsEqualTo(new NodeId("Server.Limit", 1));
    }

    [Test]
    [Arguments("before", false)]
    [Arguments("bootstrap", false)]
    [Arguments("file", false)]
    [Arguments("server", false)]
    [Arguments("bootstrap", true)]
    [Arguments("file", true)]
    [Arguments("server", true)]
    public async Task FileBufferLimitStopsDiscoveryAfterCancellationOrSessionChange(string phase, bool changedSession)
    {
        var (adapter, proxy) = CreateAdapter();
        using var cancellation = new CancellationTokenSource();
        Action interrupt = () =>
        {
            if (changedSession) proxy.SessionId = new NodeId("Replacement", 0);
            else cancellation.Cancel();
        };
        if (phase != "bootstrap")
        {
            _ = await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        }
        proxy.BrowseResultFactory = _ => new BrowseResult();
        proxy.AfterRead = phase == "bootstrap" ? interrupt : null;
        proxy.AfterBrowse = () =>
        {
            if (phase == "file" && proxy.BrowseRequests.Count == 1 ||
                phase == "server" && proxy.BrowseRequests.Count == 2) interrupt();
        };
        if (phase == "before") cancellation.Cancel();
        var before = proxy.ReadCount;
        if (changedSession)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), cancellation.Token));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        }
        else
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await adapter.ReadFileMaxByteStringLengthAsync(new NodeId("File", 1), cancellation.Token));
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        await Assert.That(proxy.ReadCount).IsEqualTo(before + (phase == "bootstrap" ? 1 : 0));
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(phase switch
        {
            "before" or "bootstrap" => 0,
            "file" => 1,
            _ => 2
        });
    }

    private static async ValueTask<(OpcUaSessionAdapter Adapter, SessionProxy Proxy)> BufferLimitAdapter(bool serverLimit)
    {
        var (adapter, proxy) = CreateAdapter();
        _ = await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.BrowseResultFactory = request => serverLimit && request.NodeId != ObjectIds.Server_ServerCapabilities
            ? new BrowseResult()
            : new BrowseResult
            {
                References = [BufferLimitReference(serverLimit ? "Server.Limit" : "File.Limit")]
            };
        return (adapter, proxy);
    }

    [Test]
    [Arguments(0UL)]
    [Arguments(1UL)]
    [Arguments(ulong.MaxValue)]
    public async Task FileSizeReadsExactNamespaceZeroPropertyAndUInt64WithoutMutationPermission(ulong size)
    {
        var (adapter, proxy) = await SizeAdapter();
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        proxy.ReadValue = new Variant(size);

        var result = await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None);

        await Assert.That(result).IsEqualTo((ulong?)size);
        await Assert.That(proxy.BrowseRequests.Single().NodeId).IsEqualTo(new NodeId("File", 1));
        await Assert.That(proxy.BrowseRequests.Single().ReferenceTypeId).IsEqualTo(ReferenceTypeIds.HasProperty);
        await Assert.That(proxy.ReadRequests[^1].NodeId).IsEqualTo(new NodeId("Actual.Size", 1));
        await Assert.That(proxy.ReadRequests[^1].AttributeId).IsEqualTo(Attributes.Value);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(proxy.EndpointReads).IsEqualTo(0);
    }

    [Test]
    [Arguments("unknown")]
    [Arguments("denied")]
    [Arguments("uncertain")]
    [Arguments("service")]
    [Arguments("good-subcode")]
    public async Task FileSizeTreatsOnlyOperationBadNotSupportedAsUnknown(string outcome)
    {
        var (adapter, proxy) = await SizeAdapter();
        proxy.ReadValue = new Variant(0UL);
        proxy.ReadStatus = outcome switch
        {
            "unknown" or "service" => StatusCodes.BadNotSupported,
            "denied" => StatusCodes.BadUserAccessDenied,
            "good-subcode" => StatusCodes.GoodClamped,
            _ => StatusCodes.Uncertain
        };
        if (outcome == "service")
        {
            proxy.Header.ServiceResult = StatusCodes.BadNotSupported;
        }
        if (outcome == "good-subcode")
        {
            var size = await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None);
            await Assert.That(size).IsEqualTo((ulong?)0);
        }
        else if (outcome == "unknown")
        {
            var size = await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None);
            await Assert.That(size).IsNull();
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None));
            await Assert.That(error!.Code).IsEqualTo(outcome switch
            {
                "denied" => FederationErrorCode.PolicyDenied,
                "service" => FederationErrorCode.UnsupportedOperation,
                _ => FederationErrorCode.Unavailable
            });
            await Assert.That(error.InnerException is ServiceResultException).IsTrue();
            await Assert.That(error.Data.Contains("OpcUa.ResponseHeader")).IsTrue();
        }
    }

    [Test]
    [Arguments("uint")]
    [Arguments("negative")]
    [Arguments("text")]
    [Arguments("array")]
    [Arguments("null")]
    public async Task FileSizeRejectsNonUInt64ScalarValues(string kind)
    {
        var (adapter, proxy) = await SizeAdapter();
        proxy.ReadValue = kind switch
        {
            "uint" => new Variant(1u),
            "negative" => new Variant(-1L),
            "text" => new Variant("1"),
            "array" => Variant.From(new ulong[] { 1 }),
            _ => Variant.Null
        };

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message).IsEqualTo("FileType Size is not a UInt64.");
    }

    [Test]
    [Arguments("missing")]
    [Arguments("namespace")]
    [Arguments("case")]
    [Arguments("duplicate")]
    [Arguments("class")]
    [Arguments("remote")]
    public async Task FileSizeRejectsMissingAmbiguousOrNonlocalPropertyWithoutReadingValue(string kind)
    {
        var (adapter, proxy) = await SizeAdapter();
        var reference = SizeReference();
        if (kind == "namespace") reference.BrowseName = new QualifiedName("Size", 1);
        if (kind == "case") reference.BrowseName = new QualifiedName("size");
        if (kind == "class") reference.NodeClass = NodeClass.Object;
        if (kind == "remote") reference.NodeId = new ExpandedNodeId(new NodeId("Size", 1), null, 1u);
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = kind switch
            {
                "missing" => [],
                "duplicate" => [reference, SizeReference()],
                _ => [reference]
            }
        };
        var before = proxy.ReadCount;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(kind switch
        {
            "duplicate" => FederationErrorCode.Ambiguous,
            "class" or "remote" => FederationErrorCode.InvalidPackage,
            _ => FederationErrorCode.NotFound
        });
        await Assert.That(proxy.ReadCount).IsEqualTo(before);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileSizeRejectsSessionChangeDuringPropertyDiscoveryOrRead(bool duringRead)
    {
        var (adapter, proxy) = await SizeAdapter();
        proxy.ReadValue = new Variant(7UL);
        Action change = () => proxy.SessionId = new NodeId("Replacement", 0);
        proxy.AfterRead = duringRead ? change : null;
        proxy.AfterBrowse = duringRead ? null : change;
        var before = proxy.ReadCount;

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(proxy.ReadCount).IsEqualTo(before + (duringRead ? 1 : 0));
    }

    [Test]
    [Arguments("before")]
    [Arguments("browse")]
    [Arguments("read")]
    public async Task FileSizeObservesCancellationBeforeAndAfterNativeOperations(string phase)
    {
        var (adapter, proxy) = await SizeAdapter();
        proxy.ReadValue = new Variant(7UL);
        using var cancellation = new CancellationTokenSource();
        proxy.AfterBrowse = phase == "browse" ? cancellation.Cancel : null;
        proxy.AfterRead = phase == "read" ? cancellation.Cancel : null;
        if (phase == "before") cancellation.Cancel();
        var before = proxy.NativeOperationCount;

        var error = await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await adapter.ReadFileSizeAsync(new NodeId("File", 1), cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(before + (phase switch
        {
            "before" => 0,
            "browse" => 1,
            _ => 2
        }));
    }

    private static ReferenceDescription SizeReference() => new()
    {
        NodeId = new ExpandedNodeId(new NodeId("Actual.Size", 1)),
        BrowseName = new QualifiedName(BrowseNames.Size),
        NodeClass = NodeClass.Variable
    };

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task FileSizeCompletesDiscoveryWithinPageBudgetBeforeReadingProperty(int maxPages)
    {
        var (adapter, proxy) = CreateAdapter(maxPages);
        _ = await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.ReadValue = new Variant(3UL);
        byte[] continuation = [1];
        proxy.BrowseResultFactory = _ => new BrowseResult { ContinuationPoint = new ByteString(continuation) };
        proxy.NextBrowseReferences = [SizeReference()];
        proxy.NextBrowseContinuation = [];
        var before = proxy.ReadCount;
        if (maxPages == 1)
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(proxy.ReadCount).IsEqualTo(before);
            await Assert.That(proxy.NextBrowseCount).IsEqualTo(0);
            await Assert.That(proxy.ReleasedContinuations.Single())
                .IsEquivalentTo(new byte[] { 1 }, EqualityComparer<byte>.Default);
        }
        else
        {
            var result = await adapter.ReadFileSizeAsync(new NodeId("File", 1), CancellationToken.None);
            await Assert.That(result).IsEqualTo((ulong?)3);
            await Assert.That(proxy.NextBrowseCount).IsEqualTo(1);
            await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(0);
        }
    }

    private static async ValueTask<(OpcUaSessionAdapter Adapter, SessionProxy Proxy)> SizeAdapter()
    {
        var (adapter, proxy) = CreateAdapter();
        _ = await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.BrowseResultFactory = _ => new BrowseResult { References = [SizeReference()] };
        return (adapter, proxy);
    }

    private static readonly string[] s_namespaceUris = ["http://opcfoundation.org/UA/"];
    private static readonly string[] s_serverUris =
        ["urn:example:local-server", "urn:remote:server-one", "urn:Remote:Server%2fTwo"];
    private static readonly string[] s_externalNamespaceUris =
        ["http://opcfoundation.org/UA/", "urn:example:namespace-one", "urn:Exact:Namespace%2fTwo"];
    private static readonly string[] s_fileMethods = ["Open", "Read", "Write", "SetPosition", "Close"];

    [Test]
    [Arguments("Open")]
    [Arguments("Read")]
    [Arguments("Write")]
    [Arguments("SetPosition")]
    [Arguments("Close")]
    public async Task FileTransferCallsActualMethodOnSelectedObject(string method)
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("SelectedFile", 2);
        var actual = new NodeId("Actual." + method, 2);
        proxy.BrowseResultFactory = description =>
        {
            return new BrowseResult
            {
                References =
                [
                    new ReferenceDescription
                    {
                        NodeId = new ExpandedNodeId(actual),
                        BrowseName = new QualifiedName(method, 0),
                        NodeClass = NodeClass.Method
                    },
                    new ReferenceDescription
                    {
                        NodeId = new ExpandedNodeId(new NodeId("NotAMethod", 2)),
                        BrowseName = new QualifiedName(method, 0),
                        NodeClass = NodeClass.Variable
                    },
                    new ReferenceDescription
                    {
                        NodeId = new ExpandedNodeId(new NodeId("OtherNamespaceMethod", 2)),
                        BrowseName = new QualifiedName(method, 2),
                        NodeClass = NodeClass.Method
                    }
                ]
            };
        };
        await InvokeFileMethod(adapter, file, method);

        var browse = proxy.BrowseRequests.Single();
        await Assert.That(browse.NodeId).IsEqualTo(file);
        await Assert.That(browse.BrowseDirection).IsEqualTo(BrowseDirection.Forward);
        await Assert.That(browse.ReferenceTypeId).IsEqualTo(ReferenceTypeIds.HierarchicalReferences);
        var call = proxy.MethodCalls.Single();
        await Assert.That(call.ObjectId).IsEqualTo(file);
        await Assert.That(call.MethodId).IsEqualTo(actual);
        await Assert.That(call.InputArguments.Count).IsEqualTo(method is "Read" or "Write" or "SetPosition" ? 2 : 1);
        if (method == "Open")
        {
            await Assert.That(call.InputArguments[0].TryGetValue(out byte mode) && mode == 1).IsTrue();
        }
        else
        {
            await Assert.That(call.InputArguments[0].TryGetValue(out uint handle) && handle == 7u).IsTrue();
        }
        if (method == "Read")
        {
            await Assert.That(call.InputArguments[1].TryGetValue(out int length) && length == 64).IsTrue();
        }
        if (method == "Write")
        {
            await Assert.That(call.InputArguments[1].TryGetValue(out ByteString bytes)).IsTrue();
            await Assert.That(bytes.ToArray()).IsEquivalentTo(new byte[] { 1, 2 }, EqualityComparer<byte>.Default);
        }
        if (method == "SetPosition")
        {
            await Assert.That(call.InputArguments[1].TryGetValue(out ulong position) && position == 0UL).IsTrue();
        }
    }

    [Test]
    [Arguments("Open", false)]
    [Arguments("Read", false)]
    [Arguments("Write", false)]
    [Arguments("SetPosition", false)]
    [Arguments("Close", false)]
    [Arguments("Open", true)]
    [Arguments("Read", true)]
    [Arguments("Write", true)]
    [Arguments("SetPosition", true)]
    [Arguments("Close", true)]
    public async Task FileTransferRejectsMissingOrAmbiguousMethodsWithoutDeclarationFallback(
        string method, bool ambiguous)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = ambiguous
                ? new ArrayOf<ReferenceDescription>(
                    Enumerable.Range(1, 2).Select(index => new ReferenceDescription
                    {
                        NodeId = new ExpandedNodeId(new NodeId("Actual." + index, 1)),
                        BrowseName = new QualifiedName(method),
                        NodeClass = NodeClass.Method
                    }).ToArray())
                : [new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(new NodeId("WrongCaseMethod", 1)),
                    BrowseName = new QualifiedName(method.ToLowerInvariant()),
                    NodeClass = NodeClass.Method
                }]
        };

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await InvokeFileMethod(adapter, new NodeId("File", 1), method));

        await Assert.That(failure!.Code).IsEqualTo(
            ambiguous ? FederationErrorCode.Ambiguous : FederationErrorCode.NotFound);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("Open")]
    [Arguments("Read")]
    [Arguments("Write")]
    [Arguments("SetPosition")]
    [Arguments("Close")]
    public async Task FileTransferObservesCancellationAfterMethodDiscovery(string method)
    {
        var (adapter, proxy) = CreateAdapter();
        using var cancellation = new CancellationTokenSource();
        proxy.BrowseResultFactory = _ =>
        {
            cancellation.Cancel();
            return new BrowseResult
            {
                References = [new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(new NodeId("Actual", 1)),
                    BrowseName = new QualifiedName(method),
                    NodeClass = NodeClass.Method
                }]
            };
        };

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await InvokeFileMethod(adapter, new NodeId("File", 1), method, cancellation.Token));

        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("Open")]
    [Arguments("Read")]
    [Arguments("Write")]
    [Arguments("SetPosition")]
    [Arguments("Close")]
    public async Task FileTransferRejectsRemoteMethodTarget(string method)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = [new ReferenceDescription
            {
                NodeId = new ExpandedNodeId(new NodeId("RemoteMethod", 1), null, 1u),
                BrowseName = new QualifiedName(method),
                NodeClass = NodeClass.Method
            }]
        };

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await InvokeFileMethod(adapter, new NodeId("File", 1), method));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("OpenWrite")]
    [Arguments("Write")]
    [Arguments("SetPosition")]
    [Arguments("Close")]
    public async Task FileTransferRechecksEncryptionAfterMethodDiscovery(string method)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseResultFactory = _ =>
        {
            proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.Sign };
            return new BrowseResult
            {
                References = [new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(new NodeId("Actual", 1)),
                    BrowseName = new QualifiedName(method == "OpenWrite" ? "Open" : method),
                    NodeClass = NodeClass.Method
                }]
            };
        };

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await InvokeFileMethod(adapter, new NodeId("File", 1), method));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FileTransferFindsActualMethodOnContinuationPage()
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("SelectedFile", 2);
        var actual = new NodeId("Actual.Open", 2);
        proxy.BrowseResultFactory = _ => new BrowseResult { ContinuationPoint = new ByteString(new byte[] { 1 }) };
        proxy.NextBrowseReferences = [new ReferenceDescription
        {
            NodeId = new ExpandedNodeId(actual),
            BrowseName = new QualifiedName("Open"),
            NodeClass = NodeClass.Method
        }];

        var handle = await adapter.OpenAsync(file, 6, CancellationToken.None);

        await Assert.That(handle).IsEqualTo(7u);
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(1);
        var call = proxy.MethodCalls.Single();
        await Assert.That(call.ObjectId).IsEqualTo(file);
        await Assert.That(call.MethodId).IsEqualTo(actual);
        await Assert.That(call.InputArguments[0].TryGetValue(out byte mode) && mode == 6).IsTrue();
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(0);
    }

    [Test]
    public async Task FileTransferDoesNotCallAPartiallyDiscoveredMethodAfterBrowseBudgetExhaustion()
    {
        var (adapter, proxy) = CreateAdapter(maxBrowsePages: 1);
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            ContinuationPoint = new ByteString(new byte[] { 1 }),
            References = [new ReferenceDescription
            {
                NodeId = new ExpandedNodeId(new NodeId("Actual.Open", 1)),
                BrowseName = new QualifiedName("Open"),
                NodeClass = NodeClass.Method
            }]
        };

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.OpenAsync(new NodeId("File", 1), 1, CancellationToken.None));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(0);
        await Assert.That(proxy.ReleasedContinuations.Single())
            .IsEquivalentTo(new byte[] { 1 }, EqualityComparer<byte>.Default);
    }

    [Test]
    [Arguments("Open", "namespace")]
    [Arguments("Open", "browse")]
    [Arguments("Open", "call")]
    [Arguments("OpenWrite", "namespace")]
    [Arguments("OpenWrite", "browse")]
    [Arguments("OpenWrite", "call")]
    [Arguments("Read", "namespace")]
    [Arguments("Read", "browse")]
    [Arguments("Read", "call")]
    [Arguments("Write", "namespace")]
    [Arguments("Write", "browse")]
    [Arguments("Write", "call")]
    [Arguments("SetPosition", "namespace")]
    [Arguments("SetPosition", "browse")]
    [Arguments("SetPosition", "call")]
    [Arguments("Close", "namespace")]
    [Arguments("Close", "browse")]
    [Arguments("Close", "call")]
    public async Task FileTransferRejectsSessionChangeAcrossAwaitedOperations(string method, string stage)
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("File", 1);
        Action replaceSession = () => proxy.SessionId = new NodeId("ReplacementSession", 0);
        if (stage == "namespace")
        {
            proxy.AfterRead = replaceSession;
        }
        if (stage == "browse")
        {
            proxy.AfterBrowse = replaceSession;
        }
        if (stage == "call")
        {
            proxy.AfterCall = replaceSession;
        }

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await InvokeFileMethod(adapter, file, method));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(failure.Message).Contains("Session changed");
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(stage == "call" ? 1 : 0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(stage == "namespace" ? 0 : 1);
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(0);
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileTransferDoesNotReuseOrReleaseContinuationInReplacementSession(bool duringNext)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            ContinuationPoint = new ByteString(new byte[] { 1 })
        };
        Action replaceSession = () => proxy.SessionId = new NodeId("ReplacementSession", 0);
        if (duringNext)
        {
            proxy.AfterBrowseNext = replaceSession;
        }
        else
        {
            proxy.AfterBrowse = replaceSession;
        }

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.OpenAsync(new NodeId("File", 1), 1, CancellationToken.None));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(duringNext ? 1 : 0);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(0);
        var cleanup = failure.Data["OpcUa.ContinuationReleaseFailure"] as FederationException;
        await Assert.That(cleanup).IsNotNull();
        await Assert.That(cleanup!.Code).IsEqualTo(FederationErrorCode.Unavailable);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileTransferReadHandleExemptionDoesNotCrossSessionChangeDuringDiscovery(bool close)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        var file = new NodeId("File", 1);
        var handle = await adapter.OpenAsync(file, 1, CancellationToken.None);
        proxy.AfterBrowse = () => proxy.SessionId = new NodeId("ReplacementSession", 0);
        var before = proxy.MethodCalls.Count;

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (close)
            {
                await adapter.CloseAsync(file, handle, CancellationToken.None);
            }
            else
            {
                await adapter.SetPositionAsync(file, handle, 0, CancellationToken.None);
            }
        });

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(before);
        proxy.AfterBrowse = null;
        var retry = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CloseAsync(file, handle, CancellationToken.None));
        await Assert.That(retry!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(before);
    }

    [Test]
    [Arguments("Open")]
    [Arguments("Size")]
    [Arguments("FileLimit")]
    [Arguments("ServerLimit")]
    public async Task FileOperationsRefreshNamespaceMappingWhenSessionChangesBetweenOperations(string operation)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:target", "urn:other"];
        _ = await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var name = operation switch
        {
            "Open" => BrowseNames.Open,
            "Size" => BrowseNames.Size,
            _ => BrowseNames.MaxByteStringLength
        };
        proxy.BrowseResultFactory = request => operation == "ServerLimit" &&
            request.NodeId != ObjectIds.Server_ServerCapabilities
            ? new BrowseResult()
            : new BrowseResult
            {
                References = [new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(new NodeId("Actual", 0), "urn:target"),
                    BrowseName = new QualifiedName(name),
                    NodeClass = operation == "Open" ? NodeClass.Method : NodeClass.Variable
                }]
            };
        proxy.SessionId = new NodeId("Replacement", 0);
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:other", "urn:target"];
        proxy.AfterRead = () =>
        {
            if (proxy.ReadRequests[^1].NodeId == VariableIds.Server_NamespaceArray)
            {
                proxy.ReadValue = operation == "Size" ? new Variant(3UL) : new Variant(3u);
            }
        };
        var file = new NodeId("File", 2);

        if (operation == "Open")
        {
            var handle = await adapter.OpenAsync(file, 1, CancellationToken.None);
            await Assert.That(handle).IsEqualTo(7u);
            await Assert.That(proxy.MethodCalls.Single().MethodId).IsEqualTo(new NodeId("Actual", 2));
        }
        else if (operation == "Size")
        {
            var size = await adapter.ReadFileSizeAsync(file, CancellationToken.None);
            await Assert.That(size).IsEqualTo((ulong?)3);
        }
        else
        {
            var limit = await adapter.ReadFileMaxByteStringLengthAsync(file, CancellationToken.None);
            await Assert.That(limit).IsEqualTo((uint?)3);
        }
        if (operation != "Open")
        {
            await Assert.That(proxy.ReadRequests[^1].NodeId).IsEqualTo(new NodeId("Actual", 2));
        }
        await Assert.That(proxy.ReadRequests.Count(request => request.NodeId == VariableIds.Server_NamespaceArray))
            .IsEqualTo(2);
        var before = proxy.ReadCount;
        if (operation == "Open")
        {
            _ = await adapter.OpenAsync(file, 1, CancellationToken.None);
        }
        else if (operation == "Size")
        {
            _ = await adapter.ReadFileSizeAsync(file, CancellationToken.None);
        }
        else
        {
            _ = await adapter.ReadFileMaxByteStringLengthAsync(file, CancellationToken.None);
        }
        await Assert.That(proxy.ReadCount).IsEqualTo(before + (operation == "Open" ? 0 : 1));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileOpenDoesNotFallBackToPreviousSessionNamespaceTable(bool invalidTable)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:target"];
        _ = await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.SessionId = new NodeId("Replacement", 0);
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:other"];
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = [new ReferenceDescription
            {
                NodeId = new ExpandedNodeId(new NodeId("Actual.Open", 0), "urn:target"),
                BrowseName = new QualifiedName(BrowseNames.Open),
                NodeClass = NodeClass.Method
            }]
        };
        if (invalidTable) proxy.ReadValue = new Variant(3u);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.OpenAsync(new NodeId("File", 1), 1, CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(invalidTable
            ? FederationErrorCode.InvalidPackage : FederationErrorCode.NotFound);
        await Assert.That(proxy.ReadCount).IsEqualTo(2);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(invalidTable ? 0 : 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NamespaceArrayDoesNotCacheCancelledOrChangedSessionResults(bool cancelled)
    {
        var (adapter, proxy) = CreateAdapter();
        using var cancellation = new CancellationTokenSource();
        proxy.AfterRead = () =>
        {
            if (cancelled) cancellation.Cancel();
            else proxy.SessionId = new NodeId("Replacement", 0);
        };
        if (cancelled)
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await adapter.ReadNamespaceArrayAsync(cancellation.Token));
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.ReadNamespaceArrayAsync(cancellation.Token));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        }
        proxy.AfterRead = null;
        var handle = await adapter.OpenAsync(new NodeId("File", 1), 1, CancellationToken.None);
        await Assert.That(handle).IsEqualTo(7u);
        await Assert.That(proxy.ReadCount).IsEqualTo(2);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FileTransferCanOpenAgainWithFreshNamespaceTableAfterSessionTransition()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.AfterCall = () => proxy.SessionId = new NodeId("ReplacementSession", 0);
        var file = new NodeId("File", 1);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.OpenAsync(file, 1, CancellationToken.None));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(proxy.ReadCount).IsEqualTo(1);
        proxy.AfterCall = null;
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:new-session"];

        var handle = await adapter.OpenAsync(file, 1, CancellationToken.None);

        await Assert.That(handle).IsEqualTo(7u);
        await Assert.That(proxy.ReadCount).IsEqualTo(2);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(2);
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        await adapter.CloseAsync(file, handle, CancellationToken.None);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(3);
    }

    private static async ValueTask InvokeFileMethod(OpcUaSessionAdapter adapter, NodeId file, string method,
        CancellationToken cancellationToken = default)
    {
        switch (method)
        {
            case "Open":
                var handle = await adapter.OpenAsync(file, 1, cancellationToken);
                await Assert.That(handle).IsEqualTo(7u);
                break;
            case "OpenWrite":
                _ = await adapter.OpenAsync(file, 6, cancellationToken);
                break;
            case "Read":
                var bytes = await adapter.ReadAsync(file, 7, 64, cancellationToken);
                await Assert.That(bytes).IsEquivalentTo(new byte[] { 1, 2 }, EqualityComparer<byte>.Default);
                break;
            case "Write":
                await adapter.WriteAsync(file, 7, [1, 2], cancellationToken);
                break;
            case "SetPosition":
                await adapter.SetPositionAsync(file, 7, 0, cancellationToken);
                break;
            case "Close":
                await adapter.CloseAsync(file, 7, cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(method));
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(int.MinValue)]
    public async Task FileTransferReadRejectsNonpositiveLengthBeforeNativeOperations(int length)
    {
        var (adapter, proxy) = CreateAdapter();

        var failure = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await adapter.ReadAsync(new NodeId("File", 1), 7, length, CancellationToken.None));

        await Assert.That(failure!.ParamName).IsEqualTo("length");
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(1, 1)]
    [Arguments(2, 1)]
    [Arguments(2, 2)]
    [Arguments(2, int.MaxValue)]
    public async Task FileTransferReadEnforcesRequestedLengthAndPreservesShortOrEmptyChunks(int returned, int length)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.ReadMethodBytes = Enumerable.Range(0, returned).Select(value => (byte)value).ToArray();

        if (returned > length)
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.ReadAsync(new NodeId("File", 1), 7, length, CancellationToken.None));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains("more bytes than requested");
        }
        else
        {
            var bytes = await adapter.ReadAsync(new NodeId("File", 1), 7, length, CancellationToken.None);
            await Assert.That(bytes).IsEquivalentTo(proxy.ReadMethodBytes, EqualityComparer<byte>.Default);
        }
        var call = proxy.MethodCalls.Single();
        await Assert.That(call.MethodId).IsEqualTo(new NodeId("Actual.Read", 1));
        await Assert.That(call.InputArguments[1].TryGetValue(out int requested) && requested == length).IsTrue();
    }

    [Test]
    [Arguments("Write", 1)]
    [Arguments("Write", 2)]
    [Arguments("SetPosition", 1)]
    [Arguments("SetPosition", 2)]
    [Arguments("Close", 1)]
    [Arguments("Close", 2)]
    public async Task FileTransferVoidMethodsRejectUnexpectedOutputsWithoutRetry(string method, int count)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.MethodOutputs = _ => new ArrayOf<Variant>(
            Enumerable.Repeat(new Variant(7u), count).ToArray());

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await InvokeFileMethod(adapter, new NodeId("File", 1), method));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains(method);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(1);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments((byte)1, false, false)]
    [Arguments((byte)1, true, false)]
    [Arguments((byte)6, false, false)]
    [Arguments((byte)6, true, false)]
    [Arguments((byte)1, false, true)]
    [Arguments((byte)1, true, true)]
    [Arguments((byte)6, false, true)]
    [Arguments((byte)6, true, true)]
    public async Task FileTransferMalformedOpenClosesOnlyReadHandles(
        byte mode, bool closeFails, bool cancelDuringOpen)
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("File", 1);
        if (mode == 1)
        {
            proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        }
        using var cancellation = new CancellationTokenSource();
        proxy.MethodOutputs = call =>
        {
            if (call.MethodId.IdentifierAsString == "Actual.Open")
            {
                if (cancelDuringOpen)
                {
                    cancellation.Cancel();
                }
                if (closeFails)
                {
                    proxy.CallStatus = StatusCodes.BadUserAccessDenied;
                }
                return [new Variant(11u), new Variant("extra")];
            }
            return [];
        };

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.OpenAsync(file, mode, cancellation.Token));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("output count");
        if (mode == 6)
        {
            await Assert.That(proxy.MethodCalls.Count).IsEqualTo(1);
            await Assert.That(failure.Data.Contains("OpcUa.FileCloseFailure")).IsFalse();
            return;
        }
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(2);
        var close = proxy.MethodCalls[1];
        await Assert.That(close.ObjectId).IsEqualTo(file);
        await Assert.That(close.MethodId).IsEqualTo(new NodeId("Actual.Close", 1));
        await Assert.That(close.InputArguments[0].TryGetValue(out uint handle) && handle == 11u).IsTrue();
        await Assert.That(proxy.MethodTokens[0]).IsEqualTo(cancellation.Token);
        await Assert.That(proxy.MethodTokens[1].CanBeCanceled).IsFalse();
        await Assert.That(failure.Data.Contains("OpcUa.FileCloseFailure")).IsEqualTo(closeFails);
        if (closeFails)
        {
            var cleanup = failure.Data["OpcUa.FileCloseFailure"] as FederationException;
            await Assert.That(cleanup).IsNotNull();
            await Assert.That(cleanup!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(((ServiceResultException)cleanup.InnerException!).StatusCode)
                .IsEqualTo(StatusCodes.BadUserAccessDenied);
        }
        else if (mode == 1)
        {
            var retry = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.CloseAsync(file, 11u, CancellationToken.None));
            await Assert.That(retry!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(proxy.MethodCalls.Count).IsEqualTo(2);
        }
    }

    [Test]
    [Arguments("Open", "none")]
    [Arguments("Open", "signed")]
    [Arguments("Open", "string")]
    [Arguments("Open", "null")]
    [Arguments("Open", "extra")]
    [Arguments("Read", "none")]
    [Arguments("Read", "signed")]
    [Arguments("Read", "unsigned")]
    [Arguments("Read", "string")]
    [Arguments("Read", "null")]
    [Arguments("Read", "extra")]
    public async Task FileTransferRejectsMissingOrMistypedSingleOutputs(string method, string shape)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.MethodOutputs = _ => shape switch
        {
            "none" => [],
            "signed" => [new Variant(7)],
            "unsigned" => [new Variant(7u)],
            "string" => [new Variant("7")],
            "null" => [Variant.Null],
            _ => [new Variant(new ByteString(new byte[] { 1 })), new Variant(7u)]
        };

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await InvokeFileMethod(adapter, new NodeId("File", 1), method));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains(method);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("Open")]
    [Arguments("Read")]
    [Arguments("Write")]
    [Arguments("SetPosition")]
    [Arguments("Close")]
    public async Task FileTransferNativeFailurePrecedesMalformedOutputs(string method)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.CallStatus = StatusCodes.BadUserAccessDenied;
        proxy.MethodOutputs = _ => [new Variant("malformed")];

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await InvokeFileMethod(adapter, new NodeId("File", 1), method));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FileTransferMalformedSuccessfulCloseConsumesReadHandleExemption()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        var file = new NodeId("File", 1);
        var handle = await adapter.OpenAsync(file, 1, CancellationToken.None);
        proxy.MethodOutputs = _ => [new Variant(7u)];

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CloseAsync(file, handle, CancellationToken.None));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var calls = proxy.MethodCalls.Count;
        var retry = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CloseAsync(file, handle, CancellationToken.None));
        await Assert.That(retry!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(calls);
    }

    [Test]
    [Arguments(0u)]
    [Arguments(uint.MaxValue)]
    public async Task FileTransferPreservesFullUInt32HandleRange(uint expected)
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("File", 1);
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        proxy.MethodOutputs = call => call.MethodId.IdentifierAsString == "Actual.Open"
            ? [new Variant(expected)] : [];

        var handle = await adapter.OpenAsync(file, 1, CancellationToken.None);
        await adapter.CloseAsync(file, handle, CancellationToken.None);

        await Assert.That(handle).IsEqualTo(expected);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(2);
        await Assert.That(proxy.MethodCalls[1].InputArguments[0].TryGetValue(out uint closed) && closed == expected)
            .IsTrue();
    }

    [Test]
    [Arguments("namespace")]
    [Arguments("browse")]
    [Arguments("next")]
    [Arguments("call")]
    public async Task NamedRegistryMutationRejectsSessionChangeAcrossNativeOperations(string phase)
    {
        var (adapter, proxy) = CreateAdapter();
        byte[] continuation = [1];
        var method = new ReferenceDescription
        {
            BrowseName = new QualifiedName("CreateResource", 1),
            NodeClass = NodeClass.Method,
            NodeId = new ExpandedNodeId(new NodeId("Actual.Create", 1))
        };
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = phase == "next" ? [] : [method],
            ContinuationPoint = phase == "next" ? new ByteString(continuation) : default
        };
        proxy.NextBrowseReferences = [method];
        proxy.NextBrowseContinuation = [];
        Action change = () => proxy.SessionId = new NodeId("Replacement", 0);
        if (phase == "namespace") proxy.AfterRead = change;
        if (phase == "browse") proxy.AfterBrowse = change;
        if (phase == "next") proxy.AfterBrowseNext = change;
        if (phase == "call") proxy.AfterCall = change;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CallMethodAsync(new NodeId("Group", 1), "CreateResource", [], CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(phase == "call" ? 1 : 0);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(phase == "namespace" ? 0 : 1);
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(phase == "next" ? 1 : 0);
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(0);
        if (phase == "next")
        {
            var cleanup = error.Data["OpcUa.ContinuationReleaseFailure"] as FederationException;
            await Assert.That(cleanup!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        }
    }

    [Test]
    public async Task NamedRegistryMutationRetainsNativeStatusWhenSessionAlsoChanges()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = [new ReferenceDescription
            {
                BrowseName = new QualifiedName("CreateResource", 1),
                NodeClass = NodeClass.Method,
                NodeId = new ExpandedNodeId(new NodeId("Actual.Create", 1))
            }]
        };
        proxy.CallStatus = StatusCodes.BadUserAccessDenied;
        proxy.AfterCall = () => proxy.SessionId = new NodeId("Replacement", 0);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CallMethodAsync(new NodeId("Group", 1), "CreateResource", [], CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(1);
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("ok")]
    [Arguments("sign-only")]
    [Arguments("other-application")]
    [Arguments("decoy-only")]
    [Arguments("old-namespace")]
    [Arguments("subtype")]
    [Arguments("wrong-ancestor")]
    [Arguments("session-changed")]
    [Arguments("bad-call")]
    [Arguments("qualified-good-call")]
    public async Task DeploymentUsesQualifiedComponentsOnTheVerifiedEncryptedSession(string scenario)
    {
        const string application = "urn:test:verified";
        const ushort qualified = 2;
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = new EndpointDescription
        {
            SecurityMode = scenario == "sign-only" ? MessageSecurityMode.Sign : MessageSecurityMode.SignAndEncrypt,
            Server = new ApplicationDescription { ApplicationUri = scenario == "other-application" ? "urn:test:other" : application }
        };
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:test:registry",
            scenario == "old-namespace" ? "urn:xregistry:federation:deployment:v1" : "http://opcfoundation.org/UA/RegistryFederation/"];
        var root = new NodeId("Registry", 1);
        var component = new NodeId("deployment", qualified);
        var type = new NodeId("deployment-type", qualified);
        var subtype = new NodeId("vendor-deployment-type", 1);
        var derived = scenario is "subtype" or "wrong-ancestor";
        var method = new NodeId("deployment-commit", qualified);
        proxy.BrowseResultFactory = browse =>
        {
            if (browse.NodeId == root)
            {
                proxy.ReadValue = new Variant(derived ? new QualifiedName("VendorDeploymentType", 1)
                    : new QualifiedName("FederationDeploymentType", qualified));
                var match = new ReferenceDescription
                {
                    BrowseName = new QualifiedName("Deployment", qualified),
                    NodeClass = NodeClass.Object,
                    NodeId = new ExpandedNodeId(component),
                    TypeDefinition = new ExpandedNodeId(derived ? subtype : type)
                };
                var decoy = new ReferenceDescription
                {
                    BrowseName = new QualifiedName("Deployment", 1),
                    NodeClass = NodeClass.Object,
                    NodeId = new ExpandedNodeId(new NodeId("decoy", 1))
                };
                return new BrowseResult { References = scenario == "decoy-only" ? [decoy] : [decoy, match] };
            }
            if (browse.NodeId == subtype && browse.BrowseDirection == BrowseDirection.Inverse &&
                browse.ReferenceTypeId == ReferenceTypeIds.HasSubtype)
            {
                var name = new QualifiedName("FederationDeploymentType", scenario == "subtype" ? qualified : (ushort)1);
                proxy.ReadValue = new Variant(name);
                return new BrowseResult
                {
                    References = [new ReferenceDescription
                    {
                        BrowseName = name, NodeClass = NodeClass.ObjectType, NodeId = new ExpandedNodeId(type)
                    }]
                };
            }
            if (browse.NodeId == type && browse.BrowseDirection == BrowseDirection.Inverse &&
                browse.ReferenceTypeId == ReferenceTypeIds.HasSubtype)
            {
                return new BrowseResult
                {
                    References = [new ReferenceDescription
                {
                    NodeClass = NodeClass.ObjectType, NodeId = new ExpandedNodeId(ObjectTypeIds.BaseObjectType)
                }]
                };
            }
            if (browse.NodeId == component && browse.ReferenceTypeId == ReferenceTypeIds.HasComponent)
            {
                return new BrowseResult
                {
                    References = [new ReferenceDescription
                {
                    BrowseName = new QualifiedName("Commit", qualified), NodeClass = NodeClass.Method, NodeId = new ExpandedNodeId(method)
                }]
                };
            }
            throw new InvalidDataException("Unexpected OPC UA deployment browse.");
        };
        var target = RegistryPath.Parse("/gs/g/rs/r/versions/v1");
        var stage = new HttpsDeploymentReply.Stage("stage", target, DeploymentMode.Create, null, 0, 1, DateTimeOffset.UtcNow);
        var request = new DeploymentRequest.Commit(stage.Id, "opaque", RegistryJson.Parse("{}").RootElement);
        var output = OpcUaDeploymentReply.Encode(new HttpsDeploymentReply.Committed(true, target, 1, null), new());
        proxy.MethodOutputs = _ => [new Variant(StatusCodes.Good), new Variant(output.Result)];
        if (scenario == "bad-call") { proxy.CallStatus = StatusCodes.BadUserAccessDenied; }
        if (scenario == "qualified-good-call") { proxy.CallStatus = StatusCodes.GoodClamped; }
        var recorded = 0;
        ValueTask<HttpsDeploymentReply> Send() => adapter.CallDeploymentAsync(root, proxy.SessionId, application, request, new(), 1, stage, _ =>
        {
            if (proxy.MethodCalls.Count != 0) { throw new InvalidOperationException("The Call preceded the journal callback."); }
            recorded++;
            if (scenario == "session-changed") { proxy.SessionId = new NodeId("replacement", 0); }
            return ValueTask.CompletedTask;
        }, CancellationToken.None);
        if (scenario is "ok" or "subtype")
        {
            await Assert.That(await Send() is HttpsDeploymentReply.Committed { Created: true, Epoch: 1 }).IsTrue();
        }
        else if (scenario is "bad-call" or "qualified-good-call")
        {
            var failure = await Assert.That(async () => await Send()).Throws<NativeDeploymentCommitUnknownException>();
            await Assert.That(failure!.Stage.Id).IsEqualTo(stage.Id);
        }
        else
        {
            var failure = await Assert.That(async () => await Send()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(scenario switch
            {
                "decoy-only" or "old-namespace" => FederationErrorCode.NotFound,
                "wrong-ancestor" => FederationErrorCode.InvalidPackage,
                "session-changed" => FederationErrorCode.Unavailable,
                _ => FederationErrorCode.PolicyDenied
            });
        }
        await Assert.That(recorded).IsEqualTo(scenario is "ok" or "subtype" or "bad-call" or "qualified-good-call" or "session-changed" ? 1 : 0);
        if (scenario is "ok" or "subtype" or "bad-call" or "qualified-good-call")
        {
            var call = proxy.MethodCalls.Single();
            await Assert.That(call.ObjectId).IsEqualTo(component);
            await Assert.That(call.MethodId).IsEqualTo(method);
        }
        else
        {
            await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task NamedRegistryMutationRefreshesNamespaceMappingBeforeReconnectionCall()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:target", "urn:other"];
        _ = await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.SessionId = new NodeId("Replacement", 0);
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:other", "urn:target"];
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = [new ReferenceDescription
            {
                BrowseName = new QualifiedName("CreateResource", 2),
                NodeClass = NodeClass.Method,
                NodeId = new ExpandedNodeId(new NodeId("Actual.Create", 0), "urn:target")
            }]
        };
        var exactVersion = new NodeId("Version", 2);
        proxy.MethodOutputs = _ => [new Variant(exactVersion), new Variant("v1"), new Variant(42u)];
        var group = new NodeId("Group", 2);

        var result = await adapter.CallMethodAsync(group, "CreateResource", [new Variant("schema-a")],
            CancellationToken.None);

        await Assert.That(proxy.ReadCount).IsEqualTo(2);
        await Assert.That(proxy.MethodCalls.Single().ObjectId).IsEqualTo(group);
        await Assert.That(proxy.MethodCalls.Single().MethodId).IsEqualTo(new NodeId("Actual.Create", 2));
        await Assert.That(proxy.MethodCalls.Single().InputArguments[0].TryGetValue(out string? id) && id == "schema-a")
            .IsTrue();
        await Assert.That(result.Count).IsEqualTo(3);
        await Assert.That(result[0].TryGetValue(out NodeId node) && node == exactVersion).IsTrue();
        await Assert.That(result[1].TryGetValue(out string? version) && version == "v1").IsTrue();
        await Assert.That(result[2].TryGetValue(out uint handle) && handle == 42u).IsTrue();
    }

    [Test]
    [Arguments(MessageSecurityMode.None)]
    [Arguments(MessageSecurityMode.Sign)]
    [Arguments(MessageSecurityMode.SignAndEncrypt)]
    public async Task FileTransferOpenValidatesEveryModeBitCombinationBeforeNativeOperations(
        MessageSecurityMode security)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = new EndpointDescription { SecurityMode = security };
        var file = new NodeId("File", 1);
        for (var candidate = 0; candidate <= byte.MaxValue; candidate++)
        {
            var mode = (byte)candidate;
            var valid = mode is 1 or 2 or 3 or 6 or 7 or 9 or 10 or 11 or 14 or 15;
            var writable = mode is 2 or 3 or 6 or 7 or 10 or 11 or 14 or 15;
            var before = proxy.NativeOperationCount;
            if (!valid || writable && security != MessageSecurityMode.SignAndEncrypt)
            {
                var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                    await adapter.OpenAsync(file, mode, CancellationToken.None));
                await Assert.That(failure!.Code).IsEqualTo(
                    !valid ? FederationErrorCode.InvalidPackage : FederationErrorCode.PolicyDenied);
                await Assert.That(proxy.NativeOperationCount).IsEqualTo(before);
            }
            else
            {
                var handle = await adapter.OpenAsync(file, mode, CancellationToken.None);
                await Assert.That(handle).IsEqualTo(7u);
                var call = proxy.MethodCalls[^1];
                await Assert.That(call.ObjectId).IsEqualTo(file);
                await Assert.That(call.MethodId).IsEqualTo(new NodeId("Actual.Open", 1));
                await Assert.That(call.InputArguments.Count).IsEqualTo(1);
                await Assert.That(call.InputArguments[0].TryGetValue(out byte actual) && actual == mode).IsTrue();
                await adapter.CloseAsync(file, handle, CancellationToken.None);
            }
        }
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(
            security == MessageSecurityMode.SignAndEncrypt ? 20 : 4);
    }

    [Test]
    [Arguments(MessageSecurityMode.None)]
    [Arguments(MessageSecurityMode.Sign)]
    public async Task FileTransferReadAppendModeAllowsReadOnlyPositionAndCloseWithoutMutationPermission(
        MessageSecurityMode security)
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("File", 1);
        proxy.Endpoint = new EndpointDescription { SecurityMode = security };

        var handle = await adapter.OpenAsync(file, 9, CancellationToken.None);
        await adapter.SetPositionAsync(file, handle, 0, CancellationToken.None);
        var bytes = await adapter.ReadAsync(file, handle, 2, CancellationToken.None);
        var calls = proxy.MethodCalls.Count;
        var writeFailure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.WriteAsync(file, handle, [3], CancellationToken.None));
        await Assert.That(writeFailure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(calls);
        await adapter.CloseAsync(file, handle, CancellationToken.None);

        await Assert.That(bytes).IsEquivalentTo(new byte[] { 1, 2 }, EqualityComparer<byte>.Default);
        await Assert.That(string.Join("|", proxy.MethodCalls.Select(call => call.MethodId.IdentifierAsString)))
            .IsEqualTo("Actual.Open|Actual.SetPosition|Actual.Read|Actual.Close");
        var beforeRetry = proxy.NativeOperationCount;
        var retry = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CloseAsync(file, handle, CancellationToken.None));
        await Assert.That(retry!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(beforeRetry);
    }

    [Test]
    [Arguments((byte)0)]
    [Arguments((byte)9)]
    [Arguments((byte)255)]
    public async Task FileTransferOpenPreCancellationPrecedesModeAndChannelInspection(byte mode)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = null;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await adapter.OpenAsync(new NodeId("File", 1), mode, cancellation.Token));

        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(proxy.EndpointReads).IsEqualTo(0);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(MessageSecurityMode.None)]
    [Arguments(MessageSecurityMode.Sign)]
    [Arguments(MessageSecurityMode.Invalid)]
    public async Task MutationsRejectUnencryptedChannelsBeforeNativeOperations(MessageSecurityMode mode)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = new EndpointDescription { SecurityMode = mode };
        var node = new NodeId("Target", 1);
        Func<ValueTask>[] mutations =
        [
            async () => { _ = await adapter.OpenAsync(node, 2, CancellationToken.None); },
            async () => { _ = await adapter.OpenAsync(node, 6, CancellationToken.None); },
            async () => { _ = await adapter.OpenAsync(node, 10, CancellationToken.None); },
            () => adapter.WriteAsync(node, 7, [1], CancellationToken.None),
            () => adapter.WriteValueAsync(node, new Variant("value"), CancellationToken.None),
            async () => { _ = await adapter.CallMethodAsync(node, "GetOrCreateResource", [], CancellationToken.None); },
            () => adapter.SetPositionAsync(node, 7, 0, CancellationToken.None),
            () => adapter.CloseAsync(node, 7, CancellationToken.None)
        ];
        foreach (var mutation in mutations)
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await mutation());
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        }
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(MessageSecurityMode.None)]
    [Arguments(MessageSecurityMode.Sign)]
    public async Task NamedMutationRechecksChannelAfterMethodDiscovery(MessageSecurityMode changedMode)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseResultFactory = _ =>
        {
            proxy.Endpoint = new EndpointDescription { SecurityMode = changedMode };
            return new BrowseResult
            {
                References = [new ReferenceDescription
                {
                    NodeClass = NodeClass.Method,
                    BrowseName = new QualifiedName("Delete"),
                    NodeId = new ExpandedNodeId(55u)
                }]
            };
        };

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CallMethodAsync(new NodeId("Target", 1), "Delete", [], CancellationToken.None));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(2);
        await Assert.That(proxy.ReadRequests.Single().NodeId).IsEqualTo(VariableIds.Server_NamespaceArray);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(1);
        await Assert.That(proxy.MethodCalls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MutationsRejectMissingChannelSecurityBeforeNativeOperations()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = null;

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.WriteValueAsync(new NodeId("Target", 1), new Variant("value"), CancellationToken.None));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(0);
    }

    [Test]
    public async Task MutationPreCancellationAvoidsChannelAccessAndNativeOperations()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = null;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await adapter.WriteValueAsync(new NodeId("Target", 1), new Variant("value"), cancellation.Token));

        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(proxy.EndpointReads).IsEqualTo(0);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("file")]
    [Arguments("session")]
    [Arguments("handle")]
    [Arguments("closed")]
    public async Task ReadHandleExemptionDoesNotAuthorizeAnotherFileSessionOrHandle(string changed)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        var file = new NodeId("File", 1);
        var handle = await adapter.OpenAsync(file, 1, CancellationToken.None);
        if (changed == "session")
        {
            proxy.SessionId = new NodeId("AnotherSession", 0);
        }
        if (changed == "closed")
        {
            await adapter.CloseAsync(file, handle, CancellationToken.None);
        }
        var before = proxy.NativeOperationCount;

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CloseAsync(changed == "file" ? new NodeId("AnotherFile", 1) : file,
                changed == "handle" ? handle + 1 : handle, CancellationToken.None));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(before);
    }

    [Test]
    public async Task ReadHandleCanCloseOnAnUnsecuredChannelAndRetryNativeCloseFailure()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        var file = new NodeId("File", 1);
        var handle = await adapter.OpenAsync(file, 1, CancellationToken.None);
        proxy.CallStatus = StatusCodes.BadResourceUnavailable;
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CloseAsync(file, handle, CancellationToken.None));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        proxy.CallStatus = StatusCodes.Good;

        await adapter.SetPositionAsync(file, handle, 0, CancellationToken.None);
        await adapter.CloseAsync(file, handle, CancellationToken.None);

        await Assert.That(proxy.NativeOperationCount).IsEqualTo(9);
        await Assert.That(proxy.MethodCalls.Select(call => call.MethodId)).IsEquivalentTo(
            [new("Actual.Open", 1), new("Actual.Close", 1), new("Actual.SetPosition", 1), new("Actual.Close", 1)],
            EqualityComparer<NodeId>.Default);
    }

    [Test]
    public async Task ReusedReadHandleDoesNotAuthorizeCommittingAWritableOpen()
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("File", 1);
        var readHandle = await adapter.OpenAsync(file, 1, CancellationToken.None);
        var writeHandle = await adapter.OpenAsync(file, 6, CancellationToken.None);
        await Assert.That(writeHandle).IsEqualTo(readHandle);
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.None };
        var before = proxy.NativeOperationCount;

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CloseAsync(file, writeHandle, CancellationToken.None));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(before);
    }

    [Test]
    public async Task WritableHandleCloseRejectsAChannelDowngradeAndCanRetrySecurely()
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("File", 1);
        var handle = await adapter.OpenAsync(file, 6, CancellationToken.None);
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.Sign };
        var before = proxy.NativeOperationCount;

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CloseAsync(file, handle, CancellationToken.None));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(before);
        proxy.Endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt };
        await adapter.CloseAsync(file, handle, CancellationToken.None);
        await Assert.That(proxy.NativeOperationCount).IsEqualTo(before + 2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryOriginCaptureResolvesSourceContextAndSurvivesTableReordering(bool opaque)
    {
        var (adapter, proxy) = CreateAdapter();
        object identifier = opaque ? new byte[] { 0, 128, 255 } : "Registry";
        var expected = OpcUaRegistryOrigin.Application(new(
            s_serverUris[2], s_externalNamespaceUris[2], opaque ? IdType.Opaque : IdType.String, identifier));
        var node = opaque ? new NodeId(ByteString.From((byte[])identifier), 2) : new NodeId((string)identifier, 2);
        var captured = await OpcUaRegistryOrigin.CaptureAsync(
            new("", s_serverUris[2], new ExpandedNodeId(node, null, 2u)), adapter);
        proxy.ServerArray = [s_serverUris[0], s_serverUris[2], s_serverUris[1]];
        proxy.NamespaceArray = [s_externalNamespaceUris[0], s_externalNamespaceUris[2], s_externalNamespaceUris[1]];
        var reorderedNode = opaque ? new NodeId(ByteString.From((byte[])identifier), 1) :
            new NodeId((string)identifier, 1);
        var recaptured = await OpcUaRegistryOrigin.CaptureAsync(
            new("", s_serverUris[2], new ExpandedNodeId(reorderedNode, null, 1u)), adapter);

        await Assert.That(captured.Equals(expected)).IsTrue();
        await Assert.That(captured.Equals(recaptured)).IsTrue();
        await Assert.That(captured.GetHashCode()).IsEqualTo(recaptured.GetHashCode());
        await Assert.That(captured.RegistryRoot!.NamespaceUri).IsEqualTo(s_externalNamespaceUris[2]);
        await Assert.That(captured.RegistryRoot.MapToLocalNodeId(s_serverUris[2],
            new NamespaceTable(proxy.NamespaceArray))).IsEqualTo(reorderedNode);
    }

    [Test]
    public async Task RegistryOriginCaptureRejectsServerUriThatContradictsSourceTableIdentity()
    {
        var (adapter, _) = CreateAdapter();

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryOrigin.CaptureAsync(
                new("", s_serverUris[1], new ExpandedNodeId(new NodeId("Registry", 2), null, 2u)), adapter));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("server")]
    [Arguments("namespace")]
    public async Task RegistryOriginCaptureRejectsMissingSourceTableContext(string state)
    {
        var (adapter, proxy) = CreateAdapter();
        if (state == "server")
        {
            proxy.ServerArray = [];
        }
        else
        {
            proxy.NamespaceArray = [];
        }

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryOrigin.CaptureAsync(
                new("", s_serverUris[2], new ExpandedNodeId(new NodeId("Registry", 2), null, 2u)), adapter));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task RegistryOriginCaptureStableFormNeedsNoNativeTableOrManufacturedRoot()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.ServiceFailure = new InvalidOperationException("Stable origin must not read native tables.");
        var captured = await OpcUaRegistryOrigin.CaptureAsync(new("urn:Origin:Exact%2f", null, ExpandedNodeId.Null),
            adapter);

        await Assert.That(captured.Equals(OpcUaRegistryOrigin.Stable("urn:Origin:Exact%2f"))).IsTrue();
        await Assert.That(captured.RegistryRoot).IsNull();
        await Assert.That(proxy.ReadCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryOriginCapturePreCancellationAvoidsSourceTableReads(bool stable)
    {
        var (adapter, proxy) = CreateAdapter();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var value = stable ? new OpcUaRegistryOriginValue("urn:origin", "", ExpandedNodeId.Null) :
            new("", s_serverUris[2], new ExpandedNodeId(new NodeId("Registry", 2), null, 2u));

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await OpcUaRegistryOrigin.CaptureAsync(value, adapter, cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(proxy.ReadCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryOriginDecodingRetainsScalarFieldsAndExpandedNodeContext(bool stableOrigin)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var root = stableOrigin ? ExpandedNodeId.Null :
            new ExpandedNodeId(new NodeId("Registry", 2), "urn:Exact:Namespace%2fTwo", 2u);
        proxy.Extension = EncodeOrigin(stableOrigin ? "urn:Origin:Exact%2f" : "",
            stableOrigin ? "" : "urn:Remote:Server%2fTwo", root);

        var origin = await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
            new NodeId(338u), CancellationToken.None);

        await Assert.That(origin.OriginUri).IsEqualTo(stableOrigin ? "urn:Origin:Exact%2f" : "");
        await Assert.That(origin.ServerUri).IsEqualTo(stableOrigin ? "" : "urn:Remote:Server%2fTwo");
        await Assert.That(origin.RegistryNodeId).IsEqualTo(root);
    }

    [Test]
    [Arguments("numeric")]
    [Arguments("string")]
    [Arguments("guid")]
    [Arguments("opaque")]
    public async Task RegistryOriginDecodingPreservesRootIdentifierKindAndSourceIndexes(string kind)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var node = kind switch
        {
            "numeric" => new NodeId(42u, 2),
            "string" => new NodeId("CaseSensitive%2f", 2),
            "guid" => new NodeId(Guid.Parse("9b81dd7d-333a-4746-ad52-403a07e353df"), 2),
            _ => new NodeId(ByteString.From(new byte[] { 0, 128, 255 }), 2)
        };
        var root = new ExpandedNodeId(node, null, 2u);
        proxy.Extension = EncodeOrigin("", "urn:Remote:Server%2fTwo", root);

        var origin = await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
            new NodeId(338u), CancellationToken.None);

        await Assert.That(origin.RegistryNodeId).IsEqualTo(root);
        await Assert.That(origin.RegistryNodeId.IdType).IsEqualTo(node.IdType);
        await Assert.That(origin.RegistryNodeId.NamespaceIndex).IsEqualTo((ushort)2);
        await Assert.That(origin.RegistryNodeId.ServerIndex).IsEqualTo(2u);
    }

    [Test]
    [Arguments("numeric")]
    [Arguments("string")]
    [Arguments("guid")]
    [Arguments("opaque")]
    [Arguments("uri")]
    [Arguments("null")]
    [Arguments("stable")]
    public async Task RegistryOriginDecodedBodyPreservesScalarFieldsAndSourceNodeContext(string kind)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var root = kind switch
        {
            "numeric" => new ExpandedNodeId(new NodeId(42u, 2), null, 2u),
            "string" => new ExpandedNodeId(new NodeId("CaseSensitive%2f", 2), null, 2u),
            "guid" => new ExpandedNodeId(new NodeId(Guid.Parse("9b81dd7d-333a-4746-ad52-403a07e353df"), 2),
                null, 2u),
            "opaque" => new ExpandedNodeId(new NodeId(ByteString.From(new byte[] { 0, 128, 255 }), 2),
                null, 2u),
            "uri" => new ExpandedNodeId(new NodeId("Registry", 2), s_externalNamespaceUris[2], 2u),
            _ => ExpandedNodeId.Null
        };
        var originUri = kind == "null" ? null : kind == "stable" ? "urn:Origin:Exact%2f" : "";
        var serverUri = kind == "null" ? null : kind == "stable" ? "" : s_serverUris[2];
        proxy.Extension = new ExtensionObject(new OriginStructure(originUri, serverUri, root), true);

        var origin = await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
            new NodeId(338u), CancellationToken.None);

        await Assert.That(origin.OriginUri).IsEqualTo(originUri);
        await Assert.That(origin.ServerUri).IsEqualTo(serverUri);
        await Assert.That(origin.RegistryNodeId).IsEqualTo(root);
    }

    [Test]
    public async Task RegistryOriginDecodedBodyRejectsContradictoryDataTypeBeforeEncoding()
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var encoded = false;
        proxy.Extension = new ExtensionObject(new OriginStructure("urn:origin", "", ExpandedNodeId.Null,
            () => encoded = true, typeId: new ExpandedNodeId(339u)), true);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(encoded).IsFalse();
    }

    [Test]
    [Arguments("truncated")]
    [Arguments("extra")]
    public async Task RegistryOriginDecodedBodyRejectsMalformedScalarStructure(string state)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.Extension = new ExtensionObject(new OriginStructure("urn:origin", "", ExpandedNodeId.Null,
            malformed: state), true);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task RegistryOriginDecodedBodyRetainsNativeEncodingFailure()
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var failure = new ServiceResultException(StatusCodes.BadEncodingError, "Origin encoding failed.");
        proxy.Extension = new ExtensionObject(new OriginStructure("urn:origin", "", ExpandedNodeId.Null,
            () => throw failure), true);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(ReferenceEquals(error.InnerException, failure)).IsTrue();
        await Assert.That(error.Diagnostic).IsEqualTo(failure.StatusCode.ToString());
    }

    [Test]
    public async Task RegistryOriginDecodedBodyPreservesCancellationDuringEncoding()
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        proxy.Extension = new ExtensionObject(new OriginStructure("urn:origin", "", ExpandedNodeId.Null,
            cancellation.Cancel), true);

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(proxy.ReadCount).IsEqualTo(3);
    }

    [Test]
    [Arguments("truncated")]
    [Arguments("extra")]
    [Arguments("scalar")]
    public async Task RegistryOriginDecodingRejectsMalformedScalarStructure(string state)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var bytes = EncodeOriginBytes("urn:origin", "", ExpandedNodeId.Null);
        proxy.Extension = new ExtensionObject(new ExpandedNodeId(43u),
            ByteString.From(state == "truncated" ? bytes[..^1] : [.. bytes, 0]));
        if (state == "scalar")
        {
            proxy.ReadValue = new Variant("not an ExtensionObject");
        }

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(65535, true, false)]
    [Arguments(65536, true, false)]
    [Arguments(65537, false, false)]
    [Arguments(65535, true, true)]
    [Arguments(65536, true, true)]
    [Arguments(65537, false, true)]
    public async Task RegistryOriginDecodingEnforcesExactStructureByteBudget(
        int length, bool succeeds, bool decodedBody)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var overhead = EncodeOriginBytes("", "", ExpandedNodeId.Null).Length;
        var originUri = new string('a', length - overhead);
        var bytes = EncodeOriginBytes(originUri, "", ExpandedNodeId.Null);
        await Assert.That(bytes.Length).IsEqualTo(length);
        proxy.Extension = decodedBody
            ? new ExtensionObject(new OriginStructure(originUri, "", ExpandedNodeId.Null), true)
            : new ExtensionObject(new ExpandedNodeId(43u), ByteString.From(bytes));

        if (succeeds)
        {
            var origin = await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), CancellationToken.None);
            await Assert.That(origin.OriginUri!.Length).IsEqualTo(length - overhead);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                    new NodeId(338u), CancellationToken.None));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
    }

    [Test]
    public async Task RegistryOriginDecodingRetainsNativeReadStatusAndDiagnostics()
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.ReadStatus = StatusCodes.BadUserAccessDenied;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(ReferenceEquals(error.Data["OpcUa.ResponseHeader"], proxy.Header)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryOriginDecodingRejectsAnUnrelatedDeclaredDataType(bool wrongShape)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.Extension = EncodeOrigin("urn:origin", "", ExpandedNodeId.Null);
        proxy.DeclaredDataType = wrongShape ? new Variant("RegistryOriginDataType") :
            new Variant(new NodeId("Unrelated", 2));
        var before = proxy.ReadCount;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.ReadCount).IsEqualTo(before + 1);
    }

    [Test]
    [Arguments("before")]
    [Arguments("datatype")]
    [Arguments("value")]
    public async Task RegistryOriginDecodingPreservesCancellationWithoutFurtherReads(string stage)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.Extension = EncodeOrigin("urn:origin", "", ExpandedNodeId.Null);
        using var cancellation = new CancellationTokenSource();
        var before = proxy.ReadCount;
        var expected = stage == "before" ? 0 : stage == "datatype" ? 1 : 2;
        proxy.AfterRead = () =>
        {
            if (proxy.ReadCount == before + expected)
            {
                cancellation.Cancel();
            }
        };
        if (stage == "before")
        {
            cancellation.Cancel();
        }

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), cancellation.Token));

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(proxy.ReadCount).IsEqualTo(before + expected);
    }

    [Test]
    public async Task RegistryOriginDecodingPreservesNullScalarFields()
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.Extension = EncodeOrigin(null, null, ExpandedNodeId.Null);

        var origin = await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
            new NodeId(338u), CancellationToken.None);

        await Assert.That(origin.OriginUri).IsNull();
        await Assert.That(origin.ServerUri).IsNull();
        await Assert.That(origin.RegistryNodeId.IsNull).IsTrue();
    }

    [Test]
    [Arguments("absent")]
    [Arguments("competing")]
    [Arguments("object")]
    public async Task RegistryOriginDecodingRequiresOneEncodingDataType(string state)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.Extension = EncodeOrigin("urn:origin", "", ExpandedNodeId.Null);
        var reference = new ReferenceDescription
        {
            NodeId = new ExpandedNodeId(338u),
            NodeClass = state == "object" ? NodeClass.Object : NodeClass.DataType
        };
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = state == "absent" ? [] : state == "competing" ? [reference, reference] : [reference]
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId(338u), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task RegistryOriginDecodingRejectsAnUnrelatedDataTypeWithTheSameBrowseName()
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.DataTypeBrowseName = "RegistryOriginDataType";
        proxy.DeclaredDataType = new Variant(new NodeId("DifferentDataType", 2));
        proxy.Extension = EncodeOrigin("urn:origin", "", ExpandedNodeId.Null);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadRegistryOriginAsync(new NodeId("OriginRegistry", 2),
                new NodeId("DifferentDataType", 2), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    private static ExtensionObject EncodeOrigin(string? originUri, string? serverUri, ExpandedNodeId root) =>
        new(new ExpandedNodeId(43u), ByteString.From(EncodeOriginBytes(originUri, serverUri, root)));

    private static byte[] EncodeOriginBytes(string? originUri, string? serverUri, ExpandedNodeId root)
    {
        var context = ServiceMessageContext.CreateEmpty(DefaultTelemetry.Create(static _ => { }));
        using var encoder = new BinaryEncoder(context);
        encoder.WriteString("OriginUri", originUri);
        encoder.WriteString("ServerUri", serverUri);
        encoder.WriteExpandedNodeId("RegistryNodeId", root);
        return encoder.CloseAndReturnBuffer() ?? throw new InvalidOperationException("No encoded origin bytes.");
    }

    private sealed class OriginStructure(
        string? originUri, string? serverUri, ExpandedNodeId root, Action? beforeEncode = null,
        ExpandedNodeId? typeId = null, string? malformed = null) : IEncodeable
    {
        public ExpandedNodeId TypeId => typeId ?? new(338u);
        public ExpandedNodeId BinaryEncodingId => new(43u);
        public ExpandedNodeId XmlEncodingId => new(44u);

        public void Encode(IEncoder encoder)
        {
            beforeEncode?.Invoke();
            encoder.WriteString("OriginUri", originUri);
            encoder.WriteString("ServerUri", serverUri);
            if (malformed != "truncated")
            {
                encoder.WriteExpandedNodeId("RegistryNodeId", root);
            }
            if (malformed == "extra")
            {
                encoder.WriteByte("Extra", 1);
            }
        }

        public void Decode(IDecoder decoder) => throw new NotSupportedException();
        public bool IsEqual(IEncodeable? encodeable) => ReferenceEquals(this, encodeable);
        public object Clone() => MemberwiseClone();
    }

    [Test]
    public async Task ReadJsonValueDecodesExtensionObjectAndResolvesItsDataType()
    {
        var value = new BuildInfo
        {
            ProductUri = "urn:example:product",
            ManufacturerName = "Example",
            ProductName = "Registry",
            SoftwareVersion = "1.2.3",
            BuildNumber = "42"
        };
        var (adapter, proxy) = CreateAdapter();
        proxy.Extension = new ExtensionObject(value, true);
        proxy.DataTypeBrowseName = "ProductInformation";
        proxy.NamespaceArray = s_namespaceUris;
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var result = await adapter.ReadJsonValueAsync(new NodeId("metadata", 1), CancellationToken.None);

        await Assert.That(result.BuiltInType).IsEqualTo(BuiltInType.ExtensionObject);
        await Assert.That(result.DataTypeName).IsEqualTo("ProductInformation");
        await Assert.That(result.Value.GetProperty("ProductName").GetString()).IsEqualTo("Registry");
        await Assert.That(result.Value.GetProperty("BuildNumber").GetString()).IsEqualTo("42");
    }

    [Test]
    public async Task ReadServerArrayReturnsTheExactSessionServerUris()
    {
        var (adapter, _) = CreateAdapter();

        var serverArray = await adapter.ReadServerArrayAsync(CancellationToken.None);

        await Assert.That(serverArray).IsEquivalentTo(s_serverUris, StringComparer.Ordinal);
        await Assert.That(serverArray[0]).IsEqualTo("urn:example:local-server");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadStringRejectsNonGoodStatusAndRetainsTheOriginalStatus(bool uncertain)
    {
        var (adapter, proxy) = CreateAdapter();
        var statusCode = uncertain ? StatusCodes.Uncertain : StatusCodes.Bad;
        proxy.ReadValue = new Variant("plausible value");
        proxy.ReadStatus = statusCode;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadStringAsync(new NodeId("Metadata", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(error.InnerException).IsTypeOf<ServiceResultException>();
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode).IsEqualTo(statusCode);
    }

    [Test]
    [Arguments("read")]
    [Arguments("browse")]
    [Arguments("browse-next")]
    [Arguments("write")]
    [Arguments("call")]
    public async Task GoodServiceDoesNotOverrideFailedOperationAndRetainsDiagnostics(string operation)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.ReadStatus = StatusCodes.BadUserAccessDenied;
        proxy.BrowseStatus = StatusCodes.BadUserAccessDenied;
        proxy.WriteStatus = StatusCodes.BadUserAccessDenied;
        proxy.CallStatus = StatusCodes.BadUserAccessDenied;

        var error = await Assert.ThrowsAsync<FederationException>(() => InvokeOperation(adapter, operation));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(error.Data["OpcUa.ResponseHeader"]).IsSameReferenceAs(proxy.Header);
        var diagnostics = (ArrayOf<DiagnosticInfo>)error.Data["OpcUa.DiagnosticInfos"]!;
        await Assert.That(diagnostics.Count).IsEqualTo(1);
        await Assert.That(diagnostics[0]).IsSameReferenceAs(proxy.Diagnostics[0]);
    }

    [Test]
    [Arguments("browse")]
    [Arguments("browse-next")]
    [Arguments("write")]
    [Arguments("call")]
    public async Task NonReadOperationsRejectUncertainStatus(string operation)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseStatus = StatusCodes.Uncertain;
        proxy.WriteStatus = StatusCodes.Uncertain;
        proxy.CallStatus = StatusCodes.Uncertain;

        var error = await Assert.ThrowsAsync<FederationException>(() => InvokeOperation(adapter, operation));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.Uncertain);
    }

    [Test]
    public async Task ReadFailureMapsNativeStatusAndRetainsDiagnosticContext()
    {
        (StatusCode Status, FederationErrorCode Outcome)[] cases =
        [
            (StatusCodes.BadNotSupported, FederationErrorCode.UnsupportedOperation),
            (StatusCodes.BadMethodInvalid, FederationErrorCode.UnsupportedOperation),
            (StatusCodes.BadNodeIdUnknown, FederationErrorCode.NotFound),
            (StatusCodes.BadNotFound, FederationErrorCode.NotFound),
            (StatusCodes.BadUserAccessDenied, FederationErrorCode.PolicyDenied),
            (StatusCodes.BadSecurityChecksFailed, FederationErrorCode.PolicyDenied),
            (StatusCodes.BadSecurityModeInsufficient, FederationErrorCode.PolicyDenied),
            (StatusCodes.BadInvalidArgument, FederationErrorCode.InvalidPackage),
            (StatusCodes.BadContinuationPointInvalid, FederationErrorCode.InconsistentSnapshot),
            (StatusCodes.BadNoContinuationPoints, FederationErrorCode.LimitExceeded),
            (StatusCodes.BadTooManyOperations, FederationErrorCode.LimitExceeded),
            (StatusCodes.BadEncodingLimitsExceeded, FederationErrorCode.LimitExceeded),
            (StatusCodes.BadCommunicationError, FederationErrorCode.Unavailable),
            (StatusCodes.BadTimeout, FederationErrorCode.Unavailable),
            (StatusCodes.BadSessionClosed, FederationErrorCode.Unavailable),
            (StatusCodes.BadSessionIdInvalid, FederationErrorCode.Unavailable),
            (StatusCodes.BadResourceUnavailable, FederationErrorCode.Unavailable),
            (StatusCodes.BadNotReadable, FederationErrorCode.Unavailable),
            (StatusCodes.BadInvalidState, FederationErrorCode.Unavailable)
        ];
        foreach (var (status, outcome) in cases)
        {
            var (adapter, proxy) = CreateAdapter();
            proxy.ReadStatus = status;

            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.ReadStringAsync(new NodeId("Metadata", 1), CancellationToken.None));

            await Assert.That(error!.Code).IsEqualTo(outcome);
            await Assert.That(((ServiceResultException)error.InnerException!).StatusCode).IsEqualTo(status);
            await Assert.That(error.Data["OpcUa.ResponseHeader"]).IsSameReferenceAs(proxy.Header);
            var diagnostics = (ArrayOf<DiagnosticInfo>)error.Data["OpcUa.DiagnosticInfos"]!;
            await Assert.That(diagnostics[0]).IsSameReferenceAs(proxy.Diagnostics[0]);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NonGoodServiceCannotBeOverriddenByGoodOperation(bool uncertain)
    {
        var (adapter, proxy) = CreateAdapter();
        var status = uncertain ? StatusCodes.Uncertain : StatusCodes.BadTimeout;
        proxy.Header.ServiceResult = status;
        proxy.ReadValue = new Variant("plausible value");

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadStringAsync(new NodeId("Metadata", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode).IsEqualTo(status);
        await Assert.That(error.Data["OpcUa.ResponseHeader"]).IsSameReferenceAs(proxy.Header);
        var results = (ArrayOf<DataValue>)error.Data["OpcUa.Results"]!;
        await Assert.That(results[0].StatusCode).IsEqualTo(StatusCodes.Good);
    }

    [Test]
    public async Task GoodStatusWithInformationBitsRetainsTheValue()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.ReadStatus = StatusCodes.GoodClamped;
        proxy.ReadValue = new Variant("accepted value");

        var result = await adapter.ReadStringAsync(new NodeId("Metadata", 1), CancellationToken.None);

        await Assert.That(result).IsEqualTo("accepted value");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MethodFailureRetainsArgumentStatusAndDiagnostics(bool goodMethod)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.CallStatus = goodMethod ? StatusCodes.Good : StatusCodes.BadInvalidArgument;
        proxy.ArgumentResults = [StatusCodes.Good, StatusCodes.BadInvalidArgument];

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.OpenAsync(new NodeId("Document", 1), 1, CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.Data["OpcUa.MethodStatusCode"]).IsEqualTo(proxy.CallStatus);
        var arguments = (ArrayOf<StatusCode>)error.Data["OpcUa.InputArgumentResults"]!;
        await Assert.That(arguments.Count).IsEqualTo(2);
        await Assert.That(arguments[0]).IsEqualTo(StatusCodes.Good);
        await Assert.That(arguments[1]).IsEqualTo(StatusCodes.BadInvalidArgument);
        var diagnostics = (ArrayOf<DiagnosticInfo>)error.Data["OpcUa.InputArgumentDiagnosticInfos"]!;
        await Assert.That(diagnostics[0]).IsSameReferenceAs(proxy.Diagnostics[0]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedBrowseRetainsReturnedContinuationReleaseFailure(bool nextPage)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseStatus = StatusCodes.BadUserAccessDenied;
        proxy.BrowseContinuation = [7, 8, 9];
        proxy.ReleaseStatus = StatusCodes.Uncertain;

        var error = await Assert.ThrowsAsync<FederationException>(() =>
            InvokeOperation(adapter, nextPage ? "browse-next" : "browse"));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(1);
        await Assert.That(proxy.ReleasedContinuations[0])
            .IsEquivalentTo(new byte[] { 7, 8, 9 }, EqualityComparer<byte>.Default);
        var releaseFailure = (FederationException)error.Data["OpcUa.ContinuationReleaseFailure"]!;
        await Assert.That(releaseFailure.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(((ServiceResultException)releaseFailure.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.Uncertain);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ChangedSessionDoesNotReceiveCleanupForAnInvalidBrowseResponse(bool next, bool denied)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseStatus = denied ? StatusCodes.BadUserAccessDenied : StatusCodes.Good;
        proxy.BrowseContinuation = [9];
        proxy.AfterBrowse = proxy.AfterBrowseNext = () => proxy.SessionId = new NodeId("replacement", 1);
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (next) { await adapter.BrowseNextAsync([1], false, default); }
            else { await adapter.BrowseAsync(new NodeId("collection", 1), default); }
        });
        await Assert.That(error!.Code).IsEqualTo(denied ? FederationErrorCode.PolicyDenied : FederationErrorCode.InconsistentSnapshot);
        await Assert.That(error.Data.Contains("OpcUa.ContinuationReleaseFailure")).IsTrue();
        await Assert.That(proxy.ReleasedContinuations).IsEmpty();
    }

    [Test]
    [Arguments("present")]
    [Arguments("absent")]
    [Arguments("ambiguous")]
    [Arguments("output")]
    [Arguments("denied")]
    [Arguments("insecure")]
    public async Task NamespaceRefreshCallsOnlyTheLocalStandardMethodWithoutArguments(string scenario)
    {
        var (adapter, proxy) = CreateAdapter();
        var file = new NodeId("xml", 1);
        ReferenceDescription Method(ushort ns, string id) => new()
        {
            NodeId = new ExpandedNodeId(new NodeId(id, 1)),
            NodeClass = NodeClass.Method,
            BrowseName = new QualifiedName("ExportNamespace", ns),
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            IsForward = true
        };
        var references = new List<ReferenceDescription> { Method(1, "vendor") };
        if (scenario != "absent") { references.Add(Method(0, "standard")); }
        if (scenario == "ambiguous") { references.Add(Method(0, "another")); }
        proxy.BrowseResultFactory = _ => new BrowseResult { References = new ArrayOf<ReferenceDescription>(references.ToArray()) };
        if (scenario == "denied") { proxy.CallStatus = StatusCodes.BadUserAccessDenied; }
        if (scenario == "insecure") { proxy.Endpoint = new() { SecurityMode = MessageSecurityMode.Sign }; }
        proxy.MethodOutputs = _ => scenario == "output" ? [new Variant("not a document")] : [];
        if (scenario is "absent" or "present")
        {
            await Assert.That(await adapter.TryExportNamespaceAsync(file, default)).IsEqualTo(scenario == "present");
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await adapter.TryExportNamespaceAsync(file, default));
            await Assert.That(failure!.Code).IsEqualTo(scenario switch
            {
                "ambiguous" => FederationErrorCode.Ambiguous,
                "output" => FederationErrorCode.InvalidPackage,
                _ => FederationErrorCode.PolicyDenied
            });
        }
        await Assert.That(proxy.BrowseRequests.Single().NodeId).IsEqualTo(file);
        if (scenario is "present" or "output" or "denied")
        {
            var call = proxy.MethodCalls.Single();
            await Assert.That(call.ObjectId).IsEqualTo(file);
            await Assert.That(call.MethodId).IsEqualTo(new NodeId("standard", 1));
            await Assert.That(call.InputArguments.Count).IsZero();
        }
        else { await Assert.That(proxy.MethodCalls).IsEmpty(); }
    }

    [Test]
    public async Task ExplicitContinuationReleaseRejectsNonGoodStatus()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.ReleaseStatus = StatusCodes.BadContinuationPointInvalid;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.BrowseNextAsync([1, 2, 3], true, CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadContinuationPointInvalid);
        await Assert.That(proxy.ReleasedContinuations.Single())
            .IsEquivalentTo(new byte[] { 1, 2, 3 }, EqualityComparer<byte>.Default);
    }

    [Test]
    public async Task InternalBrowseRetainsBothContinuationReleaseFailuresWithoutReplacingOperationFailure()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseContinuation = [1, 2, 3];
        proxy.NextBrowseStatus = StatusCodes.BadUserAccessDenied;
        proxy.NextBrowseContinuation = [7, 8, 9];
        proxy.ReleaseStatus = StatusCodes.Uncertain;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.CallMethodAsync(new NodeId("Target", 1), "Action", [], CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(2);
        await Assert.That(proxy.ReleasedContinuations[0])
            .IsEquivalentTo(new byte[] { 7, 8, 9 }, EqualityComparer<byte>.Default);
        await Assert.That(proxy.ReleasedContinuations[1])
            .IsEquivalentTo(new byte[] { 1, 2, 3 }, EqualityComparer<byte>.Default);
        var cleanup = (AggregateException)error.Data["OpcUa.ContinuationReleaseFailure"]!;
        await Assert.That(cleanup.InnerExceptions.Count).IsEqualTo(2);
        foreach (var inner in cleanup.InnerExceptions)
        {
            var failure = (FederationException)inner;
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Unavailable);
            await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode)
                .IsEqualTo(StatusCodes.Uncertain);
        }
    }

    [Test]
    [Arguments("read", false)]
    [Arguments("browse", false)]
    [Arguments("browse-next", false)]
    [Arguments("write", false)]
    [Arguments("call", false)]
    [Arguments("read", true)]
    [Arguments("browse", true)]
    [Arguments("browse-next", true)]
    [Arguments("write", true)]
    [Arguments("call", true)]
    public async Task SdkServiceFailureMapsOutcomeAndRetainsOriginalException(string operation, bool failAsynchronously)
    {
        var (adapter, proxy) = CreateAdapter();
        var original = new ServiceResultException(StatusCodes.BadSecurityChecksFailed, "native service diagnostic");
        proxy.ServiceFailure = original;
        proxy.FailAsynchronously = failAsynchronously;

        var error = await Assert.ThrowsAsync<FederationException>(() => InvokeOperation(adapter, operation));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(error.InnerException).IsSameReferenceAs(original);
        await Assert.That(error.Message).IsEqualTo("The OPC UA operation did not return a Good status.");
        await Assert.That(error.InnerException!.Message).IsEqualTo("native service diagnostic");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SdkCancellationRemainsCancellationInsteadOfNativeFailure(bool failAsynchronously)
    {
        var (adapter, proxy) = CreateAdapter();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var original = new OperationCanceledException(cancellation.Token);
        proxy.ServiceFailure = original;
        proxy.FailAsynchronously = failAsynchronously;

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await adapter.ReadStringAsync(new NodeId("Metadata", 1), cancellation.Token));

        await Assert.That(error).IsSameReferenceAs(original);
        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(31)]
    public async Task RegistryAdmissionUsesOnlyTheSelectedRootAndPermittedObjectTypeChain(int depth)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var root = new NodeId("SelectedRoot", 1);
        var registryType = new NodeId("RegistryType", 1);
        var requests = new List<BrowseDescription>();
        proxy.BrowseResultFactory = request =>
        {
            requests.Add(request);
            if (request.NodeId == root)
            {
                return new BrowseResult
                {
                    References = [TypeReference(depth == 0 ? registryType : new NodeId("Domain0", 1))]
                };
            }
            for (var index = 0; index < depth; index++)
            {
                if (request.NodeId == new NodeId($"Domain{index}", 1))
                {
                    return new BrowseResult
                    {
                        References = [TypeReference(index + 1 == depth
                            ? registryType
                            : new NodeId($"Domain{index + 1}", 1))]
                    };
                }
            }
            throw new InvalidOperationException("Admission browsed outside the selected root's type hierarchy.");
        };

        var admitted = await adapter.IsRegistryNodeAsync(root, CancellationToken.None);

        await Assert.That(admitted).IsTrue();
        await Assert.That(proxy.ReadRequests[^2].NodeId).IsEqualTo(root);
        await Assert.That(proxy.ReadRequests[^2].AttributeId).IsEqualTo(Attributes.NodeClass);
        await Assert.That(proxy.ReadRequests[^1].NodeId).IsEqualTo(depth == 0 ? registryType : new NodeId("Domain0", 1));
        await Assert.That(proxy.ReadRequests[^1].AttributeId).IsEqualTo(Attributes.IsAbstract);
        await Assert.That(requests.Count).IsEqualTo(depth + 1);
        await Assert.That(requests[0].NodeId).IsEqualTo(root);
        await Assert.That(requests[0].ReferenceTypeId).IsEqualTo(ReferenceTypeIds.HasTypeDefinition);
        await Assert.That(requests[0].BrowseDirection).IsEqualTo(BrowseDirection.Forward);
        foreach (var request in requests.Skip(1))
        {
            await Assert.That(request.ReferenceTypeId).IsEqualTo(ReferenceTypeIds.HasSubtype);
            await Assert.That(request.BrowseDirection).IsEqualTo(BrowseDirection.Inverse);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryAdmissionRejectsCompetingOrNonObjectTypeDefinitions(bool competing)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var valid = TypeReference(new NodeId("RegistryType", 1));
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = competing
                ? [valid, TypeReference(new NodeId("OtherType", 1))]
                : [new ReferenceDescription { NodeId = valid.NodeId, NodeClass = NodeClass.DataType }]
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.IsRegistryNodeAsync(new NodeId("SelectedRoot", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("version-namespace")]
    [Arguments("container-namespace")]
    [Arguments("resource-namespace")]
    [Arguments("ambiguous")]
    [Arguments("wrong-reference")]
    [Arguments("wrong-type")]
    [Arguments("changed-session")]
    public async Task InverseVersionOwnershipRejectsUnverifiedIdentities(string scenario)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.NamespaceArray = ["http://opcfoundation.org/UA/", "urn:domain", "http://opcfoundation.org/UA/xRegistry/"];
        await adapter.ReadNamespaceArrayAsync(default);
        QualifiedName Name(string name, string role) =>
            new(name, scenario == role + "-namespace" ? (ushort)1 : (ushort)2);
        proxy.ReadValue = new Variant(Name("v1", "version"));
        var version = new NodeId("version-node", 1);
        var versions = new NodeId("container-node", 1);
        var binding = new OpcUaResourceTypeBinding(new NodeId("File", 1), new NodeId("Container", 1));
        proxy.RootNodeClass = new Variant((int)NodeClass.ObjectType);
        proxy.BrowseResultFactory = request =>
        {
            if (request.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition)
            {
                return new BrowseResult { References = [new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(scenario == "wrong-type" ? new NodeId("Other", 1) : binding.ResourceType),
                    ReferenceTypeId = ReferenceTypeIds.HasTypeDefinition,
                    IsForward = true,
                    NodeClass = NodeClass.ObjectType
                }] };
            }
            var first = request.NodeId == version;
            var parent = new ReferenceDescription
            {
                NodeId = new ExpandedNodeId(first ? versions : new NodeId("resource-node", 1)),
                NodeClass = NodeClass.Object,
                ReferenceTypeId = first && scenario != "wrong-reference" ? ReferenceTypeIds.Organizes : ReferenceTypeIds.HasComponent,
                BrowseName = first ? Name("Versions", "container") : Name("item", "resource"),
                TypeDefinition = new ExpandedNodeId(first ? binding.ResourceVersionsType : binding.ResourceType)
            };
            return new BrowseResult { References = scenario == "ambiguous" ? [parent, parent] : [parent] };
        };
        if (scenario == "changed-session") { proxy.AfterBrowse = () => proxy.SessionId = new NodeId("new", 1); }
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.ReadVersionIdentityAsync(version, binding));
        await Assert.That(error!.Code).IsEqualTo(scenario == "changed-session"
            ? FederationErrorCode.Unavailable : FederationErrorCode.InvalidPackage);
        if (scenario == "version-namespace") { await Assert.That(proxy.BrowseRequests).IsEmpty(); }
        if (scenario == "changed-session") { await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(1); }
    }

    [Test]
    [Arguments("allowed", true)]
    [Arguments("disabled", false)]
    [Arguments("user-disabled", false)]
    [Arguments("missing", false)]
    [Arguments("duplicate", false)]
    [Arguments("foreign", false)]
    [Arguments("read-only", false)]
    [Arguments("changed-session", false)]
    public async Task MethodDiscoveryRequiresOneExecutableMethodAndCallerPermission(string scenario, bool supported)
    {
        var (adapter, proxy) = CreateAdapter();
        var owner = new NodeId("Registry", 1);
        var method = new ReferenceDescription
        {
            NodeClass = NodeClass.Method, IsForward = true, ReferenceTypeId = ReferenceTypeIds.HasComponent,
            BrowseName = new QualifiedName("CreateGroup", 1),
            NodeId = new ExpandedNodeId(new NodeId("create", 1), null, scenario == "foreign" ? 1u : 0u)
        };
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = scenario switch { "missing" => [], "duplicate" => [method, method], _ => [method] }
        };
        proxy.AccessValue = read => new Variant(read.AttributeId switch
        {
            Attributes.Executable => scenario != "disabled",
            Attributes.UserExecutable => scenario != "user-disabled",
            _ => throw new InvalidOperationException("Unexpected discovery attribute.")
        });
        var caps = RegistryJson.Parse(scenario == "read-only"
            ? """{"available":{"entities":{"mutable":false}}}""" : """{"available":{"ENTITIES":{"mutable":true}}}""");
        var session = proxy.SessionId;
        if (scenario == "changed-session")
        {
            proxy.AfterBrowse = () => proxy.SessionId = new NodeId("replacement", 1);
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await adapter.CanWriteAsync(owner, OpcUaWriteOperation.CreateGroup, caps.RootElement, session, default));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        }
        else
        {
            await Assert.That(await adapter.CanWriteAsync(owner, OpcUaWriteOperation.CreateGroup, caps.RootElement,
                session, default)).IsEqualTo(supported);
        }
        if (scenario == "read-only") { await Assert.That(proxy.NativeOperationCount).IsZero(); }
        await Assert.That(proxy.MethodCalls).IsEmpty();
        await Assert.That(proxy.WriteCount).IsZero();
    }

    [Test]
    [Arguments("allowed", true)]
    [Arguments("Writable", false)]
    [Arguments("UserWritable", false)]
    [Arguments("Open", false)]
    [Arguments("Close", false)]
    [Arguments("Write", false)]
    [Arguments("SetPosition", false)]
    [Arguments("missing-write", false)]
    public async Task FileDiscoveryChecksBothPropertiesAndEveryReplacementMethod(string disabled, bool supported)
    {
        var (adapter, proxy) = CreateAdapter();
        var names = new[] { "Writable", "UserWritable", "Open", "Write", "SetPosition", "Close" };
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = new ArrayOf<ReferenceDescription>(names.Where(n => disabled != "missing-write" || n != "Write")
                .Select(n => new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(new NodeId(n, 1)), BrowseName = new QualifiedName(n), IsForward = true,
                    NodeClass = n.EndsWith("Writable", StringComparison.Ordinal) ? NodeClass.Variable : NodeClass.Method,
                    ReferenceTypeId = n.EndsWith("Writable", StringComparison.Ordinal)
                        ? ReferenceTypeIds.HasProperty : ReferenceTypeIds.HasComponent
                }).ToArray())
        };
        proxy.AccessValue = read => new Variant(read.NodeId.IdentifierAsString != disabled);
        await Assert.That(await adapter.CanWriteAsync(new NodeId("file", 1), OpcUaWriteOperation.Document,
            RegistryJson.Parse("{}").RootElement, proxy.SessionId, default)).IsEqualTo(supported);
        await Assert.That(proxy.MethodCalls).IsEmpty();
        await Assert.That(proxy.WriteCount).IsZero();
    }

    [Test]
    [Arguments(true, true, true)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    public async Task PropertyDiscoveryRequiresBothWriteBitsAndTheCorrectCapability(bool general, bool user, bool supported)
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.AccessValue = read => new Variant((read.AttributeId == Attributes.AccessLevel ? general : user)
            ? AccessLevels.CurrentReadOrWrite : AccessLevels.CurrentRead);
        var target = new NodeId("source", 1);
        var caps = RegistryJson.Parse("""{"available":{"model":{"mutable":false},"modelsource":{"mutable":true}}}""");
        await Assert.That(await adapter.CanWriteAsync(target, OpcUaWriteOperation.ModelSourceProperty, caps.RootElement,
            proxy.SessionId, default)).IsEqualTo(supported);
        await Assert.That(await adapter.CanWriteAsync(target, OpcUaWriteOperation.Property, caps.RootElement,
            proxy.SessionId, default)).IsFalse();
        await Assert.That(proxy.WriteCount).IsZero();
        await Assert.That(proxy.MethodCalls).IsEmpty();
    }

    [Test]
    public async Task RegistryTypeDiscoveryNeverContinuesOnAReplacementSession()
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.BrowseContinuation = [1];
        proxy.AfterBrowse = () => proxy.SessionId = new NodeId("Replacement", 1);
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.IsRegistryNodeAsync(new NodeId("selected", 1), CancellationToken.None));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(proxy.NextBrowseCount).IsZero();
        await Assert.That(proxy.ReleasedContinuations).IsEmpty();
    }

    [Test]
    public async Task RegistryBrowseCapacityFailurePreservesTheNativeStatus()
    {
        var (adapter, proxy) = CreateAdapter();
        proxy.BrowseStatus = StatusCodes.BadNoContinuationPoints;
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.IsRegistryNodeAsync(new NodeId("selected", 1), CancellationToken.None));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadNoContinuationPoints);
        await Assert.That(proxy.NextBrowseCount).IsZero();
    }

    [Test]
    public async Task ConcreteDeclarationsRequireObjectTypeAndBooleanFalse()
    {
        var (adapter, proxy) = CreateAdapter();
        var type = new NodeId("DomainResourceType", 1);
        proxy.RootNodeClass = new Variant((int)NodeClass.VariableType);
        await Assert.That(await adapter.IsConcreteObjectTypeAsync(type, CancellationToken.None)).IsFalse();
        proxy.RootNodeClass = new Variant((int)NodeClass.ObjectType);
        proxy.TypeIsAbstract = new Variant(0);
        await Assert.That(await adapter.IsConcreteObjectTypeAsync(type, CancellationToken.None)).IsFalse();
        proxy.TypeIsAbstract = new Variant(true);
        await Assert.That(await adapter.IsConcreteObjectTypeAsync(type, CancellationToken.None)).IsFalse();
        proxy.TypeIsAbstract = new Variant(false);
        await Assert.That(await adapter.IsConcreteObjectTypeAsync(type, CancellationToken.None)).IsTrue();
        await Assert.That(proxy.ReadRequests[^2].AttributeId).IsEqualTo(Attributes.NodeClass);
        await Assert.That(proxy.ReadRequests[^1].AttributeId).IsEqualTo(Attributes.IsAbstract);
        await Assert.That(proxy.ReadRequests.All(request => request.NodeId == type)).IsTrue();
    }

    [Test]
    [Arguments("variable", FederationErrorCode.InvalidPackage)]
    [Arguments("bad-class", FederationErrorCode.InvalidPackage)]
    [Arguments("abstract", FederationErrorCode.InvalidPackage)]
    [Arguments("bad-abstract", FederationErrorCode.InvalidPackage)]
    [Arguments("missing", FederationErrorCode.NotFound)]
    [Arguments("denied", FederationErrorCode.PolicyDenied)]
    public async Task AdvertisedRootMustBeAPresentObjectOfAConcreteType(string shape, FederationErrorCode expected)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.BrowseResultFactory = _ => new BrowseResult { References = [TypeReference(new NodeId("RegistryType", 1))] };
        switch (shape)
        {
            case "variable": proxy.RootNodeClass = new Variant((int)NodeClass.Variable); break;
            case "bad-class": proxy.RootNodeClass = new Variant("Object"); break;
            case "abstract": proxy.TypeIsAbstract = new Variant(true); break;
            case "bad-abstract": proxy.TypeIsAbstract = new Variant(0); break;
            case "missing": proxy.ReadStatus = StatusCodes.BadNodeIdUnknown; break;
            case "denied": proxy.ReadStatus = StatusCodes.BadUserAccessDenied; break;
        }
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await new OpcUaRegistryReader(adapter).VerifyRegistryRootAsync(new NodeId("selected", 1)));
        await Assert.That(error!.Code).IsEqualTo(expected);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(shape is "abstract" or "bad-abstract" ? 1 : 0);
    }

    [Test]
    [Arguments("absent")]
    [Arguments("unrelated")]
    [Arguments("remote-type")]
    [Arguments("competing-parents")]
    [Arguments("cycle")]
    [Arguments("non-object-parent")]
    [Arguments("unmapped")]
    [Arguments("depth")]
    public async Task RegistryAdmissionRejectsMissingUnrelatedOrMalformedTypeHierarchy(string shape)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var root = new NodeId("SelectedRoot", 1);
        var parentDepth = 0;
        proxy.BrowseResultFactory = request =>
        {
            if (request.NodeId == root)
            {
                return new BrowseResult
                {
                    References = shape switch
                    {
                        "absent" => [],
                        "remote-type" => [new ReferenceDescription
                        {
                            NodeId = new ExpandedNodeId(new NodeId("RegistryType", 1), null, 1),
                            NodeClass = NodeClass.ObjectType
                        }],
                        "unmapped" => [TypeReference(new NodeId("Domain", 9))],
                        _ => [TypeReference(new NodeId("Domain0", 1))]
                    }
                };
            }
            return new BrowseResult
            {
                References = shape switch
                {
                    "unrelated" => [],
                    "competing-parents" =>
                        [TypeReference(new NodeId("RegistryType", 1)), TypeReference(new NodeId("Other", 1))],
                    "cycle" => [TypeReference(new NodeId("Domain0", 1))],
                    "non-object-parent" => [new ReferenceDescription
                    {
                        NodeId = new ExpandedNodeId(new NodeId("RegistryType", 1)),
                        NodeClass = NodeClass.DataType
                    }],
                    "depth" => [TypeReference(new NodeId($"Domain{++parentDepth}", 1))],
                    _ => throw new InvalidOperationException("Unexpected hierarchy Browse.")
                }
            };
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.IsRegistryNodeAsync(root, CancellationToken.None));
        await Assert.That(error!.Code).IsEqualTo(shape switch
        {
            "unmapped" => FederationErrorCode.NotFound,
            "depth" => FederationErrorCode.LimitExceeded,
            _ => FederationErrorCode.InvalidPackage
        });
        if (shape == "depth")
        {
            await Assert.That(parentDepth).IsEqualTo(32);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BrowseRetainsVariableReferenceAndTypeDefinition(bool omitReferenceType)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = [new ReferenceDescription
            {
                NodeId = new ExpandedNodeId(new NodeId("variable", 1)),
                BrowseName = new QualifiedName("SpecVersion", 1),
                NodeClass = NodeClass.Variable,
                ReferenceTypeId = omitReferenceType ? NodeId.Null : ReferenceTypeIds.HasProperty,
                TypeDefinition = new ExpandedNodeId(VariableTypeIds.PropertyType)
            }]
        };

        var page = await adapter.BrowseAsync(new NodeId("Registry", 1), CancellationToken.None);

        await Assert.That(page.References.Count).IsEqualTo(1);
        await Assert.That(page.References[0].ReferenceType)
            .IsEqualTo(omitReferenceType ? (NodeId?)null : ReferenceTypeIds.HasProperty);
        await Assert.That(page.References[0].TypeDefinition).IsEqualTo((NodeId?)VariableTypeIds.PropertyType);
        await Assert.That(proxy.BrowseRequests.Single().ReferenceTypeId)
            .IsEqualTo(ReferenceTypeIds.HierarchicalReferences);
        await Assert.That(proxy.BrowseRequests.Single().ResultMask).IsEqualTo((uint)BrowseResultMask.All);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReferenceTypeDiscoveryTraversesCompleteSubtypeChain(bool propertySubtype)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var custom = new NodeId("Custom", 1);
        var intermediate = new NodeId("Intermediate", 1);
        proxy.BrowseResultFactory = request => new BrowseResult
        {
            References = request.NodeId == custom
                ? [ReferenceTypeReference(intermediate)]
                : request.NodeId == intermediate
                    ? [ReferenceTypeReference(propertySubtype ? ReferenceTypeIds.HasProperty : ReferenceTypeIds.References)]
                    : []
        };

        var result = await adapter.IsReferenceTypeOrSubtypeAsync(
            custom, ReferenceTypeIds.HasProperty, CancellationToken.None);

        await Assert.That(result).IsEqualTo(propertySubtype);
        await Assert.That(proxy.BrowseRequests.Count).IsEqualTo(propertySubtype ? 2 : 3);
        await Assert.That(proxy.BrowseRequests.All(request =>
            request.ReferenceTypeId == ReferenceTypeIds.HasSubtype &&
            request.BrowseDirection == BrowseDirection.Inverse)).IsTrue();
    }

    [Test]
    [Arguments("missing")]
    [Arguments("competing")]
    [Arguments("cycle")]
    [Arguments("wrong-class")]
    [Arguments("depth")]
    public async Task ReferenceTypeDiscoveryRejectsIncompleteOrMalformedHierarchies(string shape)
    {
        var (adapter, proxy) = CreateAdapter();
        await adapter.ReadNamespaceArrayAsync(CancellationToken.None);
        var custom = new NodeId("Custom0", 1);
        var depth = 0;
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            References = shape switch
            {
                "missing" => [],
                "competing" => [ReferenceTypeReference(ReferenceTypeIds.HasProperty),
                    ReferenceTypeReference(ReferenceTypeIds.HasComponent)],
                "cycle" => [ReferenceTypeReference(custom)],
                "wrong-class" => [new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(ReferenceTypeIds.HasProperty),
                    NodeClass = NodeClass.ObjectType
                }],
                _ => [ReferenceTypeReference(new NodeId($"Custom{++depth}", 1))]
            }
        };

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.IsReferenceTypeOrSubtypeAsync(custom, ReferenceTypeIds.HasProperty, CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(shape == "depth"
            ? FederationErrorCode.LimitExceeded : FederationErrorCode.InvalidPackage);
        if (shape == "depth") await Assert.That(depth).IsEqualTo(32);
    }

    private static ReferenceDescription ReferenceTypeReference(NodeId node) => new()
    {
        NodeId = new ExpandedNodeId(node),
        NodeClass = NodeClass.ReferenceType
    };

    private static ReferenceDescription TypeReference(NodeId node) => new()
    {
        NodeId = new ExpandedNodeId(node),
        NodeClass = NodeClass.ObjectType
    };

    private static async Task InvokeOperation(OpcUaSessionAdapter adapter, string operation)
    {
        var node = new NodeId("Metadata", 1);
        switch (operation)
        {
            case "read":
                _ = await adapter.ReadStringAsync(node, CancellationToken.None);
                break;
            case "browse":
                _ = await adapter.BrowseAsync(node, CancellationToken.None);
                break;
            case "browse-next":
                _ = await adapter.BrowseNextAsync([1, 2, 3], false, CancellationToken.None);
                break;
            case "write":
                await adapter.WriteValueAsync(node, new Variant("value"), CancellationToken.None);
                break;
            case "call":
                _ = await adapter.OpenAsync(node, 1, CancellationToken.None);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    [Test]
    public async Task MapExternalNodeIdUsesSourceServerAndNamespaceUrisAndPreservesIdentifier()
    {
        var (adapter, _) = CreateAdapter();
        var expandedNodeId = new ExpandedNodeId(new NodeId(42u, 2), null, 2u);

        var result = await adapter.MapExternalNodeIdAsync(expandedNodeId, CancellationToken.None);

        await Assert.That(result.ServerApplicationUri).IsEqualTo("urn:Remote:Server%2fTwo");
        await Assert.That(result.NamespaceUri).IsEqualTo("urn:Exact:Namespace%2fTwo");
        await Assert.That(result.IdentifierType).IsEqualTo(IdType.Numeric);
        await Assert.That(result.Identifier).IsEqualTo(42u);
        var targetNamespaceUris = new NamespaceTable(
            ["http://opcfoundation.org/UA/", "urn:target:other", "urn:Exact:Namespace%2fTwo"]);
        var targetNodeId = result.MapToLocalNodeId("urn:Remote:Server%2fTwo", targetNamespaceUris);
        await Assert.That(targetNodeId.NamespaceIndex).IsEqualTo((ushort)2);
        await Assert.That(targetNodeId.TryGetValue(out uint targetIdentifier) && targetIdentifier == 42u).IsTrue();
    }

    [Test]
    public async Task MapExternalNodeIdPreservesExpandedNodeIdNamespaceUriExactly()
    {
        var (adapter, _) = CreateAdapter();
        const string namespaceUri = "urn:Exact:Namespace%2fAlreadyPresent";
        var expandedNodeId = new ExpandedNodeId("resource", namespaceUri, 1);

        var result = await adapter.MapExternalNodeIdAsync(expandedNodeId, CancellationToken.None);

        await Assert.That(result.ServerApplicationUri).IsEqualTo("urn:remote:server-one");
        await Assert.That(result.NamespaceUri).IsEqualTo(namespaceUri);
        await Assert.That(result.IdentifierType).IsEqualTo(IdType.String);
        await Assert.That(result.Identifier).IsEqualTo("resource");
    }

    [Test]
    public async Task CapturedExternalIdentitySurvivesSourceAndTargetTableReordering()
    {
        var (adapter, proxy) = CreateAdapter();
        var originalReference = new ExpandedNodeId(new NodeId(42u, 2), null, 2u);
        var first = await adapter.MapExternalNodeIdAsync(originalReference, CancellationToken.None);
        proxy.ServerArray =
            ["urn:example:local-server", "urn:Remote:Server%2fTwo", "urn:remote:server-one"];
        proxy.NamespaceArray =
            ["http://opcfoundation.org/UA/", "urn:Exact:Namespace%2fTwo", "urn:example:namespace-one"];
        var movedReference = new ExpandedNodeId(new NodeId(42u, 1), null, 1u);
        var second = await adapter.MapExternalNodeIdAsync(movedReference, CancellationToken.None);
        var reinterpreted = await adapter.MapExternalNodeIdAsync(originalReference, CancellationToken.None);
        var firstTarget = new NamespaceTable(
            ["http://opcfoundation.org/UA/", "urn:Exact:Namespace%2fTwo", "urn:target:other"]);
        var secondTarget = new NamespaceTable(
            ["http://opcfoundation.org/UA/", "urn:target:other", "urn:Exact:Namespace%2fTwo"]);

        await Assert.That(first.ServerApplicationUri).IsEqualTo("urn:Remote:Server%2fTwo");
        await Assert.That(first.NamespaceUri).IsEqualTo("urn:Exact:Namespace%2fTwo");
        await Assert.That(second.ServerApplicationUri).IsEqualTo(first.ServerApplicationUri);
        await Assert.That(second.NamespaceUri).IsEqualTo(first.NamespaceUri);
        await Assert.That(second.IdentifierType).IsEqualTo(first.IdentifierType);
        await Assert.That(second.Identifier).IsEqualTo(first.Identifier);
        await Assert.That(first.MapToLocalNodeId(first.ServerApplicationUri, firstTarget))
            .IsEqualTo(new NodeId(42u, 1));
        await Assert.That(second.MapToLocalNodeId(second.ServerApplicationUri, secondTarget))
            .IsEqualTo(new NodeId(42u, 2));
        await Assert.That(first.MapToLocalNodeId(first.ServerApplicationUri, secondTarget))
            .IsEqualTo(new NodeId(42u, 2));
        await Assert.That(reinterpreted.ServerApplicationUri).IsEqualTo("urn:remote:server-one");
        await Assert.That(reinterpreted.NamespaceUri).IsEqualTo("urn:example:namespace-one");
        await Assert.That(firstTarget.Count).IsEqualTo(3);
        await Assert.That(secondTarget.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ExternalReferenceServerIndexZeroUsesSourceApplicationWithoutEndpointSubstitution()
    {
        var (adapter, _) = CreateAdapter();
        var identity = await adapter.MapExternalNodeIdAsync(
            new ExpandedNodeId("resource", "urn:Exact:Namespace%2fTwo", 0), CancellationToken.None);

        await Assert.That(identity.ServerApplicationUri).IsEqualTo("urn:example:local-server");
        await Assert.That(identity.NamespaceUri).IsEqualTo("urn:Exact:Namespace%2fTwo");
        await Assert.That(identity.Identifier).IsEqualTo("resource");
        var target = new NamespaceTable(["http://opcfoundation.org/UA/", "urn:Exact:Namespace%2fTwo"]);
        await Assert.That(identity.MapToLocalNodeId("urn:example:local-server", target))
            .IsEqualTo(new NodeId("resource", 1));
    }

    [Test]
    public async Task MapExternalNodeIdPreservesGuidAndOpaqueIdentifiers()
    {
        var (adapter, _) = CreateAdapter();
        var guid = Guid.Parse("47c31b9c-52e6-41f2-b064-ea8c44e086f0");
        byte[] opaque = [0x00, 0x7f, 0x80, 0xff];
        var guidResult = await adapter.MapExternalNodeIdAsync(
            new ExpandedNodeId(guid, 2, null, 2u), CancellationToken.None);
        var opaqueResult = await adapter.MapExternalNodeIdAsync(
            new ExpandedNodeId(ByteString.From(opaque), 2, null, 2u), CancellationToken.None);
        var targetNamespaceUris = new NamespaceTable(
            ["http://opcfoundation.org/UA/", "urn:target:other", "urn:Exact:Namespace%2fTwo"]);

        await Assert.That(guidResult.IdentifierType).IsEqualTo(IdType.Guid);
        await Assert.That(guidResult.Identifier).IsEqualTo(guid);
        await Assert.That(opaqueResult.IdentifierType).IsEqualTo(IdType.Opaque);
        await Assert.That((byte[])opaqueResult.Identifier).IsEquivalentTo(opaque, EqualityComparer<byte>.Default);
        var targetGuid = guidResult.MapToLocalNodeId("urn:Remote:Server%2fTwo", targetNamespaceUris);
        var targetOpaque = opaqueResult.MapToLocalNodeId("urn:Remote:Server%2fTwo", targetNamespaceUris);
        await Assert.That(targetGuid.NamespaceIndex).IsEqualTo((ushort)2);
        await Assert.That(targetGuid.TryGetValue(out Guid mappedGuid) && mappedGuid == guid).IsTrue();
        await Assert.That(targetOpaque.NamespaceIndex).IsEqualTo((ushort)2);
        await Assert.That(targetOpaque.TryGetValue(out ByteString mappedOpaque)).IsTrue();
        await Assert.That(mappedOpaque.ToArray()).IsEquivalentTo(opaque, EqualityComparer<byte>.Default);
    }

    [Test]
    public async Task ExternalOpaqueIdentifierCopiesInputAndReturnedBytes()
    {
        byte[] source = [0x00, 0x7f, 0x80, 0xff];
        var identity = new OpcUaExternalNodeId("urn:remote:server", "urn:namespace", IdType.Opaque, source);
        source[0] = 0xff;
        var firstRead = (byte[])identity.Identifier;
        firstRead[1] = 0xff;
        var namespaceUris = new NamespaceTable(["http://opcfoundation.org/UA/", "urn:namespace"]);
        var target = identity.MapToLocalNodeId("urn:remote:server", namespaceUris);

        await Assert.That((byte[])identity.Identifier)
            .IsEquivalentTo(new byte[] { 0x00, 0x7f, 0x80, 0xff }, EqualityComparer<byte>.Default);
        await Assert.That(target.TryGetValue(out ByteString targetIdentifier)).IsTrue();
        await Assert.That(targetIdentifier.ToArray())
            .IsEquivalentTo(new byte[] { 0x00, 0x7f, 0x80, 0xff }, EqualityComparer<byte>.Default);
    }

    [Test]
    public async Task MapExternalNodeIdRejectsMissingTargetNamespaceInsteadOfUsingNamespaceZero()
    {
        var identity = new OpcUaExternalNodeId("urn:remote:server", "urn:missing:namespace",
            IdType.Numeric, 42u);
        var namespaceUris = new NamespaceTable(["http://opcfoundation.org/UA/"]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            _ = identity.MapToLocalNodeId("urn:remote:server", namespaceUris);
            await Task.CompletedTask;
        });

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    public async Task MapExternalNodeIdRejectsDifferentTargetApplicationUri()
    {
        var identity = new OpcUaExternalNodeId("urn:Remote:Server%2fTwo", "urn:namespace",
            IdType.Numeric, 42u);
        var namespaceUris = new NamespaceTable(["http://opcfoundation.org/UA/", "urn:namespace"]);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            _ = identity.MapToLocalNodeId("urn:remote:server%2fTwo", namespaceUris);
            await Task.CompletedTask;
        });

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    [Test]
    public async Task MapExternalNodeIdRejectsOutOfRangeServerIndex()
    {
        var (adapter, _) = CreateAdapter();
        var expandedNodeId = new ExpandedNodeId(new NodeId(42u, 1), null, 3u);

        await Assert.ThrowsAsync<FederationException>(
            async () => await adapter.MapExternalNodeIdAsync(expandedNodeId, CancellationToken.None));
    }

    [Test]
    public async Task MapExternalNodeIdRejectsOutOfRangeNamespaceIndex()
    {
        var (adapter, _) = CreateAdapter();
        var expandedNodeId = new ExpandedNodeId(new NodeId(42u, 3), null, 1u);

        await Assert.ThrowsAsync<FederationException>(
            async () => await adapter.MapExternalNodeIdAsync(expandedNodeId, CancellationToken.None));
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task InternalBrowsePageBudgetRejectsBeforeRequestingExcessPage(int limit)
    {
        var (adapter, proxy) = CreateAdapter(maxBrowsePages: limit);
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            ContinuationPoint = new ByteString(new byte[] { 1 })
        };
        proxy.NextBrowseContinuation = [1];
        proxy.ContinuedPagesRemaining = limit - 1;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.IsRegistryNodeAsync(new NodeId("root", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(error.Message).IsEqualTo("The OPC UA Browse result exceeds the page budget.");
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(limit - 1);
        await Assert.That(proxy.ReleasedContinuations.Single())
            .IsEquivalentTo(new byte[] { 1 }, EqualityComparer<byte>.Default);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task InternalBrowsePageBudgetPermitsExactLimitCompletion(int limit)
    {
        var (adapter, proxy) = CreateAdapter(maxBrowsePages: limit);
        proxy.BrowseResultFactory = _ => new BrowseResult
        {
            ContinuationPoint = limit == 1 ? default : new ByteString(new byte[] { 1 })
        };
        proxy.NextBrowseContinuation = [1];
        proxy.ContinuedPagesRemaining = limit - 2;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.IsRegistryNodeAsync(new NodeId("root", 1), CancellationToken.None));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(limit - 1);
        await Assert.That(proxy.ReleasedContinuations.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task InternalBrowsePageBudgetMustBePositive(int limit)
    {
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            _ = CreateAdapter(maxBrowsePages: limit);
            await Task.CompletedTask;
        });

        await Assert.That(error!.ParamName).IsEqualTo("maxBrowsePages");
    }

    [Test]
    public async Task InternalBrowsePageBudgetRetainsReleaseFailureOnLimitError()
    {
        var (adapter, proxy) = CreateAdapter(maxBrowsePages: 1);
        proxy.BrowseContinuation = [1];
        proxy.ReleaseStatus = StatusCodes.BadUserAccessDenied;

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await adapter.IsRegistryNodeAsync(new NodeId("root", 1), CancellationToken.None));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var cleanup = error.Data["OpcUa.ContinuationReleaseFailure"] as FederationException;
        await Assert.That(cleanup).IsNotNull();
        await Assert.That(cleanup!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That((cleanup.InnerException as ServiceResultException)!.StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(proxy.NextBrowseCount).IsEqualTo(0);
        await Assert.That(proxy.ReleasedContinuations.Single())
            .IsEquivalentTo(new byte[] { 1 }, EqualityComparer<byte>.Default);
    }

    private static (OpcUaSessionAdapter Adapter, SessionProxy Proxy) CreateAdapter(int maxBrowsePages = 10_000)
    {
        var proxy = new SessionProxy { ServerArray = s_serverUris, NamespaceArray = s_externalNamespaceUris };
        return (new OpcUaSessionAdapter(proxy, new NodeId("RegistryType", 1),
            maxBrowsePages: maxBrowsePages), proxy);
    }

    private sealed class SessionProxy() : TestSessionClient(new NodeId("Session", 0)), IClientBase
    {
        public new EndpointDescription? Endpoint { get; set; } =
            new() { SecurityMode = MessageSecurityMode.SignAndEncrypt };
        public int EndpointReads { get; private set; }
        public int WriteCount { get; private set; }
        public Func<ReadValueId, Variant>? AccessValue { get; set; }
        public int NativeOperationCount { get; private set; }
        public List<CallMethodRequest> MethodCalls { get; } = [];
        public List<BrowseDescription> BrowseRequests { get; } = [];
        public ExtensionObject Extension { get; set; }
        public string DataTypeBrowseName { get; set; } = "BuildInfo";
        public string[] ServerArray { get; set; } = [];
        public string[] NamespaceArray { get; set; } = [];
        public Variant? ReadValue { get; set; }
        public Variant RootNodeClass { get; set; } = new((int)NodeClass.Object);
        public Variant TypeIsAbstract { get; set; } = new(false);
        public Variant? DeclaredDataType { get; set; }
        public int ReadCount { get; private set; }
        public List<ReadValueId> ReadRequests { get; } = [];
        public Action? AfterRead { get; set; }
        public StatusCode ReadStatus { get; set; }
        public StatusCode BrowseStatus { get; set; }
        public StatusCode WriteStatus { get; set; }
        public StatusCode CallStatus { get; set; }
        public StatusCode ReleaseStatus { get; set; }
        public StatusCode? NextBrowseStatus { get; set; }
        public byte[]? NextBrowseContinuation { get; set; }
        public ArrayOf<StatusCode> ArgumentResults { get; set; }
        public ResponseHeader Header { get; } = new();
        public ArrayOf<DiagnosticInfo> Diagnostics { get; } = [new DiagnosticInfo { AdditionalInfo = "native diagnostic" }];
        public byte[] BrowseContinuation { get; set; } = [];
        public List<byte[]> ReleasedContinuations { get; } = [];
        public Exception? ServiceFailure { get; set; }
        public Func<BrowseDescription, BrowseResult>? BrowseResultFactory { get; set; }
        public int? ContinuedPagesRemaining { get; set; }
        public int NextBrowseCount { get; private set; }
        public ArrayOf<ReferenceDescription> NextBrowseReferences { get; set; }
        public Action? AfterBrowse { get; set; }
        public Action? AfterBrowseNext { get; set; }
        public Action? AfterCall { get; set; }
        public byte[] ReadMethodBytes { get; set; } = [1, 2];
        public Func<CallMethodRequest, ArrayOf<Variant>>? MethodOutputs { get; set; }
        public List<CancellationToken> MethodTokens { get; } = [];

        EndpointDescription IClientBase.Endpoint
        {
            get
            {
                EndpointReads++;
                return Endpoint!;
            }
        }

        public override ValueTask<WriteResponse> WriteAsync(RequestHeader? requestHeader,
            ArrayOf<WriteValue> nodesToWrite, CancellationToken ct = default)
        {
            WriteCount++;
            NativeOperationCount++;
            if (ServiceFailure is not null)
            {
                return Fail<WriteResponse>(ServiceFailure);
            }
            return new(new WriteResponse
            {
                ResponseHeader = Header,
                DiagnosticInfos = Diagnostics,
                Results = [WriteStatus]
            });
        }

        public override ValueTask<CallResponse> CallAsync(RequestHeader? requestHeader,
            ArrayOf<CallMethodRequest> methodsToCall, CancellationToken ct = default)
        {
            NativeOperationCount++;
            if (ServiceFailure is not null)
            {
                return Fail<CallResponse>(ServiceFailure);
            }
            var call = methodsToCall[0];
            MethodCalls.Add(call);
            MethodTokens.Add(ct);
            AfterCall?.Invoke();
            return new(new CallResponse
            {
                ResponseHeader = Header,
                DiagnosticInfos = Diagnostics,
                Results = [new CallMethodResult
                {
                    StatusCode = CallStatus,
                    OutputArguments = MethodOutputs?.Invoke(call) ??
                        (call.MethodId.IdentifierAsString switch
                        {
                            "Actual.Read" => [new Variant(new ByteString(ReadMethodBytes))],
                            "Actual.Write" or "Actual.SetPosition" or "Actual.Close" => [],
                            _ => [new Variant(7u)]
                        }),
                    InputArgumentResults = ArgumentResults,
                    InputArgumentDiagnosticInfos = Diagnostics
                }]
            });
        }

        public override ValueTask<ReadResponse> ReadAsync(RequestHeader? requestHeader, double maxAge,
            TimestampsToReturn timestampsToReturn, ArrayOf<ReadValueId> nodesToRead, CancellationToken ct = default)
        {
            NativeOperationCount++;
            if (ServiceFailure is not null)
            {
                return Fail<ReadResponse>(ServiceFailure);
            }
            ReadCount++;
            ReadRequests.Add(nodesToRead[0]);
            var node = nodesToRead[0].NodeId;
            var value = node.TryGetValue(out uint identifier) && node.NamespaceIndex == 0
                ? identifier switch
                {
                    2254u => Variant.From(ServerArray),
                    2255u => Variant.From(NamespaceArray),
                    _ => Variant.From(Extension)
                }
                : Variant.From(Extension);
            var response = new ReadResponse
            {
                ResponseHeader = Header,
                DiagnosticInfos = Diagnostics,
                Results = [new DataValue(nodesToRead[0].AttributeId switch
                {
                    Attributes.DataType => DeclaredDataType ?? new Variant(new NodeId(338u)),
                    Attributes.NodeClass => RootNodeClass,
                    Attributes.IsAbstract => TypeIsAbstract,
                    _ when node.NamespaceIndex != 0 && AccessValue is not null => AccessValue(nodesToRead[0]),
                    _ => ReadValue ?? value
                }, ReadStatus)]
            };
            AfterRead?.Invoke();
            return new(response);
        }

        public override ValueTask<BrowseResponse> BrowseAsync(RequestHeader? requestHeader, ViewDescription? view,
            uint requestedMaxReferencesPerNode, ArrayOf<BrowseDescription> nodesToBrowse, CancellationToken ct = default)
        {
            NativeOperationCount++;
            if (ServiceFailure is not null)
            {
                return Fail<BrowseResponse>(ServiceFailure);
            }
            var request = nodesToBrowse[0];
            BrowseRequests.Add(request);
            var dataType = new ReferenceDescription
            {
                ReferenceTypeId = ReferenceTypeIds.HasEncoding,
                IsForward = false,
                NodeId = new ExpandedNodeId(new NodeId(338u, 0)),
                BrowseName = new QualifiedName(DataTypeBrowseName, 0),
                NodeClass = NodeClass.DataType
            };
            var response = new BrowseResponse
            {
                ResponseHeader = Header,
                DiagnosticInfos = Diagnostics,
                Results = [BrowseResultFactory?.Invoke(request) ?? new BrowseResult
                {
                    References = request.BrowseDirection == BrowseDirection.Forward &&
                        request.ReferenceTypeId == ReferenceTypeIds.HierarchicalReferences
                        ? new ArrayOf<ReferenceDescription>(s_fileMethods
                            .Select(name => new ReferenceDescription
                            {
                                NodeId = new ExpandedNodeId(new NodeId("Actual." + name, 1)),
                                BrowseName = new QualifiedName(name),
                                NodeClass = NodeClass.Method
                            }).ToArray())
                        : [dataType],
                    StatusCode = BrowseStatus,
                    ContinuationPoint = new ByteString(BrowseContinuation)
                }]
            };
            AfterBrowse?.Invoke();
            return new(response);
        }

        public override ValueTask<BrowseNextResponse> BrowseNextAsync(RequestHeader? requestHeader,
            bool releaseContinuationPoints, ArrayOf<ByteString> continuationPoints, CancellationToken ct = default)
        {
            NativeOperationCount++;
            if (ServiceFailure is not null)
            {
                return Fail<BrowseNextResponse>(ServiceFailure);
            }
            if (releaseContinuationPoints)
            {
                ReleasedContinuations.Add(continuationPoints[0].ToArray());
            }
            else
            {
                NextBrowseCount++;
            }
            var continuation = NextBrowseContinuation ?? BrowseContinuation;
            if (!releaseContinuationPoints && ContinuedPagesRemaining is { } remaining)
            {
                ContinuedPagesRemaining = remaining - 1;
                if (remaining <= 0)
                {
                    continuation = [];
                }
            }
            var response = new BrowseNextResponse
            {
                ResponseHeader = Header,
                DiagnosticInfos = Diagnostics,
                Results = [new BrowseResult
                {
                    StatusCode = releaseContinuationPoints ? ReleaseStatus : NextBrowseStatus ?? BrowseStatus,
                    ContinuationPoint = releaseContinuationPoints ? default : new ByteString(continuation),
                    References = releaseContinuationPoints ? default : NextBrowseReferences
                }]
            };
            AfterBrowseNext?.Invoke();
            return new(response);
        }
    }
}
