// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Adapters.Memory;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Benchmarks.Memory;

internal interface ITarget<T> : IAsyncDisposable where T : class, IFixtureModel
{
    ValueTask Put(T item);
    ValueTask PutMany(T[] items);
    ValueTask<T?> Get(string id);
    ValueTask<T[]> GetMany(string[] ids);
    ValueTask Delete(T item);
    ValueTask Flush() => ValueTask.CompletedTask;
    long? Pending => null;
    ValueTask<long?> ResidentBytes() => ValueTask.FromResult<long?>(null);
}

internal interface IQueries
{
    void CheckPlans() { }
    ValueTask<IIndexed[]> Search(Query query);
}

internal sealed record Query(string Name, Expression<Func<IIndexed, bool>> Filter, string Redis)
{
    // Small ASCII fixture. No case folding, linguistic comparisons or tokenization differences.
    internal static readonly Query[] All =
    [
        new("exact", x => x.Id == "k000072", "@id:{k000072}"),
        new("range", x => x.Score >= 200 && x.Score < 220, "@score:[200 219]"),
        new("prefix", x => x.Name.StartsWith("customer0000", StringComparison.Ordinal), "@name:{customer0000*}"),
        new("suffix", x => x.Name.EndsWith("end07", StringComparison.Ordinal), "@name:{*end07}"),
        new("team", x => x.Team == "team09", "@team:{team09}")
    ];
}

internal sealed class IndexedQueries(IRepository<IIndexed> repository, IIndexManager<IIndexed> manager) : IQueries
{
    public void CheckPlans()
    {
        foreach (var query in Query.All)
            if (!manager.ExplainSearch(query.Filter).UsesIndexes)
                throw new InvalidOperationException($"Expected an indexed plan for {query.Name}.");
    }

    public async ValueTask<IIndexed[]> Search(Query query) =>
        await repository.SearchManyAsync(query.Filter).ToArrayAsync();
}

// Byte controls encode and decode. Object controls copy a private scalar template
// on both operations. Neither returns the producer's mutable graph.
internal sealed class LocalCache(IMemoryCache? cache, bool objects = false) : ITarget<IItem>
{
    private readonly ConcurrentDictionary<string, object> _map = new(StringComparer.Ordinal);
    public ValueTask Put(IItem item)
    {
        object data = objects ? ((Item)item).DetachedCopy() : CachePayloads.Packed.Encode(item);
        if (cache is null) _map[item.Id] = data;
        else cache.Set(item.Id, data);
        return ValueTask.CompletedTask;
    }
    public async ValueTask PutMany(IItem[] items)
    {
        foreach (var value in items) await Put(value);
    }
    public ValueTask<IItem?> Get(string id)
    {
        object? entry = cache is null ? _map.GetValueOrDefault(id) : cache.Get(id);
        return ValueTask.FromResult<IItem?>(entry is null ? null :
            objects ? ((Item)entry).DetachedCopy() : CachePayloads.Packed.Decode((byte[])entry));
    }
    public async ValueTask<IItem[]> GetMany(string[] ids)
    {
        var result = new IItem[ids.Length];
        for (int i = 0; i < ids.Length; i++) result[i] = await Get(ids[i]) ?? throw new InvalidDataException();
        return result;
    }
    public ValueTask Delete(IItem item)
    {
        if (cache is null) _map.TryRemove(item.Id, out _);
        else cache.Remove(item.Id);
        return ValueTask.CompletedTask;
    }
    public ValueTask DisposeAsync() { cache?.Dispose(); return ValueTask.CompletedTask; }
}

