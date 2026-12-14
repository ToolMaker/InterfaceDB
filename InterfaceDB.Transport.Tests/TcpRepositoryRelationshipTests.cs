using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Implementation.Extensions;
using Idb.Storage.SegmentCore;
using Idb.Transport;
using Idb.Transport.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Transport.Tests;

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
