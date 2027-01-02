// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InterfaceDB.Engine.Storage.Files.Transfers;
using InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;

namespace InterfaceDB.Engine.Storage.SegmentCore;

internal sealed record SegmentCoreBackupManifest
{
    public int ManifestVersion { get; init; } = 1;

    public required SegmentCoreStorageFormatInfo StorageFormat { get; init; }

    public required long CheckpointGeneration { get; init; }

    public required long TransactionWatermark { get; init; }

    public required int Entries { get; init; }

    public required int StripeCount { get; init; }

    public required SegmentCoreTransactionProtocol TransactionProtocol { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public required IReadOnlyList<ObjectLogWritePosition> Positions { get; init; }

    public List<SegmentCoreBackupFile> Files { get; init; } = [];
}

internal sealed record SegmentCoreBackupFile(
    string RelativePath,
    long Length,
    string Sha256);

internal sealed class SegmentCoreRestoreAdmission
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();

    public SegmentCoreRestoreAdmission(SegmentCoreRestoreOptions options)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));
        options.Validate();
    }

    public SegmentCoreRestoreOptions Options { get; }

    public void ThrowIfExceeded(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_elapsed.Elapsed > Options.MaximumDuration)
        {
            throw new TimeoutException(
                $"SegmentCore restore exceeded its {Options.MaximumDuration} admission duration.");
        }
    }
}

