using System.Text;
using System.Text.Json;
using MessagePack;

namespace MemoryBench;

internal interface IFixtureEdit<in T> { void Attach(T current); }

internal interface ICachePayload<T> where T : class, IFixtureModel
{
    bool Json { get; }
    T Decode(byte[] data);
    byte[] Encode(T value);
}

internal sealed class PackedItem : ICachePayload<IItem>
{
    public bool Json => false;
    public IItem Decode(byte[] data) => MessagePackSerializer.Deserialize<Item>(data);
    public byte[] Encode(IItem value) => MessagePackSerializer.Serialize((Item)value);
}

internal sealed class JsonItem : ICachePayload<IIndexed>
{
    public bool Json => true;
    public IIndexed Decode(byte[] data) => JsonSerializer.Deserialize<Indexed>(data) ?? throw new InvalidDataException("Missing item.");
    public byte[] Encode(IIndexed value) => JsonSerializer.SerializeToUtf8Bytes((Indexed)value);
}

internal static class CacheProtocol
{
    internal static byte[] Word(string text) => Encoding.UTF8.GetBytes(text);
    internal static string[] Search(Query query) => ["FT.SEARCH", "ix", query.Redis, "LIMIT", "0", "10000", "DIALECT", "2"];
    internal static readonly string[] Create = ["FT.CREATE", "ix", "ON", "JSON", "PREFIX", "1", "k", "SCHEMA",
        "$.Id", "AS", "id", "TAG", "CASESENSITIVE",
        "$.Name", "AS", "name", "TAG", "CASESENSITIVE", "WITHSUFFIXTRIE",
        "$.Team", "AS", "team", "TAG", "CASESENSITIVE",
        "$.Score", "AS", "score", "NUMERIC"];
    internal static byte[] WrapJson(byte[] json) => [(byte)'[', .. json, (byte)']'];
    internal static byte[] UnwrapJson(byte[] json)
        => json is [(byte)'[', .., (byte)']'] ? json[1..^1] : throw new InvalidDataException("Expected a JSON array.");
}
