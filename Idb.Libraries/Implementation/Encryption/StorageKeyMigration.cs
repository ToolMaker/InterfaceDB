using Idb.Storage.Files;
using System.Security.Cryptography;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Serialization;
using MessagePack;

namespace Idb.Libraries.Implementation.Encryption;

internal interface IKeyMigrationCodec<T> : IContextualObjectSerializer<T> where T : class, IStoredContract<T>
{
    IRevisionObjectSerializer<T> PlainSerializer { get; }
}

// The binary codec can preserve unknown entity/extension bytes when changing the encrypted field map.
// Other codecs must prove they round-trip the original bytes before editing that map.
internal interface IFieldCiphertextEditor<T> where T : class, IStoredContract<T>
{
    IObjectEnvelope<T> ReadComplete(byte[] data);
    byte[] Edit(byte[] data, IDictionary<string, EncryptedFieldValue> fields, bool replace);
}

/// <summary>One authorized maintenance run. Source access exists only here and is never installed
/// on a repository. The pass authenticates and bounds all replacements before publishing the first.</summary>
internal sealed class StorageKeyMigration<T> where T : class, IStoredContract<T>
{
    private readonly IDbContractConfigDto<T> _contract;
    private readonly string _provider;
    private readonly IRevisionObjectSerializer<T> _plain;
    private readonly IFieldCiphertextEditor<T>? _editor;
    private readonly IScopedKeyEncryptor _target;
    private readonly string _activeId;
    private readonly byte[] _activeFingerprint;
    private readonly IContextualEncryptor? _source;
    private readonly int _maximumBytes;
    private readonly long? _clock;

    internal StorageKeyMigration(IDbContractConfigDto<T> contract, string provider, IObjectSerializer<T> serializer,
        IKeyProvider? previousKeys, int maximumBytes, long? clock = null)
    {
        if (serializer is not IKeyMigrationCodec<T> codec || codec.Encryptor is not IScopedKeyEncryptor target)
            throw new NotSupportedException("Key migration requires the repository's approved scoped encryption binding.");
        _contract = contract;
        _provider = provider;
        _plain = codec.PlainSerializer;
        _editor = _plain as IFieldCiphertextEditor<T>;
        _target = target;
        (_activeId, _activeFingerprint) = target.InspectActiveKey();
        _source = previousKeys is null ? null : new AesGcmEncryptor(previousKeys);
        _maximumBytes = maximumBytes;
        _clock = clock;
    }

    // Keep only fingerprints between passes. A large local store never needs a second copy in memory.
    internal async ValueTask<EncryptionRotationResult> RunAsync(
        IReadOnlyList<string> keys, Func<string, CancellationToken, ValueTask<byte[]>> read,
        Func<string, byte[], byte[], CancellationToken, ValueTask> replace,
        CancellationToken token, EncryptionKeyMigrationChecks? checks, long? maximumTotalBytes = null)
    {
        var validateAccessAsync = checks?.ValidateAccessAsync;
        token.ThrowIfCancellationRequested();
        if (validateAccessAsync is not null) await validateAccessAsync(token).ConfigureAwait(false);
        var work = new List<(string Key, byte[] Fingerprint)>();
        long total = 0;
        for (int i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            token.ThrowIfCancellationRequested();
            if (i != 0 && i % 256 == 0 && validateAccessAsync is not null)
                await validateAccessAsync(token).ConfigureAwait(false);
            var bytes = await read(key, token).ConfigureAwait(false);
            var result = ConvertPayload(key, bytes, allowPrevious: true, checks?.ValidateMetadata);
            total = checked(total + (result ?? bytes).LongLength);
            if (maximumTotalBytes is { } limit && total > limit)
                throw new InvalidDataException("Key migration would exceed the repository snapshot limit.");
            if (result is not null) work.Add((key, SHA256.HashData(bytes)));
        }

        foreach (var (key, fingerprint) in work)
        {
            token.ThrowIfCancellationRequested();
            var before = await read(key, token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(fingerprint, SHA256.HashData(before)))
                throw new InvalidDataException("A record changed during key migration. Reopen and reconcile the store.");
            var replacement = ConvertPayload(key, before, allowPrevious: true)
                ?? throw new CryptographicException("The active encryption key changed during migration.");
            if (validateAccessAsync is not null) await validateAccessAsync(token).ConfigureAwait(false);
            EnsureActive();
            token.ThrowIfCancellationRequested();
            await replace(key, before, replacement, token).ConfigureAwait(false);
            var persisted = await read(key, token).ConfigureAwait(false);
            if (!persisted.AsSpan().SequenceEqual(replacement) || ConvertPayload(key, persisted, allowPrevious: false) is not null)
                throw new InvalidDataException("The migrated record could not be verified. Reopen and reconcile the store.");
        }
        token.ThrowIfCancellationRequested();
        if (validateAccessAsync is not null) await validateAccessAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        EnsureActive();
        return new(keys.Count, work.Count, keys.Count - work.Count);
    }

