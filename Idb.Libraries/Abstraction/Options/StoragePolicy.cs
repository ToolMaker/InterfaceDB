// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Reads;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Notifications;

namespace InterfaceDB.Engine.Storage;

/// <summary>
/// Defines tunable settings that influence how storage repositories persist payloads.
/// </summary>
public sealed record StoragePolicy
{
    /// <summary>Selection policy for physical commits. Does not turn Performance mode into Durable mode.</summary>
    public CommitMethod CommitMethod { get; init; } = CommitMethod.Conservative;

    /// <summary>Request direct file writes or change acknowledgement timing independently.</summary>
    public StorageWriteOptions Writes { get; init; }

    /// <summary>Only used for properties explicitly marked with CompressedStorageField.</summary>
    public InterfaceDB.Serialization.StorageCompressionOptions? StringCompression { get; init; }

    /// <summary>Optional application-owned independent trust store for committed record fingerprints.
    /// Configure per local repository. Never serialize trust state into client configuration.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public InterfaceDB.Security.Encryption.IRecordRollbackAnchor? RollbackAnchor { get; init; }

    /// <summary>Borrowed, optional diagnostics supplied at the composition root. Null preserves the disabled fast path.</summary>
    public InterfaceDB.Engine.Diagnostics.IDatabaseTelemetry? Telemetry { get; init; }
    /// <summary>Null disables historical editing. Finite leases do not survive process/store restart.</summary>
    public RetainedVersionOptions? RetainedVersions { get; init; }
    /// <summary>
    /// Singleton instance representing the default bounded-concurrency, metadata-cache, Performance-mode policy.
    /// </summary>
    public static StoragePolicy Default { get; } = ForHardwareProfile(StorageHardwareProfile.Portable);

    /// <summary>
    /// Creates a complete provider-neutral policy for a documented hardware profile.
    /// Provider packages may use the same profile to resolve their physical I/O defaults.
    /// </summary>
    public static StoragePolicy ForHardwareProfile(StorageHardwareProfile profile)
    {
        if (!Enum.IsDefined(profile))
        {
            throw new ArgumentOutOfRangeException(nameof(profile));
        }

        var processorCount = Math.Max(1, Environment.ProcessorCount);
        return profile switch
        {
            StorageHardwareProfile.LowMemory => new StoragePolicy
            {
                HardwareProfile = profile,
                MaxConcurrency = Math.Min(2, processorCount),
                MaxReadConcurrency = Math.Min(2, processorCount),
                BulkWriteBatchSize = 256,
                FileWriteBufferSize = 4 * 1024,
                HydrateOnInitialize = false
            },
            StorageHardwareProfile.HighThroughput => new StoragePolicy
            {
                HardwareProfile = profile,
                MaxConcurrency = Math.Clamp(processorCount * 2, 4, 32),
                MaxReadConcurrency = Math.Clamp(processorCount, 4, 16),
                BulkWriteBatchSize = 8_192,
                UseSingleWriteBuffer = true,
                FileWriteBufferSize = 64 * 1024
            },
            StorageHardwareProfile.WindowsNvme => new StoragePolicy
            {
                HardwareProfile = profile,
                MaxConcurrency = Math.Clamp(processorCount * 2, 8, 32),
                MaxReadConcurrency = Math.Clamp(processorCount, 8, 16),
                BulkWriteBatchSize = 8_192,
                UseSingleWriteBuffer = true,
                FileWriteBufferSize = 64 * 1024
            },
            _ => new StoragePolicy { HardwareProfile = profile }
        };
    }

    /// <summary>
    /// Hardware/workload starting point used to resolve provider-specific physical options.
    /// Use <see cref="ForHardwareProfile"/> to seed the associated provider-neutral values.
    /// </summary>
    public StorageHardwareProfile HardwareProfile { get; init; } = StorageHardwareProfile.Portable;

    /// <summary>
    /// Maximum number of concurrent write operations. A value of 1 preserves sequential behavior.
    /// Values less than 1 are coerced to 1.
    /// </summary>
    public int MaxConcurrency { get; init; } = 12;

    /// <summary>
    /// Maximum number of concurrent physical read groups or repository read operations.
    /// A provider may reduce this further when fewer independent storage groups are available.
    /// </summary>
    public int MaxReadConcurrency { get; init; } = 12;

