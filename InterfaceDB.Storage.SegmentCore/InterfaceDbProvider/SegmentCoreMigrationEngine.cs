using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Implementation.Migrations;
using Idb.Libraries.Implementation.Serialization;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Migrations;

namespace Idb.Storage.SegmentCore;

internal sealed class SegmentCoreMigrationEngine<TContract>
    where TContract : class, IStoredContract<TContract>
{
    private readonly IContractMigrationCodec _codec;
    private readonly string _activeVersion;
    private readonly IEncryptor _encryptor;
    private readonly Func<string, byte[]>? _encryptionContextFactory;
    private readonly IReadOnlyDictionary<Version, MigrationDescriptor> _bySource;

    public SegmentCoreMigrationEngine(
        IContractMigrationCodec codec,
        string activeVersion,
        IEncryptor encryptor,
        IEnumerable<IMigration> migrations,
        Func<string, byte[]>? encryptionContextFactory = null)
    {
        _codec = codec ?? throw new ArgumentNullException(nameof(codec));
        _activeVersion = activeVersion;
        _encryptor = encryptor;
        _encryptionContextFactory = encryptionContextFactory;
        var descriptors = migrations
            .Select(static migration => new MigrationDescriptor(
                migration.SourceVersion,
                migration.TargetVersion,
                migration.GetType()))
            .OrderBy(static descriptor => descriptor.Source)
            .ThenBy(static descriptor => descriptor.Target)
            .ToArray();
        ValidateDefinitions(descriptors);
        _bySource = descriptors.ToDictionary(static d => d.Source);
    }

    public (TContract Contract, byte[]? ExtensionMetadata, long Revision) Migrate(
        string physicalKey,
        string sourceVersion,
        byte[] storedPayload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceVersion);
        ArgumentNullException.ThrowIfNull(storedPayload);
        var chain = BuildChain(sourceVersion);
        var envelope = _codec.ReadSource(DecryptStoredPayload(physicalKey, storedPayload));
        if (!Version.TryParse(envelope.VersionTag, out var storedVersion)
            || storedVersion != Version.Parse(sourceVersion))
        {
            throw new InvalidDataException(
                $"SegmentCore migration source version for key '{physicalKey}' does not match the serialized envelope version.");
        }
        if (!string.IsNullOrWhiteSpace(envelope.CacheKey)
            && !string.Equals(envelope.CacheKey, physicalKey, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Source SegmentCore key '{physicalKey}' does not match serialized key '{envelope.CacheKey}'.");
        }

        var payload = envelope.Body;
        IMigration? migrated = null;
        var firstStep = true;
        foreach (var descriptor in chain)
        {
            try
            {
                migrated = _codec.ReadMigrationStep(payload, descriptor.MigrationType);
                if (firstStep)
                {
                    EncryptedMigrationFields.Restore(migrated, envelope.EncryptedFields, _encryptor, _encryptionContextFactory?.Invoke(physicalKey));
                    firstStep = false;
                }
                if (!migrated.Up())
                {
                    throw new MigrationExecutionException(
                        descriptor.MigrationType,
                        descriptor.SourceText,
                        descriptor.TargetText,
                        physicalKey,
                        physicalKey);
                }

                payload = _codec.WriteMigrationStep(migrated);
            }
            catch (MigrationException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new MigrationExecutionException(
                    descriptor.MigrationType,
                    descriptor.SourceText,
                    descriptor.TargetText,
                    physicalKey,
                    physicalKey,
                    exception);
            }
        }

        var contract = migrated as TContract
            ?? throw new MigrationExecutionException(
                chain[^1].MigrationType,
                sourceVersion,
                _activeVersion,
                physicalKey,
                physicalKey,
                new InvalidCastException(
                    $"Migration result does not implement '{typeof(TContract).FullName}'."));
        return (contract, envelope.ExtensionMetadata?.ToArray(), envelope.Revision);
    }

    private byte[] DecryptStoredPayload(string physicalKey, byte[] storedPayload)
    {
        if (_encryptor is not IContextualEncryptor contextual)
        {
            return _encryptor.Decrypt(storedPayload);
        }

        var contextFactory = _encryptionContextFactory
            ?? throw new InvalidOperationException(
                "Contextual encryption requires a physical-key context for provider-native migration.");
        return contextual.Decrypt(storedPayload, contextFactory(physicalKey));
    }

    private IReadOnlyList<MigrationDescriptor> BuildChain(string sourceVersion)
    {
        if (!Version.TryParse(sourceVersion, out var current)
            || !Version.TryParse(_activeVersion, out var target))
        {
            throw new InvalidMigrationDefinitionException(
                typeof(SegmentCoreMigrationEngine<TContract>),
                sourceVersion,
                _activeVersion,
                "source and active versions must be valid System.Version values.");
        }

        var chain = new List<MigrationDescriptor>();
        var visited = new HashSet<Version>();
        while (current != target)
        {
            if (!visited.Add(current))
            {
                throw new InvalidMigrationDefinitionException(
                    typeof(SegmentCoreMigrationEngine<TContract>),
                    sourceVersion,
                    _activeVersion,
                    "the migration chain contains a cycle.");
            }

            if (!_bySource.TryGetValue(current, out var next))
            {
                throw new MissingMigrationException(sourceVersion, _activeVersion, current.ToString());
            }

            if (next.Target <= current || next.Target > target)
            {
                throw new InvalidMigrationDefinitionException(
                    next.MigrationType,
                    next.SourceText,
                    next.TargetText,
                    "migrations must advance toward, and not beyond, the active version.");
            }

            chain.Add(next);
            current = next.Target;
        }

        return chain;
    }

    private static void ValidateDefinitions(IEnumerable<MigrationDescriptor> descriptors)
    {
        foreach (var duplicate in descriptors
                     .GroupBy(static descriptor => descriptor.Source)
                     .Where(static group => group.Count() > 1))
        {
            throw new AmbiguousMigrationException(
                duplicate.Key.ToString(),
                duplicate.Select(static descriptor => descriptor.MigrationType));
        }
    }

    private sealed record MigrationDescriptor
    {
        public MigrationDescriptor(string source, string target, Type migrationType)
        {
            SourceText = source;
            TargetText = target;
            MigrationType = migrationType;
            if (!Version.TryParse(source, out var parsedSource)
                || !Version.TryParse(target, out var parsedTarget))
            {
                throw new InvalidMigrationDefinitionException(
                    migrationType,
                    source,
                    target,
                    "source and target must be valid System.Version values.");
            }

            Source = parsedSource;
            Target = parsedTarget;
        }

        public string SourceText { get; }

        public string TargetText { get; }

        public Version Source { get; }

        public Version Target { get; }

        public Type MigrationType { get; }
    }
}
