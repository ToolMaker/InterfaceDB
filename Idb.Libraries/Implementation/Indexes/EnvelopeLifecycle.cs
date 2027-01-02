// Copyright (c) 2025-2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using InterfaceDB.Contracts;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Envelopes;

// Parallel reads alone do not imply that it is safe to bypass Unwrap. A custom
// lifecycle may transform values even when it is entirely thread-safe.
internal interface IPlainEnvelopeLifecycle
{
    bool SupportsDirectValues { get; }
    bool SupportsRevisionComparison { get; }
}

/// <summary>
/// Provides helper methods to wrap and unwrap contracts into envelopes while avoiding circular references.
/// </summary>
public class EnvelopeLifecycle<TContract> :
    IEnvelopeLifecycle<TContract>,
    IParallelEnvelopeLifecycle, IPlainEnvelopeLifecycle,
    IEnvelopeMetadataStager<TContract>, IEnvelopeFieldBinding<TContract>, IStagedEnvelopeLifecycle<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly Func<IObjectEnvelope<TContract>> _envelopeFactory;
    private readonly IEnvelopeStorageIdentityFactory<TContract> _storageIdentityFactory;
    private readonly EncryptedStorageFieldProcessor<TContract> _encryptedFieldProcessor;

    private bool DirectValues => GetType() == typeof(EnvelopeLifecycle<TContract>) && !EncryptedStorageFieldProcessor<TContract>.DeclaresFields;
    bool IPlainEnvelopeLifecycle.SupportsDirectValues => DirectValues;
    // Comparing complete encoded records does not bypass the lazy field lifecycle.
    bool IPlainEnvelopeLifecycle.SupportsRevisionComparison => GetType() == typeof(EnvelopeLifecycle<TContract>)
        && !EncryptedStorageFieldProcessor<TContract>.RequiresEncryption;
    bool IParallelEnvelopeLifecycle.SupportsParallelReads => DirectValues;

    public EnvelopeLifecycle(
        Func<IObjectEnvelope<TContract>> envelopeFactory,
        IEnvelopeStorageIdentityFactory<TContract> storageIdentityFactory,
        IEncryptor encryptor) : this(envelopeFactory, storageIdentityFactory, encryptor, null) { }

    public EnvelopeLifecycle(Func<IObjectEnvelope<TContract>> envelopeFactory,
        IEnvelopeStorageIdentityFactory<TContract> storageIdentityFactory, IEncryptor encryptor,
        Func<string, byte[]>? fieldContextFactory, IFieldValueCodec? fieldValues = null)
        : this(envelopeFactory, storageIdentityFactory, encryptor, fieldContextFactory, fieldValues, null) { }

    public EnvelopeLifecycle(Func<IObjectEnvelope<TContract>> envelopeFactory,
        IEnvelopeStorageIdentityFactory<TContract> storageIdentityFactory, IEncryptor encryptor,
        Func<string, byte[]>? fieldContextFactory, IFieldValueCodec? fieldValues, StorageCompressionOptions? compression)
    {
        _envelopeFactory = envelopeFactory ?? throw new ArgumentNullException(nameof(envelopeFactory));
        _storageIdentityFactory = storageIdentityFactory ?? throw new ArgumentNullException(nameof(storageIdentityFactory));
        _encryptedFieldProcessor = new EncryptedStorageFieldProcessor<TContract>(encryptor,
            fieldContextFactory, fieldValues, compression);
    }

    IObjectEnvelope<TContract> IEnvelopeMetadataStager<TContract>.Stage(
        TContract detachedEntity,
        string? existingEnvelopeCacheKey,
        byte[]? extensionMetadata)
    {
        ArgumentNullException.ThrowIfNull(detachedEntity);
        if (extensionMetadata?.Length > EnvelopeExtensionMetadataLimits.MaximumByteLength)
        {
            throw new ArgumentException(
                $"Envelope extension metadata cannot exceed {EnvelopeExtensionMetadataLimits.MaximumByteLength} bytes.",
                nameof(extensionMetadata));
        }

        if (detachedEntity.Envelope is not null)
        {
            throw new InvalidOperationException(
                "Metadata-aware saves require a detached entity without an envelope.");
        }

        if (existingEnvelopeCacheKey is not null
            && string.IsNullOrWhiteSpace(existingEnvelopeCacheKey))
        {
            throw new ArgumentException(
                "An existing envelope cache key cannot be empty or whitespace.",
                nameof(existingEnvelopeCacheKey));
        }

        var envelope = _envelopeFactory()
            ?? throw new InvalidOperationException("Envelope factory returned null.");
        envelope.EnvelopeCacheKey = existingEnvelopeCacheKey ?? string.Empty;
        // Provider locators are always rebuilt by the configured identity factory. Callers can
        // identify an existing object by its opaque cache key but cannot supply a storage path.
        envelope.Location = null;
        envelope.ExtensionMetadata = extensionMetadata?.ToArray();
        StoredContractEnvelopeAccessor<TContract>.SetEnvelope(detachedEntity, envelope);
        return envelope;
    }

    public ValueTask<IObjectEnvelope<TContract>> WrapAsync(TContract entity)
    {
        var envelope = Stage(entity);
        Seal(envelope);
        return ValueTask.FromResult(envelope);
    }

    IObjectEnvelope<TContract> IStagedEnvelopeLifecycle<TContract>.Stage(TContract entity) => Stage(entity);
    void IStagedEnvelopeLifecycle<TContract>.Seal(IObjectEnvelope<TContract> envelope) => Seal(envelope);

    private void Seal(IObjectEnvelope<TContract> envelope)
        => envelope.ObjectInstance = _encryptedFieldProcessor.PrepareForStorage(envelope.ObjectInstance!, envelope);

    private IObjectEnvelope<TContract> Stage(TContract entity)
    {
        if (entity is null)
        {
            throw new ArgumentNullException(nameof(entity));
        }

        IObjectEnvelope<TContract> wrappedEnvelope;

        if (entity.Envelope == null)
        {
            wrappedEnvelope = _envelopeFactory()
                ?? throw new InvalidOperationException("Envelope factory returned null.");
        }
        else
        {
            wrappedEnvelope = EnvelopeWriteCoordinator<TContract>.CopyEnvelope(entity.Envelope);
            EnvelopeWriteCoordinator<TContract>.CopyCondition(entity.Envelope, wrappedEnvelope);
        }

        if (wrappedEnvelope.ExtensionMetadata?.Length > EnvelopeExtensionMetadataLimits.MaximumByteLength)
        {
            throw new InvalidOperationException(
                $"Envelope extension metadata cannot exceed {EnvelopeExtensionMetadataLimits.MaximumByteLength} bytes.");
        }

        // Identity factories may depend on logical field values. Bind only after initial identity is known;
        // providers finalize Multiple-cardinality keys before the write coordinator's final binding.
        wrappedEnvelope.ObjectInstance = EncryptedStorageFieldProcessor<TContract>.Stage(entity, wrappedEnvelope);
        _storageIdentityFactory.InitEnvelope(wrappedEnvelope);
        return wrappedEnvelope;
    }

    public void BindFields(IObjectEnvelope<TContract> envelope) => _encryptedFieldProcessor.BindFields(envelope);

    public TContract Unwrap(IObjectEnvelope<TContract> envelope)
    {
        if (envelope is null)
        {
            throw new ArgumentNullException(nameof(envelope));
        }

        if (envelope.ExtensionMetadata?.Length > EnvelopeExtensionMetadataLimits.MaximumByteLength)
        {
            throw new InvalidDataException(
                $"Stored envelope extension metadata exceeds the {EnvelopeExtensionMetadataLimits.MaximumByteLength}-byte limit.");
        }

        var entity = envelope.ObjectInstance
            ?? throw new InvalidOperationException("Envelope does not contain an object instance.");

        StoredContractEnvelopeAccessor<TContract>.SetEnvelope(entity, envelope);
        var contract = _encryptedFieldProcessor.WrapForRead(entity, envelope);
        envelope.ObjectInstance = contract;
        return contract;
    }

    //private IObjectEnvelope<TContract, string> CreateEnvelope(
    //string file,
    //byte[] payload,
    //string? versionOverride = null)
    //{
    //    var version = !string.IsNullOrWhiteSpace(versionOverride)
    //        ? versionOverride!
    //        : _contractConfig.ActiveVersion ?? "1.0.0";
    //    var envalope = _serviceProvider.GetService<IObjectEnvelope<TContract, string>>();
    //    envalope.Location = file;
    //    envalope.VersionTag = version;

    //    return envalope;
    //}
}

