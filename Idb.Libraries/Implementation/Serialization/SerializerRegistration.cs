// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization.Binary;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InterfaceDB.Serialization;

/// <summary>The composition root for the built-in provider. Explicit keyed registrations take priority.</summary>
internal static class SerializerRegistration
{
    // These schemas have their own format versions. The envelope selected by a caller
    // must never silently change wire framing, checkpoints or synchronization records.
    internal static IBinarySequenceCodec Sequences => BinarySequenceCodec.Instance;
    internal static IBoundedValueWriterFactory FrameWriters => BinarySequenceCodec.Instance;
    internal static ISerializedMemberPolicy DefaultMembers => BinaryValueCodec.Instance;
    internal static IFieldValueCodec DefaultFieldValues => BinaryValueCodec.Instance;

    internal static StoragePolicy WithCompression(IServiceProvider services, object? key, StoragePolicy policy)
    {
        var options = policy.StringCompression;
        if (options?.Compressor is not null) return policy;
        var provider = services.GetKeyedService<IStorageCompressor>(key) ?? services.GetService<IStorageCompressor>();
        return provider is null ? policy : policy with { StringCompression = (options ?? new()) with { Compressor = provider } };
    }

    internal static IFieldValueCodec FieldsFor<T>(IServiceProvider services, object? key) where T : class, IStoredContract<T>
        => EncryptedStorageFieldProcessor<T>.DeclaresFields
            ? FieldsFor<T>(services.GetRequiredKeyedService<IObjectSerializer<T>>(key))
            : DefaultFieldValues;

    internal static IFieldValueCodec FieldsFor<T>(IObjectSerializer<T> serializer) where T : class, IStoredContract<T>
    {
        if (EncryptedStorageFieldProcessor<T>.HasRawStrings &&
            serializer is not IStorageFieldTableSerializer { SupportsStorageFieldTable: true })
            throw new NotSupportedException(
                "Compressed storage strings require an envelope serializer that implements IStorageFieldTableSerializer.");
        return Fields(serializer);
    }

    // The stored field format predates independent envelope providers. Preserve that format unless
    // an implementation explicitly supplies a field codec, including during key and schema migrations.
    internal static IFieldValueCodec Fields(object? provider) =>
        (provider as IFieldValueCodecProvider)?.FieldValues ?? DefaultFieldValues;

    internal static void Add<T>(IServiceCollection services, object key, StoredRuntimeTypeAllowlist<T>? runtimeTypes = null,
        bool retainIndexValues = false) where T : class, IStoredContract<T>
    {
        services.TryAddKeyedSingleton(key, (_, _) => runtimeTypes ?? StoredRuntimeTypeAllowlist<T>.Default);
        services.TryAddKeyedSingleton(key, (sp, k) => new BinaryObjectSerializer<T>(
            sp.GetRequiredKeyedService<StoragePolicy>(k).NormalizedMaximumStoredObjectBytes,
            sp.GetRequiredKeyedService<StoredRuntimeTypeAllowlist<T>>(k)) { SupportsRetainedIndexValues = retainIndexValues });
        services.TryAddKeyedSingleton<IObjectSerializer<T>>(key, (sp, k) =>
            Protect(sp.GetRequiredKeyedService<BinaryObjectSerializer<T>>(k), sp.GetRequiredKeyedService<IEncryptor>(k)));
        services.TryAddKeyedSingleton<IScalarReadCopies<T>>(key, (sp, k) =>
            new ScalarReadCopies<T>(sp.GetRequiredKeyedService<StoredRuntimeTypeAllowlist<T>>(k).RuntimeTypes,
                sp.GetRequiredKeyedService<IObjectSerializer<T>>(k) as IScalarSnapshotPolicy));
        services.TryAddKeyedSingleton<IScalarSnapshotCache<T>>(key, (sp, k) =>
            new ScalarSnapshotCache<T>(sp.GetRequiredKeyedService<IScalarReadCopies<T>>(k),
                sp.GetRequiredKeyedService<StoragePolicy>(k).ScalarSnapshotBudgetBytes));
    }

    // Only the registration can opt in. An attribute or an individual envelope
    // requesting retention must never turn on reuse for a weak/metadata policy.
    internal static IScalarSnapshotCache<T>? CacheCopies<T>(IServiceProvider services, object? key)
        where T : class, IStoredContract<T>
    {
        if (services.GetRequiredKeyedService<StoragePolicy>(key) is not
                { ScalarSnapshotBudgetBytes: > 0, ObjectCacheMode: StorageObjectCacheMode.StrongObject }
            || services.GetRequiredKeyedService<IEncryptor>(key) is not { IsPassthrough: true }
            || services.GetRequiredKeyedService<IObjectSerializer<T>>(key) is not
                (IScalarSnapshotPolicy and IParallelEnvelopeDecoder { SupportsParallelReads: true }
                 and not IContextualObjectSerializer<T> and not IRotationAwareObjectSerializer<T>))
            return null;

        // The built-in lifecycle disables parallel reads on protected fields.
        var lifecycle = services.GetRequiredKeyedService<IEnvelopeLifecycle<T>>(key);
        return lifecycle.GetType() == typeof(EnvelopeLifecycle<T>)
            && lifecycle is IParallelEnvelopeLifecycle { SupportsParallelReads: true }
                ? services.GetRequiredKeyedService<IScalarSnapshotCache<T>>(key) : null;
    }

    internal static void AddDefaultAlias<T>(IServiceCollection services, object key) where T : class, IStoredContract<T>
        => services.TryAddSingleton(sp => sp.GetRequiredKeyedService<BinaryObjectSerializer<T>>(key));

    internal static IObjectSerializer<T> Create<T>(int maximumPayloadBytes, StoredRuntimeTypeAllowlist<T>? types, IEncryptor encryptor)
        where T : class, IStoredContract<T>
        => Protect(new BinaryObjectSerializer<T>(maximumPayloadBytes, types), encryptor);

    private static IObjectSerializer<T> Protect<T>(IBoundedRevisionObjectSerializer<T> serializer, IEncryptor encryptor)
        where T : class, IStoredContract<T>
        => encryptor is { IsPassthrough: true } ? serializer : new EncryptingObjectSerializer<T>(serializer, encryptor);
}
