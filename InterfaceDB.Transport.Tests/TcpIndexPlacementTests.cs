// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.Serialization;
using InterfaceDB.Contracts;
using InterfaceDB.Engine.Caching;
using InterfaceDB.Engine.Indexes;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Memory;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Networking.Tcp.Search;
using InterfaceDB.Repositories;
using InterfaceDB.Serialization.MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(IndexLocation.Remote)]
    [DataRow(IndexLocation.Synchronized)]
    public async Task PlacedIndex_MaintainsNarrowTcpRowsAndReturnsSourceObjects(IndexLocation location)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        var config = new PlacementConfig();
        var manifest = Manifest() with { ContractIdentity = config.ContractName, IndexDefinitionHash = "label-and-source" };
        var registration = new TcpStoreRegistration("people", manifest, store);
        var serverFields = new FieldAccess { Allowed = int.MaxValue };
        var serverIndexes = new SearchFactoryProbe();
        var clientIndexes = new SearchFactoryProbe();
        if (location == IndexLocation.Remote)
            registration = registration.WithServerSearch(config,
                new BinaryObjectSerializer<IRemoteEntry>(runtimeTypeAllowlist: new(typeof(RemoteEntry))),
                new TcpSearchOptions { QueryAccessPolicy = serverFields, IndexFactory = serverIndexes });
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [registration] });
        var options = new TcpRepositoryOptions<IRemoteEntry>
        {
            Contract = config, RuntimeTypes = new(typeof(RemoteEntry)),
            Connection = Options(host, Token("parent-a")).Connection with { Manifest = manifest },
            StoragePolicy = StoragePolicy.Default with { ObjectCacheMode = StorageObjectCacheMode.MetadataOnly },
            UseServerSearch = location == IndexLocation.Remote,
            UseChangeTrackingForSearches = location == IndexLocation.Synchronized
        };
        await using var db = new ServiceCollection()
            .AddMemoryRepository<IRemotePerson>("source")
            .AddKeyedSingleton<IPropertyIndexFactory>("target", clientIndexes)
            .AddKeyedSingleton<IIndexRepositoryFactory>("target", clientIndexes)
            .AddTcpRepository(options, "target")
            .AddPlacedIndex<IRemotePerson, IRemoteEntry>("names", "source", "target",
                p => new RemoteEntry { Label = p.Name }, new() { Location = location, Startup = IndexStartupStrategy.ValidateAndRepair })
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var source = db.GetRequiredKeyedService<IRepository<IRemotePerson>>("source");
        var names = db.GetRequiredKeyedService<IPlacedIndex<IRemotePerson, IRemoteEntry>>("names");
        var row = await source.SaveAsync(new RemotePerson { Name = "One", Score = 17 });
        Assert.AreEqual(17, (await names.SearchAsync(r => r.Label == "One")).Single().Score);
        if (location == IndexLocation.Remote)
        {
            Assert.IsTrue(serverFields.Requests.Any(r => r.PropertyPath == nameof(IRemoteEntry.Label)));
            Assert.IsFalse(serverIndexes.Created.IsEmpty);
        }
        else
        {
            Assert.IsTrue(serverFields.Requests.IsEmpty);
            Assert.IsTrue(clientIndexes.Created.Any(i => i.Type == typeof(string) && i.Features.HasFlag(IndexFeatures.Exact)));
        }
        Assert.AreEqual(default(IndexRefresh), await names.SynchronizeAsync());
        row.Name = "Two";
        var updated = await source.SaveAsync(row);
        Assert.AreEqual(new IndexRefresh(false, 1, 1, 0), await names.SynchronizeAsync());
        Assert.IsEmpty(await names.SearchAsync(r => r.Label == "One"));
        Assert.AreEqual(17, (await names.SearchAsync(r => r.Label == "Two")).Single().Score);
        Assert.IsTrue(await source.DeleteAsync(updated));
        Assert.IsEmpty(await names.SearchAsync(r => r.Label == "Two"));
        var destination = db.GetRequiredKeyedService<IRepository<IRemoteEntry>>("target");
        Assert.IsNull(await destination.QueryFirstAsync(_ => true));
    }

    private sealed class PlacementConfig : IDbContractConfigDto<IRemoteEntry>
    {
        public string EnvelopeDICacheKey => "people";
        public string ContractName => "RemoteEntry";
        public string FileExtension => ".mpk";
        public string? ImplementationsPath => null;
        public string? ContractPath => null;
        public string? MigrationsPath => null;
        public string? DataRoot => null;
        public string? ActiveVersion => "1.0.0";
        public ContractRepositoryType RepositoryType => ContractRepositoryType.Remote;
        public StoragePolicy? StoragePolicy => null;
    }
}

[StorageScope(VersionTag = "1.0.0")]
public interface IRemoteEntry : IStoredContract<IRemoteEntry>, IPlacedIndexEntry
{
    [SearchIndex(SearchIndexMode.Exact)] string Label { get; set; }
}

public sealed class RemoteEntry : IRemoteEntry
{
    public string Label { get; set; } = "";
    public string SourceRecordId { get; set; } = "";
    public string IndexOwner { get; set; } = "";
    public long SourceRevision { get; set; }
    [IgnoreDataMember] public IObjectEnvelope<IRemoteEntry>? Envelope { get; private set; }
}