    private void EnsureActive()
    {
        var current = _target.InspectActiveKey();
        if (current.Id != _activeId || !CryptographicOperations.FixedTimeEquals(current.Fingerprint, _activeFingerprint))
            throw new CryptographicException("The active encryption key changed during migration. Retry with a stable key ring.");
    }

    private EncryptionDecryptionResult Read(byte[] cipher, byte[] context, bool previousFormat)
    {
        if (previousFormat && _source is not null)
        {
            // Select only the original record/field context. Never retry a failed scoped
            // authentication with historical, contextless or another account's credentials.
            if (!AesGcmEncryptor.MatchesContext(cipher, context))
                throw new CryptographicException("The previous storage context does not match this record or field.");
            try { return _source.DecryptWithMetadata(cipher, context) with { UsesCurrentEncryption = false }; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                throw new CryptographicException("Unable to authenticate a record or field with the previous key provider.");
            }
        }
        return _target.DecryptWithMetadata(cipher, context);
    }

    private byte[] EncryptVerified(byte[] plain, byte[] context)
    {
        var output = _target.Encrypt(plain, context);
        var check = _target.DecryptWithMetadata(output, context);
        try
        {
            if (check.KeyId != _activeId || !check.UsesCurrentEncryption || !check.Plaintext.AsSpan().SequenceEqual(plain))
                throw new CryptographicException("The migrated ciphertext could not be verified.");
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(check.Plaintext); }
    }

