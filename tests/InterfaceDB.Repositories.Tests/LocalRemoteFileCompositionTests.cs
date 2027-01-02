// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Repositories;
using InterfaceDB.Repositories.Resilient;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Repositories.Resilient;

public sealed partial class RealProviderCompositionTests
{
    [TestMethod]
    public async Task LocalRemoteCompositionIsolatesMutableRowsWhenTheProviderSharesInstances()
    {
        var local = new FakeMetadataRepository("preferred");
        var remote = new FakeMetadataRepository("peer");
        await using var repo = new ResilientRepository<TestEntity>(local, remote, new TestEntityMapper(),
            new ResilientRepositoryOptions<TestEntity>
            {
                ReadPreference = RepositoryReadPreference.LocalFirst, CacheScope = "dataset",
                EnableBackgroundSynchronization = false
            });
        await repo.SaveAsync(new TestEntity { Key = "one", Value = "saved", Tags = ["first"] });
        var read = await repo.QuerySingleAsync(row => row.Value == "saved");
        Assert.AreNotSame(local.Get("one"), read);
        Assert.IsNull(read.Envelope!.ExtensionMetadata);
        read.Tags.Add("unsaved");
        read.Value = "edited";
        var current = await repo.QuerySingleAsync(static _ => true);
        Assert.AreEqual("saved", current.Value);
        CollectionAssert.AreEqual(new[] { "first" }, current.Tags);
        Assert.IsNotNull(local.Get("one")!.Envelope!.ExtensionMetadata);
        Assert.IsTrue((await repo.SynchronizeAsync()).IsSuccessful);
        Assert.AreEqual("saved", remote.Get("one")!.Value);
        CollectionAssert.AreEqual(new[] { "first" }, remote.Get("one")!.Tags);
    }

    [TestMethod]
    [DataRow(RepositoryReadPreference.LocalFirst)]
    [DataRow(RepositoryReadPreference.RemoteFirst)]
    public async Task LocalRemoteCompositionWorksWithFileEndpointsWithoutTransport(RepositoryReadPreference mode)
    {
        var root = Path.Combine(Path.GetTempPath(), "idb-generic-composition-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var provider = CreateProvider(Path.Combine(root, "local"), Path.Combine(root, "remote"));
            var local = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>("physical-preferred");
            var remote = provider.GetRequiredKeyedService<IRepository<IRealProviderTestRecord>>("physical-peer");
            await using var repository = new ResilientRepository<IRealProviderTestRecord>(local, remote, new RealProviderTestMapper(),
                new ResilientRepositoryOptions<IRealProviderTestRecord>
                {
                    ReadPreference = mode, CacheScope = "dataset", EnableBackgroundSynchronization = false
                });
            var saved = await repository.SaveAsync(new RealProviderTestRecord { Key = "record", Value = "first", Tags = ["one"] });
            saved.Tags.Add("unsaved before synchronization");
            if (mode == RepositoryReadPreference.LocalFirst)
                Assert.IsNull(await remote.QueryFirstAsync(_ => true));
            var sync = await repository.SynchronizeAsync();
            Assert.IsTrue(sync.IsSuccessful, string.Join(Environment.NewLine, sync.Failures.Select(failure => failure.Exception)));
            var first = await remote.QuerySingleAsync(_ => true);
            Assert.AreEqual("first", first.Value);
            CollectionAssert.AreEqual(new[] { "one" }, first.Tags);
            var value = await repository.QuerySingleAsync(_ => true);
            value.Value = "second";
            value.Tags.Add("two");
            CollectionAssert.AreEqual(new[] { "one" }, (await repository.QuerySingleAsync(_ => true)).Tags);
            var edited = await repository.SaveAsync(value);
            value.Tags.Clear();
            edited.Tags.Add("unsaved after the edit");
            Assert.IsTrue((await repository.SynchronizeAsync()).IsSuccessful);
            var second = await remote.QuerySingleAsync(_ => true);
            Assert.AreEqual("second", second.Value);
            CollectionAssert.AreEqual(new[] { "one", "two" }, second.Tags);
            await repository.DeleteAsync(await repository.QuerySingleAsync(_ => true));
            Assert.IsTrue((await repository.SynchronizeAsync()).IsSuccessful);
            Assert.IsNull(await repository.QueryFirstAsync(_ => true));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
