// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics.CodeAnalysis;

namespace InterfaceDB.Engine.Storage.Memory;

/// <summary>
/// Creates a private, empty repository for each set of indexed scalar rows.
/// The factory may be a singleton. A repository must never be shared across calls,
/// even for the same row type. The caller disposes each repository it obtains.
/// </summary>
public interface IIndexRepositoryFactory
{
    IIndexRepository<TRow> CreateIndexRepository<TRow>() where TRow : notnull;
}

/// <summary>
/// Resident physical-key storage for a search index. Keys use ordinal equality.
/// The index owner synchronizes the rows and property postings under one lock.
/// Reads can be concurrent. A writer has exclusive access. No backing store,
/// callbacks, contract serialization, logical key grouping or nested indexing.
/// </summary>
/// <remarks>
/// Treat rows as immutable. A replacement must leave previously observed rows intact.
/// Enumerate or copy only while the owner holds a read or write lock. Keep the same
/// iteration order for Keys, Rows and CopyTo until modified.
/// </remarks>
public interface IIndexRepository<TRow> : IDisposable where TRow : notnull
{
    int Count { get; }
    bool TryGetValue(string physicalKey, [MaybeNullWhen(false)] out TRow row);
    void Upsert(string physicalKey, TRow row);
    bool Remove(string physicalKey);
    void Clear();
    IEnumerable<string> Keys { get; }
    IEnumerable<KeyValuePair<string, TRow>> Rows { get; }
    void CopyTo(Span<KeyValuePair<string, TRow>> destination);
}