    private byte[]? ConvertPayload(string key, byte[] bytes, bool allowPrevious,
        Action<long, ReadOnlyMemory<byte>>? validateMetadata = null)
    {
        BoundedStoredPayload.ValidateLength(bytes.Length, _maximumBytes);
        var context = StorageEncryptionContext.Create(_contract, _provider, key);
        // A whole-record write contains fields from the same binding. Never authorize the old
        // field reader for a scoped record, even during an interrupted upgrade.
        bool previousFormat = allowPrevious && _source is not null && AesGcmEncryptor.MatchesContext(bytes, context);
        var original = Read(bytes, context, previousFormat);
        byte[] plain = original.Plaintext;
        try
        {
            var envelope = _editor?.ReadComplete(plain) ?? _plain.Deserialize(plain);
            long revision = envelope.RevisionTimestampUtcMicroseconds;
            if (envelope.ObjectInstance is null || envelope.EnvelopeCacheKey != key
                || envelope.VersionTag != (_contract.ActiveVersion ?? "1.0.0") || revision < 0
                || (_clock is { } floor && (revision <= 0 || revision > floor)))
                throw new InvalidDataException("The physical key, contract version or stored revision is invalid.");

            validateMetadata?.Invoke(revision, envelope.ExtensionMetadata);
            var fields = envelope.EncryptedFields;
            var definitions = EncryptedStorageFieldProcessor<T>.DeclaredFields;
            if (fields.Count != definitions.Count)
                throw new InvalidDataException("The encrypted fields do not match the stored interface.");
            bool edited = false;
            Dictionary<string, byte[]>? priorFields = null;
            foreach (var definition in definitions)
            {
                if (!fields.TryGetValue(definition.Name, out var value) || value?.Ciphertext is not { Length: > 0 }
                    || value.ProfileName != definition.ProfileName
                    || !StoredRuntimeTypeAllowlist<T>.MatchesDeclaredType(value.PropertyTypeName, definition.TypeName)
                    || !Equals(definition.Property.GetValue(envelope.ObjectInstance),
                        definition.PropertyType.IsValueType ? Activator.CreateInstance(definition.PropertyType) : null))
                    throw new InvalidDataException("An encrypted field is missing or has incompatible metadata.");
                var fieldContext = StorageEncryptionContext.CreateField(context, definition.Name);
                var field = Read(value.Ciphertext, fieldContext, previousFormat);
                try
                {
                    var reader = new MessagePackReader(field.Plaintext);
                    _ = MessagePackSerializer.Deserialize(definition.PropertyType, ref reader,
                        MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData));
                    if (!reader.End) throw new InvalidDataException("Trailing bytes in an encrypted field.");
                    if (field.UsesCurrentEncryption && field.KeyId == _activeId) continue;
                    if (!edited)
                    {
                        if (_editor is not null) _editor.Edit(plain, fields, replace: false);
                        else priorFields = fields.ToDictionary(pair => pair.Key, pair => pair.Value.Ciphertext, StringComparer.Ordinal);
                        edited = true;
                    }
                    value.Ciphertext = EncryptVerified(field.Plaintext, fieldContext);
                }
                finally { CryptographicOperations.ZeroMemory(field.Plaintext); }
            }

            if (!edited && original.UsesCurrentEncryption && original.KeyId == _activeId) return null;
            if (edited)
            {
                plain = _editor?.Edit(plain, fields, replace: true) ?? _plain.Serialize(envelope);
                // Confirm the encoded fields and revision survived edits before the commit.
                var decoded = _editor?.ReadComplete(plain) ?? _plain.Deserialize(plain);
                if (decoded.EnvelopeCacheKey != key || decoded.VersionTag != envelope.VersionTag
                    || decoded.RevisionTimestampUtcMicroseconds != revision || decoded.EncryptedFields.Count != fields.Count
                    || fields.Any(pair => !decoded.EncryptedFields.TryGetValue(pair.Key, out var actual)
                        || actual.ProfileName != pair.Value.ProfileName || actual.PropertyTypeName != pair.Value.PropertyTypeName
                        || !actual.Ciphertext.AsSpan().SequenceEqual(pair.Value.Ciphertext)))
                    throw new InvalidDataException("The serializer did not preserve the migrated fields or revision.");
                if (priorFields is not null)
                {
                    // Rewind only the intentional edits on the decoded copy. This catches
                    // lossy codecs, including dropped application fields and extension data.
                    foreach (var prior in priorFields) decoded.EncryptedFields[prior.Key].Ciphertext = prior.Value;
                    CheckRoundTrip(decoded, original.Plaintext);
                }
            }
            var replacement = EncryptVerified(plain, context);
            BoundedStoredPayload.ValidateLength(replacement.Length, _maximumBytes);
            return replacement;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(original.Plaintext);
            if (!ReferenceEquals(plain, original.Plaintext)) CryptographicOperations.ZeroMemory(plain);
        }
    }

    private void CheckRoundTrip(IObjectEnvelope<T> envelope, byte[] expected)
    {
        var roundTrip = _plain.Serialize(envelope);
        try
        {
            if (!roundTrip.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("The serializer cannot rewrite encrypted fields without changing other data.");
        }
        finally { CryptographicOperations.ZeroMemory(roundTrip); }
    }
}
