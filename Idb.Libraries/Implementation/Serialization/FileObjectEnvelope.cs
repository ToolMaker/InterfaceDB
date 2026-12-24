using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Abstractions.Enums;
using MessagePack;

namespace Idb.Libraries.Implementation.Serialization;

/// <summary>
/// Concrete envelope that backs payload metadata with file-system information.
/// The cache key is supplied by the caller (typically via the scope's file-name factory)
/// so storage identity stays consistent across cache and disk. The factory receives both the
/// materialized contract instance and its storage location.
/// </summary>
public sealed class FileObjectEnvelope<TContract> : IObjectEnvelope<TContract>, IEnvelopeCacheState<TContract>, IEncryptedFieldPresence
    where TContract : class, IStoredContract<TContract>
{
    private long _commitOrder;
    long IEnvelopeRuntimeState.CommitOrder { get => Volatile.Read(ref _commitOrder); set => Volatile.Write(ref _commitOrder, value); }
    ICommittedEnvelopeSnapshot<TContract>? IEnvelopeCacheState<TContract>.CommittedSnapshot { get; set; }
    TContract? IEnvelopeCacheState<TContract>.CachedOwner { get; set; }

    public FileObjectEnvelope()
    {
    }

    public FileObjectEnvelope(IDbContractConfigDto<TContract> contractConfig)
    {
        VersionTag = contractConfig.ActiveVersion ?? throw new ArgumentNullException($"Activate version in config is not set.");
    }

    // The legacy typeless formatter can include non-public members. Keep the original
    // public property names as the sole persisted representation of these values.
    [IgnoreMember] private string _key = string.Empty;
    public required string EnvelopeCacheKey { get => _key; init => _key = value; }
    [IgnoreMember] string IObjectEnvelope<TContract>.EnvelopeCacheKey { get => _key; set => _key = value; }

    public required string VersionTag { get; set; }

    [IgnoreMember] private long _revision;
    public long RevisionTimestampUtcMicroseconds { get => _revision; init => _revision = value; }
    [IgnoreMember] long IObjectEnvelope<TContract>.RevisionTimestampUtcMicroseconds { get => _revision; set => _revision = value; }

    public TContract? ObjectInstance { get; set; }

    private WeakReference<TContract>? _weak;
    public WeakReference<TContract>? ObjectInstanceWeakReference
    {
        get => Volatile.Read(ref _weak);
        set => Volatile.Write(ref _weak, value);
    }

    void IEnvelopeCacheState<TContract>.RetireExpiredReference(WeakReference<TContract> observed)
        => Interlocked.CompareExchange(ref _weak, null, observed);

    public string? ImplementationTypeName { get; set; }

    public bool CacheObjectInstance { get; set; }

    private DeferredEncryptedFields _encryptedFields = new();
    bool IEncryptedFieldPresence.HasEncryptedFieldValues => _encryptedFields.HasValues;

    public IDictionary<string, EncryptedFieldValue> EncryptedFields
    {
        get => _encryptedFields.Value;
        set => _encryptedFields.Value = value;
    }

    public byte[]? ExtensionMetadata { get; set; }

    public string? Location { get; set; }

    public StorageObjectState State { get; set; }
}
