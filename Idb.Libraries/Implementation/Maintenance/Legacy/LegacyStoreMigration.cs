using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Serialization;
using Idb.Libraries.Implementation.Maintenance.Transfers;

namespace Idb.Libraries.Implementation.Maintenance;

/// <summary>Admission limits for one trusted, offline version. The tool never downloads code or keys.</summary>
public sealed record LegacyMigrationLimits
{
    public long MaximumSnapshotBytes { get; init; } = 64L * 1024 * 1024 * 1024;
    public int MaximumEntries { get; init; } = 1_100_000;
    public int MaximumRecords { get; init; } = 1_000_000;
}

/// <summary>
/// Explicit conversion from a trusted, quiescent copy to a new data root. Reads and writes
/// current live records in a single configured version. Application history is never promoted
/// to live data. Keep the original, historical keys and inventory until independent validation.
/// </summary>
public sealed class LegacyStoreMigration<T> where T : class, IStoredContract<T>
{
    private readonly IDbContractConfigDto<T> _configuration;
    private readonly ILegacyStoreAdapter _adapter;
    private readonly LegacyMigrationLimits _limits;
    private readonly string _source, _scratch, _version;
    private readonly string? _directory;
    private readonly LegacyRecordConverter<T> _converter;
    private readonly IRecordRollbackAnchor? _sourceAnchor;

