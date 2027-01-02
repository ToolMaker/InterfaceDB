// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Revisions;
using InterfaceDB.Repositories.Envelopes;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Tests.Storage.Atlas;

public sealed partial class AtlasCoreProviderTests
{
    [TestMethod]
    public async Task ScanRevisionBookkeeping_MaterializationSeedsRevisionWithoutSecondPayloadParse()
    {
        using var root = new ProviderTemporaryDirectory();
        var config = new ProviderConfig(root.Path);
        var options = ProviderOptions();
        Dictionary<string, long> revisions;
        await using (var writer = BuildProvider(config, options))
        {
            var saved = await writer.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>()
                .WriteManyAsync(CreateRecords(8));
            revisions = saved.ToDictionary(x => x.Id, x => x.Envelope!.RevisionTimestampUtcMicroseconds);
        }

        var serializer = new CountingObjectSerializer();
        await using var reader = BuildProvider(config, options, serializer: serializer);
        var envelopes = reader.GetRequiredService<IEnvelopeRepository<IAtlasProviderRecord>>();
        await envelopes.InitializeAsync();
        var readsBefore = serializer.ReadRevisionCount;
        var materializedBefore = serializer.DeserializeCount;
        var scanned = new List<IAtlasProviderRecord>();
        await foreach (var envelope in envelopes.EnumerateAsync())
        {
            var entity = envelope.ObjectInstance!;
            Assert.AreSame(envelope, entity.Envelope);
            Assert.AreEqual(revisions[entity.Id], envelope.RevisionTimestampUtcMicroseconds);
            scanned.Add(entity);
        }
        Assert.AreEqual(8, scanned.Count);
        Assert.AreEqual(materializedBefore + 8, serializer.DeserializeCount);
        Assert.AreEqual(readsBefore, serializer.ReadRevisionCount);

        var current = scanned[0];
        var stale = (await envelopes.GetPhysicalAsync(current.Envelope!.EnvelopeCacheKey))!.ObjectInstance!;
        Assert.AreNotSame(current, stale, "Metadata-only reads still create independent objects.");
        current.Score = 99;
        var savedCurrent = await envelopes.WriteAsync(current);
        Assert.IsTrue(savedCurrent.Envelope!.RevisionTimestampUtcMicroseconds > revisions[current.Id]);
        Assert.AreEqual(readsBefore, serializer.ReadRevisionCount, "The scan seeded the committed revision for the write guard.");
        stale.Score = 100;
        await Assert.ThrowsExactlyAsync<WriteConflictException<IAtlasProviderRecord>>(() => envelopes.WriteAsync(stale).AsTask());
        await Assert.ThrowsExactlyAsync<WriteConflictException<IAtlasProviderRecord>>(() => envelopes.DeleteAsync(stale).AsTask());
        var reread = (await envelopes.GetPhysicalAsync(current.Envelope.EnvelopeCacheKey))!.ObjectInstance!;
        Assert.AreEqual(99, reread.Score);
        Assert.IsTrue(await envelopes.DeleteAsync(reread));
        await Assert.ThrowsExactlyAsync<WriteConflictException<IAtlasProviderRecord>>(() => envelopes.WriteAsync(savedCurrent).AsTask());
    }
}
