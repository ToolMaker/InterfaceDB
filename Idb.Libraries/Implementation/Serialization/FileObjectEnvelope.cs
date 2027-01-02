// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Files;

/// <summary>
/// Concrete envelope that backs payload metadata with file-system information.
/// The cache key is supplied by the caller (typically via the scope's file-name factory)
/// so storage identity stays consistent across cache and disk. The factory receives both the
/// materialized contract instance and its storage location.
/// </summary>
public sealed class FileObjectEnvelope<TContract> : IObjectEnvelope<TContract>, IEnvelopeCacheState<TContract>, IChangeBindingSlot, IScalarWriteEnvelope, IEncryptedFieldPresence
    where TContract : class, IStoredContract<TContract>
{
    private long _commitOrder;
    long IEnvelopeRuntimeState.CommitOrder { get => Volatile.Read(ref _commitOrder); set => Volatile.Write(ref _commitOrder, value); }
    ICommittedEnvelopeSnapshot<TContract>? IEnvelopeCacheState<TContract>.CommittedSnapshot { get; set; }
    TContract? IEnvelopeCacheState<TContract>.CachedOwner { get; set; }
    ushort IEnvelopeCacheState<TContract>.PayloadChangeHint { get; set; }

    public FileObjectEnvelope()
    {
    }

    public FileObjectEnvelope(IDbContractConfigDto<TContract> contractConfig)
    {
        VersionTag = contractConfig.ActiveVersion ?? throw new ArgumentNullException($"Activate version in config is not set.");
    }

    // Keep backing fields separate from the public identity and revision properties.
    [IgnoreDataMember] private string _key = string.Empty;
    public required string EnvelopeCacheKey { get => _key; init => _key = value; }
    [IgnoreDataMember] string IObjectEnvelope<TContract>.EnvelopeCacheKey { get => _key; set => _key = value; }

    public required string VersionTag { get; set; }

    [IgnoreDataMember] private long _revision;
    public long RevisionTimestampUtcMicroseconds { get => _revision; init => _revision = value; }
    [IgnoreDataMember] long IObjectEnvelope<TContract>.RevisionTimestampUtcMicroseconds { get => _revision; set => _revision = value; }

    [NonSerialized, System.Runtime.Serialization.IgnoreDataMember]
    private EnvelopeInstance<TContract> _instance;
    IObjectBinding? IChangeBindingSlot.ChangeBinding { get => _instance.Binding; set => _instance.Binding = value; }
    public TContract? ObjectInstance { get => _instance.Value; set => _instance.Value = value; }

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
    bool IScalarWriteEnvelope.SupportsScalarWriteSnapshot => true;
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
