using Idb.Storage.Files;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Extensions;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Implementation.Indexes;
using Idb.Libraries.Implementation.Serialization;

namespace Idb.Libraries.Implementation.Migrations;

/// <summary>
/// Shared migration helpers for file-system-backed strategies.
/// </summary>
public abstract class FileSystemMigrationStrategyBase<TContract> : IMigrationStrategy<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly IDbContractConfigDto<TContract> _contractConfig;
    private readonly IReadOnlyList<MigrationDescriptor> _migrationDescriptors;
    private readonly IReadOnlyDictionary<string, MigrationDescriptor> _bySource;
    private readonly IObjectReader<TContract>? _reader;
    private readonly IObjectWriter<TContract>? _writer;
    private readonly IFileWriteCoordinator _fileWriteCoordinator;
    private readonly IProtectedFileAccess? _protected;
    private readonly IEncryptor _encryptor;
    private readonly StoragePolicy _storagePolicy;

    protected FileSystemMigrationStrategyBase(
        IDbContractConfigDto<TContract> contractConfig,
        IObjectSerializer<TContract> serializer,
        IEnvelopeStorageIdentityFactory<TContract> storageIdentityFactory,
        IEnumerable<IMigration> migrations,
        MigrationStrategyType strategyType,
        IEncryptor encryptor,
        IFileWriteCoordinator fileWriteCoordinator,
        StoragePolicy storagePolicy,
        IObjectReader<TContract>? reader = null,
        IObjectWriter<TContract>? writer = null)
    {
        _contractConfig = contractConfig ?? throw new ArgumentNullException(nameof(contractConfig));
        Serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
        StorageIdentityFactory = storageIdentityFactory ?? throw new ArgumentNullException(nameof(storageIdentityFactory));
        _reader = reader;
        _writer = writer;
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        _fileWriteCoordinator = fileWriteCoordinator ?? throw new ArgumentNullException(nameof(fileWriteCoordinator));
        _storagePolicy = storagePolicy ?? throw new ArgumentNullException(nameof(storagePolicy));
        if (storagePolicy.RollbackAnchor is not null)
        {
            _protected = fileWriteCoordinator as IProtectedFileAccess;
            if (_protected?.Anchor != storagePolicy.RollbackAnchor)
                throw new NotSupportedException("The migration must use the protected coordinator.");
        }
        StrategyType = strategyType;

        if (string.IsNullOrWhiteSpace(_contractConfig.DataRoot))
        {
            throw new InvalidOperationException("Contract configuration must supply a DataRoot directory.");
        }

        DataRootDirectory = new DirectoryInfo(Path.GetFullPath(_contractConfig.DataRoot!));
        ActiveVersion = _contractConfig.ActiveVersion ?? "1.0.0";
        FileExtension = NormalizeExtension(_contractConfig.FileExtension.NormalizeExtension());
        IsTolerant = StrategyType == MigrationStrategyType.EagerTolerant;

        _migrationDescriptors = (migrations ?? Enumerable.Empty<IMigration>())
            .Where(m => m is not null)
            .Select(m => new MigrationDescriptor(m.SourceVersion, m.TargetVersion, m.GetType()))
            .OrderBy(m => m.SourceVersionParsed)
            .ThenBy(m => m.TargetVersionParsed)
            .ToList();
        ValidateMigrationDefinitions(_migrationDescriptors);
        _bySource = _migrationDescriptors.ToDictionary(static d => d.SourceVersion, StringComparer.OrdinalIgnoreCase);
    }

    public MigrationStrategyType StrategyType { get; }

    protected IObjectSerializer<TContract> Serializer { get; }

    protected IEnvelopeStorageIdentityFactory<TContract> StorageIdentityFactory { get; }

    protected DirectoryInfo DataRootDirectory { get; }

    protected string ActiveVersion { get; }

    protected string FileExtension { get; }

    protected bool IsTolerant { get; }

    protected IReadOnlyList<MigrationDescriptor> MigrationDescriptors => _migrationDescriptors;

    protected StoragePolicy EffectivePolicy => _storagePolicy;

    public virtual async IAsyncEnumerable<TContract> OnInitializeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_reader is null || _contractConfig.DataRoot is null)
        {
            yield break;
        }

        var root = new DirectoryInfo(Path.GetFullPath(_contractConfig.DataRoot));
        if (!root.Exists)
        {
            yield break;
        }

        foreach (var file in root
                     .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                     .Where(file => string.Equals(
                         file.Extension,
                         FileExtension,
                         StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await _reader.ReadAsync(file, cancellationToken).ConfigureAwait(false);
            var env = current.Envelope;
            if (env is null)
            {
                continue;
            }
            if (string.Equals(env.VersionTag, ActiveVersion, StringComparison.OrdinalIgnoreCase))
            {
                yield return current;
                continue;
            }

            var migrated = await MigrateFileAsync(file, deleteLegacyOnSuccess: true, cancellationToken).ConfigureAwait(false);
            if (migrated is not null)
            {
                yield return migrated;
            }
        }
    }

    public virtual TContract Migrate(TContract objectInstance, CancellationToken cancellationToken = default)
    {
        if (objectInstance is null)
        {
            throw new ArgumentNullException(nameof(objectInstance));
        }

        var env = objectInstance.Envelope;
        if (env is null || string.Equals(env.VersionTag, ActiveVersion, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(env.Location))
        {
            return objectInstance;
        }

        var file = new FileInfo(env.Location);
        var migrated = MigrateFileAsync(file, deleteLegacyOnSuccess: true, cancellationToken).GetAwaiter().GetResult();
        return migrated ?? objectInstance;
    }

    public virtual ValueTask<TContract?> MigrateAsync(
        IObjectEnvelope<TContract> envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (string.Equals(envelope.VersionTag, ActiveVersion, StringComparison.OrdinalIgnoreCase))
        {
            return new ValueTask<TContract?>(envelope.ObjectInstance);
        }

        if (string.IsNullOrWhiteSpace(envelope.Location))
        {
            throw new InvalidStorageEnvelopeException(
                "Migration requires a provider locator.",
                envelope.EnvelopeCacheKey,
                envelope.Location);
        }

        return MigrateFileAsync(
            new FileInfo(envelope.Location),
            deleteLegacyOnSuccess: true,
            cancellationToken);
    }

    protected async ValueTask<TContract?> MigrateFileAsync(
        FileInfo legacyFile,
        bool deleteLegacyOnSuccess,
        CancellationToken cancellationToken)
    {
        await _fileWriteCoordinator
            .DrainPendingWritesAsync(legacyFile.FullName, cancellationToken)
            .ConfigureAwait(false);
        legacyFile.Refresh();

        var sourceVersion = ExtractVersionFromFile(legacyFile);
        IReadOnlyList<MigrationDescriptor> chain;
        try
        {
            chain = BuildMigrationChain(sourceVersion, ActiveVersion);
        }
        catch (MigrationException) when (IsTolerant)
        {
            return null;
        }

        if (chain.Count == 0)
        {
            // No migration needed; materialize current instance and (optionally) persist via writer
            if (_reader is not null)
            {
                return await _reader.ReadAsync(legacyFile, cancellationToken).ConfigureAwait(false);
            }
            var raw = await ReadSourceAsync(legacyFile.FullName, cancellationToken).ConfigureAwait(false);
            var inst = ContextualObjectSerialization.Deserialize(Serializer, raw,
                StorageEncryptionContext.Create(_contractConfig, "file", Path.GetFileNameWithoutExtension(legacyFile.Name)))
                .ObjectInstance ?? throw new InvalidDataException("Missing stored contract instance.");
            if (_writer is null)
            {
                return inst;
            }
            var savedCurrent = await _writer.WriteAsync(inst, cancellationToken).ConfigureAwait(false);
            if (deleteLegacyOnSuccess)
            {
                await RetireMigratedFileAsync(legacyFile, cancellationToken).ConfigureAwait(false);
            }
            return savedCurrent;
        }

        var storedPayload = await ReadSourceAsync(legacyFile.FullName, cancellationToken).ConfigureAwait(false);
        var physicalKey = Path.GetFileNameWithoutExtension(legacyFile.Name);
        storedPayload = _encryptor is IContextualEncryptor contextual
            ? contextual.Decrypt(
                storedPayload,
                StorageEncryptionContext.Create(_contractConfig, "file", physicalKey))
            : _encryptor.Decrypt(storedPayload);
        ValidatePayloadLength(storedPayload.LongLength);
        var codec = ContractMigrationCodecs.Resolve(Serializer);
        var serializedEnvelope = codec.ReadSource(storedPayload);
        var currentPayload = serializedEnvelope.Body;
        var currentVersion = sourceVersion;
        IMigration? latestMigration = null;
        var firstStep = true;

        foreach (var descriptor in chain)
        {
            IMigration migrationInstance;
            try
            {
                migrationInstance = codec.ReadMigrationStep(currentPayload, descriptor.MigrationType);
                if (firstStep)
                {
                    EncryptedMigrationFields.Restore(migrationInstance, serializedEnvelope.EncryptedFields, _encryptor,
                        StorageEncryptionContext.Create(_contractConfig, "file", physicalKey));
                    firstStep = false;
                }
                if (!migrationInstance.Up())
                {
                    throw new MigrationExecutionException(
                        descriptor.MigrationType,
                        descriptor.SourceVersion,
                        descriptor.TargetVersion,
                        serializedEnvelope.CacheKey,
                        legacyFile.FullName);
                }
            }
            catch (MigrationException) when (IsTolerant)
            {
                return null;
            }
            catch (MigrationException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (IsTolerant)
                {
                    return null;
                }

                throw new MigrationExecutionException(
                    descriptor.MigrationType,
                    descriptor.SourceVersion,
                    descriptor.TargetVersion,
                    serializedEnvelope.CacheKey,
                    legacyFile.FullName,
                    ex);
            }

            currentPayload = codec.WriteMigrationStep(migrationInstance);
            ValidatePayloadLength(currentPayload.Length);
            currentVersion = descriptor.TargetVersion;
            latestMigration = migrationInstance;
        }

        if (latestMigration is not TContract migratedInstance)
        {
            throw new InvalidOperationException(
                $"Migration result does not implement active contract '{typeof(TContract).FullName}'.");
        }

        if (_writer is null)
        {
            return migratedInstance;
        }

        var targetEnvelope = new FileObjectEnvelope<TContract>(_contractConfig)
        {
            // File names are the file provider's physical identity. Serialized metadata can be
            // stale after an external rename or copy and must not redirect the migrated payload.
            EnvelopeCacheKey = Path.GetFileNameWithoutExtension(legacyFile.Name),
            VersionTag = ActiveVersion,
            Location = null,
            ExtensionMetadata = serializedEnvelope.ExtensionMetadata?.ToArray(),
            ObjectInstance = migratedInstance
        };
        EnvelopeWriteCoordinator<TContract>.SetCondition(targetEnvelope, new EnvelopeWriteCondition(0,
            EnvelopeRevisionAction.Import, serializedEnvelope.Revision, ExpectedMissing: true));
        StoredContractEnvelopeAccessor<TContract>.SetEnvelope(migratedInstance, targetEnvelope);

        var saved = await _writer.WriteAsync(migratedInstance, cancellationToken).ConfigureAwait(false);
        if (deleteLegacyOnSuccess)
        {
            await RetireMigratedFileAsync(legacyFile, cancellationToken).ConfigureAwait(false);
        }
        return saved;
    }

    private IReadOnlyList<MigrationDescriptor> BuildMigrationChain(string sourceVersion, string targetVersion)
    {
        if (string.Equals(sourceVersion, targetVersion, StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<MigrationDescriptor>();
        }

        var chain = new List<MigrationDescriptor>();
        var currentVersion = sourceVersion;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (!string.Equals(currentVersion, targetVersion, StringComparison.OrdinalIgnoreCase))
        {
            if (!visited.Add(currentVersion))
            {
                var cycle = _bySource[currentVersion];
                throw new InvalidMigrationDefinitionException(
                    cycle.MigrationType,
                    cycle.SourceVersion,
                    cycle.TargetVersion,
                    "the migration chain contains a cycle.");
            }

            if (!_bySource.TryGetValue(currentVersion, out var next))
            {
                throw new MissingMigrationException(sourceVersion, targetVersion, currentVersion);
            }

            if (next.TargetVersionParsed > ParseVersionRequired(targetVersion, typeof(TContract), targetVersion, targetVersion))
            {
                throw new MissingMigrationException(sourceVersion, targetVersion, currentVersion);
            }

            chain.Add(next);
            currentVersion = next.TargetVersion;
        }

        return chain;
    }

    private static void ValidateMigrationDefinitions(IReadOnlyList<MigrationDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (descriptor.TargetVersionParsed <= descriptor.SourceVersionParsed)
            {
                throw new InvalidMigrationDefinitionException(
                    descriptor.MigrationType,
                    descriptor.SourceVersion,
                    descriptor.TargetVersion,
                    "target version must be greater than source version.");
            }
        }

        foreach (var duplicate in descriptors.GroupBy(
                     descriptor => descriptor.SourceVersion,
                     StringComparer.OrdinalIgnoreCase)
                 .Where(group => group.Count() > 1))
        {
            throw new AmbiguousMigrationException(
                duplicate.Key,
                duplicate.Select(descriptor => descriptor.MigrationType));
        }
    }

    private void ValidatePayloadLength(long length)
        => _ = BoundedStoredPayload.ValidateLength(
            length,
            _storagePolicy.NormalizedMaximumStoredObjectBytes);

    private ValueTask<byte[]> ReadSourceAsync(string path, CancellationToken token) =>
        _protected is null
            ? BoundedStoredPayload.ReadFileAsync(path, _storagePolicy.NormalizedMaximumStoredObjectBytes, token)
            : _protected.ReadVerifiedAsync(path, _storagePolicy.NormalizedMaximumStoredObjectBytes, token);

    private protected async ValueTask RetireMigratedFileAsync(FileInfo file, CancellationToken token)
    {
        if (_protected is null)
        {
            await DeleteLegacyFileAsync(file, token).ConfigureAwait(false);
            return;
        }
        // Use the same tombstone and acknowledgement path as ordinary deletes.
        // Keep the version directory, which may contain unrelated writer leases.
        await _protected.CommitVerifiedAsync(file.FullName, true,
            static (_, _) => ValueTask.FromResult<byte[]?>(null), null, token).ConfigureAwait(false);
    }

    protected static async ValueTask DeleteLegacyFileAsync(FileInfo legacyFile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (legacyFile.Exists)
        {
            legacyFile.Delete();
        }

        var parent = legacyFile.Directory;
        if (parent is not null && !parent.EnumerateFileSystemInfos().Any())
        {
            parent.Delete();
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    protected static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return ".bin";
        }

        return extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension;
    }

    private static Version ParseVersionRequired(
        string version,
        Type migrationType,
        string sourceVersion,
        string targetVersion)
    {
        if (Version.TryParse(version, out var parsed))
        {
            return parsed;
        }

        throw new InvalidMigrationDefinitionException(
            migrationType,
            sourceVersion,
            targetVersion,
            $"'{version}' is not a valid version.");
    }

    protected static string ExtractVersionFromFile(FileInfo file)
        => file.Directory?.Name ?? string.Empty;

    protected sealed class MigrationDescriptor
    {
        internal MigrationDescriptor(string sourceVersion, string targetVersion, Type migrationType)
        {
            SourceVersion = sourceVersion ?? throw new ArgumentNullException(nameof(sourceVersion));
            TargetVersion = targetVersion ?? throw new ArgumentNullException(nameof(targetVersion));
            MigrationType = migrationType ?? throw new ArgumentNullException(nameof(migrationType));
            SourceVersionParsed = ParseVersionRequired(
                SourceVersion,
                MigrationType,
                SourceVersion,
                TargetVersion);
            TargetVersionParsed = ParseVersionRequired(
                TargetVersion,
                MigrationType,
                SourceVersion,
                TargetVersion);
        }

        internal string SourceVersion { get; }
        internal string TargetVersion { get; }
        internal Type MigrationType { get; }
        internal Version SourceVersionParsed { get; }
        internal Version TargetVersionParsed { get; }
    }
}
