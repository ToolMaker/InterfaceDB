// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Synchronization;

namespace InterfaceDB.Networking.Tcp.Managed;

/// <summary>One immutable cache location for the lifetime of a managed repository.
/// Discovery supplies the account key before any provider, version receipt or cursor is opened.</summary>
internal sealed class ManagedCacheLocation(string directory, Func<string?>? accountKey = null) : IRepositoryCursorStore
{
    private readonly string _parent = Path.GetFullPath(directory);
    private string? _selected;
    private FileRepositoryCursorStore? _versions;
    internal Func<CancellationToken, ValueTask<string>>? ResolvePartitionAsync { get; init; }
    private string? _partition;
    private string? _partitionKey;

    internal static async ValueTask<string> PartitionAsync<T>(IRepository<T> remote, CancellationToken token)
        where T : class, IStoredContract<T>
    {
        if (remote is not IRepositoryCachePartition scoped)
            throw new NotSupportedException("A scoped interface requires a remote repository that enforces its access declaration and identifies its cache partition.");
        var partition = await scoped.GetCachePartitionAsync(token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(partition) || partition.Length > 256)
            throw new InvalidDataException("Invalid managed cache partition.");
        return partition;
    }

    internal async ValueTask VerifyAsync<T>(IRepository<T> remote, CancellationToken token) where T : class, IStoredContract<T>
    {
        if (ResolvePartitionAsync is null) return;
        // Remote-only maintenance can run without opening a local version receipt.
        var expected = _partition ?? await ResolvePartitionAsync(token).ConfigureAwait(false);
        if (expected != await PartitionAsync(remote, token).ConfigureAwait(false))
            throw new UnauthorizedAccessException("The selected contract version belongs to another account or dataset.");
    }

    private string? Select()
    {
        var name = ResolvePartitionAsync is null ? accountKey?.Invoke() :
            _partitionKey ?? throw new UnauthorizedAccessException("An approved cache partition is required.");
        if (accountKey is not null && name is null) return null;
        if (name is not null && (name.Length != 64 || name.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0))
            throw new InvalidDataException("Invalid approved cache key.");
        var root = name is null ? _parent : Path.Combine(_parent, name);
        if (Interlocked.CompareExchange(ref _selected, root, null) is { } prior && prior != root)
            throw new UnauthorizedAccessException("Create a new local and remote repository for the selected account and dataset.");
        return root;
    }

    internal string Root => Select() ?? throw new UnauthorizedAccessException("An approved cache identity is required.");
    private FileRepositoryCursorStore Versions => _versions ??= new(Path.Combine(Root, "running-version.json"));
    public async ValueTask<string?> ReadAsync(string scope, CancellationToken token = default)
    {
        if (ResolvePartitionAsync is not null && _partition is null)
        {
            _partition = await ResolvePartitionAsync(token).ConfigureAwait(false);
            _partitionKey = ManagedSetupProtocol.Hash(scope + "|" + _partition);
        }
        return Select() is null ? null : await Versions.ReadAsync(scope, token).ConfigureAwait(false);
    }
    public ValueTask WriteAsync(string scope, string cursor, CancellationToken token = default) =>
        Versions.WriteAsync(scope, cursor, token);
}
