// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WriteOptions_TcpRequiresMatchingGuaranteesEvenForDiscovery(bool early)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenWithWriteOptionsAsync(_root,
            new(Acknowledgement: early ? WriteAcknowledgement.AfterWrite : WriteAcknowledgement.AfterFlush));
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { DefaultAccessPolicy = UnrestrictedDataAccessPolicy.Instance });
        var options = Options(host, Token("parent-a")).Connection;
        var delayed = options with { RequiredCapabilities = EncodedStoreCapabilities.AllAfterWrite };
        var wrong = early ? options : delayed;
        Assert.AreEqual(RemoteErrorCode.UnsupportedCapability,
            (await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
            {
                await using var rejected = await TcpEncodedEnvelopeStore.ConnectAsync(wrong);
            })).Code);
        Assert.AreEqual(RemoteErrorCode.UnsupportedCapability,
            (await Assert.ThrowsExactlyAsync<RemoteStoreException>(async () =>
                await TcpEncodedEnvelopeStore.DiscoverStoreAsync(wrong))).Code);
        var right = early ? delayed : options;
        Assert.IsNotNull(await TcpEncodedEnvelopeStore.DiscoverAsync(right));
        await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(right);
        Assert.AreEqual(right.RequiredCapabilities, client.Capabilities);
        await client.PutAsync("k", [9]);
        await client.FlushCommitsAsync();
        CollectionAssert.AreEqual(new byte[] { 9 }, await client.GetAsync("k"));
    }

    [TestMethod]
    public async Task WriteOptions_TcpTypedRepositoryPropagatesAcknowledgementAndRespectsPolicy()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenWithWriteOptionsAsync(_root,
            new(Acknowledgement: WriteAcknowledgement.AfterWrite));
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with
            { DefaultAccessPolicy = new SubjectDataAccessPolicy(EncodedStoreCapabilities.AllAfterWrite) });
        var original = Options(host, Token("parent-a"));
        var options = original with
            { Connection = original.Connection with { RequiredCapabilities = EncodedStoreCapabilities.AllAfterWrite } };
        Assert.ThrowsExactly<ArgumentException>(() => (options with
            { StoragePolicy = options.StoragePolicy with { DurabilityMode = StorageDurabilityMode.Durable } }).Validate());
        await using var writer = new TcpRepository<IRemotePerson>(options);
        Assert.AreEqual(StorageDurabilityMode.Performance, writer.CommitDurability);
        await writer.SaveAsync(new RemotePerson { Name = "writer", Score = 3 });
        Assert.AreEqual(3, (await writer.QuerySingleAsync(_ => true)).Score);
    }
}
