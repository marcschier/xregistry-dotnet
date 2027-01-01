// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

/// <summary>Inclusive finite bounds shared by all reads of one operation.</summary>
public sealed class FederationReadLimits
{
    /// <summary>Creates immutable limits. All values must be positive; JSON depth is at most 256.</summary>
    public FederationReadLimits(int maxObjectBytes = 16 * 1024 * 1024, long maxTotalBytes = 64 * 1024 * 1024,
        long maxRequests = 4096, long maxObjects = 4096, long maxWork = 1_000_000,
        long maxSources = 64, int maxHops = 16, int maxDepth = 64, int maxJsonDepth = 64,
        int maxResultBytes = 64 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxObjectBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTotalBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRequests, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxObjects, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWork, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSources, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxHops, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxJsonDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxJsonDepth, 256);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxResultBytes, 1);
        MaxObjectBytes = maxObjectBytes;
        MaxTotalBytes = maxTotalBytes;
        MaxRequests = maxRequests;
        MaxObjects = maxObjects;
        MaxWork = maxWork;
        MaxSources = maxSources;
        MaxHops = maxHops;
        MaxDepth = maxDepth;
        MaxJsonDepth = maxJsonDepth;
        MaxResultBytes = maxResultBytes;
    }

    /// <summary>Maximum exact bytes in one input object.</summary>
    public int MaxObjectBytes { get; }
    /// <summary>Maximum aggregate input bytes.</summary>
    public long MaxTotalBytes { get; }
    /// <summary>Maximum source calls and backing-object opens.</summary>
    public long MaxRequests { get; }
    /// <summary>Maximum distinct input objects.</summary>
    public long MaxObjects { get; }
    /// <summary>Maximum cumulative work units, including JSON values, traversal, comparison and output construction.</summary>
    public long MaxWork { get; }
    /// <summary>Maximum source contexts opened by composition.</summary>
    public long MaxSources { get; }
    /// <summary>Maximum nested federation hops.</summary>
    public int MaxHops { get; }
    /// <summary>Maximum containment or dependency traversal depth.</summary>
    public int MaxDepth { get; }
    /// <summary>Maximum JSON object/array nesting depth.</summary>
    public int MaxJsonDepth { get; }
    /// <summary>Maximum encoded result bytes.</summary>
    public int MaxResultBytes { get; }
}

/// <summary>Thread-safe, cumulative accounting. Failed charges do not change counters.</summary>
public sealed class FederationReadBudget
{
    private readonly object gate = new();
    private long requests;
    private long bytes;
    private long objects;
    private long work;
    private long sources;

    /// <summary>Creates accounting for an operation and its descendants.</summary>
    public FederationReadBudget(FederationReadLimits? limits = null) => Limits = limits ?? new();

