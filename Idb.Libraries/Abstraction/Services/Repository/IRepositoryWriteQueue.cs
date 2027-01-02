// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.CodeAnalysis;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories;

/// <summary>
/// Optional bounded, volatile handoff to an existing repository. Admission transfers a private
/// snapshot, never ownership of the caller's object. The returned task has exactly the underlying
/// SaveAsync contract. Select a durable repository if confirmation must survive restart.
/// </summary>
public interface IRepositoryWriteQueue<T> : IAsyncDisposable where T : class, IStoredContract<T>
{
    /// <summary>
    /// Returns false without accepting a write if there is no capacity. An item exceeding the
    /// entire byte budget is rejected with an exception. Do not edit the object during capture.
    /// After admission edits to the original are independent. Use the task's returned entity for
    /// the next revision. A cancelled wait on that task does not cancel an accepted save.
    /// </summary>
    bool TrySubmit(T entity, [NotNullWhen(true)] out Task<T>? completion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Wait for all submissions accepted before this call to settle. Includes failed attempts.
    /// Consult their individual tasks and Status for outcomes. Disposal stops admission and drains.
    /// </summary>
    ValueTask DrainAsync(CancellationToken cancellationToken = default);

    RepositoryWriteQueueStatus Status { get; }
}

public readonly record struct RepositoryWriteQueueStatus(
    int Pending, long PendingBytes, long Succeeded, long Failed, bool Accepting)
{
    /// <summary>Subset of Succeeded that the repository explicitly identified as unchanged.</summary>
    public long Unchanged { get; init; }
}

public sealed record RepositoryWriteQueueOptions
{
    /// <summary>Includes active saves as well as queued work.</summary>
    public int MaximumPending { get; init; } = 64;
    /// <summary>Sum of snapshot charges. This is a logical budget, not a limit on total process memory.</summary>
    public long MaximumPendingBytes { get; init; } = 16 * 1024 * 1024;
    /// <summary>Increase only for a repository supporting concurrent independent saves.</summary>
    public int MaximumConcurrentSaves { get; init; } = 1;
    /// <summary>Optional failure reporting even when a caller ignores its completion. Must not block or throw.</summary>
    public Action<Exception>? OnFailure { get; init; }
}

/// <summary>
/// A capture must return an isolated, independently editable instance with its own envelope,
/// identical identity, revision and metadata, and a positive byte charge. Implementations must be
/// thread-safe. Provide an explicit snapshotter for mutable graphs, custom envelopes or proxies.
/// </summary>
public interface IWriteSnapshotter<T> where T : class, IStoredContract<T>
{
    WriteSnapshot<T> Capture(T entity);
}

/// <summary>
/// Persisted objects are ordered by physical key. For new objects equal non-null ordering keys
/// serialize submissions within the queue. Use a stable key and include it in the byte charge.
/// </summary>
public readonly record struct WriteSnapshot<T>(T Entity, long Bytes, string? OrderingKey) where T : class, IStoredContract<T>;
