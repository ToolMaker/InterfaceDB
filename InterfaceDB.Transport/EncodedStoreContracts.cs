// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp;

[Flags]
public enum EncodedStoreCapabilities
{
    None = 0, Read = 1, Write = 2, Delete = 4, GetMany = 8, AtomicBatch = 16,
    Enumerate = 32, Checkpoint = 64, DurableCommits = 128, ReserveRevisions = 256,
    /// <summary>All operations with a durable acknowledgement. The existing wire value is unchanged.</summary>
    All = Read | Write | Delete | GetMany | AtomicBatch | Enumerate | Checkpoint | DurableCommits | ReserveRevisions,
    /// <summary>Explicitly allow the server to acknowledge writes before a durable flush.
    /// Mutually exclusive with DurableCommits. A crash can discard acknowledged writes.</summary>
    AfterWriteCommits = 512,
    /// <summary>All operations using the explicit early acknowledgement contract.</summary>
    AllAfterWrite = (All & ~DurableCommits) | AfterWriteCommits
}

public enum EncodedStoreCommand
{
    Get = 1, Put, Delete, GetMany, ApplyBatch, Enumerate, Checkpoint, Ping, Changes, ReserveRevisions,
    CommitRecords, CommitTombstones, Search
}

/// <summary>A null payload represents a deletion; an empty payload is a valid stored value.</summary>
public sealed record EncodedMutation(string Key, byte[]? Payload)
{
    // Only record commands carry a revision precondition. An envelope batch cannot discard one.
    internal long? ExpectedRevision { get; init; }
    // Protected transport only. Never forwarded to storage or included in application metadata.
    internal byte[]? IdentityProof { get; init; }
}
public sealed record EncodedRecord(string Key, byte[] Payload);

/// <summary>Operations address opaque storage keys, never server filesystem paths.</summary>
public sealed record EncodedStoreRequest
{
    public required EncodedStoreCommand Command { get; init; }
    internal string Partition { get; init; } = "";
    // Set inside the host after validating the lease. Never read from the wire.
    internal bool CaptureCommitCursors { get; init; }
    // Additional growth permitted by the caller's own snapshot limit. Only sent on a negotiated update.
    internal long? UpdateHeadroom { get; init; }
    internal PartitionKeyTraversal? Traversal { get; init; }
    /// <summary>
    /// Server-assigned enumeration hint: omit physical tenant and change-journal keys before
    /// reading payloads. Providers may ignore it; the host still enforces the approved scope.
    /// This is not sent on the wire. The default preserves trusted physical enumeration.
    /// </summary>
    public bool UnpartitionedOnly { get; internal init; }
    public string? Key { get; init; }
    public byte[]? Payload { get; init; }
    public string[]? Keys { get; init; }
    public EncodedMutation[]? Mutations { get; init; }
    public string? AfterKey { get; init; }
    public int PageSize { get; init; }

    public bool IsMutation => Command is EncodedStoreCommand.Put or EncodedStoreCommand.Delete
        or EncodedStoreCommand.ApplyBatch or EncodedStoreCommand.CommitRecords or EncodedStoreCommand.CommitTombstones
        or EncodedStoreCommand.Checkpoint;

    internal bool IsRecordCommit => Command is EncodedStoreCommand.CommitRecords or EncodedStoreCommand.CommitTombstones;

    public EncodedStoreCapabilities RequiredCapability => Command switch
    {
        EncodedStoreCommand.Search => TcpSearchProtocol.Required,
        EncodedStoreCommand.Get => EncodedStoreCapabilities.Read,
        EncodedStoreCommand.Put => EncodedStoreCapabilities.Write,
        EncodedStoreCommand.Delete => EncodedStoreCapabilities.Delete,
        EncodedStoreCommand.GetMany => EncodedStoreCapabilities.GetMany,
        EncodedStoreCommand.ApplyBatch or EncodedStoreCommand.CommitRecords or EncodedStoreCommand.CommitTombstones => EncodedStoreCapabilities.AtomicBatch
            | (IsRecordCommit ? EncodedStoreCapabilities.Read : EncodedStoreCapabilities.None)
            | (Command == EncodedStoreCommand.CommitTombstones ? EncodedStoreCapabilities.Delete : EncodedStoreCapabilities.None)
            | (Mutations?.Any(mutation => mutation is { Payload: not null }) == true
                ? EncodedStoreCapabilities.Write : EncodedStoreCapabilities.None)
            | (Mutations?.Any(mutation => mutation is { Payload: null }) == true
                ? EncodedStoreCapabilities.Delete : EncodedStoreCapabilities.None),
        EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes => EncodedStoreCapabilities.Enumerate,
        EncodedStoreCommand.Checkpoint => EncodedStoreCapabilities.Checkpoint,
        EncodedStoreCommand.ReserveRevisions => EncodedStoreCapabilities.Write | EncodedStoreCapabilities.ReserveRevisions,
        EncodedStoreCommand.Ping => EncodedStoreCapabilities.None,
        _ => throw new ArgumentOutOfRangeException(nameof(Command))
    };
}

