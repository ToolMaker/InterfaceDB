// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Memory;

// A row owns immutable encoded bytes. No caller, subscriber or backing provider receives those bytes.
internal sealed class MemoryRecord<T>(string key, string group, long revision, ICommittedEnvelopeSnapshot<T> snapshot,
    StorageObjectCacheMode cacheMode) : IResidentRecord where T : class, IStoredContract<T>
{
    private T? _strong;
    private WeakReference<T>? _weak;
    public string Key => key;
    public int ByteLength => snapshot.ByteLength;
    public string Group => group;
    internal long Revision => revision;
    internal ICommittedEnvelopeSnapshot<T> Snapshot => snapshot;

    internal T Read(IScalarReadCopies<T>? copies = null, bool cache = true)
    {
        if (!cache || cacheMode == StorageObjectCacheMode.MetadataOnly) return snapshot.Materialize();

        var owner = Volatile.Read(ref _strong);
        T copy;
        if (owner is null && Volatile.Read(ref _weak)?.TryGetTarget(out owner) != true)
        {
            // The caller gets the decoded object. Only a separate, private copy
            // can be used as the template for subsequent reads of this revision.
            copy = snapshot.Materialize();
            owner = copies?.TryCopy(copy) ?? snapshot.Materialize();
            if (cacheMode == StorageObjectCacheMode.StrongObject) Volatile.Write(ref _strong, owner);
            else Volatile.Write(ref _weak, new WeakReference<T>(owner));
        }
        else copy = copies?.TryCopy(owner!) ?? snapshot.Materialize();

        CommittedCacheCopies<T>.KeepAlive(copy, owner!);
        return copy;
    }

    internal bool HasCachedObject => Volatile.Read(ref _strong) is not null
        || Volatile.Read(ref _weak)?.TryGetTarget(out _) == true;
}

internal sealed record MemoryChange<T>(string Key, long? PreviousRevision, MemoryRecord<T>? Record,
    ICommittedEnvelopeSnapshot<T>? BeforeMetadataChange = null, bool QuietImport = false)
    : IResidentChange<MemoryRecord<T>> where T : class, IStoredContract<T>
{
    internal bool IsOrdinarySave => Record is not null && !QuietImport && BeforeMetadataChange is null;
    internal long PendingBytes => (long)(Record?.Snapshot.ByteLength ?? 0)
        + (BeforeMetadataChange?.ByteLength ?? 0) + 2L * Key.Length;
}

