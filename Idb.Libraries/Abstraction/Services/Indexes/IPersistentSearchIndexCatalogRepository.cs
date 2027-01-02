// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>
/// Optional repository capability used to persist derived search-index values without making
/// the repository's storage format authoritative for query-engine internals.
/// </summary>
public interface IPersistentSearchIndexCatalogRepository
{
    /// <summary>
    /// False when derived index values must remain memory-only, for example when primary payloads
    /// are encrypted but the derived catalog has no equivalent protection.
    /// </summary>
    bool PersistentSearchIndexCatalogEnabled => true;

    // An optional authenticated binding for the complete derived catalog. Providers
    // without one cannot persist protected columns, even when persistence is enabled.
    internal IIndexCatalogProtection? CatalogProtection => null;

    /// <summary>
    /// Directory reserved for rebuildable search-index catalog files.
    /// </summary>
    string SearchIndexCatalogDirectory { get; }

    /// <summary>
    /// Initializes storage without eagerly materializing every payload.
    /// </summary>
    ValueTask InitializeForSearchIndexCatalogAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a stable identity for the current physical-key/locator set. A catalog is accepted
    /// only when this identity exactly matches the one captured during publication.
    /// </summary>
    ValueTask<SearchIndexStorageIdentity> GetSearchIndexStorageIdentityAsync(
        CancellationToken cancellationToken = default);
}

public readonly record struct SearchIndexStorageIdentity(
    int EntryCount,
    ReadOnlyMemory<byte> Fingerprint);
