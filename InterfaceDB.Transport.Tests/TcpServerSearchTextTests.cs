// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[StorageScope(VersionTag = "1.0.0")]
public interface ITcpSearchCustomer : IStoredContract<ITcpSearchCustomer>
{
    [SearchIndex(SearchIndexMode.Exact | SearchIndexMode.Prefix | SearchIndexMode.Suffix | SearchIndexMode.Contains)]
    string Name { get; set; }
    [SearchIndex] int Score { get; set; }
    [SearchIndex] bool Active { get; set; }
    [NotSearchIndexed] string Note { get; set; }
}

public sealed class TcpSearchCustomer : ITcpSearchCustomer
{
    public string Name { get; set; } = "";
    public int Score { get; set; }
    public bool Active { get; set; }
    public string Note { get; set; } = "";
    [IgnoreDataMember] public IObjectEnvelope<ITcpSearchCustomer>? Envelope { get; private set; }
}

public sealed partial class TcpRepositoryTests
{
    private sealed class CustomerConfig : IDbContractConfigDto<ITcpSearchCustomer>
    {
        public string EnvelopeDICacheKey => "people";
        public string ContractName => "Customer";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => null;
        public string ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.Remote;
        public StoragePolicy? StoragePolicy => null;
    }

    private static readonly CompatibilityManifest Customers = Manifest() with
    {
        ContractIdentity = "Customer", ContractSchemaHash = "customers-v1", IndexDefinitionHash = "customers-index-v1"
    };

    private static TcpStoreRegistration CustomerRegistration(IEncodedEnvelopeStore store, IPropertyIndexFactory factory)
        => new TcpStoreRegistration("people", Customers, store).WithServerSearch(new CustomerConfig(),
            new BinaryObjectSerializer<ITcpSearchCustomer>(runtimeTypeAllowlist: new(typeof(TcpSearchCustomer))),
            new() { IndexFactory = factory });

    private TcpRepositoryOptions<ITcpSearchCustomer> CustomerOptions(TcpStoreHost host)
        => new()
        {
            Contract = new CustomerConfig(), RuntimeTypes = new(typeof(TcpSearchCustomer)),
            Connection = Options(host, Token("alice")).Connection with { Manifest = Customers }
        };

    private sealed class QueryFactory : IPropertyIndexFactory
    {
        internal readonly ConcurrentQueue<SearchComparisonOperator> Used = new();
        public IPropertyIndex Create(Type type, IndexFeatures features)
            => new TracedIndex(ManagedPropertyIndexFactory.Instance.Create(type, features), Used);

        private sealed class TracedIndex(IPropertyIndex index, ConcurrentQueue<SearchComparisonOperator> trace) : IPropertyIndex
        {
            public void Add(object value, string key) => index.Add(value, key);
            public void Remove(object value, string key) => index.Remove(value, key);
            public void Clear() => index.Clear();
            public void BeginBulkLoad() => index.BeginBulkLoad();
            public void CompleteBulkLoad() => index.CompleteBulkLoad();
            public bool TryNormalizeValue(object value, out object normalized) => index.TryNormalizeValue(value, out normalized);
            public HashSet<string>? BorrowExact(object value) => index.BorrowExact(value);
            public HashSet<string>? Search(SearchComparisonOperator op, object value)
            {
                var matches = index.Search(op, value);
                if (matches is not null) trace.Enqueue(op);
                return matches;
            }
            public int? EstimateCount(SearchComparisonOperator op, object value) => index.EstimateCount(op, value);
            public int? EstimateRange(ObjectRangeQuery query) => index.EstimateRange(query);
            public HashSet<string>? SearchRange(ObjectRangeQuery query) => index.SearchRange(query);
            public bool TryIntersect(HashSet<string> target, int total, SearchComparisonOperator op, object value)
                => index.TryIntersect(target, total, op, value);
            public bool TryIntersect(HashSet<string> target, int total, ObjectRangeQuery query)
                => index.TryIntersect(target, total, query);
            public void Dispose() => index.Dispose();
        }
    }