    /// <summary>Optional caller-owned strategy for parallel materialization and indexed
    /// text filtering. Null keeps the existing size and hardware thresholds. Does not change physical
    /// I/O, enable parallel decoding or affect the on-disk representation.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadExecutionPolicy? ReadExecutionPolicy { get; init; }

    private readonly StorageDurabilityMode _durabilityMode = StorageDurabilityMode.Performance;

    /// <summary>Controls out-of-process coordination. An explicit AfterFlush request also
    /// requires durable publication when constructing a provider directly.</summary>
    public StorageDurabilityMode DurabilityMode
    {
        get => Writes.Acknowledgement == WriteAcknowledgement.AfterFlush ? StorageDurabilityMode.Durable : _durabilityMode;
        init => _durabilityMode = value;
    }

    /// <summary>
    /// When false, change notifications such as <c>ContractAdded</c> are skipped during writes.
    /// </summary>
    public bool RaiseNotifications { get; init; } = true;

    /// <summary>Null preserves the notification-disabled repository fast path. Opting in does not
    /// change envelope notifications, disk format, durability or external-writer coverage.</summary>
    public RepositoryNotificationOptions? RepositoryNotifications { get; init; }

    /// <summary>
    /// Controls the default object-instance retention behavior for cached envelopes.
    /// MetadataOnly keeps only envelope metadata, WeakObject lets the GC collect objects when the app releases them,
    /// and StrongObject retains object instances until cache removal/update.
    /// </summary>
    public StorageObjectCacheMode ObjectCacheMode { get; init; } = StorageObjectCacheMode.MetadataOnly;

    /// <summary>
    /// Per-repository budget for private scalar templates with explicit StrongObject caching.
    /// Zero (the default) disables reuse. A template costs twice the encoded length plus 256
    /// bytes, with a minimum charge of 512. This accounts for reuse, not total process memory.
    /// Oldest entries are evicted first. Enable only for deterministic models that do not need
    /// construction or decoding per read. Memory repositories have their own option.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int ScalarSnapshotBudgetBytes { get; init; }

    /// <summary>
    /// Allow participating embedded providers to publish contract index values captured
    /// during serialization. Opt in for stable scalar models. Other layouts and serializers
    /// continue to extract values from the committed entity.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CaptureSerializedIndexValues { get; init; }

    /// <summary>
    /// Let eligible embedded metadata-only stores build indexes from fully validated
    /// scalar fields without constructing an entity for every row. Results returned
    /// to the application still use the ordinary materialization path.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UseScalarEnvelopeReads { get; init; }

    /// <summary>
    /// Skip a supported ordinary update when the entire persisted envelope at the
    /// expected revision is byte-for-byte unchanged. The previous revision remains
    /// current. Set false when saving an equal value must generate a fresh revision.
    /// Inserts, conflicts, conditional writes and unsupported providers retain their
    /// regular semantics.
    /// </summary>
    public bool SkipUnchangedSaves { get; init; } = true;

    /// <summary>
    /// Allow the provider to restore and save a rebuildable secondary search-index catalog.
    /// False keeps all live indexes enabled but rebuilds them in memory from committed records
    /// at initialization. Does not affect primary storage, object retention or encryption policy.
    /// </summary>
    public bool UsePersistentSearchIndexCatalog { get; init; } = true;

    /// <summary>Persisted catalogs can lag the committed store. Select startup recovery here or
    /// register an IIndexStartupPolicy in DI. The default is ValidateAndRepair. Embedded catalogs
    /// have no durable replay cursor and verify the current storage identity even for ReplayChanges.
    /// Ignored when no catalog is enabled.</summary>
    public IndexStartupStrategy? SearchIndexStartup { get; init; }

    /// <summary>
    /// Optionally coalesce local catalog updates in the background (1 ms to 1 day).
    /// Null keeps the normal rebuild and clean-shutdown checkpoints. Requires an enabled,
    /// eligible provider with synchronous commit publication. Never enables plaintext
    /// persistence for a protected store or changes when record writes are acknowledged.
    /// </summary>
    public TimeSpan? SearchIndexWriteBehindInterval { get; init; }

    /// <summary>
    /// When true, writer pre-serializes the payload to a single byte[] and writes it in one operation
    /// (avoids per-file FileStream internal buffers). Recommended for small/medium payloads and bulk writes.
    /// </summary>
    public bool UseSingleWriteBuffer { get; init; } = false;

