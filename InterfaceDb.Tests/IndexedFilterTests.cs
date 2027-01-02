// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;
using static InterfaceDB.Development.Tests.Repositories.RepositoryNotificationTests;

namespace InterfaceDB.Development.Tests.Repositories;

[TestClass]
public sealed class IndexedFilterTests
{
    // Build the invalid expressions outside the call. The IDE protects source
    // callers; dynamic expression builders and other .NET languages need the runtime guard.
    private static Expression<Func<IRecord, bool>> Invalid()
        => row => row.Id == "missing" && (row.Value > 4 || row.Names.Contains("hidden"));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AllPublicQueriesRejectEvenAnUnreachableTermOnAnEmptyStore(bool segment)
    {
        await using var fixture = new Fixture(segment);
        var repo = fixture.Repository;
        var manager = fixture.Services.GetRequiredKeyedService<IIndexManager<IRecord>>("notifications");
        var plain = new PassthroughIndexManager<IRecord>(
            fixture.Services.GetRequiredKeyedService<IEnvelopeRepository<IRecord>>("notifications"));
        foreach (var engine in new IIndexManager<IRecord>[] { manager, plain })
        {
            Assert.ThrowsExactly<ArgumentException>(() => engine.QueryAsync(Invalid()));
            Assert.ThrowsExactly<ArgumentException>(() => engine.SearchAsync(Invalid()));
            Assert.ThrowsExactly<ArgumentException>(() => engine.ExplainSearch(Invalid()));
        }
        var error = Assert.ThrowsExactly<ArgumentException>(() => repo.QueryManyAsync(Invalid()));
        StringAssert.Contains(error.Message, "Property 'Names' is not defined as a filter index");
        Assert.ThrowsExactly<ArgumentException>(() => repo.SearchManyAsync(Invalid()));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => repo.QueryAsync(Invalid()).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => repo.QueryFirstAsync(Invalid()).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => repo.QuerySingleAsync(Invalid()).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => repo.QuerySingleOrDefaultAsync(Invalid()).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => repo.SearchFirstAsync(Invalid()).AsTask());
        static Expression<Func<Record, bool>> Typed() => row => row.Bytes.Length > 0;
        Assert.ThrowsExactly<ArgumentException>(() => repo.QueryManyAsync<Record>(Typed()));
        Assert.ThrowsExactly<ArgumentException>(() => repo.SearchManyAsync<Record>(Typed()));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => repo.QueryFirstAsync<Record>(Typed()).AsTask());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClientWhereReceivesOnlyMatchingRowsAndCanUseNonIndexedValues(bool segment)
    {
        await using var fixture = new Fixture(segment);
        var repo = fixture.Repository;
        await repo.InitializeAsync();
        await repo.SaveManyAsync([
            new Record { Id = "skip", Value = 1, Names = ["local"] },
            new Record { Id = "one", Value = 2, Names = ["other"] },
            new Record { Id = "two", Value = 3, Names = ["local"] }]);
        var options = new { Minimum = 2 };
        var seen = new List<string>();
        bool ClientOnly(IRecord item)
        {
            seen.Add(item.Id);
            return item.Names.Contains("local");
        }
        var results = repo.QueryManyAsync(row => row.Value >= options.Minimum).Where(ClientOnly);
        Assert.IsEmpty(seen, "Client filters are lazy.");
        Assert.AreEqual("two", (await results.SingleAsync()).Id);
        CollectionAssert.AreEquivalent(new[] { "one", "two" }, seen);
        Assert.AreEqual("one", (await repo.SearchManyAsync(x => x.Value >= 2).Where(x => x.Names.Contains("other")).SingleAsync()).Id);
        Assert.AreEqual("two", (await repo.QuerySingleAsync<Record>(x => x.Id == "two")).Id);
        Assert.AreEqual(3, await repo.QueryManyAsync(_ => true).CountAsync());
    }

    [TestMethod]
    public void RejectsHiddenSlotsAndOpaqueRowAccessWithoutExecutingUserCode()
    {
        var ran = false;
        Func<Person, bool> opaque = person => { ran = true; return person.Note.Length > 0; };
        void Validate(Expression<Func<Person, bool>> filter) => SearchIndexMetadata.ValidateFilter<IPerson, Person>(filter);
        Validate(x => x.Name.Length > 2 && x.Address.City.StartsWith("A", StringComparison.Ordinal));
        Validate(x => x.Score.HasValue && x.Score.Value > 2);
        Assert.ThrowsExactly<ArgumentException>(() => Validate(x => x.Note.Length > 1));
        Assert.ThrowsExactly<ArgumentException>(() => Validate(x => x.Address.Hidden));
        Assert.ThrowsExactly<ArgumentException>(() => Validate(x => ((IDifferent)x).Name == "shadow"));
        Assert.ThrowsExactly<ArgumentException>(() => Validate(x => opaque(x)));
        Assert.IsFalse(ran);
        Assert.ThrowsExactly<ArgumentException>(() =>
            SearchIndexMetadata.ValidateFilter<IPerson, Shadow>(x => x.Name == "unrelated"));
    }

    [TestMethod]
    public void TypeScopeExclusionsAndEffectiveModesComeFromTheRealCatalog()
    {
        void Validate(Expression<Func<IScoped, bool>> filter) => SearchIndexMetadata.ValidateFilter<IScoped, IScoped>(filter);
        Validate(x => x.Score > 0);
        Assert.ThrowsExactly<ArgumentException>(() => Validate(x => x.Note.Length > 0));
        Assert.ThrowsExactly<ArgumentException>(() => Validate(x => x.Secret != null));
        Assert.ThrowsExactly<ArgumentException>(() => Validate(x => x.BadMode != 0));
        Assert.ThrowsExactly<ArgumentException>(() =>
            SearchIndexMetadata.ValidateFilter<IAmbiguous, IAmbiguous>(x => ((ILeft)x).Code == 1));
    }

    [TestMethod]
    public void InheritedIndexesRespectScopeAndPrivateAccessors()
    {
        SearchIndexMetadata.ValidateFilter<IDerived, IDerived>(row => row.Inherited == 1);
        SearchIndexMetadata.ValidateFilter<IOptOut, IOptOut>(row => row.Explicit == 1);
        Assert.ThrowsExactly<ArgumentException>(() =>
            SearchIndexMetadata.ValidateFilter<IOptOut, IOptOut>(row => row.Inherited == 1));
        Assert.IsFalse(SearchIndexMetadata.HasIndexes(typeof(WriteOnly)));
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => SearchIndexMetadata.HasIndexes(typeof(IRecursive)));
        StringAssert.Contains(error.Message, "Parent.Parent");
    }

    [SearchIndex] private interface IBase
    {
        int Inherited { get; }
        [SearchIndex] int Explicit { get; }
    }
    private interface IDerived : IBase { }
    [NotSearchIndexed] private interface IOptOut : IBase { }
    [SearchIndex] private sealed class WriteOnly { public int Value { private get; set; } }
    private interface IRecursive { [SearchIndex] IRecursive Parent { get; } }

    private interface IPerson
    {
        [SearchIndex] string Name { get; }
        [SearchIndex] Address Address { get; }
        [SearchIndex] int? Score { get; }
        string Note { get; }
    }

    private interface IDifferent { string Name { get; } }
    private class Person : IPerson, IDifferent
    {
        public string Name => "name";
        string IDifferent.Name => "other";
        public Address Address => new();
        public int? Score => null;
        public string Note => "client";
    }
    private sealed class Shadow : Person { public new string Name => "shadow"; }
    private sealed class Address
    {
        public string City => "Athens";
        [NotSearchIndexed] public bool Hidden => true;
    }

    [SearchIndex]
    private interface IScoped
    {
        int Score { get; }
        [NotSearchIndexed] string Note { get; }
        [EncryptedStorageField] string Secret { get; }
        [SearchIndex(SearchIndexMode.Prefix)] int BadMode { get; }
    }
    private interface ILeft { [SearchIndex] int Code { get; } }
    private interface IRight { [SearchIndex] int Code { get; } }
    private interface IAmbiguous : ILeft, IRight { }
}
