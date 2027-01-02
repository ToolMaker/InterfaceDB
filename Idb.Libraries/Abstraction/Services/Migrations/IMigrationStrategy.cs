// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts.Migrations;

/// <summary>
/// Describes how migrations should be executed for a contract.
/// </summary>
public interface IMigrationStrategy<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// Gets the desired migration strategy.
    /// </summary>
    MigrationStrategyType StrategyType { get; }

    /// <summary>
    /// Streams objects after applying the configured initialization migration behavior.
    /// </summary>
    IAsyncEnumerable<TContract> OnInitializeAsync(CancellationToken cancellationToken = default);

    TContract Migrate(TContract objectInstance, CancellationToken cancellationToken = default);

    /// <summary>
    /// Migrates storage identified by an envelope before the legacy object must be materialized.
    /// </summary>
    ValueTask<TContract?> MigrateAsync(
        IObjectEnvelope<TContract> envelope,
        CancellationToken cancellationToken = default);
}
