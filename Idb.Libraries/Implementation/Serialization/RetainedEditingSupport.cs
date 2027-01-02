// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Engine.Revisions;

/// <summary>Materializes opted-in edit buffers. The original object remains only in retained storage.</summary>
public sealed class RetainedEditingSupport<T> where T : class, IStoredContract<T>
{
    private readonly IObjectSerializer<T> _serializer;
    private readonly IEnvelopeLifecycle<T> _lifecycle;
    private readonly Func<string, byte[]>? _contextFactory;
    public RetainedEditingSupport(
        IObjectSerializer<T> serializer,
        IEnvelopeLifecycle<T> lifecycle,
        Func<string, byte[]>? contextFactory = null)
    { _serializer = serializer; _lifecycle = lifecycle; _contextFactory = contextFactory; }

    public async ValueTask<IRevisionEditSession<T>> BeginAsync(IRetainedPayloadLease lease, string location,
        Func<T, CancellationToken, ValueTask<T>> save, CancellationToken token)
    {
        byte[] snapshot;
        try { snapshot = await lease.ReadAsync(token).ConfigureAwait(false); }
        catch { lease.Dispose(); throw; }
        return BeginVerified(lease, location, save, snapshot);
    }

    internal IRevisionEditSession<T> BeginVerified(IRetainedPayloadLease lease, string location,
        Func<T, CancellationToken, ValueTask<T>> save, byte[] snapshot)
    {
        try
        {
            var working = Materialize(snapshot, lease.Key, location);
            var reference = new RetainedVersionReference(this, lease.Key, working.Envelope!.RevisionTimestampUtcMicroseconds, lease.RecordId);
            var binding = new EditBinding<T>(this, reference, lease, location,
                working.Envelope.VersionTag, working.Envelope.ImplementationTypeName);
            var envelope = new RuntimeEditEnvelope<T>(working.Envelope, binding);
            working = _lifecycle.Unwrap(envelope);
            return new Session(this, binding, working, save);
        }
        catch { lease.Dispose(); throw; }
    }

    internal T Materialize(byte[] bytes, string key, string location)
    {
        var envelope = _contextFactory is null
            ? _serializer.Deserialize(bytes)
            : ContextualObjectSerialization.Deserialize(_serializer, bytes, _contextFactory(key));
        if (envelope.EnvelopeCacheKey != key) throw new RetainedVersionUnavailableException("Retained bytes have a different entity identity.");
        envelope.Location = location;
        return _lifecycle.Unwrap(envelope);
    }

    internal async ValueTask<T> FreezeAsync(T value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var envelope = await _lifecycle.WrapAsync(value).ConfigureAwait(false);
        var payload = _contextFactory is null
            ? _serializer.Serialize(envelope)
            : ContextualObjectSerialization.Serialize(_serializer, envelope, _contextFactory(envelope.EnvelopeCacheKey));
        return Materialize(payload, envelope.EnvelopeCacheKey, envelope.Location!);
    }

    private sealed class Session(RetainedEditingSupport<T> owner, EditBinding<T> binding, T working,
        Func<T, CancellationToken, ValueTask<T>> save) : IRevisionEditSession<T>
    {
        private int _busy, _disposed, _completed;
        public T Working => working;
        public RetainedVersionReference OriginalVersion => binding.Reference;
        public long ExpectedRevision => binding.Reference.Revision;
        public bool IsCompleted => Volatile.Read(ref _completed) != 0;
        public async ValueTask<T> SaveAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw new InvalidOperationException("An edit session cannot save concurrently.");
            try
            {
                Check();
                using var use = binding.Lease.AcquireUse();
                var frozen = await owner.FreezeAsync(working, cancellationToken).ConfigureAwait(false);
                if (frozen.Envelope!.EnvelopeCacheKey != binding.Reference.Key
                    || frozen.Envelope.RevisionTimestampUtcMicroseconds != ExpectedRevision
                    || frozen.Envelope.Location != binding.Location
                    || frozen.Envelope.VersionTag != binding.VersionTag
                    || frozen.Envelope.ImplementationTypeName != binding.ImplementationTypeName)
                    throw new RetainedVersionUnavailableException("An editor cannot change the original identity, schema or expected revision.");
                var submission = new EditBinding<T>(owner, binding.Reference, binding.Lease, binding.Location,
                    binding.VersionTag, binding.ImplementationTypeName) { Use = use };
                frozen = owner._lifecycle.Unwrap(new RuntimeEditEnvelope<T>(frozen.Envelope, submission));
                var result = await save(frozen, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _completed, 1); binding.Lease.Dispose();
                return result;
            }
            finally { Volatile.Write(ref _busy, 0); }
        }
        public async ValueTask<T> ReadOriginalAsync(CancellationToken cancellationToken = default)
        { Check(); return owner.Materialize(await binding.Lease.ReadAsync(cancellationToken).ConfigureAwait(false), binding.Reference.Key, binding.Location); }
        public void Renew(TimeSpan duration) { Check(); binding.Lease.Renew(duration); }
        private void Check()
        { if (Volatile.Read(ref _disposed) != 0 || IsCompleted) throw new RetainedVersionUnavailableException("This edit session has completed or been disposed."); }
        public ValueTask DisposeAsync()
        { if (Interlocked.Exchange(ref _disposed, 1) == 0) binding.Lease.Dispose(); return ValueTask.CompletedTask; }
    }
}

