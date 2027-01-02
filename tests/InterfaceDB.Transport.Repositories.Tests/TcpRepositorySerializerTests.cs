// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Managed;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories.Resilient;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

public sealed partial class TcpRepositoryTests
{
    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task Serializer_ManagedCacheSharesCustomSerializerAndReopens(RepositoryReadPreference mode)
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_root, "master"));
        var manifest = Manifest() with { EnvelopeFormat = MarkerFormat };
        await using var host = await TcpStoreHost.StartAsync(HostOptions(store) with { Stores = [new("people", manifest, store)] });
        var serializer = new MarkerSerializer();
        var options = WithSerializer(host, serializer, manifest);
        var cachePath = Path.Combine(_root, "managed");
        LocalRemoteRepository<IRemotePerson> Open() => LocalRemoteRepositoryFactory.CreateWithTcp(new SegmentCoreManagedProvider<IRemotePerson>(),
            [options], cachePath, "parent-a", new PersonMapper(), mode, retryDelay: TimeSpan.FromMilliseconds(50));
        await using (var managed = Open())
        {
            await managed.InitializeAsync();
            await managed.SaveAsync(new RemotePerson { Name = "custom", Score = 7 });
            await using var remote = new TcpRepository<IRemotePerson>(options);
            await Until(async () => (await remote.QueryFirstAsync(_ => true))?.Score == 7);
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        Assert.AreEqual(7, (await reopened.QuerySingleAsync(_ => true)).Score);
    }
    [TestMethod]
    public async Task Serializer_ManagedRejectsMissingCustomImplementation()
    {
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenAsync(_root);
        await using var host = await Host(store);
        var options = Options(host, Token("parent-a"));
        options = options with { SerializerEnvelopeFormat = MarkerFormat,
            Connection = options.Connection with { Manifest = Manifest() with { EnvelopeFormat = MarkerFormat } } };
        Assert.ThrowsExactly<ArgumentException>(() => LocalRemoteRepositoryFactory.CreateWithTcp(new SegmentCoreManagedProvider<IRemotePerson>(),
            [options], Path.Combine(_root, "invalid-cache"), "parent-a", new PersonMapper(), RepositoryReadPreference.LocalFirst));
    }
}