    public LegacyStoreMigration(IDbContractConfigDto<T> configuration, ILegacyStoreAdapter adapter,
        StoredRuntimeTypeAllowlist<T> implementations, string workingDirectory, IKeyProvider? keys = null,
        string? legacyKeyId = null, bool allowPlaintextInput = false, LegacyMigrationLimits? limits = null,
        IRevisionObjectSerializer<T>? typedSerializer = null, StoragePolicy? sourcePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(implementations);
        if (typedSerializer is IContextualObjectSerializer<T> or BinaryObjectSerializer<T>)
            throw new ArgumentException("Supply a plain typed codec such as Protobuf. Omit it for the built-in strict MessagePack reader.", nameof(typedSerializer));
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _limits = limits ?? new();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.MaximumSnapshotBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.MaximumRecords);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.MaximumEntries);
        if (adapter.RepositoryType != configuration.RepositoryType)
            throw new ArgumentException("The offline adapter must match the configured storage provider.", nameof(adapter));
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration.DataRoot);
        _source = Path.GetFullPath(configuration.DataRoot);
        _scratch = Path.GetFullPath(workingDirectory);
        Separate(_source, _scratch);
        if (!Directory.Exists(_scratch)) throw new DirectoryNotFoundException("Provision a private working directory first.");
        _version = TransferFileSystem.Component(configuration.ActiveVersion ?? "1.0.0");
        _directory = adapter.ProviderDirectory is null ? null : TransferFileSystem.Component(adapter.ProviderDirectory);
        var policy = RollbackPolicyRegistration.Select(configuration.StoragePolicy, sourcePolicy);
        _sourceAnchor = policy.RollbackAnchor;
        _sourceAnchor?.ValidateStorageRoot(_source);
        _converter = new(configuration, adapter.ContextProvider, _version, implementations, keys, legacyKeyId,
            allowPlaintextInput, policy.NormalizedMaximumStoredObjectBytes, typedSerializer);
    }

    public async Task<LegacyStoreInventory> InventoryAsync(CancellationToken cancellationToken = default)
    {
        using var snapshot = Snapshot();
        var floor = await CopyAsync(snapshot, cancellationToken).ConfigureAwait(false);
        await using var source = await _adapter.OpenSourceAsync(snapshot.WorkingPath, cancellationToken).ConfigureAwait(false);
        return (await ScanAsync(source, floor, cancellationToken).ConfigureAwait(false)).Inventory;
    }

    /// <summary>Requires the SHA-256 from a reviewed, successful inventory. Refuses a changed source or existing target.</summary>
    public async Task<LegacyStoreConversion> ConvertAsync(string destinationRoot, string approvedInventorySha256,
        IRecordRollbackAnchor? newAnchor = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedInventorySha256);
        destinationRoot = Path.GetFullPath(destinationRoot);
        Separate(_source, destinationRoot);
        Separate(_scratch, destinationRoot);
        newAnchor?.ValidateStorageRoot(destinationRoot);
        newAnchor?.ValidateStorageRoot(_source);
        if (_sourceAnchor is not null && (newAnchor is null || ReferenceEquals(newAnchor, _sourceAnchor)))
            throw new InvalidOperationException("Protected sources require a new independently provisioned destination anchor.");

        using var snapshot = Snapshot();
        var floor = await CopyAsync(snapshot, cancellationToken).ConfigureAwait(false);
        await using var source = await _adapter.OpenSourceAsync(snapshot.WorkingPath, cancellationToken).ConfigureAwait(false);
        var (keys, inventory) = await ScanAsync(source, floor, cancellationToken).ConfigureAwait(false);
        if (!inventory.CanConvert || !string.Equals(inventory.InventorySha256, approvedInventorySha256, StringComparison.Ordinal))
            throw new InvalidDataException("Inventory contains rejected records or differs from the approved snapshot.");

        using var stage = new LegacyWorkspace(destinationRoot, _directory, _version);
        var expected = new string[keys.Length];
        var converted = 0;
        await using (var writer = await _adapter.CreateDestinationAsync(stage.WorkingPath, cancellationToken).ConfigureAwait(false))
        {
            for (int i = 0; i < keys.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = keys[i];
                var bytes = await source.ReadAsync(key, cancellationToken).ConfigureAwait(false);
                var (report, output) = _converter.Process(key, inventory.Records[i].KeySha256, bytes, convert: true);
                if (output is null || report != inventory.Records[i])
                    throw new InvalidDataException("Record could not be converted exactly as inventoried.");
                if (report.Status == LegacyRecordStatus.ConversionRequired) converted++;
                expected[i] = RecordFingerprints.Digest(output)!;
                await writer.AddAsync(key, output, cancellationToken).ConfigureAwait(false);
            }
        }

        var enrollment = newAnchor is null ? null : new List<RecordFingerprintChange>(keys.Length);
        await using (var verification = await _adapter.OpenSourceAsync(stage.WorkingPath, cancellationToken).ConfigureAwait(false))
        {
            var actual = await KeysAsync(verification, cancellationToken).ConfigureAwait(false);
            if (!keys.SequenceEqual(actual, StringComparer.Ordinal)) throw new InvalidDataException("Destination keys differ.");
            for (int i = 0; i < keys.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = await verification.ReadAsync(keys[i], cancellationToken).ConfigureAwait(false);
                var (report, _) = _converter.Process(keys[i], inventory.Records[i].KeySha256, bytes, convert: false, strictRead: true);
                if (report.Status != LegacyRecordStatus.Current || report.SourceSha256 != expected[i]
                    || report.Revision != inventory.Records[i].Revision)
                    throw new InvalidDataException("Strict destination verification failed.");
                enrollment?.Add(new(RecordFingerprints.Create(_configuration, _adapter.ContextProvider, _version, keys[i], null),
                    report.SourceSha256));
            }
        }

        // Freeze the closed provider files before handing control to the witness.
        stage.Seal(inventory.ClockFloor, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (newAnchor is not null)
        {
            await newAnchor.CommitAsync(enrollment!).ConfigureAwait(false);
            // A provisioning mistake must be detected before making the new tree visible.
            var committed = enrollment!.ConvertAll(static change =>
                new RecordFingerprint(change.Previous.ContextDigest, change.NewPayloadDigest));
            await newAnchor.VerifyManyAsync(committed).ConfigureAwait(false);
        }
        // Once a separate anchor commits, finish publication even if cancellation arrives.
        stage.Publish(newAnchor is null ? cancellationToken : CancellationToken.None);
        return new(inventory, converted, keys.Length - converted, keys.Length, destinationRoot);
    }

    private LegacyWorkspace Snapshot() =>
        new(Path.Combine(_scratch, "inventory-" + Guid.NewGuid().ToString("N")), _directory, _version);

    private Task<long> CopyAsync(LegacyWorkspace snapshot, CancellationToken token)
        => snapshot.CopyVersionAsync(_source, _limits.MaximumSnapshotBytes, _limits.MaximumEntries, token);

    private async Task<string[]> KeysAsync(ILegacyRecordSource source, CancellationToken token)
    {
        var list = await source.KeysAsync(token).ConfigureAwait(false);
        if (list.Count > _limits.MaximumRecords) throw new InvalidDataException("Record limit exceeded.");
        var keys = list.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);
        for (int i = 0; i < keys.Length; i++)
            if (string.IsNullOrWhiteSpace(keys[i]) || (i != 0 && keys[i] == keys[i - 1]))
                throw new InvalidDataException("Invalid or duplicate physical key.");
        return keys;
    }

    private async Task<(string[] Keys, LegacyStoreInventory Inventory)> ScanAsync(
        ILegacyRecordSource source, long floor, CancellationToken token)
    {
        var keys = await KeysAsync(source, token).ConfigureAwait(false);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData("InterfaceDB.TrustedInventory.v1"u8);
        digest.AppendData(RecordContext("inventory"));
        Append(floor);
        var reports = new LegacyRecordReport[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var key = keys[i];
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            LegacyRecordReport row;
            try
            {
                var bytes = await source.ReadAsync(key, token).ConfigureAwait(false);
                if (_sourceAnchor is not null)
                    await _sourceAnchor.VerifyAsync(RecordFingerprints.Create(
                        _configuration, _adapter.ContextProvider, _version, key, bytes), token).ConfigureAwait(false);
                row = _converter.Process(key, hash, bytes, convert: false).Report;
            }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
            {
                row = new(hash, null, 0, null, false, 0, null, error is CryptographicException
                    ? LegacyRecordStatus.AuthenticationFailed : LegacyRecordStatus.Unreadable);
            }
            reports[i] = row;
            digest.AppendData(Convert.FromHexString(hash));
            digest.AppendData(row.SourceSha256 is null ? new byte[32] : Convert.FromHexString(row.SourceSha256));
            Append((long)row.Status);
            floor = Math.Max(floor, row.Revision ?? 0);
        }

        return (keys, new(Convert.ToHexString(digest.GetHashAndReset()), Array.AsReadOnly(reports), floor));

        void Append(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            digest.AppendData(bytes);
        }
        byte[] RecordContext(string label) => Convert.FromHexString(
            RecordFingerprints.Create(_configuration, _adapter.ContextProvider, _version, label, null).ContextDigest);
    }

    private static void Separate(string left, string right)
    {
        static bool Contains(string parent, string path)
        {
            var relative = Path.GetRelativePath(parent, path);
            return !Path.IsPathRooted(relative) && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        if (Contains(left, right) || Contains(right, left))
            throw new ArgumentException("Source, working directory and destination must be separate, non-nested locations.");
    }
}
