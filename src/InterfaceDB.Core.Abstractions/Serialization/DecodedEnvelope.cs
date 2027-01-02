// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Serialization;

// Only an envelope that owns the layout can create a second, independent shell.
// No serialized bytes or application instance are handed to the next reader.
internal interface IScalarEnvelopeCopy<T> where T : class, IStoredContract<T>
{
    IObjectEnvelope<T>? TryCopyShell();
}

internal sealed class DecodedEnvelope<TContract> : IObjectEnvelope<TContract>, IEnvelopeCacheState<TContract>, IChangeBindingSlot, IScalarWriteEnvelope, IEncryptedFieldPresence,
    IScalarEnvelopeCopy<TContract> where TContract : class, IStoredContract<TContract>
{
    IObjectEnvelope<TContract>? IScalarEnvelopeCopy<TContract>.TryCopyShell()
    {
        if (_encryptedFields.HasValues || _weak is not null
            || ((IEnvelopeCacheState<TContract>)this).CommittedSnapshot is not null
            || ((IEnvelopeCacheState<TContract>)this).CachedOwner is not null) return null;

        var copy = (DecodedEnvelope<TContract>)MemberwiseClone();
        copy._encryptedFields = new();
        // Synchronization and acknowledgements carry opaque bytes. Isolate
        // the template from the first reader and each subsequent reader.
        copy.ExtensionMetadata = ExtensionMetadata?.ToArray();
        copy._instance = default; // A shell must never transfer the source draft to the identity table.
        return copy;
    }

    private DeferredEncryptedFields _encryptedFields = new();
    bool IScalarWriteEnvelope.SupportsScalarWriteSnapshot => true;
    bool IEncryptedFieldPresence.HasEncryptedFieldValues => _encryptedFields.HasValues;
    private long _commitOrder;
    long IEnvelopeRuntimeState.CommitOrder { get => Volatile.Read(ref _commitOrder); set => Volatile.Write(ref _commitOrder, value); }
    ICommittedEnvelopeSnapshot<TContract>? IEnvelopeCacheState<TContract>.CommittedSnapshot { get; set; }
    TContract? IEnvelopeCacheState<TContract>.CachedOwner { get; set; }
    ushort IEnvelopeCacheState<TContract>.PayloadChangeHint { get; set; }
    public long RevisionTimestampUtcMicroseconds { get; set; }
    public string EnvelopeCacheKey { get; set; } = string.Empty;
    public string VersionTag { get; set; } = string.Empty;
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
    public IDictionary<string, EncryptedFieldValue> EncryptedFields
    {
        get => _encryptedFields.Value;
        set => _encryptedFields.Value = value;
    }
    public byte[]? ExtensionMetadata { get; set; }
    public string? Location { get; set; }
    public InterfaceDB.Contracts.StorageObjectState State { get; set; }
}