    /// <summary>
    /// When true and MaxConcurrency > 1, the file writer uses an internal semaphore to limit its own concurrency.
    /// Disable when bulk orchestration already bounds concurrency.
    /// </summary>
    public bool UseWriterSemaphore { get; init; } = true;

    /// <summary>
    /// Maximum number of objects a bulk writer should process in one bounded window.
    /// Lower values reduce peak memory pressure; higher values can improve throughput on fast storage.
    /// </summary>
    public int BulkWriteBatchSize { get; init; } = 4096;

    /// <summary>
    /// Maximum serialized size of one stored envelope. The limit is enforced before file-backed
    /// readers allocate payload buffers.
    /// </summary>
    public int MaximumStoredObjectBytes { get; init; } = 256 * 1024 * 1024;

    /// <summary>
    /// When true, file writes acquire a sidecar lock file before committing payload bytes.
    /// This protects the same payload from concurrent writers across repository instances and processes.
    /// </summary>
    public bool UseSidecarWriteLocks { get; init; } = true;

    /// <summary>
    /// Maximum time to wait for a sidecar write lock before failing the write.
    /// </summary>
    public TimeSpan WriteLockTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Delay between sidecar write lock acquisition attempts.
    /// </summary>
    public TimeSpan WriteLockRetryDelay { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Age after which an unheld sidecar lock file can be treated as stale and removed.
    /// </summary>
    public TimeSpan StaleWriteLockTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When true, file-system repositories watch committed payload files for external changes and keep the envelope cache in sync.
    /// </summary>
    public bool WatchStorageChanges { get; init; } = true;

    /// <summary>
    /// Delay used to coalesce repeated file-system notifications for the same payload path.
    /// </summary>
    public TimeSpan StorageChangeDebounce { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Buffer size (in bytes) used when streaming payloads to disk.
    /// Values less than or equal to zero fall back to <see cref="DefaultBufferSize"/>.
    /// </summary>
    public int FileWriteBufferSize { get; init; } = DefaultBufferSize;

    /// <summary>
    /// Default buffer size applied when <see cref="FileWriteBufferSize"/> is not specified.
    /// </summary>
    public const int DefaultBufferSize = 8 * 1024;

    internal int NormalizedBufferSize
    {
        get
        {
            var candidate = FileWriteBufferSize;
            return candidate <= 0 ? DefaultBufferSize : candidate;
        }
    }

    /// <summary>
    /// When true, repository initialization hydrates all cached envelopes into memory in parallel after seeding metadata.
    /// Set to false to skip warmup hydration for write-heavy scenarios.
    /// </summary>
    public bool HydrateOnInitialize { get; init; } = true;

    internal int NormalizedConcurrency
    {
        get
        {
            var candidate = MaxConcurrency;
            return candidate < 1 ? 1 : candidate;
        }
    }

    internal int NormalizedReadConcurrency
    {
        get
        {
            var candidate = MaxReadConcurrency;
            return candidate < 1 ? 1 : candidate;
        }
    }

    internal int NormalizedBulkWriteBatchSize
    {
        get
        {
            var candidate = BulkWriteBatchSize;
            return candidate < 1 ? 4096 : candidate;
        }
    }

    internal int NormalizedMaximumStoredObjectBytes
        => MaximumStoredObjectBytes <= 0 ? 256 * 1024 * 1024 : MaximumStoredObjectBytes;

    internal TimeSpan NormalizedWriteLockTimeout => WriteLockTimeout <= TimeSpan.Zero
        ? TimeSpan.FromSeconds(30)
        : WriteLockTimeout;

    internal TimeSpan NormalizedWriteLockRetryDelay => WriteLockRetryDelay <= TimeSpan.Zero
        ? TimeSpan.FromMilliseconds(50)
        : WriteLockRetryDelay;

    internal TimeSpan NormalizedStaleWriteLockTimeout => StaleWriteLockTimeout <= TimeSpan.Zero
        ? TimeSpan.FromMinutes(5)
        : StaleWriteLockTimeout;

    internal TimeSpan NormalizedStorageChangeDebounce => StorageChangeDebounce <= TimeSpan.Zero
        ? TimeSpan.FromMilliseconds(100)
        : StorageChangeDebounce;
}
