// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Adapters.Memory;

/// <summary>Per-registration limits. Bytes count encoded payloads, excluding indexes and runtime overhead.</summary>
public sealed record MemoryRepositoryOptions
{
    public MemoryWriteMode Mode { get; init; } = MemoryWriteMode.MemoryOnly;

    /// <summary>
    /// Allow strong and weak object caches to copy an isolated, decoded snapshot for simple
    /// scalar implementations. Enable only for deterministic data contracts that do not
    /// require constructors or deserialization callbacks on every read. Defaults to false.
    /// Ineligible records, custom codecs and encryption keep the encoded read path.
    /// </summary>
    public bool ReuseScalarSnapshots { get; init; }

    /// <summary>Named, exclusively owned local repositories for the same contract and authorized dataset.
    /// The first supplies the startup copy. All others must match it before use.</summary>
    public IReadOnlyList<string> BackingRepositories { get; init; } = [];
    public int MaximumRecords { get; init; } = 1_000_000;
    public long MaximumBytes { get; init; } = 512L * 1024 * 1024;
    /// <summary>Maximum records per backing transaction for a SaveManyAsync or a group of queued saves.
    /// One preserves per-record delivery. Targets without conditional batches receive individual changes.</summary>
    public int MaximumDeliveryBatchSize { get; init; } = 1;

    /// <summary>Opt in to grouping adjacent, already published WriteBehind saves to a single
    /// conditional backing store. Zero (default) keeps separate saves independent. A positive value
    /// bounds the sum of pending snapshot and key bytes in a group. Requires MaximumDeliveryBatchSize
    /// above one. A group can fail as a unit. Flush boundaries are preserved.</summary>
    public long MaximumCoalescedSaveBytes { get; init; }

    public int MaximumPendingChanges { get; init; } = 4_096;
    public long MaximumPendingBytes { get; init; } = 64L * 1024 * 1024;

    internal MemoryRepositoryOptions Validate(string name)
    {
        if (!Enum.IsDefined(Mode)) throw new ArgumentOutOfRangeException(nameof(Mode));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRecords);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumBytes);
        if (MaximumDeliveryBatchSize is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumDeliveryBatchSize));
        if (Mode == MemoryWriteMode.MemoryOnly && MaximumDeliveryBatchSize != 1)
            throw new ArgumentException("MemoryOnly has no backing transactions.", nameof(MaximumDeliveryBatchSize));
        ArgumentOutOfRangeException.ThrowIfNegative(MaximumCoalescedSaveBytes);
        if (MaximumCoalescedSaveBytes != 0 && (Mode != MemoryWriteMode.WriteBehind || MaximumDeliveryBatchSize == 1))
            throw new ArgumentException("Grouped saves require WriteBehind and a delivery batch size above one.",
                nameof(MaximumCoalescedSaveBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumPendingChanges);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumPendingBytes);
        ArgumentNullException.ThrowIfNull(BackingRepositories);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        var targets = BackingRepositories.Select(key =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            if (!keys.Add(key.Trim()))
                throw new ArgumentException("Memory backing stores must be distinct and cannot reference this registration.");
            return key.Trim();
        }).ToArray();
        if ((Mode == MemoryWriteMode.MemoryOnly) != (targets.Length == 0))
            throw new ArgumentException("MemoryOnly takes no backing stores. WriteThrough and WriteBehind require at least one.");
        return this with { BackingRepositories = Array.AsReadOnly(targets) };
    }
}
