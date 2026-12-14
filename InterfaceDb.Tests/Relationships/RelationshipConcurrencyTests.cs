using Idb.Libraries.Implementation.Serialization;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Exceptions;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services;
using Idb.Libraries.Abstractions.Services.Indexes;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Extensions;
using Idb.Storage.SegmentCore;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDb.Tests.Relationships;


[TestClass]
public sealed class RelationshipConcurrencyTests
{
    [TestMethod]
    public async Task RecordOnEachSideChangesBetweenReads_NeverReturnAnImpossiblePair()
    {
        using var fixture = new RelationshipFixture();
        fixture.Add<IOrder>("orders");
        fixture.Add<ICustomer>("customers");
        fixture.Services.AddKeyedSingleton<IObjectSerializer<ICustomer>>("customers",
            (sp, key) => new PausingSerializer(sp.GetRequiredKeyedService<BinaryObjectSerializer<ICustomer>>(key)));
        fixture.Services.AddRelationship<IOrder, ICustomer, int?>("buyer", "orders", "customers", o => o.CustomerId, c => c.Id);
        await using var db = fixture.Build();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var orders = db.Repo<IOrder>("orders");
        var customers = db.Repo<ICustomer>("customers");
        var order = await orders.SaveAsync(new Order { Id = 1, CustomerId = 12 });
        var customer = await customers.SaveAsync(new Customer { Id = 5, Name = "Before" });
        await link.ExplainAsync();
        var pause = (PausingSerializer)db.GetRequiredKeyedService<IObjectSerializer<ICustomer>>("customers");
        pause.Armed = true;
        var projections = 0;
        var read = Task.Run(async () => await link.Source.Join(link.Target, x => x.CustomerId, y => y.Id,
            (x, y) => ++projections).ToListAsync());
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The old customer is no longer 5 before this order ever references 5.
            customer.Id = 7;
            customer.Name = "After";
            await customers.SaveAsync(customer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            order.CustomerId = 5;
            await orders.SaveAsync(order).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { pause.Release.TrySetResult(); }
        Assert.IsEmpty(await read.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.AreEqual(0, projections);
        Assert.IsEmpty(await link.WhereRelatedAsync().ToListAsync());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task StaleResultRetainsWriteConflictProtectionAndDoesNotPoisonSubsequentReads(bool file)
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders(file, file);
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var customers = db.Repo<ICustomer>("customers");
        await db.Repo<IOrder>("orders").SaveAsync(new Order { CustomerId = 7 });
        var original = await customers.SaveAsync(new Customer { Id = 7, Name = "Original" });
        var oldCopy = (await link.JoinAsync().SingleAsync()).Target;
        original.Name = "Winner";
        await customers.SaveAsync(original);
        oldCopy.Name = "Loser";
        await Assert.ThrowsExactlyAsync<WriteConflictException<ICustomer>>(() => customers.SaveAsync(oldCopy).AsTask());
        Assert.AreEqual("Winner", (await link.JoinAsync().SingleAsync()).Target.Name);
    }

    private sealed class PausingSerializer(IRevisionObjectSerializer<ICustomer> inner) : IRevisionObjectSerializer<ICustomer>
    {
        internal volatile bool Armed;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long ReadRevision(ReadOnlyMemory<byte> payload) => inner.ReadRevision(payload);
        public ValueTask<long> ReadRevisionAsync(Stream source, CancellationToken token = default)
            => inner.ReadRevisionAsync(source, token);
        public byte[] Serialize(IObjectEnvelope<ICustomer> envelope) => inner.Serialize(envelope);
        public IObjectEnvelope<ICustomer> Deserialize(byte[] data)
        {
            var envelope = inner.Deserialize(data);
            if (Armed && Entered.TrySetResult())
                Release.Task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            return envelope;
        }
    }
}