    /// <summary>The immutable bounds.</summary>
    public FederationReadLimits Limits { get; }
    /// <summary>Host policy for this operation's Incremental WoT compatibility claims. Verify the
    /// publisher or trusted provider for the original sequence, independently of the document metadata.
    /// Without a policy, a line is not accepted for automatic selection.</summary>
    public Func<NativeRegistryContext, Models.WotCompatibilityClaim, bool>? AcceptWotClaim { get; init; }
    /// <summary>Optional preselection filter for an independently known claim inventory.
    /// Receives a captured exact Version XID. A positive result does not replace byte verification.</summary>
    public Func<NativeRegistryContext, string, bool>? HasWotClaim { get; init; }
    /// <summary>Optional local admission policy for acquired API descriptions. Check server and authorization
    /// addresses against independent trust configuration. Neither acquisition nor approval authorizes invocation.</summary>
    public Func<ApiAcquiredDocument, CancellationToken, bool>? AcceptApiDocument { get; init; }
    /// <summary>Bytes successfully charged so far.</summary>
    public long BytesRead { get { lock (gate) { return bytes; } } }
    internal long RemainingBytes { get { lock (gate) { return Limits.MaxTotalBytes - bytes; } } }
    /// <summary>Requests successfully charged so far.</summary>
    public long Requests { get { lock (gate) { return requests; } } }
    /// <summary>Distinct objects successfully charged so far.</summary>
    public long ObjectsRead { get { lock (gate) { return objects; } } }
    /// <summary>Work units successfully charged so far.</summary>
    public long Work { get { lock (gate) { return work; } } }
    /// <summary>Charges one source call or backing-object open before invoking it.</summary>
    public void ChargeRequest() { lock (gate) { Charge(ref requests, 1, Limits.MaxRequests); } }
    /// <summary>Charges exact received bytes, not a declared length.</summary>
    public void ChargeBytes(long count) { lock (gate) { Charge(ref bytes, count, Limits.MaxTotalBytes); } }
    internal void CheckRemainingBytes(long count, long pendingBytes = 0)
    {
        lock (gate)
        {
            var remaining = Limits.MaxTotalBytes - bytes;
            Check(pendingBytes, remaining);
            Check(count, remaining - pendingBytes);
        }
    }
    /// <summary>Charges one new input object.</summary>
    public void ChargeObject() => ChargeObjects(1);
    internal void ChargeObjects(long count) { lock (gate) { Charge(ref objects, count, Limits.MaxObjects); } }
    internal void CheckRemainingObjects(long count) { lock (gate) { Check(count, Limits.MaxObjects - objects); } }
    /// <summary>Charges work to the operation's cumulative budget.</summary>
    public void ChargeWork(long count = 1) { lock (gate) { Charge(ref work, count, Limits.MaxWork); } }
    internal void CheckRemainingWork(long count, long pendingWork)
    {
        lock (gate)
        {
            var remaining = Limits.MaxWork - work;
            Check(pendingWork, remaining);
            Check(count, remaining - pendingWork);
        }
    }
    /// <summary>Charges a newly opened source context.</summary>
    public void ChargeSource() { lock (gate) { Charge(ref sources, 1, Limits.MaxSources); } }
    internal void ReserveObject(long byteCount)
    {
        lock (gate)
        {
            var nextBytes = bytes;
            Charge(ref nextBytes, byteCount, Limits.MaxTotalBytes);
            Charge(ref objects, 1, Limits.MaxObjects);
            bytes = nextBytes;
        }
    }

    internal void ReserveReads(long byteCount, int requestCount) => ReserveReads(byteCount, requestCount, 0);

    internal void ReserveReads(long byteCount, int requestCount, int sourceCount, long workCount = 0)
    {
        lock (gate)
        {
            var nextBytes = bytes;
            var nextRequests = requests;
            var nextObjects = objects;
            var nextSources = sources;
            var nextWork = work;
            Charge(ref nextBytes, byteCount, Limits.MaxTotalBytes);
            Charge(ref nextRequests, requestCount, Limits.MaxRequests);
            Charge(ref nextObjects, requestCount, Limits.MaxObjects);
            Charge(ref nextSources, sourceCount, Limits.MaxSources);
            Charge(ref nextWork, workCount, Limits.MaxWork);
            bytes = nextBytes;
            requests = nextRequests;
            objects = nextObjects;
            sources = nextSources;
            work = nextWork;
        }
    }

    /// <summary>Checks an absolute federation nesting depth.</summary>
    public void CheckHops(int hops) => Check(hops, Limits.MaxHops);
    /// <summary>Checks an absolute traversal depth.</summary>
    public void CheckDepth(int depth) => Check(depth, Limits.MaxDepth);
    /// <summary>Checks an exact or declared single-object length before allocation.</summary>
    public void CheckObjectBytes(long count) => Check(count, Limits.MaxObjectBytes);
    /// <summary>Checks a materialized result length.</summary>
    public void CheckResultBytes(long count) => Check(count, Limits.MaxResultBytes);

    private static void Charge(ref long value, long count, long limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > limit - value)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The operation exhausted a read budget.");
        }
        value += count;
    }

    private static void Check(long value, long limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        if (value > limit)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The operation exceeds a configured bound.");
        }
    }
}