internal static class StoredContractEnvelopeAccessor<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private static readonly ConcurrentDictionary<Type, Action<object, IObjectEnvelope<TContract>?>> Setters = new();

    internal static void ValidateType(TContract entity)
    {
        if (entity is not EncryptedStorageDispatchProxy<TContract>)
            _ = Setters.GetOrAdd(entity.GetType(), CreateSetter);
    }

    internal static void SetEnvelope(TContract entity, IObjectEnvelope<TContract>? envelope)
    {
        if (entity is null)
        {
            throw new ArgumentNullException(nameof(entity));
        }

        if (entity is EncryptedStorageDispatchProxy<TContract>)
        {
            return;
        }

        var setter = Setters.GetOrAdd(entity.GetType(), CreateSetter);
        setter(entity, envelope);
    }

    private static Action<object, IObjectEnvelope<TContract>?> CreateSetter(Type runtimeType)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var envelopeType = typeof(IObjectEnvelope<TContract>);

        var candidates = runtimeType
            .GetProperties(flags)
            .Where(property => property.PropertyType == envelopeType && property.GetSetMethod(nonPublic: true) is not null)
            .ToArray();

        var propertyInfo = candidates.FirstOrDefault(property => string.Equals(property.Name, "Envelope", StringComparison.Ordinal))
            ?? candidates.SingleOrDefault();

        if (propertyInfo is null)
        {
            throw new InvalidOperationException(
                $"Type '{runtimeType.FullName}' must expose a settable '{envelopeType.Name}' property. " +
                "Use 'public IObjectEnvelope<TContract>? Envelope { get; private set; }' or an equivalent non-public setter.");
        }

        var setter = propertyInfo.GetSetMethod(nonPublic: true)
            ?? throw new InvalidOperationException(
                $"Type '{runtimeType.FullName}' must expose a setter for '{propertyInfo.Name}'.");

        var instanceParameter = Expression.Parameter(typeof(object), "instance");
        var valueParameter = Expression.Parameter(envelopeType, "value");
        var call = Expression.Call(
            Expression.Convert(instanceParameter, runtimeType),
            setter,
            valueParameter);

        var assign = Expression
            .Lambda<Action<object, IObjectEnvelope<TContract>?>>(call, instanceParameter, valueParameter)
            .Compile(preferInterpretation: !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported);
        return StoredContractChangeTracking.ProtectReplacement<TContract>(runtimeType, assign);
    }
}
