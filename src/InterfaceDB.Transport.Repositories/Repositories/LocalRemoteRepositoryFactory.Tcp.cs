// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Contracts.Migrations;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Repositories.Synchronization;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Networking.Tcp.Managed;

public static partial class LocalRemoteRepositoryFactory
{
    /// <summary>Compose an application-selected local provider with a TCP repository and account-bound approvals.</summary>
    public static LocalRemoteRepository<T> CreateWithTcp<T>(IManagedLocalRepositoryProvider<T> localProvider,
        IEnumerable<TcpRepositoryOptions<T>> deployedVersions,
        string accountDirectory, string accountScope, IResilientEntityMapper<T> mapper,
        RepositoryReadPreference preference, IEnumerable<IMigration>? migrations = null,
        Func<CancellationToken, ValueTask>? validateAccessAsync = null, TimeSpan? retryDelay = null)
        where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(localProvider);
        ArgumentNullException.ThrowIfNull(deployedVersions);
        var options = deployedVersions.ToArray();
        if (options.Length == 0) throw new ArgumentException("Supply the deployed contract versions.", nameof(deployedVersions));
        foreach (var option in options)
        {
            option.Validate();
            if (option.Connection.Host != options[0].Connection.Host || option.Connection.Port != options[0].Connection.Port
                || option.Connection.TargetHost != options[0].Connection.TargetHost || option.Connection.StoreAlias != options[0].Connection.StoreAlias)
                throw new ArgumentException("All versions must use the same server authority and store alias.");
        }
        var declaration = StorageAccessPolicy.Find<T>();
        IRepositoryCursorStore scopes = declaration is null
            ? new FileRepositoryCursorStore(Path.Combine(accountDirectory, "remote-scope-approval.json"))
            : new AccountApprovals(Path.GetFullPath(accountDirectory));
        options = options.Select(option => option with
        {
            ScopeApprovalStore = option.ScopeApprovalStore ?? scopes,
            Connection = declaration is null ? option.Connection : option.Connection with
            {
                RequiredStorageAccess = declaration.DeclarationId,
                TokenProvider = option.Connection.TokenProvider is { } provider ? new BoundTokenProvider(provider) : null
            }
        }).ToArray();
        return Create(options.Select(ManagedRepositoryModel<T>.FromTcp),
            [localProvider], new TcpManagedRemoteRepositoryProvider<T>(model =>
                options.Single(option => option.Connection.Manifest == model.Manifest)),
            new TcpRepositoryVersionAuthority(options[0].Connection), new ManagedRepositorySettings(localProvider.Id, preference),
            accountDirectory, accountScope, mapper, migrations, validateAccessAsync, retryDelay);
    }

    private sealed class AccountApprovals(string root) : IRepositoryCursorStore
    {
        private FileRepositoryCursorStore For(string scope) =>
            new(Path.Combine(root, "remote-scope-" + ManagedSetupProtocol.Hash(scope) + ".json"));

        public ValueTask<string?> ReadAsync(string scope, CancellationToken cancellationToken = default)
            => For(scope).ReadAsync(scope, cancellationToken);
        public ValueTask WriteAsync(string scope, string cursor, CancellationToken cancellationToken = default)
            => For(scope).WriteAsync(scope, cursor, cancellationToken);
    }
}
