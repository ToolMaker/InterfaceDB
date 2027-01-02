// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Repositories.Adapters.Files;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Repositories;

// The TCP adapter may borrow a fresh proof only for a detached edit staged in this lease.
internal interface IStagedRecordEdit<T> where T : class, IStoredContract<T>
{
    bool IsStaged(T item);
}

/// <summary>Client-side object state only. Server encryption and persistence metadata are never
/// staged here. Preserve the ordinary repository's detached edits and strict conflict checks.</summary>
internal sealed class RecordViewLifecycle<T>(IDbContractConfigDto<T> contract, IEnvelopeStorageIdentityFactory<T> identity,
    StoredRuntimeTypeAllowlist<T> runtimeTypes, ITcpRecordSync<T>? sync) : IEnvelopeLifecycle<T>, IEnvelopeMetadataStager<T>, IStagedRecordEdit<T>
    where T : class, IStoredContract<T>
{
    private IObjectEnvelope<T> Create(T entity, string? key, long revision)
    {
        if (!runtimeTypes.Contains(entity.GetType()))
            throw new InvalidOperationException("Record implementation is outside the client allowlist.");
        StoredContractEnvelopeAccessor<T>.ValidateType(entity);
        return new FileObjectEnvelope<T>(contract)
        {
            EnvelopeCacheKey = key ?? "", VersionTag = contract.ActiveVersion!,
            ImplementationTypeName = entity.GetType().AssemblyQualifiedName,
            RevisionTimestampUtcMicroseconds = revision, ObjectInstance = entity,
            State = StorageObjectState.Active, Location = key
        };
    }

    public IObjectEnvelope<T> Stage(T detachedEntity, string? existingEnvelopeCacheKey, byte[]? extensionMetadata)
    {
        if (extensionMetadata is not null && sync is null)
            throw new NotSupportedException("Only the host manages extension metadata for record access.");
        RecordIdentityBindings<T>.RequireDetached(detachedEntity);
        var result = Create(detachedEntity, existingEnvelopeCacheKey, 0);
        if (sync is not null) result.ExtensionMetadata = sync.Write(sync.Read(extensionMetadata));
        _staged = result;
        StoredContractEnvelopeAccessor<T>.SetEnvelope(detachedEntity, result);
        return result;
    }

    // Each operation owns one lifecycle. Only the explicit single-object metadata save
    // uses Stage, and only that exact item and envelope may use the receipt or proof.
    private IObjectEnvelope<T>? _staged;
    public bool IsStaged(T item) => _staged is not null && ReferenceEquals(item, _staged.ObjectInstance)
        && ReferenceEquals(item.Envelope, _staged);

    public ValueTask<IObjectEnvelope<T>> WrapAsync(T entity)
    {
        var prior = entity.Envelope;
        if (prior is not null && (EnvelopeWriteCoordinator<T>.ImportedRevision(prior) != 0
            || EnvelopeWriteCoordinator<T>.IsMetadataOnly(prior)))
            throw new NotSupportedException("Record access supports ordinary revision advances only.");
        var copy = EncryptedStorageFieldProcessor<T>.CloneForStorage(entity);
        StoredContractEnvelopeAccessor<T>.SetEnvelope(copy, null);
        var next = Create(copy, prior?.EnvelopeCacheKey, prior?.RevisionTimestampUtcMicroseconds ?? 0);
        if (sync is not null)
        {
            var receipt = prior is not null && IsStaged(entity) ? sync.Read(prior.ExtensionMetadata) : default;
            next.ExtensionMetadata = sync.Write(receipt.OperationId == Guid.Empty
                ? receipt with { OperationId = Guid.NewGuid() } : receipt);
        }
        if (prior is not null) EnvelopeWriteCoordinator<T>.CopyCondition(prior, next);
        identity.InitEnvelope(next);
        if (!string.IsNullOrWhiteSpace(prior?.EnvelopeCacheKey) && next.EnvelopeCacheKey != prior.EnvelopeCacheKey)
            throw new InvalidOperationException("An update cannot change the record ID.");
        return ValueTask.FromResult(next);
    }

    public T Unwrap(IObjectEnvelope<T> envelope)
    {
        var entity = envelope.ObjectInstance ?? throw new InvalidDataException("A record needs an object.");
        if (!runtimeTypes.Contains(entity.GetType())) throw new InvalidDataException("Unknown record implementation.");
        StoredContractEnvelopeAccessor<T>.SetEnvelope(entity, envelope);
        return entity;
    }
}