internal sealed class EditBinding<T>(RetainedEditingSupport<T> owner, RetainedVersionReference reference,
    IRetainedPayloadLease lease, string location, string versionTag, string? implementationTypeName) where T : class, IStoredContract<T>
{
    internal readonly RetainedEditingSupport<T> Owner = owner;
    internal readonly RetainedVersionReference Reference = reference;
    internal readonly IRetainedPayloadLease Lease = lease;
    internal readonly string Location = location;
    internal readonly string VersionTag = versionTag;
    internal readonly string? ImplementationTypeName = implementationTypeName;
    internal IRetainedPayloadUse? Use;
}

internal interface IRuntimeEdit<T> : IWriteOutcome where T : class, IStoredContract<T>
{
    EditBinding<T>? Binding { get; }
}

/// <summary>Only opted-in envelopes allocate this runtime association. It is never serialized.</summary>
internal sealed class RuntimeEditEnvelope<T>(IObjectEnvelope<T> inner, EditBinding<T>? binding = null, bool noChange = false)
    : IObjectEnvelope<T>, IEncryptedFieldPresence, IRuntimeEdit<T>, IScalarWriteEnvelope where T : class, IStoredContract<T>
{
    // Repeated saves of an unchanged plain row should never have to allocate
    // an empty encrypted-field map just to check whether one is present.
    bool IEncryptedFieldPresence.HasEncryptedFieldValues => inner is IEncryptedFieldPresence fields
        ? fields.HasEncryptedFieldValues : inner.EncryptedFields is not { Count: 0 };
    bool IScalarWriteEnvelope.SupportsScalarWriteSnapshot => NoChange && Binding is null;
    public EditBinding<T>? Binding { get; } = binding;
    public bool NoChange { get; } = noChange;
    public string EnvelopeCacheKey { get => inner.EnvelopeCacheKey; set => inner.EnvelopeCacheKey = value; }
    public string VersionTag { get => inner.VersionTag; set => inner.VersionTag = value; }
    public long RevisionTimestampUtcMicroseconds { get => inner.RevisionTimestampUtcMicroseconds; set => inner.RevisionTimestampUtcMicroseconds = value; }
    public T? ObjectInstance { get => inner.ObjectInstance; set => inner.ObjectInstance = value; }
    public WeakReference<T>? ObjectInstanceWeakReference { get => inner.ObjectInstanceWeakReference; set => inner.ObjectInstanceWeakReference = value; }
    public string? ImplementationTypeName { get => inner.ImplementationTypeName; set => inner.ImplementationTypeName = value; }
    public bool CacheObjectInstance { get => inner.CacheObjectInstance; set => inner.CacheObjectInstance = value; }
    public IDictionary<string, EncryptedFieldValue> EncryptedFields { get => inner.EncryptedFields; set => inner.EncryptedFields = value; }
    public byte[]? ExtensionMetadata { get => inner.ExtensionMetadata; set => inner.ExtensionMetadata = value; }
    public string? Location { get => inner.Location; set => inner.Location = value; }
    public StorageObjectState State { get => inner.State; set => inner.State = value; }
}

internal interface IWriteOutcome
{
    bool NoChange { get; }
}

public static class EnvelopeWriteOutcome
{
    public static bool IsNoChange<T>(IObjectEnvelope<T>? envelope) where T : class, IStoredContract<T>
        => envelope is IWriteOutcome { NoChange: true };
}