internal sealed class RepositoryTarget<T>(ServiceProvider owner, IRepository<T> repository,
    IMemoryRepositoryControl<T>? control) : ITarget<T> where T : class, IStoredContract<T>, IFixtureModel
{
    internal ServiceProvider Owner => owner;
    internal IRepository<T> Repository => repository;
    public long? Pending => control?.Status.PendingChanges;
    public ValueTask Flush() => control?.FlushAsync() ?? ValueTask.CompletedTask;
    public async ValueTask Put(T value) => Check(await repository.SaveAsync(value), value);
    public async ValueTask PutMany(T[] values)
    {
        var saved = await repository.SaveManyAsync(values);
        if (saved.Count != values.Length) throw new InvalidDataException("Short batch.");
        for (int i = 0; i < values.Length; i++) Check(saved[i], values[i]);
    }
    private static void Check(T saved, T input)
    {
        if (saved.Envelope?.EnvelopeCacheKey != input.Values().Id || saved.Envelope!.RevisionTimestampUtcMicroseconds <= 0
            || input.Envelope?.RevisionTimestampUtcMicroseconds != saved.Envelope.RevisionTimestampUtcMicroseconds)
            throw new InvalidDataException("Missing or changed identity.");
    }
    public ValueTask<T?> Get(string id) => repository.QueryFirstByStorageKeyAsync(id);
    public async ValueTask<T[]> GetMany(string[] ids)
    {
        var result = new T[ids.Length];
        for (int i = 0; i < ids.Length; i++) result[i] = await Get(ids[i]) ?? throw new InvalidDataException("Missing key.");
        return result;
    }
    public async ValueTask Delete(T value)
    {
        if (!await repository.DeleteAsync(value)) throw new InvalidDataException("Missing deletion.");
    }
    public ValueTask DisposeAsync() => owner.DisposeAsync();
}

internal static class Targets
{
    // Leave the new property out of the ordinary Open<T> JIT body. The same
    // baseline workload can then run against a pre-option library in isolation.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static MemoryRepositoryOptions EnableScalarSnapshots(MemoryRepositoryOptions options)
        => options with { ReuseScalarSnapshots = true };

    internal static async ValueTask<RepositoryTarget<T>> Open<T>(string root, MemoryWriteMode? mode,
        StorageObjectCacheMode cache = StorageObjectCacheMode.MetadataOnly, bool notifications = false, bool physical = false,
        bool reuseScalarSnapshots = false)
        where T : class, IFixtureModel, IStoredContract<T>
    {
        var services = new ServiceCollection();
        var policy = StoragePolicy.Default with
        {
            UsePersistentSearchIndexCatalog = false,
            WatchStorageChanges = false,
            RaiseNotifications = physical,
            RepositoryNotifications = notifications ? new() { QueueCapacity = 12_000 } : null
        };
        var durable = policy with { DurabilityMode = StorageDurabilityMode.Durable };
        if (mode != MemoryWriteMode.MemoryOnly)
            services.AddSegmentCoreRepository(new Config<T>(root, durable), storageIdentityFactory: new ById<T>());
        if (mode is { } selected)
        {
            var options = new MemoryRepositoryOptions
            {
                Mode = selected, BackingRepositories = selected == MemoryWriteMode.MemoryOnly ? [] : ["disk"],
                MaximumDeliveryBatchSize = selected == MemoryWriteMode.MemoryOnly ? 1 : 128,
                MaximumPendingChanges = 12_000
            };
            if (reuseScalarSnapshots) options = EnableScalarSnapshots(options);
            services.AddMemoryRepository<T>("ram", options,
                (selected == MemoryWriteMode.WriteThrough ? durable : policy) with { ObjectCacheMode = cache }, new ById<T>());
        }
        var owner = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        try
        {
            var repository = owner.GetInterfaceDbRepository<T>(mode is null ? "disk" : "ram");
            await repository.InitializeAsync();
            return new(owner, repository, mode is null ? null : owner.GetRequiredKeyedService<IMemoryRepositoryControl<T>>("ram"));
        }
        catch { await owner.DisposeAsync(); throw; }
    }

    internal static IQueries Queries(RepositoryTarget<IIndexed> target) =>
        new IndexedQueries(target.Repository, target.Owner.GetRequiredKeyedService<IIndexManager<IIndexed>>("ram"));
}
