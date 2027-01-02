// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    public enum Rank : byte { One = 1, Two = 2 }

    [StorageScope(VersionTag = "1.0.0"), SearchIndex]
    public interface IRow : IStoredContract<IRow>
    {
        string? Name { get; }
        int? Age { get; }
        byte Size { get; }
        char Initial { get; }
        long Count { get; }
        Rank Rank { get; }
        Rank? Optional { get; }
        float Rate { get; }
        double Fraction { get; }
        decimal Amount { get; }
        Guid Id { get; }
        DateTime Updated { get; }
        DateTimeOffset Expires { get; }
        TimeSpan Duration { get; }
        [NotSearchIndexed] int Hidden { get; }
    }

    public sealed record Row(string? Name, int? Age, Rank Rank, Rank? Optional, Guid Id) : IRow
    {
        [IgnoreDataMember] public IObjectEnvelope<IRow>? Envelope { get; private set; }
        public char Initial => Name?[0] ?? ' ';
        public long Count => Age ?? long.MaxValue;
        public byte Size => (byte)(Name?.Length ?? 0);
        public float Rate => Age ?? 1.25f;
        public double Fraction => Name is null ? double.NaN : 0.375d;
        public decimal Amount => Name is null ? 1.2m : 8.3750m;
        public DateTime Updated => DateTime.UnixEpoch.AddDays(Size);
        public DateTimeOffset Expires => new DateTimeOffset(Updated).ToOffset(TimeSpan.FromHours(2));
        public TimeSpan Duration => TimeSpan.FromHours(Size);
        public int Hidden => 8;
    }

    private static readonly SearchBounds Bounds = new(100, 65536, 2048);
    private static readonly TcpQueryTranslator<IRow> Translator = new();
    private static readonly TcpQueryValidator<IRow> Validator = new(TcpSearchField.Discover<IRow>());

    [TestMethod]
    public async Task ServerSearch_ScalarOperatorsAgreeWithTheOriginalPredicateAndPlanner()
    {
        var id = Guid.NewGuid();
        IRow[] rows = [new Row("Alice", 7, Rank.One, Rank.Two, id), new Row("Bob", 8, Rank.Two, null, Guid.Empty),
            new Row(null, null, Rank.One, Rank.One, Guid.Empty)];
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var config = new TestNoteConfig<IRow>();
        var manifest = Manifest() with { ContractIdentity = "Row", ContractSchemaHash = "row-v1" };
        var serializer = new BinaryObjectSerializer<IRow>(runtimeTypeAllowlist: new(typeof(Row)));
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
        {
            Stores = [new TcpStoreRegistration("people", manifest, store).WithServerSearch(config, serializer)]
        });
        await using var db = new TcpRepository<IRow>(new()
        {
            Contract = config, RuntimeTypes = new(typeof(Row)),
            Connection = Options(host, Token("alice")).Connection with { Manifest = manifest }
        });
        await db.SaveManyAsync(rows);
        int size = 5;
        long age = 7;
        var start = rows[0].Updated;
        var end = rows[1].Expires;
        var duration = TimeSpan.FromHours(2);
        Expression<Func<IRow, bool>>[] expressions =
        [
            x => x.Name == null, x => x.Name != null && x.Name.StartsWith("A", StringComparison.Ordinal),
            x => x.Name == "Bob" || x.Age == null, x => x.Age == age, x => x.Age >= 7, x => x.Size == size,
            x => x.Size > 1 && 5 >= x.Size, x => x.Initial == 'A', x => x.Initial <= 'A',
            x => x.Count == size, x => x.Count == long.MaxValue, x => x.Rank == Rank.One,
            x => x.Optional == Rank.Two, x => x.Optional == null, x => x.Rate == 1.25f,
            x => x.Fraction < 1d, x => x.Amount >= 8.3750m, x => x.Id == id,
            x => x.Updated >= start, x => x.Expires < end, x => x.Duration > duration
        ];
        foreach (var expression in expressions)
        {
            var payload = Translator.Translate(expression, false, Bounds, null);
            Assert.IsNotNull(payload, expression.ToString());
            var expected = rows.Where(expression.Compile()).Select(x => x.Name).ToArray();
            var actual = await db.SearchManyAsync(expression).ToListAsync();
            CollectionAssert.AreEquivalent(expected, actual.Select(x => x.Name).ToArray(), expression.ToString());
        }
    }

    [TestMethod]
    public async Task ServerSearch_FirstRangeSkipsNaNCandidateEvenWithoutResidualFilters()
    {
        // Sorted double keys include NaN before finite values, but NaN < 1 is false.
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var adapter = new RecordTestStore(storage);
        var config = new TestNoteConfig<IRow>();
        var manifest = Manifest() with { ContractIdentity = "Row", ContractSchemaHash = "row-v1" };
        var serializer = new BinaryObjectSerializer<IRow>(runtimeTypeAllowlist: new(typeof(Row)));
        await using var host = await TcpStoreHost.StartAsync(HostOptions(adapter) with
        {
            Stores = [new TcpStoreRegistration("people", manifest, adapter).WithServerSearch(config, serializer)]
        });
        await using var db = new TcpRepository<IRow>(new()
        {
            Contract = config, RuntimeTypes = new(typeof(Row)),
            Connection = Options(host, Token("alice")).Connection with { Manifest = manifest }
        });
        await db.SaveManyAsync([new Row(null, 1, Rank.One, null, Guid.Empty),
            new Row("finite", 2, Rank.Two, null, Guid.NewGuid())]);
        var calls = new System.Collections.Concurrent.ConcurrentQueue<EncodedStoreRequest>();
        adapter.Completed = calls.Enqueue;
        var cold = await db.SearchFirstAsync(row => row.Fraction < 1d);
        Assert.AreEqual("finite", cold?.Name);
        calls.Clear();
        var warm = await db.SearchFirstAsync(row => row.Fraction < 1d);
        Assert.AreEqual("finite", warm?.Name);
        Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
        Assert.AreEqual(1, calls.Where(x => x.Command == EncodedStoreCommand.GetMany).Sum(x => x.Keys!.Length));
    }

    private static string ThrowIfCalled => throw new InvalidOperationException("Translation executed application code.");

    [TestMethod]
    public void ServerSearch_UnsafeConversionsAndUnsupportedExpressionsRemainLocal()
    {
        var unrepresentable = 256;
        var oversized = new string('a', 1025);
        Expression<Func<IRow, bool>>[] expressions =
        [
            x => x.Name == ThrowIfCalled, x => x.Hidden == 8, x => x.Size == unrepresentable,
            x => (byte)x.Count == 7, x => (double)x.Count == 1.25, x => x.Name == oversized,
            x => x.Name!.EndsWith("a", StringComparison.OrdinalIgnoreCase), x => x.Name!.ToUpper() == "A",
            x => x.Name!.Equals("a", StringComparison.OrdinalIgnoreCase), x => x.Name!.Equals("a", StringComparison.CurrentCulture),
            x => x.Name!.Length == 2, x => x.Count == x.Size, x => x.Name == "\uD800"
        ];
        foreach (var expression in expressions)
            Assert.IsNull(Translator.Translate(expression, false, Bounds, null), expression.ToString());

        var row = Expression.Parameter(typeof(IRow));
        var name = Expression.Property(row, nameof(IRow.Name));
        var text = Expression.Constant("Bob");
        var inequality = typeof(string).GetMethod("op_Inequality", [typeof(string), typeof(string)])!;
        var opposite = Expression.Equal(name, text, false, inequality);
        foreach (var comparison in new[] { Expression.ReferenceEqual(name, text), opposite })
            Assert.IsNull(Translator.Translate(Expression.Lambda<Func<IRow, bool>>(comparison, row), false, Bounds, null));
    }

    [TestMethod]
    public void ServerSearch_MalformedAndOverBudgetExpressionsAreRejected()
    {
        var payload = Translator.Translate(x => x.Name == "Amy", false, Bounds, null)!;
        byte[][] invalid = [[], [0xc0], payload[..^1], [.. payload, 0], new byte[TcpSearchProtocol.MaximumBytes + 1]];
        foreach (var bytes in invalid)
        {
            var error = Assert.ThrowsExactly<RemoteStoreException>(() => Validator.Read(bytes));
            Assert.AreEqual(RemoteErrorCode.InvalidRequest, error.Code);
        }
        Expression<Func<IRow, bool>> part = r => r.Name == "a";
        var body = part.Body;
        for (int i = 0; i < TcpSearchProtocol.MaximumDepth; i++) body = Expression.OrElse(body, part.Body);
        var deep = Expression.Lambda<Func<IRow, bool>>(body, part.Parameters);
        Assert.IsNull(Translator.Translate(deep, false, Bounds, null));
    }
}
