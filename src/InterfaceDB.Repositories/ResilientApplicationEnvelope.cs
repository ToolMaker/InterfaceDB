// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Resilient;

internal interface ILogicalStorageIdentity
{
    string OriginalStorageKey { get; }
}

/// <summary>
/// Identifies an application result inside the logical resilient repository without exposing
/// either endpoint's physical identity or synchronization metadata.
/// </summary>
internal sealed class ResilientApplicationEnvelope<TContract> : IObjectEnvelope<TContract>, ILogicalStorageIdentity, IWriteOutcome, IWriteEnvelopeSnapshot<TContract>, IEncryptedFieldPresence
    where TContract : class, IStoredContract<TContract>
{
    internal ResilientApplicationEnvelope(
        string storageKey,
        string versionTag,
        TContract objectInstance)
    {
        OriginalStorageKey = storageKey;
        EnvelopeCacheKey = storageKey;
        VersionTag = versionTag;
        ObjectInstance = objectInstance;
        ImplementationTypeName = objectInstance.GetType().AssemblyQualifiedName;
    }

    /// <summary>
    /// Retains the repository-issued logical identity even if application code edits the
    /// mutable compatibility properties exposed by <see cref="IObjectEnvelope{TContract}"/>.
    /// </summary>
    public string OriginalStorageKey { get; }
    public bool NoChange { get; init; }

    IObjectEnvelope<TContract> IWriteEnvelopeSnapshot<TContract>.CopyForWrite(TContract entity)
    {
        if (OriginalStorageKey != EnvelopeCacheKey || State != StorageObjectState.Active
            || ExtensionMetadata is not null || _encryptedFields.HasValues)
            throw new NotSupportedException("A queued application copy must retain its logical identity and metadata.");
        return new ResilientApplicationEnvelope<TContract>(OriginalStorageKey, VersionTag, entity)
            { RevisionTimestampUtcMicroseconds = RevisionTimestampUtcMicroseconds };
    }

    public string EnvelopeCacheKey { get; set; }

    public string VersionTag { get; set; }

    public long RevisionTimestampUtcMicroseconds { get; set; }

    public TContract? ObjectInstance { get; set; }

    public WeakReference<TContract>? ObjectInstanceWeakReference { get; set; }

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

    public StorageObjectState State { get; set; } = StorageObjectState.Active;
}
