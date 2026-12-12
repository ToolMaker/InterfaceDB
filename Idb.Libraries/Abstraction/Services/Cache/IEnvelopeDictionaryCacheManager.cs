namespace Idb.Libraries.Abstractions.Services.Cache;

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
