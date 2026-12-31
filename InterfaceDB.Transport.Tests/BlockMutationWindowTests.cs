using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Repositories;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod, DoNotParallelize]
    [DataRow(TitanEdition.Full)]
    [DataRow(TitanEdition.Community)]
    public Task BatchMutationReads_TitanLargeEdit(TitanEdition edition)
        => VerifyLargeEditAsync("Titan", async limits =>
            await JournaledEncodedEnvelopeStore<BlockRecord, long>.OpenAsync(new BlockStoreFactory().Journal,
                _root, new BlockStoreOptions().ForEdition(edition), limits));

    [TestMethod, DoNotParallelize]
    public Task BatchMutationReads_OrionLargeEdit()
        => VerifyLargeEditAsync("Orion", async limits =>
            await JournaledEncodedEnvelopeStore<OrderedTreeRecord, long>.OpenAsync(
                new OrderedTreeStoreFactory().Journal, _root, new OrderedTreeStoreOptions(), limits));
}
