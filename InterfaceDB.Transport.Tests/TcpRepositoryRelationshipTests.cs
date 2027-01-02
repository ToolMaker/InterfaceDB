// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Relationships;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AttributedLinkNeverSelectsALocalCopyInsteadOfTheRemoteRepository(bool remoteFirst)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "master"));
        await using var host = await Host(store);
        var services = new ServiceCollection();
        var options = Options(host, Token("parent-a"));
        if (remoteFirst) services.AddTcpRepository(options, "remote");
        services.AddSegmentCoreRepository<IPersonLink>(new LinkConfig(Path.Combine(_root, "links")));
        if (!remoteFirst) services.AddTcpRepository(options, "remote");

        await using (var remoteOnly = services.BuildServiceProvider())
            Assert.ThrowsExactly<NotSupportedException>(remoteOnly.ValidateStorageRelationships);

        services.AddSegmentCoreRepository<IRemotePerson>(new CacheConfig(Path.Combine(_root, "local"), "local"));
        await using (var mixed = services.BuildServiceProvider())
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(mixed.ValidateStorageRelationships).Message,
                "AddRelationship");

        services.AddRelationship<IPersonLink, IRemotePerson, string>(
            "Person", "links", "local", p => p.Person, person => person.Name);
        await using var mapped = services.BuildServiceProvider();
        mapped.ValidateStorageRelationships();
        Assert.AreEqual("local", mapped.GetRequiredKeyedService<RelationshipDefinition>("Person").Target);
    }

    private sealed class LinkScope : IRelationshipAccessPolicy
    {
        public ValueTask<RelationshipAccess?> AuthorizeAsync(RelationshipDefinition relationship, CancellationToken token)
            => ValueTask.FromResult<RelationshipAccess?>(new("parent-a"));
    }

    [TestMethod]
    public async Task RemoteRelationshipRequiresExplicitPermissionAndRereadsAfterDelete()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "master"));
        await using var host = await Host(store);
        var services = new ServiceCollection();
        services.AddTcpRepository(Options(host, Token("parent-a")), "remote");
        services.AddSegmentCoreRepository<IRemotePerson>(new CacheConfig(Path.Combine(_root, "local"), "local"));
        void Register(string name, RelationshipOptions? options = null) =>
            services.AddRelationship<IRemotePerson, IRemotePerson, string>(name, "local", "remote",
                x => x.Name, y => y.Name, options);
        var snapshots = new RelationshipOptions { AllowRemoteSnapshots = true };
        Register("default");
        Register("no-grant", snapshots);
        Register("people", snapshots);
        Register("bounded", snapshots with { MaximumObjects = 1 });
        services.AddKeyedSingleton<IRelationshipAccessPolicy>("people", new LinkScope());
        services.AddKeyedSingleton<IRelationshipAccessPolicy>("bounded", new LinkScope());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider;
        IRelationship<IRemotePerson, IRemotePerson, string> Link(string name) =>
            db.GetRequiredKeyedService<IRelationship<IRemotePerson, IRemotePerson, string>>(name);

        await Assert.ThrowsExactlyAsync<NotSupportedException>(async () => await Link("default").ExplainAsync());
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => Link("no-grant"));
        var local = db.GetRequiredKeyedService<IRepository<IRemotePerson>>("local");
        await local.SaveAsync(new RemotePerson { Name = "shared", Score = 1 });
        await using var writer = Client(host, "parent-a");
        var shared = await writer.SaveAsync(new RemotePerson { Name = "shared", Score = 2 });
        await writer.SaveAsync(new RemotePerson { Name = "only-remote", Score = 3 });
        var link = Link("people");
        var plan = await link.ExplainAsync();
        Assert.AreEqual(RelationshipKeyAccess.AuthorizedSnapshot, plan.Target.Access);
        Assert.AreEqual(RelationshipStrategy.FilteredHash, plan.Strategy);
        await Assert.ThrowsExactlyAsync<RelationshipLimitException>(async () => await Link("bounded").ExplainAsync());
        var result = await link.JoinAsync(targetFilter: x => x.Score == 2).SingleAsync();
        Assert.AreEqual(1, result.Source.Score);
        Assert.AreEqual(2, result.Target.Score);
        Assert.AreEqual(2, await link.SelectRelatedAsync((left, right) => right.Score).SingleAsync());
        Assert.IsTrue(await writer.DeleteAsync(shared));
        Assert.IsEmpty(await link.WhereRelatedAsync().ToListAsync());
        Assert.AreEqual(1, (await local.QueryManyAsync(_ => true).SingleAsync()).Score);
    }

    [TestMethod]
    public async Task TwoTcpEndpointsKeepTheirAuthorizedViewsAndRejectUnreadableSnapshotFields()
    {
        await using var leftStore = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "left"));
        await using var rightStore = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "right"));
        await using var leftHost = await Host(leftStore);
        await using var rightHost = await Host(rightStore);
        var services = new ServiceCollection();
        services.AddTcpRepository(Options(leftHost, Token("parent-a")), "left");
        services.AddTcpRepository(Options(rightHost, Token("parent-a")), "right");
        services.AddTcpRepository(Options(rightHost, Token("parent-a")) with
            { QueryAccessPolicy = new Visibility(nameof(IRemotePerson.Score)) }, "restricted");
        services.AddSingleton<IRelationshipAccessPolicy>(new LinkScope());
        foreach (var name in new[] { "right", "restricted" })
            services.AddRelationship<IRemotePerson, IRemotePerson, string>("link-" + name, "left", name,
                x => x.Name, y => y.Name, new() { AllowRemoteSnapshots = true });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider;
        await using var other = Client(rightHost, "parent-b");
        await other.SaveAsync(new RemotePerson { Name = "shared", Score = 99 });
        await db.GetRequiredKeyedService<IRepository<IRemotePerson>>("left").SaveAsync(new RemotePerson { Name = "shared" });
        var link = db.GetRequiredKeyedService<IRelationship<IRemotePerson, IRemotePerson, string>>("link-right");
        Assert.IsEmpty(await link.WhereRelatedAsync().ToListAsync());
        await db.GetRequiredKeyedService<IRepository<IRemotePerson>>("right")
            .SaveAsync(new RemotePerson { Name = "shared", Score = 2 });
        Assert.AreEqual(2, (await link.JoinAsync().SingleAsync()).Target.Score);

        var restricted = db.GetRequiredKeyedService<IRelationship<IRemotePerson, IRemotePerson, string>>("link-restricted");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await restricted.SelectRelatedAsync((a, b) => a.Name).ToListAsync());
    }

    private sealed class PauseOnce(ManualResetEventSlim resume) : IRelationshipPlanner
    {
        public TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts { get; private set; }

        public RelationshipStrategy Choose(RelationshipEstimate source, RelationshipEstimate target)
        {
            Attempts++;
            if (Captured.TrySetResult() && !resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return RelationshipStrategy.FilteredHash;
        }
    }

    [TestMethod]
    public async Task RemoteRelationshipDiscardsAnEntireAttemptAfterAConcurrentRevision()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "master"));
        await using var host = await Host(store);
        var services = new ServiceCollection();
        services.AddTcpRepository(Options(host, Token("parent-a")), "remote");
        services.AddSegmentCoreRepository<IRemotePerson>(new CacheConfig(Path.Combine(_root, "local"), "local"));
        services.AddRelationship<IRemotePerson, IRemotePerson, string>("people", "remote", "local",
            x => x.Name, y => y.Name, new() { AllowRemoteSnapshots = true });
        services.AddKeyedSingleton<IRelationshipAccessPolicy>("people", new LinkScope());
        using var resume = new ManualResetEventSlim();
        var planner = new PauseOnce(resume);
        services.AddKeyedSingleton<IRelationshipPlanner>("people", planner);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider;
        await db.GetRequiredKeyedService<IRepository<IRemotePerson>>("local").SaveAsync(new RemotePerson { Name = "shared" });
        await using var writer = Client(host, "parent-a");
        var saved = await writer.SaveAsync(new RemotePerson { Name = "shared", Score = 1 });
        var link = db.GetRequiredKeyedService<IRelationship<IRemotePerson, IRemotePerson, string>>("people");
        var query = Task.Run(async () => await link.JoinAsync().SingleAsync());
        try
        {
            await Task.WhenAny(query, planner.Captured.Task).WaitAsync(TimeSpan.FromSeconds(15));
            if (query.IsCompleted) await query;
            saved.Score = 2;
            await writer.SaveAsync(saved);
        }
        finally { resume.Set(); }
        Assert.AreEqual(2, (await query).Source.Score);
        Assert.AreEqual(2, planner.Attempts);
    }

    [StorageScope(VersionTag = "1.0.0")]
    public interface IPersonLink : IStoredContract<IPersonLink>
    {
        [StorageRelationship(typeof(IRemotePerson), nameof(IRemotePerson.Name))]
        string Person { get; set; }
    }

    private sealed class LinkConfig(string root) : IDbContractConfigDto<IPersonLink>
    {
        public string EnvelopeDICacheKey => "links";
        public string ContractName => "PersonLink";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string DataRoot => root;
        public string ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.SegmentCore;
        public StoragePolicy? StoragePolicy => null;
    }
}