    [TestMethod]
    public async Task ServerSearch_IndexedTextRadixAndExactUseRealServerIndexesWithLinqExpressions()
    {
        var indexes = new QueryFactory();
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { Stores = [CustomerRegistration(store, indexes)] });
        var options = CustomerOptions(host);
        await using var services = new ServiceCollection().AddTcpRepository(options).BuildServiceProvider();
        var db = services.GetRequiredKeyedService<IRepository<ITcpSearchCustomer>>("people");
        var names = new[] { "Ada Smith", "Ben Smith", "Ada Jones", "Äda South", "Ada 🌍", "SMITH", "Café", "Cafe\u0301" };
        var input = names.Select((n, i) => new TcpSearchCustomer { Name = n, Score = i, Active = i % 2 == 0 }).ToArray();
        await db.SaveManyAsync(input);
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        async Task Check(Expression<Func<ITcpSearchCustomer, bool>> condition, SearchComparisonOperator? op = null)
        {
            calls.Clear();
            indexes.Used.Clear();
            var expected = input.Where(condition.Compile()).Select(x => x.Name).ToArray();
            var rows = await db.SearchManyAsync(condition).ToListAsync();
            CollectionAssert.AreEquivalent(expected, rows.Select(x => x.Name).ToArray());
            if (op is { } value) Assert.IsTrue(indexes.Used.Contains(value), $"Missing server index operation {value}.");
            Assert.AreEqual(expected.Length, calls.Where(x => x.Command == EncodedStoreCommand.GetMany).Sum(x => x.Keys!.Length));
        }
        string suffix = "Smith";
        await Check(p => p.Name == "Ada Smith", SearchComparisonOperator.Equal);
        await Check(p => p.Name.Equals("Ada Smith"), SearchComparisonOperator.Equal);
        await Check(p => p.Name.Equals("Ada Smith", StringComparison.Ordinal), SearchComparisonOperator.Equal);
        await Check(p => string.Equals(p.Name, "Ada Smith", StringComparison.Ordinal), SearchComparisonOperator.Equal);
        await Check(p => string.Equals("Ben Smith", p.Name), SearchComparisonOperator.Equal);
        await Check(p => p.Name.StartsWith("Ada", StringComparison.Ordinal), SearchComparisonOperator.StartsWith);
        await Check(p => p.Name.EndsWith(suffix, StringComparison.Ordinal), SearchComparisonOperator.EndsWith);
        suffix = "🌍";
        await Check(p => p.Name.EndsWith(suffix, StringComparison.Ordinal), SearchComparisonOperator.EndsWith);
        await Check(p => p.Name.Contains("mith", StringComparison.Ordinal), SearchComparisonOperator.Contains);
        await Check(p => p.Name.Contains("Jones"));
        await Check(p => p.Name != null && p.Name.EndsWith("Smith", StringComparison.Ordinal));
        await Check(p => p.Name.StartsWith("", StringComparison.Ordinal));
        await Check(p => p.Name.EndsWith("", StringComparison.Ordinal));
        await Check(p => p.Name.StartsWith("Ada") || p.Name.EndsWith("Smith"));
        await Check(p => p.Name.StartsWith("Café"));
        await Check(p => p.Name.EndsWith("é", StringComparison.CurrentCulture));
        await Check(p => p.Name != "SMITH" && p.Active && 1 < p.Score && p.Score <= 6);
        await Check(p => p.Name == "SMITH" || p.Score < 1 || !p.Active);
        await Check(p => p.Score > 1 && p.Score < 5 && p.Name.EndsWith("es", StringComparison.Ordinal));
        await Check(p => "nobody" == p.Name);
        long targetScore = 4;
        await Check(p => p.Score == targetScore, SearchComparisonOperator.Equal);
        Assert.IsFalse(calls.Any(x => x.Command == EncodedStoreCommand.Enumerate));
    }

    [TestMethod]
    public async Task ServerSearch_InstanceEqualsPreservesNullBehaviorAndRecoversAfterAnEdit()
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var indexes = new QueryFactory();
        await using var host = await TcpStoreHost.StartAsync(HostOptions(storage) with
            { Stores = [CustomerRegistration(storage, indexes)] });
        var options = CustomerOptions(host);
        await using var db = new TcpRepository<ITcpSearchCustomer>(options);
        await using var local = new TcpRepository<ITcpSearchCustomer>(options with { UseServerSearch = false });
        var row = await db.SaveAsync(new TcpSearchCustomer { Name = "Ada" });
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name.Equals("Ada")));
        Assert.IsTrue(indexes.Used.Contains(SearchComparisonOperator.Equal));

        row.Name = null!;
        row = await db.SaveAsync(row);
        indexes.Used.Clear();
        foreach (var reader in new[] { local, db })
            await Assert.ThrowsExactlyAsync<NullReferenceException>(async () =>
                await reader.SearchManyAsync(x => x.Name.Equals("Ada")).ToListAsync());
        Assert.IsTrue(indexes.Used.IsEmpty);
        Assert.IsNull(await db.SearchFirstAsync(x => x.Name != null && x.Name.Equals("Ada")));
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name == null));

        row.Name = "Ada";
        await db.SaveAsync(row);
        indexes.Used.Clear();
        Assert.IsNotNull(await db.SearchFirstAsync(x => x.Name.Equals("Ada", StringComparison.Ordinal)));
        Assert.IsTrue(indexes.Used.Contains(SearchComparisonOperator.Equal));
    }

    [TestMethod]
    public void ServerSearch_CultureMismatchDeclinesRatherThanChangingComparison()
    {
        var prior = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var translator = new TcpQueryTranslator<ITcpSearchCustomer>();
            var query = translator.Translate(x => x.Name.EndsWith("i"), false, new(10, 10000, 4096), null);
            Assert.IsNotNull(query);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var validator = new TcpQueryValidator<ITcpSearchCustomer>(TcpSearchField.Discover<ITcpSearchCustomer>());
            Assert.ThrowsExactly<SearchSemanticsMismatchException>(() => validator.Read(query));
        }
        finally { CultureInfo.CurrentCulture = prior; }
    }
}
