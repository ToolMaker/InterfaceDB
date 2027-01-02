// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Text;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Security.Authorization;
using InterfaceDB.Serialization.MessagePack;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    private sealed class CustomerWrites : ITcpRecordWritePolicy<ITcpSearchCustomer>
    {
        public bool PrepareSave(DataAccessContext context, string id, ITcpSearchCustomer? current, ITcpSearchCustomer candidate)
            => context.Identity is not null;

        public bool AllowDelete(DataAccessContext context, string id, ITcpSearchCustomer current) => false;
    }

    private static readonly TcpRecordFields<ITcpSearchCustomer> CustomerView =
        new TcpRecordFields<ITcpSearchCustomer>("customer-v1", () => new TcpSearchCustomer())
            .Editable(x => x.Name).Editable(x => x.Score).Editable(x => x.Note);

    [TestMethod]
    public void ServerSearch_ProjectedPlanUsesOnlyTheDeclaredFieldsAndCombinesModes()
    {
        var translator = new TcpQueryTranslator<ITcpSearchCustomer>();
        var validator = new TcpQueryValidator<ITcpSearchCustomer>(TcpSearchField.Discover<ITcpSearchCustomer>(CustomerView), projected: true);
        // Note is visible but not indexed. Active is indexed but not in the view.
        var plan = translator.Plan(x => x.Note == "device-only" && x.Active &&
            ((x.Name.StartsWith("a", StringComparison.Ordinal) && x.Score >= 1) ||
             (x.Name.EndsWith("z", StringComparison.Ordinal) && x.Score == 0)), true, Bounds, CustomerView);
        Assert.IsTrue(plan.HasValue);
        var payload = plan.Value.Payload;
        var wire = Encoding.UTF8.GetString(payload);
        foreach (var local in new[] { "device-only", "Note", "Active" }) Assert.IsFalse(wire.Contains(local, StringComparison.Ordinal));
        var query = validator.Read(payload);
        Assert.IsFalse(query.First);
        var filter = query.Predicate.Compile();
        Assert.IsTrue(filter(new TcpSearchCustomer { Name = "abc", Score = 1 }));
        Assert.IsTrue(filter(new TcpSearchCustomer { Name = "xyz", Score = 0 }));
        Assert.IsFalse(filter(new TcpSearchCustomer { Name = "xyz", Score = 1 }));
        Assert.IsNull(translator.Plan(x => x.Note == "device-only" || x.Score > 0, false, Bounds, CustomerView));
        Assert.IsNull(translator.Plan(x => x.Note == "device-only" && x.Active, true, Bounds, CustomerView));
        Assert.IsTrue(translator.Plan(x => x.Score > 0, true, Bounds, CustomerView)!.Value.First);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ServerSearch_ProjectedAndPlainFilterLocalTermsAfterAllEligiblePages(bool projected, bool reuse)
    {
        await using var storage = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var store = new RecordTestStore(storage);
        var factory = new SearchFactoryProbe();
        var registration = projected
            ? new TcpStoreRegistration("people", Customers, store).WithRecordAccess(new CustomerConfig(),
                new BinaryObjectSerializer<ITcpSearchCustomer>(runtimeTypeAllowlist: new(typeof(TcpSearchCustomer))),
                CustomerView, new CustomerWrites()).WithServerSearch(new() { IndexFactory = factory, ReuseStableProjectedIndexes = reuse })
            : CustomerRegistration(store, factory);
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [registration] });
        var options = CustomerOptions(host);
        options = options with { Connection = options.Connection with { Limits = new() { MaximumPageItems = 2 } } };
        await using var db = new TcpRepository<ITcpSearchCustomer>(projected ? options.WithRecordAccess(CustomerView) : options);
        var input = Enumerable.Range(0, 10).Select(i => new TcpSearchCustomer
        {
            Name = "user-" + i, Score = i, Note = i is 0 or 8 ? "device-only" : "other"
        }).ToArray();
        await db.SaveManyAsync(input);
        var calls = new ConcurrentQueue<EncodedStoreRequest>();
        store.Completed = calls.Enqueue;
        // Runtime-built filters still fail before the first store operation.
        static Expression<Func<ITcpSearchCustomer, bool>> Invalid(bool or)
            => or ? x => x.Score >= 3 || x.Note == "other" : x => x.Score >= 3 && x.Note == "device-only";
        foreach (var or in new[] { true, false })
        {
            var error = Assert.ThrowsExactly<ArgumentException>(() => db.SearchManyAsync(Invalid(or)));
            StringAssert.Contains(error.Message, "Property 'Note' is not defined as a filter index");
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await db.QueryFirstAsync(Invalid(or)));
        }
        Assert.IsEmpty(calls);
        var first = await db.SearchManyAsync(x => x.Score >= 3).FirstOrDefaultAsync(x => x.Note == "device-only");
        Assert.AreEqual(8, first!.Score);
        Assert.AreEqual("user-8", first.Name);
        Assert.IsNotNull(first.Envelope);
        if (projected)
        {
            if (reuse)
                CollectionAssert.AreEquivalent(new[] { typeof(int), typeof(string) }, factory.Created.Select(i => i.Type).ToArray());
            else
                Assert.AreEqual((typeof(int), IndexFeatures.Range), factory.Created.Single());
            Assert.IsFalse(calls.Any(c => c.Command == EncodedStoreCommand.GetMany));
        }
        else
        {
            Assert.AreEqual(7, calls.Where(c => c.Command == EncodedStoreCommand.GetMany).Sum(c => c.Keys!.Length));
        }

        async Task Check(Expression<Func<ITcpSearchCustomer, bool>> filter, int candidates,
            Func<ITcpSearchCustomer, bool>? onClient = null)
        {
            calls.Clear();
            factory.Created.Clear();
            onClient ??= static _ => true;
            var actual = await db.QueryManyAsync(filter).Where(onClient).ToListAsync();
            CollectionAssert.AreEquivalent(input.Where(filter.Compile()).Where(onClient).Select(x => x.Score).ToArray(),
                actual.Select(x => x.Score).ToArray());
            if ((!projected || reuse) && candidates > 0)
                Assert.AreEqual(candidates, calls.Where(c => c.Command == EncodedStoreCommand.GetMany).Sum(c => c.Keys!.Length));
            if (projected) Assert.AreEqual(!reuse && candidates > 0, !factory.Created.IsEmpty);
        }

        await Check(x => (x.Name.StartsWith("user-8", StringComparison.Ordinal) && x.Score >= 1) ||
            (x.Name.EndsWith("0", StringComparison.Ordinal) && x.Score == 0), 2);
        if (projected && !reuse)
            CollectionAssert.AreEquivalent(new[]
            {
                (typeof(string), IndexFeatures.Prefix | IndexFeatures.Suffix),
                (typeof(int), IndexFeatures.Exact | IndexFeatures.Range)
            }, factory.Created.ToArray());
        await Check(x => x.Score >= 3, 7, x => x.Note == "device-only");
        await Check(x => x.Score >= 7 || x.Score < 2, 5,
            x => x.Score >= 7 ? x.Note == "device-only" : x.Note == "other");
        await Check(x => x.Score >= 2, 8, x => x.Score > 6 || x.Note == "other");
        await Check(_ => true, 0, x => x.Score >= 7 || x.Note == "device-only");
        await Check(_ => true, 0, x => x.Note == "device-only");
        Assert.IsNull(await db.SearchManyAsync(x => x.Score >= 3).FirstOrDefaultAsync(x => x.Note == "no-match"));
        first.Note = "saved";
        await db.SaveAsync(first);
        Assert.AreEqual("saved", (await db.SearchFirstAsync(x => x.Score == 8))!.Note);
    }

    [TestMethod]
    public void ServerSearch_NestedAndOrAlwaysReturnsASupersetOfTheLocalMatches()
    {
        var translator = new TcpQueryTranslator<ITcpSearchCustomer>();
        var validator = new TcpQueryValidator<ITcpSearchCustomer>(TcpSearchField.Discover<ITcpSearchCustomer>());
        var row = Expression.Parameter(typeof(ITcpSearchCustomer), "p");
        var score = Expression.GreaterThan(Expression.Property(row, nameof(ITcpSearchCustomer.Score)), Expression.Constant(0));
        var active = Expression.Property(row, nameof(ITcpSearchCustomer.Active));
        var note = Expression.Equal(Expression.Property(row, nameof(ITcpSearchCustomer.Note)), Expression.Constant("private"));
        Expression[] leaves = [score, active, note];
        var rows = Enumerable.Range(0, 8).Select(bits => new TcpSearchCustomer
        {
            Score = bits & 1, Active = (bits & 2) != 0, Note = (bits & 4) != 0 ? "private" : ""
        }).ToArray();
        // Both tree shapes, all four logical operator combinations and every
        // possible assignment of indexed and local-only conditions.
        Func<Expression, Expression, BinaryExpression>[] join = [Expression.AndAlso, Expression.OrElse];
        foreach (var a in leaves)
        foreach (var b in leaves)
        foreach (var c in leaves)
        foreach (var outer in join)
        foreach (var inner in join)
        foreach (var body in new[] { outer(inner(a, b), c), outer(a, inner(b, c)) })
        {
            var expression = Expression.Lambda<Func<ITcpSearchCustomer, bool>>(body, row);
            var plan = translator.Plan(expression, true, Bounds, null);
            var local = expression.Compile(preferInterpretation: true);
            // A missing plan means the client must receive the full authorized set.
            if (plan is not { } selected)
            {
                Assert.IsTrue(a == note || b == note || c == note);
                continue;
            }
            var query = validator.Read(selected.Payload);
            var server = query.Predicate.Compile(preferInterpretation: true);
            Assert.AreEqual(a != note && b != note && c != note, query.First);
            foreach (var item in rows)
                Assert.IsTrue(!local(item) || server(item), expression.ToString());
        }
    }

    private sealed class AppFilter
    {
        internal string Value = "caller-only";
        internal string Property => throw new InvalidOperationException("Do not run getters during translation.");
    }

    [TestMethod]
    public void ServerSearch_NestedCapturedLocalsAreReadFreshWithoutReadingApplicationMembers()
    {
        var value = "one";
        var app = new AppFilter();
        var translator = new TcpQueryTranslator<ITcpSearchCustomer>();
        var validator = new TcpQueryValidator<ITcpSearchCustomer>(TcpSearchField.Discover<ITcpSearchCustomer>());
        // Force two display classes, as in the asynchronous comparison runner.
        Expression<Func<ITcpSearchCustomer, bool>> Make(int score) => x => x.Name == value && x.Score == score;
        var filter = Make(1);
        var first = translator.Plan(filter, true, Bounds, null);
        Assert.IsTrue(first.HasValue && first.Value.First);
        var row = new TcpSearchCustomer { Name = "one", Score = 1 };
        Assert.IsTrue(validator.Read(first.Value.Payload).Predicate.Compile()(row));
        value = "two";
        var next = translator.Plan(filter, true, Bounds, null);
        Assert.IsTrue(next.HasValue && next.Value.First);
        Assert.IsFalse(validator.Read(next.Value.Payload).Predicate.Compile()(row));
        Assert.IsNull(translator.Plan(x => x.Name == app.Value, true, Bounds, null));
        Assert.IsNull(translator.Plan(x => x.Name == app.Property, true, Bounds, null));
        var mixed = translator.Plan(x => x.Name == app.Property && x.Score == 1, true, Bounds, null);
        Assert.IsTrue(mixed.HasValue && !mixed.Value.First);
        Assert.IsTrue(validator.Read(mixed.Value.Payload).Predicate.Compile()(row));
    }
}
