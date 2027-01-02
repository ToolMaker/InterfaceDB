// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Adapters.Memory;

/// <summary>Optional management surface. Ordinary application operations use IRepository&lt;T&gt;.</summary>
public interface IMemoryRepositoryControl<T> where T : class, IStoredContract<T>
{
    MemoryWriteMode Mode { get; }
    MemoryRepositoryStatus Status { get; }

    /// <summary>Changes on committed data changes. A host must also coordinate access changes.
    /// Null before initialization, during publication, after a persistence fault and after disposal.</summary>
    Guid? SnapshotId { get; }

    /// <summary>Wait for all previously accepted changes to reach all targets. Cancelling a wait
    /// never cancels a delivery. MemoryOnly does not gain durability by flushing.</summary>
    ValueTask FlushAsync(CancellationToken cancellationToken = default);
}

public sealed record MemoryRepositoryStatus(int Records, long EncodedBytes, int PendingChanges,
    long PendingBytes, bool IsFaulted, int BackingRepositories);