internal static class SegmentCoreBackupFiles
{
    internal const string ManifestFileName = "segment-core-backup.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false
    };

    public static async ValueTask<SegmentCoreBackupFile> CopyPrefixAsync(
        TransferTree sourceRoot,
        TransferTree destinationRoot,
        string relativePath,
        long length,
        IDurableFileSystem durableFileSystem,
        SegmentCoreRestoreAdmission? admission,
        CancellationToken cancellationToken)
    {
        admission?.ThrowIfExceeded(cancellationToken);
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        if (admission is not null && length > admission.Options.MaximumFileBytes)
        {
            throw new InvalidDataException(
                $"Backup file '{relativePath}' exceeds the configured per-file admission limit.");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        await using var input = sourceRoot.OpenRead(relativePath);
        if (input.Length < length || admission is not null && input.Length != length)
            throw new InvalidDataException($"Backup source '{relativePath}' changed before copying.");
        await using var output = destinationRoot.CreateFile(relativePath);
        var remaining = length;
        while (remaining > 0)
        {
            admission?.ThrowIfExceeded(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var requested = (int)Math.Min(buffer.Length, remaining);
            var read = await input.ReadAsync(buffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException($"Backup source '{relativePath}' ended unexpectedly.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            hash.AppendData(buffer.AsSpan(0, read));
            remaining -= read;
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        durableFileSystem.FlushFile(output.SafeFileHandle);
        return new SegmentCoreBackupFile(
            NormalizeRelativePath(relativePath),
            length,
            Convert.ToHexString(hash.GetHashAndReset()));
    }

    public static long Length(TransferTree tree, string relativePath)
    {
        using var input = tree.OpenRead(relativePath);
        return input.Length;
    }

    public static SegmentCoreBackupFile DescribeFile(TransferTree tree, string relativePath)
    {
        var length = Length(tree, relativePath);
        return new SegmentCoreBackupFile(
            NormalizeRelativePath(relativePath),
            length,
            ComputeSha256(tree, relativePath, length, admission: null, CancellationToken.None));
    }

    public static async ValueTask WriteManifestAsync(
        TransferTree root,
        SegmentCoreBackupManifest manifest,
        IDurableFileSystem durableFileSystem,
        CancellationToken cancellationToken)
    {
        await using var stream = root.CreateFile(ManifestFileName);
        var serialized = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        root.ExpectContent(ManifestFileName, serialized.Length, SHA256.HashData(serialized));
        await stream.WriteAsync(serialized, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        durableFileSystem.FlushFile(stream.SafeFileHandle);
    }

    public static SegmentCoreBackupManifest ReadAndValidateManifest(string backupRoot)
    {
        using var tree = TransferTree.Source(backupRoot);
        return ReadAndValidateManifest(tree, new SegmentCoreRestoreAdmission(new()), CancellationToken.None);
    }

    public static SegmentCoreBackupManifest ReadAndValidateManifest(
        TransferTree root,
        SegmentCoreRestoreAdmission admission,
        CancellationToken cancellationToken,
        bool verifyAtPublication = false)
    {
        ArgumentNullException.ThrowIfNull(admission);
        admission.ThrowIfExceeded(cancellationToken);
        root.VerifyLocation();
        const string path = ManifestFileName;
        using var manifestStream = root.OpenRead(path);
        var manifestLength = manifestStream.Length;
        if (manifestLength > admission.Options.MaximumManifestBytes || manifestLength > Array.MaxLength)
        {
            throw new InvalidDataException(
                $"Backup manifest '{path}' exceeds the configured manifest admission limit.");
        }

        // A growing file must not defeat the admission check during deserialization.
        var bytes = new byte[(int)manifestLength];
        manifestStream.ReadExactly(bytes);
        if (manifestStream.Length != manifestLength)
            throw new InvalidDataException("Backup manifest changed during validation.");
        var manifest = JsonSerializer.Deserialize<SegmentCoreBackupManifest>(bytes, JsonOptions)
            ?? throw new InvalidDataException($"Backup manifest '{path}' is empty.");
        admission.ThrowIfExceeded(cancellationToken);
        if (manifest.StorageFormat is null
            || manifest.Positions is null
            || manifest.Files is null
            || manifest.ManifestVersion != 1
            || manifest.CheckpointGeneration <= 0
            || manifest.TransactionWatermark < 0
            || manifest.Entries < 0
            || manifest.StripeCount is < 1 or > 64
            || !Enum.IsDefined(manifest.TransactionProtocol)
            || manifest.Positions.Count != manifest.StripeCount)
        {
            throw new SegmentCoreCompatibilityException($"Backup manifest '{path}' is unsupported or invalid.");
        }

        SegmentCoreStorageFormatManifest.EnsureSupported(manifest.StorageFormat, path);
        if (manifest.Files.Count > admission.Options.MaximumFiles)
        {
            throw new InvalidDataException(
                $"Backup manifest '{path}' exceeds the configured file-count admission limit.");
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        foreach (var file in manifest.Files)
        {
            admission.ThrowIfExceeded(cancellationToken);
            if (file is null)
            {
                throw new InvalidDataException($"Backup manifest '{path}' contains an invalid file entry.");
            }

            var normalizedPath = NormalizeAndValidateRelativePath(
                file.RelativePath,
                admission.Options.MaximumPathDepth);
            if (!string.Equals(file.RelativePath, normalizedPath, StringComparison.Ordinal)
                || !IsKnownBackupPath(manifest, normalizedPath)
                || file.Length < 0
                || file.Length > admission.Options.MaximumFileBytes
                || file.Sha256 is null
                || file.Sha256.Length != SHA256.HashSizeInBytes * 2
                || !file.Sha256.All(Uri.IsHexDigit)
                || !paths.Add(normalizedPath)
                || totalBytes > admission.Options.MaximumTotalBytes - file.Length)
            {
                throw new InvalidDataException($"Backup manifest '{path}' contains an invalid file entry.");
            }

            totalBytes += file.Length;
        }

        // Never allow OpenAsync to initialize missing metadata in a backup.
        if (!paths.Contains("storage-format.manifest") || !paths.Contains("transaction-protocol.manifest")
            || !paths.Contains("striped-log.manifest")
            || !paths.Contains($"checkpoints/checkpoint-{manifest.CheckpointGeneration:D20}.idbidx")
            || !paths.Contains(manifest.TransactionProtocol == SegmentCoreTransactionProtocol.MutationWriteAheadLog
                ? "transactions/mutation-wal.idbwal" : "transactions/commit-journal.idbtxn"))
            throw new InvalidDataException("The SegmentCore backup is missing required metadata.");
        for (int i = 0; i < manifest.StripeCount; i++)
        {
            var position = manifest.Positions[i];
            if (!paths.Contains($"stripes/{i:D2}/segments/{ObjectLogFormat.SegmentFileName(position.SegmentId)}"))
                throw new InvalidDataException("The SegmentCore backup is missing an active stripe.");
        }

        foreach (var file in manifest.Files)
        {
            admission.ThrowIfExceeded(cancellationToken);
            var source = file.RelativePath;
            if (verifyAtPublication)
            {
                root.ExpectContent(source, file.Length, Convert.FromHexString(file.Sha256));
                continue;
            }
            var actual = ComputeSha256(root, source, file.Length, admission, cancellationToken);
            if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Backup file '{source}' failed SHA-256 validation.");
            }
        }

        return manifest;
    }

    // Claim verifier leases in the pinned workspace before opening the store.
    // Even when opening fails, cleanup knows which entries it owns.
    public static string PrepareVerifier(TransferTree staging, int stripes, CancellationToken token)
    {
        staging.CreateFile("segment-core.writer.lock").Dispose();
        for (int index = 0; index < stripes; index++)
        {
            token.ThrowIfCancellationRequested();
            staging.CreateFile($"stripes/{index:D2}/writer.lock").Dispose();
        }
        return staging.VerificationPath(token);
    }

    private static string ComputeSha256(
        TransferTree root,
        string path,
        long expectedLength,
        SegmentCoreRestoreAdmission? admission,
        CancellationToken cancellationToken)
    {
        using var stream = root.OpenRead(path);
        if (stream.Length != expectedLength)
        {
            throw new InvalidDataException($"Backup file '{path}' changed length before validation.");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long totalRead = 0;
        while (totalRead < expectedLength)
        {
            admission?.ThrowIfExceeded(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, expectedLength - totalRead));
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer.AsSpan(0, read));
            totalRead += read;
        }

        if (totalRead != expectedLength || stream.Length != expectedLength)
        {
            throw new InvalidDataException($"Backup file '{path}' changed while it was validated.");
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool IsKnownBackupPath(SegmentCoreBackupManifest manifest, string relativePath)
    {
        if (relativePath is ".idb-revision-clock"
            or "storage-format.manifest"
            or "transaction-protocol.manifest"
            or "striped-log.manifest")
        {
            return true;
        }

        if (relativePath == SegmentCoreIndependentFiles.FloorFileName)
        {
            return true;
        }

        var checkpointBase = $"checkpoints/checkpoint-{manifest.CheckpointGeneration:D20}";
        if (relativePath == checkpointBase + ".idbidx"
            || relativePath == checkpointBase + ".idbmap")
        {
            return true;
        }

        var expectedTransaction = manifest.TransactionProtocol == SegmentCoreTransactionProtocol.MutationWriteAheadLog
            ? "transactions/mutation-wal.idbwal"
            : "transactions/commit-journal.idbtxn";
        if (relativePath == expectedTransaction)
        {
            return true;
        }

        var parts = relativePath.Split('/');
        if (parts.Length != 4
            || parts[0] != "stripes"
            || !int.TryParse(
                parts[1],
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var stripe)
            || stripe < 0
            || stripe >= manifest.StripeCount
            || parts[1] != stripe.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)
            || parts[2] is not ("segments" or "compacted")
            || !ObjectLogFormat.TryParseSegmentId(parts[3], out var segmentId)
            || parts[3] != ObjectLogFormat.SegmentFileName(segmentId))
        {
            return false;
        }

        return true;
    }

    private static string NormalizeAndValidateRelativePath(string path, int maximumDepth)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
        {
            throw new InvalidDataException("Backup paths must be non-empty relative paths.");
        }

        var normalized = path.Replace('\\', '/');
        var parts = normalized.Split('/');
        if (parts.Length > maximumDepth
            || parts.Any(static part => string.IsNullOrWhiteSpace(part) || part is "." or ".."))
        {
            throw new InvalidDataException($"Backup path '{path}' is not canonical.");
        }

        return normalized;
    }

    private static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
}
