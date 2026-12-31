using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Networking.Tcp.Search;

/// <summary>Local, host-owned storage for opaque, authenticated index checkpoints.
/// Keys are opaque fingerprints. A read miss is normal. Replace one value atomically
/// per write. The host borrows the store and stops using it before shutdown returns.</summary>
public interface ITcpSearchIndexStore
{
    ValueTask<byte[]?> ReadAsync(string key, CancellationToken cancellationToken);
    ValueTask WriteAsync(string key, byte[] encryptedCheckpoint, CancellationToken cancellationToken);
}

/// <summary>Safe diagnostics, independent of authentication and request outcomes.</summary>
public enum TcpSearchIndexCheckpointEvent
{
    Miss,
    Restored,
    Discarded,
    Saved,
    ReadFailed,
    WriteFailed
}

/// <summary>Host-only configuration. Only enable for a complete durable change feed
/// with consistent values per approved partition. Rotate DatasetVersion when restoring
/// or forking a database, changing projection logic or bypassing that feed.</summary>
public sealed record TcpSearchIndexPersistence
{
    public required ITcpSearchIndexStore Store { get; init; }
    /// <summary>Dedicated, persistent key for this cache. Never use a caller credential.</summary>
    public required IKeyProvider KeyProvider { get; init; }
    /// <summary>Unique logical database and view generation, stable across ordinary restarts.</summary>
    public required string DatasetVersion { get; init; }
    public TimeSpan WriteBehindInterval { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Maximum encoded plaintext size per partition. Larger indexes stay in memory.</summary>
    public int MaximumCheckpointBytes { get; init; } = 16 * 1024 * 1024;
    public Action<TcpSearchIndexCheckpointEvent>? OnCheckpoint { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Store);
        ArgumentNullException.ThrowIfNull(KeyProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(DatasetVersion);
        TransportValidation.ControlString(DatasetVersion, false);
        SearchIndexWriteBehind.Validate(WriteBehindInterval);
        if (MaximumCheckpointBytes is < 1024 or > 48 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaximumCheckpointBytes));
    }

    internal void Report(TcpSearchIndexCheckpointEvent result)
    {
        try { OnCheckpoint?.Invoke(result); }
        catch { /* An observer cannot change storage outcomes. */ }
    }
}
