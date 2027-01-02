// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Development.Samples.TcpStore.Host;

// Only the sample's stable profile view supports persisted searches. Additional
// contracts choose their own search options at their host's composition root.
internal sealed class LocalIndexHostConfiguration
{
    public required string Directory { get; init; }
    public required string DatasetVersion { get; init; }
    public required string EncryptionKeyEnvironmentVariable { get; init; }
    public TimeSpan WriteBehindInterval { get; init; } = TimeSpan.FromSeconds(30);
    public int MaximumCachedPartitions { get; init; } = 4;
    public int MaximumStoredPartitions { get; init; } = 32;

    internal string Validate(HostConfiguration host, string configurationDirectory)
    {
        if (!host.ProfileServerSearch)
            throw new ArgumentException("Local index storage requires profileServerSearch in this host.");
        ArgumentException.ThrowIfNullOrWhiteSpace(Directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(DatasetVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(EncryptionKeyEnvironmentVariable);
        if (Encoding.UTF8.GetByteCount(DatasetVersion) > 1024
            || WriteBehindInterval < TimeSpan.FromMilliseconds(1) || WriteBehindInterval > TimeSpan.FromDays(1)
            || MaximumCachedPartitions < 1 || MaximumStoredPartitions is < 1 or > 65536)
            throw new ArgumentException("Invalid local index version, write interval or capacity.");
        var compare = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (EncryptionKeyEnvironmentVariable.Equals(host.ServerCertificatePasswordEnvironmentVariable, compare)
            || EncryptionKeyEnvironmentVariable.Equals(host.LocalAccounts?.EncryptionKeyEnvironmentVariable, compare)
            || EncryptionKeyEnvironmentVariable.Equals(host.LocalAccounts?.BootstrapPasswordEnvironmentVariable, compare))
            throw new ArgumentException("Use a dedicated environment variable for local index encryption.");

        string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, configurationDirectory));
        var root = Full(Directory);
        bool Overlaps(string directory)
        {
            var other = Full(directory);
            bool Contains(string parent, string child) => child.Equals(parent, compare)
                || child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, compare);
            return Contains(root, other) || Contains(other, root);
        }
        if (Overlaps(host.DataDirectory) || host.LocalAccounts is { } accounts && Overlaps(accounts.StorageDirectory))
            throw new ArgumentException("Local index storage must be separate from data and credential storage.");
        return root;
    }

    internal HostEncryptionKeyProvider LoadKey(LocalAccountHostConfiguration? accounts)
    {
        var key = HostEncryptionKeyProvider.FromEnvironment(EncryptionKeyEnvironmentVariable, "local index");
        try
        {
            if (accounts is not null)
            {
                using var credentials = HostEncryptionKeyProvider.FromEnvironment(accounts.EncryptionKeyEnvironmentVariable, "credential");
                if (CryptographicOperations.FixedTimeEquals(credentials.GetCurrentKey().Span, key.GetCurrentKey().Span))
                    throw new ArgumentException("Use a dedicated local index encryption key.");
            }
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    internal TcpSearchOptions SearchOptions(ITcpSearchIndexStore store, IKeyProvider keys) => new()
    {
        ReuseStableProjectedIndexes = true,
        MaximumCachedPartitions = MaximumCachedPartitions,
        LocalIndex = new()
        {
            Store = store,
            DatasetVersion = DatasetVersion,
            SearchIndexStartup = InterfaceDB.Engine.Indexes.IndexStartupStrategy.ValidateAndRepair,
            KeyProvider = keys,
            WriteBehindInterval = WriteBehindInterval,
            OnCheckpoint = static result =>
            {
                if (result is TcpSearchIndexCheckpointEvent.ReadFailed or TcpSearchIndexCheckpointEvent.WriteFailed)
                    Console.Error.WriteLine($"Local index checkpoint {result}.");
            }
        }
    };
}
