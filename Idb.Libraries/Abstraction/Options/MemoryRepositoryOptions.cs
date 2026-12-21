using Idb.Libraries.Abstractions.Enums;

namespace Idb.Libraries.Abstractions.Options;

/// <summary>Per-registration limits. Bytes count encoded payloads, excluding indexes and runtime overhead.</summary>
public sealed record MemoryRepositoryOptions
{
    public MemoryWriteMode Mode { get; init; } = MemoryWriteMode.MemoryOnly;

    /// <summary>Named, exclusively owned local repositories for the same contract and authorized dataset.
    /// The first supplies the startup copy. All others must match it before use.</summary>
    public IReadOnlyList<string> BackingRepositories { get; init; } = [];
    public int MaximumRecords { get; init; } = 1_000_000;
    public long MaximumBytes { get; init; } = 512L * 1024 * 1024;
    public int MaximumPendingChanges { get; init; } = 4_096;
    public long MaximumPendingBytes { get; init; } = 64L * 1024 * 1024;

    internal MemoryRepositoryOptions Validate(string name)
    {
        if (!Enum.IsDefined(Mode)) throw new ArgumentOutOfRangeException(nameof(Mode));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRecords);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumBytes);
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
