using Idb.Storage.Files;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Extensions;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Encryption;

/// <summary>
/// Re-encrypts all file payloads directly to the active key under an exclusive storage scope.
/// </summary>
public sealed class FileSystemEncryptionRotationOperation<TContract> :
    IEncryptionRotationOperation<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly IDbContractConfigDto<TContract> _contractConfig;
    private readonly IEncryptor _encryptor;
    private readonly IFileWriteCoordinator _fileWriteCoordinator;
    private readonly StoragePolicy _storagePolicy;

    public FileSystemEncryptionRotationOperation(
        IDbContractConfigDto<TContract> contractConfig,
        IEncryptor encryptor,
        IFileWriteCoordinator fileWriteCoordinator,
        StoragePolicy? storagePolicy = null)
    {
        _contractConfig = contractConfig ?? throw new ArgumentNullException(nameof(contractConfig));
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        _fileWriteCoordinator = fileWriteCoordinator ?? throw new ArgumentNullException(nameof(fileWriteCoordinator));
        _storagePolicy = storagePolicy ?? contractConfig.StoragePolicy ?? StoragePolicy.Default;
    }

    public async ValueTask<EncryptionRotationResult> RotateAllAsync(
        CancellationToken cancellationToken = default)
    {
        if (_encryptor is not IRotatingEncryptor rotatingEncryptor)
        {
            throw new NotSupportedException(
                "The configured encryptor does not support historical-key rotation.");
        }

        if (string.IsNullOrWhiteSpace(_contractConfig.DataRoot))
        {
            throw new InvalidOperationException("Contract configuration must supply a DataRoot directory.");
        }

        var storageRoot = Path.GetFullPath(_contractConfig.DataRoot);
        if (!Directory.Exists(storageRoot))
        {
            return new EncryptionRotationResult(0, 0, 0);
        }

        var extension = _contractConfig.FileExtension.NormalizeExtension();
        await using var rotationScope = await _fileWriteCoordinator
            .AcquireMigrationScopeAsync(cancellationToken)
            .ConfigureAwait(false);
        await _fileWriteCoordinator
            .DrainPendingWritesAsync(storageRoot, extension, cancellationToken)
            .ConfigureAwait(false);

        var files = Directory
            .EnumerateFiles(storageRoot, "*", SearchOption.AllDirectories)
            .Where(path => !Idb.Libraries.Implementation.Serialization.RetainedHistoryNamespace.ContainsRelative(Path.GetRelativePath(storageRoot, path)) && string.Equals(
                Path.GetExtension(path),
                extension,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var protection = RecordProtection<TContract>.For(_contractConfig, "file", _storagePolicy);
        if (protection is not null && (_fileWriteCoordinator as IProtectedFileAccess)?.Anchor != _storagePolicy.RollbackAnchor)
            throw new NotSupportedException("The File coordinator must enforce the configured rollback anchor.");
        var reencrypted = 0;
        var unchanged = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var original = await BoundedStoredPayload
                .ReadFileAsync(file, _storagePolicy.NormalizedMaximumStoredObjectBytes, cancellationToken)
                .ConfigureAwait(false);
            var physicalKey = Path.GetFileNameWithoutExtension(file);
            if (protection is not null)
                await protection.VerifyAsync(physicalKey, original, cancellationToken, RecordProtection<TContract>.FileVersion(file))
                    .ConfigureAwait(false);
            var contextualEncryptor = _encryptor as IContextualEncryptor;
            var context = contextualEncryptor is null
                ? null
                : StorageEncryptionContext.Create(_contractConfig, "file", physicalKey);
            var decrypted = contextualEncryptor is null
                ? rotatingEncryptor.DecryptWithMetadata(original)
                : contextualEncryptor.DecryptWithMetadata(original, context);
            _ = BoundedStoredPayload.ValidateLength(
                decrypted.Plaintext.LongLength,
                _storagePolicy.NormalizedMaximumStoredObjectBytes);
            if (decrypted.UsesCurrentEncryption)
            {
                unchanged++;
                continue;
            }

            var replacement = contextualEncryptor is null
                ? _encryptor.Encrypt(decrypted.Plaintext)
                : contextualEncryptor.Encrypt(decrypted.Plaintext, context);
            _ = BoundedStoredPayload.ValidateLength(
                replacement.LongLength,
                _storagePolicy.NormalizedMaximumStoredObjectBytes);
            if (await _fileWriteCoordinator.ReplaceIfUnchangedAsync(
                file,
                original,
                replacement,
                cancellationToken).ConfigureAwait(false))
            {
                reencrypted++;
            }
            else
            {
                unchanged++;
            }
        }

        return new EncryptionRotationResult(files.Length, reencrypted, unchanged);
    }
}
