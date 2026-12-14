using System.Security.Cryptography;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Encryption.Options;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Serialization;
using MessagePack;

namespace Idb.Libraries.Implementation.Maintenance;

/// <summary>Classification never includes customer values, key identifiers or exception messages.</summary>
public enum LegacyRecordStatus
{
    Current, ConversionRequired, InvalidPayload, WrongIdentity, AuthenticationFailed,
    MissingKeyProvider, UnapprovedImplementation, InvalidEncryptedField, Unreadable, OverLimit
}

public sealed record LegacyRecordReport(
    string KeySha256, string? SourceSha256, int SourceBytes, int? EncryptionVersion,
    bool Typeless, int ContextlessFields, long? Revision, LegacyRecordStatus Status)
{
    public bool Accepted => Status is LegacyRecordStatus.Current or LegacyRecordStatus.ConversionRequired;
}

public sealed record LegacyStoreInventory(
    string InventorySha256, IReadOnlyList<LegacyRecordReport> Records, long ClockFloor)
{
    public bool CanConvert => Records.All(static row => row.Accepted);
}

public sealed record LegacyStoreConversion(
    LegacyStoreInventory Inventory, int Converted, int Unchanged, int Verified, string DestinationRoot);

internal sealed class LegacyRecordConverter<T> where T : class, IStoredContract<T>
{
    private readonly IDbContractConfigDto<T> _configuration;
    private readonly string _provider;
    private readonly string _version;
    private readonly StoredRuntimeTypeAllowlist<T> _implementations;
    private readonly int _maximumBytes;
    private readonly IRevisionObjectSerializer<T> _serializer;
    private readonly BinaryObjectSerializer<T>? _binary;
    private readonly LegacyMessagePackReader<T>? _reader;
    private readonly IContextualEncryptor? _import;
    private readonly IContextualEncryptor? _strict;
    private readonly bool _allowPlaintextInput;

    internal LegacyRecordConverter(IDbContractConfigDto<T> configuration, string provider, string version,
        StoredRuntimeTypeAllowlist<T> implementations, IKeyProvider? keys, string? legacyKeyId, bool allowPlaintextInput,
        int maximumBytes, IRevisionObjectSerializer<T>? typedSerializer)
    {
        _configuration = configuration;
        _provider = provider;
        _version = version;
        _maximumBytes = maximumBytes;
        _implementations = implementations;
        if (typedSerializer is null)
        {
            _binary = new(maximumPayloadBytes: maximumBytes, runtimeTypeAllowlist: implementations);
            _reader = new(implementations, _binary);
            _serializer = _binary;
        }
        else _serializer = typedSerializer;
        _allowPlaintextInput = allowPlaintextInput;
        if (keys is null) return;
        _import = new AesGcmEncryptor(keys, new AesGcmEncryptorOptions
        {
            LegacyKeyId = legacyKeyId, AllowContextlessPayloadMigration = true
        });
        _strict = new AesGcmEncryptor(keys);
    }

