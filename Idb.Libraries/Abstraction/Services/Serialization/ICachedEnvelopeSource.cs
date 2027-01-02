// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Engine.Caching;

/// <summary>
/// Optional repository capability for querying shared mutable objects without reading storage.
/// </summary>
public interface ICachedEnvelopeSource<TContract>
    where TContract : class, IStoredContract<TContract>
{
    /// <summary>
    /// True when all repository reads isolate callers from the committed cache. Indexes
    /// then describe every searchable value; unsaved caller edits never require a cache scan.
    /// Custom providers retain the shared-object behavior unless they implement this guarantee.
    /// </summary>
    bool IsolatesCachedReads => false;

    /// <summary>
    /// Enumerates physical keys and currently live cached objects. Must not hydrate missing
    /// objects or return deleted/replaced cache entries. Enumeration has ordinary concurrent
    /// read semantics; each returned object is strongly referenced while the caller uses it.
    /// </summary>
    IEnumerable<KeyValuePair<string, TContract>> EnumerateCachedObjects();
}