public sealed record EncodedStoreResponse
{
    public bool Found { get; init; }
    public byte[]? Payload { get; init; }
    public EncodedRecord[]? Records { get; init; }
    public string? NextAfterKey { get; init; }
    public int AffectedCount { get; init; }
    // Kept out of normal wire serialization. Only the negotiated host converts it to a payload.
    internal BatchCommitReceipt? CommitCursors { get; init; }
}

/// <summary>
/// Transport-independent opaque-storage seam. Implementations own their resources. Successful mutations
/// must satisfy the negotiated acknowledgement. DurableCommits is the default. An explicit
/// AfterWriteCommits session may lose acknowledged writes on a crash. There is no implicit retry.
/// </summary>
public interface IEncodedEnvelopeStore : IAsyncDisposable
{
    EncodedStoreCapabilities Capabilities { get; }
    ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Optional effective request limits for stores that can publish them.
/// Batch producers must respect both the item limit and the encoded byte limit.</summary>
public interface IEncodedStoreLimits
{
    TransportLimits Limits { get; }
}

/// <summary>Optional committed view of an opaque store. A non-null result pins one
/// published version of keys, bytes, clocks and change cursors for the whole operation.
/// It must reject writes. Return null only when the provider lacks this capability.
/// Callers must still apply scope and authorization on every command.</summary>
public interface ICommittedReadSource
{
    IEncodedEnvelopeStore? TryOpenCommittedRead();
}

/// <summary>
/// A provider's explicit guarantee that request validation rejected the operation before any
/// mutation could commit. Never use for timeouts, I/O failures or uncertain acknowledgements.
/// The host returns the rejection code without closing the session or publishing a change hint.
/// </summary>
public sealed class EncodedStoreRequestRejectedException : RemoteStoreException
{
    public EncodedStoreRequestRejectedException(RemoteErrorCode code, string message)
        : base(code, message)
    {
        if (code is not (RemoteErrorCode.InvalidRequest or RemoteErrorCode.LimitExceeded))
            throw new ArgumentOutOfRangeException(nameof(code));
    }
}

/// <summary>
/// Optional application endpoint that needs the authenticated caller when producing a response,
/// for example a signed client setup. The host supplies this context; it is never decoded from payloads.
/// Normal storage providers do not need to implement this interface.
/// </summary>
public interface IAccessContextEncodedStore : IEncodedEnvelopeStore
{
    ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, DataAccessContext context,
        CancellationToken cancellationToken = default);
}

internal sealed class AccessContextEncodedStore(IAccessContextEncodedStore inner, DataAccessContext context) : IEncodedEnvelopeStore
{
    public EncodedStoreCapabilities Capabilities => inner.Capabilities;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public ValueTask<EncodedStoreResponse> ExecuteAsync(EncodedStoreRequest request, CancellationToken cancellationToken = default)
        => inner.ExecuteAsync(request, context with { RequiredCapabilities = request.RequiredCapability }, cancellationToken);
}

public static class EncodedEnvelopeStoreExtensions
{
    public static async ValueTask<byte[]?> GetAsync(this IEncodedEnvelopeStore store, string key, CancellationToken cancellationToken = default)
        => (await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Get, Key = key }, cancellationToken).ConfigureAwait(false)).Payload;

    public static async ValueTask PutAsync(this IEncodedEnvelopeStore store, string key, byte[] payload, CancellationToken cancellationToken = default)
        => _ = await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Put, Key = key, Payload = payload }, cancellationToken).ConfigureAwait(false);

    public static async ValueTask<bool> DeleteAsync(this IEncodedEnvelopeStore store, string key, CancellationToken cancellationToken = default)
        => (await store.ExecuteAsync(new() { Command = EncodedStoreCommand.Delete, Key = key }, cancellationToken).ConfigureAwait(false)).Found;

    public static ValueTask<EncodedStoreResponse> ApplyBatchAsync(this IEncodedEnvelopeStore store, EncodedMutation[] mutations, CancellationToken cancellationToken = default)
        => store.ExecuteAsync(new() { Command = EncodedStoreCommand.ApplyBatch, Mutations = mutations }, cancellationToken);

    public static ValueTask<EncodedStoreResponse> EnumerateAsync(this IEncodedEnvelopeStore store, int pageSize, string? afterKey = null, CancellationToken cancellationToken = default)
        => store.ExecuteAsync(new() { Command = EncodedStoreCommand.Enumerate, PageSize = pageSize, AfterKey = afterKey }, cancellationToken);
}
