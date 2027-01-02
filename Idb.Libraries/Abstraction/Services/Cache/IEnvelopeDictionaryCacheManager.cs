// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Caching;

public interface IEnvelopeDictionaryCacheManager<TKey, TValue> : IDictionary<TKey, TValue>
    where TKey : notnull
{
    int GetGroupCount(TKey groupKey);

    IReadOnlyList<TValue> GetGroup(TKey groupKey);

    bool TryGetGroup(TKey groupKey, out IReadOnlyList<TValue> values);

    void AddOrUpdate(TKey physicalKey, TKey groupKey, TValue value);
}

// Optional capability of caches whose lookups may run on independent workers.
// Custom cache implementations retain sequential access by default.
internal interface IConcurrentEnvelopeLookup { }