// Serialization belongs to the registration, including its encryption policy and field context.
internal sealed class MemoryCodec<T>(IDbContractConfigDto<T> config, StoragePolicy policy,
    IEnvelopeLifecycle<T> lifecycle, IObjectSerializer<T> serializer, IEnvelopeStorageIdentityFactory<T> identity)
    where T : class, IStoredContract<T>
{
    private readonly string _locationPrefix = "memory://" + Guid.NewGuid().ToString("N") + "/";
    internal string Location(string key) => _locationPrefix + key;

    internal bool OwnsLocation(string? location, string key)
        => location is not null && location.StartsWith(_locationPrefix, StringComparison.Ordinal)
            && location.AsSpan(_locationPrefix.Length).SequenceEqual(key);
    internal string Version => config.ActiveVersion!;
    internal byte[] Context(string key) => serializer is IContextualObjectSerializer<T>
        ? StorageEncryptionContext.Create(config, "memory", key) : [];

    internal byte[] Serialize(IObjectEnvelope<T> envelope, byte[]? context = null)
    {
        var key = envelope.EnvelopeCacheKey;
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (envelope.VersionTag != Version || envelope.RevisionTimestampUtcMicroseconds <= 0)
            throw new InvalidDataException("A memory record must have the configured contract version and a positive revision.");
        return ContextualObjectSerialization.Serialize(serializer, envelope, context ?? Context(key));
    }

    internal MemoryRecord<T> Encode(IObjectEnvelope<T> envelope, string location, byte[]? prepared = null)
    {
        var key = envelope.EnvelopeCacheKey;
        var context = Context(key);
        var bytes = prepared ?? Serialize(envelope, context);
        if (bytes.Length == 0 || bytes.Length > policy.NormalizedMaximumStoredObjectBytes)
            throw new InvalidDataException("Memory record exceeds the configured payload size or has no content.");
        var snapshot = new CommittedEnvelopeSnapshot<T>(bytes, serializer, lifecycle, key, location, context);
        var group = identity.ObjectCardinality == StorageObjectCardinality.Multiple ? EnvelopeCacheKey.ToLogicalKey(key) : key;
        return new(key, group, envelope.RevisionTimestampUtcMicroseconds, snapshot,
            StorageObjectCachePolicy.ResolveObjectCacheMode(envelope, policy));
    }

    internal async ValueTask<MemoryRecord<T>> LoadAsync(T source)
    {
        var metadata = source.Envelope ?? throw new InvalidDataException("Backing record has no identity.");
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.EnvelopeCacheKey);
        if (metadata.RevisionTimestampUtcMicroseconds <= 0 || metadata.VersionTag != Version)
            throw new InvalidDataException("Migrate the backing record version and revision before loading memory.");
        // Rebind encrypted fields to this store. A backing store's ciphertext cannot be copied across contexts.
        var copy = Detach(source);
        var staged = EnvelopeWriteCoordinator<T>.CopyEnvelope(metadata, preserveEdit: false);
        var location = Location(metadata.EnvelopeCacheKey);
        staged.Location = location;
        staged.EncryptedFields = new Dictionary<string, EncryptedFieldValue>(StringComparer.Ordinal);
        StoredContractEnvelopeAccessor<T>.SetEnvelope(copy, staged);
        var envelope = await lifecycle.WrapAsync(copy).ConfigureAwait(false);
        if (envelope.EnvelopeCacheKey != metadata.EnvelopeCacheKey)
            throw new InvalidDataException("Memory identity factory changed a backing key.");
        return Encode(envelope, location);
    }

    internal static T Detach(T source)
    {
        var value = EncryptedStorageFieldProcessor<T>.CloneForStorage(source);
        StoredContractEnvelopeAccessor<T>.SetEnvelope(value, null);
        return value;
    }

    internal bool Matches(MemoryRecord<T> record, T actual)
    {
        var other = actual.Envelope!;
        if (other.RevisionTimestampUtcMicroseconds != record.Revision || other.VersionTag != Version)
            return false;
        var expected = record.Read(cache: false);
        if (ContractInstance<T>.Implementation(expected).GetType() !=
            ContractInstance<T>.Implementation(actual).GetType()) return false;
        if (!(expected.Envelope!.ExtensionMetadata ?? []).AsSpan().SequenceEqual(other.ExtensionMetadata ?? [])) return false;
        var logical = serializer is IKeyMigrationCodec<T> encrypted ? encrypted.PlainSerializer : serializer;
        if (logical is IContextualObjectSerializer<T>)
            throw new NotSupportedException("Checking multiple stores requires a deterministic logical serializer.");
        byte[] Canonical(T value)
        {
            var plain = Detach(value);
            var comparison = new FileObjectEnvelope<T>
            {
                EnvelopeCacheKey = record.Key, VersionTag = Version, ObjectInstance = plain,
                ImplementationTypeName = plain.GetType().AssemblyQualifiedName,
                RevisionTimestampUtcMicroseconds = record.Revision, ExtensionMetadata = other.ExtensionMetadata?.ToArray()
            };
            return logical is ICanonicalObjectSerializer<T> canonical
                ? canonical.SerializeCanonical(comparison) : logical.Serialize(comparison);
        }
        var left = Canonical(expected);
        try
        {
            var right = Canonical(actual);
            try { return left.AsSpan().SequenceEqual(right); }
            finally { CryptographicOperations.ZeroMemory(right); }
        }
        finally { CryptographicOperations.ZeroMemory(left); }
    }
}
