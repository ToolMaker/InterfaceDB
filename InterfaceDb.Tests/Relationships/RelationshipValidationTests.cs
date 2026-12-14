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
public sealed class RelationshipValidationTests
{
    [TestMethod]
    public void RejectLossyPathsEncryptionExclusionsAmbiguityAndSelfBindingsAtRegistration()
    {
        var services = new ServiceCollection();
        Assert.ThrowsExactly<NotSupportedException>(() =>
            services.AddRelationship<IOrder, ICustomer, long>("x", "src", "dst", x => x.Id, x => x.Id));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            services.AddRelationship<IOrder, ICustomer, int>("x", "src", "dst", x => x.Id + 1, x => x.Id));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            services.AddRelationship<ISensitive, ICustomer, int>("x", "src", "dst", x => x.Protected.Id, x => x.Id));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            services.AddRelationship<ISensitive, ICustomer, string>("x", "src", "dst", x => x.Secret, x => x.Name));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            services.AddRelationship<ISensitive, ICustomer, int>("x", "src", "dst", x => x.Hidden.Id, x => x.Id));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            services.AddRelationship<ISensitive, ICustomer, int>("x", "src", "dst", x => x.Id, x => x.Id));
        Assert.ThrowsExactly<ArgumentException>(() =>
            services.AddRelationship<ICustomer, ICustomer, int>("x", "a", "a", x => x.Id, x => x.Id));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            services.AddRelationship<IOrder, ICustomer, int>("x", "src", "dst", x => x.Id, x => x.Id,
                new() { MaximumAttempts = 0 }));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            services.AddRelationship<IOrder, ICustomer, string>("x", "src", "dst",
                o => o.Envelope!.EnvelopeCacheKey, c => c.Name));
        Assert.IsEmpty(services);
        services.AddRelationship<IOrder, ICustomer, int>("x", "src", "dst", x => x.Id, x => x.Id);
        Assert.ThrowsExactly<ArgumentException>(() =>
            services.AddRelationship<ICustomer, IOrder, int>("x", "dst", "src", x => x.Id, x => x.Id));
    }

    [TestMethod]
    public async Task RejectUnapprovedSelectorsBindingsSideEffectsAndAliases()
    {
        using var fixture = new RelationshipFixture();
        fixture.Services.AddRelationship<IOrder, ICustomer, int?>("second", "orders", "other", x => x.CustomerId, y => y.Id);
        fixture.Services.AddKeyedSingleton<IRepository<ICustomer>>("other", (sp, _) => sp.Repo<ICustomer>("customers"));
        await using var db = fixture.Orders();
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        var other = scope.ServiceProvider.GetRequiredKeyedService<IRelationship<IOrder, ICustomer, int?>>("second");
        Assert.ThrowsExactly<NotSupportedException>(() => link.Source.Join(
            other.Target, x => x.CustomerId, y => y.Id, (o, _) => o.Id));
        Assert.ThrowsExactly<NotSupportedException>(() => link.Source.Join(
            link.Target, x => x.Id, y => y.Id, (o, _) => o.Id));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () =>
            await link.JoinAsync(x => ThrowIfCalled(x.Id)).CountAsync());
        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await other.JoinAsync().CountAsync());
    }

    [TestMethod]
    public async Task FanOutLimitIsCheckedBeforeFirstRowAndExistenceNeedsOnlyOneMatch()
    {
        using var fixture = new RelationshipFixture();
        await using var db = fixture.Orders(options: new() { MaximumResults = 2 });
        using var scope = db.CreateScope();
        var link = scope.Buyer();
        await db.Repo<IOrder>("orders").SaveAsync(new Order { CustomerId = 7 });
        await db.Repo<ICustomer>("customers").SaveManyAsync(Enumerable.Range(0, 500)
            .Select(i => new Customer { Id = 7, Name = i.ToString() }));
        var projected = 0;
        var query = link.Source.Join(link.Target, o => o.CustomerId, c => c.Id, (_, _) => ++projected);
        var error = await Assert.ThrowsExactlyAsync<RelationshipLimitException>(async () => await query.FirstAsync());
        Assert.AreEqual(nameof(RelationshipOptions.MaximumResults), error.Limit);
        Assert.AreEqual(0, projected);
        Assert.AreEqual(1, await link.WhereRelatedAsync().CountAsync());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await query.CountAsync(cancellation.Token));
    }

    [TestMethod]
    [DataRow("MaximumObjects")]
    [DataRow("MaximumKeyBytes")]
    [DataRow("MaximumCandidates")]
    [DataRow("MaximumSnapshotBytes")]
    public async Task RejectWorkBeyondConfiguredLimitAndReleaseFileLeases(string name)
    {
        var options = name switch
        {
            nameof(RelationshipOptions.MaximumObjects) => new RelationshipOptions { MaximumObjects = 1 },
            nameof(RelationshipOptions.MaximumKeyBytes) => new RelationshipOptions { MaximumKeyBytes = 1 },
            nameof(RelationshipOptions.MaximumCandidates) => new RelationshipOptions { MaximumCandidates = 1 },
            _ => new RelationshipOptions { MaximumSnapshotBytes = 1 }
        };
        using var fixture = new RelationshipFixture();
        var file = options.MaximumSnapshotBytes == 1;
        await using var db = fixture.Orders(file, file, options);
        using var scope = db.CreateScope();
        var orders = db.Repo<IOrder>("orders");
        await orders.SaveManyAsync([new Order { CustomerId = 4 }, new Order { CustomerId = 4 }]);
        await db.Repo<ICustomer>("customers").SaveAsync(new Customer { Id = 4 });
        var exception = await Assert.ThrowsExactlyAsync<RelationshipLimitException>(
            async () => await scope.Buyer().JoinAsync().FirstAsync());
        Assert.AreEqual(name, exception.Limit);
        await orders.SaveAsync(new Order { CustomerId = 4 });
    }

    private static bool ThrowIfCalled(int _) => throw new AssertFailedException("Predicate must not be called.");

    public interface IBase
    {
        int Id { get; }
    }

    [StorageScope]
    public interface ISensitive : IStoredContract<ISensitive>, IBase
    {
        new int Id { get; }
        [EncryptedStorageField] string Secret { get; }
        [EncryptedStorageField] ICustomer Protected { get; }
        [NotSearchIndexed] ICustomer Hidden { get; }
    }
}