    internal (LegacyRecordReport Report, byte[]? Output) Process(
        string key, string keyHash, byte[] bytes, bool convert, bool strictRead = false)
    {
        var digest = RecordFingerprints.Digest(bytes);
        var encrypted = bytes.AsSpan().StartsWith("IDBE"u8);
        int? frame = encrypted && bytes.Length > 4 ? bytes[4] : null;
        var typeless = false;
        int fields = 0;
        long? revision = null;
        LegacyRecordReport Report(LegacyRecordStatus status)
            => new(keyHash, digest, bytes.Length, frame, typeless, fields, revision, status);
        try
        {
            if (bytes.Length > _maximumBytes) return (Report(LegacyRecordStatus.OverLimit), null);
            if ((encrypted || EncryptedStorageFieldProcessor<T>.RequiresEncryption) && _strict is null)
                return (Report(LegacyRecordStatus.MissingKeyProvider), null);
            if (!encrypted && _strict is not null && (strictRead || !_allowPlaintextInput))
                return (Report(LegacyRecordStatus.AuthenticationFailed), null);

            var context = StorageEncryptionContext.Create(_configuration, _provider, key);
            var reader = strictRead ? _strict : _import;
            var plain = encrypted ? reader!.Decrypt(bytes, context) : bytes;
            typeless = _binary is not null && !plain.AsSpan().StartsWith("IDB"u8);
            if (strictRead && typeless) return (Report(LegacyRecordStatus.InvalidPayload), null);
            var envelope = typeless ? _reader!.Read(plain) :
                _binary?.DeserializeComplete(plain) ?? _serializer.Deserialize(plain);
            if (envelope.ObjectInstance is null || !_implementations.Contains(envelope.ObjectInstance.GetType()))
                return (Report(LegacyRecordStatus.UnapprovedImplementation), null);
            revision = envelope.RevisionTimestampUtcMicroseconds;
            if (envelope.EnvelopeCacheKey != key || envelope.VersionTag != _version)
                return (Report(LegacyRecordStatus.WrongIdentity), null);

            var declared = EncryptedStorageFieldProcessor<T>.DeclaredFields;
            if (declared.Count != envelope.EncryptedFields.Count)
                return (Report(LegacyRecordStatus.InvalidEncryptedField), null);
            foreach (var field in declared)
            {
                if (!envelope.EncryptedFields.TryGetValue(field.Name, out var value)
                    || value?.Ciphertext is not { Length: > 4 } cipher || !cipher.AsSpan().StartsWith("IDBE"u8)
                    || value.ProfileName != field.ProfileName
                    || !StoredRuntimeTypeAllowlist<T>.MatchesDeclaredType(value.PropertyTypeName, field.TypeName)
                    || !Equals(field.Property.GetValue(envelope.ObjectInstance),
                        field.PropertyType.IsValueType ? Activator.CreateInstance(field.PropertyType) : null))
                    return (Report(LegacyRecordStatus.InvalidEncryptedField), null);
                var fieldContext = StorageEncryptionContext.CreateField(context, field.Name);
                var fieldBytes = reader!.Decrypt(cipher, fieldContext);
                try
                {
                    var fieldReader = new MessagePackReader(fieldBytes);
                    _ = MessagePackSerializer.Deserialize(field.PropertyType, ref fieldReader,
                        MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData));
                    if (!fieldReader.End) return (Report(LegacyRecordStatus.InvalidEncryptedField), null);
                    if (cipher[4] == 3) continue;
                    if (fields == 0 && !typeless)
                    {
                        // Refuse a lossy schema conversion before replacing any field.
                        if (_binary is not null)
                            _binary.ReplaceEncryptedFields(plain, envelope.EncryptedFields, replace: false);
                        else if (!_serializer.Serialize(envelope).AsSpan().SequenceEqual(plain))
                            return (Report(LegacyRecordStatus.InvalidPayload), null);
                    }
                    fields++;
                    if (convert) value.Ciphertext = _strict!.Encrypt(fieldBytes, fieldContext);
                }
                finally { CryptographicOperations.ZeroMemory(fieldBytes); }
            }

            var needed = typeless || fields > 0 || (_strict is not null && frame != 3);
            if (!needed) return (Report(LegacyRecordStatus.Current), bytes);
            if (!convert) return (Report(LegacyRecordStatus.ConversionRequired), null);

            // A frame-only change leaves every byte of the original serialization intact.
            var decoded = fields == 0 && !typeless ? plain :
                _binary is not null && !typeless ? _binary.ReplaceEncryptedFields(plain, envelope.EncryptedFields, replace: true) :
                _serializer.Serialize(envelope);
            var output = _strict is null ? decoded : _strict.Encrypt(decoded, context);
            if (output.Length > _maximumBytes) return (Report(LegacyRecordStatus.OverLimit), null);
            return (Report(LegacyRecordStatus.ConversionRequired), output);
        }
        catch (UnapprovedImplementationException) { return (Report(LegacyRecordStatus.UnapprovedImplementation), null); }
        catch (CryptographicException) { return (Report(LegacyRecordStatus.AuthenticationFailed), null); }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return (Report(LegacyRecordStatus.InvalidPayload), null);
        }
    }
}
