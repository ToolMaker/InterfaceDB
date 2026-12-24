using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Serialization;
using MessagePack;
using System.Text.Json.Serialization;

namespace MemoryBench;

public interface IFixtureModel
{
    IFields Values();
}

public interface IFields : IFixtureModel
{
    string Id { get; set; }
    string Name { get; set; }
    int Score { get; set; }
    string Team { get; set; }
    string Note { get; set; }
    int Version { get; set; }
}

// Separate contracts keep secondary index work out of the key-only comparison.
[StorageScope(VersionTag = "1.0.0")]
public interface IItem : IFields, IStoredContract<IItem> { }

[StorageScope(VersionTag = "1.0.0")]
public interface IIndexed : IFixtureModel, IStoredContract<IIndexed>
{
    [SearchIndex(SearchIndexMode.Exact)] string Id { get; set; }
    [SearchIndex(SearchIndexMode.Prefix | SearchIndexMode.Suffix)] string Name { get; set; }
    [SearchIndex(SearchIndexMode.Range)] int Score { get; set; }
    [SearchIndex(SearchIndexMode.Exact)] string Team { get; set; }
    string Note { get; set; }
    int Version { get; set; }
}

[MessagePackObject]
public sealed class Item : IItem, IFixtureEdit<IItem>
{
    // The controls below use this fixture's six immutable scalar fields. Never clone a
    // storage envelope into an in-process dictionary or Microsoft MemoryCache.
    internal Item DetachedCopy()
    {
        if (Envelope is not null) throw new InvalidOperationException("Unexpected attached control row.");
        return (Item)MemberwiseClone();
    }
    public IFields Values() => this;
    [Key(0)] public string Id { get; set; } = "";
    [Key(1)] public string Name { get; set; } = "";
    [Key(2)] public int Score { get; set; }
    [Key(3)] public string Team { get; set; } = "";
    [Key(4)] public string Note { get; set; } = "";
    [Key(5)] public int Version { get; set; }
    [IgnoreMember, JsonIgnore] public IObjectEnvelope<IItem>? Envelope { get; private set; }
    void IFixtureEdit<IItem>.Attach(IItem current) => Envelope = current.Envelope;
}

[MessagePackObject]
public sealed class Indexed : IIndexed, IFields, IFixtureEdit<IIndexed>
{
    public IFields Values() => this;
    [Key(0)] public string Id { get; set; } = "";
    [Key(1)] public string Name { get; set; } = "";
    [Key(2)] public int Score { get; set; }
    [Key(3)] public string Team { get; set; } = "";
    [Key(4)] public string Note { get; set; } = "";
    [Key(5)] public int Version { get; set; }
    [IgnoreMember, JsonIgnore] public IObjectEnvelope<IIndexed>? Envelope { get; private set; }
    void IFixtureEdit<IIndexed>.Attach(IIndexed current) => Envelope = current.Envelope;
}

internal sealed record Config<T>(string DataRoot, StoragePolicy StoragePolicy,
    ContractRepositoryType RepositoryType = ContractRepositoryType.SegmentCore,
    StorageObjectCardinality ObjectCardinality = StorageObjectCardinality.Single) : IDbContractConfigDto<T>
    where T : class, IStoredContract<T>
{
    public string EnvelopeDICacheKey => "disk";
    public string ContractName => typeof(T).Name;
    public string FileExtension => ".mpk";
    public string? ImplementationsPath => null;
    public string? ContractPath => null;
    public string? MigrationsPath => null;
    public string ActiveVersion => "1.0.0";
}

internal sealed class ById<T> : IEnvelopeStorageIdentityFactory<T> where T : class, IStoredContract<T>, IFixtureModel
{
    public StorageObjectCardinality ObjectCardinality => StorageObjectCardinality.Single;
    public void InitEnvelope(IObjectEnvelope<T> envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.EnvelopeCacheKey))
            envelope.InitializeStorageKey(envelope.ObjectInstance!.Values().Id);
    }
}

internal static class Data
{
    internal static string Id(int n) => $"k{n:D6}";

    internal static T Create<T>(int n, int version = 1) where T : IFields, new() => new()
    {
        Id = Id(n),
        Name = $"customer{n:D6}end{n % 100:D2}",
        Score = (n * 37) % 1000,
        Team = $"team{n % 64:D2}",
        Note = $"payload {n} " + new string((char)('a' + n % 26), 96 + n % 32),
        Version = version
    };

    internal static void Check(IFixtureModel? value, IFixtureModel oracle)
    {
        var actual = value?.Values();
        var expected = oracle.Values();
        if (actual is null || actual.Id != expected.Id || actual.Name != expected.Name || actual.Team != expected.Team
            || actual.Score != expected.Score || actual.Note != expected.Note || actual.Version != expected.Version)
            throw new InvalidDataException($"Incorrect value for {expected.Id} at version {expected.Version}.");
    }

    internal static void CheckSet(IFixtureModel[] result, IReadOnlyDictionary<string, IFields> expected)
    {
        if (result.Length != expected.Count) throw new InvalidDataException($"Expected {expected.Count} objects and received {result.Length}.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in result)
        {
            if (!seen.Add(item.Values().Id)) throw new InvalidDataException("Duplicate item.");
            Check(item, expected[item.Values().Id]);
        }
    }
}
